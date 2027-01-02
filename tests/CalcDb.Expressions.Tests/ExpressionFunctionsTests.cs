using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Unit tests for expression-layer functions lifted in <see cref="BoundExpression"/> (W-06, task nxk2), matching
/// retained ACE records (<c>r-expr-1</c>, <c>r-expr-1b</c>, <c>r-wire</c>, <c>r-def-expr-sql</c>, <c>r-q3-sql</c>,
/// <c>r-q4-values</c>, <c>r-err-1b</c>, <c>r-q-wire</c>).
/// </summary>
[Collection(AllocationBudgets.Name)]
public sealed class ExpressionFunctionsTests
{
    private static TextCollation HostTextOrder(uint lcid) =>
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid);

    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        HostTextOrder(1033));

    private static readonly ExpressionContext FindContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Find,
        HostTextOrder(1033));

    private static readonly EmptySchema Schema = new();

    [Theory]
    [InlineData("IIf(True, 'T', 'F')", "T")]
    [InlineData("IIf(False, 'T', 'F')", "F")]
    [InlineData("IIf(Null, 'T', 'F')", "F")]
    [InlineData("IIf(0, 'T', 'F')", "F")]
    [InlineData("IIf(1, 'T', 'F')", "T")]
    [InlineData("IIf(-1, 'T', 'F')", "T")]
    [InlineData("IIf(2, 'T', 'F')", "T")]
    [InlineData("IIf(2.5, 'T', 'F')", "T")]
    [InlineData("IIf(0.0, 'T', 'F')", "F")]
    [InlineData("IIf(CCur(0), 'T', 'F')", "F")]
    [InlineData("IIf(CCur(1), 'T', 'F')", "T")]
    [InlineData("IIf(#1899-12-30#, 'T', 'F')", "F")]
    [InlineData("IIf(#2024-03-05#, 'T', 'F')", "T")]
    [InlineData("IIf('', 'T', 'F')", "T")]
    [InlineData("IIf('1', 'T', 'F')", "T")]
    [InlineData("IIf('0', 'T', 'F')", "F")]
    [InlineData("IIf('q', 'T', 'F')", "T")]
    [InlineData("IIf('True', 'T', 'F')", "T")]
    [InlineData("IIf(True, 'a')", "a")]
    [InlineData("IIf(True, 'ok', 1 / 0)", "ok")]
    [InlineData("IIf(False, 1 / 0, 'ok')", "ok")]
    [InlineData("IIf(Null, 1 / 0, 'ok')", "ok")]
    public void IIf_evaluates_truthiness_and_is_lazy(string text, string expected)
    {
        AssertText(text, expected);
    }

    [Fact]
    public void IIf_nesting_depth_matches_recorded_bounds()
    {
        static string Nested(int depth)
        {
            string s = "1";
            for (int i = 0; i < depth; i++)
            {
                s = $"IIf(True, {s}, 0)";
            }
            return s;
        }

        // r-expr-1b/cond-iif-forms & evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1):
        // SQL Query admits IIf nesting up to depth 14 and fails ACE 3075 ("Expression too complex") at depth >= 15.
        // Non-Query (Find) stays capped at depth 10 (11+ -> NotModelled.IIfNestingDepth).
        AssertInt32(Nested(10), 1);
        AssertInt32(Nested(14), 1);
        AssertBindAce(Nested(15), 3075, ExpressionMessages.ExpressionTooComplex);
        AssertBindAce(Nested(20), 3075, ExpressionMessages.ExpressionTooComplex);
        AssertBindOpen(Nested(11), "NotModelled.IIfNestingDepth", FindContext);
    }

    [Theory]
    [InlineData("IIf('False', 'T', 'F')", "NotModelled.ConditionValue")]
    public void IIf_names_unrecorded_evaluation_cases(string text, string expectedOpen)
    {
        AssertEvalOpen(text, expectedOpen);
    }

    [Theory]
    [InlineData("IIf(False, 'a')")]
    [InlineData("IIf(Null, 'a')")]
    public void IIf_two_argument_false_or_null_returns_null_in_query_and_find(string text)
    {
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 154..157, 173..175):
        // 2-argument IIf(False, x) and IIf(Null, x) return VT_NULL in SQL Query and Find criteria.
        AssertNull(text);
        using BoundExpression? findExpr = BoundExpression.Compile(text, new EmptySchema(), FindContext, out ExpressionFailure? findFail);
        Assert.Null(findFail);
        Assert.NotNull(findExpr);
        Assert.True(findExpr!.Evaluate(EmptyRow.Instance), findExpr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Null, findExpr.Value.Vt);
    }

    [Theory]
    [InlineData("String(0, 'a')", "")]
    [InlineData("String(3, 'ab')", "aaa")]
    [InlineData("String(3, 65)", "AAA")]
    [InlineData("String(3, 65.5)", "BBB")]
    [InlineData("String(3, 256)", "\0\0\0")]
    [InlineData("String(3, 0)", "\0\0\0")]
    [InlineData("String(3, 'é')", "ééé")]
    [InlineData("String(3, ChrW(8364))", "€€€")]
    [InlineData("String(2.5, 'a')", "aa")]
    [InlineData("String('3', 'a')", "aaa")]
    [InlineData("String$(3, 'x')", "xxx")]
    public void String_repeats_characters_and_codes(string text, string expected)
    {
        AssertText(text, expected);
    }

    [Fact]
    public void String_null_and_error_cases()
    {
        AssertNull("String(3, Null)");
        AssertEvalAce("String(Null, 'a')", 3464);
        AssertEvalAce("String(-1, 'a')", 5);
        AssertEvalAce("String(3, '')", 5);
        AssertEvalAce("String(3, 65536)", 6);
        // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb &
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 27-28):
        // String$(Null, 'a') fails 3464; String$(3, Null) fails 94 (Invalid use of Null).
        AssertEvalAce("String$(Null, 'a')", 3464);
        AssertEvalAce("String$(3, Null)", 94);
        AssertEvalOpen("String(65536, 'a')", "NotModelled.StringLengthBound");
        // r-expr-1b/str-trim-space-string calls 135, 147: low byte 160..255 maps through Windows-1252 when ACP is 1252;
        // unprobed 128..159 and code < -32768 stay NotModelled.StringCharCode.
        AssertEvalOpen("String(3, 128)", "NotModelled.StringCharCode");
        AssertText("String(3, -1)", "ÿÿÿ");
        AssertText("String(3, True)", "ÿÿÿ");
        AssertEvalOpen("String(3, -32769)", "NotModelled.StringCharCode");
    }

    [Theory]
    [InlineData("Null", 1, "Null")]
    [InlineData("True", 2, "Integer")]
    [InlineData("False", 2, "Integer")]
    [InlineData("1 = 1", 2, "Integer")]
    [InlineData("1 Is Null", 2, "Integer")]
    [InlineData("Null Is Not Null", 2, "Integer")]
    [InlineData("CInt(1)", 2, "Integer")]
    [InlineData("CByte(1)", 2, "Integer")]
    [InlineData("CVar(True)", 2, "Integer")]
    [InlineData("1", 3, "Long")]
    [InlineData("CSng(1)", 4, "Single")]
    [InlineData("CDbl(1)", 5, "Double")]
    [InlineData("Sqr(2)", 5, "Double")]
    [InlineData("CCur(1)", 6, "Currency")]
    [InlineData("#2024-03-05#", 7, "Date")]
    [InlineData("'a'", 8, "String")]
    [InlineData("CBool(1)", 11, "Boolean")]
    [InlineData("IsNull(Null)", 11, "Boolean")]
    [InlineData("IsEmpty(1)", 11, "Boolean")]
    [InlineData("IsError(1)", 11, "Boolean")]
    [InlineData("IsNumeric(1)", 11, "Boolean")]
    [InlineData("IsDate(#2024-03-05#)", 11, "Boolean")]
    [InlineData("CVar(CBool(1))", 11, "Boolean")]
    [InlineData("IIf(True, CBool(1), 0)", 11, "Boolean")]
    [InlineData("IIf(True, True, 0)", 2, "Integer")]
    [InlineData("Switch(True, CBool(1))", 11, "Boolean")]
    [InlineData("Choose(1, CBool(1))", 11, "Boolean")]
    [InlineData("1.5", 14, "Decimal")]
    public void VarType_and_TypeName_report_inner_tags(string inner, int expectedTag, string expectedName)
    {
        AssertInt32($"VarType({inner})", expectedTag);
        AssertText($"TypeName({inner})", expectedName);
    }

    [Fact]
    public void VarType_and_TypeName_handle_slot_bool_bigint_and_name_unrecorded_tags()
    {
        var schema = new SingleSlotSchema("X", VarType.Bool, StaticType.Boolean);
        using BoundExpression vtBool = Bind("VarType(X)", schema: schema);
        using BoundExpression tnBool = Bind("TypeName(X)", schema: schema);
        var boolRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0xFFFF });
        Assert.True(vtBool.Evaluate(boolRow), vtBool.LastFailure?.ToString());
        Assert.Equal(11, (int)vtBool.Value.Int64);
        Assert.True(tnBool.Evaluate(boolRow), tnBool.LastFailure?.ToString());
        Assert.Equal("Boolean", Bstrs.Chars(tnBool.Value.Pointer).ToString());

        // r-fix-expr-sql/bigint-stored-arith (#129/#154/#159): BigInt (VT_I8) has VarType 20 and TypeName "LongLong".
        var bigSchema = new SingleSlotSchema("BG", VarType.I8, StaticType.Value);
        using BoundExpression vtBig = Bind("VarType(BG)", schema: bigSchema);
        using BoundExpression tnBig = Bind("TypeName(BG)", schema: bigSchema);
        var bigRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = long.MaxValue });
        Assert.True(vtBig.Evaluate(bigRow), vtBig.LastFailure?.ToString());
        Assert.Equal(20, (int)vtBig.Value.Int64);
        Assert.True(tnBig.Evaluate(bigRow), tnBig.LastFailure?.ToString());
        Assert.Equal("LongLong", Bstrs.Chars(tnBig.Value.Pointer).ToString());

        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (vt_CByte, rs_p_byte):
        // Byte (VT_UI1) reports VarType = 3 and TypeName = "Long".
        var byteSchema = new SingleSlotSchema("B", VarType.UI1, StaticType.Value);
        using BoundExpression vtByte = Bind("VarType(B)", schema: byteSchema);
        using BoundExpression tnByte = Bind("TypeName(B)", schema: byteSchema);
        var byteRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 7 });
        Assert.True(vtByte.Evaluate(byteRow), vtByte.LastFailure?.ToString());
        Assert.Equal(3, (int)vtByte.Value.Int64);
        Assert.True(tnByte.Evaluate(byteRow), tnByte.LastFailure?.ToString());
        Assert.Equal("Long", Bstrs.Chars(tnByte.Value.Pointer).ToString());
    }

    [Theory]
    [InlineData("Space(0)", "")]
    [InlineData("Space(3)", "   ")]
    [InlineData("Space(2.5)", "  ")]
    [InlineData("Space(1.5)", "  ")]
    [InlineData("Space('3')", "   ")]
    [InlineData("Space$(2)", "  ")]
    [InlineData("Trim('  ab  ')", "ab")]
    [InlineData("Trim$('  ab  ')", "ab")]
    [InlineData("LTrim('  ab  ')", "ab  ")]
    [InlineData("LTrim$('  ab  ')", "ab  ")]
    [InlineData("RTrim('  ab  ')", "  ab")]
    [InlineData("RTrim$('  ab  ')", "  ab")]
    [InlineData("Trim(ChrW(12288) & 'a' & ChrW(12288))", "a")]
    [InlineData("Trim(ChrW(160) & 'a' & Chr(9))", "\u00A0a\t")]
    [InlineData("Trim(Chr(0) & 'a' & Chr(10))", "\0a\n")]
    public void Space_and_Trim_family_match_recorded_behavior(string text, string expected)
    {
        AssertText(text, expected);
    }

    [Fact]
    public void Space_and_Trim_null_and_error_cases()
    {
        AssertEvalAce("Space(Null)", 3464);
        AssertEvalAce("Space(-1)", 5);
        AssertEvalAce("Space('x')", 3464);
        AssertEvalAce("Space(2147483648)", 6);
        // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb &
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 9..11, 26):
        // Space$/Trim$/LTrim$/RTrim$ of Null all fail 3464.
        AssertEvalAce("Space$(Null)", 3464);
        AssertNull("Trim(Null)");
        AssertNull("LTrim(Null)");
        AssertNull("RTrim(Null)");
        AssertEvalAce("Trim$(Null)", 3464);
        AssertEvalAce("LTrim$(Null)", 3464);
        AssertEvalAce("RTrim$(Null)", 3464);
    }

    [Theory]
    [InlineData("ChrW(65)", "A")]
    [InlineData("ChrW$(65)", "A")]
    [InlineData("ChrW(8364)", "€")]
    [InlineData("ChrW(-1)", "\uFFFF")]
    [InlineData("ChrW(-32768)", "\u8000")]
    [InlineData("ChrW(65279)", "\uFEFF")]
    [InlineData("Chr$(65)", "A")]
    public void ChrW_and_ChrDollar_produce_expected_units(string text, string expected)
    {
        AssertText(text, expected);
    }

    [Theory]
    [InlineData("Asc('A')", 65)]
    [InlineData("Asc(65)", 54)]
    [InlineData("Asc(True)", 45)]
    [InlineData("AscW('A')", 65)]
    [InlineData("AscW(65)", 54)]
    [InlineData("AscW('é')", 233)]
    [InlineData("AscW(ChrW(65535))", -1)]
    [InlineData("AscW(ChrW(32768))", -32768)]
    [InlineData("AscW(ChrW(65279))", -257)]
    public void Asc_and_AscW_return_signed_int16_codes(string text, short expected)
    {
        AssertInt16(text, expected);
    }

    [Fact]
    public void ChrW_ChrDollar_Asc_AscW_errors_and_refusals()
    {
        AssertEvalAce("ChrW(65536)", 5);
        AssertEvalAce("ChrW(-32769)", 5);
        AssertEvalAce("ChrW(Null)", 3464);
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 25): ChrW$(Null) fails 3464.
        AssertEvalAce("ChrW$(Null)", 3464);
        AssertEvalAce("Chr$(-1)", 5);
        AssertEvalAce("Chr$(256)", 5);
        // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb: Chr$(Null) fails 3464.
        AssertEvalAce("Chr$(Null)", 3464);
        // r-expr-1b/str-chr-asc-range (acp=1252, calls 20[0].1[0].2 & 124[0].1[0].2): Chr$(128) = "€", Asc('é') = 233.
        AssertText("Chr$(128)", "€");
        AssertEvalAce("Asc('')", 5);
        AssertEvalAce("Asc(Null)", 3464);
        AssertInt16("Asc('é')", 233);
        AssertEvalAce("AscW('')", 5);
        AssertEvalAce("AscW(Null)", 3464);
    }

    [Theory]
    [InlineData("Sqr(9)", 3.0)]
    [InlineData("Sqr(0)", 0.0)]
    [InlineData("Sqr(-0.0)", 0.0)]
    [InlineData("Exp(0)", 1.0)]
    [InlineData("Log(1)", 0.0)]
    [InlineData("Sin(0)", 0.0)]
    [InlineData("Cos(0)", 1.0)]
    [InlineData("Tan(0)", 0.0)]
    [InlineData("Atn(0)", 0.0)]
    public void Math_functions_return_double(string text, double expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.R8, expr.Value.Vt);
        Assert.Equal(expected, expr.Value.Double, 12);
    }

    [Fact]
    public void Math_functions_errors_and_refusals()
    {
        AssertEvalAce("Sqr(-1)", 5);
        AssertEvalAce("Sqr(Null)", 3464);
        AssertEvalAce("Exp(709.79)", 6);
        AssertEvalAce("Exp(Null)", 3464);
        AssertEvalAce("Log(0)", 5);
        AssertEvalAce("Log(-1)", 5);
        AssertEvalAce("Log(Null)", 3464);
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 call 115):
        // Atn(Null) fails ACE 3464 (0x800A0D88).
        AssertEvalAce("Atn(Null)", 3464);
        // evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb (3a5e4a1b37.a1 calls 49..76) and
        // evidence/r-expr-1b/num-sqr-exp-log-trig (d02a976b9a.a1 calls 87..159): Sin/Cos/Tan admit Query with bit-exact
        // TrigKernel, fail 3464 on Null/'bad', fail 5 for |x| >= 9.223372E18, and keep non-Query NotModelled.Function.
        AssertEvalAce("Sin(Null)", 3464);
        AssertEvalAce("Cos(Null)", 3464);
        AssertEvalAce("Tan(Null)", 3464);
        AssertEvalAce("Sin('bad')", 3464);
        AssertEvalAce("Sin(1E22)", 5);
        AssertEvalAce("Cos(1E22)", 5);
        AssertEvalAce("Tan(1E22)", 5);
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1 calls 29..41, 94..106):
        // Sin/Cos/Tan admit Find; Cos/Tan stay NotModelled.Function in ValidationRule/DefaultValue/CalculatedColumn.
        var emptySchema = new EmptySchema();
        using (BoundExpression? sinFind = BoundExpression.Compile("Sin(0)", emptySchema, FindContext, out ExpressionFailure? sinFindFail))
        {
            Assert.Null(sinFindFail);
            Assert.NotNull(sinFind);
        }
        using (BoundExpression? cosFind = BoundExpression.Compile("Cos(0)", emptySchema, FindContext, out ExpressionFailure? cosFindFail))
        {
            Assert.Null(cosFindFail);
            Assert.NotNull(cosFind);
        }
        using (BoundExpression? tanFind = BoundExpression.Compile("Tan(0)", emptySchema, FindContext, out ExpressionFailure? tanFindFail))
        {
            Assert.Null(tanFindFail);
            Assert.NotNull(tanFind);
        }
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_cos, vr_tan):
        // Cos and Tan are admitted in ValidationRule, DefaultValue, and CalculatedColumn as well.
        var validationContext = new ExpressionContext(FindContext.Lcid, FindContext.Compare, FindContext.DatabaseOrder, ExpressionUse.ValidationRule);
        using (BoundExpression? cosVr = BoundExpression.Compile("Cos(0)", emptySchema, validationContext, out ExpressionFailure? cosVrFail))
        {
            Assert.Null(cosVrFail);
            Assert.NotNull(cosVr);
        }
        using (BoundExpression? tanVr = BoundExpression.Compile("Tan(0)", emptySchema, validationContext, out ExpressionFailure? tanVrFail))
        {
            Assert.Null(tanVrFail);
            Assert.NotNull(tanVr);
        }
    }

    [Theory]
    [InlineData("0.0", 3, "Long")]
    [InlineData("-0.0", 3, "Long")]
    [InlineData("1.0", 3, "Long")]
    [InlineData("1E0", 3, "Long")]
    [InlineData("1E3", 3, "Long")]
    [InlineData(".5E1", 3, "Long")]
    [InlineData("0.0E5", 3, "Long")]
    [InlineData("-2147483648", 3, "Long")]
    [InlineData("2147483648", 14, "Decimal")]
    [InlineData("-2147483649", 14, "Decimal")]
    [InlineData("0.5", 14, "Decimal")]
    [InlineData("1.5E0", 14, "Decimal")]
    [InlineData("Abs(-0.0)", 3, "Long")]
    [InlineData("Int(-0.0)", 3, "Long")]
    [InlineData("-2147483648 - 1", 5, "Double")]
    public void Numeric_literals_and_unmasked_vartypes_match_records(string exprText, int expectedVt, string expectedTn)
    {
        AssertInt32($"VarType({exprText})", expectedVt);
        AssertText($"TypeName({exprText})", expectedTn);
    }

    [Fact]
    public void Folding_negate_widening_matches_arith_overflow_promotion()
    {
        // r-expr-1b/arith-overflow-promotion (#187/#192, #211/#216): under FoldsAtOpen, VarNeg widening survives for VarType/TypeName.
        using BoundExpression vtInt = Bind("VarType(-CInt(-32768))");
        Assert.True(vtInt.Evaluate(EmptyRow.Instance, QueryContext.Folding), vtInt.LastFailure?.ToString());
        Assert.Equal(3, (int)vtInt.Value.Int64);

        using BoundExpression tnInt = Bind("TypeName(-CInt(-32768))");
        Assert.True(tnInt.Evaluate(EmptyRow.Instance, QueryContext.Folding), tnInt.LastFailure?.ToString());
        Assert.Equal("Long", Bstrs.Chars(tnInt.Value.Pointer).ToString());

        using BoundExpression vtLng = Bind("VarType(-CLng(-2147483648))");
        Assert.True(vtLng.Evaluate(EmptyRow.Instance, QueryContext.Folding), vtLng.LastFailure?.ToString());
        Assert.Equal(5, (int)vtLng.Value.Int64);

        // Without FoldsAtOpen, the overflow still fails 6.
        AssertEvalAce("-CInt(-32768)", 6);
        AssertEvalAce("-CLng(-2147483648)", 6);
    }

    [Fact]
    public void Stored_byte_addition_overflow_has_long_inner_vartype()
    {
        // r-expr-1/b-mixed-precedence (#136, #275): stored Byte 255 + 255 yields VT_I4 (VarType 3, Long),
        // while CByte(200) + CByte(100) stays VT_I2 (VarType 2, Integer: r-expr-1b/arith-overflow-promotion #384).
        var schema = new SingleSlotSchema("B", VarType.UI1, StaticType.Value);
        var row = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 255 });
        using BoundExpression expr = Bind("VarType(B + B)", schema: schema);
        Assert.True(expr.Evaluate(row), expr.LastFailure?.ToString());
        Assert.Equal(3, (int)expr.Value.Int64);

        AssertInt32("VarType(CByte(200) + CByte(100))", 2);
    }

    [Theory]
    [InlineData("ChrB(65)")]
    [InlineData("Atan2(1, 1)")]
    [InlineData("Pi()")]
    [InlineData("Sinh(1)")]
    [InlineData("Sec(1)")]
    [InlineData("Tanh(1)")]
    [InlineData("Cot(1)")]
    public void Proven_unknown_functions_fail_3085_in_query_and_3072_in_find(string text)
    {
        AssertBindAce(text, 3085);
        AssertBindAce(text, 3072, context: FindContext);
    }

    [Fact]
    public void CVDate_and_dollar_string_wrappers_and_LCase()
    {
        using BoundExpression cvd = Bind("CVDate('2024-03-05')");
        Assert.True(cvd.Evaluate(EmptyRow.Instance), cvd.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Date, cvd.Value.Vt);
        // r-expr-1b/sandbox-vba-library (#335/#342): CVDate(Null) returns VT_NULL.
        AssertNull("CVDate(Null)");

        AssertText("Left$('abc', 2)", "ab");
        AssertEvalAce("Left$(Null, 1)", 3464);
        AssertText("Right$('abc', 2)", "bc");
        // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb: Right$(Null, 1) and Mid$(Null, 1) fail 3464.
        AssertEvalAce("Right$(Null, 1)", 3464);
        AssertText("Mid$('abcd', 2, 2)", "bc");
        AssertEvalAce("Mid$(Null, 1)", 3464);
        AssertText("UCase$('ab')", "AB");
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 15-16): UCase$(Null) and LCase$(Null) fail 3464.
        AssertEvalAce("UCase$(Null)", 3464);
        AssertText("LCase('AB')", "ab");
        AssertNull("LCase(Null)");
        AssertText("LCase$('AB')", "ab");
        AssertEvalAce("LCase$(Null)", 3464);
        // r-expr-1b/str-case-folding (call 16[0].1[0].2): LCase('É') = "é".
        AssertText("LCase('É')", "é");
    }

    [Fact]
    public void Byte_string_functions_match_recorded_utf16le_behavior()
    {
        AssertInt32("LenB('abc')", 6);
        AssertInt32("LenB('aä')", 4);
        AssertNull("LenB(Null)");

        AssertText("LeftB('aä', 2)", "a");
        AssertText("LeftB('aä', 3)", "a");
        AssertText("LeftB('aä', 4)", "aä");
        AssertText("LeftB('abc', 2147483647)", "abc");
        AssertNull("LeftB(Null, 2)");
        AssertEvalAce("LeftB('abc', -1)", 5);

        AssertText("RightB('aä', 1)", "");
        AssertText("RightB('aä', 2)", "ä");
        AssertNull("RightB(Null, 2)");

        AssertText("MidB('abcd', 2)", "戀挀搀");
        AssertNull("MidB(Null, 1)");
        AssertEvalAce("MidB('abc', 0)", 5);

        AssertInt32("InStrB('abc', 'b')", 3);
        AssertInt32("InStrB(1, 'abc', 'B', 1)", 0);
        AssertNull("InStrB(Null, 'a')");
        AssertEvalAce("InStrB(0, 'a', 'a')", 5);
    }

    [Theory]
    [InlineData("Hex(0)", "0")]
    [InlineData("Hex(255)", "FF")]
    [InlineData("Hex$(255)", "FF")]
    [InlineData("Hex(CInt(-1))", "FFFF")]
    [InlineData("Hex(True)", "FFFF")]
    [InlineData("Hex(-255)", "FFFFFF01")]
    [InlineData("Hex(-32768)", "FFFF8000")]
    [InlineData("Hex(-2147483648)", "80000000")]
    [InlineData("Hex(2147483648)", "80000000")]
    [InlineData("Hex(4294967295)", "FFFFFFFF")]
    [InlineData("Hex(1E10)", "2540BE400")]
    [InlineData("Hex(2.5)", "2")]
    [InlineData("Hex(1.5)", "2")]
    [InlineData("Hex('15')", "F")]
    [InlineData("Oct(0)", "0")]
    [InlineData("Oct$(8)", "10")]
    [InlineData("Oct(CInt(-1))", "177777")]
    [InlineData("Oct(True)", "177777")]
    [InlineData("Oct(-1)", "37777777777")]
    [InlineData("Oct(4294967296)", "40000000000")]
    public void Hex_and_Oct_format_by_input_width(string text, string expected)
    {
        AssertText(text, expected);
    }

    [Fact]
    public void Hex_and_Oct_null_and_errors()
    {
        AssertNull("Hex(Null)");
        AssertNull("Oct(Null)");
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 30-31): Hex$(Null) and Oct$(Null) fail 94.
        AssertEvalAce("Hex$(Null)", 94);
        AssertEvalAce("Oct$(Null)", 94);
        AssertEvalAce("Hex('FF')", 3464);
        AssertEvalAce("Hex('')", 3464);
        // evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb (71c347521d.a1 call 131):
        // Hex(1E20) fails ACE 6 (Overflow); unrecorded [2^53, 2^64) and negative floats stay NotModelled.HexOctRange.
        AssertEvalAce("Hex(1E20)", 6);
        AssertEvalOpen("Hex(9007199254740992)", "NotModelled.HexOctRange");
        AssertEvalOpen("Hex(9007199254740993)", "NotModelled.HexOctRange");
        AssertEvalOpen("Hex(-0.4)", "NotModelled.HexOctRange");
        AssertEvalOpen("Hex(-1.5)", "NotModelled.HexOctRange");
        AssertEvalOpen("Hex(CDbl(-1))", "NotModelled.HexOctRange");
        AssertEvalOpen("Hex(CCur(-1))", "NotModelled.HexOctRange");
        AssertEvalOpen("Hex('-1')", "NotModelled.HexOctRange");

        var bigSchema = new SingleSlotSchema("BG", VarType.I8, StaticType.Value);
        // evidence/r-def-expr-sql/expr-bigint-stored-compare-convert (call 186[0].1[1].2: Hex(Int64.MaxValue) -> "7FFFFFFFFFFFFFFF"),
        // evidence/r-fix-expr-sql/bigint-stored-compare-convert (calls 320[0..1]: "7FFFFFFFFFFFFFFF", "5"):
        // non-negative VT_I8 Hex succeeds, while negative VT_I8, Hex$, and Oct stay refused by name.
        using BoundExpression hexBig = Bind("Hex(BG)", schema: bigSchema);
        var posBigRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = (1L << 53) + 1 });
        Assert.True(hexBig.Evaluate(posBigRow));
        Assert.Equal("20000000000001", Bstrs.Chars(hexBig.Value.Pointer).ToString());
        var negBigRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = -1L });
        Assert.False(hexBig.Evaluate(negBigRow));
        Assert.Equal("NotModelled.HexOctRange", hexBig.LastFailure!.NotModelled);
        using BoundExpression octBig = Bind("Oct(BG)", schema: bigSchema);
        Assert.False(octBig.Evaluate(posBigRow));
        Assert.Equal("NotModelled.HexOctRange", octBig.LastFailure!.NotModelled);
    }

    [Theory]
    [InlineData("IsNumeric(1)", -1)]
    [InlineData("IsNumeric(Null)", 0)]
    [InlineData("IsNumeric(#2024-03-05#)", 0)]
    [InlineData("IsNumeric('123')", -1)]
    [InlineData("IsNumeric('1e5')", -1)]
    [InlineData("IsNumeric('abc')", 0)]
    [InlineData("IsNumeric('')", 0)]
    [InlineData("IsDate(#2024-03-05#)", -1)]
    [InlineData("IsDate(Null)", 0)]
    [InlineData("IsDate(45000)", 0)]
    [InlineData("IsDate('45000')", 0)]
    [InlineData("IsDate('2000')", 0)]
    [InlineData("IsDate('2024-03-05')", -1)]
    [InlineData("IsDate('12:30')", -1)]
    [InlineData("IsDate('not a date')", 0)]
    public void IsNumeric_and_IsDate_match_recorded_truth_values(string text, short expected)
    {
        AssertInt16(text, expected);
    }

    [Fact]
    public void IsNumeric_and_IsDate_refuse_unrecorded_tags()
    {
        var emptySchema = new SingleSlotSchema("E", VarType.Empty, StaticType.Unknown);
        using BoundExpression isNum = Bind("IsNumeric(E)", schema: emptySchema);
        using BoundExpression isDate = Bind("IsDate(E)", schema: emptySchema);
        var emptyRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.Empty });
        Assert.False(isNum.Evaluate(emptyRow));
        Assert.Equal("NotModelled.IsNumericType", isNum.LastFailure!.NotModelled);
        Assert.False(isDate.Evaluate(emptyRow));
        Assert.Equal("NotModelled.IsDateType", isDate.LastFailure!.NotModelled);
    }

    [Fact]
    public void Switch_and_Choose_evaluate_eagerly_and_enforce_limits()
    {
        AssertText("Switch(False, 'a', True, 'b', True, 'c')", "b");
        AssertNull("Switch(False, 1, False, 2)");
        AssertInt32("Switch(Null, 1, True, 2)", 2);
        AssertEvalAce("Switch()", 5);
        AssertEvalAce("Switch('x', 1)", 3464);
        AssertEvalAce("Switch(True, 1, False, 1 / 0)", 11);
        AssertBindAce("Switch(True)", 3075);
        AssertBindAce("Switch(True, 1, 2)", 3075);
        // evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb (380a351e88.a1) &
        // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1):
        // Switch in Query admits even arity 2..28 (1..14 pairs) and fails ACE 3075 ("Expression too complex") at >= 30;
        // >6 args in Find stays NotModelled.SwitchArityLimit.
        AssertInt32("Switch(False, 1, False, 2, False, 3, True, 4)", 4);
        AssertBindOpen("Switch(False, 1, False, 2, False, 3, True, 4)", "NotModelled.SwitchArityLimit", FindContext);
        string switch28 = "Switch(" + string.Join(", ", Enumerable.Range(1, 13).Select(i => $"False, {i}")) + ", True, 14)";
        AssertInt32(switch28, 14);
        string switch30 = "Switch(" + string.Join(", ", Enumerable.Range(1, 15).Select(i => $"False, {i}")) + ")";
        AssertBindAce(switch30, 3075, ExpressionMessages.ExpressionTooComplex);
        string switch40 = "Switch(" + string.Join(", ", Enumerable.Range(1, 20).Select(i => $"False, {i}")) + ")";
        AssertBindAce(switch40, 3075, ExpressionMessages.ExpressionTooComplex);

        AssertText("Choose(1, 'a', 'b')", "a");
        AssertText("Choose(1.4, 'a', 'b')", "a");
        AssertText("Choose(1.5, 'a', 'b')", "a");
        AssertText("Choose(2.5, 'a', 'b')", "b");
        AssertNull("Choose(0, 'a')");
        AssertNull("Choose(True, 'a', 'b')");
        AssertNull("Choose(2147483648, 'a')");
        AssertEvalAce("Choose(Null, 'a')", 3464);
        AssertEvalAce("Choose('x', 'a')", 3464);
        AssertEvalAce("Choose(1, 'a', 1 / 0)", 11);
        AssertBindAce("Choose(1)", 3075);
        string choose21 = "Choose(20, " + string.Join(", ", Enumerable.Range(1, 20).Select(i => $"'c{i}'")) + ")";
        AssertText(choose21, "c20");
        string choose29 = "Choose(28, " + string.Join(", ", Enumerable.Range(1, 28).Select(i => $"'c{i}'")) + ")";
        AssertText(choose29, "c28");
        string choose30 = "Choose(29, " + string.Join(", ", Enumerable.Range(1, 29).Select(i => $"'c{i}'")) + ")";
        AssertBindAce(choose30, 3075, ExpressionMessages.ExpressionTooComplex);
        string choose22 = "Choose(21, " + string.Join(", ", Enumerable.Range(1, 21).Select(i => $"'c{i}'")) + ")";
        AssertBindOpen(choose22, "NotModelled.ChooseArityLimit", FindContext);
        string choose101 = "Choose(100, " + string.Join(", ", Enumerable.Range(1, 100).Select(i => $"'c{i}'")) + ")";
        AssertBindAce(choose101, 3075, ExpressionMessages.ExpressionTooComplex);
    }

    [Theory]
    [InlineData("Replace('aaa', 'a', 'b', 2)", "bb")]
    [InlineData("Replace('aaa', 'a', 'b', 2, 1)", "ba")]
    [InlineData("Replace('aaa', 'a', 'b', 1, 0)", "aaa")]
    [InlineData("Replace('aaa', 'a', 'b', 1, -1)", "bbb")]
    [InlineData("Replace('aaa', 'A', 'b', 1, -1, 0)", "aaa")]
    [InlineData("Replace('aaa', 'aa', 'b')", "ba")]
    [InlineData("Replace('aaa', 'a', 'aa')", "aaaaaa")]
    [InlineData("Replace('abc', 'c', 'x', 4)", "")]
    [InlineData("Replace(123, 2, 9)", "193")]
    [InlineData("Replace('abc', 'b', 'x', 1.5)", "xc")]
    [InlineData("Replace('abc', 'b', 'x', 2, 1.5)", "xc")]
    [InlineData("StrReverse('abc')", "cba")]
    [InlineData("StrReverse(123)", "321")]
    public void Replace_binary_and_StrReverse_match_records(string text, string expected)
    {
        AssertText(text, expected);
    }

    [Theory]
    [InlineData("Replace('aaa', 'A', 'b', 1, -1, 1)", "bbb")]
    [InlineData("Replace('aaa', 'A', 'b', 1, -1, 2)", "bbb")]
    [InlineData("Replace('é', 'e', 'x', 1, -1, 1)", "é")]
    [InlineData("Replace('ABC', 'b', 'x', 1, -1, 1)", "AxC")]
    [InlineData("Replace('AbCaBc', 'a', 'X')", "XbCXBc")]
    [InlineData("Replace('AbCaBc', 'a', 'X', 2)", "bCXBc")]
    [InlineData("Replace('AbCaBc', 'a', 'X', 1, -1)", "XbCXBc")]
    [InlineData("Replace('AbCaBc', 'a', 'X', 1, 1)", "XbCaBc")]
    [InlineData("Replace('AbCaBc', 'a', 'X', 1, -1, 1)", "XbCXBc")]
    [InlineData("Replace('AbCaBc', 'a', 'X', 1, -1, 2)", "XbCXBc")]
    public void Replace_text_compare_matches_records(string text, string expected)
    {
        if (QueryContext.TextOrder is null)
        {
            AssertEvalOpen(text, "NotModelled.Scalar.TextCompareMode");
            return;
        }
        AssertText(text, expected);
    }

    [Fact]
    public void Replace_InStr_and_StrComp_default_and_explicit_compare_match_r_q77_c92c()
    {
        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where/r-q77-lab-ready-gate.sql-replace-default-dt2-forms-and-guid-where.c92cc58be8.a1.json
        // (R-EXPR-1, calls 40..103): Replace defaults to vbTextCompare (1) and accepts explicit 0/1/2;
        // InStr and StrComp default to 1 and reject explicit 2 with 5 (0x800A0005).
        AssertText("Replace('AbCaBc', 'a', 'X', 1, -1, 0)", "AbCXBc");
        if (QueryContext.TextOrder is not null)
        {
            AssertText("Replace('AbCaBc', 'a', 'X')", "XbCXBc");
            AssertText("Replace('AbCaBc', 'a', 'X', 2)", "bCXBc");
            AssertText("Replace('AbCaBc', 'a', 'X', 1, -1)", "XbCXBc");
            AssertText("Replace('AbCaBc', 'a', 'X', 1, 1)", "XbCaBc");
            AssertText("Replace('AbCaBc', 'a', 'X', 1, -1, 1)", "XbCXBc");
            AssertText("Replace('AbCaBc', 'a', 'X', 1, -1, 2)", "XbCXBc");
            AssertInt32("InStr('AbCaBc', 'a')", 1);
            AssertInt32("InStr(1, 'AbCaBc', 'a')", 1);
            AssertInt32("InStr(1, 'AbCaBc', 'a', 1)", 1);
            AssertInt16("StrComp('AbC', 'abc')", 0);
            AssertInt16("StrComp('AbC', 'abc', 1)", 0);
        }
        AssertInt32("InStr(1, 'AbCaBc', 'a', 0)", 4);
        AssertEvalAce("InStr(1, 'AbCaBc', 'a', 2)", 5);
        AssertInt16("StrComp('AbC', 'abc', 0)", -1);
        AssertEvalAce("StrComp('AbC', 'abc', 2)", 5);
    }

    [Fact]
    public void Replace_and_StrReverse_errors_and_arity()
    {
        AssertEvalAce("Replace('abc', 'b', Null)", 3464);
        AssertEvalAce("Replace('abc', 'b', 'x', 0)", 5);
        AssertEvalAce("Replace('aaa', 'a', 'b', -1, -1)", 5);
        // r-expr-1b/str-replace-args call 43 & evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (rp_cmp3, rp_cmp4):
        // compare >= 1 (including 3 and 4) uses text compare.
        if (QueryContext.TextOrder is not null)
        {
            AssertText("Replace('aaa', 'a', 'b', 1, -1, 3)", "bbb");
            AssertText("Replace('AaA', 'a', 'b', 1, -1, 4)", "bbb");
        }
        AssertEvalOpen("Replace(String(65535, 'a'), 'a', String(65535, 'b'))", "NotModelled.StringLengthBound");
        AssertBindAce("Replace('abc', 'b')", 3075);
        AssertEvalAce("StrReverse(Null)", 3464);

        // Expression-layer functions do not masquerade as ScalarOperation.Add in FunctionInventory.Resolve.
        FunctionInventory.Entry? iif = FunctionInventory.Resolve("IIf");
        Assert.NotNull(iif);
        Assert.Equal(FunctionAvailability.Available, iif!.Value.Availability);
        Assert.Null(iif.Value.Operation);
    }

    [Fact]
    public void Warm_expression_functions_allocate_nothing_per_call()
    {
        BoundExpression[] programs =
        [
            Bind("IIf(True, String(3, 'a'), 'b')"),
            Bind("VarType(CBool(1))"),
            Bind("TypeName(1.5)"),
            Bind("Trim('  hi  ')"),
            Bind("Hex(255)"),
            Bind("Switch(False, 'a', True, 'b' & 'c')"),
            Bind("Choose(2, 'x' & '1', 'y' & '2')"),
            Bind("Replace('ababa', 'a', 'xy')"),
            Bind("StrReverse('hello')"),
            Bind("LeftB('abcd', 4)"),
            Bind("IsNumeric('42')"),
            Bind("IsDate('2024-03-05')"),
        ];
        try
        {
            foreach (BoundExpression p in programs)
            {
                for (int warm = 0; warm < 3; warm++)
                {
                    Assert.True(p.Evaluate(EmptyRow.Instance), p.LastFailure?.ToString());
                }
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                foreach (BoundExpression p in programs)
                {
                    _ = p.Evaluate(EmptyRow.Instance);
                }
            }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        finally
        {
            foreach (BoundExpression p in programs)
            {
                p.Dispose();
            }
        }
    }

    private static BoundExpression Bind(string text, ExpressionContext? context = null, ExpressionSchema? schema = null)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        BoundExpression? expr = BoundExpression.Bind(syntax, schema ?? Schema, context ?? QueryContext, out ExpressionFailure? failure);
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

    private static void AssertInt32(string text, int expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I4, expr.Value.Vt);
        Assert.Equal(expected, (int)expr.Value.Int64);
    }

    private static void AssertInt16(string text, short expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, expr.Value.Vt);
        Assert.Equal(expected, (short)expr.Value.Int64);
    }

    private static void AssertNull(string text)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Null, expr.Value.Vt);
    }

    private static void AssertEvalAce(string text, int expectedError)
    {
        using BoundExpression expr = Bind(text);
        Assert.False(expr.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.False(expr.LastFailure!.IsNotModelled);
        Assert.Equal(expectedError, expr.LastFailure.Number);
    }

    private static void AssertEvalOpen(string text, string expectedOpen)
    {
        using BoundExpression expr = Bind(text);
        Assert.False(expr.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.True(expr.LastFailure!.IsNotModelled);
        Assert.Equal(expectedOpen, expr.LastFailure.NotModelled);
    }

    private static void AssertBindAce(string text, int expectedError, string? expectedMessage = null, ExpressionContext? context = null)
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

    private static void AssertBindOpen(string text, string expectedOpen, ExpressionContext? context = null)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        using BoundExpression? expr = BoundExpression.Bind(syntax, Schema, context ?? QueryContext, out ExpressionFailure? failure);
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

    private sealed class SingleSlotSchema(string name, VarType declared, StaticType type) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && name.Equals(node.Text, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, declared, type)
                : null;
    }

    private sealed class SingleSlotRow(NativeVariant value) : IExpressionRow
    {
        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => value;
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();

        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => default;
    }

    [Fact]
    public void NoSuchFunction_is_inventoried_as_Unknown_and_fails_3085_or_3072_or_3388_without_NotModelled_Function()
    {
        // evidence/r-cat-1/field-rules calls 31..35 & evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_nz, dv_nz):
        // FunctionAvailability.Unknown resolves to 3388 in DefaultValue/ValidationRule, 3072 in Find, and 3085 in Query.
        FunctionInventory.Entry? entry = FunctionInventory.Resolve("NoSuchFunction");
        Assert.NotNull(entry);
        Assert.Equal(FunctionAvailability.Unknown, entry!.Value.Availability);

        using BoundExpression? defaultBound = BoundExpression.Compile("NoSuchFunction()", new EmptySchema(), new ExpressionContext(7177, TextCompareMode.Database, use: ExpressionUse.DefaultValue), out ExpressionFailure? defaultFailure);
        Assert.Null(defaultBound);
        Assert.NotNull(defaultFailure);
        Assert.False(defaultFailure!.IsNotModelled);
        Assert.Equal(3388, defaultFailure.Number);
        Assert.Equal("NoSuchFunction", defaultFailure.Subject);

        using BoundExpression? findBound = BoundExpression.Compile("NoSuchFunction() = 1", new EmptySchema(), new ExpressionContext(7177, TextCompareMode.Database, use: ExpressionUse.Find), out ExpressionFailure? findFailure);
        Assert.Null(findBound);
        Assert.NotNull(findFailure);
        Assert.False(findFailure!.IsNotModelled);
        Assert.Equal(3072, findFailure.Number);
        Assert.Equal(ExpressionMessages.UnknownFunction, findFailure.Message);

        AssertBindAce("NoSuchFunction()", 3085);
    }

    [Fact]
    public void Memo_and_text_default_values_format_runtime_clock_and_rnd_under_session_lcid()
    {
        // evidence/r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb (6f38ad30ea.a1 calls 313-383, LCID 7177):
        // Date()/Now()/Time()/Rnd() DefaultValue on Memo/Text converts via session LCID at row evaluation time.
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, use: ExpressionUse.DefaultValue));
        ColumnDescriptor memoCol = new()
        {
            Ordinal = 0,
            Name = "M",
            TypeCode = NativeTypes.Memo,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0x02,
            ExtendedFlags = 0,
            FixedOffset = 0,
            IsFixed = false,
            Length = 0,
        };
        ColumnDescriptor textCol = memoCol with { Ordinal = 1, Name = "T", TypeCode = NativeTypes.Text, Length = 50 };

        foreach (string expr in new[] { "Date()", "Now()", "Time()", "Rnd()" })
        {
            using CalcDb.Isam.Edit.IFieldDefault? bound = binder.BindDefault(null!, memoCol, expr, out string? msg);
            Assert.NotNull(bound);
            Assert.Null(msg);
            Assert.True(bound!.Sample(out NativeVariant val, out string? evalFail), evalFail);
            Assert.Equal(VarType.Bstr, (VarType)val.Vt);
            string text = Bstrs.Chars(val.Pointer).ToString();
            Assert.False(string.IsNullOrEmpty(text));
        }
        {
            using CalcDb.Isam.Edit.IFieldDefault? textNow = binder.BindDefault(null!, textCol, "Now()", out string? msg);
            Assert.NotNull(textNow);
            Assert.Null(msg);
            Assert.True(textNow!.Sample(out NativeVariant val, out string? evalFail), evalFail);
            Assert.Equal(VarType.Bstr, (VarType)val.Vt);
        }
    }

    [Fact]
    public void Decimal_38_0_default_value_preserves_fractional_scale_for_editframe_and_currency_identifier_lexes()
    {
        // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 calls 59-61, 79[13].1, pgd1 p45):
        // ACE stores 17 zero bytes (0m, NOT 12m) on pgd1 p45 (0x0fb5, 0x0ed3, 0x0e56) when FDec Decimal(38, 0) DefaultValue="12.34";
        // Sample() must keep scale 2 ("12.34") so EditFrame.AddNew() observes DecimalScaleTruncation and writes 17 zero bytes.
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, use: ExpressionUse.DefaultValue));
        ColumnDescriptor decCol = new()
        {
            Ordinal = 0,
            Name = "FDec",
            TypeCode = NativeTypes.Numeric,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0x00,
            ExtendedFlags = 0,
            FixedOffset = 0,
            IsFixed = true,
            Length = 17,
            NumericPrecision = 38,
            NumericScale = 0,
        };
        using CalcDb.Isam.Edit.IFieldDefault? bound = binder.BindDefault(null!, decCol, "12.34", out string? msg);
        Assert.NotNull(bound);
        Assert.Null(msg);
        Assert.True(bound!.Sample(out NativeVariant val, out string? evalFail), evalFail);
        Assert.Equal(VarType.Decimal, (VarType)val.Vt);
        DecimalValue dv = OwnedVariant.ReadDecimal(val);
        Assert.Equal((byte)2, dv.Scale);
        Assert.False(dv.Negative);
        Assert.Equal(0u, dv.High32);
        Assert.Equal(1234UL, dv.Low64);

        // Additional TDef all-type DefaultValue bindings from 69b549cbae.a1 (Byte, Single, Currency, YesNo, Memo):
        void AssertSample(string name, byte typeCode, bool isFixed, byte length, string expr, VarType expectedVt, Action<NativeVariant> check)
        {
            ColumnDescriptor c = decCol with { Name = name, TypeCode = typeCode, IsFixed = isFixed, Length = length, NumericPrecision = 0, NumericScale = 0 };
            using CalcDb.Isam.Edit.IFieldDefault? d = binder.BindDefault(null!, c, expr, out string? bErr);
            Assert.Null(bErr);
            Assert.NotNull(d);
            Assert.True(d!.Sample(out NativeVariant sv, out string? sErr), sErr);
            Assert.Equal(expectedVt, (VarType)sv.Vt);
            check(sv);
        }
        AssertSample("FByte", NativeTypes.Byte, true, 1, "7", VarType.I4, v => Assert.Equal(7L, v.Int64));
        AssertSample("FSng", NativeTypes.Single, true, 4, "1.5", VarType.Decimal, v =>
        {
            DecimalValue d = OwnedVariant.ReadDecimal(v);
            Assert.Equal((byte)1, d.Scale);
            Assert.Equal(15UL, d.Low64);
        });
        AssertSample("FCur", NativeTypes.Currency, true, 8, "3.75", VarType.Decimal, v =>
        {
            DecimalValue d = OwnedVariant.ReadDecimal(v);
            Assert.Equal((byte)2, d.Scale);
            Assert.Equal(375UL, d.Low64);
        });
        AssertSample("FBool", NativeTypes.Boolean, true, 1, "True", VarType.I2, v => Assert.Equal(-1, (short)v.Int64));
        AssertSample("FMem", NativeTypes.Memo, false, 0, "\"memo-dflt\"", VarType.Bstr, v => Assert.Equal("memo-dflt", Bstrs.Chars(v.Pointer).ToString()));

        // evidence/r-q66-ready-gate/order-variants-and-querydef-count-accdb (3a9494c015.a1 call 19):
        // Unbracketed identifier with Unicode currency symbol ('Bä€') compiles cleanly as a column reference.
        ColumnDescriptor uniCol = decCol with { Name = "Bä€", TypeCode = NativeTypes.Long, IsFixed = true, Length = 4 };
        using BoundExpression? uniBound = BoundExpression.Compile("[Bä€] + Bä€", new MultiColumnSchema([uniCol]), QueryContext, out ExpressionFailure? lexErr);
        Assert.Null(lexErr);
        Assert.NotNull(uniBound);
    }

    [Fact]
    public void StrComp_with_database_compare_without_database_collation_fails_5()
    {
        // evidence/r-q65-ready-gate/lithuanian-collation-like-order-and-czech-compact-accdb (61637487c6.a1 call 52):
        // StrComp(a.K, b.K, 2) without a database collation fails runtime error 5 (Invalid procedure call or argument).
        ExpressionContext noDbCollation = new(1063, TextCompareMode.Database, databaseOrder: null, ExpressionUse.Query);
        using BoundExpression? bound = BoundExpression.Compile("StrComp('a', 'b', 2)", new EmptySchema(), noDbCollation, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(bound);
        Assert.False(bound!.Evaluate(EmptyRow.Instance));
        Assert.NotNull(bound.LastFailure);
        Assert.Equal(5, bound.LastFailure!.Number);
    }

    [Fact]
    public void Decimal_38_0_base_column_shifts_low32_to_mid32_in_expressions_while_scaled_and_calculated_stay_unshifted()
    {
        // evidence/r-dec-read/accdb-daofield-sql-literal (#74, #77, #85, #116) & evidence/r-ado-1b/param-decimal-scale (#70):
        // Non-calculated DECIMAL(38,0) base column loads Lo32=0, Mid32=(uint)Low64, High32=value.High32, Scale=0, sign preserved.
        ColumnDescriptor base38_0 = new()
        {
            Ordinal = 0,
            Name = "N",
            TypeCode = NativeTypes.Numeric,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0x02,
            ExtendedFlags = 0,
            FixedOffset = 0,
            IsFixed = true,
            Length = 17,
            NumericPrecision = 38,
            NumericScale = 0,
            CalculatedResultType = null,
        };
        ColumnDescriptor calc38_0 = base38_0 with
        {
            Ordinal = 1,
            Name = "CalcN",
            PhysicalNumber = 1,
            ColumnId = 1,
            CalculatedResultType = NativeTypes.Numeric,
        };
        ColumnDescriptor scaled18_2 = base38_0 with
        {
            Ordinal = 2,
            Name = "ScaledN",
            PhysicalNumber = 2,
            ColumnId = 2,
            NumericPrecision = 18,
            NumericScale = 2,
        };

        (NativeDecimal Stored, string ExpectedText, string? ExpectedEqLiteral)[] baseCases =
        [
            (new NativeDecimal(false, 3, 0), "12884901888", "12884901888"),
            (new NativeDecimal(false, 7, 0), "30064771072", "30064771072"),
            (new NativeDecimal(false, 1UL << 32, 0), "0", "0"),
            (new NativeDecimal(false, (1UL << 32) + 5, 0), "21474836480", "21474836480"),
            (new NativeDecimal(false, ((UInt128)1 << 64) + 5, 0), "18446744095184388096", "18446744095184388096"),
            (new NativeDecimal(false, UInt128.MaxValue >> 32, 0), "79228162514264337589248983040", null),
            (new NativeDecimal(true, 7, 0), "-30064771072", "-30064771072"),
        ];

        var schema = new MultiColumnSchema([base38_0, calc38_0, scaled18_2]);
        using BoundExpression cstrN = BoundExpression.Compile("CStr(N)", schema, QueryContext, out ExpressionFailure? f1)!;
        Assert.Null(f1);
        using BoundExpression bareCalc = BoundExpression.Compile("CStr(CalcN)", schema, QueryContext, out ExpressionFailure? f2)!;
        Assert.Null(f2);
        using BoundExpression bareScaled = BoundExpression.Compile("CStr(ScaledN)", schema, QueryContext, out ExpressionFailure? f3)!;
        Assert.Null(f3);

        foreach ((NativeDecimal stored, string expectedText, string? expectedEqLiteral) in baseCases)
        {
            var row = new SingleCursorRow(new DecimalStubCursor(stored));
            Assert.True(cstrN.Evaluate(row), cstrN.LastFailure?.ToString());
            Assert.Equal(expectedText, Bstrs.Chars(cstrN.Value.Pointer).ToString());
            if (expectedEqLiteral is not null)
            {
                using BoundExpression eq = BoundExpression.Compile($"N = {expectedEqLiteral}", schema, QueryContext, out ExpressionFailure? fEq)!;
                Assert.Null(fEq);
                Assert.True(eq.Evaluate(row), eq.LastFailure?.ToString());
                Assert.Equal((ushort)VarType.I2, eq.Value.Vt);
                Assert.Equal(-1, (short)eq.Value.Int64);
            }
        }

        // CalculatedResultType != null and NumericScale != 0 remain unshifted.
        var unshiftedRow = new SingleCursorRow(new DecimalStubCursor(new NativeDecimal(false, 1234, 2)));
        Assert.True(bareCalc.Evaluate(unshiftedRow), bareCalc.LastFailure?.ToString());
        Assert.Equal("12.34", Bstrs.Chars(bareCalc.Value.Pointer).ToString());
        Assert.True(bareScaled.Evaluate(unshiftedRow), bareScaled.LastFailure?.ToString());
        Assert.Equal("12.34", Bstrs.Chars(bareScaled.Value.Pointer).ToString());
    }

    [Theory]
    [InlineData(LocaleTextKeys.DanishId)]
    [InlineData(LocaleTextKeys.NorwegianId)]
    public void DatabaseCollation_admits_danish_and_norwegian_version_zero(ushort identifier)
    {
        // r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1) &
        // sort3-np-and-delete-burst-accdb (ed7353154e.a1): 0x0406 Danish & 0x0414 Norwegian at version 0.
        DatabaseCollation? collation = DatabaseCollation.For(new TextSortOrder(identifier, 0, 0));
        Assert.NotNull(collation);
        Assert.Equal(identifier, collation!.Order.Identifier);
        Assert.True(collation.Order.Version == 0);
    }

    [Theory]
    [InlineData("'☺' = 'abc'")]
    [InlineData("False < '☺'")]
    [InlineData("CBool(1) = '☺'")]
    [InlineData("InStr(1, 'a☺b', '☺', 1)")]
    [InlineData("Replace('a☺b', '☺', 'x', 1, -1, 1)")]
    public void Non_general_database_collation_unrecorded_character_returns_NotModelled_SortOrder(string expr)
    {
        // r-q63-ready-gate/sort-non-general-collation-keys-accdb: unrecorded characters in non-General locales
        // must refuse cleanly as NotModelled.SortOrder without throwing InvalidOperationException.
        DatabaseCollation french = DatabaseCollation.For(new TextSortOrder(LocaleTextKeys.FrenchId, 0, 0))!;
        var ctx = new ExpressionContext(LocaleTextKeys.FrenchId, TextCompareMode.Database, french, ExpressionUse.Query, french);
        using BoundExpression bound = BoundExpression.Compile(expr, Schema, ctx, out ExpressionFailure? bindFail)!;
        Assert.Null(bindFail);
        Assert.False(bound.Evaluate(new SingleCursorRow(new DecimalStubCursor(default))));
        Assert.NotNull(bound.LastFailure);
        Assert.True(bound.LastFailure!.IsNotModelled);
        Assert.Equal("NotModelled.SortOrder", bound.LastFailure.NotModelled);
    }

    private sealed class MultiColumnSchema(IReadOnlyList<ColumnDescriptor> columns) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            foreach (ColumnDescriptor column in columns)
            {
                if (string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    failure = null;
                    return new ColumnBinding(0, column);
                }
            }
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name));
            return null;
        }
    }

    private sealed class SingleCursorRow(CalcDb.Isam.IRecordCursor cursor) : IExpressionRow
    {
        public CalcDb.Isam.IRecordCursor? Source(int source) => source == 0 ? cursor : null;

        public NativeVariant Slot(int slot) => default;
    }

    private sealed class DecimalStubCursor(NativeDecimal value) : CalcDb.Isam.IRecordCursor
    {
        public TableDefinition Table => throw new NotSupportedException();
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public CalcDb.Isam.MoveOutcome MoveFirst() => throw new NotSupportedException();
        public CalcDb.Isam.MoveOutcome MoveLast() => throw new NotSupportedException();
        public CalcDb.Isam.MoveOutcome MoveNext() => throw new NotSupportedException();
        public CalcDb.Isam.MoveOutcome MovePrevious() => throw new NotSupportedException();
        public CalcDb.Isam.MoveOutcome Move(long rows) => throw new NotSupportedException();
        public byte[]? GetBookmark(out CalcDb.Isam.CursorFailure? failure) => throw new NotSupportedException();
        public CalcDb.Isam.CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => throw new NotSupportedException();
        public CalcDb.Isam.FieldResult Read(ColumnDescriptor column) =>
            CalcDb.Isam.FieldResult.Of(CalcDb.Isam.NativeValue.Of(value));
        public CalcDb.Isam.TextFieldRead ReadText(ColumnDescriptor column) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
