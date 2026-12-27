// TEMPORARY (owner decision 2026-11-20, docs/work/oleaut32-usage.md "Temporary C# stand-ins"):
// Portable C# stand-ins for Windows locale/codepage/case-mapping APIs (IsValidLocale, GetLocaleInfoW,
// WideCharToMultiByte, MultiByteToWideChar, LCMapStringW, LCMapStringA), VarDateFromStr, and
// locale-aware numeric/date parsing and formatting behind VariantChangeTypeEx / VarDecFromStr / VarBstrFromDec.
// Every admitted behavior is verified directly against Windows oleaut32.dll / kernel32.dll in StandInComparisonTests.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Foundation;

namespace CalcDb.Values.Temporary;

internal static unsafe partial class StandIns
{
    private const uint LocaleIDefaultAnsiCodePage = 0x00001004;
    private const uint LocaleIFirstDayOfWeek = 0x0000100C;
    private const uint LocaleIFirstWeekOfYear = 0x0000100D;

    private const uint LcMapLowercase = 0x00000100;
    private const uint LcMapUppercase = 0x00000200;

    private const uint VarTimeValueOnly = 0x00000001;
    private const uint VarDateValueOnly = 0x00000002;

    internal enum LocaleDateOrder : byte
    {
        MonthDayYear,
        DayMonthYear,
        YearMonthDay,
    }

    internal readonly record struct LocaleProfile(
        uint Lcid,
        uint AnsiCodePage,
        char DecimalSep,
        char GroupSep,
        bool AllowAsciiSpaceGroupSep,
        string CurrencySymbol,
        LocaleDateOrder DateOrder,
        string ShortDatePattern,
        string LongTimePattern,
        string AmDesignator,
        string PmDesignator,
        bool EnglishMonthNames,
        int FirstDayOfWeekWin, // 0=Mon..6=Sun
        int FirstWeekOfYearWin // 0=Jan1, 1=FirstFullWeek, 2=FirstFourDays
    );

    private static readonly LocaleProfile ProfileEnUs = new(
        0x0409, 1252, '.', ',', false, "$", LocaleDateOrder.MonthDayYear,
        "M/d/yyyy", "h:mm:ss tt", "AM", "PM", true, 6, 0);

    private static readonly LocaleProfile ProfileInvariant = new(
        0x007F, 1252, '.', ',', false, "\u00A4", LocaleDateOrder.MonthDayYear,
        "MM/dd/yyyy", "HH:mm:ss", "AM", "PM", true, 6, 0);

    private static readonly LocaleProfile ProfileEnZa = new(
        0x1C09, 1252, '.', '\u00A0', true, "R", LocaleDateOrder.YearMonthDay,
        "yyyy/MM/dd", "HH:mm:ss", "am", "pm", true, 6, 0);

    private static readonly LocaleProfile ProfileEnGb = new(
        0x0809, 1252, '.', ',', false, "\u00A3", LocaleDateOrder.DayMonthYear,
        "dd/MM/yyyy", "HH:mm:ss", "AM", "PM", true, 0, 2);

    private static readonly LocaleProfile ProfileDeDe = new(
        0x0407, 1252, ',', '.', false, "\u20AC", LocaleDateOrder.DayMonthYear,
        "dd.MM.yyyy", "HH:mm:ss", "", "", false, 0, 2);

    private static readonly LocaleProfile ProfileFrFr = new(
        0x040C, 1252, ',', '\u202F', true, "\u20AC", LocaleDateOrder.DayMonthYear,
        "dd/MM/yyyy", "HH:mm:ss", "", "", false, 0, 2);

    private static readonly LocaleProfile ProfileEsEs = new(
        0x0C0A, 1252, ',', '.', false, "\u20AC", LocaleDateOrder.DayMonthYear,
        "dd/MM/yyyy", "H:mm:ss", "", "", false, 0, 2);

    private static readonly LocaleProfile ProfileItIt = new(
        0x0410, 1252, ',', '.', false, "\u20AC", LocaleDateOrder.DayMonthYear,
        "dd/MM/yyyy", "HH:mm:ss", "", "", false, 0, 2);

    private static readonly LocaleProfile ProfileNlNl = new(
        0x0413, 1252, ',', '.', false, "\u20AC", LocaleDateOrder.DayMonthYear,
        "d-M-yyyy", "HH:mm:ss", "", "", false, 0, 2);

    private static readonly LocaleProfile ProfilePtBr = new(
        0x0416, 1252, ',', '.', false, "R$", LocaleDateOrder.DayMonthYear,
        "dd/MM/yyyy", "HH:mm:ss", "", "", false, 6, 0);

    private static readonly LocaleProfile ProfileRuRu = new(
        0x0419, 1251, ',', '\u00A0', true, "\u20BD", LocaleDateOrder.DayMonthYear,
        "dd.MM.yyyy", "H:mm:ss", "", "", false, 0, 2);

    private static readonly LocaleProfile ProfileSvSe = new(
        0x041D, 1252, ',', '\u00A0', true, "kr", LocaleDateOrder.YearMonthDay,
        "yyyy-MM-dd", "HH:mm:ss", "", "", false, 0, 2);

    private static readonly LocaleProfile ProfileTrTr = new(
        0x041F, 1254, ',', '.', false, "\u20BA", LocaleDateOrder.DayMonthYear,
        "d.MM.yyyy", "HH:mm:ss", "\u00D6\u00D6", "\u00D6S", false, 0, 0);

    internal static bool TryGetLocaleProfile(uint lcid, out LocaleProfile profile)
    {
        switch (lcid)
        {
            case 0x0000:
            case 0x0400:
            case 0x0800:
            case 0x0409:
                profile = ProfileEnUs;
                return true;
            case 0x007F:
                profile = ProfileInvariant;
                return true;
            case 0x1C09:
                profile = ProfileEnZa;
                return true;
            case 0x0809:
                profile = ProfileEnGb;
                return true;
            case 0x0407:
                profile = ProfileDeDe;
                return true;
            case 0x040C:
                profile = ProfileFrFr;
                return true;
            case 0x040A:
            case 0x0C0A:
                profile = ProfileEsEs;
                return true;
            case 0x0410:
                profile = ProfileItIt;
                return true;
            case 0x0413:
                profile = ProfileNlNl;
                return true;
            case 0x0416:
                profile = ProfilePtBr;
                return true;
            case 0x0419:
                profile = ProfileRuRu;
                return true;
            case 0x041D:
                profile = ProfileSvSe;
                return true;
            case 0x041F:
                profile = ProfileTrTr;
                return true;
            default:
                profile = default;
                return false;
        }
    }

    // MS-LCID §2.2 installed specific Windows LCIDs and alternate sorts (sorted ascending for binary search).
    // Excludes neutral language IDs (0x0001..0x007E, 0x0080..0x0092) and special defaults (0x0000, 0x0400, 0x0800),
    // which Windows IsValidLocale rejects (returning 0), while keeping LOCALE_INVARIANT (0x007F).
    private static readonly uint[] WindowsLcids =
    [
        0x007F, 0x0401, 0x0402, 0x0403, 0x0404, 0x0405, 0x0406, 0x0407,
        0x0408, 0x0409, 0x040A, 0x040B, 0x040C, 0x040D, 0x040E, 0x040F,
        0x0410, 0x0411, 0x0412, 0x0413, 0x0414, 0x0415, 0x0416, 0x0417,
        0x0418, 0x0419, 0x041A, 0x041B, 0x041C, 0x041D, 0x041E, 0x041F,
        0x0420, 0x0421, 0x0422, 0x0423, 0x0424, 0x0425, 0x0426, 0x0427,
        0x0428, 0x0429, 0x042A, 0x042B, 0x042C, 0x042D, 0x042E, 0x042F,
        0x0430, 0x0431, 0x0432, 0x0433, 0x0434, 0x0435, 0x0436, 0x0437,
        0x0438, 0x0439, 0x043A, 0x043B, 0x043D, 0x043E, 0x043F, 0x0440,
        0x0441, 0x0442, 0x0443, 0x0444, 0x0445, 0x0446, 0x0447, 0x0448,
        0x0449, 0x044A, 0x044B, 0x044C, 0x044D, 0x044E, 0x044F, 0x0450,
        0x0451, 0x0452, 0x0453, 0x0454, 0x0455, 0x0456, 0x0457, 0x045A,
        0x045B, 0x045C, 0x045D, 0x045E, 0x045F, 0x0460, 0x0461, 0x0462,
        0x0463, 0x0464, 0x0465, 0x0467, 0x0468, 0x046A, 0x046B, 0x046C,
        0x046D, 0x046E, 0x046F, 0x0470, 0x0471, 0x0472, 0x0473, 0x0474,
        0x0475, 0x0476, 0x0477, 0x0478, 0x047A, 0x047C, 0x047E, 0x0480,
        0x0481, 0x0482, 0x0483, 0x0484, 0x0485, 0x0487, 0x0488, 0x048C,
        0x0491, 0x0492, 0x0501, 0x05FE, 0x0801, 0x0803, 0x0804, 0x0807,
        0x0809, 0x080A, 0x080C, 0x0810, 0x0813, 0x0814, 0x0816, 0x0818,
        0x0819, 0x081A, 0x081D, 0x0820, 0x082E, 0x0832, 0x083B, 0x083C,
        0x083E, 0x0845, 0x0846, 0x0849, 0x0859, 0x085D, 0x085F, 0x0860,
        0x0861, 0x0867, 0x086B, 0x0873, 0x09FF, 0x0C00, 0x0C01, 0x0C04,
        0x0C07, 0x0C09, 0x0C0A, 0x0C0C, 0x0C1A, 0x0C3B, 0x0C50, 0x0C51,
        0x0C6B, 0x1000, 0x1001, 0x1004, 0x1007, 0x1009, 0x100A, 0x100C,
        0x101A, 0x103B, 0x105F, 0x1401, 0x1404, 0x1407, 0x1409, 0x140A,
        0x140C, 0x141A, 0x143B, 0x1801, 0x1809, 0x180A, 0x180C, 0x181A,
        0x183B, 0x1C01, 0x1C09, 0x1C0A, 0x1C0C, 0x1C1A, 0x1C3B, 0x2000,
        0x2001, 0x2009, 0x200A, 0x200C, 0x201A, 0x203B, 0x2400, 0x2401,
        0x240A, 0x240C, 0x241A, 0x243B, 0x2800, 0x2801, 0x2809, 0x280A,
        0x280C, 0x281A, 0x2C00, 0x2C01, 0x2C09, 0x2C0A, 0x2C0C, 0x2C1A,
        0x3000, 0x3001, 0x3009, 0x300A, 0x300C, 0x301A, 0x3400, 0x3401,
        0x3409, 0x340A, 0x340C, 0x3800, 0x3801, 0x380A, 0x380C, 0x3C00,
        0x3C01, 0x3C09, 0x3C0A, 0x3C0C, 0x4000, 0x4001, 0x4009, 0x400A,
        0x4400, 0x4409, 0x440A, 0x4800, 0x4809, 0x480A, 0x4C00, 0x4C09,
        0x4C0A, 0x500A, 0x540A, 0x5C0A, 0x641A, 0x681A, 0x6C1A, 0x701A,
        0x703B, 0x742C, 0x743B, 0x7804, 0x7814, 0x781A, 0x782C, 0x783B,
        0x7843, 0x7850, 0x785D, 0x785F, 0x7C04, 0x7C14, 0x7C1A, 0x7C28,
        0x7C2E, 0x7C3B, 0x7C43, 0x7C46, 0x7C50, 0x7C59, 0x7C5C, 0x7C5D,
        0x7C5F, 0x7C67, 0x7C68, 0x7C92, 0x0001_007F, 0x0001_0407, 0x0001_040E, 0x0001_0437,
        0x0002_0804, 0x0002_1004, 0x0002_1404, 0x0003_0404, 0x0004_0404, 0x0004_0411, 0x0004_0C04, 0x0004_1404,
        0x0005_0804, 0x0005_1004,
    ];

    internal static bool IsValidLcid(uint lcid) =>
        Array.BinarySearch(WindowsLcids, lcid) >= 0;

    internal static uint AnsiCodePageForLcid(uint lcid)
    {
        if (TryGetLocaleProfile(lcid, out LocaleProfile profile))
        {
            return profile.AnsiCodePage;
        }
        uint primary = lcid & 0x03FFu;
        return primary switch
        {
            0x01 or 0x20 or 0x29 or 0x5F or 0x80 or 0x8C or 0x92 => 1256, // Arabic / Persian / Urdu / ...
            0x02 or 0x19 or 0x22 or 0x23 or 0x28 or 0x2F or 0x40 or 0x44 or 0x50 or 0x6D or 0x85 => 1251, // Cyrillic
            0x04 => (lcid & 0xFC00u) is 0x0400u or 0x0C00u or 0x1400u ? 950u : 936u, // Chinese Trad / Simp
            0x05 or 0x0E or 0x15 or 0x18 or 0x1A or 0x1B or 0x1C or 0x24 or 0x42 => 1250, // Central European
            0x08 => 1253, // Greek
            0x0D => 1255, // Hebrew
            0x11 => 932,  // Japanese
            0x12 => 949,  // Korean
            0x1E => 874,  // Thai
            0x1F or 0x2C or 0x43 => 1254, // Turkish / Azeri / Uzbek
            0x25 or 0x26 or 0x27 => 1257, // Baltic
            0x2A => 1258, // Vietnamese
            0x03 or 0x06 or 0x07 or 0x09 or 0x0A or 0x0B or 0x0C or 0x0F or 0x10 or 0x13 or 0x14
                or 0x16 or 0x17 or 0x1D or 0x21 or 0x2D or 0x2E or 0x32 or 0x34 or 0x35 or 0x36
                or 0x38 or 0x3B or 0x3E or 0x41 or 0x52 or 0x56 or 0x62 or 0x64 or 0x66 or 0x67
                or 0x68 or 0x69 or 0x6A or 0x6B or 0x6C or 0x6E or 0x6F or 0x70 or 0x71 or 0x74
                or 0x75 or 0x76 or 0x79 or 0x7A or 0x7C or 0x7E or 0x82 or 0x83 or 0x84 or 0x86
                or 0x87 or 0x88 or 0x91 => 1252, // Western European / Latin
            _ => 0, // Unicode-only locales (e.g. Hindi 0x39, Armenian 0x2B, Georgian 0x37, Tamil 0x49) report ACP 0
        };
    }

    [UnmanagedCallersOnly]
    private static int IsValidLocale(uint locale, uint flags) =>
        (flags is 0 or 1 or 2) && IsValidLcid(locale) ? 1 : 0;

    [UnmanagedCallersOnly]
    private static int GetLocaleInfoW(uint locale, uint lcType, char* data, int cchData)
    {
        if (cchData < 0 || (cchData > 0 && data is null))
        {
            return 0;
        }
        if (!IsAcceptedLocaleForQuery(locale))
        {
            return 0;
        }
        string? value = lcType switch
        {
            LocaleIDefaultAnsiCodePage => AnsiCodePageForLcid(locale).ToString(CultureInfo.InvariantCulture),
            LocaleIFirstDayOfWeek => TryGetLocaleProfile(locale, out LocaleProfile p1)
                ? p1.FirstDayOfWeekWin.ToString(CultureInfo.InvariantCulture)
                : null,
            LocaleIFirstWeekOfYear => TryGetLocaleProfile(locale, out LocaleProfile p2)
                ? p2.FirstWeekOfYearWin.ToString(CultureInfo.InvariantCulture)
                : null,
            _ => null,
        };
        if (value is null)
        {
            return 0;
        }
        int needed = value.Length + 1;
        if (cchData == 0)
        {
            return needed;
        }
        if (cchData < needed)
        {
            return 0;
        }
        value.AsSpan().CopyTo(new Span<char>(data, value.Length));
        data[value.Length] = '\0';
        return needed;
    }

    // ---- Code Pages: Windows-1252 & Windows-1254 ------------------------------------------------------------------------

    private static readonly char[] Cp1252High =
    [
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178',
    ];

    // Windows-1254 (Turkish) high table 0x80..0x9F + the six 0xD0..0xFE overrides from Latin-1.
    private static readonly char[] Cp1254High =
    [
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u008E', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u009E', '\u0178',
    ];

    // Complete Windows 11 WideCharToMultiByte(1252, 0, ...) BMP best-fit table (452 entries, sorted by UTF-16 code unit).
    private static readonly (ushort From, byte To)[] Cp1252BestFit =
    [
        (0x0100, 0x41), (0x0101, 0x61), (0x0102, 0x41), (0x0103, 0x61), (0x0104, 0x41), (0x0105, 0x61), (0x0106, 0x43), (0x0107, 0x63),
        (0x0108, 0x43), (0x0109, 0x63), (0x010A, 0x43), (0x010B, 0x63), (0x010C, 0x43), (0x010D, 0x63), (0x010E, 0x44), (0x010F, 0x64),
        (0x0110, 0xD0), (0x0111, 0x64), (0x0112, 0x45), (0x0113, 0x65), (0x0114, 0x45), (0x0115, 0x65), (0x0116, 0x45), (0x0117, 0x65),
        (0x0118, 0x45), (0x0119, 0x65), (0x011A, 0x45), (0x011B, 0x65), (0x011C, 0x47), (0x011D, 0x67), (0x011E, 0x47), (0x011F, 0x67),
        (0x0120, 0x47), (0x0121, 0x67), (0x0122, 0x47), (0x0123, 0x67), (0x0124, 0x48), (0x0125, 0x68), (0x0126, 0x48), (0x0127, 0x68),
        (0x0128, 0x49), (0x0129, 0x69), (0x012A, 0x49), (0x012B, 0x69), (0x012C, 0x49), (0x012D, 0x69), (0x012E, 0x49), (0x012F, 0x69),
        (0x0130, 0x49), (0x0131, 0x69), (0x0134, 0x4A), (0x0135, 0x6A), (0x0136, 0x4B), (0x0137, 0x6B), (0x0139, 0x4C), (0x013A, 0x6C),
        (0x013B, 0x4C), (0x013C, 0x6C), (0x013D, 0x4C), (0x013E, 0x6C), (0x0141, 0x4C), (0x0142, 0x6C), (0x0143, 0x4E), (0x0144, 0x6E),
        (0x0145, 0x4E), (0x0146, 0x6E), (0x0147, 0x4E), (0x0148, 0x6E), (0x014C, 0x4F), (0x014D, 0x6F), (0x014E, 0x4F), (0x014F, 0x6F),
        (0x0150, 0x4F), (0x0151, 0x6F), (0x0154, 0x52), (0x0155, 0x72), (0x0156, 0x52), (0x0157, 0x72), (0x0158, 0x52), (0x0159, 0x72),
        (0x015A, 0x53), (0x015B, 0x73), (0x015C, 0x53), (0x015D, 0x73), (0x015E, 0x53), (0x015F, 0x73), (0x0162, 0x54), (0x0163, 0x74),
        (0x0164, 0x54), (0x0165, 0x74), (0x0166, 0x54), (0x0167, 0x74), (0x0168, 0x55), (0x0169, 0x75), (0x016A, 0x55), (0x016B, 0x75),
        (0x016C, 0x55), (0x016D, 0x75), (0x016E, 0x55), (0x016F, 0x75), (0x0170, 0x55), (0x0171, 0x75), (0x0172, 0x55), (0x0173, 0x75),
        (0x0174, 0x57), (0x0175, 0x77), (0x0176, 0x59), (0x0177, 0x79), (0x0179, 0x5A), (0x017A, 0x7A), (0x017B, 0x5A), (0x017C, 0x7A),
        (0x0180, 0x62), (0x0189, 0xD0), (0x0191, 0x83), (0x0197, 0x49), (0x019A, 0x6C), (0x019F, 0x4F), (0x01A0, 0x4F), (0x01A1, 0x6F),
        (0x01AB, 0x74), (0x01AE, 0x54), (0x01AF, 0x55), (0x01B0, 0x75), (0x01B6, 0x7A), (0x01C0, 0x7C), (0x01C3, 0x21), (0x01CD, 0x41),
        (0x01CE, 0x61), (0x01CF, 0x49), (0x01D0, 0x69), (0x01D1, 0x4F), (0x01D2, 0x6F), (0x01D3, 0x55), (0x01D4, 0x75), (0x01D5, 0x55),
        (0x01D6, 0x75), (0x01D7, 0x55), (0x01D8, 0x75), (0x01D9, 0x55), (0x01DA, 0x75), (0x01DB, 0x55), (0x01DC, 0x75), (0x01DE, 0x41),
        (0x01DF, 0x61), (0x01E4, 0x47), (0x01E5, 0x67), (0x01E6, 0x47), (0x01E7, 0x67), (0x01E8, 0x4B), (0x01E9, 0x6B), (0x01EA, 0x4F),
        (0x01EB, 0x6F), (0x01EC, 0x4F), (0x01ED, 0x6F), (0x01F0, 0x6A), (0x0261, 0x67), (0x02B9, 0x27), (0x02BA, 0x22), (0x02BC, 0x27),
        (0x02C4, 0x5E), (0x02C8, 0x27), (0x02C9, 0xAF), (0x02CA, 0xB4), (0x02CB, 0x60), (0x02CD, 0x5F), (0x02DA, 0xB0), (0x0300, 0x60),
        (0x0301, 0xB4), (0x0302, 0x5E), (0x0303, 0x7E), (0x0304, 0xAF), (0x0305, 0xAF), (0x0308, 0xA8), (0x030A, 0xB0), (0x030E, 0x22),
        (0x0327, 0xB8), (0x0331, 0x5F), (0x0332, 0x5F), (0x037E, 0x3B), (0x0393, 0x47), (0x0398, 0x54), (0x03A3, 0x53), (0x03A6, 0x46),
        (0x03A9, 0x4F), (0x03B1, 0x61), (0x03B2, 0xDF), (0x03B4, 0x64), (0x03B5, 0x65), (0x03BC, 0xB5), (0x03C0, 0x70), (0x03C3, 0x73),
        (0x03C4, 0x74), (0x03C6, 0x66), (0x04BB, 0x68), (0x0589, 0x3A), (0x066A, 0x25), (0x2000, 0x20), (0x2001, 0x20), (0x2002, 0x20),
        (0x2003, 0x20), (0x2004, 0x20), (0x2005, 0x20), (0x2006, 0x20), (0x2007, 0xA0), (0x2008, 0x20), (0x2009, 0x20), (0x200A, 0x20),
        (0x2010, 0x2D), (0x2011, 0x2D), (0x2012, 0x2D), (0x2015, 0x2D), (0x2017, 0x3D), (0x201B, 0x27), (0x201F, 0x22), (0x2024, 0xB7),
        (0x202F, 0xA0), (0x2032, 0x27), (0x2033, 0x22), (0x2035, 0x60), (0x2036, 0x22), (0x2044, 0x2F), (0x2070, 0xB0), (0x2074, 0x34),
        (0x2075, 0x35), (0x2076, 0x36), (0x2077, 0x37), (0x2078, 0x38), (0x207F, 0x6E), (0x2080, 0x30), (0x2081, 0x31), (0x2082, 0x32),
        (0x2083, 0x33), (0x2084, 0x34), (0x2085, 0x35), (0x2086, 0x36), (0x2087, 0x37), (0x2088, 0x38), (0x2089, 0x39), (0x20A1, 0xA2),
        (0x20A4, 0xA3), (0x20A7, 0x50), (0x2102, 0x43), (0x2107, 0x45), (0x210A, 0x67), (0x210B, 0x48), (0x210C, 0x48), (0x210D, 0x48),
        (0x210E, 0x68), (0x2110, 0x49), (0x2111, 0x49), (0x2112, 0x4C), (0x2113, 0x6C), (0x2115, 0x4E), (0x2118, 0x50), (0x2119, 0x50),
        (0x211A, 0x51), (0x211B, 0x52), (0x211C, 0x52), (0x211D, 0x52), (0x2124, 0x5A), (0x2128, 0x5A), (0x212A, 0x4B), (0x212B, 0xC5),
        (0x212C, 0x42), (0x212D, 0x43), (0x212E, 0x65), (0x212F, 0x65), (0x2130, 0x45), (0x2131, 0x46), (0x2133, 0x4D), (0x2134, 0x6F),
        (0x2205, 0xD8), (0x2212, 0x2D), (0x2213, 0xB1), (0x2215, 0x2F), (0x2216, 0x5C), (0x2217, 0x2A), (0x2218, 0xB0), (0x2219, 0xB7),
        (0x221A, 0x76), (0x221E, 0x38), (0x2223, 0x7C), (0x2229, 0x6E), (0x2236, 0x3A), (0x223C, 0x7E), (0x2248, 0x98), (0x2261, 0x3D),
        (0x2264, 0x3D), (0x2265, 0x3D), (0x226A, 0xAB), (0x226B, 0xBB), (0x22C5, 0xB7), (0x2302, 0xA6), (0x2303, 0x5E), (0x2310, 0xAC),
        (0x2320, 0x28), (0x2321, 0x29), (0x2329, 0x3C), (0x232A, 0x3E), (0x2500, 0x2D), (0x2502, 0xA6), (0x250C, 0x2B), (0x2510, 0x2B),
        (0x2514, 0x2B), (0x2518, 0x2B), (0x251C, 0x2B), (0x2524, 0xA6), (0x252C, 0x2D), (0x2534, 0x2D), (0x253C, 0x2B), (0x2550, 0x2D),
        (0x2551, 0xA6), (0x2552, 0x2B), (0x2553, 0x2B), (0x2554, 0x2B), (0x2555, 0x2B), (0x2556, 0x2B), (0x2557, 0x2B), (0x2558, 0x2B),
        (0x2559, 0x2B), (0x255A, 0x2B), (0x255B, 0x2B), (0x255C, 0x2B), (0x255D, 0x2B), (0x255E, 0xA6), (0x255F, 0xA6), (0x2560, 0xA6),
        (0x2561, 0xA6), (0x2562, 0xA6), (0x2563, 0xA6), (0x2564, 0x2D), (0x2565, 0x2D), (0x2566, 0x2D), (0x2567, 0x2D), (0x2568, 0x2D),
        (0x2569, 0x2D), (0x256A, 0x2B), (0x256B, 0x2B), (0x256C, 0x2B), (0x2580, 0xAF), (0x2584, 0x5F), (0x2588, 0xA6), (0x258C, 0xA6),
        (0x2590, 0xA6), (0x2591, 0xA6), (0x2592, 0xA6), (0x2593, 0xA6), (0x25A0, 0xA6), (0x263C, 0xA4), (0x2758, 0x7C), (0x3000, 0x20),
        (0x3008, 0x3C), (0x3009, 0x3E), (0x300A, 0xAB), (0x300B, 0xBB), (0x301A, 0x5B), (0x301B, 0x5D), (0x30FB, 0xB7), (0xFF01, 0x21),
        (0xFF02, 0x22), (0xFF03, 0x23), (0xFF04, 0x24), (0xFF05, 0x25), (0xFF06, 0x26), (0xFF07, 0x27), (0xFF08, 0x28), (0xFF09, 0x29),
        (0xFF0A, 0x2A), (0xFF0B, 0x2B), (0xFF0C, 0x2C), (0xFF0D, 0x2D), (0xFF0E, 0x2E), (0xFF0F, 0x2F), (0xFF10, 0x30), (0xFF11, 0x31),
        (0xFF12, 0x32), (0xFF13, 0x33), (0xFF14, 0x34), (0xFF15, 0x35), (0xFF16, 0x36), (0xFF17, 0x37), (0xFF18, 0x38), (0xFF19, 0x39),
        (0xFF1A, 0x3A), (0xFF1B, 0x3B), (0xFF1C, 0x3C), (0xFF1D, 0x3D), (0xFF1E, 0x3E), (0xFF20, 0x40), (0xFF21, 0x41), (0xFF22, 0x42),
        (0xFF23, 0x43), (0xFF24, 0x44), (0xFF25, 0x45), (0xFF26, 0x46), (0xFF27, 0x47), (0xFF28, 0x48), (0xFF29, 0x49), (0xFF2A, 0x4A),
        (0xFF2B, 0x4B), (0xFF2C, 0x4C), (0xFF2D, 0x4D), (0xFF2E, 0x4E), (0xFF2F, 0x4F), (0xFF30, 0x50), (0xFF31, 0x51), (0xFF32, 0x52),
        (0xFF33, 0x53), (0xFF34, 0x54), (0xFF35, 0x55), (0xFF36, 0x56), (0xFF37, 0x57), (0xFF38, 0x58), (0xFF39, 0x59), (0xFF3A, 0x5A),
        (0xFF3B, 0x5B), (0xFF3C, 0x5C), (0xFF3D, 0x5D), (0xFF3E, 0x5E), (0xFF3F, 0x5F), (0xFF40, 0x60), (0xFF41, 0x61), (0xFF42, 0x62),
        (0xFF43, 0x63), (0xFF44, 0x64), (0xFF45, 0x65), (0xFF46, 0x66), (0xFF47, 0x67), (0xFF48, 0x68), (0xFF49, 0x69), (0xFF4A, 0x6A),
        (0xFF4B, 0x6B), (0xFF4C, 0x6C), (0xFF4D, 0x6D), (0xFF4E, 0x6E), (0xFF4F, 0x6F), (0xFF50, 0x70), (0xFF51, 0x71), (0xFF52, 0x72),
        (0xFF53, 0x73), (0xFF54, 0x74), (0xFF55, 0x75), (0xFF56, 0x76), (0xFF57, 0x77), (0xFF58, 0x78), (0xFF59, 0x79), (0xFF5A, 0x7A),
        (0xFF5B, 0x7B), (0xFF5C, 0x7C), (0xFF5D, 0x7D), (0xFF5E, 0x7E),
    ];

    // Exact Windows 11 WideCharToMultiByte(1254, 0, ...) best-fit delta over Cp1252BestFit (131 entries, sorted).
    // A target value of 0x00 means CP-1254 has no best-fit for this character (emit defaultChar and set usedDefault=true).
    private static readonly (ushort From, byte To)[] Cp1254BestFitDiffs =
    [
        (0x00DD, 0x59), (0x00FD, 0x79), (0x0110, 0x44), (0x017D, 0x5A), (0x017E, 0x7A), (0x0189, 0x44), (0x02BB, 0x91), (0x02C7, 0x5E),
        (0x02D8, 0x5E), (0x02D9, 0x27), (0x02DB, 0xB8), (0x02DD, 0xA8), (0x0303, 0x98), (0x0306, 0x88), (0x0307, 0xB7), (0x030A, 0xA7),
        (0x030C, 0x88), (0x030E, 0xA8), (0x037E, 0x00), (0x0393, 0x00), (0x0398, 0x00), (0x03A3, 0x00), (0x03A6, 0x00), (0x03A9, 0x00),
        (0x03B1, 0x00), (0x03B4, 0x00), (0x03B5, 0x00), (0x03C0, 0x00), (0x03C3, 0x00), (0x03C4, 0x00), (0x03C6, 0x00), (0x2017, 0x00),
        (0x2024, 0x95), (0x2033, 0xA8), (0x203C, 0x21), (0x207F, 0x00), (0x2080, 0xB0), (0x2081, 0x30), (0x2082, 0xB2), (0x2083, 0xB3),
        (0x20A1, 0x00), (0x20A7, 0x00), (0x2190, 0x8B), (0x2191, 0x5E), (0x2192, 0x9B), (0x2193, 0x76), (0x2194, 0x2D), (0x2195, 0x7C),
        (0x21A8, 0x7C), (0x2219, 0x95), (0x221A, 0x00), (0x221E, 0x00), (0x221F, 0x4C), (0x2229, 0x00), (0x2248, 0x00), (0x2261, 0x00),
        (0x2264, 0x00), (0x2265, 0x00), (0x2310, 0x00), (0x2320, 0x00), (0x2321, 0x00), (0x2500, 0xA6), (0x2502, 0x2D), (0x250C, 0x2D),
        (0x2510, 0xAC), (0x2514, 0x4C), (0x2518, 0x2D), (0x2524, 0x2B), (0x252C, 0x54), (0x2534, 0x2B), (0x2550, 0x3D), (0x2552, 0x00),
        (0x2553, 0x00), (0x2554, 0x2D), (0x2555, 0x00), (0x2556, 0x00), (0x2557, 0xAC), (0x2558, 0x00), (0x2559, 0x00), (0x255A, 0x4C),
        (0x255B, 0x00), (0x255C, 0x00), (0x255D, 0x2D), (0x255E, 0x00), (0x255F, 0x00), (0x2561, 0x00), (0x2562, 0x00), (0x2564, 0x00),
        (0x2565, 0x00), (0x2566, 0x54), (0x2567, 0x00), (0x2568, 0x00), (0x2569, 0xA6), (0x256A, 0x00), (0x256B, 0x00), (0x2580, 0x2D),
        (0x2584, 0x2D), (0x2588, 0x2D), (0x258C, 0x00), (0x2590, 0x00), (0x2591, 0x2D), (0x2592, 0x2D), (0x2593, 0x2D), (0x25AC, 0x2D),
        (0x25B2, 0x5E), (0x25BA, 0x3E), (0x25BC, 0xA1), (0x25C4, 0x3C), (0x25CB, 0x30), (0x25D8, 0x95), (0x25D9, 0x30), (0x263A, 0x4F),
        (0x263B, 0x4F), (0x263C, 0x30), (0x2640, 0x2B), (0x2642, 0x3E), (0x2660, 0xA6), (0x2663, 0xA6), (0x2665, 0xA6), (0x2666, 0xA6),
        (0x266A, 0x64), (0x266B, 0x64), (0x275B, 0x91), (0x275C, 0x92), (0x275D, 0x93), (0x275E, 0x94), (0x301B, 0x3D), (0x301D, 0x22),
        (0x301E, 0x22), (0x301F, 0x84), (0x30FC, 0x97),
    ];

    private static char DecodeSingleByte(uint cp, byte b)
    {
        if (b < 0x80)
        {
            return (char)b;
        }
        if (cp == 1254)
        {
            if (b < 0xA0)
            {
                return Cp1254High[b - 0x80];
            }
            return b switch
            {
                0xD0 => '\u011E', // Ğ
                0xDD => '\u0130', // İ
                0xDE => '\u015E', // Ş
                0xF0 => '\u011F', // ğ
                0xFD => '\u0131', // ı
                0xFE => '\u015F', // ş
                _ => (char)b,
            };
        }
        // CP 1252
        return b < 0xA0 ? Cp1252High[b - 0x80] : (char)b;
    }

    private static byte EncodeSingleByte(uint cp, char c, byte defByte, out bool usedDefault)
    {
        usedDefault = false;
        if (c < 0x80)
        {
            return (byte)c;
        }
        if (cp == 1254)
        {
            switch (c)
            {
                case '\u011E': return 0xD0;
                case '\u0130': return 0xDD;
                case '\u015E': return 0xDE;
                case '\u011F': return 0xF0;
                case '\u0131': return 0xFD;
                case '\u015F': return 0xFE;
                case '\u00D0' or '\u00DD' or '\u00DE' or '\u00F0' or '\u00FD' or '\u00FE':
                    // Not directly in CP-1254; fall through to best-fit (0x00DD->'Y', 0x00FD->'y', others default).
                    break;
                default:
                    if (c is >= '\u00A0' and <= '\u00FF')
                    {
                        return (byte)c;
                    }
                    for (int i = 0; i < Cp1254High.Length; i++)
                    {
                        if (Cp1254High[i] == c)
                        {
                            return (byte)(0x80 + i);
                        }
                    }
                    break;
            }
            if (TryLookupBestFit(Cp1254BestFitDiffs, c, out byte diff1254))
            {
                if (diff1254 != 0)
                {
                    return diff1254;
                }
                usedDefault = true;
                return defByte;
            }
            if (TryLookupBestFit(Cp1252BestFit, c, out byte fit1254))
            {
                return fit1254;
            }
            usedDefault = true;
            return defByte;
        }
        // CP 1252
        if (c is >= '\u00A0' and <= '\u00FF')
        {
            return (byte)c;
        }
        for (int i = 0; i < Cp1252High.Length; i++)
        {
            if (Cp1252High[i] == c)
            {
                return (byte)(0x80 + i);
            }
        }
        if (TryLookupBestFit(Cp1252BestFit, c, out byte fit1252))
        {
            return fit1252;
        }
        usedDefault = true;
        return defByte;
    }

    private static bool TryLookupBestFit((ushort From, byte To)[] table, char c, out byte mapped)
    {
        ushort u = c;
        int lo = 0, hi = table.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ushort key = table[mid].From;
            if (key == u)
            {
                mapped = table[mid].To;
                return true;
            }
            if (key < u)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        mapped = 0;
        return false;
    }

    [UnmanagedCallersOnly]
    private static int WideCharToMultiByte(uint codePage, uint flags, char* wide, int cchWide, byte* multiByte, int cbMultiByte, byte* defaultChar, int* usedDefaultChar)
    {
        uint cp = codePage == 0 ? 1252u : codePage;
        if (cp is not (1252u or 1254u) || flags != 0 || wide is null || cbMultiByte < 0)
        {
            return 0;
        }
        int srcLen = cchWide < 0 ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(wide).Length + 1 : cchWide;
        if (srcLen == 0)
        {
            return 0;
        }
        byte defByte = defaultChar is not null ? *defaultChar : (byte)'?';
        // Single-byte code pages (1252/1254) emit 1 byte per UTF-16 code unit (each surrogate unit maps to defByte).
        if (cbMultiByte == 0)
        {
            if (usedDefaultChar is not null)
            {
                int usedDef = 0;
                for (int i = 0; i < srcLen; i++)
                {
                    char c = wide[i];
                    if (char.IsSurrogate(c))
                    {
                        usedDef = 1;
                        break;
                    }
                    _ = EncodeSingleByte(cp, c, defByte, out bool charUsedDef);
                    if (charUsedDef)
                    {
                        usedDef = 1;
                        break;
                    }
                }
                *usedDefaultChar = usedDef;
            }
            return srcLen;
        }
        if (multiByte is null || cbMultiByte < srcLen)
        {
            return 0;
        }
        int anyUsedDef = 0;
        for (int i = 0; i < srcLen; i++)
        {
            char c = wide[i];
            if (char.IsSurrogate(c))
            {
                multiByte[i] = defByte;
                anyUsedDef = 1;
                continue;
            }
            multiByte[i] = EncodeSingleByte(cp, c, defByte, out bool charUsedDef);
            if (charUsedDef)
            {
                anyUsedDef = 1;
            }
        }
        if (usedDefaultChar is not null)
        {
            *usedDefaultChar = anyUsedDef;
        }
        return srcLen;
    }

    [UnmanagedCallersOnly]
    private static int MultiByteToWideChar(uint codePage, uint flags, byte* multiByte, int cbMultiByte, char* wide, int cchWide)
    {
        uint cp = codePage == 0 ? 1252u : codePage;
        if (cp is not (1252u or 1254u) || flags != 0 || multiByte is null || cchWide < 0)
        {
            return 0;
        }
        int srcLen = cbMultiByte < 0 ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(multiByte).Length + 1 : cbMultiByte;
        if (srcLen == 0)
        {
            return 0;
        }
        if (cchWide == 0)
        {
            return srcLen;
        }
        if (wide is null || cchWide < srcLen)
        {
            return 0;
        }
        for (int i = 0; i < srcLen; i++)
        {
            wide[i] = DecodeSingleByte(cp, multiByte[i]);
        }
        return srcLen;
    }

    // ---- LCMapStringW / LCMapStringA ------------------------------------------------------------------------------------

    /// <summary>
    /// Non-linguistic 1-to-1 Windows <c>LCMapStringW</c> case mapping (without <c>LCMAP_LINGUISTIC_CASING</c>).
    /// Preserves Windows' exact exceptions (e.g. 'ß', 'İ', 'ı', 'ς', 'µ', 'ſ', 'ﬁ', 'K', 'ẞ', titlecase digraphs,
    /// lone surrogates, embedded NULs) and folds Deseret supplementary pairs (r-expr-1b/str-case-folding).
    /// </summary>
    private static char MapWinCaseBmp(char c, bool upper)
    {
        if (c < 0x80)
        {
            return upper
                ? (c is >= 'a' and <= 'z' ? (char)(c - 32) : c)
                : (c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
        }
        // Windows LCMapStringW (non-linguistic) preserves these BMP characters unchanged even though modern Unicode folds them.
        if (upper)
        {
            if (c is '\u00B5' or '\u00DF' or '\u0131' or '\u017F' or '\u01C5' or '\u01C8' or '\u01CB' or '\u01F2'
                or '\u03C2' or '\u1E9E' or '\u212A' or '\uFB01')
            {
                return c;
            }
            return char.ToUpperInvariant(c);
        }
        else
        {
            if (c is '\u00B5' or '\u00DF' or '\u0130' or '\u0131' or '\u017F' or '\u01C5' or '\u01C8' or '\u01CB'
                or '\u01F2' or '\u03C2' or '\u1E9E' or '\u2126' or '\u212A' or '\u212B' or '\uFB01')
            {
                return c;
            }
            return char.ToLowerInvariant(c);
        }
    }

    [UnmanagedCallersOnly]
    private static int LCMapStringW(uint locale, uint mapFlags, char* src, int cchSrc, char* dest, int cchDest)
    {
        if (mapFlags is not (LcMapUppercase or LcMapLowercase) || src is null || cchDest < 0)
        {
            return 0;
        }
        if (!IsAcceptedLocaleForQuery(locale))
        {
            return 0;
        }
        int srcLen = cchSrc < 0 ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(src).Length + 1 : cchSrc;
        if (srcLen == 0)
        {
            return 0;
        }
        if (cchDest == 0)
        {
            return srcLen;
        }
        if (dest is null || cchDest < srcLen)
        {
            return 0;
        }
        bool upper = mapFlags == LcMapUppercase;
        Span<char> pair = stackalloc char[2];
        for (int i = 0; i < srcLen; i++)
        {
            char c = src[i];
            if (char.IsHighSurrogate(c) && i + 1 < srcLen && char.IsLowSurrogate(src[i + 1]))
            {
                var rune = new Rune(c, src[i + 1]);
                Rune mapped = upper ? Rune.ToUpperInvariant(rune) : Rune.ToLowerInvariant(rune);
                int n = mapped.EncodeToUtf16(pair);
                if (n == 2)
                {
                    dest[i] = pair[0];
                    dest[i + 1] = pair[1];
                }
                else
                {
                    dest[i] = c;
                    dest[i + 1] = src[i + 1];
                }
                i++;
                continue;
            }
            if (char.IsSurrogate(c))
            {
                dest[i] = c;
                continue;
            }
            dest[i] = MapWinCaseBmp(c, upper);
        }
        return srcLen;
    }

    [UnmanagedCallersOnly]
    private static int LCMapStringA(uint locale, uint mapFlags, byte* src, int cchSrc, byte* dest, int cchDest)
    {
        if (mapFlags is not (LcMapUppercase or LcMapLowercase) || src is null || cchDest < 0)
        {
            return 0;
        }
        if (!IsAcceptedLocaleForQuery(locale))
        {
            return 0;
        }
        uint cp = AnsiCodePageForLcid(locale);
        if (cp is not (1252u or 1254u))
        {
            return 0;
        }
        int srcLen = cchSrc < 0 ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(src).Length + 1 : cchSrc;
        if (srcLen == 0)
        {
            return 0;
        }
        if (cchDest == 0)
        {
            return srcLen;
        }
        if (dest is null || cchDest < srcLen)
        {
            return 0;
        }
        bool upper = mapFlags == LcMapUppercase;
        for (int i = 0; i < srcLen; i++)
        {
            char decoded = DecodeSingleByte(cp, src[i]);
            char mapped = MapWinCaseBmp(decoded, upper);
            dest[i] = EncodeSingleByte(cp, mapped, src[i], out _);
        }
        return srcLen;
    }

    // ---- Floating / Currency / Date -> BSTR formatting ------------------------------------------------------------------

    /// <summary>
    /// Formats a Single (sigDigits=7) or Double (sigDigits=15) matching oleaut32 <c>VarBstrFromR4</c>/<c>VarBstrFromR8</c>:
    /// preserves "-0", emits fixed-point when exponent is in [0, sigDigits) or total fractional digits <= sigDigits,
    /// else scientific notation with at least two exponent digits and the locale's decimal separator.
    /// </summary>
    internal static string FormatFloatingForLocale(double value, int sigDigits, char decSep)
    {
        if (value == 0.0)
        {
            return double.IsNegative(value) ? "-0" : "0";
        }
        if (!double.IsFinite(value))
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }
        bool negative = value < 0;
        double mag = negative ? -value : value;
        string sci = sigDigits == 7
            ? ((float)mag).ToString("E6", CultureInfo.InvariantCulture)
            : mag.ToString("E14", CultureInfo.InvariantCulture);
        int eIdx = sci.IndexOf('E');
        ReadOnlySpan<char> mantissa = sci.AsSpan(0, eIdx);
        int exp = int.Parse(sci.AsSpan(eIdx + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

        // Extract significant digits without the decimal point, stripping trailing zeros.
        Span<char> digits = stackalloc char[20];
        int count = 0;
        foreach (char c in mantissa)
        {
            if (c is >= '0' and <= '9')
            {
                digits[count++] = c;
            }
        }
        while (count > 1 && digits[count - 1] == '0')
        {
            count--;
        }

        // Fixed-point when 0 <= exp < sigDigits, OR exp < 0 and total fractional digits (-exp - 1 + count) <= sigDigits.
        bool useFixed = (exp >= 0 && exp < sigDigits) || (exp < 0 && (-exp - 1 + count) <= sigDigits);
        Span<char> buf = stackalloc char[48];
        int pos = 0;
        if (negative)
        {
            buf[pos++] = '-';
        }
        if (useFixed)
        {
            if (exp >= 0)
            {
                int intDigits = exp + 1;
                if (intDigits >= count)
                {
                    digits[..count].CopyTo(buf[pos..]);
                    pos += count;
                    for (int z = count; z < intDigits; z++)
                    {
                        buf[pos++] = '0';
                    }
                }
                else
                {
                    digits[..intDigits].CopyTo(buf[pos..]);
                    pos += intDigits;
                    buf[pos++] = decSep;
                    digits[intDigits..count].CopyTo(buf[pos..]);
                    pos += count - intDigits;
                }
            }
            else
            {
                buf[pos++] = '0';
                buf[pos++] = decSep;
                int leadZeros = -exp - 1;
                for (int z = 0; z < leadZeros; z++)
                {
                    buf[pos++] = '0';
                }
                digits[..count].CopyTo(buf[pos..]);
                pos += count;
            }
        }
        else
        {
            buf[pos++] = digits[0];
            if (count > 1)
            {
                buf[pos++] = decSep;
                digits[1..count].CopyTo(buf[pos..]);
                pos += count - 1;
            }
            buf[pos++] = 'E';
            buf[pos++] = exp >= 0 ? '+' : '-';
            int absExp = Math.Abs(exp);
            string expStr = absExp < 10 ? "0" + absExp.ToString(CultureInfo.InvariantCulture) : absExp.ToString(CultureInfo.InvariantCulture);
            expStr.AsSpan().CopyTo(buf[pos..]);
            pos += expStr.Length;
        }
        return new string(buf[..pos]);
    }

    internal static string FormatCurrencyForLocale(long scaled, char decSep)
    {
        if (scaled == 0)
        {
            return "0";
        }
        bool negative = scaled < 0;
        ulong mag = negative ? unchecked((ulong)(-scaled)) : (ulong)scaled;
        return FormatDecimalWithSeparator(4, negative, 0, mag, decSep);
    }

    internal static string FormatDateForLocale(double oaDate, in LocaleProfile profile)
    {
        OleUDate ud;
        int hr = VarUdateFromDateCore(oaDate, 0, &ud);
        if (hr != OleAut.S_OK)
        {
            return "";
        }
        bool hasDate = ud.St.Year != 1899 || ud.St.Month != 12 || ud.St.Day != 30;
        bool hasTime = ud.St.Hour != 0 || ud.St.Minute != 0 || ud.St.Second != 0;
        if (hasDate && hasTime)
        {
            return FormatDatePattern(ud.St, profile.ShortDatePattern, profile) + " " + FormatDatePattern(ud.St, profile.LongTimePattern, profile);
        }
        if (hasDate)
        {
            return FormatDatePattern(ud.St, profile.ShortDatePattern, profile);
        }
        return FormatDatePattern(ud.St, profile.LongTimePattern, profile);
    }

    private static string FormatDatePattern(in OleSystemTime st, string pattern, in LocaleProfile profile)
    {
        var sb = new StringBuilder(24);
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            int start = i;
            while (i < pattern.Length && pattern[i] == c)
            {
                i++;
            }
            int w = i - start;
            switch (c)
            {
                case 'y':
                    if (w <= 2)
                    {
                        sb.Append((st.Year % 100).ToString("D2", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(st.Year.ToString(CultureInfo.InvariantCulture));
                    }
                    break;
                case 'M':
                    sb.Append(w >= 2 ? st.Month.ToString("D2", CultureInfo.InvariantCulture) : st.Month.ToString(CultureInfo.InvariantCulture));
                    break;
                case 'd':
                    sb.Append(w >= 2 ? st.Day.ToString("D2", CultureInfo.InvariantCulture) : st.Day.ToString(CultureInfo.InvariantCulture));
                    break;
                case 'H':
                    sb.Append(w >= 2 ? st.Hour.ToString("D2", CultureInfo.InvariantCulture) : st.Hour.ToString(CultureInfo.InvariantCulture));
                    break;
                case 'h':
                    int h12 = st.Hour % 12;
                    if (h12 == 0) h12 = 12;
                    sb.Append(w >= 2 ? h12.ToString("D2", CultureInfo.InvariantCulture) : h12.ToString(CultureInfo.InvariantCulture));
                    break;
                case 'm':
                    sb.Append(w >= 2 ? st.Minute.ToString("D2", CultureInfo.InvariantCulture) : st.Minute.ToString(CultureInfo.InvariantCulture));
                    break;
                case 's':
                    sb.Append(w >= 2 ? st.Second.ToString("D2", CultureInfo.InvariantCulture) : st.Second.ToString(CultureInfo.InvariantCulture));
                    break;
                case 't':
                    string des = st.Hour < 12 ? profile.AmDesignator : profile.PmDesignator;
                    sb.Append(w == 1 && des.Length > 0 ? des[..1] : des);
                    break;
                default:
                    sb.Append(c, w);
                    break;
            }
        }
        return sb.ToString();
    }

    // ---- VarDateFromStr -------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static int VarDateFromStr(char* strIn, uint lcid, uint flags, double* dateOut)
    {
        if (dateOut is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *dateOut = 0;
        if (strIn is null)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        if ((flags & ~(VarTimeValueOnly | VarDateValueOnly)) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (!TryGetLocaleProfile(lcid, out LocaleProfile profile))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        ReadOnlySpan<char> span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(strIn);
        return ParseDateString(span, in profile, flags, out *dateOut);
    }

    internal static int ParseDateString(ReadOnlySpan<char> input, in LocaleProfile profile, uint flags, out double oaDate)
    {
        oaDate = 0;
        ReadOnlySpan<char> trimmed = TrimOleSpaces(input);
        if (trimmed.IsEmpty)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        // Tokenize into Numbers, Words, and Colons with zero heap allocations (stack-only token spans),
        // rejecting leading, trailing, or consecutive date separators ('/', '-', '.').
        Span<DateTok> tokens = stackalloc DateTok[16];
        int tokenCount = 0;
        bool allowDotSep = profile.ShortDatePattern.Contains('.');
        int dateSepsSinceLastToken = 0;
        int i = 0;
        while (i < trimmed.Length)
        {
            char c = trimmed[i];
            if (c is >= '0' and <= '9')
            {
                if (tokenCount == 0 && dateSepsSinceLastToken > 0) return OleAut.DISP_E_TYPEMISMATCH;
                int start = i;
                while (i < trimmed.Length && trimmed[i] is >= '0' and <= '9')
                {
                    i++;
                }
                if (tokenCount >= tokens.Length) return OleAut.DISP_E_TYPEMISMATCH;
                tokens[tokenCount++] = new DateTok(DateTokKind.Num, start, i - start, dateSepsSinceLastToken > 0);
                dateSepsSinceLastToken = 0;
            }
            else if ((c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z'))
            {
                if (tokenCount == 0 && dateSepsSinceLastToken > 0) return OleAut.DISP_E_TYPEMISMATCH;
                int start = i;
                while (i < trimmed.Length && ((trimmed[i] is >= 'A' and <= 'Z') || (trimmed[i] is >= 'a' and <= 'z')))
                {
                    i++;
                }
                if (tokenCount >= tokens.Length) return OleAut.DISP_E_TYPEMISMATCH;
                tokens[tokenCount++] = new DateTok(DateTokKind.Word, start, i - start, dateSepsSinceLastToken > 0);
                dateSepsSinceLastToken = 0;
            }
            else if (c == ':' || (c == '.' && !allowDotSep))
            {
                // In non-dot-date locales, oleaut32 accepts '.' as a time separator (e.g. "12.5" -> 12:05:00),
                // but still rejects fractional seconds after ':' (e.g. "10:00:00.5").
                if (c == '.' && tokenCount >= 2 && tokens[tokenCount - 2].Kind == DateTokKind.Colon && trimmed[tokens[tokenCount - 2].Start] == ':')
                {
                    return OleAut.DISP_E_TYPEMISMATCH;
                }
                if (dateSepsSinceLastToken > 0) return OleAut.DISP_E_TYPEMISMATCH;
                if (tokenCount >= tokens.Length) return OleAut.DISP_E_TYPEMISMATCH;
                tokens[tokenCount++] = new DateTok(DateTokKind.Colon, i, 1, false);
                i++;
            }
            else if (c is '/' or '-' || (c == '.' && allowDotSep))
            {
                // Reject decimal point directly after seconds (e.g. "10:00:00.5" or "23:59:59.999") as oleaut32 rejects fractional seconds.
                if (c == '.' && tokenCount >= 2 && tokens[tokenCount - 2].Kind == DateTokKind.Colon)
                {
                    return OleAut.DISP_E_TYPEMISMATCH;
                }
                dateSepsSinceLastToken++;
                if (tokenCount == 0 || dateSepsSinceLastToken > 1)
                {
                    return OleAut.DISP_E_TYPEMISMATCH;
                }
                i++;
            }
            else if (c is ' ' or '\t' or ',')
            {
                i++;
            }
            else
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
        }
        if (tokenCount == 0 || dateSepsSinceLastToken > 0)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        // Locate optional AM/PM word token before extracting time so AM/PM binds strictly to the immediately preceding time token.
        bool? isPm = null;
        int ampmIdx = -1;
        for (int k = 0; k < tokenCount; k++)
        {
            if (tokens[k].Kind == DateTokKind.Word)
            {
                ReadOnlySpan<char> w = trimmed.Slice(tokens[k].Start, tokens[k].Length);
                if (w.Equals("AM", StringComparison.OrdinalIgnoreCase) || w.Equals("A", StringComparison.OrdinalIgnoreCase))
                {
                    if (isPm is not null) return OleAut.DISP_E_TYPEMISMATCH;
                    isPm = false;
                    ampmIdx = k;
                }
                else if (w.Equals("PM", StringComparison.OrdinalIgnoreCase) || w.Equals("P", StringComparison.OrdinalIgnoreCase))
                {
                    if (isPm is not null) return OleAut.DISP_E_TYPEMISMATCH;
                    isPm = true;
                    ampmIdx = k;
                }
            }
        }
        if (ampmIdx >= 0 && (ampmIdx == 0 || tokens[ampmIdx - 1].Kind != DateTokKind.Num || tokens[ampmIdx].PrecededByDateSep))
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        // Extract optional time group (H:MM or H:MM:SS, or bare H immediately before AM/PM).
        bool hasTime = false;
        double timeFrac = 0.0;
        int firstColon = FindFirstColon(tokens[..tokenCount]);
        if (firstColon >= 0)
        {
            if (firstColon == 0 || tokens[firstColon - 1].Kind != DateTokKind.Num)
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            int start = firstColon - 1;
            int end = firstColon;
            int parts = 1;
            char timeSep = trimmed[tokens[firstColon].Start];
            while (end + 1 < tokenCount && tokens[end].Kind == DateTokKind.Colon)
            {
                if (trimmed[tokens[end].Start] != timeSep || tokens[end + 1].Kind != DateTokKind.Num)
                {
                    return OleAut.DISP_E_TYPEMISMATCH;
                }
                end += 2;
                parts++;
            }
            if (parts is < 2 or > 3)
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            if (ampmIdx >= 0 && ampmIdx != end)
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            if (!int.TryParse(trimmed.Slice(tokens[start].Start, tokens[start].Length), NumberStyles.None, CultureInfo.InvariantCulture, out int h)
                || !int.TryParse(trimmed.Slice(tokens[start + 2].Start, tokens[start + 2].Length), NumberStyles.None, CultureInfo.InvariantCulture, out int m))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            int s = 0;
            if (parts == 3 && !int.TryParse(trimmed.Slice(tokens[start + 4].Start, tokens[start + 4].Length), NumberStyles.None, CultureInfo.InvariantCulture, out s))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            if (!TryComputeTimeFraction(h, m, s, isPm, out timeFrac))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            hasTime = true;
            int removeLen = (ampmIdx == end) ? (end - start + 1) : (end - start);
            RemoveTokenRange(tokens, ref tokenCount, start, removeLen);
            // Any remaining colon is malformed.
            if (FindFirstColon(tokens[..tokenCount]) >= 0)
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
        }
        else if (isPm is not null)
        {
            // Bare hour immediately preceding AM/PM (e.g. "3 PM", "3 PM 2024-03-05", "2024-03-05 3 PM").
            // Must not be joined to an adjacent date via a date separator (rejects "2024-03-05 AM").
            int hourIdx = ampmIdx - 1;
            if (tokens[hourIdx].PrecededByDateSep
                || (ampmIdx + 1 < tokenCount && tokens[ampmIdx + 1].PrecededByDateSep)
                || !int.TryParse(trimmed.Slice(tokens[hourIdx].Start, tokens[hourIdx].Length), NumberStyles.None, CultureInfo.InvariantCulture, out int h)
                || !TryComputeTimeFraction(h, 0, 0, isPm, out timeFrac))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            hasTime = true;
            RemoveTokenRange(tokens, ref tokenCount, hourIdx, 2);
        }

        // Parse remaining date tokens (if any).
        bool hasDate = false;
        double dateDays = 0.0;
        if (tokenCount > 0)
        {
            int dateHr = TryParseDateTokens(trimmed, tokens[..tokenCount], in profile, out int year, out int month, out int day);
            if (dateHr != OleAut.S_OK)
            {
                return dateHr;
            }
            if (year is < 100 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            dateDays = new DateOnly(year, month, day).DayNumber - OaEpochDayNumber;
            hasDate = true;
        }
        else if (!hasTime)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        // When both VarTimeValueOnly and VarDateValueOnly are set (flags == 3), oleaut32 returns the time-only value.
        if ((flags & VarTimeValueOnly) != 0)
        {
            oaDate = hasTime ? timeFrac : 0.0;
            return OleAut.S_OK;
        }
        if ((flags & VarDateValueOnly) != 0)
        {
            oaDate = hasDate ? dateDays : 0.0;
            return OleAut.S_OK;
        }
        if (!hasDate)
        {
            oaDate = timeFrac;
        }
        else if (!hasTime)
        {
            oaDate = dateDays;
        }
        else
        {
            oaDate = dateDays < 0 ? dateDays - timeFrac : dateDays + timeFrac;
        }
        return OleAut.S_OK;
    }

    private enum DateTokKind : byte { Num, Word, Colon }
    private readonly record struct DateTok(DateTokKind Kind, int Start, int Length, bool PrecededByDateSep);

    private static int FindFirstColon(ReadOnlySpan<DateTok> tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == DateTokKind.Colon)
            {
                return i;
            }
        }
        return -1;
    }

    private static void RemoveTokenRange(Span<DateTok> tokens, ref int count, int start, int removeCount)
    {
        int tail = count - (start + removeCount);
        if (tail > 0)
        {
            tokens.Slice(start + removeCount, tail).CopyTo(tokens.Slice(start, tail));
        }
        count -= removeCount;
    }

    private static bool TryComputeTimeFraction(int hour, int minute, int second, bool? isPm, out double fraction)
    {
        fraction = 0;
        if (hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
        {
            return false;
        }
        if (isPm == true)
        {
            if (hour > 12) return false;
            if (hour < 12) hour += 12;
        }
        else if (isPm == false)
        {
            if (hour > 12) return false;
            if (hour == 12) hour = 0;
        }
        fraction = ((hour * 3600) + (minute * 60) + second) / (double)SecondsPerDay;
        return true;
    }

    private static int TryParseDateTokens(ReadOnlySpan<char> source, ReadOnlySpan<DateTok> tokens, in LocaleProfile profile, out int year, out int month, out int day)
    {
        year = month = day = 0;
        if (tokens.Length is < 2 or > 3)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }

        static bool TryExpandYear(ReadOnlySpan<char> text, out int y)
        {
            y = 0;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int v))
            {
                return false;
            }
            if (text.Length <= 2)
            {
                y = v <= 49 ? 2000 + v : 1900 + v;
                return true;
            }
            if (v is >= 100 and <= 9999)
            {
                y = v;
                return true;
            }
            return false;
        }

        static bool IsYearLike(ReadOnlySpan<char> text, int val) => text.Length >= 3 || val > 31;

        // Check for a month word token. Non-English locales have localized month names not modelled here -> refuse honestly.
        int wordIdx = -1;
        int wordMonth = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == DateTokKind.Word)
            {
                if (!profile.EnglishMonthNames)
                {
                    return OleAut.NotAvailableOnPlatform;
                }
                if (wordIdx >= 0
                    || !TryParseEnglishMonth(source.Slice(tokens[i].Start, tokens[i].Length), out wordMonth))
                {
                    return OleAut.DISP_E_TYPEMISMATCH;
                }
                wordIdx = i;
            }
        }

        if (wordIdx >= 0)
        {
            if (tokens.Length == 2)
            {
                int otherIdx = wordIdx == 0 ? 1 : 0;
                ReadOnlySpan<char> otherSpan = source.Slice(tokens[otherIdx].Start, tokens[otherIdx].Length);
                if (!int.TryParse(otherSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int v))
                {
                    return OleAut.DISP_E_TYPEMISMATCH;
                }
                if (IsYearLike(otherSpan, v))
                {
                    if (!TryExpandYear(otherSpan, out year)) return OleAut.DISP_E_TYPEMISMATCH;
                    month = wordMonth;
                    day = 1;
                    return OleAut.S_OK;
                }
                year = PortableClock.Today.Year;
                month = wordMonth;
                day = v;
                return OleAut.S_OK;
            }
            // 3 tokens with 1 month word and 2 numbers.
            int n1Idx = wordIdx == 0 ? 1 : 0;
            int n2Idx = wordIdx == 2 ? 1 : 2;
            ReadOnlySpan<char> s1 = source.Slice(tokens[n1Idx].Start, tokens[n1Idx].Length);
            ReadOnlySpan<char> s2 = source.Slice(tokens[n2Idx].Start, tokens[n2Idx].Length);
            if (!int.TryParse(s1, NumberStyles.None, CultureInfo.InvariantCulture, out int v1)
                || !int.TryParse(s2, NumberStyles.None, CultureInfo.InvariantCulture, out int v2))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            month = wordMonth;
            if (wordIdx == 0)
            {
                // "Mar 5, 2024"
                day = v1;
                return TryExpandYear(s2, out year) ? OleAut.S_OK : OleAut.DISP_E_TYPEMISMATCH;
            }
            if (IsYearLike(s1, v1) && !IsYearLike(s2, v2))
            {
                // "2024 Mar 5"
                day = v2;
                return TryExpandYear(s1, out year) ? OleAut.S_OK : OleAut.DISP_E_TYPEMISMATCH;
            }
            // "5 Mar 2024"
            day = v1;
            return TryExpandYear(s2, out year) ? OleAut.S_OK : OleAut.DISP_E_TYPEMISMATCH;
        }

        // All-numeric tokens.
        if (tokens.Length == 2)
        {
            ReadOnlySpan<char> s1 = source.Slice(tokens[0].Start, tokens[0].Length);
            ReadOnlySpan<char> s2 = source.Slice(tokens[1].Start, tokens[1].Length);
            if (!int.TryParse(s1, NumberStyles.None, CultureInfo.InvariantCulture, out int v1)
                || !int.TryParse(s2, NumberStyles.None, CultureInfo.InvariantCulture, out int v2))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            if (IsYearLike(s1, v1))
            {
                month = v2;
                day = 1;
                return TryExpandYear(s1, out year) ? OleAut.S_OK : OleAut.DISP_E_TYPEMISMATCH;
            }
            if (IsYearLike(s2, v2))
            {
                month = v1;
                day = 1;
                return TryExpandYear(s2, out year) ? OleAut.S_OK : OleAut.DISP_E_TYPEMISMATCH;
            }
            year = PortableClock.Today.Year;
            if (profile.DateOrder == LocaleDateOrder.DayMonthYear)
            {
                (day, month) = v2 > 12 && v1 <= 12 ? (v2, v1) : (v1, v2);
            }
            else
            {
                (month, day) = v1 > 12 && v2 <= 12 ? (v2, v1) : (v1, v2);
            }
            return OleAut.S_OK;
        }

        // 3 numeric tokens: a, b, c.
        ReadOnlySpan<char> sa = source.Slice(tokens[0].Start, tokens[0].Length);
        ReadOnlySpan<char> sb = source.Slice(tokens[1].Start, tokens[1].Length);
        ReadOnlySpan<char> sc = source.Slice(tokens[2].Start, tokens[2].Length);
        if (!int.TryParse(sa, NumberStyles.None, CultureInfo.InvariantCulture, out int a)
            || !int.TryParse(sb, NumberStyles.None, CultureInfo.InvariantCulture, out int b)
            || !int.TryParse(sc, NumberStyles.None, CultureInfo.InvariantCulture, out int c))
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        // Unambiguous leading year (e.g. "2024-03-05" or "2024/03/05") -> YMD in all locales.
        if (IsYearLike(sa, a))
        {
            if (!TryExpandYear(sa, out year)) return OleAut.DISP_E_TYPEMISMATCH;
            if (b > 12 && c <= 12)
            {
                month = c;
                day = b;
            }
            else
            {
                month = b;
                day = c;
            }
            return OleAut.S_OK;
        }
        // Unambiguous trailing year (e.g. "3/5/2024", "15/1/2020", "1/15/2020").
        if (IsYearLike(sc, c))
        {
            if (!TryExpandYear(sc, out year)) return OleAut.DISP_E_TYPEMISMATCH;
            if (profile.DateOrder == LocaleDateOrder.DayMonthYear)
            {
                // DMY preferred; swap to MDY if b > 12 and a <= 12.
                if (b > 12 && a <= 12)
                {
                    month = a;
                    day = b;
                }
                else
                {
                    day = a;
                    month = b;
                }
            }
            else
            {
                // MDY (also oleaut32 fallback for en-ZA when year is last, e.g. "3/5/2024" -> 2024-03-05); swap if a > 12 and b <= 12.
                if (a > 12 && b <= 12)
                {
                    day = a;
                    month = b;
                }
                else
                {
                    month = a;
                    day = b;
                }
            }
            return OleAut.S_OK;
        }
        // All three are 1-2 digits (e.g. "1/15/20"): use locale order with fallback when an entry > 12.
        switch (profile.DateOrder)
        {
            case LocaleDateOrder.YearMonthDay:
                if (b > 12 && a <= 12)
                {
                    // e.g. "1/15/20" under en-ZA: middle token cannot be month, so oleaut32 falls back to MDY (2020-01-15).
                    month = a;
                    day = b;
                    return TryExpandYear(sc, out year) ? OleAut.S_OK : OleAut.DISP_E_TYPEMISMATCH;
                }
                if (!TryExpandYear(sa, out year)) return OleAut.DISP_E_TYPEMISMATCH;
                month = b;
                day = c;
                return OleAut.S_OK;
            case LocaleDateOrder.DayMonthYear:
                if (!TryExpandYear(sc, out year)) return OleAut.DISP_E_TYPEMISMATCH;
                if (b > 12 && a <= 12)
                {
                    month = a;
                    day = b;
                }
                else
                {
                    day = a;
                    month = b;
                }
                return OleAut.S_OK;
            default: // MonthDayYear
                if (!TryExpandYear(sc, out year)) return OleAut.DISP_E_TYPEMISMATCH;
                if (a > 12 && b <= 12)
                {
                    day = a;
                    month = b;
                }
                else
                {
                    month = a;
                    day = b;
                }
                return OleAut.S_OK;
        }
    }

    private static bool TryParseEnglishMonth(ReadOnlySpan<char> text, out int month)
    {
        if (text.Equals("jan", StringComparison.OrdinalIgnoreCase) || text.Equals("january", StringComparison.OrdinalIgnoreCase)) { month = 1; return true; }
        if (text.Equals("feb", StringComparison.OrdinalIgnoreCase) || text.Equals("february", StringComparison.OrdinalIgnoreCase)) { month = 2; return true; }
        if (text.Equals("mar", StringComparison.OrdinalIgnoreCase) || text.Equals("march", StringComparison.OrdinalIgnoreCase)) { month = 3; return true; }
        if (text.Equals("apr", StringComparison.OrdinalIgnoreCase) || text.Equals("april", StringComparison.OrdinalIgnoreCase)) { month = 4; return true; }
        if (text.Equals("may", StringComparison.OrdinalIgnoreCase)) { month = 5; return true; }
        if (text.Equals("jun", StringComparison.OrdinalIgnoreCase) || text.Equals("june", StringComparison.OrdinalIgnoreCase)) { month = 6; return true; }
        if (text.Equals("jul", StringComparison.OrdinalIgnoreCase) || text.Equals("july", StringComparison.OrdinalIgnoreCase)) { month = 7; return true; }
        if (text.Equals("aug", StringComparison.OrdinalIgnoreCase) || text.Equals("august", StringComparison.OrdinalIgnoreCase)) { month = 8; return true; }
        if (text.Equals("sep", StringComparison.OrdinalIgnoreCase) || text.Equals("sept", StringComparison.OrdinalIgnoreCase) || text.Equals("september", StringComparison.OrdinalIgnoreCase)) { month = 9; return true; }
        if (text.Equals("oct", StringComparison.OrdinalIgnoreCase) || text.Equals("october", StringComparison.OrdinalIgnoreCase)) { month = 10; return true; }
        if (text.Equals("nov", StringComparison.OrdinalIgnoreCase) || text.Equals("november", StringComparison.OrdinalIgnoreCase)) { month = 11; return true; }
        if (text.Equals("dec", StringComparison.OrdinalIgnoreCase) || text.Equals("december", StringComparison.OrdinalIgnoreCase)) { month = 12; return true; }
        month = 0;
        return false;
    }

    // ---- Locale-aware numeric text parsing for VariantChangeTypeEx ------------------------------------------------------

    internal enum ParsedNumberKind : byte
    {
        DecimalString, // Normalized invariant decimal/sci string in NormalizedText
        RadixUInt32,   // &H / &O unsigned 32-bit value (with optional leading sign)
        BoolKeyword,   // True / False / #TRUE# / #FALSE#
    }

    internal readonly record struct ParsedNumber(
        ParsedNumberKind Kind,
        int NormalizedLength,
        uint RadixBits,
        bool BoolValue);

    internal static bool TryParseOleNumberText(
        ReadOnlySpan<char> input,
        in LocaleProfile profile,
        bool allowBoolKeywords,
        Span<char> normalizedDest,
        out ParsedNumber parsed,
        out int hr)
    {
        parsed = default;
        if (allowBoolKeywords)
        {
            // oleaut32 VarBoolFromStr does NOT tolerate surrounding whitespace on "True"/"False" keywords
            // (r-expr-1b/conv-cbool-cvar: CBool(' True ') fails TypeMismatch).
            if (input.Equals("true", StringComparison.OrdinalIgnoreCase)
                || input.Equals("#true#", StringComparison.OrdinalIgnoreCase))
            {
                parsed = new ParsedNumber(ParsedNumberKind.BoolKeyword, 0, 0, true);
                hr = OleAut.S_OK;
                return true;
            }
            if (input.Equals("false", StringComparison.OrdinalIgnoreCase)
                || input.Equals("#false#", StringComparison.OrdinalIgnoreCase))
            {
                parsed = new ParsedNumber(ParsedNumberKind.BoolKeyword, 0, 0, false);
                hr = OleAut.S_OK;
                return true;
            }
        }

        ReadOnlySpan<char> trimmed = TrimOleSpaces(input);
        if (trimmed.IsEmpty)
        {
            hr = OleAut.DISP_E_TYPEMISMATCH;
            return false;
        }

        // Check &H / &O radix prefix (oleaut32 rejects leading +/- before &H/&O as DISP_E_TYPEMISMATCH).
        if (TryParseOleRadix(trimmed, out uint radixBits, out int radixHr))
        {
            parsed = new ParsedNumber(ParsedNumberKind.RadixUInt32, 0, radixBits, false);
            hr = OleAut.S_OK;
            return true;
        }
        if (radixHr != OleAut.DISP_E_TYPEMISMATCH)
        {
            hr = radixHr;
            return false;
        }

        // General locale number grammar: optional parens or leading/trailing +/-, optional currency symbol,
        // digits with optional group sep, optional decimal sep, optional E/D exponent.
        int i = 0;
        int len = trimmed.Length;
        bool negative = false;
        bool hasSign = false;
        bool hasParen = false;
        bool hasCurrency = false;

        if (trimmed[i] == '(')
        {
            hasParen = true;
            negative = true;
            hasSign = true;
            i++;
            SkipOleSpaces(trimmed, ref i);
        }

        // Optional leading currency symbol before sign (e.g. "$ -5") or sign before currency symbol ("-$5").
        if (TryConsumeCurrency(trimmed, ref i, profile.CurrencySymbol))
        {
            hasCurrency = true;
            SkipOleSpaces(trimmed, ref i);
        }
        if (!hasSign && i < len && trimmed[i] is '+' or '-')
        {
            negative = trimmed[i] == '-';
            hasSign = true;
            i++;
            SkipOleSpaces(trimmed, ref i);
        }
        if (!hasCurrency && TryConsumeCurrency(trimmed, ref i, profile.CurrencySymbol))
        {
            hasCurrency = true;
            SkipOleSpaces(trimmed, ref i);
        }

        // Reserve slot 0 for a possible trailing '-' sign; we slice from signStart at the end.
        int pos = 1;
        if (pos >= normalizedDest.Length)
        {
            hr = OleAut.NotAvailableOnPlatform;
            return false;
        }
        int digits = 0;
        bool seenDec = false;

        while (i < len)
        {
            char c = trimmed[i];
            if (c is >= '0' and <= '9')
            {
                if (pos >= normalizedDest.Length) { hr = OleAut.NotAvailableOnPlatform; return false; }
                normalizedDest[pos++] = c;
                digits++;
                i++;
            }
            else if (c == profile.DecimalSep && !seenDec)
            {
                if (pos >= normalizedDest.Length) { hr = OleAut.NotAvailableOnPlatform; return false; }
                normalizedDest[pos++] = '.';
                seenDec = true;
                i++;
            }
            else if (!seenDec && digits > 0 && IsGroupSep(c, in profile))
            {
                // For space-grouped locales (e.g. en-ZA), only treat space as a group separator when followed by a digit.
                if (c == ' ' && (i + 1 >= len || trimmed[i + 1] is < '0' or > '9'))
                {
                    break;
                }
                i++;
            }
            else
            {
                break;
            }
        }

        if (digits == 0)
        {
            hr = OleAut.DISP_E_TYPEMISMATCH;
            return false;
        }

        // Optional exponent (E/e/D/d [+/-] digits).
        if (i < len && trimmed[i] is 'e' or 'E' or 'd' or 'D')
        {
            i++;
            if (pos >= normalizedDest.Length) { hr = OleAut.NotAvailableOnPlatform; return false; }
            normalizedDest[pos++] = 'E';
            if (i < len && trimmed[i] is '+' or '-')
            {
                if (pos >= normalizedDest.Length) { hr = OleAut.NotAvailableOnPlatform; return false; }
                normalizedDest[pos++] = trimmed[i];
                i++;
            }
            int expDigits = 0;
            while (i < len && trimmed[i] is >= '0' and <= '9')
            {
                if (pos >= normalizedDest.Length) { hr = OleAut.NotAvailableOnPlatform; return false; }
                normalizedDest[pos++] = trimmed[i];
                expDigits++;
                i++;
            }
            if (expDigits == 0)
            {
                hr = OleAut.DISP_E_TYPEMISMATCH;
                return false;
            }
        }

        SkipOleSpaces(trimmed, ref i);

        // Optional trailing currency symbol and/or trailing sign / closing paren.
        if (!hasCurrency && TryConsumeCurrency(trimmed, ref i, profile.CurrencySymbol))
        {
            hasCurrency = true;
            SkipOleSpaces(trimmed, ref i);
        }
        if (hasParen)
        {
            if (i >= len || trimmed[i] != ')')
            {
                hr = OleAut.DISP_E_TYPEMISMATCH;
                return false;
            }
            i++;
            SkipOleSpaces(trimmed, ref i);
        }
        else if (!hasSign && i < len && trimmed[i] is '+' or '-')
        {
            if (trimmed[i] == '-')
            {
                negative = true;
            }
            i++;
            SkipOleSpaces(trimmed, ref i);
        }
        if (!hasCurrency && TryConsumeCurrency(trimmed, ref i, profile.CurrencySymbol))
        {
            SkipOleSpaces(trimmed, ref i);
        }

        if (i != len)
        {
            hr = OleAut.DISP_E_TYPEMISMATCH;
            return false;
        }

        if (negative)
        {
            normalizedDest[0] = '-';
            parsed = new ParsedNumber(ParsedNumberKind.DecimalString, pos, 0, false);
        }
        else
        {
            normalizedDest.Slice(1, pos - 1).CopyTo(normalizedDest);
            parsed = new ParsedNumber(ParsedNumberKind.DecimalString, pos - 1, 0, false);
        }
        hr = OleAut.S_OK;
        return true;
    }

    private static bool TryParseOleRadix(ReadOnlySpan<char> trimmed, out uint bits, out int hr)
    {
        bits = 0;
        hr = OleAut.DISP_E_TYPEMISMATCH;
        if (trimmed.Length < 3 || trimmed[0] != '&')
        {
            return false;
        }
        int radix;
        if (trimmed[1] is 'H' or 'h')
        {
            radix = 16;
        }
        else if (trimmed[1] is 'O' or 'o')
        {
            radix = 8;
        }
        else
        {
            return false;
        }
        ulong acc = 0;
        for (int i = 2; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            int digit;
            if (c is >= '0' and <= '9')
            {
                digit = c - '0';
            }
            else if (radix == 16 && c is >= 'A' and <= 'F')
            {
                digit = c - 'A' + 10;
            }
            else if (radix == 16 && c is >= 'a' and <= 'f')
            {
                digit = c - 'a' + 10;
            }
            else
            {
                return false;
            }
            if (digit >= radix)
            {
                return false;
            }
            acc = (acc * (ulong)radix) + (ulong)digit;
            if (acc > uint.MaxValue)
            {
                // oleaut32 has target-dependent quirks past 32 bits (e.g. &H100000000 -> I2=0, I8=2^32, >64-bit -> TypeMismatch/Overflow);
                // refuse honestly as NotAvailableOnPlatform rather than approximating.
                hr = OleAut.NotAvailableOnPlatform;
                return false;
            }
        }
        bits = (uint)acc;
        hr = OleAut.S_OK;
        return true;
    }

    private static bool TryConsumeCurrency(ReadOnlySpan<char> s, ref int i, string symbol)
    {
        if (symbol.Length == 0 || i + symbol.Length > s.Length)
        {
            return false;
        }
        if (s.Slice(i, symbol.Length).Equals(symbol.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            i += symbol.Length;
            return true;
        }
        return false;
    }

    private static bool IsGroupSep(char c, in LocaleProfile profile) =>
        c == profile.GroupSep || (profile.AllowAsciiSpaceGroupSep && c == ' ');

    private static void SkipOleSpaces(ReadOnlySpan<char> s, ref int i)
    {
        while (i < s.Length && IsOleSpace(s[i]))
        {
            i++;
        }
    }

    private static ReadOnlySpan<char> TrimOleSpaces(ReadOnlySpan<char> s)
    {
        int start = 0, end = s.Length;
        while (start < end && IsOleSpace(s[start])) start++;
        while (end > start && IsOleSpace(s[end - 1])) end--;
        return s[start..end];
    }

    private static bool IsAcceptedLocaleForQuery(uint lcid) =>
        lcid is 0x0000 or 0x0400 or 0x0800 || IsValidLcid(lcid);
}
