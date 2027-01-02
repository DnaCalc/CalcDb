using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 191 ACE 16 expression parity tests for <c>evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb</c>
/// (<c>fff30e6a54.a1</c>): <c>InStr</c>/<c>InStrRev</c>/<c>StrComp</c>/<c>Replace</c> compare modes &amp; <c>ß</c>/<c>ss</c>/fullwidth,
/// <c>Partition</c> Null/boundary/error edges, <c>Choose</c> truncation/Null/eager eval, <c>StrConv</c>,
/// <c>FormatDateTime</c>, <c>WeekdayName</c>/<c>MonthName</c>, <c>RGB</c>, and <c>QBColor</c>.
/// </summary>
public sealed unsafe class Wave191R103ExprTextCompareAndFunctionsTests
{
    private sealed class EmptySchema : ExpressionSchema;

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();

        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => ScalarLiterals.Null;
    }

    private static ExpressionContext QueryContext(uint lcid = 1033) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 1)),
            ExpressionUse.Query,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid));

    private static int EvalInt32(string expr, ExpressionContext? ctx = null)
    {
        using BoundExpression? b = BoundExpression.Compile(expr, new EmptySchema(), ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.True(b!.Evaluate(EmptyRow.Instance), $"{expr}: {b.LastFailure}");
        Assert.Equal((ushort)VarType.I4, b.Value.Vt);
        return (int)b.Value.Int64;
    }

    private static short EvalInt16(string expr, ExpressionContext? ctx = null)
    {
        using BoundExpression? b = BoundExpression.Compile(expr, new EmptySchema(), ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.True(b!.Evaluate(EmptyRow.Instance), $"{expr}: {b.LastFailure}");
        Assert.Equal((ushort)VarType.I2, b.Value.Vt);
        return (short)b.Value.Int64;
    }

    private static string EvalText(string expr, ExpressionContext? ctx = null)
    {
        using BoundExpression? b = BoundExpression.Compile(expr, new EmptySchema(), ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.True(b!.Evaluate(EmptyRow.Instance), $"{expr}: {b.LastFailure}");
        Assert.Equal((ushort)VarType.Bstr, b.Value.Vt);
        return Bstrs.Chars(b.Value.Pointer).ToString();
    }

    private static void AssertNull(string expr, ExpressionContext? ctx = null)
    {
        using BoundExpression? b = BoundExpression.Compile(expr, new EmptySchema(), ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.True(b!.Evaluate(EmptyRow.Instance), $"{expr}: {b.LastFailure}");
        Assert.Equal((ushort)VarType.Null, b.Value.Vt);
    }

    private static void AssertAceError(string expr, int expectedError, ExpressionContext? ctx = null)
    {
        using BoundExpression? b = BoundExpression.Compile(expr, new EmptySchema(), ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.False(b!.Evaluate(EmptyRow.Instance), $"{expr} unexpectedly succeeded");
        Assert.NotNull(b.LastFailure);
        Assert.False(b.LastFailure!.IsNotModelled, $"{expr}: {b.LastFailure}");
        Assert.Equal(expectedError, b.LastFailure.Number);
    }

    private static void AssertNotModelled(string expr, string expectedTag, ExpressionContext? ctx = null)
    {
        using BoundExpression? b = BoundExpression.Compile(expr, new EmptySchema(), ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.False(b!.Evaluate(EmptyRow.Instance), $"{expr} unexpectedly succeeded");
        Assert.NotNull(b.LastFailure);
        Assert.Equal(expectedTag, b.LastFailure!.NotModelled);
    }

    [Fact]
    public void InStr_InStrRev_StrComp_and_Replace_text_compare_modes_match_r_q103_fff30e6a54()
    {
        // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 53..129):
        // Omitted compare on InStr & Replace uses database collation ('ß' matches 'ss'), while explicit compare 1
        // does not match 'ß' against 'ss'.
        Assert.Equal(5, EvalInt32("InStr('straße STRASSE', 'ss')"));
        Assert.Equal(0, EvalInt32("InStr(1, 'straße STRASSE', 'ss', 0)"));
        Assert.Equal(12, EvalInt32("InStr(1, 'straße STRASSE', 'ss', 1)"));
        Assert.Equal(5, EvalInt32("InStr('straße', 'ß')"));
        Assert.Equal(5, EvalInt32("InStr(1, 'straße', 'ß', 1)"));
        Assert.Equal(0, EvalInt32("InStr('Ａｂｃ', 'a')"));
        Assert.Equal(0, EvalInt32("InStr('abc', 'Ａ')"));
        Assert.Equal(1, EvalInt32("InStr(1, 'AbC', 'abc', 3)"));
        AssertAceError("InStr(1, 'AbC', 'abc', 2)", 5);
        AssertAceError("InStr(1, 'AbC', 'abc', -1)", 5);
        AssertAceError("InStr(1, 'abc', 'a', Null)", 3464);

        // InStrRev (calls 71..84): omitted defaults to text compare; modes 1, 2, 3 succeed; -1 -> 5; Null -> 3464.
        Assert.Equal(6, EvalInt32("InStrRev('AbCdeAbC', 'abc')"));
        Assert.Equal(0, EvalInt32("InStrRev('AbCdeAbC', 'abc', -1, 0)"));
        Assert.Equal(6, EvalInt32("InStrRev('AbCdeAbC', 'abc', -1, 1)"));
        Assert.Equal(6, EvalInt32("InStrRev('AbCdeAbC', 'abc', -1, 2)"));
        Assert.Equal(1, EvalInt32("InStrRev('AbC', 'abc', -1, 3)"));
        Assert.Equal(12, EvalInt32("InStrRev('straße STRASSE', 'ss')"));
        Assert.Equal(12, EvalInt32("InStrRev('straße STRASSE', 'ss', -1, 1)"));
        Assert.Equal(12, EvalInt32("InStrRev('straße STRASSE', 'ss', -1, 2)"));
        Assert.Equal(5, EvalInt32("InStrRev('straße', 'ß')"));
        Assert.Equal(0, EvalInt32("InStrRev('Ａｂｃ', 'a')"));
        Assert.Equal(0, EvalInt32("InStrRev('abc', 'Ａ')"));
        AssertAceError("InStrRev('AbC', 'abc', -1, -1)", 5);
        AssertAceError("InStrRev('abc', 'a', -1, Null)", 3464);
        // Unrecorded InStrRev neighbours stay refused by name (Gate 4 Findings 1-2).
        AssertNotModelled("InStrRev('straße', 'ss')", "NotModelled.InStrVariableLengthCollation");
        AssertNotModelled("InStrRev('ß', 'ss')", "NotModelled.InStrVariableLengthCollation");
        AssertNotModelled("InStrRev('a\u00AD', 'a')", "NotModelled.InStrVariableLengthCollation");
        AssertNotModelled("InStrRev('Ａｂｃ', 'a', -1, 3)", "NotModelled.InStrWidthFold");

        // StrComp (calls 86..105): mode 0 binary, mode 1/3 text, mode 2/-1 -> 5, Null -> 3464.
        Assert.Equal((short)0, EvalInt16("StrComp('a','A')"));
        Assert.Equal((short)1, EvalInt16("StrComp('a','A',0)"));
        Assert.Equal((short)0, EvalInt16("StrComp('a','A',1)"));
        Assert.Equal((short)1, EvalInt16("StrComp('é','É',0)"));
        Assert.Equal((short)0, EvalInt16("StrComp('é','É',1)"));
        Assert.Equal((short)-1, EvalInt16("StrComp('e','é',0)"));
        Assert.Equal((short)-1, EvalInt16("StrComp('e','é',1)"));
        Assert.Equal((short)-1, EvalInt16("StrComp('ss','ß',0)"));
        Assert.Equal((short)0, EvalInt16("StrComp('ss','ß',1)"));
        Assert.Equal((short)1, EvalInt16("StrComp('Ａ','a',0)"));
        Assert.Equal((short)0, EvalInt16("StrComp('Ａ','a',1)"));
        Assert.Equal((short)0, EvalInt16("StrComp('a','A',3)"));
        AssertAceError("StrComp('a', 'A', 2)", 5);
        AssertAceError("StrComp('a', 'A', -1)", 5);
        AssertAceError("StrComp('a', 'A', Null)", 3464);

        // Replace (calls 107..129): omitted matches 'ß'->'SS' growing length; explicit 1/2 does not; -1 -> 5; Null -> 3464.
        Assert.Equal("straSSe STRASSE", EvalText("Replace('straße STRASSE', 'ss', 'SS')"));
        Assert.Equal("straße STRASSE", EvalText("Replace('straße STRASSE', 'ss', 'SS', 1, -1, 0)"));
        Assert.Equal("straße STRASSE", EvalText("Replace('straße STRASSE', 'ss', 'SS', 1, -1, 1)"));
        Assert.Equal("straße STRASSE", EvalText("Replace('straße STRASSE', 'ss', 'SS', 1, -1, 2)"));
        Assert.Equal("strasse", EvalText("Replace('straße', 'ß', 'ss')"));
        Assert.Equal("straSS", EvalText("Replace('straß', 'ss', 'SS')"));
        Assert.Equal("Ａｂｃ", EvalText("Replace('Ａｂｃ', 'a', 'Z')"));
        Assert.Equal("abc", EvalText("Replace('abc', 'Ａ', 'Z')"));
        Assert.Equal("X", EvalText("Replace('AbC', 'abc', 'X', 1, -1, 3)"));
        AssertAceError("Replace('AbC', 'abc', 'X', 1, -1, -1)", 5);
        AssertAceError("Replace(Null, 'a', 'x')", 3464);
        AssertAceError("Replace('abc', Null, 'x')", 3464);
        AssertAceError("Replace('abc', 'a', Null)", 3464);
        AssertAceError("Replace('abc', 'a', 'x', 1, -1, Null)", 3464);
        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (rp_cmp4): compare = 4 uses text compare.
        Assert.Equal("X", EvalText("Replace('AbC', 'abc', 'X', 1, -1, 4)"));
    }

    [Fact]
    public void Partition_Choose_StrConv_FormatDateTime_WeekdayName_MonthName_RGB_QBColor_match_r_q103()
    {
        // Partition (fff30e6a54.a1 calls 217..246)
        Assert.Equal("  :-1", EvalText("Partition(-10, 0, 20, 5)"));
        Assert.Equal(" 0: 4", EvalText("Partition(0, 0, 20, 5)"));
        Assert.Equal(" 5: 9", EvalText("Partition(5, 0, 20, 5)"));
        Assert.Equal("15:19", EvalText("Partition(19, 0, 20, 5)"));
        Assert.Equal("20:20", EvalText("Partition(20, 0, 20, 5)"));
        Assert.Equal("21:  ", EvalText("Partition(25, 0, 20, 5)"));
        AssertNull("Partition(Null, 0, 20, 5)");
        AssertNull("Partition(5, 0, 20, Null)");
        AssertNull("Partition(5, Null, 20, 5)");
        AssertNull("Partition(5, 0, Null, 5)");
        AssertAceError("Partition(5, -10, 10, 5)", 5);
        AssertAceError("Partition(0, 0, 0, 1)", 5);
        AssertAceError("Partition(5, 0, 20, 0)", 5);
        AssertAceError("Partition(5, 0, 20, -1)", 5);
        AssertAceError("Partition(5, 20, 0, 5)", 5);
        // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_pt_badst..na_pt_iv_badst):
        // Null in any Partition argument short-circuits to VT_NULL even with invalid siblings.
        AssertNull("Partition(Null, 20, 0, 5)");
        AssertNull("Partition(5, -1, Null, 5)");

        // Choose (calls 249..259)
        Assert.Equal("a", EvalText("Choose(1, 'a', 'b', 'c')"));
        Assert.Equal("b", EvalText("Choose(2, 'a', 'b', 'c')"));
        Assert.Equal("c", EvalText("Choose(3, 'a', 'b', 'c')"));
        AssertNull("Choose(0, 'a', 'b', 'c')");
        AssertNull("Choose(-1, 'a', 'b', 'c')");
        AssertNull("Choose(4, 'a', 'b', 'c')");
        AssertNull("Choose(0.4, 'a', 'b', 'c')");
        AssertNull("Choose(0.6, 'a', 'b', 'c')");
        Assert.Equal("a", EvalText("Choose(1.4, 'a', 'b', 'c')"));
        Assert.Equal("a", EvalText("Choose(1.5, 'a', 'b', 'c')"));
        Assert.Equal("a", EvalText("Choose(1.6, 'a', 'b', 'c')"));
        Assert.Equal("b", EvalText("Choose(2.5, 'a', 'b', 'c')"));
        Assert.Equal("c", EvalText("Choose(3.4, 'a', 'b', 'c')"));
        Assert.Equal("c", EvalText("Choose(3.5, 'a', 'b', 'c')"));
        AssertAceError("Choose(Null, 'a', 'b', 'c')", 3464);
        AssertAceError("Choose(1, 'ok', 1/0)", 11);
        AssertAceError("Choose(2, 'ok', 1/0)", 11);

        // StrConv (calls 262..286)
        Assert.Equal("HELLO WORLD CAFÉ 123", EvalText("StrConv('hello WORLD café 123', 1)"));
        Assert.Equal("hello world café 123", EvalText("StrConv('hello WORLD café 123', 2)"));
        Assert.Equal("Hello World Café 123", EvalText("StrConv('hello WORLD café 123', 3)"));
        AssertNull("StrConv(Null, 1)");
        Assert.Equal("A\0b\0c\0", EvalText("StrConv('Abc', 64)"));
        Assert.Equal("Abc", EvalText("StrConv('Abc', 0)"));
        AssertAceError("StrConv('Abc 123', 4)", 5);
        AssertAceError("StrConv('Ａｂｃ', 8)", 5);
        AssertAceError("StrConv('あい', 16)", 5);
        AssertAceError("StrConv('アイ', 32)", 5);
        AssertAceError("StrConv('Abc', 999)", 5);
        AssertAceError("StrConv('Abc', Null)", 3464);

        // FormatDateTime (calls 288..299): match host locale 7177 (en-ZA) from fff30e6a54.a1 capture
        ExpressionContext hostCtx = QueryContext(lcid: 7177);
        Assert.Equal("", EvalText("FormatDateTime(Null, 0)", hostCtx));
        if (OperatingSystem.IsWindows() && System.Globalization.CultureInfo.CurrentCulture.LCID == 7177)
        {
            Assert.Equal("2024/03/05 14:35:09", EvalText("FormatDateTime(#2024-03-05 14:35:09#)", hostCtx));
            Assert.Equal("2024/03/05 14:35:09", EvalText("FormatDateTime(#2024-03-05 14:35:09#, 0)", hostCtx));
            Assert.Equal("5 March 2024", EvalText("FormatDateTime(#2024-03-05 14:35:09#, 1)", hostCtx));
            Assert.Equal("2024/03/05", EvalText("FormatDateTime(#2024-03-05 14:35:09#, 2)", hostCtx));
            Assert.Equal("14:35:09", EvalText("FormatDateTime(#2024-03-05 14:35:09#, 3)", hostCtx));
            Assert.Equal("14:35", EvalText("FormatDateTime(#2024-03-05 14:35:09#, 4)", hostCtx));
            Assert.Equal("2024/03/05", EvalText("FormatDateTime(#2024-03-05#, 0)", hostCtx));
            Assert.Equal("14:35:09", EvalText("FormatDateTime(#14:35:09#, 0)", hostCtx));
        }
        AssertAceError("FormatDateTime(#2024-03-05#, -1)", 5, hostCtx);
        AssertAceError("FormatDateTime(#2024-03-05#, 5)", 5, hostCtx);
        AssertAceError("FormatDateTime(#2024-03-05#, Null)", 3464, hostCtx);

        // WeekdayName & MonthName (calls 301..324)
        Assert.Equal("Sunday", EvalText("WeekdayName(1)", hostCtx));
        Assert.Equal("Sun", EvalText("WeekdayName(1, True)", hostCtx));
        Assert.Equal("Monday", EvalText("WeekdayName(1, False, 2)", hostCtx));
        Assert.Equal("Sun", EvalText("WeekdayName(7, True, 2)", hostCtx));
        Assert.Equal("January", EvalText("MonthName(1)", hostCtx));
        Assert.Equal("Jan", EvalText("MonthName(1, True)", hostCtx));
        Assert.Equal("December", EvalText("MonthName(12, False)", hostCtx));
        Assert.Equal("Dec", EvalText("MonthName(12, True)", hostCtx));
        AssertAceError("WeekdayName(Null)", 3464, hostCtx);
        AssertAceError("WeekdayName(0)", 5, hostCtx);
        AssertAceError("WeekdayName(8)", 5, hostCtx);
        AssertAceError("WeekdayName(1, False, 8)", 5, hostCtx);
        AssertAceError("MonthName(Null)", 3464, hostCtx);
        AssertAceError("MonthName(0)", 5, hostCtx);
        AssertAceError("MonthName(13)", 5, hostCtx);

        // RGB & QBColor (calls 326..335)
        Assert.Equal(33023, EvalInt32("RGB(255, 128, 0)"));
        Assert.Equal(0, EvalInt32("RGB(0, 0, 0)"));
        Assert.Equal(255, EvalInt32("RGB(300, 0, 0)"));
        Assert.Equal(0, EvalInt32("QBColor(0)"));
        Assert.Equal(16777215, EvalInt32("QBColor(15)"));
        AssertAceError("QBColor(16)", 5);
    }

    [Fact]
    public void YesNo_against_Byte_comparisons_match_r_q103_fff30e6a54_bc_b()
    {
        // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 131-132 bc_b):
        // Stored YESNO (-1/0) compares numerically as signed integer against Byte (0..255) across all 6 operators.
        ExpressionContext ctx = QueryContext();
        ScalarOperation[] ops =
        [
            ScalarOperation.Equal,
            ScalarOperation.NotEqual,
            ScalarOperation.Less,
            ScalarOperation.LessOrEqual,
            ScalarOperation.Greater,
            ScalarOperation.GreaterOrEqual,
        ];

        (bool Y, byte? B, short?[] Expected)[] rows =
        [
            (true, 0, [0, -1, -1, -1, 0, 0]),       // ID=1: -1 vs 0
            (false, 0, [-1, 0, 0, -1, 0, -1]),      // ID=2:  0 vs 0
            (true, 1, [0, -1, -1, -1, 0, 0]),       // ID=3: -1 vs 1
            (false, 255, [0, -1, -1, -1, 0, 0]),    // ID=4:  0 vs 255
            (true, 2, [0, -1, -1, -1, 0, 0]),       // ID=5: -1 vs 2
            (false, null, [null, null, null, null, null, null]), // ID=6
            (true, null, [null, null, null, null, null, null]),  // ID=7
            (true, 255, [0, -1, -1, -1, 0, 0]),     // boundary: -1 vs 255
        ];

        var fieldBool = new OperandContract(OperandOrigin.Field, VarType.Bool);
        var fieldByte = new OperandContract(OperandOrigin.Field, VarType.UI1);
        for (int opIdx = 0; opIdx < ops.Length; opIdx++)
        {
            ScalarOperation op = ops[opIdx];
            ScalarOperation revOp = op switch
            {
                ScalarOperation.Less => ScalarOperation.Greater,
                ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                ScalarOperation.Greater => ScalarOperation.Less,
                ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
                _ => op,
            };
            ScalarDescriptor fwdDesc = ScalarDescriptor.Binary(op, 0, fieldBool, fieldByte);
            ScalarDescriptor revDesc = ScalarDescriptor.Binary(revOp, 0, fieldByte, fieldBool);

            foreach ((bool y, byte? b, short?[] expected) in rows)
            {
                NativeVariant vy = new() { Vt = (ushort)VarType.Bool, Int64 = y ? -1 : 0 };
                NativeVariant vb = b is { } bv
                    ? new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = bv }
                    : ScalarLiterals.Null;
                ScalarOutcome fwd = ScalarKernel.Apply(in fwdDesc, in vy, in vb, ctx);
                ScalarOutcome rev = ScalarKernel.Apply(in revDesc, in vb, in vy, ctx);
                Assert.True(fwd.Succeeded, $"Y({y}) {op} B({b}): {fwd}");
                Assert.True(rev.Succeeded, $"B({b}) {revOp} Y({y}): {rev}");
                if (expected[opIdx] is { } want)
                {
                    Assert.Equal((ushort)VarType.I2, fwd.Value.Vt);
                    Assert.Equal(want, (short)fwd.Value.Int64);
                    Assert.Equal((ushort)VarType.I2, rev.Value.Vt);
                    Assert.Equal(want, (short)rev.Value.Int64);
                }
                else
                {
                    Assert.Equal((ushort)VarType.Null, fwd.Value.Vt);
                    Assert.Equal((ushort)VarType.Null, rev.Value.Vt);
                }
            }
        }
    }
}
