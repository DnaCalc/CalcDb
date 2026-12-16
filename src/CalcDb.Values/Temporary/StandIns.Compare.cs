// TEMPORARY (owner decision 2026-11-20, docs/work/oleaut32-usage.md "Temporary C# stand-ins"):
// Portable C# stand-in for VarCmp. Every admitted combination is verified byte-for-byte against
// Windows oleaut32.dll in StandInComparisonTests; unverified combinations return OleAut.NotAvailableOnPlatform.
using System.Runtime.InteropServices;
using CalcDb.Foundation;

namespace CalcDb.Values.Temporary;

internal static unsafe partial class StandIns
{
    private const int VarCmpLt = 0;
    private const int VarCmpEq = 1;
    private const int VarCmpGt = 2;
    private const int VarCmpNull = 3;
    private const uint NormIgnoreCase = 0x00000001;

    private static bool IsSupportedScalarVarType(VarType vt) => vt is
        VarType.Empty or VarType.Null or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8
        or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Date or VarType.Bool
        or VarType.Decimal or VarType.Bstr;

    private static bool IsKnownInvalidVarType(VarType vt)
    {
        VarType baseVt = vt & VarType.TypeMask;
        if ((vt & (VarType.ByRef | VarType.Array)) != 0)
        {
            return false;
        }
        return baseVt is not (
            VarType.Empty or VarType.Null or VarType.I2 or VarType.I4 or VarType.R4 or VarType.R8
            or VarType.Currency or VarType.Date or VarType.Bstr or VarType.Dispatch or VarType.Error
            or VarType.Bool or VarType.Variant or VarType.Unknown or VarType.Decimal
            or VarType.I1 or VarType.UI1 or VarType.UI2 or VarType.UI4 or VarType.I8 or VarType.UI8
            or VarType.Int or VarType.UInt or VarType.Record);
    }

    [UnmanagedCallersOnly]
    private static int VarCmp(NativeVariant* left, NativeVariant* right, uint lcid, uint flags) =>
        VarCmpCore(left, right, lcid, flags);

    private static int VarCmpCore(NativeVariant* left, NativeVariant* right, uint lcid, uint flags)
    {
        if (left is null || right is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (flags is not (0 or NormIgnoreCase))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        var lt = (VarType)left->Vt;
        var rt = (VarType)right->Vt;

        if (IsKnownInvalidVarType(lt) || IsKnownInvalidVarType(rt))
        {
            return OleAut.DISP_E_BADVARTYPE;
        }
        if (!IsSupportedScalarVarType(lt) || !IsSupportedScalarVarType(rt))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (lt == VarType.Null || rt == VarType.Null)
        {
            return VarCmpNull;
        }
        if (lt == VarType.Decimal && !IsValidDecimal(left))
        {
            return OleAut.E_INVALIDARG;
        }
        if (rt == VarType.Decimal && !IsValidDecimal(right))
        {
            return OleAut.E_INVALIDARG;
        }

        // Empty vs Empty
        if (lt == VarType.Empty && rt == VarType.Empty)
        {
            return VarCmpEq;
        }

        // BSTR vs BSTR or Empty
        if (lt == VarType.Bstr && rt == VarType.Bstr)
        {
            return CompareBstrs(left->Pointer, right->Pointer, lcid, flags);
        }
        if (lt == VarType.Bstr && rt == VarType.Empty)
        {
            return CompareBstrs(left->Pointer, 0, lcid, flags);
        }
        if (lt == VarType.Empty && rt == VarType.Bstr)
        {
            return CompareBstrs(0, right->Pointer, lcid, flags);
        }

        // BSTR vs any numeric/Date/Bool/Currency/Decimal: in oleaut32 VarCmp, every finite numeric value is strictly less than every BSTR.
        if (lt == VarType.Bstr || rt == VarType.Bstr)
        {
            VarType other = lt == VarType.Bstr ? rt : lt;
            NativeVariant* otherPtr = lt == VarType.Bstr ? right : left;
            if ((other == VarType.R4 && float.IsNaN(*(float*)&otherPtr->Int64))
                || (other is VarType.R8 or VarType.Date && double.IsNaN(otherPtr->Double)))
            {
                return OleAut.NotAvailableOnPlatform;
            }
            return lt == VarType.Bstr ? VarCmpGt : VarCmpLt;
        }

        // UI1 vs Bool: oleaut32 converts VT_BOOL to VT_UI1 (True -> 255, False -> 0) when comparing against UI1.
        if ((lt == VarType.UI1 && rt == VarType.Bool) || (lt == VarType.Bool && rt == VarType.UI1))
        {
            byte ua = lt == VarType.UI1 ? *(byte*)&left->Int64 : (byte)(*(short*)&left->Int64);
            byte ub = rt == VarType.UI1 ? *(byte*)&right->Int64 : (byte)(*(short*)&right->Int64);
            return CompareSign(ua.CompareTo(ub));
        }

        // Numeric / Date / Bool / Currency / Decimal / Empty comparisons (Empty acts as 0).
        // Exact Decimal comparisons when paired with exact integer/Currency/Decimal/Empty/Bool.
        if (lt == VarType.Decimal || rt == VarType.Decimal)
        {
            if (lt is VarType.R4 or VarType.R8 or VarType.Date || rt is VarType.R4 or VarType.R8 or VarType.Date)
            {
                double da = ToDoubleForCompare(left, lt);
                double db = ToDoubleForCompare(right, rt);
                return CompareDoubles(da, db);
            }
            decimal daDec = ToExactDecimal(left, lt);
            decimal dbDec = ToExactDecimal(right, rt);
            return CompareSign(daDec.CompareTo(dbDec));
        }

        // Exact Int64 comparisons when paired with integer/Empty/Bool.
        if (lt == VarType.I8 || rt == VarType.I8)
        {
            if (lt is VarType.R4 or VarType.R8 or VarType.Date || rt is VarType.R4 or VarType.R8 or VarType.Date)
            {
                double da = ToDoubleForCompare(left, lt);
                double db = ToDoubleForCompare(right, rt);
                return CompareDoubles(da, db);
            }
            if (lt == VarType.Currency || rt == VarType.Currency)
            {
                // oleaut32 converts I8 to CY (I8 * 10000); out-of-CY-range I8 overflows with DISP_E_OVERFLOW.
                Int128 wide = lt == VarType.I8 ? (Int128)left->Int64 * 10000 : (Int128)right->Int64 * 10000;
                if (wide < long.MinValue || wide > long.MaxValue)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                long ca = lt == VarType.Currency ? left->Int64 : (long)wide;
                long cb = rt == VarType.Currency ? right->Int64 : (long)wide;
                return CompareSign(ca.CompareTo(cb));
            }
            long la = ReadInt64Scalar(left, lt);
            long lb = ReadInt64Scalar(right, rt);
            return CompareSign(la.CompareTo(lb));
        }

        // Exact Currency comparisons: oleaut32 converts R4/R8/Date to CY (rounding half to even); if out of CY range, compares by sign.
        if (lt == VarType.Currency || rt == VarType.Currency)
        {
            if (lt is VarType.R4 or VarType.R8 or VarType.Date || rt is VarType.R4 or VarType.R8 or VarType.Date)
            {
                double fpVal = lt == VarType.Currency ? ToDoubleForCompare(right, rt) : ToDoubleForCompare(left, lt);
                if (double.IsNaN(fpVal))
                {
                    return OleAut.NotAvailableOnPlatform;
                }
                long cyVal = lt == VarType.Currency ? left->Int64 : right->Int64;
                int cmp;
                if (DoubleToCurrency(fpVal, out long fpCy, out _))
                {
                    cmp = cyVal.CompareTo(fpCy);
                }
                else
                {
                    cmp = fpVal > 0 ? -1 : 1;
                }
                return CompareSign(lt == VarType.Currency ? cmp : -cmp);
            }
            Int128 ca = lt == VarType.Currency ? left->Int64 : (Int128)ReadInt64Scalar(left, lt) * 10000;
            Int128 cb = rt == VarType.Currency ? right->Int64 : (Int128)ReadInt64Scalar(right, rt) * 10000;
            return CompareSign(ca.CompareTo(cb));
        }

        // Single vs Single, or Single vs Double/Date: oleaut32 narrows Double/Date to Single when in float range.
        if (lt == VarType.R4 || rt == VarType.R4)
        {
            double da = ToDoubleForCompare(left, lt);
            double db = ToDoubleForCompare(right, rt);
            if (double.IsNaN(da) || double.IsNaN(db))
            {
                return OleAut.NotAvailableOnPlatform;
            }
            if ((lt == VarType.R4 && rt is VarType.R8 or VarType.Date) || (rt == VarType.R4 && lt is VarType.R8 or VarType.Date))
            {
                double other = lt == VarType.R4 ? db : da;
                if (Math.Abs(other) <= float.MaxValue)
                {
                    float fa = (float)da;
                    float fb = (float)db;
                    return CompareDoubles(fa, fb);
                }
            }
            return CompareDoubles(da, db);
        }

        // All remaining combinations (Empty, UI1, I2, I4, Bool, R4, R8, Date) fit losslessly in double.
        return CompareDoubles(ToDoubleForCompare(left, lt), ToDoubleForCompare(right, rt));
    }

    private static int CompareBstrs(nint leftBstr, nint rightBstr, uint lcid, uint flags)
    {
        if (flags is not (0 or NormIgnoreCase))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (!IsExplicitDotDecimalLocale(lcid))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        ReadOnlySpan<char> a = BstrSpan(leftBstr);
        ReadOnlySpan<char> b = BstrSpan(rightBstr);
        // Only admit pure ASCII alphanumeric (including empty) strings where portable comparison is verified to match
        // Windows NLS CompareStringW(0x0409/0x007F, flags) identically; ignorable controls (e.g. "\0"), punctuation,
        // symbols, and non-ASCII defer to NotAvailableOnPlatform.
        if (!IsAsciiAlphanumeric(a) || !IsAsciiAlphanumeric(b))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (a.SequenceEqual(b))
        {
            return VarCmpEq;
        }
        if (a.IsEmpty)
        {
            return VarCmpLt;
        }
        if (b.IsEmpty)
        {
            return VarCmpGt;
        }
        if (flags == NormIgnoreCase)
        {
            int cmp = CompareAsciiIgnoreCase(a, b);
            return CompareSign(cmp);
        }
        // flags == 0: Windows en-US / Invariant linguistic weight order is primary case-insensitive ('0'..'9' < 'a'/'A'..'z'/'Z'),
        // then secondary case weight (lowercase < uppercase, e.g. "a" < "A", "ab" < "aB" < "Ab" < "AB").
        int primary = CompareAsciiIgnoreCase(a, b);
        if (primary != 0)
        {
            return CompareSign(primary);
        }
        // Same length & same letters ignoring case: first differing position decides, lowercase < uppercase.
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                bool aLower = a[i] is >= 'a' and <= 'z';
                return aLower ? VarCmpLt : VarCmpGt;
            }
        }
        return VarCmpEq;
    }

    private static bool IsAsciiAlphanumeric(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c is >= '0' and <= '9') || (c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z')))
            {
                return false;
            }
        }
        return true;
    }

    private static int CompareAsciiIgnoreCase(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int min = Math.Min(a.Length, b.Length);
        for (int i = 0; i < min; i++)
        {
            char ca = a[i] is >= 'A' and <= 'Z' ? (char)(a[i] + 32) : a[i];
            char cb = b[i] is >= 'A' and <= 'Z' ? (char)(b[i] + 32) : b[i];
            if (ca != cb)
            {
                return ca < cb ? -1 : 1;
            }
        }
        return a.Length.CompareTo(b.Length);
    }

    private static ReadOnlySpan<char> BstrSpan(nint bstr) =>
        bstr == 0 ? default : new ReadOnlySpan<char>((void*)bstr, (int)(ByteLen(bstr) / 2));

    private static int CompareSign(int cmp) => cmp < 0 ? VarCmpLt : cmp > 0 ? VarCmpGt : VarCmpEq;

    private static int CompareDoubles(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        return a < b ? VarCmpLt : a > b ? VarCmpGt : VarCmpEq;
    }

    private static long ReadInt64Scalar(NativeVariant* v, VarType vt) => vt switch
    {
        VarType.Empty => 0,
        VarType.UI1 => *(byte*)&v->Int64,
        VarType.I2 or VarType.Bool => *(short*)&v->Int64,
        VarType.I4 => *(int*)&v->Int64,
        VarType.I8 => v->Int64,
        _ => throw new InvalidOperationException(),
    };

    private static decimal ToExactDecimal(NativeVariant* v, VarType vt) => vt switch
    {
        VarType.Empty => 0m,
        VarType.UI1 => *(byte*)&v->Int64,
        VarType.I2 or VarType.Bool => *(short*)&v->Int64,
        VarType.I4 => *(int*)&v->Int64,
        VarType.I8 => v->Int64,
        VarType.Currency => decimal.FromOACurrency(v->Int64),
        VarType.Decimal => ReadVariantDecimal(v).ToDecimal(),
        _ => throw new InvalidOperationException(),
    };

    private static double ToDoubleForCompare(NativeVariant* v, VarType vt) => vt switch
    {
        VarType.Empty => 0.0,
        VarType.UI1 => *(byte*)&v->Int64,
        VarType.I2 or VarType.Bool => *(short*)&v->Int64,
        VarType.I4 => *(int*)&v->Int64,
        VarType.I8 => (double)v->Int64,
        VarType.R4 => *(float*)&v->Int64,
        VarType.R8 or VarType.Date => v->Double,
        VarType.Currency => v->Int64 / 10000.0,
        VarType.Decimal => (double)ReadVariantDecimal(v).ToDecimal(),
        _ => throw new InvalidOperationException(),
    };
}
