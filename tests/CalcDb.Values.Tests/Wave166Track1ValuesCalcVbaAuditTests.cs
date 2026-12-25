using System.Globalization;

using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Values.Tests;

/// <summary>
/// Wave 166 Track 1 (<c>R-EXPR-1</c>, <c>W-02/shared-scalar-services</c>):
/// audits <see cref="ScalarKernel"/>, <see cref="ScalarFormat"/>, and <see cref="LikePattern"/>
/// directly against the sealed ACE 16 CalcVBA alignment records:
/// <list type="bullet">
///   <item><c>evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb</c> (<c>bf094a5daa.a1</c>):
///     <c>-0.0</c> formatting split (<c>Format</c>/<c>FormatNumber</c>/<c>FormatCurrency</c>/<c>FormatPercent</c>/<c>CStr</c>),
///     half-away-from-zero formatting vs banker's rounding in <c>CByte</c>/<c>CInt</c>/<c>CLng</c>/<c>CCur</c>,
///     scientific &amp; date format patterns, <c>Format*(Null)</c> vs <c>Format*('')</c>, <c>CDate</c>/<c>CBool</c>/<c>CSng</c>/<c>CDbl</c>
///     bounds and errors, and <c>Like</c> bracket-class edges.</item>
///   <item><c>evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb</c> (<c>71c347521d.a1</c>):
///     <c>DateSerial</c> proleptic Gregorian <c>1900-02-29</c> rollover &amp; negative OA serials, UTF-16 code-unit
///     <c>Len</c>/<c>Left</c>/<c>Mid</c>/<c>Right</c> on surrogate pairs, <c>StrConv</c> modes and invalid-flag errors,
///     and <c>WeekdayName</c>/<c>MonthName</c> bounds.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave166Track1ValuesCalcVbaAuditTests
{
    private const uint EnUsLcid = 1033;
    private static readonly ExpressionContext EnUsDbCtx = new(EnUsLcid, TextCompareMode.Database);
    private static readonly ExpressionContext EnUsBinCtx = new(EnUsLcid, TextCompareMode.Binary);

    private static NativeVariant R8(double v) => new() { Vt = (ushort)VarType.R8, Double = v };
    private static NativeVariant R4(float v) => new() { Vt = (ushort)VarType.R4, Int64 = (uint)BitConverter.SingleToInt32Bits(v) };
    private static NativeVariant I2(short v) => new() { Vt = (ushort)VarType.I2, Int64 = unchecked((ushort)v) };
    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };
    private static NativeVariant DateVar(double oa) => new() { Vt = (ushort)VarType.Date, Double = oa };
    private static NativeVariant NullVar() => new() { Vt = (ushort)VarType.Null };

    private static string FormatText(ScalarOutcome o)
    {
        try
        {
            Assert.True(o.Succeeded, $"Expected S_OK, got {o.Failure}");
            Assert.Equal((ushort)VarType.Bstr, o.Value.Vt);
            return new string(Bstrs.Chars(o.Value.Pointer));
        }
        finally
        {
            o.Clear();
        }
    }

    [Fact]
    public void NegativeZero_formatting_split_and_conversions_match_r_q95_call_24()
    {
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 call 24):
        // IEEE -0.0 preserves "-0" in Format(-0.0, 'General Number') and CStr(-0.0), while fixed/scientific masks
        // and FormatNumber/FormatCurrency/FormatPercent strip the negative sign.
        NativeVariant negZ = R8(-0.0);
        NativeVariant sngNegZ = R4(-0.0f);
        // Off Windows, ScalarFormat resolves lcid=0 to 1033 (en-US) via StandIns.Format.
        CultureInfo effectiveCulture = OperatingSystem.IsWindows() ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo("en-US");
        string decSep = effectiveCulture.NumberFormat.NumberDecimalSeparator;
        string zeroFixed = $"0{decSep}00";
        string zeroCur = 0.00m.ToString("C2", effectiveCulture);

        Assert.Equal("-0", FormatText(ScalarFormat.Format(default, negZ, "General Number", 1, 1)));
        Assert.Equal(zeroFixed, FormatText(ScalarFormat.Format(default, negZ, "0.00", 1, 1)));
        Assert.Equal(zeroFixed, FormatText(ScalarFormat.Format(default, negZ, "0.00;-0.00;0.00", 1, 1)));
        Assert.Equal($"0{decSep}00E+00", FormatText(ScalarFormat.Format(default, negZ, "0.00E+00", 1, 1)));
        Assert.Equal(zeroFixed, FormatText(ScalarFormat.FormatNumber(default, negZ, 2, -2, -2, -2)));
        Assert.Equal(zeroCur, FormatText(ScalarFormat.FormatCurrency(default, negZ, 2, -2, -2, -2)));
        Assert.Equal($"{zeroFixed}%", FormatText(ScalarFormat.FormatPercent(default, negZ, 2, -2, -2, -2)));
        Assert.Equal(zeroFixed, FormatText(ScalarFormat.Format(default, sngNegZ, "0.00", 1, 1)));
        Assert.Equal(zeroFixed, FormatText(ScalarFormat.FormatNumber(default, sngNegZ, 2, -2, -2, -2)));

        ScalarDescriptor cstrDesc = ScalarDescriptor.Unary(ScalarOperation.CStr, 1, OperandContract.Field(VarType.R8));
        Assert.Equal("-0", FormatText(ScalarKernel.Apply(cstrDesc, negZ, EnUsBinCtx)));

        // CSng(-0.0) preserves the negative-zero sign bit (r-q95 call 84 cs_nz returns -0.0 after DAO SQL VT_R8 widening;
        // ScalarKernel.CSng preserves -0.0f bit pattern 0x8000_0000 in VT_R4).
        ScalarDescriptor csngDesc = ScalarDescriptor.Unary(ScalarOperation.CSng, 2, OperandContract.Field(VarType.R8));
        ScalarOutcome csngOut = ScalarKernel.Apply(csngDesc, negZ, EnUsBinCtx);
        Assert.True(csngOut.Succeeded);
        Assert.Equal((ushort)VarType.R4, csngOut.Value.Vt);
        Assert.Equal(unchecked((int)0x8000_0000), (int)csngOut.Value.Int64);

        // Sgn(-0.0) = 0 (VT_I2) (sealed in evidence/r-expr-1/inv-number-conversion-financial #21 & r-expr-1b/num-abs-sgn-int-fix).
        ScalarDescriptor sgnDesc = ScalarDescriptor.Unary(ScalarOperation.Sgn, 3, OperandContract.Field(VarType.R8));
        ScalarOutcome sgnOut = ScalarKernel.Apply(sgnDesc, negZ, EnUsBinCtx);
        Assert.True(sgnOut.Succeeded);
        Assert.Equal((short)0, (short)sgnOut.Value.Int64);
    }

    [Fact]
    public void Format_half_away_from_zero_vs_conversion_bankers_rounding_match_r_q95_calls_30_84()
    {
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 30, 84):
        // Format/FormatNumber/FormatCurrency/FormatPercent round half away from zero, while CByte/CInt/CLng/CCur
        // use banker's rounding (round half to even); Round banker's rounding is sealed in r-expr-1b/conv-round-function-digits.
        // Off Windows, ScalarFormat resolves lcid=0 to 1033 (en-US) via StandIns.Format.
        CultureInfo effectiveCulture = OperatingSystem.IsWindows() ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo("en-US");
        string decSep = effectiveCulture.NumberFormat.NumberDecimalSeparator;

        Assert.Equal("3", FormatText(ScalarFormat.Format(default, R8(2.5), "0", 1, 1)));
        Assert.Equal("4", FormatText(ScalarFormat.Format(default, R8(3.5), "0", 1, 1)));
        Assert.Equal("-3", FormatText(ScalarFormat.Format(default, R8(-2.5), "0", 1, 1)));
        Assert.Equal("-4", FormatText(ScalarFormat.Format(default, R8(-3.5), "0", 1, 1)));
        Assert.Equal($"0{decSep}01", FormatText(ScalarFormat.Format(default, R8(0.005), "0.00", 1, 1)));
        Assert.Equal($"0{decSep}02", FormatText(ScalarFormat.Format(default, R8(0.015), "0.00", 1, 1)));
        Assert.Equal($"0{decSep}03", FormatText(ScalarFormat.Format(default, R8(0.025), "0.00", 1, 1)));
        Assert.Equal("3", FormatText(ScalarFormat.FormatNumber(default, R8(2.5), 0, -2, -2, -2)));
        Assert.Equal("4", FormatText(ScalarFormat.FormatNumber(default, R8(3.5), 0, -2, -2, -2)));
        Assert.Equal($"0{decSep}01", FormatText(ScalarFormat.FormatNumber(default, R8(0.005), 2, -2, -2, -2)));
        Assert.Equal($"0{decSep}02", FormatText(ScalarFormat.FormatNumber(default, R8(0.015), 2, -2, -2, -2)));
        Assert.Equal(0.01m.ToString("C2", effectiveCulture), FormatText(ScalarFormat.FormatCurrency(default, R8(0.005), 2, -2, -2, -2)));
        Assert.Equal(0.02m.ToString("C2", effectiveCulture), FormatText(ScalarFormat.FormatCurrency(default, R8(0.015), 2, -2, -2, -2)));
        Assert.Equal($"0{decSep}01%", FormatText(ScalarFormat.FormatPercent(default, R8(0.00005), 2, -2, -2, -2)));
        Assert.Equal($"0{decSep}02%", FormatText(ScalarFormat.FormatPercent(default, R8(0.00015), 2, -2, -2, -2)));

        // Scientific & date patterns (r-q95 call 36).
        Assert.Equal($"1{decSep}23E+03", FormatText(ScalarFormat.Format(default, R8(1234.5), "0.00E+00", 1, 1)));
        Assert.Equal($"1{decSep}23E03", FormatText(ScalarFormat.Format(default, R8(1234.5), "0.00E-00", 1, 1)));
        Assert.Equal($"1{decSep}23E-03", FormatText(ScalarFormat.Format(default, R8(0.001234), "0.00E+00", 1, 1)));
        Assert.Equal($"-1{decSep}23e+03", FormatText(ScalarFormat.Format(default, R8(-1234.5), "0.00e+00", 1, 1)));

        double dt = new DateTime(2026, 3, 15, 14, 5, 9).ToOADate();
        Assert.Equal("2026-03-15 14:05:09", FormatText(ScalarFormat.Format(default, DateVar(dt), "yyyy-mm-dd hh:nn:ss", 1, 1)));
        Assert.Equal("1", FormatText(ScalarFormat.Format(default, DateVar(dt), "q", 1, 1)));
        Assert.Equal("12", FormatText(ScalarFormat.Format(default, DateVar(dt), "ww", 1, 1)));
        Assert.Equal("74", FormatText(ScalarFormat.Format(default, DateVar(dt), "y", 1, 1)));
        Assert.Equal("1", FormatText(ScalarFormat.Format(default, DateVar(dt), "w", 1, 1)));
        Assert.Equal("14:05", FormatText(ScalarFormat.FormatDateTime(default, DateVar(dt), 4)));

        // Format*(Null) returns "" (VT_BSTR), while FormatNumber/Currency/Percent/DateTime('') fail 3464 (r-q95 calls 42..77).
        Assert.Equal("", FormatText(ScalarFormat.Format(default, NullVar(), "0.00", 1, 1)));
        Assert.Equal("", FormatText(ScalarFormat.FormatNumber(default, NullVar(), -1, -2, -2, -2)));
        Assert.Equal("", FormatText(ScalarFormat.FormatCurrency(default, NullVar(), -1, -2, -2, -2)));
        Assert.Equal("", FormatText(ScalarFormat.FormatPercent(default, NullVar(), -1, -2, -2, -2)));
        Assert.Equal("", FormatText(ScalarFormat.FormatDateTime(default, NullVar(), 0)));

        using OwnedVariant empty = OwnedVariant.FromText("");
        Assert.Equal("", FormatText(ScalarFormat.Format(default, *empty.Pointer, "0.00", 1, 1)));
        Assert.Equal("123", FormatText(ScalarFormat.Format(default, I4(123), "", 1, 1)));
        Assert.Equal(AceError.TypeMismatch, ScalarFormat.FormatNumber(default, *empty.Pointer, -1, -2, -2, -2).Failure.Number);
        Assert.Equal(AceError.TypeMismatch, ScalarFormat.FormatCurrency(default, *empty.Pointer, -1, -2, -2, -2).Failure.Number);
        Assert.Equal(AceError.TypeMismatch, ScalarFormat.FormatPercent(default, *empty.Pointer, -1, -2, -2, -2).Failure.Number);
        Assert.Equal(AceError.TypeMismatch, ScalarFormat.FormatDateTime(default, *empty.Pointer, 0).Failure.Number);

        // Banker's rounding in CByte, CInt, CLng, CCur (r-q95 call 84) and Round (evidence/r-expr-1b/conv-round-function-digits).
        ScalarDescriptor cbyteDesc = ScalarDescriptor.Unary(ScalarOperation.CByte, 1, OperandContract.Literal);
        ScalarDescriptor cintDesc = ScalarDescriptor.Unary(ScalarOperation.CInt, 2, OperandContract.Literal);
        ScalarDescriptor clngDesc = ScalarDescriptor.Unary(ScalarOperation.CLng, 3, OperandContract.Literal);
        ScalarDescriptor ccurDesc = ScalarDescriptor.Unary(ScalarOperation.CCur, 4, OperandContract.Literal);
        ScalarDescriptor roundDesc = ScalarDescriptor.Unary(ScalarOperation.Round, 5, OperandContract.Literal);

        Assert.Equal((short)2, (short)ScalarKernel.Apply(cbyteDesc, R8(2.5), EnUsBinCtx).Value.Int64);
        Assert.Equal((short)4, (short)ScalarKernel.Apply(cbyteDesc, R8(3.5), EnUsBinCtx).Value.Int64);
        Assert.Equal((short)255, (short)ScalarKernel.Apply(cbyteDesc, R8(255.4), EnUsBinCtx).Value.Int64);
        Assert.Equal((short)2, (short)ScalarKernel.Apply(cintDesc, R8(2.5), EnUsBinCtx).Value.Int64);
        Assert.Equal((short)4, (short)ScalarKernel.Apply(cintDesc, R8(3.5), EnUsBinCtx).Value.Int64);
        Assert.Equal(2, (int)ScalarKernel.Apply(clngDesc, R8(2.5), EnUsBinCtx).Value.Int64);
        Assert.Equal(4, (int)ScalarKernel.Apply(clngDesc, R8(3.5), EnUsBinCtx).Value.Int64);
        using OwnedVariant decHalfEven0 = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(0.00005m));
        using OwnedVariant decHalfEven2 = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(0.00015m));
        Assert.Equal(0L, ScalarKernel.Apply(ccurDesc, *decHalfEven0.Pointer, EnUsBinCtx).Value.Int64);
        Assert.Equal(2L, ScalarKernel.Apply(ccurDesc, *decHalfEven2.Pointer, EnUsBinCtx).Value.Int64);
        Assert.Equal(2.0, ScalarKernel.Apply(roundDesc, R8(2.5), EnUsBinCtx).Value.Double);
        Assert.Equal(4.0, ScalarKernel.Apply(roundDesc, R8(3.5), EnUsBinCtx).Value.Double);
    }

    [Fact]
    public void Conversions_bounds_and_errors_match_r_q95_calls_78_to_107()
    {
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 78..107)
        ScalarDescriptor cdateDesc = ScalarDescriptor.Unary(ScalarOperation.CDate, 1, OperandContract.Literal);
        ScalarDescriptor ccurDesc = ScalarDescriptor.Unary(ScalarOperation.CCur, 2, OperandContract.Literal);
        ScalarDescriptor cbyteDesc = ScalarDescriptor.Unary(ScalarOperation.CByte, 3, OperandContract.Literal);
        ScalarDescriptor cintDesc = ScalarDescriptor.Unary(ScalarOperation.CInt, 4, OperandContract.Literal);
        ScalarDescriptor clngDesc = ScalarDescriptor.Unary(ScalarOperation.CLng, 5, OperandContract.Literal);
        ScalarDescriptor csngDesc = ScalarDescriptor.Unary(ScalarOperation.CSng, 6, OperandContract.Literal);
        ScalarDescriptor cdblDesc = ScalarDescriptor.Unary(ScalarOperation.CDbl, 7, OperandContract.Literal);
        ScalarDescriptor cboolDesc = ScalarDescriptor.Unary(ScalarOperation.CBool, 8, OperandContract.Literal);
        ScalarDescriptor valDesc = ScalarDescriptor.Unary(ScalarOperation.Val, 9, OperandContract.Literal);

        Assert.Equal(-1.25, ScalarKernel.Apply(cdateDesc, R8(-1.25), EnUsBinCtx).Value.Double);
        Assert.Equal(-0.75, ScalarKernel.Apply(cdateDesc, R8(-0.75), EnUsBinCtx).Value.Double);
        Assert.Equal(-657434.0, ScalarKernel.Apply(cdateDesc, I4(-657434), EnUsBinCtx).Value.Double);
        Assert.Equal(2958465.0, ScalarKernel.Apply(cdateDesc, I4(2958465), EnUsBinCtx).Value.Double);

        Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(cdateDesc, I4(2958466), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(cdateDesc, I4(-657435), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.InvalidUseOfNull, ScalarKernel.Apply(cdateDesc, NullVar(), EnUsBinCtx).Failure.Number);
        using (OwnedVariant empty = OwnedVariant.FromText(""))
        {
            Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(cdateDesc, *empty.Pointer, EnUsBinCtx).Failure.Number);
        }

        Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(valDesc, NullVar(), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(ccurDesc, R8(1e15), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.InvalidUseOfNull, ScalarKernel.Apply(ccurDesc, NullVar(), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(cbyteDesc, I4(-1), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(cbyteDesc, I4(256), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(cbyteDesc, R8(255.5), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(cintDesc, I4(32768), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(cintDesc, I4(-32769), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(clngDesc, R8(2147483648.0), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.Overflow, ScalarKernel.Apply(csngDesc, R8(1e39), EnUsBinCtx).Failure.Number);

        using (OwnedVariant bad = OwnedVariant.FromText("bad"))
        {
            Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(cdblDesc, *bad.Pointer, EnUsBinCtx).Failure.Number);
            Assert.Equal(AceError.TypeMismatch, ScalarKernel.Apply(cboolDesc, *bad.Pointer, EnUsBinCtx).Failure.Number);
        }
        Assert.Equal(AceError.InvalidUseOfNull, ScalarKernel.Apply(cdblDesc, NullVar(), EnUsBinCtx).Failure.Number);
        Assert.Equal(AceError.InvalidUseOfNull, ScalarKernel.Apply(cboolDesc, NullVar(), EnUsBinCtx).Failure.Number);

        using (OwnedVariant tText = OwnedVariant.FromText("True"))
        using (OwnedVariant fText = OwnedVariant.FromText("False"))
        {
            Assert.Equal((short)-1, (short)ScalarKernel.Apply(cboolDesc, *tText.Pointer, EnUsBinCtx).Value.Int64);
            Assert.Equal((short)0, (short)ScalarKernel.Apply(cboolDesc, *fText.Pointer, EnUsBinCtx).Value.Int64);
        }
    }

    [Fact]
    public void LikePattern_and_Surrogate_UTF16_and_StrConv_and_DateSerial_match_r_q95_and_r_q96()
    {
        // 1. evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 call 108): Like edges
        ScalarDescriptor likeDesc = ScalarDescriptor.Binary(ScalarOperation.Like, 1, OperandContract.Literal, OperandContract.Literal);
        (string Subject, string Pattern, short Expected)[] likeCases =
        [
            ("m", "[a-z]", -1),
            ("M", "[a-z]", -1),
            ("5", "[a-z]", 0),
            ("5", "[!a-z]", -1),
            ("m", "[!a-z]", 0),
            ("#", "[#]", -1),
            ("5", "[#]", 0),
            ("*", "[*]", -1),
            ("x", "[*]", 0),
            ("", "[]", -1),
            ("a", "[]", 0),
            ("[]", "[]", 0),
            ("b", "[a-c]", -1),
            ("B", "[a-c]", -1),
            ("d", "[a-c]", 0),
            ("-", "[-a]", -1),
            ("a", "[a-]", -1),
        ];
        foreach ((string s, string p, short expected) in likeCases)
        {
            using OwnedVariant sv = OwnedVariant.FromText(s);
            using OwnedVariant pv = OwnedVariant.FromText(p);
            ScalarOutcome res = ScalarKernel.Match(likeDesc, *sv.Pointer, *pv.Pointer, EnUsDbCtx);
            Assert.True(res.Succeeded, $"'{s}' Like '{p}' failed: {res.Failure}");
            Assert.Equal(expected, (short)res.Value.Int64);
        }

        // 'a' Like '[z-a]' -> error 93 (Invalid pattern string), Null Like '*' -> 0, 'a' Like Null -> Null.
        using (OwnedVariant a = OwnedVariant.FromText("a"))
        using (OwnedVariant rev = OwnedVariant.FromText("[z-a]"))
        using (OwnedVariant star = OwnedVariant.FromText("*"))
        {
            ScalarOutcome revRes = ScalarKernel.Match(likeDesc, *a.Pointer, *rev.Pointer, EnUsDbCtx);
            Assert.False(revRes.Succeeded);
            Assert.Equal(AceError.InvalidPatternString, revRes.Failure.Number);

            ScalarOutcome nullStar = ScalarKernel.Match(likeDesc, NullVar(), *star.Pointer, EnUsDbCtx);
            Assert.True(nullStar.Succeeded);
            Assert.Equal((short)0, (short)nullStar.Value.Int64);

            ScalarOutcome aNull = ScalarKernel.Match(likeDesc, *a.Pointer, NullVar(), EnUsDbCtx);
            Assert.True(aNull.Succeeded);
            Assert.Equal((ushort)VarType.Null, aNull.Value.Vt);
        }

        // 2. evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb (71c347521d.a1 call 71):
        // UTF-16 code-unit semantics on surrogate pair "A\uD83D\uDE00B" (length 4).
        using (OwnedVariant surr = OwnedVariant.FromText("A\uD83D\uDE00B"))
        {
            ScalarDescriptor lenDesc = ScalarDescriptor.Unary(ScalarOperation.Len, 2, OperandContract.Field(VarType.Bstr));
            Assert.Equal(4, (int)ScalarKernel.Apply(lenDesc, *surr.Pointer, EnUsBinCtx).Value.Int64);

            ScalarDescriptor leftDesc = ScalarDescriptor.Binary(ScalarOperation.Left, 3, OperandContract.Field(VarType.Bstr), OperandContract.Literal);
            Assert.Equal("A\uD83D", FormatText(ScalarKernel.Apply(leftDesc, *surr.Pointer, I4(2), EnUsBinCtx)));

            ScalarDescriptor midDesc = ScalarDescriptor.Ternary(ScalarOperation.Mid, 4, OperandContract.Field(VarType.Bstr), OperandContract.Literal);
            Assert.Equal("\uD83D\uDE00", FormatText(ScalarKernel.Apply(midDesc, *surr.Pointer, I4(2), I4(2), EnUsBinCtx)));

            ScalarDescriptor rightDesc = ScalarDescriptor.Binary(ScalarOperation.Right, 5, OperandContract.Field(VarType.Bstr), OperandContract.Literal);
            Assert.Equal("\uDE00B", FormatText(ScalarKernel.Apply(rightDesc, *surr.Pointer, I4(2), EnUsBinCtx)));
        }

        // 3. r-q96 calls 83, 121..125: StrConv modes 1, 2, 3, 64, 128 and invalid flags 4, 8, 16, 32, -1 -> error 5.
        using (OwnedVariant hw = OwnedVariant.FromText("hello WORLD"))
        using (OwnedVariant hwDash = OwnedVariant.FromText("hello WORLD-test"))
        using (OwnedVariant ab = OwnedVariant.FromText("AB"))
        {
            Assert.Equal("HELLO WORLD", FormatText(ScalarFormat.StrConv(default, hw.Pointer->Pointer, 1, EnUsLcid, EnUsLcid)));
            Assert.Equal("hello world", FormatText(ScalarFormat.StrConv(default, hw.Pointer->Pointer, 2, EnUsLcid, EnUsLcid)));
            Assert.Equal("Hello World-test", FormatText(ScalarFormat.StrConv(default, hwDash.Pointer->Pointer, 3, EnUsLcid, EnUsLcid)));
            Assert.Equal("A\0B\0", FormatText(ScalarFormat.StrConv(default, ab.Pointer->Pointer, 64, EnUsLcid, EnUsLcid)));
            Assert.Equal("\u4241", FormatText(ScalarFormat.StrConv(default, ab.Pointer->Pointer, 128, EnUsLcid, EnUsLcid)));

            foreach (int badMode in new[] { 4, 8, 16, 32, -1 })
            {
                ScalarOutcome bad = ScalarFormat.StrConv(default, ab.Pointer->Pointer, badMode, EnUsLcid, EnUsLcid);
                Assert.False(bad.Succeeded);
                Assert.Equal(AceError.InvalidProcedureCall, bad.Failure.Number);
            }
        }

        // 4. r-q96 calls 39, 51, 52, 54, 55: DateSerial 1900-02-29 rollover, negative serials, WeekdayName/MonthName bounds.
        ScalarDescriptor dsDesc = ScalarDescriptor.Ternary(ScalarOperation.DateSerial, 6, OperandContract.Literal, OperandContract.Literal);
        Assert.Equal(36585.0, ScalarKernel.Apply(dsDesc, I2(2000), I2(2), I2(29), EnUsBinCtx).Value.Double);
        Assert.Equal(61.0, ScalarKernel.Apply(dsDesc, I2(1900), I2(2), I2(29), EnUsBinCtx).Value.Double);
        Assert.Equal(45351.0, ScalarKernel.Apply(dsDesc, I2(2024), I2(2), I2(29), EnUsBinCtx).Value.Double);
        Assert.Equal(45261.0, ScalarKernel.Apply(dsDesc, I2(2024), I2(0), I2(1), EnUsBinCtx).Value.Double);
        Assert.Equal(45657.0, ScalarKernel.Apply(dsDesc, I2(2024), I2(13), I2(0), EnUsBinCtx).Value.Double);
        Assert.Equal(45317.0, ScalarKernel.Apply(dsDesc, I2(2024), I2(2), I2(-5), EnUsBinCtx).Value.Double);
        Assert.Equal(-657434.0, ScalarKernel.Apply(dsDesc, I2(100), I2(1), I2(1), EnUsBinCtx).Value.Double);
        Assert.Equal(-1.0, ScalarKernel.Apply(dsDesc, I2(1899), I2(12), I2(29), EnUsBinCtx).Value.Double);

        Assert.Equal(AceError.InvalidProcedureCall, ScalarFormat.WeekdayName(default, 0, false, 1).Failure.Number);
        Assert.Equal(AceError.InvalidProcedureCall, ScalarFormat.WeekdayName(default, 8, false, 1).Failure.Number);
        Assert.Equal(AceError.InvalidProcedureCall, ScalarFormat.MonthName(default, 0, false).Failure.Number);
        Assert.Equal(AceError.InvalidProcedureCall, ScalarFormat.MonthName(default, 13, false).Failure.Number);
    }
}
