using System.Globalization;

using CalcDb.Foundation;

namespace CalcDb.Values.Scalar;

/// <summary>
/// The text, number and date functions and the Like operator that the Find criteria records use (W-06/restricted-scalar,
/// task x866; qualified.md "R-EXPR-1 EXPR-BIND, EXPR-INVENTORY (Find criteria)" and the PAT notes). Each answers what its
/// records and the VBA reference decide and names the rest.
/// </summary>
public static unsafe partial class ScalarKernel
{
    /// <summary>
    /// Like (II-10 §§16–18): Null when the subject is Null, except against the pattern <c>*</c> alone, which is False (PAT-06); a number or date subject matches through its text
    /// under the context's locale (Find <c>N Like '4*'</c> finds 40, <c>D Like '*2020*'</c> the 2020 dates); then the
    /// compiled pattern, whose failures are error 93 or a named case.
    /// </summary>
    public static ScalarOutcome Match(in ScalarDescriptor d, in NativeVariant subject, LikePattern pattern, ExpressionContext context)
    {
        fixed (NativeVariant* a = &subject)
        {
            return Match(d, a, pattern, context);
        }
    }

    /// <summary>Like with a pattern that is a value (not a constant of the expression): compiled for this call.</summary>
    public static ScalarOutcome Match(in ScalarDescriptor d, in NativeVariant subject, in NativeVariant pattern, ExpressionContext context)
    {
        fixed (NativeVariant* a = &subject)
        fixed (NativeVariant* p = &pattern)
        {
            if (Tag(p) == VarType.Null)
            {
                return Null();
            }
            NativeVariant text = default;
            try
            {
                if (TextOf(d, p, context, &text) is { } refused)
                {
                    return refused;
                }
                ReadOnlySpan<char> units = Tag(p) == VarType.Bstr ? Bstrs.Chars(p->Pointer) : Bstrs.Chars(text.Pointer);
                return Match(d, a, LikePattern.Compile(units, context.Ansi92Like), context);
            }
            finally
            {
                OleAut.VariantClear(&text);
            }
        }
    }

    private static ScalarOutcome Match(in ScalarDescriptor d, NativeVariant* a, LikePattern pattern, ExpressionContext c)
    {
        if (Tag(a) == VarType.Null)
        {
            return pattern.IsStarOnly ? Boolean(false) : Null();
        }
        if (Tag(a) == VarType.Bool)
        {
            // r-sql-13b/like-operand-types #85 (yn LIKE '-*' -> True rows), #95 (yn LIKE 'T*' -> empty),
            // and r-q52-ddl-make-domain/domain-all-scalar-dao-* #74 (False -> "0"):
            // LIKE converts Yes/No (VT_BOOL) subjects to "-1" or "0".
            ReadOnlySpan<char> boolUnits = (short)a->Int64 != 0 ? "-1".AsSpan() : "0".AsSpan();
            bool? boolMatched = pattern.Match(boolUnits, c, out NotModelledCase boolOpen, out bool boolFault);
            if (boolMatched is { } bm)
            {
                return Boolean(bm);
            }
            return boolFault ? Fail(d, AceError.InvalidPatternString) : Open(d, boolOpen);
        }
        NativeVariant text = default;
        try
        {
            if (TextOf(d, a, c, &text) is { } refused)
            {
                return refused;
            }
            ReadOnlySpan<char> units = Tag(a) == VarType.Bstr ? Bstrs.Chars(a->Pointer) : Bstrs.Chars(text.Pointer);
            bool? matched = pattern.Match(units, c, out NotModelledCase open, out bool fault);
            if (matched is { } m)
            {
                return Boolean(m);
            }
            return fault ? Fail(d, AceError.InvalidPatternString) : Open(d, open);
        }
        finally
        {
            OleAut.VariantClear(&text);
        }
    }

    /// <summary>
    /// UCase (Find <c>UCase(S) = 'ALPHA'</c>; <c>r-expr-1b/str-case-folding</c>): Null gives Null; text, or a number's or
    /// date's text form, in upper case. ASCII uses fast invariant folding; non-ASCII uses Windows <c>LCMapStringW</c>
    /// (LCMAP_UPPERCASE) matching <c>r-expr-1b/str-case-folding</c> (refusing as <see cref="NotModelledCase.NonAsciiCase"/>
    /// when the platform library is absent).
    /// </summary>
    private static ScalarOutcome UpperCase(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        if (Tag(a) == VarType.Null)
        {
            return Null();
        }
        NativeVariant text = default;
        try
        {
            if (TextOf(d, a, c, &text) is { } refused)
            {
                return refused;
            }
            ReadOnlySpan<char> units = Tag(a) == VarType.Bstr ? Bstrs.Chars(a->Pointer) : Bstrs.Chars(text.Pointer);
            if (!System.Text.Ascii.IsValid(units))
            {
                return ScalarFormat.TryMapCase(units, upper: true, c.Lcid, out nint mapped)
                    ? Bstr(mapped)
                    : Open(d, NotModelledCase.NonAsciiCase);
            }
            return Bstr(Bstrs.FromUnits(units.Length, units, static (span, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                {
                    span[i] = char.ToUpperInvariant(source[i]);
                }
            }));
        }
        finally
        {
            OleAut.VariantClear(&text);
        }
    }

    /// <summary>
    /// Chr (Find <c>Chr(97) &amp; 'lpha'</c>; <c>r-expr-1b/str-chr-asc-range</c>, <c>r-expr-1b/null-propagation-functions</c>):
    /// Null fails 3464; the code converts as a Long (halves to even); &lt; 0 or &gt; 255 fails 5; 0–127 gives one ASCII unit;
    /// 128–255 maps through Windows-1252 when the locale's ANSI code page is 1252 (other code pages name
    /// <see cref="NotModelledCase.ChrCodePage"/>).
    /// </summary>
    private static ScalarOutcome Character(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        if (Tag(a) == VarType.Null)
        {
            return Fail(d, AceError.TypeMismatch);
        }
        if (IntegerOf(d, a, c, VarType.I4, out int code) is { } refused)
        {
            return refused;
        }
        if (code is < 0 or > 255)
        {
            return Fail(d, AceError.InvalidProcedureCall);
        }
        if (code > 127)
        {
            if (!ScalarFormat.TryChrCp1252(code, c.Lcid, out char mapped))
            {
                return Open(d, NotModelledCase.ChrCodePage);
            }
            return Bstr(Bstrs.FromUnits(1, mapped, static (span, unit) => span[0] = unit));
        }
        return Bstr(Bstrs.FromUnits(1, (char)code, static (span, unit) => span[0] = unit));
    }

    /// <summary>
    /// Val (Find <c>N = Val('20')</c>; <c>r-expr-1b/null-propagation-functions</c> call 195,
    /// <c>r-expr-1b/conv-val-forms</c>, <c>r-expr-1b/meta-memo-functions</c> #201,
    /// <c>evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb</c> <c>fdba6a3bc4.a1</c> calls 113..189):
    /// Null fails 3464; blanks, tabs, line feeds, and carriage returns (<c>\r</c>) are removed, then the longest prefix
    /// that reads as a decimal number (an optional <c>+</c>/<c>-</c>, digits, a point, an E or D exponent) gives a Double
    /// (overflow fails 6); no such prefix or <c>-&amp;...</c> gives 0. Scanning stops as soon as the numeric prefix
    /// terminates so long trailing text (e.g. Memo values) does not trip the 256-unit numeric cap. Non-text values,
    /// radix forms (<c>&amp;H</c>, <c>&amp;O</c>, <c>&amp;X</c>), and <c>+&amp;...</c> fall back to
    /// <see cref="NotModelledCase.ValForm"/>.
    /// </summary>
    private static ScalarOutcome Value(in ScalarDescriptor d, NativeVariant* a)
    {
        VarType t = Tag(a);
        if (t == VarType.Null)
        {
            return Fail(d, AceError.TypeMismatch);
        }
        if (t != VarType.Bstr)
        {
            return Open(d, NotModelledCase.ValForm);
        }
        ReadOnlySpan<char> source = Bstrs.Chars(a->Pointer);
        const int MaxUnits = 256;
        Span<char> kept = stackalloc char[MaxUnits];
        int n = 0;
        int digits = 0;
        int mantissaEnd = 0;
        int expDigits = 0;
        // States: 0 = Start, 1 = MantissaInt, 2 = MantissaFrac, 3 = ExpSignOrDigit, 4 = ExpDigits.
        int state = 0;
        foreach (char ch in source)
        {
            if (ch is ' ' or '\t' or '\n' or '\r')
            {
                continue;
            }
            switch (state)
            {
                case 0:
                    if (ch == '&')
                    {
                        return Open(d, NotModelledCase.ValForm);
                    }
                    if (ch is '+' or '-')
                    {
                        kept[n++] = ch;
                        state = 1;
                    }
                    else if (ch == '.')
                    {
                        kept[n++] = '.';
                        state = 2;
                    }
                    else if (char.IsAsciiDigit(ch))
                    {
                        kept[n++] = ch;
                        digits++;
                        state = 1;
                    }
                    else
                    {
                        // r-expr-1b/meta-memo-functions (#201: SELECT Val(Mm) on 300-char non-numeric Memo -> 0.0):
                        // a leading character that cannot start a decimal number, sign, or radix prefix stops at 0.0.
                        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0 });
                    }
                    break;
                case 1:
                    if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        kept[n++] = ch;
                        digits++;
                    }
                    else if (ch == '.')
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        kept[n++] = '.';
                        state = 2;
                    }
                    else if (digits > 0 && ch is 'e' or 'E' or 'd' or 'D')
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        mantissaEnd = n;
                        kept[n++] = 'E';
                        state = 3;
                    }
                    else if (digits == 0 && ch == '&')
                    {
                        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 149):
                        // Val('-&HFF') = 0.0; unprobed '+&...' stays NotModelledCase.ValForm.
                        if (kept[0] == '-')
                        {
                            goto DoneScan;
                        }
                        return Open(d, NotModelledCase.ValForm);
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
                case 2:
                    if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        kept[n++] = ch;
                        digits++;
                    }
                    else if (digits > 0 && ch is 'e' or 'E' or 'd' or 'D')
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        mantissaEnd = n;
                        kept[n++] = 'E';
                        state = 3;
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
                case 3:
                    if (ch is '+' or '-')
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        kept[n++] = ch;
                        state = 4;
                    }
                    else if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        kept[n++] = ch;
                        expDigits++;
                        state = 4;
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
                default:
                    if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return Open(d, NotModelledCase.ValForm);
                        }
                        kept[n++] = ch;
                        expDigits++;
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
            }
        }
    DoneScan:
        if (digits == 0)
        {
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0 });
        }
        int parseEnd = state >= 3 && expDigits == 0 ? mantissaEnd : n;
        if (!double.TryParse(kept[..parseEnd], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || double.IsInfinity(value))
        {
            // r-expr-1b/conv-val-forms call 119 (Val('1E400') -> 6) and
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 189: Val('1e309') -> 6).
            return Fail(d, AceError.Overflow);
        }
        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = value });
    }

    /// <summary>
    /// The largest length ACE's Left, Right and Mid accept: a length above 2^30 − 1 fails 5 whatever the text, even an empty
    /// one (qualified.md "R-EXPR-1 EXPR-INVENTORY: length and start arguments of the text functions", card r-q4-values).
    /// </summary>
    private const int MaxTextLength = 1073741823;

    /// <summary>
    /// Left and Right (Find <c>S = Left('alphabet', 5)</c>; <c>r-expr-1b/null-propagation-functions</c> call 43;
    /// <c>qualified.md</c> optional arguments): Null count fails 3464; Null text gives Null; the count converts as a Long
    /// (beyond Long fails 6), a count below 0 or above <see cref="MaxTextLength"/> fails 5 for any text, and the first
    /// (last) units of the text, or of a number's or date's text form, are taken.
    /// </summary>
    private static ScalarOutcome EdgePart(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c)
    {
        if (Tag(b) == VarType.Null)
        {
            // r-expr-1b/null-propagation-functions call 43 &
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 17..20):
            // Left/Right with Null count (whether first arg is text or Null) fail 3464.
            return Fail(d, AceError.TypeMismatch);
        }
        if (Tag(a) == VarType.Null)
        {
            return Null();
        }
        if (IntegerOf(d, b, c, VarType.I4, out int count) is { } refusedCount)
        {
            return refusedCount;
        }
        if (count is < 0 or > MaxTextLength)
        {
            return Fail(d, AceError.InvalidProcedureCall);
        }
        return TakeUnits(d, a, c, d.Operation == ScalarOperation.Right ? -count : 0, count);
    }

    /// <summary>
    /// Mid (qualified.md EXPR-INVENTORY; <c>r-expr-1b/null-propagation-functions</c> call 51;
    /// <c>evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb</c> <c>fdba6a3bc4.a1</c> calls 21..23, 45..57):
    /// the start converts as a Long and must be 1 to 2^30 (0 and 1073741825 fail 5; a start past the text gives "");
    /// the optional length is bounded as in <see cref="EdgePart"/>. A Null start with 3-arg text/Null and non-Null length
    /// or 2-arg text fails 3464; Null text (including <c>Mid(Null, 1, Null)</c>) gives Null; a Null length with non-Null
    /// text fails 94; unrecorded Null combinations (<c>Mid(Null, Null)</c>, <c>Mid(..., Null, Null)</c>, non-Bstr 2-arg)
    /// stay <see cref="NotModelledCase.NullArgument"/>.
    /// </summary>
    private static ScalarOutcome MidPart(in ScalarDescriptor d, NativeVariant* a, NativeVariant* start, NativeVariant* length, ExpressionContext c)
    {
        if (Tag(start) == VarType.Null)
        {
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 22-23),
            // evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb (71c347521d.a1 call 112),
            // and r-expr-1/a-optional-arguments call 45:
            // 3-arg Mid(text-or-Null, Null, non-Null) and 2-arg Mid(Bstr, Null) fail 3464;
            // unrecorded Mid(Null, Null), Mid(..., Null, Null), and non-Bstr 2-arg Mid(x, Null) stay NotModelledCase.NullArgument.
            if ((length is not null && Tag(length) != VarType.Null && Tag(a) is VarType.Bstr or VarType.Null)
                || (length is null && Tag(a) == VarType.Bstr))
            {
                return Fail(d, AceError.TypeMismatch);
            }
            return Open(d, NotModelledCase.NullArgument);
        }
        if (Tag(a) == VarType.Null)
        {
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 45..57):
            // Mid(Null, 1, Null) short-circuits on Null first argument to VT_NULL (Field.Type 10).
            return Null();
        }
        if (length is not null && Tag(length) == VarType.Null)
        {
            // r-expr-1b/null-propagation-functions call 51 & fdba6a3bc4.a1 call 21: Mid('abc', 1, Null) fails 94.
            return Fail(d, AceError.InvalidUseOfNull);
        }
        if (IntegerOf(d, start, c, VarType.I4, out int from) is { } refusedStart)
        {
            return refusedStart;
        }
        int count = MaxTextLength;
        if (length is not null && IntegerOf(d, length, c, VarType.I4, out count) is { } refusedLength)
        {
            return refusedLength;
        }
        if (from is < 1 or > MaxTextLength + 1 || count is < 0 or > MaxTextLength)
        {
            return Fail(d, AceError.InvalidProcedureCall);
        }
        return TakeUnits(d, a, c, from - 1, count);
    }

    /// <summary>
    /// <paramref name="count"/> units of the text of <paramref name="a"/> from <paramref name="from"/>; a negative
    /// <paramref name="from"/> counts back from the end (Right takes the last <paramref name="count"/>).
    /// </summary>
    private static ScalarOutcome TakeUnits(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c, int from, int count)
    {
        NativeVariant text = default;
        try
        {
            if (TextOf(d, a, c, &text) is { } refused)
            {
                return refused;
            }
            ReadOnlySpan<char> units = Tag(a) == VarType.Bstr ? Bstrs.Chars(a->Pointer) : Bstrs.Chars(text.Pointer);
            int begin = from < 0 ? Math.Max(0, units.Length + from) : Math.Min(from, units.Length);
            ReadOnlySpan<char> part = units.Slice(begin, Math.Min(count, units.Length - begin));
            return Bstr(Bstrs.FromUnits(part.Length, part, static (span, source) => source.CopyTo(span)));
        }
        finally
        {
            OleAut.VariantClear(&text);
        }
    }

    /// <summary>
    /// DateSerial (Find <c>D = DateSerial(2020, 1, 15)</c>; <c>r-expr-1b/date-serial-edges</c>; the VBA reference):
    /// each part converts as an Integer (out of range fails 6); months and days beyond their ranges carry into the next
    /// unit, including valid carry-ins across year boundaries (e.g. <c>DateSerial(10000, 1, 0)</c> = 9999-12-31,
    /// <c>DateSerial(100, 0, 32)</c> = 0100-01-01). A year of 0–99 reads through the machine's two-digit year setting
    /// (<see cref="NotModelledCase.TwoDigitYear"/>), and a negative year or a result outside 0100-01-01..9999-12-31 is
    /// <see cref="NotModelledCase.DateOutOfRange"/>. Null in year, month, or day fails 3464
    /// (<c>r-expr-1b/null-propagation-functions</c> calls 231, 235;
    /// <c>evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb</c> <c>fdba6a3bc4.a1</c> call 44).
    /// </summary>
    private static ScalarOutcome DateSerial(in ScalarDescriptor d, NativeVariant* y, NativeVariant* m, NativeVariant* day, ExpressionContext c)
    {
        if (Tag(y) == VarType.Null || Tag(m) == VarType.Null || Tag(day) == VarType.Null)
        {
            // r-expr-1b/null-propagation-functions calls 231, 235 &
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 44):
            // DateSerial with Null in year, month, or day fails 3464.
            return Fail(d, AceError.TypeMismatch);
        }
        if (IntegerOf(d, y, c, VarType.I2, out int year) is { } refusedYear)
        {
            return refusedYear;
        }
        if (IntegerOf(d, m, c, VarType.I2, out int month) is { } refusedMonth)
        {
            return refusedMonth;
        }
        if (IntegerOf(d, day, c, VarType.I2, out int days) is { } refusedDay)
        {
            return refusedDay;
        }
        if (year is >= 0 and <= 99)
        {
            return Open(d, NotModelledCase.TwoDigitYear);
        }
        if (year < 0)
        {
            return Open(d, NotModelledCase.DateOutOfRange);
        }
        long months = ((long)year * 12L) + (month - 1);
        long y0 = months >= 0 ? months / 12L : ((months - 11L) / 12L);
        int m0 = (int)(months - (y0 * 12L)) + 1;
        // OLE Automation date 0 is 1899-12-30; valid OA bounds are 0100-01-01 (-657434) and 9999-12-31 (2958465)
        // (r-expr-1b/date-serial-edges calls 47, 55, 59, 67, 71, 111, 183..195).
        const long OaEpochDays = -25569L;
        const long MinOaDateDays = -657434L;
        const long MaxOaDateDays = 2958465L;
        long serialDays = DaysFromCivil(y0, m0, 1) - OaEpochDays + (days - 1);
        if (serialDays is < MinOaDateDays or > MaxOaDateDays)
        {
            return Open(d, NotModelledCase.DateOutOfRange);
        }
        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Date, Double = serialDays });
    }

    /// <summary>An argument as an Integer or Long through VariantChangeTypeEx (halves to even, out of range fails 6); null when it converted.</summary>
    private static ScalarOutcome? IntegerOf(in ScalarDescriptor d, NativeVariant* v, ExpressionContext c, VarType target, out int value)
    {
        value = 0;
        if (Admit(d, v) is { } refused)
        {
            return refused;
        }
        NativeVariant r = default;
        int hr = OleAut.VariantChangeTypeEx(&r, v, c.Lcid, 0, (ushort)target);
        if (hr < 0)
        {
            return Failure(d, hr);
        }
        value = target == VarType.I2 ? *(short*)&r.Int64 : *(int*)&r.Int64;
        return null;
    }

    private static long DaysFromCivil(long y, int m, int d)
    {
        y -= m <= 2 ? 1 : 0;
        long era = (y >= 0 ? y : y - 399) / 400;
        long yoe = y - (era * 400);
        long doy = ((153 * (m + (m > 2 ? -3 : 9))) + 2) / 5 + d - 1;
        long doe = (yoe * 365) + (yoe / 4) - (yoe / 100) + doy;
        return (era * 146097) + doe - 719468;
    }
}
