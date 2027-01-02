using System.Numerics;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

/// <summary>
/// The order and equality SQL sorting, grouping and DISTINCT use (II-11 §§10–13: a relational descriptor, not the scalar
/// <c>=</c>): Null first and equal to Null (qualified.md R-SQL-3 SQL-TOP "Null sorts first ascending", SQL-EQ "Null is one
/// group sorted first"); numbers by value, with -0 before and apart from +0 (SQL-EQ: "Double -0 and 0 are separate
/// groups"; R-SORT-3 typed key order: they are separate keys); text by the database sort order, so values the order
/// holds equal are one group ("abc", "abc ", "ABC"; R-SORT-3 Text levels: SQL, Seek, GROUP BY and unique indexes share
/// one compare). Text against a number and Decimal values have no recorded rule here and are refused (false).
/// </summary>
public static unsafe class RelationalOrder
{
    /// <summary>
    /// Parses a DAO/ACE GUID BSTR (<c>"{guid {...}}"</c>) into its 16-byte <see cref="Guid"/> value.
    /// </summary>
    internal static bool TryParseGuidBstr(ReadOnlySpan<char> chars, out Guid guid)
    {
        guid = default;
        return chars.Length >= 8
            && chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
            && chars.EndsWith('}')
            && Guid.TryParse(chars[6..^1], out guid);
    }

    /// <summary>
    /// Compare two bare GUID column values (<c>"{guid {...}}"</c> BSTR, 16-byte <c>VT_ARRAY|VT_UI1</c>, or Null)
    /// using ACE's byte-swapped <see cref="ScalarCodecs.GuidTextOrder"/> (<c>evidence/r-q-fmt-sort/guid-order-accdb</c>
    /// call 128, <c>evidence/r-sort-3/keys-order-sql-accdb</c> call 43). Used when a composite sort falls back to
    /// per-key comparison (for instance alongside a mixed-type or Decimal key) and for GUID equi-joins.
    /// </summary>
    public static bool TryCompareGuid(in NativeVariant a, in NativeVariant b, out int order)
    {
        order = 0;
        bool aNull = a.Vt == (ushort)VarType.Null, bNull = b.Vt == (ushort)VarType.Null;
        if (aNull || bNull)
        {
            order = aNull == bNull ? 0 : aNull ? -1 : 1;
            return true;
        }
        if (!TryWriteGuidOrderBytes(in a, out GuidBytes ga)
            || !TryWriteGuidOrderBytes(in b, out GuidBytes gb))
        {
            return false;
        }
        order = ga.AsSpan().SequenceCompareTo(gb.AsSpan());
        return true;

        static bool TryWriteGuidOrderBytes(in NativeVariant v, out GuidBytes ordered)
        {
            ordered = default;
            if (v.Vt == (ushort)VarType.Bstr)
            {
                if (v.Pointer == 0 || !TryParseGuidBstr(Bstrs.Chars(v.Pointer), out Guid g))
                {
                    return false;
                }
                Span<byte> raw = stackalloc byte[16];
                _ = g.TryWriteBytes(raw);
                ScalarCodecs.GuidTextOrder(raw, ordered.AsSpan());
                return true;
            }
            if (v.Vt == (ushort)(VarType.Array | VarType.UI1))
            {
                if (v.Pointer == 0)
                {
                    return false;
                }
                (int lower, int count)[] shape = SafeArrays.Shape(v.Pointer);
                if (shape.Length != 1 || shape[0].count != 16)
                {
                    return false;
                }
                ReadOnlySpan<byte> raw = new(SafeArrays.ElementPointer(v.Pointer, shape[0].lower), 16);
                ScalarCodecs.GuidTextOrder(raw, ordered.AsSpan());
                return true;
            }
            return false;
        }
    }

    [System.Runtime.CompilerServices.InlineArray(16)]
    private struct GuidBytes
    {
        private byte _e0;
        public Span<byte> AsSpan() => System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref _e0, 16);
    }

    public static bool TryCompare(in NativeVariant a, in NativeVariant b, TextCollation? collation, out int order)
    {
        order = 0;
        bool aNull = a.Vt == (ushort)VarType.Null, bNull = b.Vt == (ushort)VarType.Null;
        if (aNull || bNull)
        {
            order = aNull == bNull ? 0 : aNull ? -1 : 1;
            return true;
        }
        if (a.Vt == (ushort)VarType.Bstr || b.Vt == (ushort)VarType.Bstr)
        {
            if (a.Vt != b.Vt || collation is null)
            {
                return false;
            }
            ReadOnlySpan<char> sa = Bstrs.Chars(a.Pointer);
            ReadOnlySpan<char> sb = Bstrs.Chars(b.Pointer);
            if (!collation.TryCompare(sa, sb, out int cmp))
            {
                return false;
            }
            order = Math.Sign(cmp);
            return true;
        }
        if (Integral(a, out long x))
        {
            if (Integral(b, out long y))
            {
                order = x.CompareTo(y);
                return true;
            }
            if (b.Vt == (ushort)VarType.Currency)
            {
                // II-11 §§10-13 / T-SQL-31 / T-SQL-35 (BUG-CRB-015): exact Int128 comparison between Integral and Currency.
                order = ((Int128)x * 10_000).CompareTo((Int128)b.Int64);
                return true;
            }
            if (b.Vt == (ushort)VarType.Decimal)
            {
                order = ((decimal)x).CompareTo(OwnedVariant.ReadDecimal(b).ToDecimal());
                return true;
            }
            if (FloatDouble(b, out double qd))
            {
                order = CompareInt64ToDouble(x, qd);
                return true;
            }
            return false;
        }
        if (a.Vt == (ushort)VarType.Currency)
        {
            if (b.Vt == (ushort)VarType.Currency)
            {
                order = a.Int64.CompareTo(b.Int64);
                return true;
            }
            if (Integral(b, out long y))
            {
                order = ((Int128)a.Int64).CompareTo((Int128)y * 10_000);
                return true;
            }
            if (b.Vt == (ushort)VarType.Decimal)
            {
                order = decimal.FromOACurrency(a.Int64).CompareTo(OwnedVariant.ReadDecimal(b).ToDecimal());
                return true;
            }
            if (FloatDouble(b, out double qd))
            {
                order = CompareCurrencyToDouble(a.Int64, qd);
                return true;
            }
            return false;
        }
        if (a.Vt == (ushort)VarType.Decimal)
        {
            decimal da = OwnedVariant.ReadDecimal(a).ToDecimal();
            if (b.Vt == (ushort)VarType.Decimal)
            {
                // evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb, dec-desc-keys-mdb: ORDER BY DECIMAL(18,4) ASC/DESC.
                order = da.CompareTo(OwnedVariant.ReadDecimal(b).ToDecimal());
                return true;
            }
            if (Integral(b, out long y))
            {
                order = da.CompareTo((decimal)y);
                return true;
            }
            if (b.Vt == (ushort)VarType.Currency)
            {
                order = da.CompareTo(decimal.FromOACurrency(b.Int64));
                return true;
            }
            if (FloatDouble(b, out double qd))
            {
                order = CompareDecimalToDouble(da, qd);
                return true;
            }
            return false;
        }
        if (a.Vt == (ushort)(VarType.Array | VarType.UI1) && b.Vt == (ushort)(VarType.Array | VarType.UI1))
        {
            // evidence/r-q51-codecs-props-compact/bin-desc-keys-accdb, bin-desc-keys-mdb: ORDER BY BINARY/VARBINARY ASC/DESC
            // compares stored bytes unsigned lexicographically (shorter prefix < longer even when trailing byte is 0x00).
            if (a.Pointer == 0 || b.Pointer == 0)
            {
                return false;
            }
            (int Lower, int Count)[] shapeA = SafeArrays.Shape(a.Pointer);
            (int Lower, int Count)[] shapeB = SafeArrays.Shape(b.Pointer);
            if (shapeA.Length != 1 || shapeB.Length != 1)
            {
                return false;
            }
            if (shapeA[0].Count == 0 || shapeB[0].Count == 0)
            {
                // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1 calls 95, 135, 139):
                // SQL ORDER BY sorts a non-null 0-byte Binary/VARBINARY value LAST in ASC (after non-empty bytes) and FIRST in DESC.
                order = shapeA[0].Count == shapeB[0].Count ? 0 : shapeA[0].Count == 0 ? 1 : -1;
                return true;
            }
            ReadOnlySpan<byte> spanA = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(a.Pointer, shapeA[0].Lower), shapeA[0].Count);
            ReadOnlySpan<byte> spanB = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(b.Pointer, shapeB[0].Lower), shapeB[0].Count);
            order = Math.Sign(spanA.SequenceCompareTo(spanB));
            return true;
        }
        if (FloatDouble(a, out double p))
        {
            if (Integral(b, out long y))
            {
                order = -CompareInt64ToDouble(y, p);
                return true;
            }
            if (b.Vt == (ushort)VarType.Currency)
            {
                order = -CompareCurrencyToDouble(b.Int64, p);
                return true;
            }
            if (b.Vt == (ushort)VarType.Decimal)
            {
                order = -CompareDecimalToDouble(OwnedVariant.ReadDecimal(b).ToDecimal(), p);
                return true;
            }
            if (!FloatDouble(b, out double q))
            {
                return false;
            }
            if (double.IsNaN(p) || double.IsNaN(q))
            {
                ulong bp = BitConverter.DoubleToUInt64Bits(p);
                ulong bq = BitConverter.DoubleToUInt64Bits(q);
                ulong kp = (bp & 0x8000_0000_0000_0000ul) != 0 ? ~bp : bp ^ 0x8000_0000_0000_0000ul;
                ulong kq = (bq & 0x8000_0000_0000_0000ul) != 0 ? ~bq : bq ^ 0x8000_0000_0000_0000ul;
                order = kp.CompareTo(kq);
                return true;
            }
            order = p < q ? -1 : p > q ? 1 : p == 0 ? (double.IsNegative(q) ? 1 : 0) - (double.IsNegative(p) ? 1 : 0) : 0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Like <see cref="TryCompare"/>, comparing text operands on at most the first <paramref name="maxUnits"/> UTF-16
    /// code units (qualified.md R-SORT-3 Length510, r-sql-13b/memo-order-scope, r-sort-3b/memo-equality-sql).
    /// </summary>
    public static bool TryComparePrefix(in NativeVariant a, in NativeVariant b, TextCollation? collation, int maxUnits, out int order)
    {
        if (a.Vt == (ushort)VarType.Bstr && b.Vt == (ushort)VarType.Bstr)
        {
            if (collation is null)
            {
                order = 0;
                return false;
            }
            ReadOnlySpan<char> sa = Bstrs.Chars(a.Pointer);
            ReadOnlySpan<char> sb = Bstrs.Chars(b.Pointer);
            if (sa.Length > maxUnits)
            {
                sa = sa[..maxUnits];
            }
            if (sb.Length > maxUnits)
            {
                sb = sb[..maxUnits];
            }
            if (!collation.TryCompare(sa, sb, out int cmp))
            {
                order = 0;
                return false;
            }
            order = Math.Sign(cmp);
            return true;
        }
        return TryCompare(a, b, collation, out order);
    }

    internal static bool Integral(in NativeVariant v, out long value)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.I2 or VarType.Bool:
                value = (short)v.Int64;
                return true;
            case VarType.I4:
                value = (int)v.Int64;
                return true;
            case VarType.UI1:
                value = (byte)v.Int64;
                return true;
            case VarType.I8:
                value = v.Int64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    internal static bool FloatDouble(in NativeVariant v, out double value)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.R4:
                value = BitConverter.Int32BitsToSingle((int)v.Int64);
                return true;
            case VarType.R8 or VarType.Date:
                value = v.Double;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>
    /// Exact mathematical comparison of an <see cref="long"/> against an IEEE 754 <see cref="double"/> without lossy
    /// 53-bit narrowing, preserving <c>negNaN &lt; -Inf &lt; -0.0 &lt; 0 == +0.0 &lt; +Inf &lt; posNaN</c> (II-11 §§10–20, BUG-CRB-015).
    /// </summary>
    internal static int CompareInt64ToDouble(long n, double d)
    {
        if (double.IsNaN(d))
        {
            return double.IsNegative(d) ? 1 : -1;
        }
        if (double.IsInfinity(d))
        {
            return double.IsNegativeInfinity(d) ? 1 : -1;
        }
        if (d == 0.0)
        {
            if (n < 0)
            {
                return -1;
            }
            if (n > 0)
            {
                return 1;
            }
            return double.IsNegative(d) ? 1 : 0;
        }
        if (n <= 0 && d > 0.0)
        {
            return -1;
        }
        if (n >= 0 && d < 0.0)
        {
            return 1;
        }
        const double TwoPow63 = 9223372036854775808.0;
        const double NegTwoPow63 = -9223372036854775808.0;
        if (d >= TwoPow63)
        {
            return -1;
        }
        if (d < NegTwoPow63)
        {
            return 1;
        }
        if (d == NegTwoPow63)
        {
            return n == long.MinValue ? 0 : 1;
        }
        double t = double.Truncate(d);
        long td = (long)t;
        if (n < td)
        {
            return -1;
        }
        if (n > td)
        {
            return 1;
        }
        double frac = d - t;
        return frac > 0.0 ? -1 : frac < 0.0 ? 1 : 0;
    }

    /// <summary>
    /// Exact mathematical comparison of a Currency value (<paramref name="cyScaled"/> / 10,000) against an IEEE 754
    /// <see cref="double"/> using exact dyadic decomposition, preserving <c>negNaN &lt; -Inf &lt; -0.0 &lt; 0 == +0.0 &lt; +Inf &lt; posNaN</c>
    /// (II-11 §§10–20, BUG-CRB-015).
    /// </summary>
    internal static int CompareCurrencyToDouble(long cyScaled, double d)
    {
        if (double.IsNaN(d))
        {
            return double.IsNegative(d) ? 1 : -1;
        }
        if (double.IsInfinity(d))
        {
            return double.IsNegativeInfinity(d) ? 1 : -1;
        }
        if (d == 0.0)
        {
            if (cyScaled < 0)
            {
                return -1;
            }
            if (cyScaled > 0)
            {
                return 1;
            }
            return double.IsNegative(d) ? 1 : 0;
        }

        ulong bits = BitConverter.DoubleToUInt64Bits(d);
        bool neg = (bits >> 63) != 0;
        if (cyScaled <= 0 && !neg)
        {
            return -1;
        }
        if (cyScaled >= 0 && neg)
        {
            return 1;
        }

        int biasedExp = (int)((bits >> 52) & 0x7FF);
        ulong frac = bits & 0x000F_FFFF_FFFF_FFFFul;
        ulong m;
        int e;
        if (biasedExp == 0)
        {
            m = frac;
            e = -1074;
        }
        else
        {
            m = frac | (1ul << 52);
            e = biasedExp - 1075;
        }

        ulong absCy = cyScaled == long.MinValue ? (1ul << 63) : (ulong)Math.Abs(cyScaled);
        UInt128 scaledM = (UInt128)m * 10_000u; // < 2^67
        int magCmp;
        if (e >= 0)
        {
            magCmp = e >= 61 ? -1 : ((UInt128)absCy).CompareTo(scaledM << e);
        }
        else
        {
            int shift = -e;
            int cyBits = 64 - BitOperations.LeadingZeroCount(absCy);
            if (cyBits + shift >= 68)
            {
                // absCy * 2^shift >= 2^67 > scaledM
                magCmp = 1;
            }
            else
            {
                magCmp = (((UInt128)absCy) << shift).CompareTo(scaledM);
            }
        }
        return neg ? -magCmp : magCmp;
    }

    /// <summary>
    /// Exact mathematical comparison of a 96-bit <see cref="decimal"/> against an IEEE 754 <see cref="double"/>
    /// without lossy narrowing, preserving <c>negNaN &lt; -Inf &lt; -0.0 &lt; 0 == +0.0 &lt; +Inf &lt; posNaN</c>
    /// (<c>evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb}</c>).
    /// </summary>
    internal static int CompareDecimalToDouble(decimal dec, double d)
    {
        if (double.IsNaN(d))
        {
            return double.IsNegative(d) ? 1 : -1;
        }
        if (double.IsInfinity(d))
        {
            return double.IsNegativeInfinity(d) ? 1 : -1;
        }
        if (d == 0.0)
        {
            if (dec < 0m)
            {
                return -1;
            }
            if (dec > 0m)
            {
                return 1;
            }
            return double.IsNegative(d) ? 1 : 0;
        }

        ulong bits = BitConverter.DoubleToUInt64Bits(d);
        bool neg = (bits >> 63) != 0;
        if (dec <= 0m && !neg)
        {
            return -1;
        }
        if (dec >= 0m && neg)
        {
            return 1;
        }

        int biasedExp = (int)((bits >> 52) & 0x7FF);
        ulong frac = bits & 0x000F_FFFF_FFFF_FFFFul;
        ulong m;
        int e;
        if (biasedExp == 0)
        {
            m = frac;
            e = -1074;
        }
        else
        {
            m = frac | (1ul << 52);
            e = biasedExp - 1075;
        }

        decimal absDec = Math.Abs(dec);
        decimal intDec = decimal.Truncate(absDec);
        DecimalValue intDv = DecimalValue.FromDecimal(intDec);
        UInt128 intPart = ((UInt128)intDv.High32 << 64) | intDv.Low64;
        decimal fracDec = absDec - intDec;

        int magCmp;
        if (e >= 0)
        {
            // |d| = m * 2^e is an exact positive integer.
            if (e >= 96)
            {
                // m >= 2^52 => m * 2^e >= 2^148 > 2^96 > decimal.MaxValue.
                magCmp = -1;
            }
            else if (e >= 75)
            {
                // m * 2^e >= 2^127 > 2^96 > decimal.MaxValue.
                magCmp = -1;
            }
            else
            {
                UInt128 dInt = (UInt128)m << e;
                int intCmp = intPart.CompareTo(dInt);
                magCmp = intCmp != 0 ? intCmp : (fracDec > 0m ? 1 : 0);
            }
        }
        else
        {
            int shift = -e;
            ulong dIntPart = shift >= 64 ? 0ul : m >> shift;
            int intCmp = intPart.CompareTo(dIntPart);
            if (intCmp != 0)
            {
                magCmp = intCmp;
            }
            else
            {
                ulong dFracBits = shift >= 64 ? m : (m & ((1ul << shift) - 1ul));
                if (fracDec == 0m)
                {
                    magCmp = dFracBits == 0ul ? 0 : -1;
                }
                else if (dFracBits == 0ul)
                {
                    magCmp = 1;
                }
                else
                {
                    DecimalValue fracDv = DecimalValue.FromDecimal(fracDec);
                    UInt128 scaledFrac = ((UInt128)fracDv.High32 << 64) | fracDv.Low64;
                    int scale = fracDv.Scale;
                    if (shift <= 32 && scale <= 18)
                    {
                        UInt128 lhs = scaledFrac << shift;
                        UInt128 rhs = (UInt128)dFracBits * Pow10UInt128(scale);
                        magCmp = lhs.CompareTo(rhs);
                    }
                    else
                    {
                        BigInteger lhs = (BigInteger)scaledFrac << shift;
                        BigInteger rhs = (BigInteger)dFracBits * BigInteger.Pow(10, scale);
                        magCmp = lhs.CompareTo(rhs);
                    }
                }
            }
        }
        return neg ? -magCmp : magCmp;

        static UInt128 Pow10UInt128(int scale)
        {
            UInt128 p = 1;
            for (int i = 0; i < scale; i++)
            {
                p *= 10;
            }
            return p;
        }
    }

    /// <summary>A numeric value as a double (integers, Single, Double, Date, Currency); false for other types.</summary>
    internal static bool Number(in NativeVariant v, out double value)
    {
        if (Integral(v, out long l))
        {
            value = l;
            return true;
        }
        switch ((VarType)v.Vt)
        {
            case VarType.R4:
                value = BitConverter.Int32BitsToSingle((int)v.Int64);
                return true;
            case VarType.R8 or VarType.Date:
                value = v.Double;
                return true;
            case VarType.Currency:
                value = v.Int64 / 10000.0;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>
    /// Decodes a 42-byte <c>VT_ARRAY|VT_UI1</c> <c>DATETIME2</c> (<see cref="ExtendedDateTimeValue"/>) payload.
    /// </summary>
    internal static bool TryReadExtendedDateTimePayload(in NativeVariant v, out ExtendedDateTimeValue dt2)
    {
        dt2 = default;
        if (v.Vt != (ushort)(VarType.Array | VarType.UI1) || v.Pointer == 0)
        {
            return false;
        }
        if (!SafeArrays.TryGetShape(v.Pointer, out (int Lower, int Count)[] shape, out _, out _)
            || shape.Length != 1
            || shape[0].Count != ExtendedDateTimeCodec.PayloadBytes)
        {
            return false;
        }
        ReadOnlySpan<byte> bytes = new(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
        return ExtendedDateTimeCodec.TryDecode(bytes, out dt2);
    }

    /// <summary>
    /// Compare two <c>DATETIME2</c> values (42-byte <c>VT_ARRAY|VT_UI1</c> payload or <c>Null</c>) chronologically
    /// (<c>evidence/r-access-udf-context/domain-functions-complex-and-types-accdb</c> <c>b2-domain-complex-types.a1.json</c>
    /// calls 215, 219, 310, 314: <c>DMin</c>/<c>DMax</c> rank <c>DATETIME2</c> chronologically rather than by US text order).
    /// </summary>
    public static bool TryCompareExtendedDateTime(in NativeVariant a, in NativeVariant b, out int order)
    {
        order = 0;
        bool aNull = a.Vt == (ushort)VarType.Null, bNull = b.Vt == (ushort)VarType.Null;
        if (aNull || bNull)
        {
            order = aNull == bNull ? 0 : aNull ? -1 : 1;
            return true;
        }
        if (!TryReadExtendedDateTimePayload(a, out ExtendedDateTimeValue dtA)
            || !TryReadExtendedDateTimePayload(b, out ExtendedDateTimeValue dtB))
        {
            return false;
        }
        order = dtA.CompareTo(dtB);
        return true;
    }
}