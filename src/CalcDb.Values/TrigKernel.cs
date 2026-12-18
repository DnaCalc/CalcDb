// The trigonometric kernels and argument reducers are adapted from the SSE2
// path in AMD's win-libm, commit 6121d02aef0c775947d5dc655d7fc4ccfe2144ab.
// https://github.com/amd/win-libm/tree/6121d02aef0c775947d5dc655d7fc4ccfe2144ab
//
// MIT License
//
// Copyright (c) 2002-2019 Advanced Micro Devices, Inc.
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this Software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System.Buffers.Binary;
using System.Numerics;

namespace CalcDb.Values;

/// <summary>
/// Bit-exact SSE2 unfused IEEE-754 trigonometric kernels (<c>Sin</c>, <c>Cos</c>, <c>Tan</c>) and Payne-Hanek
/// range reducer matching ACE 16 / VBA x64 (<c>W-02/685w</c>, <c>R-EXPR-1</c>, <c>BUG-SMP-067</c>;
/// <c>evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb</c>,
/// <c>evidence/r-expr-1b/num-sqr-exp-log-trig</c>,
/// <c>evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb</c>).
/// </summary>
/// <remarks>
/// ACE/VBA follows the exact unfused evaluation order in these kernels. Regrouping the polynomials or
/// combining multiply and add with <see cref="Math.FusedMultiplyAdd"/> changes rounding bits.
/// </remarks>
public static class TrigKernel
{
    /// <summary>
    /// Exact 1-ULP magnitude cutoff at and above which ACE 16 raises <c>0x800A0005</c> (<c>Invalid procedure call</c>)
    /// for <c>Sin</c>, <c>Cos</c>, and <c>Tan</c> (<c>0x43DF_FFFF_FDDA_D230</c>, <c>9.223372E18</c>;
    /// last succeeding double is <c>0x43DF_FFFF_FDDA_D22F</c>, <c>9.223371999999999E18</c>;
    /// <c>evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb</c> calls 43..72).
    /// </summary>
    public const double RangeCutoff = 9.223372E18;

    private static readonly double S1 = BitConverter.UInt64BitsToDouble(0xBFC5_5555_5555_5555UL);
    private static readonly double S2 = BitConverter.UInt64BitsToDouble(0x3F81_1111_1111_0BB3UL);
    private static readonly double S3 = BitConverter.UInt64BitsToDouble(0xBF2A_01A0_19E8_3E5CUL);
    private static readonly double S4 = BitConverter.UInt64BitsToDouble(0x3EC7_1DE3_796C_DE01UL);
    private static readonly double S5 = BitConverter.UInt64BitsToDouble(0xBE5A_E600_B42F_DFA7UL);
    private static readonly double S6 = BitConverter.UInt64BitsToDouble(0x3DE5_E0B2_F9A4_3BB8UL);

    private static readonly double C1 = BitConverter.UInt64BitsToDouble(0x3FA5_5555_5555_5555UL);
    private static readonly double C2 = BitConverter.UInt64BitsToDouble(0xBF56_C16C_16C1_6967UL);
    private static readonly double C3 = BitConverter.UInt64BitsToDouble(0x3EFA_01A0_19F4_EC91UL);
    private static readonly double C4 = BitConverter.UInt64BitsToDouble(0xBE92_7E4F_A17F_667BUL);
    private static readonly double C5 = BitConverter.UInt64BitsToDouble(0x3E21_EEB6_9038_2EECUL);
    private static readonly double C6 = BitConverter.UInt64BitsToDouble(0xBDA9_07DB_4725_8AA7UL);

    private static readonly double TwoToNeg13 = BitConverter.UInt64BitsToDouble(0x3F20_0000_0000_0000UL);
    private static readonly double TwoToNeg27 = BitConverter.UInt64BitsToDouble(0x3E40_0000_0000_0000UL);

    private static readonly double FracPi4 = BitConverter.UInt64BitsToDouble(0x3FE9_21FB_5444_2D18UL);
    private static readonly double FracPi2 = BitConverter.UInt64BitsToDouble(0x3FF9_21FB_5444_2D18UL);
    private static readonly double Frac2Pi = BitConverter.UInt64BitsToDouble(0x3FE4_5F30_6DC9_C883UL);

    private static readonly double Pi2Lead = BitConverter.UInt64BitsToDouble(0x3FF9_21FB_5440_0000UL);
    private static readonly double Pi2Tail = BitConverter.UInt64BitsToDouble(0x3DD0_B461_1A62_6331UL);
    private static readonly double Pi2TailLead = BitConverter.UInt64BitsToDouble(0x3DD0_B461_1A60_0000UL);
    private static readonly double Pi2TailTail = BitConverter.UInt64BitsToDouble(0x3BA3_198A_2E03_7073UL);

    private static readonly double Pi2Part1 = BitConverter.UInt64BitsToDouble(0x3FF9_21FB_5000_0000UL);
    private static readonly double Pi2Part2 = BitConverter.UInt64BitsToDouble(0x3E51_10B4_6000_0000UL);
    private static readonly double Pi2Part3 = BitConverter.UInt64BitsToDouble(0x3C91_A626_3314_5C06UL);

    private const ulong QuietNaNBit = 0x0008_0000_0000_0000UL;
    private const ulong MantissaMask = (1UL << 52) - 1UL;

    // Little-endian fixed-point digits of 2/pi, with an upper guard word. The
    // large reducer selects the 24-byte slice that brackets x * 2/pi's radix point.
    private static ReadOnlySpan<byte> TwoOverPi =>
    [
        224, 241, 27, 193, 12, 88, 33, 116, 53, 126, 196, 126, 237, 175, 169, 75, 74, 41, 222, 231, 28,
        244, 236, 197, 151, 175, 31, 235, 158, 212, 181, 168, 127, 121, 154, 253, 24, 61, 221, 38, 44,
        159, 60, 251, 217, 180, 125, 180, 41, 104, 45, 70, 188, 188, 63, 96, 22, 120, 255, 95, 226,
        127, 236, 160, 228, 247, 46, 126, 17, 114, 210, 231, 76, 13, 230, 88, 71, 230, 4, 249, 125,
        209, 154, 192, 113, 166, 19, 18, 237, 186, 212, 215, 8, 162, 251, 156, 166, 196, 114, 172, 119,
        248, 115, 72, 70, 39, 168, 187, 36, 25, 128, 75, 55, 9, 233, 184, 145, 220, 134, 21, 239, 122,
        175, 142, 69, 249, 7, 65, 14, 241, 100, 86, 138, 109, 3, 119, 211, 212, 71, 95, 157, 240, 167,
        84, 16, 57, 185, 13, 230, 139, 2, 0, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary>Compute bit-exact ACE/VBA <c>Sin(x)</c> preserving <c>-0.0</c>.</summary>
    public static double Sin(double x)
    {
        if (x == 0.0)
        {
            return x;
        }
        if (!double.IsFinite(x))
        {
            return BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(x) | QuietNaNBit);
        }
        // The direct interval includes the rounded pi/4: its sine gives the
        // rounding recorded for Tan(0.7853981633974483).
        double absX = Math.Abs(x);
        if (absX <= FracPi4)
        {
            return x + SineCorrection(x);
        }
        (double r, double tail, uint quadrant) = Reduce(absX);
        double result = (quadrant & 1U) == 0U
            ? ReducedSine(r, tail)
            : ReducedCosine(r, tail);
        return (quadrant >= 2U) != double.IsNegative(x)
            ? 0.0 - result
            : result;
    }

    /// <summary>Compute bit-exact ACE/VBA <c>Cos(x)</c>.</summary>
    public static double Cos(double x)
    {
        if (!double.IsFinite(x))
        {
            return BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(x) | QuietNaNBit);
        }
        double absX = Math.Abs(x);
        if (absX < FracPi4)
        {
            return SmallCosine(absX);
        }
        (double r, double tail, uint quadrant) = Reduce(absX);
        double result = (quadrant & 1U) == 0U
            ? ReducedCosine(r, tail)
            : ReducedSine(r, tail);
        return quadrant is 1U or 2U
            ? 0.0 - result
            : result;
    }

    /// <summary>Compute bit-exact ACE/VBA <c>Tan(x) = Sin(x) / Cos(x)</c>.</summary>
    public static double Tan(double x) => Sin(x) / Cos(x);

    private static double SineCorrection(double x)
    {
        double x2 = x * x;
        double x4 = x2 * x2;
        double x6 = x4 * x2;
        double low = S1 + x2 * (S2 + x2 * S3);
        double high = x6 * (S4 + x2 * (S5 + x2 * S6));
        return (x * x2) * (low + high);
    }

    private static double ReducedSine(double x, double tail)
    {
        // Near a multiple of pi/2, VBA/ACE uses the leading remainder with a cubic
        // correction. Adding the low remainder changes the last bit in some cases.
        if (Math.Abs(x) < TwoToNeg13)
        {
            return x - (x * (x * x)) * (1.0 / 6.0);
        }
        double halfSquare = 0.5 * (x * x);
        return (tail + (SineCorrection(x) - halfSquare * tail)) + x;
    }

    private static double ReducedCosine(double x, double tail)
    {
        double x2 = x * x;
        double x4 = x2 * x2;
        double x6 = x4 * x2;
        double low = C1 + x2 * (C2 + x2 * C3);
        double high = x6 * (C4 + x2 * (C5 + x2 * C6));
        double halfSquare = 0.5 * x2;
        double negRoundedLeading = halfSquare - 1.0;
        double rounding = (1.0 + negRoundedLeading) - halfSquare;
        return (x4 * (low + high) + (rounding - x * tail)) - negRoundedLeading;
    }

    private static double SmallCosine(double x)
    {
        if (x < TwoToNeg27)
        {
            return 1.0;
        }
        double x2 = x * x;
        if (x < TwoToNeg13)
        {
            return 1.0 - 0.5 * x2;
        }
        double x4 = x2 * x2;
        double x8 = x4 * x4;
        double correction = (x4 * (C1 + x2 * C2) + x8 * (C3 + x2 * C4)) + (x4 * x8) * (C5 + x2 * C6);
        double negHalfSquare = -0.5 * x2;
        double leading = 1.0 + negHalfSquare;
        double rounding = (1.0 - leading) + negHalfSquare;
        return (rounding + correction) + leading;
    }

    private static (double R, double Tail, uint Quadrant) Reduce(double x)
    {
        if (x >= 500_000.0)
        {
            return ReduceLarge(x);
        }
        uint multiple = (uint)(x * Frac2Pi + 0.5);
        double n = multiple;
        double lead = x - n * Pi2Lead;
        double tail = n * Pi2Tail;
        double r = lead - tail;
        // A near multiple of pi/2 cancels enough bits to need another split.
        int exponent = (int)(BitConverter.DoubleToUInt64Bits(x) >> 52);
        int rExponent = (int)(BitConverter.DoubleToUInt64Bits(Math.Abs(r)) >> 52);
        if (exponent - rExponent > 15)
        {
            double oldLead = lead;
            double tailLead = n * Pi2TailLead;
            lead = oldLead - tailLead;
            tail = n * Pi2TailTail - ((oldLead - lead) - tailLead);
            r = lead - tail;
        }
        return (r, (lead - r) - tail, multiple & 3U);
    }

    private static (double R, double Tail, uint Quadrant) ReduceLarge(double x)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(x);
        uint exponent = (uint)(bits >> 52) - 1023U;
        UInt128 mantissa = (bits & MantissaMask) | (1UL << 52);
        int offset = 134 - (int)(exponent / 8U);
        ReadOnlySpan<byte> twoOverPi = TwoOverPi;
        ulong w0 = BinaryPrimitives.ReadUInt64LittleEndian(twoOverPi.Slice(offset, 8));
        ulong w1 = BinaryPrimitives.ReadUInt64LittleEndian(twoOverPi.Slice(offset + 8, 8));
        ulong w2 = BinaryPrimitives.ReadUInt64LittleEndian(twoOverPi.Slice(offset + 16, 8));
        UInt128 loProduct = (UInt128)w0 * mantissa;
        UInt128 midProduct = (UInt128)w1 * mantissa + (loProduct >> 64);
        ulong lo = (ulong)loProduct;
        ulong mid = (ulong)midProduct;
        ulong hi = unchecked(w2 * (ulong)mantissa + (ulong)(midProduct >> 64));
        int fractionalBits = 54 - (int)(exponent % 8U);
        ulong half = (hi >> (fractionalBits - 1)) & 1UL;
        uint quadrant = (uint)(((hi >> fractionalBits) + half) & 3UL);
        // When rounding up, the remainder is negative. Complementing the product
        // gives its magnitude to the accuracy needed by the floating-point splits.
        if (half != 0UL)
        {
            hi = ~hi;
            mid = ~mid;
            lo = ~lo;
        }
        hi &= (1UL << fractionalBits) - 1UL;

        // Scale the fixed-point remainder and split it into two truncated doubles.
        int binaryScale = -fractionalBits;
        if (hi == 0UL)
        {
            (hi, mid, lo) = (mid, lo, 0UL);
            binaryScale -= 64;
        }
        if (hi == 0UL)
        {
            (hi, mid, lo) = (mid, 0UL, 0UL);
            binaryScale -= 64;
        }
        if (hi == 0UL)
        {
            return (0.0, 0.0, quadrant);
        }
        int highest = 63 - BitOperations.LeadingZeroCount(hi);
        ulong headBits;
        ulong tailBits;
        if (highest < 52)
        {
            int shift = 52 - highest;
            headBits = (hi << shift) | (mid >> (64 - shift));
            tailBits = (mid << shift) | (lo >> (64 - shift));
        }
        else if (highest > 52)
        {
            int shift = highest - 52;
            headBits = hi >> shift;
            tailBits = (mid >> shift) | (hi << (64 - shift));
        }
        else
        {
            headBits = hi;
            tailBits = mid;
        }
        ulong sign = half << 63;
        ulong biasedExponent = (ulong)(binaryScale + highest + 1023);
        double head = BitConverter.UInt64BitsToDouble(sign | (biasedExponent << 52) | (headBits & MantissaMask));
        double tail;
        if (tailBits == 0UL)
        {
            tail = 0.0;
        }
        else
        {
            int shift = BitOperations.LeadingZeroCount(tailBits);
            ulong tailExponent = biasedExponent - (ulong)(53 + shift);
            ulong significand = (tailBits << shift) >> 11;
            tail = BitConverter.UInt64BitsToDouble(sign | (tailExponent << 52) | (significand & MantissaMask));
        }

        double headHigh = BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(head) & ~((1UL << 27) - 1UL));
        double headLow = head - headHigh;
        double product = FracPi2 * head;
        double productTail = (((Pi2Part1 * headHigh - product) + Pi2Part1 * headLow)
            + Pi2Part2 * headHigh)
            + Pi2Part2 * headLow;
        productTail = productTail + (Pi2Part3 * head + FracPi2 * tail);
        double r = product + productTail;
        return (r, (product - r) + productTail, quadrant);
    }
}
