// TEMPORARY (owner decision 2026-11-20, docs/work/oleaut32-usage.md "Temporary C# stand-ins"):
// Portable C# stand-ins for VarAdd, VarSub, VarMul, VarDiv, VarIdiv, VarMod, VarPow,
// VarNeg, VarAbs, VarInt, VarFix, and VarRound. Every admitted type/value combination is
// verified byte-for-byte against Windows oleaut32.dll in StandInComparisonTests.
// Unverified types, flags, or edge cases return OleAut.NotAvailableOnPlatform.
using System.Globalization;
using System.Runtime.InteropServices;
using CalcDb.Foundation;

namespace CalcDb.Values.Temporary;

internal static unsafe partial class StandIns
{
    private const double MinOaDateExclusive = -657435.0;
    private const double MaxOaDateExclusive = 2958466.0;
    // 2^96 (exact in IEEE-754 Single and Double): oleaut32 VarDecFromR4/VarDecFromR8 overflow at |x| >= 2^96.
    private const double DecimalOverflowLimit = 79228162514264337593543950336.0;
    // oleaut32 VarI8FromR8 / VarI8FromR4 (and VarIdiv/VarMod I8 float rounding) accept only [-2^62, +2^62).
    private const double MinOleI8FromDouble = -4611686018427387904.0;
    private const double MaxOleI8FromDoubleExclusive = 4611686018427387904.0;

    private enum BinaryOp
    {
        Add,
        Sub,
        Mul,
        Div,
    }

    // ---- Binary entry points --------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static int VarAdd(NativeVariant* left, NativeVariant* right, NativeVariant* result) =>
        EvalAddSubMul(BinaryOp.Add, left, right, result);

    [UnmanagedCallersOnly]
    private static int VarSub(NativeVariant* left, NativeVariant* right, NativeVariant* result) =>
        EvalAddSubMul(BinaryOp.Sub, left, right, result);

    [UnmanagedCallersOnly]
    private static int VarMul(NativeVariant* left, NativeVariant* right, NativeVariant* result) =>
        EvalAddSubMul(BinaryOp.Mul, left, right, result);

    [UnmanagedCallersOnly]
    private static int VarDiv(NativeVariant* left, NativeVariant* right, NativeVariant* result) =>
        EvalDiv(left, right, result);

    [UnmanagedCallersOnly]
    private static int VarIdiv(NativeVariant* left, NativeVariant* right, NativeVariant* result) =>
        EvalIdivOrMod(isMod: false, left, right, result);

    [UnmanagedCallersOnly]
    private static int VarMod(NativeVariant* left, NativeVariant* right, NativeVariant* result) =>
        EvalIdivOrMod(isMod: true, left, right, result);

    [UnmanagedCallersOnly]
    private static int VarPow(NativeVariant* left, NativeVariant* right, NativeVariant* result) =>
        EvalPow(left, right, result);

    // ---- Unary entry points ---------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static int VarNeg(NativeVariant* input, NativeVariant* result) => EvalNeg(input, result);

    [UnmanagedCallersOnly]
    private static int VarAbs(NativeVariant* input, NativeVariant* result) => EvalAbs(input, result);

    [UnmanagedCallersOnly]
    private static int VarInt(NativeVariant* input, NativeVariant* result) => EvalIntOrFix(isFloor: true, input, result);

    [UnmanagedCallersOnly]
    private static int VarFix(NativeVariant* input, NativeVariant* result) => EvalIntOrFix(isFloor: false, input, result);

    [UnmanagedCallersOnly]
    private static int VarRound(NativeVariant* input, int decimals, NativeVariant* result) => EvalRound(input, decimals, result);

    // ---- Common validation & result storage -----------------------------------------------------------------------------

    private static int ValidateOne(NativeVariant* input, out VarType vt)
    {
        vt = (VarType)input->Vt;
        if (IsKnownInvalidVarType(vt))
        {
            return OleAut.DISP_E_BADVARTYPE;
        }
        if (!IsSupportedScalarVarType(vt))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (vt == VarType.Decimal && !IsValidDecimal(input))
        {
            return OleAut.E_INVALIDARG;
        }
        return OleAut.S_OK;
    }

    private static int ValidateTwo(NativeVariant* left, NativeVariant* right, NativeVariant* result, out VarType lt, out VarType rt)
    {
        lt = default;
        rt = default;
        if (left is null || right is null || result is null)
        {
            return OleAut.E_INVALIDARG;
        }
        int hr = ValidateOne(left, out lt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        return ValidateOne(right, out rt);
    }

    private static int CommitResult(NativeVariant* dest, in NativeVariant value)
    {
        int clear = Clear(dest);
        if (clear != OleAut.S_OK)
        {
            if ((VarType)value.Vt == VarType.Bstr)
            {
                FreeBstr(value.Pointer);
            }
            return clear;
        }
        *dest = value;
        return OleAut.S_OK;
    }

    private static NativeVariant MakeNull() => new() { Vt = (ushort)VarType.Null };
    private static NativeVariant MakeUI1(byte v) { NativeVariant r = default; r.Vt = (ushort)VarType.UI1; *(byte*)&r.Int64 = v; return r; }
    private static NativeVariant MakeI2(short v) { NativeVariant r = default; r.Vt = (ushort)VarType.I2; *(short*)&r.Int64 = v; return r; }
    private static NativeVariant MakeI4(int v) { NativeVariant r = default; r.Vt = (ushort)VarType.I4; *(int*)&r.Int64 = v; return r; }
    private static NativeVariant MakeI8(long v) => new() { Vt = (ushort)VarType.I8, Int64 = v };
    private static NativeVariant MakeR4(float v) { NativeVariant r = default; r.Vt = (ushort)VarType.R4; *(float*)&r.Int64 = v; return r; }
    private static NativeVariant MakeR8(double v) => new() { Vt = (ushort)VarType.R8, Double = v };
    private static NativeVariant MakeCy(long scaled) => new() { Vt = (ushort)VarType.Currency, Int64 = scaled };
    private static NativeVariant MakeDate(double oaDate) => new() { Vt = (ushort)VarType.Date, Double = oaDate };
    private static NativeVariant MakeDecimal(decimal v)
    {
        NativeVariant r = default;
        WriteVariantDecimal(&r, DecimalValue.FromDecimal(v));
        return r;
    }

    /// <summary>
    /// Validates that <paramref name="text"/> is an unambiguous locale-independent ASCII numeric literal
    /// (outer OLE whitespace + optional leading sign + digits/dot/scientific exponent) or an unmistakable
    /// non-numeric pure-alpha rejection (excluding boolean words "True"/"False" which may parse in some paths).
    /// Locale-dependent forms (commas, currency, parens, trailing sign, internal whitespace) return NotAvailableOnPlatform.
    /// </summary>
    private static bool TryCheckUnambiguousAsciiNumeric(ReadOnlySpan<char> text, out ReadOnlySpan<char> trimmed, out int hr)
    {
        int start = 0;
        int end = text.Length;
        while (start < end && IsOleSpace(text[start]))
        {
            start++;
        }
        while (end > start && IsOleSpace(text[end - 1]))
        {
            end--;
        }
        trimmed = text[start..end];
        if (trimmed.IsEmpty)
        {
            hr = OleAut.DISP_E_TYPEMISMATCH;
            return false;
        }
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (!((c is >= '0' and <= '9') || c is '+' or '-' or '.' or 'e' or 'E'))
            {
                if (c == ':' || IsUnambiguousNonNumericAsciiWord(trimmed))
                {
                    hr = OleAut.DISP_E_TYPEMISMATCH;
                    return false;
                }
                hr = OleAut.NotAvailableOnPlatform;
                return false;
            }
            // Sign is only valid at index 0 or after 'e'/'E'. An internal sign followed by digits (e.g. "2024-03-05")
            // or a non-numeric ASCII word (e.g. "e--") is a TypeMismatch; a trailing sign on digits (e.g. "42-")
            // is locale-dependent grammar and stays NotAvailableOnPlatform.
            if ((c is '+' or '-') && i > 0 && trimmed[i - 1] is not ('e' or 'E'))
            {
                hr = (i < trimmed.Length - 1 || IsUnambiguousNonNumericAsciiWord(trimmed))
                    ? OleAut.DISP_E_TYPEMISMATCH
                    : OleAut.NotAvailableOnPlatform;
                return false;
            }
        }
        hr = OleAut.S_OK;
        return true;
    }

    private static bool TryParseInvariantDouble(ReadOnlySpan<char> text, out double value, out int hr)
    {
        value = 0;
        if (!TryCheckUnambiguousAsciiNumeric(text, out ReadOnlySpan<char> trimmed, out hr))
        {
            return false;
        }
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            hr = OleAut.DISP_E_TYPEMISMATCH;
            return false;
        }
        if (!double.IsFinite(value))
        {
            hr = OleAut.DISP_E_OVERFLOW;
            return false;
        }
        return true;
    }

    /// <summary>
    /// True for ASCII strings made solely of letters plus optional hyphens/underscores (at least one letter, no digits)
    /// other than the boolean literals "True"/"False" (which oleaut32 VarIdiv/VarMod accept as -1/0).
    /// </summary>
    private static bool IsUnambiguousNonNumericAsciiWord(ReadOnlySpan<char> s)
    {
        bool hasLetter = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z'))
            {
                hasLetter = true;
            }
            else if (c is not ('-' or '_'))
            {
                return false;
            }
        }
        return hasLetter
            && !s.Equals("true", StringComparison.OrdinalIgnoreCase)
            && !s.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadAsDouble(NativeVariant* v, VarType vt, out double value, out int hr)
    {
        hr = OleAut.S_OK;
        switch (vt)
        {
            case VarType.Empty:
                value = 0.0;
                return true;
            case VarType.UI1:
                value = *(byte*)&v->Int64;
                return true;
            case VarType.I2 or VarType.Bool:
                value = *(short*)&v->Int64;
                return true;
            case VarType.I4:
                value = *(int*)&v->Int64;
                return true;
            case VarType.I8:
                value = (double)v->Int64;
                return true;
            case VarType.R4:
                value = *(float*)&v->Int64;
                return true;
            case VarType.R8 or VarType.Date:
                value = v->Double;
                return true;
            case VarType.Currency:
                value = v->Int64 / 10000.0;
                return true;
            case VarType.Decimal:
                value = (double)ReadVariantDecimal(v).ToDecimal();
                return true;
            case VarType.Bstr:
                return TryParseInvariantDouble(BstrSpan(v->Pointer), out value, out hr);
            default:
                value = 0;
                hr = OleAut.NotAvailableOnPlatform;
                return false;
        }
    }

    private static bool TryReadAsDecimal(NativeVariant* v, VarType vt, out decimal value, out int hr)
    {
        hr = OleAut.S_OK;
        switch (vt)
        {
            case VarType.Empty:
                value = 0m;
                return true;
            case VarType.UI1:
                value = *(byte*)&v->Int64;
                return true;
            case VarType.I2 or VarType.Bool:
                value = *(short*)&v->Int64;
                return true;
            case VarType.I4:
                value = *(int*)&v->Int64;
                return true;
            case VarType.I8:
                value = v->Int64;
                return true;
            case VarType.Currency:
                // oleaut32 VarDecFromCy preserves scale 4 (e.g. CY 2.5 -> DECIMAL 2.5000).
                value = CurrencyToExactScale4Decimal(v->Int64);
                return true;
            case VarType.Decimal:
                value = ReadVariantDecimal(v).ToDecimal();
                return true;
            case VarType.R4:
            {
                float f = *(float*)&v->Int64;
                if (!TrySingleToDecimalValue(f, out DecimalValue parsedDec, out hr))
                {
                    value = 0m;
                    return false;
                }
                value = parsedDec.ToDecimal();
                return true;
            }
            case VarType.R8 or VarType.Date:
            {
                double d = v->Double;
                if (!TryDoubleToDecimalValue(d, out DecimalValue parsedDec, out hr))
                {
                    value = 0m;
                    return false;
                }
                value = parsedDec.ToDecimal();
                return true;
            }
            case VarType.Bstr:
            {
                if (!TryCheckUnambiguousAsciiNumeric(BstrSpan(v->Pointer), out ReadOnlySpan<char> trimmed, out hr))
                {
                    value = 0m;
                    return false;
                }
                int parseHr = ParseInvariantDecimal(trimmed, out DecimalValue dv);
                if (parseHr != OleAut.S_OK)
                {
                    value = 0m;
                    hr = parseHr;
                    return false;
                }
                value = dv.ToDecimal();
                return true;
            }
            default:
                value = 0m;
                hr = OleAut.NotAvailableOnPlatform;
                return false;
        }
    }

    internal static bool TrySingleToDecimalValue(float f, out DecimalValue value, out int hr)
    {
        if (!float.IsFinite(f) || MathF.Abs(f) >= (float)DecimalOverflowLimit)
        {
            value = default;
            hr = OleAut.DISP_E_OVERFLOW;
            return false;
        }
        if (f == 0f)
        {
            value = default;
            hr = OleAut.S_OK;
            return true;
        }
        // oleaut32 VarDecFromR4 rounds to 7 significant decimal digits and trims trailing zeros,
        // except below 1E-22 where scale 28 leaves <= 7 digits and oleaut32 rounds the exact binary float value.
        Span<char> buf = stackalloc char[32];
        string format = MathF.Abs(f) < 1e-22f ? "G9" : "G7";
        if (!f.TryFormat(buf, out int written, format, CultureInfo.InvariantCulture))
        {
            value = default;
            hr = OleAut.DISP_E_OVERFLOW;
            return false;
        }
        int phr = ParseInvariantDecimal(buf[..written], out DecimalValue parsedDec);
        if (phr != OleAut.S_OK)
        {
            value = default;
            hr = phr;
            return false;
        }
        if (MathF.Abs(f) >= 1e-22f
            && parsedDec.High32 == 0 && parsedDec.Low64 == 1 && parsedDec.Scale is > 0 and < 28
            && Math.Abs((double)f) * DecimalDoublePow10[parsedDec.Scale] < 1.0)
        {
            // oleaut32 VarDecFromR4 keeps one trailing zero when 7-digit rounding carries 9.999999xE-(k+1) -> 10 * 10^-(k+1).
            parsedDec = new DecimalValue((byte)(parsedDec.Scale + 1), parsedDec.Negative, 0, 10);
        }
        value = parsedDec.High32 == 0 && parsedDec.Low64 == 0 ? default : parsedDec;
        hr = OleAut.S_OK;
        return true;
    }

    internal static bool TryDoubleToDecimalValue(double d, out DecimalValue value, out int hr)
    {
        if (!double.IsFinite(d) || Math.Abs(d) >= DecimalOverflowLimit)
        {
            value = default;
            hr = OleAut.DISP_E_OVERFLOW;
            return false;
        }
        if (d == 0.0)
        {
            value = default;
            hr = OleAut.S_OK;
            return true;
        }
        // oleaut32 VarDecFromR8 rounds to 15 significant decimal digits and trims trailing zeros.
        Span<char> buf = stackalloc char[40];
        if (!d.TryFormat(buf, out int written, "G15", CultureInfo.InvariantCulture))
        {
            value = default;
            hr = OleAut.DISP_E_OVERFLOW;
            return false;
        }
        int phr = ParseInvariantDecimal(buf[..written], out DecimalValue parsedDec);
        if (phr != OleAut.S_OK)
        {
            value = default;
            hr = phr;
            return false;
        }
        value = parsedDec.High32 == 0 && parsedDec.Low64 == 0 ? default : parsedDec;
        hr = OleAut.S_OK;
        return true;
    }

    private static bool TryReadAsCurrency(NativeVariant* v, VarType vt, out long scaled, out int hr)
    {
        hr = OleAut.S_OK;
        switch (vt)
        {
            case VarType.Empty:
                scaled = 0;
                return true;
            case VarType.Currency:
                scaled = v->Int64;
                return true;
            case VarType.UI1:
                scaled = *(byte*)&v->Int64 * 10000L;
                return true;
            case VarType.I2 or VarType.Bool:
                scaled = *(short*)&v->Int64 * 10000L;
                return true;
            case VarType.I4:
                scaled = *(int*)&v->Int64 * 10000L;
                return true;
            case VarType.I8:
                Int128 wide = (Int128)v->Int64 * 10000;
                if (wide < long.MinValue || wide > long.MaxValue)
                {
                    scaled = 0;
                    hr = OleAut.DISP_E_OVERFLOW;
                    return false;
                }
                scaled = (long)wide;
                return true;
            case VarType.R4 or VarType.R8 or VarType.Date:
                if (!TryReadAsDouble(v, vt, out double d, out hr))
                {
                    scaled = 0;
                    return false;
                }
                return DoubleToCurrency(d, out scaled, out hr);
            case VarType.Decimal:
                return DecimalToCurrency(ReadVariantDecimal(v).ToDecimal(), out scaled, out hr);
            case VarType.Bstr:
                {
                    if (!TryCheckUnambiguousAsciiNumeric(BstrSpan(v->Pointer), out ReadOnlySpan<char> trimmed, out hr))
                    {
                        scaled = 0;
                        return false;
                    }
                    int parseHr = ParseInvariantDecimal(trimmed, out DecimalValue dv);
                    if (parseHr != OleAut.S_OK)
                    {
                        scaled = 0;
                        hr = parseHr;
                        return false;
                    }
                    return DecimalToCurrency(dv.ToDecimal(), out scaled, out hr);
                }
            default:
                scaled = 0;
                hr = OleAut.NotAvailableOnPlatform;
                return false;
        }
    }

    private static bool DecimalToCurrency(decimal value, out long scaled, out int hr)
    {
        try
        {
            decimal s = Math.Round(value * 10000m, MidpointRounding.ToEven);
            if (s < long.MinValue || s > long.MaxValue)
            {
                scaled = 0;
                hr = OleAut.DISP_E_OVERFLOW;
                return false;
            }
            scaled = (long)s;
            hr = OleAut.S_OK;
            return true;
        }
        catch (OverflowException)
        {
            scaled = 0;
            hr = OleAut.DISP_E_OVERFLOW;
            return false;
        }
    }

    private static bool DoubleToCurrency(double value, out long scaled, out int hr)
    {
        double s = Math.Round(value * 10000.0, MidpointRounding.ToEven);
        if (!(s >= long.MinValue && s < 9223372036854775807.0))
        {
            scaled = 0;
            hr = OleAut.DISP_E_OVERFLOW;
            return false;
        }
        scaled = (long)s;
        hr = OleAut.S_OK;
        return true;
    }

    // ---- VarAdd / VarSub / VarMul ---------------------------------------------------------------------------------------

    private static int EvalAddSubMul(BinaryOp op, NativeVariant* left, NativeVariant* right, NativeVariant* result)
    {
        int hr = ValidateTwo(left, right, result, out VarType lt, out VarType rt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }

        // VarAdd: Null propagates even against BSTR; VarSub/VarMul convert BSTR operands before Null propagation.
        if (op != BinaryOp.Add && (lt == VarType.Null || rt == VarType.Null))
        {
            if (lt == VarType.Bstr && !TryParseInvariantDouble(BstrSpan(left->Pointer), out _, out hr))
            {
                return hr;
            }
            if (rt == VarType.Bstr && !TryParseInvariantDouble(BstrSpan(right->Pointer), out _, out hr))
            {
                return hr;
            }
        }
        if (lt == VarType.Null || rt == VarType.Null)
        {
            return CommitResult(result, MakeNull());
        }

        // VarAdd string concatenation: BSTR + BSTR, BSTR + Empty, Empty + BSTR.
        if (op == BinaryOp.Add)
        {
            if (lt == VarType.Bstr && rt == VarType.Bstr)
            {
                ReadOnlySpan<char> sa = BstrSpan(left->Pointer);
                ReadOnlySpan<char> sb = BstrSpan(right->Pointer);
                nint concat = ConcatBstrs(sa, sb);
                if (concat == 0)
                {
                    return OleAut.E_OUTOFMEMORY;
                }
                return CommitResult(result, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = concat });
            }
            if (lt == VarType.Bstr && rt == VarType.Empty)
            {
                nint copy = left->Pointer == 0 ? BstrOf(default) : CopyBstr(left->Pointer);
                if (copy == 0)
                {
                    return OleAut.E_OUTOFMEMORY;
                }
                return CommitResult(result, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy });
            }
            if (lt == VarType.Empty && rt == VarType.Bstr)
            {
                nint copy = right->Pointer == 0 ? BstrOf(default) : CopyBstr(right->Pointer);
                if (copy == 0)
                {
                    return OleAut.E_OUTOFMEMORY;
                }
                return CommitResult(result, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy });
            }
        }

        // Empty op Empty -> I2 0
        if (lt == VarType.Empty && rt == VarType.Empty)
        {
            return CommitResult(result, MakeI2(0));
        }

        // Decimal wins over every non-Null numeric/Date/Currency/BSTR type.
        if (lt == VarType.Decimal || rt == VarType.Decimal)
        {
            if (op == BinaryOp.Mul && (lt == VarType.Empty || rt == VarType.Empty))
            {
                // oleaut32 VarMul(Empty, Decimal) / VarMul(Decimal, Empty) yields DECIMAL 0 with scale 0.
                return CommitResult(result, MakeDecimal(0m));
            }
            if (!TryReadAsDecimal(left, lt, out decimal da, out hr) || !TryReadAsDecimal(right, rt, out decimal db, out hr))
            {
                return hr;
            }
            try
            {
                decimal res = op switch
                {
                    BinaryOp.Add => da + db,
                    BinaryOp.Sub => da - db,
                    _ => da * db,
                };
                return CommitResult(result, MakeDecimal(res));
            }
            catch (OverflowException)
            {
                return OleAut.DISP_E_OVERFLOW;
            }
        }

        // Date arithmetic for Add/Sub (Mul with Date promotes to R8).
        if ((lt == VarType.Date || rt == VarType.Date) && op is BinaryOp.Add or BinaryOp.Sub)
        {
            if (!TryReadAsDouble(left, lt, out double da, out hr) || !TryReadAsDouble(right, rt, out double db, out hr))
            {
                return hr;
            }
            double res = op == BinaryOp.Add ? da + db : (lt == VarType.Empty ? -db : da - db);
            if (!double.IsFinite(res))
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            // Date - Date yields R8 in oleaut32; Date +/- non-Date or Date + Date yields Date while in valid OA Date range, else widens to R8.
            bool dateResult = !(op == BinaryOp.Sub && lt == VarType.Date && rt == VarType.Date)
                && res > MinOaDateExclusive && res < MaxOaDateExclusive;
            return CommitResult(result, dateResult ? MakeDate(res) : MakeR8(res));
        }

        // Currency (beats BSTR for Add/Sub/Mul; Decimal and Date Add/Sub already handled above):
        if (lt == VarType.Currency || rt == VarType.Currency)
        {
            if (op is BinaryOp.Add or BinaryOp.Sub)
            {
                if (!TryReadAsCurrency(left, lt, out long ca, out hr) || !TryReadAsCurrency(right, rt, out long cb, out hr))
                {
                    return hr;
                }
                Int128 sum = op == BinaryOp.Add ? (Int128)ca + cb : (Int128)ca - cb;
                if (sum < long.MinValue || sum > long.MaxValue)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                return CommitResult(result, MakeCy((long)sum));
            }
            // Multiply with Currency:
            if (lt == VarType.Currency && rt == VarType.Currency)
            {
                // CY * CY: (ca * cb) / 10000 with half-to-even rounding.
                Int128 prod = (Int128)left->Int64 * right->Int64;
                if (!TryScaleDownInt128(prod, 10000, out long scaled))
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                return CommitResult(result, MakeCy(scaled));
            }
            VarType other = lt == VarType.Currency ? rt : lt;
            if (other is VarType.R4 or VarType.R8 or VarType.Date or VarType.Bstr)
            {
                if (!TryReadAsDouble(left, lt, out double da, out hr) || !TryReadAsDouble(right, rt, out double db, out hr))
                {
                    return hr;
                }
                return CommitDoubleOp(BinaryOp.Mul, da, db, result);
            }
            long cyVal = lt == VarType.Currency ? left->Int64 : right->Int64;
            long intVal = lt == VarType.Currency ? ReadInt64Scalar(right, rt) : ReadInt64Scalar(left, lt);
            Int128 p = (Int128)cyVal * intVal;
            if (p < long.MinValue || p > long.MaxValue)
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            return CommitResult(result, MakeCy((long)p));
        }

        // BSTR (with non-BSTR for Add, or any operand for Sub/Mul) -> R8.
        if (lt == VarType.Bstr || rt == VarType.Bstr)
        {
            if (!TryReadAsDouble(left, lt, out double da, out hr) || !TryReadAsDouble(right, rt, out double db, out hr))
            {
                return hr;
            }
            if (op == BinaryOp.Mul && (lt == VarType.Empty || rt == VarType.Empty))
            {
                return CommitResult(result, MakeR8(0.0));
            }
            return CommitDoubleOp(op, da, db, result, leftEmpty: lt == VarType.Empty);
        }

        // R8 (or Date under Mul): R8 result.
        if (lt is VarType.R8 or VarType.Date || rt is VarType.R8 or VarType.Date)
        {
            if (op == BinaryOp.Mul && (lt == VarType.Empty || rt == VarType.Empty))
            {
                return CommitResult(result, MakeR8(0.0));
            }
            TryReadAsDouble(left, lt, out double da, out _);
            TryReadAsDouble(right, rt, out double db, out _);
            return CommitDoubleOp(op, da, db, result, leftEmpty: lt == VarType.Empty);
        }

        // R4: R4 with I4 or I8 widens to R8; R4 with R4/I2/UI1/Bool/Empty stays R4 (widening to R8 on float overflow).
        if (lt == VarType.R4 || rt == VarType.R4)
        {
            if (lt is VarType.I4 or VarType.I8 || rt is VarType.I4 or VarType.I8)
            {
                TryReadAsDouble(left, lt, out double da, out _);
                TryReadAsDouble(right, rt, out double db, out _);
                return CommitDoubleOp(op, da, db, result);
            }
            if (op == BinaryOp.Mul && (lt == VarType.Empty || rt == VarType.Empty))
            {
                return CommitResult(result, MakeR4(0.0f));
            }
            TryReadAsDouble(left, lt, out double fa, out _);
            TryReadAsDouble(right, rt, out double fb, out _);
            double res = op switch
            {
                BinaryOp.Add => fa + fb,
                BinaryOp.Sub => lt == VarType.Empty ? -fb : fa - fb,
                _ => fa * fb,
            };
            if (!double.IsFinite(res))
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            if (Math.Abs(res) > float.MaxValue)
            {
                return CommitResult(result, MakeR8(res));
            }
            return CommitResult(result, MakeR4((float)res));
        }

        // Integral family: UI1, I2, Bool, I4, I8, Empty.
        // Determine base integer result type:
        // - UI1 op UI1 -> UI1 (overflow -> I2)
        // - I8 present -> I8 (overflow -> R8)
        // - I4 present -> I4 (overflow -> R8)
        // - otherwise (I2, Bool, UI1+Empty, UI1+I2, UI1+Bool, Empty+I2, etc.):
        //   Note: UI1 op Empty -> UI1!
        long la = ReadInt64Scalar(left, lt);
        long lb = ReadInt64Scalar(right, rt);
        Int128 exact = op switch
        {
            BinaryOp.Add => (Int128)la + lb,
            BinaryOp.Sub => (Int128)la - lb,
            _ => (Int128)la * lb,
        };

        if (lt == VarType.I8 || rt == VarType.I8)
        {
            if (op == BinaryOp.Mul)
            {
                // oleaut32 VarMul checks the double product against [(double)long.MinValue, (double)long.MaxValue]
                // (i.e. [-2^63, +2^63], since (double)long.MaxValue rounds to +2^63) and performs unchecked 64-bit
                // multiplication when in range (e.g. (1L << 62) * 2 wraps to VT_I8 long.MinValue, matching
                // r-def-expr-sql/expr-bigint-stored-arith #765/#770).
                double dblProd = (double)la * (double)lb;
                if (dblProd >= -9223372036854775808.0 && dblProd <= 9223372036854775808.0)
                {
                    return CommitResult(result, MakeI8(unchecked(la * lb)));
                }
                return CommitResult(result, MakeR8(dblProd));
            }
            if (exact >= long.MinValue && exact <= long.MaxValue)
            {
                return CommitResult(result, MakeI8((long)exact));
            }
            return CommitResult(result, MakeR8((double)exact));
        }
        if (lt == VarType.I4 || rt == VarType.I4)
        {
            if (exact >= int.MinValue && exact <= int.MaxValue)
            {
                return CommitResult(result, MakeI4((int)exact));
            }
            return CommitResult(result, MakeR8((double)exact));
        }
        if ((lt == VarType.UI1 && rt is VarType.UI1 or VarType.Empty) || (rt == VarType.UI1 && lt == VarType.Empty))
        {
            if (exact >= byte.MinValue && exact <= byte.MaxValue)
            {
                return CommitResult(result, MakeUI1((byte)exact));
            }
            if (exact >= short.MinValue && exact <= short.MaxValue)
            {
                return CommitResult(result, MakeI2((short)exact));
            }
            return CommitResult(result, MakeI4((int)exact));
        }
        // Remaining: I2 / Bool / UI1 mixed with I2/Bool/Empty -> I2, widen to I4 on overflow.
        if (exact >= short.MinValue && exact <= short.MaxValue)
        {
            return CommitResult(result, MakeI2((short)exact));
        }
        return CommitResult(result, MakeI4((int)exact));
    }

    private static decimal CurrencyToExactScale4Decimal(long scaled)
    {
        bool negative = scaled < 0;
        ulong mag = negative ? unchecked((ulong)(-scaled)) : (ulong)scaled;
        return new DecimalValue(4, negative, 0, mag).ToDecimal();
    }

    private static int CommitDoubleOp(BinaryOp op, double da, double db, NativeVariant* result, bool leftEmpty = false)
    {
        double res = op switch
        {
            BinaryOp.Add => da + db,
            BinaryOp.Sub => leftEmpty ? -db : da - db,
            BinaryOp.Mul => da * db,
            _ => da / db,
        };
        if (!double.IsFinite(res))
        {
            return OleAut.DISP_E_OVERFLOW;
        }
        return CommitResult(result, MakeR8(res));
    }

    private static nint ConcatBstrs(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        long totalLong = (long)left.Length + right.Length;
        if (totalLong > (int.MaxValue - 16) / 2)
        {
            return 0;
        }
        int totalChars = (int)totalLong;
        uint byteLen = (uint)totalChars * 2;
        byte* block = (byte*)NativeMemory.Alloc(byteLen + 6);
        *(uint*)block = byteLen;
        Span<char> dest = new(block + 4, totalChars);
        left.CopyTo(dest);
        right.CopyTo(dest[left.Length..]);
        *(char*)(block + 4 + byteLen) = '\0';
        return (nint)(block + 4);
    }

    private static bool TryScaleDownInt128(Int128 value, int divisor, out long result)
    {
        Int128 q = value / divisor;
        Int128 rem = value % divisor;
        Int128 absRem = rem < 0 ? -rem : rem;
        int half = divisor / 2;
        if (absRem > half || (absRem == half && (q & 1) != 0))
        {
            q += rem > 0 ? 1 : -1;
        }
        if (q < long.MinValue || q > long.MaxValue)
        {
            result = 0;
            return false;
        }
        result = (long)q;
        return true;
    }

    // ---- VarDiv ---------------------------------------------------------------------------------------------------------

    private static int EvalDiv(NativeVariant* left, NativeVariant* right, NativeVariant* result)
    {
        int hr = ValidateTwo(left, right, result, out VarType lt, out VarType rt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        // oleaut32 converts BSTR operands before Null propagation in VarDiv.
        if (lt == VarType.Null || rt == VarType.Null)
        {
            if (lt == VarType.Bstr && !TryParseInvariantDouble(BstrSpan(left->Pointer), out _, out hr))
            {
                return hr;
            }
            if (rt == VarType.Bstr && !TryParseInvariantDouble(BstrSpan(right->Pointer), out _, out hr))
            {
                return hr;
            }
            return CommitResult(result, MakeNull());
        }

        // Decimal division when either operand is Decimal: oleaut32 always returns DISP_E_DIVBYZERO for zero divisor (including 0 / 0).
        if (lt == VarType.Decimal || rt == VarType.Decimal)
        {
            if (!TryReadAsDecimal(left, lt, out decimal da, out hr) || !TryReadAsDecimal(right, rt, out decimal db, out hr))
            {
                return hr;
            }
            if (db == 0m)
            {
                return OleAut.DISP_E_DIVBYZERO;
            }
            try
            {
                decimal q = NormalizeDecimalTrailingZeros(da / db);
                return CommitResult(result, MakeDecimal(q));
            }
            catch (OverflowException)
            {
                return OleAut.DISP_E_OVERFLOW;
            }
        }

        if (!TryReadAsDouble(left, lt, out double a, out hr) || !TryReadAsDouble(right, rt, out double b, out hr))
        {
            return hr;
        }
        if (b == 0.0)
        {
            if (rt == VarType.Empty && lt is VarType.R4 or VarType.R8 or VarType.Date or VarType.Bstr)
            {
                return OleAut.DISP_E_DIVBYZERO;
            }
            return a == 0.0 ? OleAut.DISP_E_OVERFLOW : OleAut.DISP_E_DIVBYZERO;
        }

        // Single with {Empty, UI1, I2, Bool, R4} yields Single (widening to Double on float overflow).
        if ((lt == VarType.R4 && (rt == VarType.R4 || IsSmallIntOrEmpty(rt)))
            || (rt == VarType.R4 && IsSmallIntOrEmpty(lt)))
        {
            double q = a / b;
            if (!double.IsFinite(q))
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            if (Math.Abs(q) > float.MaxValue)
            {
                return CommitResult(result, MakeR8(q));
            }
            return CommitResult(result, MakeR4((float)q));
        }

        double quot = a / b;
        if (!double.IsFinite(quot))
        {
            return OleAut.DISP_E_OVERFLOW;
        }
        return CommitResult(result, MakeR8(quot));
    }

    private static decimal NormalizeDecimalTrailingZeros(decimal value)
    {
        DecimalValue dv = DecimalValue.FromDecimal(value);
        if (dv.High32 == 0 && dv.Low64 == 0)
        {
            return 0m;
        }
        UInt128 mag = ((UInt128)dv.High32 << 64) | dv.Low64;
        byte scale = dv.Scale;
        while (scale > 0 && (mag % 10) == 0)
        {
            mag /= 10;
            scale--;
        }
        return new DecimalValue(scale, dv.Negative, (uint)(mag >> 64), (ulong)mag).ToDecimal();
    }

    // ---- VarIdiv / VarMod -----------------------------------------------------------------------------------------------

    private static int EvalIdivOrMod(bool isMod, NativeVariant* left, NativeVariant* right, NativeVariant* result)
    {
        int hr = ValidateTwo(left, right, result, out VarType lt, out VarType rt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        // oleaut32 converts non-Null operands to integer BEFORE propagating Null in VarIdiv/VarMod.
        if (lt == VarType.Null || rt == VarType.Null)
        {
            bool use64 = lt == VarType.I8 || rt == VarType.I8;
            if (lt != VarType.Null)
            {
                bool ok = use64 ? TryRoundToInt64(left, lt, out _, out hr) : TryRoundToInt32(left, lt, out _, out hr);
                if (!ok)
                {
                    return hr;
                }
            }
            if (rt != VarType.Null)
            {
                bool ok = use64 ? TryRoundToInt64(right, rt, out _, out hr) : TryRoundToInt32(right, rt, out _, out hr);
                if (!ok)
                {
                    return hr;
                }
            }
            return CommitResult(result, MakeNull());
        }

        // If either operand is I8, oleaut32 evaluates in 64-bit integer space.
        if (lt == VarType.I8 || rt == VarType.I8)
        {
            if (!TryRoundToInt64(left, lt, out long la, out hr) || !TryRoundToInt64(right, rt, out long lb, out hr))
            {
                return hr;
            }
            if (lb == 0)
            {
                return OleAut.DISP_E_DIVBYZERO;
            }
            if (!isMod && la == long.MinValue && lb == -1)
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            long val = isMod ? (la == long.MinValue && lb == -1 ? 0 : la % lb) : la / lb;
            return CommitResult(result, MakeI8(val));
        }

        if (!TryRoundToInt32(left, lt, out int ia, out hr) || !TryRoundToInt32(right, rt, out int ib, out hr))
        {
            return hr;
        }
        if (ib == 0)
        {
            return OleAut.DISP_E_DIVBYZERO;
        }
        if (!isMod && ia == int.MinValue && ib == -1)
        {
            return OleAut.DISP_E_OVERFLOW;
        }
        int res = isMod ? (ia == int.MinValue && ib == -1 ? 0 : ia % ib) : ia / ib;

        // Result type: UI1 only when BOTH operands are UI1; I2 when both in {Empty, UI1, I2, Bool} and fits I2; else I4.
        if (lt == VarType.UI1 && rt == VarType.UI1)
        {
            return CommitResult(result, MakeUI1((byte)res));
        }
        if (IsSmallIntOrEmpty(lt) && IsSmallIntOrEmpty(rt))
        {
            if (res >= short.MinValue && res <= short.MaxValue)
            {
                return CommitResult(result, MakeI2((short)res));
            }
            return CommitResult(result, MakeI4(res));
        }
        return CommitResult(result, MakeI4(res));
    }

    private static bool IsSmallIntOrEmpty(VarType vt) => vt is VarType.Empty or VarType.UI1 or VarType.I2 or VarType.Bool;

    private static bool TryRoundToInt32(NativeVariant* v, VarType vt, out int value, out int hr)
    {
        hr = OleAut.S_OK;
        switch (vt)
        {
            case VarType.Empty: value = 0; return true;
            case VarType.UI1: value = *(byte*)&v->Int64; return true;
            case VarType.I2 or VarType.Bool: value = *(short*)&v->Int64; return true;
            case VarType.I4: value = *(int*)&v->Int64; return true;
            case VarType.Currency:
            {
                long scaled = v->Int64;
                long whole = Math.DivRem(scaled, 10000, out long rest);
                if (Math.Abs(rest) > 5000 || (Math.Abs(rest) == 5000 && (whole & 1) != 0))
                {
                    whole += Math.Sign(rest);
                }
                if (whole < int.MinValue || whole > int.MaxValue)
                {
                    value = 0;
                    hr = OleAut.DISP_E_OVERFLOW;
                    return false;
                }
                value = (int)whole;
                return true;
            }
            case VarType.Decimal:
            {
                decimal rounded = Math.Round(ReadVariantDecimal(v).ToDecimal(), MidpointRounding.ToEven);
                if (rounded < int.MinValue || rounded > int.MaxValue)
                {
                    value = 0;
                    hr = OleAut.DISP_E_OVERFLOW;
                    return false;
                }
                value = (int)rounded;
                return true;
            }
            default:
            {
                if (!TryReadAsDouble(v, vt, out double d, out hr))
                {
                    value = 0;
                    return false;
                }
                double r = Math.Round(d, MidpointRounding.ToEven);
                if (!(r >= int.MinValue && r <= int.MaxValue))
                {
                    value = 0;
                    hr = OleAut.DISP_E_OVERFLOW;
                    return false;
                }
                value = (int)r;
                return true;
            }
        }
    }

    private static bool TryRoundToInt64(NativeVariant* v, VarType vt, out long value, out int hr)
    {
        hr = OleAut.S_OK;
        switch (vt)
        {
            case VarType.Empty: value = 0; return true;
            case VarType.UI1: value = *(byte*)&v->Int64; return true;
            case VarType.I2 or VarType.Bool: value = *(short*)&v->Int64; return true;
            case VarType.I4: value = *(int*)&v->Int64; return true;
            case VarType.I8: value = v->Int64; return true;
            case VarType.Currency:
            {
                long scaled = v->Int64;
                long whole = Math.DivRem(scaled, 10000, out long rest);
                if (Math.Abs(rest) > 5000 || (Math.Abs(rest) == 5000 && (whole & 1) != 0))
                {
                    whole += Math.Sign(rest);
                }
                value = whole;
                return true;
            }
            case VarType.Decimal:
            {
                decimal rounded = Math.Round(ReadVariantDecimal(v).ToDecimal(), MidpointRounding.ToEven);
                if (rounded < long.MinValue || rounded > long.MaxValue)
                {
                    value = 0;
                    hr = OleAut.DISP_E_OVERFLOW;
                    return false;
                }
                value = (long)rounded;
                return true;
            }
            case VarType.Bstr:
            {
                if (!TryCheckUnambiguousAsciiNumeric(BstrSpan(v->Pointer), out ReadOnlySpan<char> trimmed, out hr))
                {
                    value = 0;
                    return false;
                }
                int parseHr = ParseInvariantDecimal(trimmed, out DecimalValue dv);
                if (parseHr != OleAut.S_OK)
                {
                    value = 0;
                    hr = parseHr;
                    return false;
                }
                decimal rounded = Math.Round(dv.ToDecimal(), MidpointRounding.ToEven);
                if (rounded < long.MinValue || rounded > long.MaxValue)
                {
                    value = 0;
                    hr = OleAut.DISP_E_OVERFLOW;
                    return false;
                }
                value = (long)rounded;
                return true;
            }
            default:
            {
                if (!TryReadAsDouble(v, vt, out double d, out hr))
                {
                    value = 0;
                    return false;
                }
                double r = Math.Round(d, MidpointRounding.ToEven);
                if (!(r >= MinOleI8FromDouble && r < MaxOleI8FromDoubleExclusive))
                {
                    value = 0;
                    hr = OleAut.DISP_E_OVERFLOW;
                    return false;
                }
                value = (long)r;
                return true;
            }
        }
    }

    // ---- VarPow ---------------------------------------------------------------------------------------------------------

    private static int EvalPow(NativeVariant* left, NativeVariant* right, NativeVariant* result)
    {
        int hr = ValidateTwo(left, right, result, out VarType lt, out VarType rt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        if (lt == VarType.Null || rt == VarType.Null)
        {
            if (lt == VarType.Bstr && !TryParseInvariantDouble(BstrSpan(left->Pointer), out _, out hr))
            {
                return hr;
            }
            if (rt == VarType.Bstr && !TryParseInvariantDouble(BstrSpan(right->Pointer), out _, out hr))
            {
                return hr;
            }
            return CommitResult(result, MakeNull());
        }
        if (!TryReadAsDouble(left, lt, out double b, out hr) || !TryReadAsDouble(right, rt, out double e, out hr))
        {
            return hr;
        }
        if (b == 0.0 && e < 0.0)
        {
            return OleAut.E_INVALIDARG;
        }
        if (b < 0.0 && Math.Truncate(e) != e)
        {
            return OleAut.E_INVALIDARG;
        }
        double p = Math.Pow(b, e);
        if (double.IsNaN(p))
        {
            return OleAut.E_INVALIDARG;
        }
        if (!double.IsFinite(p))
        {
            return OleAut.DISP_E_OVERFLOW;
        }
        return CommitResult(result, MakeR8(p));
    }

    // ---- VarNeg ---------------------------------------------------------------------------------------------------------

    private static int EvalNeg(NativeVariant* input, NativeVariant* result)
    {
        if (input is null || result is null)
        {
            return OleAut.E_INVALIDARG;
        }
        int hr = ValidateOne(input, out VarType vt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        switch (vt)
        {
            case VarType.Null:
                return CommitResult(result, MakeNull());
            case VarType.Empty:
                return CommitResult(result, MakeI2(0));
            case VarType.UI1:
            {
                byte u = *(byte*)&input->Int64;
                return u == 0
                    ? CommitResult(result, MakeUI1(0))
                    : CommitResult(result, MakeI2((short)-u));
            }
            case VarType.Bool:
                return CommitResult(result, MakeI2((short)-(*(short*)&input->Int64)));
            case VarType.I2:
            {
                short s = *(short*)&input->Int64;
                return s == short.MinValue
                    ? CommitResult(result, MakeI4(32768))
                    : CommitResult(result, MakeI2((short)-s));
            }
            case VarType.I4:
            {
                int i = *(int*)&input->Int64;
                return i == int.MinValue
                    ? CommitResult(result, MakeR8(2147483648.0))
                    : CommitResult(result, MakeI4(-i));
            }
            case VarType.I8:
            {
                long l = input->Int64;
                return l == long.MinValue
                    ? CommitResult(result, MakeR8(9223372036854775808.0))
                    : CommitResult(result, MakeI8(-l));
            }
            case VarType.R4:
                return CommitResult(result, MakeR4(-(*(float*)&input->Int64)));
            case VarType.R8:
                return CommitResult(result, MakeR8(-input->Double));
            case VarType.Date:
            {
                double neg = -input->Double;
                bool inRange = neg > MinOaDateExclusive && neg < MaxOaDateExclusive;
                return CommitResult(result, inRange ? MakeDate(neg) : MakeR8(neg));
            }
            case VarType.Currency:
                return input->Int64 == long.MinValue
                    ? OleAut.DISP_E_OVERFLOW
                    : CommitResult(result, MakeCy(-input->Int64));
            case VarType.Decimal:
            {
                DecimalValue dv = ReadVariantDecimal(input);
                NativeVariant r = default;
                WriteVariantDecimal(&r, new DecimalValue(dv.Scale, !dv.Negative, dv.High32, dv.Low64));
                return CommitResult(result, r);
            }
            case VarType.Bstr:
                if (!TryReadAsDouble(input, vt, out double d, out hr))
                {
                    return hr;
                }
                return CommitResult(result, MakeR8(-d));
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    // ---- VarAbs ---------------------------------------------------------------------------------------------------------

    private static int EvalAbs(NativeVariant* input, NativeVariant* result)
    {
        if (input is null || result is null)
        {
            return OleAut.E_INVALIDARG;
        }
        int hr = ValidateOne(input, out VarType vt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        switch (vt)
        {
            case VarType.Null:
                return CommitResult(result, MakeNull());
            case VarType.Empty:
                return CommitResult(result, MakeI2(0));
            case VarType.UI1:
                return CommitResult(result, MakeUI1(*(byte*)&input->Int64));
            case VarType.Bool:
            {
                short s = *(short*)&input->Int64;
                return CommitResult(result, MakeI2(s < 0 ? (short)-s : s));
            }
            case VarType.I2:
            {
                short s = *(short*)&input->Int64;
                return s == short.MinValue
                    ? CommitResult(result, MakeI4(32768))
                    : CommitResult(result, MakeI2(s < 0 ? (short)-s : s));
            }
            case VarType.I4:
            {
                int i = *(int*)&input->Int64;
                return i == int.MinValue
                    ? CommitResult(result, MakeR8(2147483648.0))
                    : CommitResult(result, MakeI4(i < 0 ? -i : i));
            }
            case VarType.I8:
            {
                long l = input->Int64;
                return l == long.MinValue
                    ? CommitResult(result, MakeR8(9223372036854775808.0))
                    : CommitResult(result, MakeI8(l < 0 ? -l : l));
            }
            case VarType.R4:
                return CommitResult(result, MakeR4(MathF.Abs(*(float*)&input->Int64)));
            case VarType.R8:
                return CommitResult(result, MakeR8(Math.Abs(input->Double)));
            case VarType.Date:
                return CommitResult(result, MakeDate(Math.Abs(input->Double)));
            case VarType.Currency:
                return input->Int64 == long.MinValue
                    ? OleAut.DISP_E_OVERFLOW
                    : CommitResult(result, MakeCy(input->Int64 < 0 ? -input->Int64 : input->Int64));
            case VarType.Decimal:
            {
                DecimalValue dv = ReadVariantDecimal(input);
                NativeVariant r = default;
                WriteVariantDecimal(&r, new DecimalValue(dv.Scale, Negative: false, dv.High32, dv.Low64));
                return CommitResult(result, r);
            }
            case VarType.Bstr:
                if (!TryReadAsDouble(input, vt, out double d, out hr))
                {
                    return hr;
                }
                return CommitResult(result, MakeR8(Math.Abs(d)));
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    // ---- VarInt / VarFix ------------------------------------------------------------------------------------------------

    private static int EvalIntOrFix(bool isFloor, NativeVariant* input, NativeVariant* result)
    {
        if (input is null || result is null)
        {
            return OleAut.E_INVALIDARG;
        }
        int hr = ValidateOne(input, out VarType vt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        switch (vt)
        {
            case VarType.Null:
                return CommitResult(result, MakeNull());
            case VarType.Empty:
                return CommitResult(result, MakeI2(0));
            case VarType.UI1:
                return CommitResult(result, MakeUI1(*(byte*)&input->Int64));
            case VarType.I2:
                return CommitResult(result, MakeI2(*(short*)&input->Int64));
            case VarType.Bool:
                return CommitResult(result, MakeI2(*(short*)&input->Int64));
            case VarType.I4:
                return CommitResult(result, MakeI4(*(int*)&input->Int64));
            case VarType.I8:
                return CommitResult(result, MakeI8(input->Int64));
            case VarType.R4:
            {
                float f = *(float*)&input->Int64;
                return CommitResult(result, MakeR4(isFloor ? MathF.Floor(f) : MathF.Truncate(f)));
            }
            case VarType.R8:
                return CommitResult(result, MakeR8(isFloor ? Math.Floor(input->Double) : Math.Truncate(input->Double)));
            case VarType.Date:
                return CommitResult(result, MakeDate(isFloor ? Math.Floor(input->Double) : Math.Truncate(input->Double)));
            case VarType.Currency:
            {
                long scaled = input->Int64;
                long rem = scaled % 10000;
                long truncated = scaled - rem;
                if (isFloor && rem < 0)
                {
                    if (truncated < long.MinValue + 10000)
                    {
                        return OleAut.DISP_E_OVERFLOW;
                    }
                    truncated -= 10000;
                }
                return CommitResult(result, MakeCy(truncated));
            }
            case VarType.Decimal:
            {
                decimal d = ReadVariantDecimal(input).ToDecimal();
                try
                {
                    decimal r = isFloor ? Math.Floor(d) : Math.Truncate(d);
                    return CommitResult(result, MakeDecimal(r));
                }
                catch (OverflowException)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
            }
            case VarType.Bstr:
                if (!TryReadAsDouble(input, vt, out double dv, out hr))
                {
                    return hr;
                }
                return CommitResult(result, MakeR8(isFloor ? Math.Floor(dv) : Math.Truncate(dv)));
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    // ---- VarRound -------------------------------------------------------------------------------------------------------

    private static int EvalRound(NativeVariant* input, int decimals, NativeVariant* result)
    {
        if (input is null || result is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (decimals < 0)
        {
            return OleAut.E_INVALIDARG;
        }
        int hr = ValidateOne(input, out VarType vt);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        switch (vt)
        {
            case VarType.Null:
                return CommitResult(result, MakeNull());
            case VarType.Empty:
                return CommitResult(result, MakeI2(0));
            case VarType.UI1:
                return CommitResult(result, MakeUI1(*(byte*)&input->Int64));
            case VarType.I2:
                return CommitResult(result, MakeI2(*(short*)&input->Int64));
            case VarType.Bool:
                return CommitResult(result, MakeI2(*(short*)&input->Int64));
            case VarType.I4:
                return CommitResult(result, MakeI4(*(int*)&input->Int64));
            case VarType.I8:
                return CommitResult(result, MakeI8(input->Int64));
            case VarType.R4:
            {
                if (decimals > 22)
                {
                    return OleAut.E_INVALIDARG;
                }
                float f = *(float*)&input->Int64;
                double rounded = RoundDoubleToEven(f, decimals);
                return CommitResult(result, MakeR4((float)rounded));
            }
            case VarType.R8:
            {
                if (decimals > 22)
                {
                    return OleAut.E_INVALIDARG;
                }
                double d = input->Double;
                return CommitResult(result, MakeR8(RoundDoubleToEven(d, decimals)));
            }
            case VarType.Date:
            {
                if (decimals > 22)
                {
                    return OleAut.E_INVALIDARG;
                }
                double d = input->Double;
                return CommitResult(result, MakeDate(RoundDoubleToEven(d, decimals)));
            }
            case VarType.Currency:
            {
                if (decimals >= 4)
                {
                    return CommitResult(result, MakeCy(input->Int64));
                }
                long factor = decimals switch
                {
                    0 => 10000L,
                    1 => 1000L,
                    2 => 100L,
                    _ => 10L,
                };
                long scaled = input->Int64;
                long q = Math.DivRem(scaled, factor, out long rem);
                long absRem = Math.Abs(rem);
                long half = factor / 2;
                if (absRem > half || (absRem == half && (q & 1) != 0))
                {
                    q += rem > 0 ? 1 : -1;
                }
                Int128 outScaled = (Int128)q * factor;
                if (outScaled < long.MinValue || outScaled > long.MaxValue)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                return CommitResult(result, MakeCy((long)outScaled));
            }
            case VarType.Decimal:
            {
                DecimalValue dv = ReadVariantDecimal(input);
                if (decimals >= dv.Scale)
                {
                    NativeVariant r = default;
                    WriteVariantDecimal(&r, dv);
                    return CommitResult(result, r);
                }
                decimal d = dv.ToDecimal();
                try
                {
                    decimal rounded = Math.Round(d, decimals, MidpointRounding.ToEven);
                    return CommitResult(result, MakeDecimal(rounded));
                }
                catch (OverflowException)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
            }
            case VarType.Bstr:
                if (!TryReadAsDouble(input, vt, out double val, out hr))
                {
                    return hr;
                }
                if (decimals > 22)
                {
                    return OleAut.E_INVALIDARG;
                }
                return CommitResult(result, MakeR8(RoundDoubleToEven(val, decimals)));
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    private static ReadOnlySpan<double> Pow10Double =>
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
        1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
    ];

    private static double RoundDoubleToEven(double value, int decimals)
    {
        if (!double.IsFinite(value) || value == 0.0 || decimals == 0)
        {
            return double.IsFinite(value) ? Math.Round(value, MidpointRounding.ToEven) : value;
        }
        double scale = Pow10Double[decimals];
        double scaled = value * scale;
        if (!double.IsFinite(scaled))
        {
            return value;
        }
        return Math.Round(scaled, MidpointRounding.ToEven) / scale;
    }
}
