using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using CalcDb.Values.Temporary;
using System.Runtime.CompilerServices;

namespace CalcDb.Values.Scalar;

/// <summary>
/// Portable off-Windows <see cref="TextCollation"/> for <see cref="TextCompareMode.Text"/> (VBA
/// <c>Option Compare Text</c>, <c>InStr</c>/<c>StrComp</c>/<c>Replace</c> compare=1).
/// Splits on embedded <c>U+0000</c> identically to <c>WindowsTextCollation</c> (so embedded NUL sorts after
/// end-of-string), expands Windows NLS linguistic ligatures (<c>ß</c> -> <c>ss</c>, <c>æ</c> -> <c>ae</c>,
/// <c>œ</c> -> <c>oe</c>), and delegates to <see cref="CompareInfo"/> with
/// <see cref="CompareOptions.IgnoreCase"/> | <see cref="CompareOptions.IgnoreKanaType"/> |
/// <see cref="CompareOptions.IgnoreWidth"/> (falling back to a self-contained Windows Latin-1/combining weight
/// comparator in invariant-globalization hosts such as WASM). Allocates zero heap bytes on the warm path.
/// </summary>
public sealed class PortableTextCollation : TextCollation
{
    private const CompareOptions TextOptions =
        CompareOptions.IgnoreCase | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;

    private const int StackExpandChars = 256;

    private static readonly bool IsInvariantGlobalization = DetectInvariantGlobalization();
    private static readonly ConcurrentDictionary<uint, PortableTextCollation> Cache = new();

    private readonly bool _validLocale;
    private readonly CompareInfo? _compareInfo;

    private PortableTextCollation(uint lcid)
    {
        Lcid = lcid;
        Identity = "portable-text/" + lcid.ToString(CultureInfo.InvariantCulture);
        _validLocale = lcid is 0 or 0x0400 or 0x0800 || StandIns.IsValidLcid(lcid);
        if (_validLocale && !IsInvariantGlobalization)
        {
            _compareInfo = ResolveCompareInfo(lcid);
        }
    }

    /// <summary>The Windows LCID this collation compares under.</summary>
    public uint Lcid { get; }

    public override string Identity { get; }

    /// <summary>The cached portable Text collation for <paramref name="lcid"/>.</summary>
    public static PortableTextCollation For(uint lcid) =>
        Cache.GetOrAdd(lcid, static id => new PortableTextCollation(id));

    public override int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right) =>
        TryCompare(left, right, out int order)
            ? order
            : throw new InvalidOperationException($"PortableTextCollation failed for invalid LCID {Lcid}.");

    public override bool TryCompare(ReadOnlySpan<char> left, ReadOnlySpan<char> right, out int order)
    {
        if (!_validLocale)
        {
            order = 0;
            return false;
        }
        while (true)
        {
            int nl = left.IndexOf('\0');
            int nr = right.IndexOf('\0');
            ReadOnlySpan<char> segL = nl < 0 ? left : left[..nl];
            ReadOnlySpan<char> segR = nr < 0 ? right : right[..nr];
            int cmp = segL.IsEmpty && segR.IsEmpty ? 0 : CompareSegment(segL, segR);
            if (cmp != 0)
            {
                order = cmp < 0 ? -1 : 1;
                return true;
            }
            if (nl < 0 && nr < 0)
            {
                order = 0;
                return true;
            }
            if (nl < 0)
            {
                order = -1;
                return true;
            }
            if (nr < 0)
            {
                order = 1;
                return true;
            }
            left = left[(nl + 1)..];
            right = right[(nr + 1)..];
        }
    }

    private int CompareSegment(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (_compareInfo is { } ci)
        {
            bool expL = NeedsWindowsNormalization(left);
            bool expR = NeedsWindowsNormalization(right);
            if (!expL && !expR)
            {
                return Math.Sign(ci.Compare(left, right, TextOptions));
            }
            return CompareExpanded(ci, left, expL, right, expR);
        }
        return CompareInvariantFallback(left, right);
    }

    private static bool NeedsWindowsNormalization(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] is '\u00DF' or '\u1E9E' or '\u00E6' or '\u00C6' or '\u0153' or '\u0152' or '\u00DE' or '\u00FE' or '\uFFFE')
            {
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CompareExpanded(CompareInfo ci, ReadOnlySpan<char> left, bool expL, ReadOnlySpan<char> right, bool expR)
    {
        int capL = expL ? checked(left.Length * 2) : 0;
        int capR = expR ? checked(right.Length * 2) : 0;
        char[]? rentL = capL > StackExpandChars ? ArrayPool<char>.Shared.Rent(capL) : null;
        char[]? rentR = capR > StackExpandChars ? ArrayPool<char>.Shared.Rent(capR) : null;
        Span<char> bufL = rentL is not null ? rentL.AsSpan(0, capL) : stackalloc char[Math.Min(capL, StackExpandChars)];
        Span<char> bufR = rentR is not null ? rentR.AsSpan(0, capR) : stackalloc char[Math.Min(capR, StackExpandChars)];
        try
        {
            ReadOnlySpan<char> effL = expL ? NormalizeWindowsSegment(left, bufL) : left;
            ReadOnlySpan<char> effR = expR ? NormalizeWindowsSegment(right, bufR) : right;
            return Math.Sign(ci.Compare(effL, effR, TextOptions));
        }
        finally
        {
            if (rentL is not null) ArrayPool<char>.Shared.Return(rentL);
            if (rentR is not null) ArrayPool<char>.Shared.Return(rentR);
        }
    }

    private static ReadOnlySpan<char> NormalizeWindowsSegment(ReadOnlySpan<char> src, Span<char> dst)
    {
        int pos = 0;
        for (int i = 0; i < src.Length; i++)
        {
            switch (src[i])
            {
                case '\uFFFE':
                    // Windows CompareStringW treats U+FFFE as zero-weight/ignorable, whereas ICU treats it
                    // as a non-ignorable UCA merge separator; strip it for parity (r-def-expr-sql/str-self-join-equality-classes #21).
                    break;
                case '\u00DF':
                case '\u1E9E':
                    dst[pos++] = 's';
                    dst[pos++] = 's';
                    break;
                case '\u00E6':
                case '\u00C6':
                    dst[pos++] = 'a';
                    dst[pos++] = 'e';
                    break;
                case '\u0153':
                case '\u0152':
                    dst[pos++] = 'o';
                    dst[pos++] = 'e';
                    break;
                case '\u00DE':
                case '\u00FE':
                    dst[pos++] = 't';
                    dst[pos++] = 'h';
                    break;
                default:
                    dst[pos++] = src[i];
                    break;
            }
        }
        return dst[..pos];
    }

    private static bool DetectInvariantGlobalization()
    {
        try
        {
            CompareInfo ci = CultureInfo.GetCultureInfo("en-US").CompareInfo;
            // In InvariantGlobalization mode, CompareInfo degrades to ordinal code-point order:
            // 'é' (U+00E9) sorts AFTER 'f' (U+0066) instead of between 'e' and 'f', and fullwidth 'Ａ' != 'a'.
            return ci.Compare("é", "f", TextOptions) >= 0 || ci.Compare("Ａ", "a", TextOptions) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static CompareInfo ResolveCompareInfo(uint lcid)
    {
        string name = lcid switch
        {
            0x0000 or 0x0400 or 0x0800 or 0x0409 => "en-US",
            0x007F => "",
            0x1C09 => "en-ZA",
            0x0809 => "en-GB",
            0x0407 => "de-DE",
            0x040C => "fr-FR",
            0x040A or 0x0C0A => "es-ES",
            0x0410 => "it-IT",
            0x0413 => "nl-NL",
            0x0416 => "pt-BR",
            0x0419 => "ru-RU",
            0x041D => "sv-SE",
            0x041F => "tr-TR",
            0x0411 => "ja-JP",
            0x0804 => "zh-CN",
            0x0412 => "ko-KR",
            0x0404 => "zh-TW",
            _ => "en-US",
        };
        try
        {
            return string.IsNullOrEmpty(name)
                ? CultureInfo.InvariantCulture.CompareInfo
                : CultureInfo.GetCultureInfo(name).CompareInfo;
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.GetCultureInfo("en-US").CompareInfo;
        }
    }

    // ---- Self-contained Windows Latin-1 / combining weight fallback for InvariantGlobalization (WASM) -------------------
    // Default Latin-1 weights matching CalcVBA's string_compare.rs (Microsoft Windows 11 Sorting Weight Table).

    private static readonly uint[] Latin1Weights =
    [
        0x0000_0000, 0x0603_0202, 0x0604_0202, 0x0605_0202, 0x0606_0202, 0x0607_0202, 0x0608_0202, 0x0609_0202,
        0x060A_0202, 0x0705_0202, 0x0706_0202, 0x0707_0202, 0x0708_0202, 0x0709_0202, 0x060B_0202, 0x060C_0202,
        0x060D_0202, 0x060E_0202, 0x060F_0202, 0x0610_0202, 0x0611_0202, 0x0612_0202, 0x0613_0202, 0x0614_0202,
        0x0615_0202, 0x0616_0202, 0x0617_0202, 0x0618_0202, 0x0619_0202, 0x061A_0202, 0x061B_0202, 0x061C_0202,
        0x0702_0202, 0x071C_0202, 0x071D_0202, 0x071F_0202, 0x0721_0202, 0x0723_0202, 0x0725_0202, 0x0680_0202,
        0x0727_0202, 0x072A_0202, 0x072D_0202, 0x0803_0202, 0x072F_0202, 0x0682_0202, 0x0733_0202, 0x0735_0202,
        0x0D03_0202, 0x0D1A_0202, 0x0D1C_0202, 0x0D1E_0202, 0x0D20_0202, 0x0D22_0202, 0x0D24_0202, 0x0D26_0202,
        0x0D28_0202, 0x0D2A_0202, 0x0737_0202, 0x073A_0202, 0x080E_0202, 0x0812_0202, 0x0814_0202, 0x073C_0202,
        0x073E_0202, 0x0E02_0212, 0x0E09_0212, 0x0E0A_0212, 0x0E1A_0212, 0x0E21_0212, 0x0E23_0212, 0x0E25_0212,
        0x0E2C_0212, 0x0E32_0212, 0x0E35_0212, 0x0E36_0212, 0x0E48_0212, 0x0E51_0212, 0x0E70_0212, 0x0E7C_0212,
        0x0E7E_0212, 0x0E89_0212, 0x0E8A_0212, 0x0E91_0212, 0x0E99_0212, 0x0E9F_0212, 0x0EA2_0212, 0x0EA4_0212,
        0x0EA6_0212, 0x0EA7_0212, 0x0EA9_0212, 0x073F_0202, 0x0741_0202, 0x0742_0202, 0x0743_0202, 0x0744_0202,
        0x0748_0202, 0x0E02_0202, 0x0E09_0202, 0x0E0A_0202, 0x0E1A_0202, 0x0E21_0202, 0x0E23_0202, 0x0E25_0202,
        0x0E2C_0202, 0x0E32_0202, 0x0E35_0202, 0x0E36_0202, 0x0E48_0202, 0x0E51_0202, 0x0E70_0202, 0x0E7C_0202,
        0x0E7E_0202, 0x0E89_0202, 0x0E8A_0202, 0x0E91_0202, 0x0E99_0202, 0x0E9F_0202, 0x0EA2_0202, 0x0EA4_0202,
        0x0EA6_0202, 0x0EA7_0202, 0x0EA9_0202, 0x074A_0202, 0x074C_0202, 0x074E_0202, 0x0750_0202, 0x061D_0202,
        0x0CFA_1D02, 0x0CFA_1E02, 0x0CFA_1F02, 0x0CFA_2002, 0x0CFA_2102, 0x0CFA_2202, 0x0CFA_2302, 0x0CFA_2402,
        0x0CFA_2502, 0x0CFA_2602, 0x0CFA_2702, 0x0CFA_2802, 0x0CFA_2902, 0x0CFA_2A02, 0x0CFA_2B02, 0x0CFA_2C02,
        0x0CFA_2D02, 0x0CFA_2E02, 0x0CFA_2F02, 0x0CFA_3002, 0x0CFA_3102, 0x0CFA_3202, 0x0CFA_3302, 0x0CFA_3402,
        0x0CFA_3502, 0x0CFA_3602, 0x0CFA_3702, 0x0CFA_3802, 0x0CFA_3902, 0x0CFA_3A02, 0x0CFA_3B02, 0x0CFA_3C02,
        0x0704_0202, 0x0751_0202, 0x0797_0202, 0x0798_0202, 0x0799_0202, 0x079A_0202, 0x0752_0202, 0x0A06_0202,
        0x0753_0202, 0x0A07_0202, 0x0E02_030E, 0x0818_0202, 0x0A08_0202, 0x0000_0000, 0x0A09_0202, 0x0754_0202,
        0x0A0A_0202, 0x0817_0202, 0x0D1C_020E, 0x0D1E_020E, 0x0755_0202, 0x0A0B_0202, 0x0A0C_0202, 0x0A0D_0202,
        0x0756_0202, 0x0D1A_020E, 0x0E7C_030E, 0x081A_0202, 0x0D0D_0202, 0x0D11_0202, 0x0D15_0202, 0x0757_0202,
        0x0E02_0F12, 0x0E02_0E12, 0x0E02_1212, 0x0E02_1912, 0x0E02_1312, 0x0E02_1A12, 0x0000_0000, 0x0E0A_1C12,
        0x0E21_0F12, 0x0E21_0E12, 0x0E21_1212, 0x0E21_1312, 0x0E32_0F12, 0x0E32_0E12, 0x0E32_1212, 0x0E32_1312,
        0x0E1A_6812, 0x0E70_1912, 0x0E7C_0F12, 0x0E7C_0E12, 0x0E7C_1212, 0x0E7C_1912, 0x0E7C_1312, 0x081C_0202,
        0x0E7C_2112, 0x0E9F_0F12, 0x0E9F_0E12, 0x0E9F_1212, 0x0E9F_1312, 0x0EA7_0E12, 0x0000_0000, 0x0000_0000,
        0x0E02_0F02, 0x0E02_0E02, 0x0E02_1202, 0x0E02_1902, 0x0E02_1302, 0x0E02_1A02, 0x0000_0000, 0x0E0A_1C02,
        0x0E21_0F02, 0x0E21_0E02, 0x0E21_1202, 0x0E21_1302, 0x0E32_0F02, 0x0E32_0E02, 0x0E32_1202, 0x0E32_1302,
        0x0E1A_6802, 0x0E70_1902, 0x0E7C_0F02, 0x0E7C_0E02, 0x0E7C_1202, 0x0E7C_1902, 0x0E7C_1302, 0x081D_0202,
        0x0E7C_2102, 0x0E9F_0F02, 0x0E9F_0E02, 0x0E9F_1202, 0x0E9F_1302, 0x0EA7_0E02, 0x0000_0000, 0x0EA7_1302,
    ];

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int CompareInvariantFallback(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        int capL = Math.Max(1, checked(left.Length * 2));
        int capR = Math.Max(1, checked(right.Length * 2));
        char[]? rentL = capL > StackExpandChars ? ArrayPool<char>.Shared.Rent(capL) : null;
        char[]? rentR = capR > StackExpandChars ? ArrayPool<char>.Shared.Rent(capR) : null;
        Span<char> bufL = rentL is not null ? rentL.AsSpan(0, capL) : stackalloc char[Math.Min(capL, StackExpandChars)];
        Span<char> bufR = rentR is not null ? rentR.AsSpan(0, capR) : stackalloc char[Math.Min(capR, StackExpandChars)];
        try
        {
            ReadOnlySpan<char> fl = FoldForFallback(left, bufL);
            ReadOnlySpan<char> fr = FoldForFallback(right, bufR);
            int cmp = ComparePrimaryWeights(fl, fr);
            if (cmp != 0) return cmp;
            return CompareAccentWeights(fl, fr);
        }
        finally
        {
            if (rentL is not null) ArrayPool<char>.Shared.Return(rentL);
            if (rentR is not null) ArrayPool<char>.Shared.Return(rentR);
        }
    }

    private static ReadOnlySpan<char> FoldForFallback(ReadOnlySpan<char> src, Span<char> dst)
    {
        int pos = 0;
        for (int i = 0; i < src.Length; i++)
        {
            char c = src[i];
            if (c == '\uFFFE') continue;
            // Normalize fullwidth ASCII and katakana -> hiragana to match NORM_IGNOREWIDTH | NORM_IGNOREKANATYPE.
            if (c == '\u3000') c = ' ';
            else if (c is >= '\uFF01' and <= '\uFF5E') c = (char)(c - 0xFF01 + 0x0021);
            else if (c is >= '\u30A1' and <= '\u30F6') c = (char)(c - 0x60);

            char lower = char.ToLowerInvariant(c);
            switch (lower)
            {
                case '\u00DF': dst[pos++] = 's'; dst[pos++] = 's'; break;
                case '\u00E6': dst[pos++] = 'a'; dst[pos++] = 'e'; break;
                case '\u0153': dst[pos++] = 'o'; dst[pos++] = 'e'; break;
                case '\u00FE': dst[pos++] = 't'; dst[pos++] = 'h'; break;
                default: dst[pos++] = lower; break;
            }
        }
        return dst[..pos];
    }

    private static uint PrimaryOf(char c) =>
        c <= 0xFF ? (Latin1Weights[c] >> 16) : (0x10000u + c);

    private static byte AccentOf(char c) =>
        c <= 0xFF ? (byte)((Latin1Weights[c] >> 8) & 0xFF) : (byte)2;

    private static int ComparePrimaryWeights(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int ia = 0, ib = 0;
        while (true)
        {
            while (ia < a.Length && PrimaryOf(a[ia]) == 0) ia++;
            while (ib < b.Length && PrimaryOf(b[ib]) == 0) ib++;
            if (ia == a.Length || ib == b.Length)
            {
                return (ia < a.Length ? 1 : 0) - (ib < b.Length ? 1 : 0);
            }
            uint pa = PrimaryOf(a[ia++]);
            uint pb = PrimaryOf(b[ib++]);
            if (pa != pb)
            {
                return pa < pb ? -1 : 1;
            }
        }
    }

    private static int CompareAccentWeights(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int ia = 0, ib = 0;
        while (true)
        {
            while (ia < a.Length && PrimaryOf(a[ia]) == 0) ia++;
            while (ib < b.Length && PrimaryOf(b[ib]) == 0) ib++;
            if (ia == a.Length || ib == b.Length)
            {
                return (ia < a.Length ? 1 : 0) - (ib < b.Length ? 1 : 0);
            }
            byte aa = AccentOf(a[ia++]);
            byte ab = AccentOf(b[ib++]);
            if (aa != ab)
            {
                return aa < ab ? -1 : 1;
            }
        }
    }
}
