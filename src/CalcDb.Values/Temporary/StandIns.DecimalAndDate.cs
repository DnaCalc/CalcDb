// TEMPORARY (owner decision 2026-11-20, docs/work/oleaut32-usage.md "Temporary C# stand-ins"):
// Portable C# stand-ins for VarDecFromStr, VarBstrFromDec, VarUdateFromDate, and VarDateFromUdate.
// Every admitted case is verified byte-for-byte against Windows oleaut32.dll in StandInComparisonTests.
// Any unverified locale, flag, or edge case returns OleAut.NotAvailableOnPlatform.
using System.Globalization;
using System.Runtime.InteropServices;
using CalcDb.Foundation;

namespace CalcDb.Values.Temporary;

internal static unsafe partial class StandIns
{
    private const uint LcidEnUs = 0x0409;
    private const uint LcidInvariant = 0x007F;
    private const uint LcidNeutral = 0x0000;
    private const uint LcidUserDefault = 0x0400;

    private const int MinOaDays = -657434; // 0100-01-01
    private const int MaxOaDays = 2958465; // 9999-12-31
    private const int OaEpochDayNumber = 693593; // DateOnly(1899, 12, 30).DayNumber
    private const int SecondsPerDay = 86400;

    private static bool IsExplicitDotDecimalLocale(uint lcid) =>
        lcid is LcidEnUs or LcidInvariant or 0x1C09 or 0x0809;

    // ---- VarDecFromStr / VarBstrFromDec ---------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static int VarDecFromStr(char* text, uint lcid, uint flags, byte* decimalOut)
    {
        if (decimalOut is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (text is null)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        if (flags != 0 || !TryGetLocaleProfile(lcid, out LocaleProfile profile))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        ReadOnlySpan<char> span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text);
        int hr = ParseLocaleDecimal(span, in profile, out DecimalValue dv);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        WriteStandaloneDecimal(decimalOut, dv);
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int VarBstrFromDec(byte* decimalIn, uint lcid, uint flags, nint* bstr)
    {
        if (bstr is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *bstr = 0;
        if (decimalIn is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (flags != 0 || !TryGetLocaleProfile(lcid, out LocaleProfile profile))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        DecimalLayout dl = TargetDeclarations.WindowsX64.Decimal;
        byte scale = decimalIn[dl.ScaleOffset];
        byte sign = decimalIn[dl.SignOffset];
        if (scale > dl.MaxScale || (sign != 0 && sign != dl.NegativeSign))
        {
            return OleAut.E_INVALIDARG;
        }
        uint hi32 = *(uint*)(decimalIn + dl.High32Offset);
        ulong lo64 = *(ulong*)(decimalIn + dl.Low64Offset);
        string formatted = FormatDecimalWithSeparator(scale, sign == dl.NegativeSign, hi32, lo64, profile.DecimalSep);
        nint allocated = BstrOf(formatted);
        if (allocated == 0)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        *bstr = allocated;
        return OleAut.S_OK;
    }

    private static void WriteStandaloneDecimal(byte* dest, DecimalValue dv)
    {
        DecimalLayout dl = TargetDeclarations.WindowsX64.Decimal;
        // oleaut32 VarDecFromStr writes VT_DECIMAL (14) into the leading wReserved word.
        *(ushort*)dest = (ushort)VarType.Decimal;
        dest[dl.ScaleOffset] = dv.Scale;
        dest[dl.SignOffset] = dv.Negative ? dl.NegativeSign : (byte)0;
        *(uint*)(dest + dl.High32Offset) = dv.High32;
        *(ulong*)(dest + dl.Low64Offset) = dv.Low64;
    }

    internal static void WriteVariantDecimal(NativeVariant* dest, DecimalValue dv)
    {
        *dest = default;
        byte* b = (byte*)dest;
        DecimalLayout dl = TargetDeclarations.WindowsX64.Decimal;
        b[dl.ScaleOffset] = dv.Scale;
        b[dl.SignOffset] = dv.Negative ? dl.NegativeSign : (byte)0;
        *(uint*)(b + dl.High32Offset) = dv.High32;
        *(ulong*)(b + dl.Low64Offset) = dv.Low64;
        dest->Vt = (ushort)VarType.Decimal;
    }

    internal static DecimalValue ReadVariantDecimal(NativeVariant* src)
    {
        byte* b = (byte*)src;
        DecimalLayout dl = TargetDeclarations.WindowsX64.Decimal;
        return new DecimalValue(
            b[dl.ScaleOffset],
            b[dl.SignOffset] == dl.NegativeSign,
            *(uint*)(b + dl.High32Offset),
            *(ulong*)(b + dl.Low64Offset));
    }

    internal static bool IsValidDecimal(NativeVariant* src)
    {
        byte* b = (byte*)src;
        DecimalLayout dl = TargetDeclarations.WindowsX64.Decimal;
        byte scale = b[dl.ScaleOffset];
        byte sign = b[dl.SignOffset];
        return scale <= dl.MaxScale && (sign == 0 || sign == dl.NegativeSign);
    }

    /// <summary>
    /// Formats a DECIMAL matching oleaut32 <c>VarBstrFromDec</c> under <paramref name="decSep"/>:
    /// trims trailing fractional zeros after the decimal point, emits a leading '0' for |x| &lt; 1, and emits
    /// "0" (no minus sign) when the 96-bit magnitude is zero.
    /// </summary>
    internal static string FormatDecimalWithSeparator(byte scale, bool negative, uint hi32, ulong lo64, char decSep)
    {
        if (hi32 == 0 && lo64 == 0)
        {
            return "0";
        }
        // Build base-10 digits of the 96-bit magnitude (at most 29 digits) from least to most significant.
        Span<char> digits = stackalloc char[32];
        int digitCount = 0;
        UInt128 mag = ((UInt128)hi32 << 64) | lo64;
        while (mag != 0)
        {
            UInt128 q = mag / 10;
            uint rem = (uint)(mag - (q * 10));
            digits[digitCount++] = (char)('0' + rem);
            mag = q;
        }
        // Reverse digits into chronological order.
        digits[..digitCount].Reverse();

        // Trim trailing fractional zeros (oleaut32 VarBstrFromDec normalizes trailing zeros).
        int effectiveScale = scale;
        while (effectiveScale > 0 && digitCount > 0 && digits[digitCount - 1] == '0')
        {
            digitCount--;
            effectiveScale--;
        }
        if (digitCount == 0)
        {
            return "0";
        }

        Span<char> buf = stackalloc char[64];
        int pos = 0;
        if (negative)
        {
            buf[pos++] = '-';
        }
        if (effectiveScale == 0)
        {
            digits[..digitCount].CopyTo(buf[pos..]);
            pos += digitCount;
        }
        else if (digitCount <= effectiveScale)
        {
            buf[pos++] = '0';
            buf[pos++] = decSep;
            int leadingZeros = effectiveScale - digitCount;
            for (int i = 0; i < leadingZeros; i++)
            {
                buf[pos++] = '0';
            }
            digits[..digitCount].CopyTo(buf[pos..]);
            pos += digitCount;
        }
        else
        {
            int intLen = digitCount - effectiveScale;
            digits[..intLen].CopyTo(buf[pos..]);
            pos += intLen;
            buf[pos++] = decSep;
            digits[intLen..digitCount].CopyTo(buf[pos..]);
            pos += effectiveScale;
        }
        return new string(buf[..pos]);
    }

    internal static int ParseLocaleDecimal(ReadOnlySpan<char> input, in LocaleProfile profile, out DecimalValue result)
    {
        ReadOnlySpan<char> trimmed = TrimOleSpaces(input);
        if (!trimmed.IsEmpty)
        {
            if (TryParseOleRadix(trimmed, out uint radixBits, out int radixHr))
            {
                result = DecimalValue.FromDecimal(unchecked((int)radixBits));
                return OleAut.S_OK;
            }
            if (radixHr != OleAut.DISP_E_TYPEMISMATCH)
            {
                result = default;
                return radixHr;
            }
        }
        if (profile.DecimalSep == '.'
            && profile.GroupSep == ','
            && !profile.AllowAsciiSpaceGroupSep
            && (profile.CurrencySymbol.Length == 0 || !input.Contains(profile.CurrencySymbol, StringComparison.OrdinalIgnoreCase)))
        {
            return ParseInvariantDecimal(input, out result);
        }
        result = default;
        int bufCap = Math.Max(16, input.Length + 2);
        char[]? rented = bufCap > 128 ? System.Buffers.ArrayPool<char>.Shared.Rent(bufCap) : null;
        Span<char> normBuf = rented is not null ? rented.AsSpan(0, bufCap) : stackalloc char[Math.Min(bufCap, 128)];
        try
        {
            if (!TryParseOleNumberText(input, in profile, allowBoolKeywords: false, normBuf, out ParsedNumber parsed, out int hr))
            {
                return hr;
            }
            return ParseInvariantDecimal(normBuf[..parsed.NormalizedLength], out result);
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Parses a decimal string under en-US / invariant dot-decimal grammar matching oleaut32 <c>VarDecFromStr</c>.
    /// Strips trailing fractional zeros on non-zero values (while preserving explicit scale on zero), handles optional
    /// leading/trailing sign, parentheses, thousands commas, and scientific notation, and rounds half-to-even when
    /// fractional precision exceeds 96 bits or scale 28.
    /// </summary>
    private static int ParseInvariantDecimal(ReadOnlySpan<char> input, out DecimalValue result)
    {
        result = default;
        int i = 0;
        int len = input.Length;
        while (i < len && IsOleSpace(input[i]))
        {
            i++;
        }
        if (i == len)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        bool negative = false;
        bool hasLeadingSign = false;
        bool hasOpenParen = false;
        if (input[i] == '(')
        {
            negative = true;
            hasLeadingSign = true;
            hasOpenParen = true;
            i++;
        }
        else if (input[i] == '-')
        {
            negative = true;
            hasLeadingSign = true;
            i++;
        }
        else if (input[i] == '+')
        {
            hasLeadingSign = true;
            i++;
        }

        // Skip spaces after leading sign only if oleaut32 permits them (we handle plain sign+number; spaces after sign tested).
        while (i < len && IsOleSpace(input[i]))
        {
            i++;
        }

        // Collect significant digits (skipping leading zeros once tracked, keeping scale).
        Span<byte> sigDigits = stackalloc byte[64];
        int sigCount = 0;
        bool anyDigit = false;
        bool seenDot = false;
        int fracDigits = 0;
        int extraIntZeros = 0; // trailing zeros past sigDigits buffer in integer part
        bool truncatedNonZero = false;
        byte roundDigit = 0;
        bool hasRoundDigit = false;
        int digitsDroppedAfterScale = 0;

        while (i < len)
        {
            char c = input[i];
            if (c is >= '0' and <= '9')
            {
                anyDigit = true;
                byte d = (byte)(c - '0');
                if (seenDot)
                {
                    fracDigits++;
                }
                if (sigCount == 0 && d == 0)
                {
                    // Leading zero — only contributes to fracDigits (scale).
                }
                else if (sigCount < sigDigits.Length)
                {
                    sigDigits[sigCount++] = d;
                }
                else
                {
                    if (!seenDot)
                    {
                        extraIntZeros++;
                    }
                    else
                    {
                        digitsDroppedAfterScale++;
                    }
                    if (!hasRoundDigit)
                    {
                        roundDigit = d;
                        hasRoundDigit = true;
                    }
                    else if (d != 0)
                    {
                        truncatedNonZero = true;
                    }
                }
                i++;
            }
            else if (c == '.' && !seenDot)
            {
                seenDot = true;
                i++;
            }
            else if (c == ',' && anyDigit)
            {
                i++;
            }
            else
            {
                break;
            }
        }

        if (!anyDigit)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        // Optional exponent (e/E/d/D [+/-] digits).
        int exp = 0;
        if (i < len && input[i] is 'e' or 'E' or 'd' or 'D')
        {
            int expStart = i;
            i++;
            bool expNeg = false;
            if (i < len && (input[i] == '-' || input[i] == '+'))
            {
                expNeg = input[i] == '-';
                i++;
            }
            bool anyExpDigit = false;
            int expVal = 0;
            while (i < len && input[i] is >= '0' and <= '9')
            {
                anyExpDigit = true;
                if (expVal < 100000)
                {
                    expVal = (expVal * 10) + (input[i] - '0');
                }
                i++;
            }
            if (!anyExpDigit)
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            exp = expNeg ? -expVal : expVal;
            _ = expStart;
        }

        // Trailing spaces and optional closing paren or trailing sign.
        while (i < len && IsOleSpace(input[i]))
        {
            i++;
        }
        if (hasOpenParen)
        {
            if (i >= len || input[i] != ')')
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            i++;
            while (i < len && IsOleSpace(input[i]))
            {
                i++;
            }
        }
        else if (i < len && !hasLeadingSign && (input[i] == '-' || input[i] == '+'))
        {
            negative = input[i] == '-';
            i++;
            while (i < len && IsOleSpace(input[i]))
            {
                i++;
            }
        }
        if (i != len)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        // Handle exact zero.
        if (sigCount == 0)
        {
            int zeroScale = fracDigits - exp;
            if (zeroScale < 0)
            {
                zeroScale = 0;
            }
            else if (zeroScale > 28)
            {
                zeroScale = 28;
            }
            result = new DecimalValue((byte)zeroScale, negative, 0, 0);
            return OleAut.S_OK;
        }

        // Value is: (sigDigits[0..sigCount]) * 10^(extraIntZeros + exp - (fracDigits - digitsDroppedAfterScale))
        // Note: decimalScale = (fracDigits - digitsDroppedAfterScale) - extraIntZeros - exp
        int scale = (fracDigits - digitsDroppedAfterScale) - extraIntZeros - exp;

        // First, if scale < 0, we need to multiply by 10^(-scale), i.e. append zeros.
        // We track exact 96-bit magnitude in UInt128 (max = 2^96 - 1 = 79228162514264337593543950335).
        UInt128 max96 = ((UInt128)uint.MaxValue << 64) | ulong.MaxValue;

        // Reduce sigCount if sigCount > 29 or scale > 28, applying half-to-even rounding.
        int keep = sigCount;
        // If scale > 28, we must drop at least (scale - 28) digits from the right.
        if (scale > 28)
        {
            int drop = scale - 28;
            if (drop > keep)
            {
                // Underflows to zero with scale 28 (or check half-way if drop == keep).
                // Note: if drop == keep, the first digit sigDigits[0] is the rounding digit!
                // Handle uniformly below.
            }
            if (drop >= keep + 1)
            {
                // Underflow past scale 28 yields 0 with scale 0 (verified via VarDecFromStr("1e-30")).
                result = new DecimalValue(0, negative, 0, 0);
                return OleAut.S_OK;
            }
            bool sticky = truncatedNonZero || (hasRoundDigit && roundDigit != 0);
            for (int k = keep - drop + 1; k < keep; k++)
            {
                if (sigDigits[k] != 0)
                {
                    sticky = true;
                }
            }
            byte rd = sigDigits[keep - drop];
            keep -= drop;
            scale = 28;
            hasRoundDigit = true;
            roundDigit = rd;
            truncatedNonZero = sticky;
        }

        // Build UInt128 from sigDigits[0..keep], stopping and rounding if adding another digit exceeds max96.
        UInt128 acc = 0;
        int built = 0;
        while (built < keep)
        {
            UInt128 next = (acc * 10) + sigDigits[built];
            if (next > max96)
            {
                // Overflow of 96 bits: only valid if we still have scale > 0 to reduce!
                int remaining = keep - built;
                if (scale < remaining)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                bool sticky = truncatedNonZero || (hasRoundDigit && roundDigit != 0);
                for (int k = built + 1; k < keep; k++)
                {
                    if (sigDigits[k] != 0)
                    {
                        sticky = true;
                    }
                }
                roundDigit = sigDigits[built];
                hasRoundDigit = true;
                truncatedNonZero = sticky;
                scale -= remaining;
                keep = built;
                break;
            }
            acc = next;
            built++;
        }

        // Apply half-to-even rounding if digits were dropped.
        if (hasRoundDigit)
        {
            bool roundUp = roundDigit > 5 || (roundDigit == 5 && (truncatedNonZero || (acc & 1) != 0));
            if (roundUp)
            {
                if (acc == max96)
                {
                    if (scale == 0)
                    {
                        return OleAut.DISP_E_OVERFLOW;
                    }
                    acc = (acc / 10) + 1; // 7922816251426433759354395033.6 -> 7922816251426433759354395034
                    scale--;
                }
                else
                {
                    acc++;
                }
            }
        }

        // If scale < 0, multiply by 10^(-scale).
        while (scale < 0)
        {
            if (acc > max96 / 10)
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            acc *= 10;
            scale++;
        }

        // oleaut32 VarDecFromStr strips trailing fractional zeros for non-zero decimals (e.g. "123.450" -> scale 2).
        while (scale > 0 && acc != 0 && (acc % 10) == 0)
        {
            acc /= 10;
            scale--;
        }

        result = new DecimalValue((byte)scale, negative, (uint)(acc >> 64), (ulong)acc);
        return OleAut.S_OK;
    }

    private static bool IsOleSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\v' or '\f';

    // ---- VarUdateFromDate / VarDateFromUdate ----------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static int VarUdateFromDate(double dateIn, uint flags, OleUDate* udateOut) =>
        VarUdateFromDateCore(dateIn, flags, udateOut);

    internal static int VarUdateFromDateCore(double dateIn, uint flags, OleUDate* udateOut)
    {
        if (udateOut is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (flags != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (double.IsNaN(dateIn))
        {
            // oleaut32 performs unchecked float-to-int conversion on NaN; refuse rather than emulate undefined bits.
            return OleAut.NotAvailableOnPlatform;
        }
        if (!double.IsFinite(dateIn))
        {
            return OleAut.E_INVALIDARG;
        }

        // OLE Automation DATE: integer part (truncated toward zero) is days since 1899-12-30;
        // fractional part magnitude is positive time-of-day (even for negative dates).
        double whole = Math.Truncate(dateIn);
        if (whole < MinOaDays || whole > MaxOaDays)
        {
            return OleAut.E_INVALIDARG;
        }
        int days = (int)whole;
        double frac = Math.Abs(dateIn - whole);

        // oleaut32 rounds time-of-day to the nearest second; on the maximum day (9999-12-31) it clamps at 23:59:59.
        int totalSeconds = (int)Math.Floor((frac * SecondsPerDay) + 0.5);
        if (totalSeconds >= SecondsPerDay)
        {
            if (days == MaxOaDays)
            {
                totalSeconds = SecondsPerDay - 1;
            }
            else
            {
                totalSeconds -= SecondsPerDay;
                days++;
            }
        }

        DateOnly d = DateOnly.FromDayNumber(OaEpochDayNumber + days);
        int hour = totalSeconds / 3600;
        int rem = totalSeconds % 3600;
        int minute = rem / 60;
        int second = rem % 60;

        *udateOut = new OleUDate
        {
            St = new OleSystemTime
            {
                Year = (ushort)d.Year,
                Month = (ushort)d.Month,
                DayOfWeek = (ushort)d.DayOfWeek,
                Day = (ushort)d.Day,
                Hour = (ushort)hour,
                Minute = (ushort)minute,
                Second = (ushort)second,
                Milliseconds = 0,
            },
            DayOfYear = (ushort)d.DayOfYear,
        };
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int VarDateFromUdate(OleUDate* udateIn, uint flags, double* dateOut)
    {
        if (udateIn is null || dateOut is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (flags != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        OleSystemTime st = udateIn->St;
        int year = st.Year;
        int month = st.Month;
        int day = st.Day;
        int hour = st.Hour;
        int minute = st.Minute;
        int second = st.Second;

        // Two-digit years (0..99) depend on the Windows regional TwoDigitYearMax setting (e.g. 2049 vs 2029);
        // refuse with NotAvailableOnPlatform rather than approximate a host-dependent pivot.
        if (year < 100)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (year > 9999)
        {
            return OleAut.E_INVALIDARG;
        }

        // Normalize month (1-based) with rollover into year.
        int monthZero = month - 1;
        int yearDelta = Math.DivRem(monthZero, 12, out int normMonthZero);
        if (normMonthZero < 0)
        {
            normMonthZero += 12;
            yearDelta--;
        }
        year += yearDelta;
        month = normMonthZero + 1;
        if (year < 1 || year > 9999)
        {
            return OleAut.E_INVALIDARG;
        }

        // Normalize time-of-day seconds with rollover into days.
        long totalSeconds = (hour * 3600L) + (minute * 60L) + second;
        long extraDays = Math.DivRem(totalSeconds, SecondsPerDay, out long remSec);
        if (remSec < 0)
        {
            remSec += SecondsPerDay;
            extraDays--;
        }

        // Compute day number starting from (year, month, 1) + (day - 1) + extraDays.
        long dayNum = new DateOnly(year, month, 1).DayNumber + (day - 1L) + extraDays;
        long oaDays = dayNum - OaEpochDayNumber;
        if (oaDays < MinOaDays || oaDays > MaxOaDays)
        {
            return OleAut.E_INVALIDARG;
        }

        double frac = remSec / (double)SecondsPerDay;
        *dateOut = oaDays < 0 ? oaDays - frac : oaDays + frac;
        return OleAut.S_OK;
    }
}
