// TEMPORARY (owner decision 2026-11-20, docs/work/oleaut32-usage.md "Temporary C# stand-ins"):
// Portable C# stand-ins for oleaut32 formatting entry points (VarFormat, VarFormatNumber, VarFormatCurrency,
// VarFormatPercent, VarFormatDateTime, VarWeekdayName, VarMonthName). Every admitted case is calibrated
// byte-for-byte against Windows 11 oleaut32.dll in StandInComparisonTests. Unprofiled locales or non-zero
// flags return OleAut.NotAvailableOnPlatform rather than approximating.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Foundation;

namespace CalcDb.Values.Temporary;

internal static unsafe partial class StandIns
{
    private const uint DefaultStandInFormatLcid = 0x0409u;

    private enum NumFormatKind : byte
    {
        Number,
        Currency,
        Percent,
    }

    internal readonly record struct FormatLocale(
        LocaleProfile Profile,
        char MonDecimalSep,
        char MonGroupSep,
        int NumDigits,
        int MonDigits,
        bool LeadingZero,
        bool UseGrouping,
        int NegNumberFormat,     // LOCALE_INEGNUMBER: 0=(1.1), 1=-1.1, 2=- 1.1, 3=1.1-, 4=1.1 -
        int PosCurrencyFormat,   // LOCALE_ICURRENCY: 0=$1.1, 1=1.1$, 2=$ 1.1, 3=1.1 $
        int NegCurrencyFormat,   // LOCALE_INEGCURR: 0=($1.1), 1=-$1.1, 2=$-1.1, 3=$1.1-, 4=(1.1$), 5=-1.1$, 6=1.1-$, 7=1.1$-, 8=-1.1 $, 9=-$ 1.1, 10=1.1 $-, 11=$ 1.1-, 12=$ -1.1, 13=1.1- $, 14=($ 1.1), 15=(1.1 $)
        char DateSep,
        char TimeSep,
        string LongDatePattern,
        string[] FullWeekdays,   // 0=Sun..6=Sat
        string[] AbbrevWeekdays, // 0=Sun..6=Sat
        string[] FullMonths,     // 0=Jan..11=Dec
        string[] AbbrevMonths    // 0=Jan..11=Dec
    );

    private static readonly string[] EnFullWeekdays =
        ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] EnAbbrevWeekdays =
        ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    private static readonly string[] EnFullMonths =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
    private static readonly string[] EnAbbrevMonths =
        ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    private static readonly string[] EnZaAbbrevMonths =
        ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sept", "Oct", "Nov", "Dec"];

    private static readonly string[] DeFullWeekdays =
        ["Sonntag", "Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag"];
    private static readonly string[] DeAbbrevWeekdays =
        ["So", "Mo", "Di", "Mi", "Do", "Fr", "Sa"];
    private static readonly string[] DeFullMonths =
        ["Januar", "Februar", "M\u00E4rz", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember"];
    private static readonly string[] DeAbbrevMonths =
        ["Jan", "Feb", "Mrz", "Apr", "Mai", "Jun", "Jul", "Aug", "Sep", "Okt", "Nov", "Dez"];

    private static readonly string[] FrFullWeekdays =
        ["dimanche", "lundi", "mardi", "mercredi", "jeudi", "vendredi", "samedi"];
    private static readonly string[] FrAbbrevWeekdays =
        ["dim.", "lun.", "mar.", "mer.", "jeu.", "ven.", "sam."];
    private static readonly string[] FrFullMonths =
        ["janvier", "f\u00E9vrier", "mars", "avril", "mai", "juin", "juillet", "ao\u00FBt", "septembre", "octobre", "novembre", "d\u00E9cembre"];
    private static readonly string[] FrAbbrevMonths =
        ["janv.", "f\u00E9vr.", "mars", "avr.", "mai", "juin", "juil.", "ao\u00FBt", "sept.", "oct.", "nov.", "d\u00E9c."];

    private static readonly string[] EsFullWeekdays =
        ["domingo", "lunes", "martes", "mi\u00E9rcoles", "jueves", "viernes", "s\u00E1bado"];
    private static readonly string[] EsAbbrevWeekdays =
        ["do.", "lu.", "ma.", "mi.", "ju.", "vi.", "s\u00E1."];
    private static readonly string[] EsFullMonths =
        ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"];
    private static readonly string[] EsAbbrevMonths =
        ["ene.", "feb.", "mar.", "abr.", "may.", "jun.", "jul.", "ago.", "sep.", "oct.", "nov.", "dic."];

    private static readonly string[] ItFullWeekdays =
        ["domenica", "luned\u00EC", "marted\u00EC", "mercoled\u00EC", "gioved\u00EC", "venerd\u00EC", "sabato"];
    private static readonly string[] ItAbbrevWeekdays =
        ["dom", "lun", "mar", "mer", "gio", "ven", "sab"];
    private static readonly string[] ItFullMonths =
        ["gennaio", "febbraio", "marzo", "aprile", "maggio", "giugno", "luglio", "agosto", "settembre", "ottobre", "novembre", "dicembre"];
    private static readonly string[] ItAbbrevMonths =
        ["gen", "feb", "mar", "apr", "mag", "giu", "lug", "ago", "set", "ott", "nov", "dic"];

    private static readonly string[] NlFullWeekdays =
        ["zondag", "maandag", "dinsdag", "woensdag", "donderdag", "vrijdag", "zaterdag"];
    private static readonly string[] NlAbbrevWeekdays =
        ["zo", "ma", "di", "wo", "do", "vr", "za"];
    private static readonly string[] NlFullMonths =
        ["januari", "februari", "maart", "april", "mei", "juni", "juli", "augustus", "september", "oktober", "november", "december"];
    private static readonly string[] NlAbbrevMonths =
        ["jan", "feb", "mrt", "apr", "mei", "jun", "jul", "aug", "sep", "okt", "nov", "dec"];

    private static readonly string[] PtFullWeekdays =
        ["domingo", "segunda-feira", "ter\u00E7a-feira", "quarta-feira", "quinta-feira", "sexta-feira", "s\u00E1bado"];
    private static readonly string[] PtAbbrevWeekdays =
        ["dom", "seg", "ter", "qua", "qui", "sex", "s\u00E1b"];
    private static readonly string[] PtFullMonths =
        ["janeiro", "fevereiro", "mar\u00E7o", "abril", "maio", "junho", "julho", "agosto", "setembro", "outubro", "novembro", "dezembro"];
    private static readonly string[] PtAbbrevMonths =
        ["jan", "fev", "mar", "abr", "mai", "jun", "jul", "ago", "set", "out", "nov", "dez"];

    private static readonly string[] RuFullWeekdays =
        ["\u0432\u043E\u0441\u043A\u0440\u0435\u0441\u0435\u043D\u044C\u0435", "\u043F\u043E\u043D\u0435\u0434\u0435\u043B\u044C\u043D\u0438\u043A", "\u0432\u0442\u043E\u0440\u043D\u0438\u043A", "\u0441\u0440\u0435\u0434\u0430", "\u0447\u0435\u0442\u0432\u0435\u0440\u0433", "\u043F\u044F\u0442\u043D\u0438\u0446\u0430", "\u0441\u0443\u0431\u0431\u043E\u0442\u0430"];
    private static readonly string[] RuAbbrevWeekdays =
        ["\u0412\u0441", "\u041F\u043D", "\u0412\u0442", "\u0421\u0440", "\u0427\u0442", "\u041F\u0442", "\u0421\u0431"];
    private static readonly string[] RuFullMonths =
        ["\u042F\u043D\u0432\u0430\u0440\u044C", "\u0424\u0435\u0432\u0440\u0430\u043B\u044C", "\u041C\u0430\u0440\u0442", "\u0410\u043F\u0440\u0435\u043B\u044C", "\u041C\u0430\u0439", "\u0418\u044E\u043D\u044C", "\u0418\u044E\u043B\u044C", "\u0410\u0432\u0433\u0443\u0441\u0442", "\u0421\u0435\u043D\u0442\u044F\u0431\u0440\u044C", "\u041E\u043A\u0442\u044F\u0431\u0440\u044C", "\u041D\u043E\u044F\u0431\u0440\u044C", "\u0414\u0435\u043A\u0430\u0431\u0440\u044C"];
    private static readonly string[] RuAbbrevMonths =
        ["\u044F\u043D\u0432", "\u0444\u0435\u0432", "\u043C\u0430\u0440", "\u0430\u043F\u0440", "\u043C\u0430\u0439", "\u0438\u044E\u043D", "\u0438\u044E\u043B", "\u0430\u0432\u0433", "\u0441\u0435\u043D", "\u043E\u043A\u0442", "\u043D\u043E\u044F", "\u0434\u0435\u043A"];

    private static readonly string[] SvFullWeekdays =
        ["s\u00F6ndag", "m\u00E5ndag", "tisdag", "onsdag", "torsdag", "fredag", "l\u00F6rdag"];
    private static readonly string[] SvAbbrevWeekdays =
        ["s\u00F6n", "m\u00E5n", "tis", "ons", "tor", "fre", "l\u00F6r"];
    private static readonly string[] SvFullMonths =
        ["januari", "februari", "mars", "april", "maj", "juni", "juli", "augusti", "september", "oktober", "november", "december"];
    private static readonly string[] SvAbbrevMonths =
        ["jan", "feb", "mar", "apr", "maj", "jun", "jul", "aug", "sep", "okt", "nov", "dec"];

    private static readonly string[] TrFullWeekdays =
        ["Pazar", "Pazartesi", "Sal\u0131", "\u00C7ar\u015Famba", "Per\u015Fembe", "Cuma", "Cumartesi"];
    private static readonly string[] TrAbbrevWeekdays =
        ["Paz", "Pzt", "Sal", "\u00C7ar", "Per", "Cum", "Cmt"];
    private static readonly string[] TrFullMonths =
        ["Ocak", "\u015Eubat", "Mart", "Nisan", "May\u0131s", "Haziran", "Temmuz", "A\u011Fustos", "Eyl\u00FCl", "Ekim", "Kas\u0131m", "Aral\u0131k"];
    private static readonly string[] TrAbbrevMonths =
        ["Oca", "\u015Eub", "Mar", "Nis", "May", "Haz", "Tem", "A\u011Fu", "Eyl", "Eki", "Kas", "Ara"];

    internal static bool TryGetFormatLocale(uint lcid, out FormatLocale loc)
    {
        if (!TryGetLocaleProfile(lcid, out LocaleProfile profile))
        {
            loc = default;
            return false;
        }
        loc = profile.Lcid switch
        {
            0x0409 => new FormatLocale(profile, '.', ',', 2, 2, true, true, 1, 0, 0, '/', ':', "dddd, MMMM d, yyyy",
                EnFullWeekdays, EnAbbrevWeekdays, EnFullMonths, EnAbbrevMonths),
            0x007F => new FormatLocale(profile, '.', ',', 2, 2, true, true, 1, 0, 0, '/', ':', "dddd, dd MMMM yyyy",
                EnFullWeekdays, EnAbbrevWeekdays, EnFullMonths, EnAbbrevMonths),
            0x1C09 => new FormatLocale(profile, '.', '\u00A0', 2, 2, true, true, 1, 0, 1, '/', ':', "d MMMM yyyy",
                EnFullWeekdays, EnAbbrevWeekdays, EnFullMonths, EnZaAbbrevMonths),
            0x0809 => new FormatLocale(profile, '.', ',', 2, 2, true, true, 1, 0, 1, '/', ':', "dd MMMM yyyy",
                EnFullWeekdays, EnAbbrevWeekdays, EnFullMonths, EnAbbrevMonths),
            0x0407 => new FormatLocale(profile, ',', '.', 2, 2, true, true, 1, 3, 8, '.', ':', "dddd, d. MMMM yyyy",
                DeFullWeekdays, DeAbbrevWeekdays, DeFullMonths, DeAbbrevMonths),
            0x040C => new FormatLocale(profile, ',', '\u202F', 2, 2, true, true, 1, 3, 8, '/', ':', "dddd d MMMM yyyy",
                FrFullWeekdays, FrAbbrevWeekdays, FrFullMonths, FrAbbrevMonths),
            0x0C0A => new FormatLocale(profile, ',', '.', 2, 2, true, true, 1, 3, 8, '/', ':', "dddd, d' de 'MMMM' de 'yyyy",
                EsFullWeekdays, EsAbbrevWeekdays, EsFullMonths, EsAbbrevMonths),
            0x0410 => new FormatLocale(profile, ',', '.', 2, 2, true, true, 1, 3, 8, '/', ':', "dddd d MMMM yyyy",
                ItFullWeekdays, ItAbbrevWeekdays, ItFullMonths, ItAbbrevMonths),
            0x0413 => new FormatLocale(profile, ',', '.', 2, 2, true, true, 1, 2, 12, '-', ':', "dddd d MMMM yyyy",
                NlFullWeekdays, NlAbbrevWeekdays, NlFullMonths, NlAbbrevMonths),
            0x0416 => new FormatLocale(profile, ',', '.', 2, 2, true, true, 1, 2, 9, '/', ':', "dddd, d' de 'MMMM' de 'yyyy",
                PtFullWeekdays, PtAbbrevWeekdays, PtFullMonths, PtAbbrevMonths),
            0x0419 => new FormatLocale(profile, ',', '\u00A0', 2, 2, true, true, 1, 3, 8, '.', ':', "d MMMM yyyy '\u0433.'",
                RuFullWeekdays, RuAbbrevWeekdays, RuFullMonths, RuAbbrevMonths),
            0x041D => new FormatLocale(profile, ',', '\u00A0', 2, 2, true, true, 1, 3, 8, '-', ':', "'den 'd MMMM yyyy",
                SvFullWeekdays, SvAbbrevWeekdays, SvFullMonths, SvAbbrevMonths),
            0x041F => new FormatLocale(profile, ',', '.', 2, 2, true, true, 1, 0, 1, '.', ':', "d MMMM yyyy dddd",
                TrFullWeekdays, TrAbbrevWeekdays, TrFullMonths, TrAbbrevMonths),
            _ => default,
        };
        return loc.FullWeekdays is not null;
    }

    // ---- Unmanaged entry points (use deterministic en-US 0x0409 default off-Windows) ------------------------------------

    [UnmanagedCallersOnly]
    private static int VarWeekdayName(int weekday, int abbrev, int firstDay, uint flags, nint* bstr) =>
        VarWeekdayNameCore(weekday, abbrev, firstDay, flags, DefaultStandInFormatLcid, bstr);

    [UnmanagedCallersOnly]
    private static int VarMonthName(int month, int abbrev, uint flags, nint* bstr) =>
        VarMonthNameCore(month, abbrev, flags, DefaultStandInFormatLcid, bstr);

    [UnmanagedCallersOnly]
    private static int VarFormatNumber(NativeVariant* input, int numDig, int incLead, int useParens, int group, uint flags, nint* bstr) =>
        VarFormatNumberCore(input, numDig, incLead, useParens, group, flags, DefaultStandInFormatLcid, bstr);

    [UnmanagedCallersOnly]
    private static int VarFormatCurrency(NativeVariant* input, int numDig, int incLead, int useParens, int group, uint flags, nint* bstr) =>
        VarFormatCurrencyCore(input, numDig, incLead, useParens, group, flags, DefaultStandInFormatLcid, bstr);

    [UnmanagedCallersOnly]
    private static int VarFormatPercent(NativeVariant* input, int numDig, int incLead, int useParens, int group, uint flags, nint* bstr) =>
        VarFormatPercentCore(input, numDig, incLead, useParens, group, flags, DefaultStandInFormatLcid, bstr);

    [UnmanagedCallersOnly]
    private static int VarFormatDateTime(NativeVariant* input, int namedFormat, uint flags, nint* bstr) =>
        VarFormatDateTimeCore(input, namedFormat, flags, DefaultStandInFormatLcid, bstr);

    [UnmanagedCallersOnly]
    private static int VarFormat(NativeVariant* input, char* format, int firstDay, int firstWeek, uint flags, nint* bstr) =>
        VarFormatCore(input, format, firstDay, firstWeek, flags, DefaultStandInFormatLcid, bstr);

    // ---- LCID-parameterized cores (used by ScalarFormat off-Windows & StandInComparisonTests) ---------------------------

    internal static int VarWeekdayNameCore(int weekday, int abbrev, int firstDay, uint flags, uint lcid, nint* bstr)
    {
        if (bstr is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *bstr = 0;
        if (flags != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (weekday is < 1 or > 7 || firstDay is < 0 or > 7)
        {
            return OleAut.E_INVALIDARG;
        }
        if (!TryGetFormatLocale(lcid, out FormatLocale loc))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        int effFirst = firstDay == 0
            ? (loc.Profile.FirstDayOfWeekWin == 6 ? 1 : loc.Profile.FirstDayOfWeekWin + 2)
            : firstDay;
        int day0 = ((effFirst - 1) + (weekday - 1)) % 7;
        string name = abbrev != 0 ? loc.AbbrevWeekdays[day0] : loc.FullWeekdays[day0];
        nint allocated = BstrOf(name);
        if (allocated == 0)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        *bstr = allocated;
        return OleAut.S_OK;
    }

    internal static int VarMonthNameCore(int month, int abbrev, uint flags, uint lcid, nint* bstr)
    {
        if (bstr is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *bstr = 0;
        if (flags != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (month is < 1 or > 12)
        {
            return OleAut.E_INVALIDARG;
        }
        if (!TryGetFormatLocale(lcid, out FormatLocale loc))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        string name = abbrev != 0 ? loc.AbbrevMonths[month - 1] : loc.FullMonths[month - 1];
        nint allocated = BstrOf(name);
        if (allocated == 0)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        *bstr = allocated;
        return OleAut.S_OK;
    }

    internal static int VarFormatNumberCore(NativeVariant* input, int numDig, int incLead, int useParens, int group, uint flags, uint lcid, nint* bstr) =>
        FormatNumericApi(input, numDig, incLead, useParens, group, flags, lcid, NumFormatKind.Number, bstr);

    internal static int VarFormatCurrencyCore(NativeVariant* input, int numDig, int incLead, int useParens, int group, uint flags, uint lcid, nint* bstr) =>
        FormatNumericApi(input, numDig, incLead, useParens, group, flags, lcid, NumFormatKind.Currency, bstr);

    internal static int VarFormatPercentCore(NativeVariant* input, int numDig, int incLead, int useParens, int group, uint flags, uint lcid, nint* bstr) =>
        FormatNumericApi(input, numDig, incLead, useParens, group, flags, lcid, NumFormatKind.Percent, bstr);

    private static int FormatNumericApi(
        NativeVariant* input,
        int numDig,
        int incLead,
        int useParens,
        int group,
        uint flags,
        uint lcid,
        NumFormatKind kind,
        nint* bstr)
    {
        if (bstr is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *bstr = 0;
        if (input is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (flags != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (numDig < -1
            || incLead is not (-2 or -1 or 0)
            || useParens is not (-2 or -1 or 0)
            || group is not (-2 or -1 or 0))
        {
            return OleAut.E_INVALIDARG;
        }
        if (numDig > 255)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (!TryGetFormatLocale(lcid, out FormatLocale loc))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        // oleaut32 VarFormatNumber / VarFormatCurrency / VarFormatPercent return S_OK with null BSTR for VT_EMPTY and VT_NULL,
        // and E_INVALIDARG for a null VT_BSTR pointer (verified byte-for-byte in StandInComparisonTests).
        VarType rawVt = (VarType)input->Vt;
        if (rawVt is VarType.Empty or VarType.Null)
        {
            *bstr = 0;
            return OleAut.S_OK;
        }
        if (rawVt == VarType.Bstr && input->Pointer == 0)
        {
            return OleAut.E_INVALIDARG;
        }
        int hr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        string formatted = FormatNumericWithOptions(num, kind, numDig, incLead, useParens, group, in loc);
        nint allocated = BstrOf(formatted);
        if (allocated == 0)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        *bstr = allocated;
        return OleAut.S_OK;
    }

    internal static int VarFormatDateTimeCore(NativeVariant* input, int namedFormat, uint flags, uint lcid, nint* bstr)
    {
        if (bstr is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *bstr = 0;
        if (input is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (flags != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (namedFormat is < 0 or > 4)
        {
            return OleAut.E_INVALIDARG;
        }
        if (!TryGetFormatLocale(lcid, out FormatLocale loc))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        // oleaut32 VarFormatDateTime returns S_OK with null BSTR for VT_NULL, and E_INVALIDARG for null VT_BSTR pointer
        // (while VT_EMPTY formats OA date 0.0).
        VarType rawVt = (VarType)input->Vt;
        if (rawVt == VarType.Null)
        {
            *bstr = 0;
            return OleAut.S_OK;
        }
        if (rawVt == VarType.Bstr && input->Pointer == 0)
        {
            return OleAut.E_INVALIDARG;
        }
        int hr = TryConvertVariantToDateForFormat(input, loc.Profile, out double oaDate);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        hr = FormatNamedDateTime(oaDate, namedFormat, in loc, out string formatted);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        nint allocated = BstrOf(formatted);
        if (allocated == 0)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        *bstr = allocated;
        return OleAut.S_OK;
    }

    internal static int VarFormatCore(NativeVariant* input, char* format, int firstDay, int firstWeek, uint flags, uint lcid, nint* bstr)
    {
        if (bstr is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *bstr = 0;
        if (input is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (flags != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (firstDay is < 0 or > 7 || firstWeek is < 0 or > 3)
        {
            return OleAut.E_INVALIDARG;
        }
        if (!TryGetFormatLocale(lcid, out FormatLocale loc))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        VarType vt = (VarType)input->Vt;
        if ((vt & (VarType.ByRef | VarType.Array)) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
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
        if (vt == VarType.Bstr && input->Pointer != 0 && (ByteLen(input->Pointer) & 1) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }

        ReadOnlySpan<char> fmt = format is null
            ? ReadOnlySpan<char>.Empty
            : MemoryMarshal.CreateReadOnlySpanFromNullTerminated(format);

        int hr = FormatCoreString(input, vt, fmt, firstDay, firstWeek, in loc, out string? result);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        if (result is null)
        {
            *bstr = 0;
            return OleAut.S_OK;
        }
        nint allocated = BstrOf(result);
        if (allocated == 0)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        *bstr = allocated;
        return OleAut.S_OK;
    }

    // ---- DecimalDigits: exact decimal magnitude + exponent for rounding & formatting ------------------------------------

    private readonly struct DecimalDigits
    {
        public readonly bool Negative;
        public readonly bool IsZero;
        public readonly string Digits; // significant digits, no leading/trailing zeros (empty if IsZero)
        public readonly int Exponent;  // value = 0.<Digits> * 10^Exponent (so "123.45" -> Digits="12345", Exponent=3)

        public DecimalDigits(bool negative, string digits, int exponent)
        {
            int start = 0;
            while (start < digits.Length && digits[start] == '0') start++;
            int end = digits.Length;
            while (end > start && digits[end - 1] == '0') end--;
            if (start == end)
            {
                Negative = false;
                IsZero = true;
                Digits = string.Empty;
                Exponent = 0;
            }
            else
            {
                Negative = negative;
                IsZero = false;
                Digits = start == 0 && end == digits.Length ? digits : digits[start..end];
                Exponent = exponent - start;
            }
        }

        public static DecimalDigits Zero => new(false, string.Empty, 0);

        public DecimalDigits Scale10(int deltaExp) =>
            IsZero ? Zero : new DecimalDigits(Negative, Digits, Exponent + deltaExp);

        public static DecimalDigits FromInt64(long value)
        {
            if (value == 0) return Zero;
            bool neg = value < 0;
            ulong mag = neg ? unchecked((ulong)(-value)) : (ulong)value;
            string s = mag.ToString(CultureInfo.InvariantCulture);
            return new DecimalDigits(neg, s, s.Length);
        }

        public static DecimalDigits FromDecimalValue(DecimalValue dv)
        {
            if (dv.High32 == 0 && dv.Low64 == 0) return Zero;
            UInt128 mag = ((UInt128)dv.High32 << 64) | dv.Low64;
            Span<char> buf = stackalloc char[32];
            int count = 0;
            while (mag != 0)
            {
                UInt128 q = mag / 10;
                buf[count++] = (char)('0' + (uint)(mag - (q * 10)));
                mag = q;
            }
            buf[..count].Reverse();
            return new DecimalDigits(dv.Negative, new string(buf[..count]), count - dv.Scale);
        }

        public static DecimalDigits FromDouble(double value, int sigDigits)
        {
            if (value == 0.0) return Zero;
            bool neg = value < 0;
            double mag = neg ? -value : value;
            string sci = sigDigits == 7
                ? ((float)mag).ToString("E6", CultureInfo.InvariantCulture)
                : mag.ToString("E14", CultureInfo.InvariantCulture);
            int eIdx = sci.IndexOf('E');
            int exp = int.Parse(sci.AsSpan(eIdx + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            Span<char> buf = stackalloc char[20];
            int count = 0;
            for (int i = 0; i < eIdx; i++)
            {
                char c = sci[i];
                if (c is >= '0' and <= '9') buf[count++] = c;
            }
            return new DecimalDigits(neg, new string(buf[..count]), exp + 1);
        }
    }

    private static int TryValidateAndExtractNumber(NativeVariant* input, in LocaleProfile profile, out DecimalDigits num)
    {
        num = DecimalDigits.Zero;
        VarType vt = (VarType)input->Vt;
        if ((vt & (VarType.ByRef | VarType.Array)) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (IsKnownInvalidVarType(vt))
        {
            return OleAut.DISP_E_BADVARTYPE;
        }
        if (!IsSupportedScalarVarType(vt))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (vt == VarType.Null)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        if (vt == VarType.Empty)
        {
            num = DecimalDigits.Zero;
            return OleAut.S_OK;
        }
        if (vt == VarType.Decimal)
        {
            if (!IsValidDecimal(input)) return OleAut.E_INVALIDARG;
            num = DecimalDigits.FromDecimalValue(ReadVariantDecimal(input));
            return OleAut.S_OK;
        }
        switch (vt)
        {
            case VarType.UI1:
                num = DecimalDigits.FromInt64(*(byte*)&input->Int64);
                return OleAut.S_OK;
            case VarType.I2:
            case VarType.Bool:
                num = DecimalDigits.FromInt64(*(short*)&input->Int64);
                return OleAut.S_OK;
            case VarType.I4:
                num = DecimalDigits.FromInt64(*(int*)&input->Int64);
                return OleAut.S_OK;
            case VarType.I8:
                num = DecimalDigits.FromInt64(input->Int64);
                return OleAut.S_OK;
            case VarType.Currency:
                {
                    long cy = input->Int64;
                    bool neg = cy < 0;
                    ulong mag = neg ? unchecked((ulong)(-cy)) : (ulong)cy;
                    num = DecimalDigits.FromDecimalValue(new DecimalValue(4, neg, 0, mag));
                    return OleAut.S_OK;
                }
            case VarType.R4:
                {
                    float f = *(float*)&input->Int64;
                    if (!float.IsFinite(f)) return OleAut.NotAvailableOnPlatform;
                    num = DecimalDigits.FromDouble(f, 7);
                    return OleAut.S_OK;
                }
            case VarType.R8:
            case VarType.Date:
                {
                    double d = input->Double;
                    if (!double.IsFinite(d)) return OleAut.NotAvailableOnPlatform;
                    num = DecimalDigits.FromDouble(d, 15);
                    return OleAut.S_OK;
                }
            case VarType.Bstr:
                {
                    if (input->Pointer != 0 && (ByteLen(input->Pointer) & 1) != 0)
                    {
                        return OleAut.NotAvailableOnPlatform;
                    }
                    ReadOnlySpan<char> span = BstrSpanToNul(input->Pointer);
                    return TryParseStringToDecimalDigits(span, in profile, out num);
                }
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    private static int TryParseStringToDecimalDigits(ReadOnlySpan<char> span, in LocaleProfile profile, out DecimalDigits num)
    {
        num = DecimalDigits.Zero;
        ReadOnlySpan<char> trimmed = TrimOleSpaces(span);
        if (trimmed.IsEmpty)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        int bufCap = Math.Max(16, span.Length + 2);
        char[]? rented = bufCap > 128 ? System.Buffers.ArrayPool<char>.Shared.Rent(bufCap) : null;
        Span<char> normBuf = rented is not null ? rented.AsSpan(0, bufCap) : stackalloc char[Math.Min(bufCap, 128)];
        try
        {
            if (!TryParseOleNumberText(span, in profile, allowBoolKeywords: false, normBuf, out ParsedNumber parsed, out int hr))
            {
                return hr;
            }
            if (parsed.Kind == ParsedNumberKind.RadixUInt32)
            {
                num = DecimalDigits.FromInt64(unchecked((int)parsed.RadixBits));
                return OleAut.S_OK;
            }
            ReadOnlySpan<char> norm = normBuf[..parsed.NormalizedLength];
            int decHr = ParseInvariantDecimal(norm, out DecimalValue dv);
            if (decHr == OleAut.S_OK)
            {
                // If Decimal underflowed a tiny non-zero scientific literal like "1e-300" to 0, preserve Double magnitude.
                if (dv.High32 == 0 && dv.Low64 == 0
                    && double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out double tiny)
                    && tiny != 0.0 && double.IsFinite(tiny))
                {
                    num = DecimalDigits.FromDouble(tiny, 15);
                    return OleAut.S_OK;
                }
                num = DecimalDigits.FromDecimalValue(dv);
                return OleAut.S_OK;
            }
            if (double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                if (!double.IsFinite(d)) return OleAut.DISP_E_OVERFLOW;
                num = DecimalDigits.FromDouble(d, 15);
                return OleAut.S_OK;
            }
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Rounds <paramref name="num"/> to <paramref name="fracDigits"/> decimal places using round-half-away-from-zero
    /// (matching oleaut32 VarFormat / VarFormatNumber / VarFormatCurrency / VarFormatPercent), returning exact
    /// unsigned integer digits (empty if zero) and fractional digits (exactly <paramref name="fracDigits"/> chars).
    /// </summary>
    private static void RoundFixed(in DecimalDigits num, int fracDigits, out bool isNegative, out string intPart, out string fracPart)
    {
        if (num.IsZero)
        {
            isNegative = false;
            intPart = "0";
            fracPart = fracDigits > 0 ? new string('0', fracDigits) : string.Empty;
            return;
        }

        // Keep total digits up to position (num.Exponent + fracDigits) from the start of num.Digits.
        int keep = num.Exponent + fracDigits;
        if (keep < 0)
        {
            isNegative = false;
            intPart = "0";
            fracPart = fracDigits > 0 ? new string('0', fracDigits) : string.Empty;
            return;
        }

        // Build digit array representing num.Digits[0..keep], then apply round-half-away-from-zero.
        int sigLen = num.Digits.Length;
        bool roundUp = keep < sigLen && num.Digits[keep] >= '5';
        if (keep == 0)
        {
            if (!roundUp)
            {
                isNegative = false;
                intPart = "0";
                fracPart = fracDigits > 0 ? new string('0', fracDigits) : string.Empty;
                return;
            }
            isNegative = num.Negative;
            if (fracDigits == 0)
            {
                intPart = "1";
                fracPart = string.Empty;
            }
            else
            {
                intPart = "0";
                fracPart = new string('0', fracDigits - 1) + "1";
            }
            return;
        }

        int totalLen = Math.Max(keep, fracDigits);
        char[] buf = new char[totalLen + 1];
        // Fill aligned to the right of buf[1..totalLen+1].
        int padLeft = totalLen - keep;
        for (int i = 0; i < padLeft; i++) buf[1 + i] = '0';
        for (int i = 0; i < keep; i++)
        {
            buf[1 + padLeft + i] = i < sigLen ? num.Digits[i] : '0';
        }
        buf[0] = '0';

        if (roundUp)
        {
            int idx = totalLen;
            while (idx >= 0)
            {
                if (buf[idx] < '9')
                {
                    buf[idx]++;
                    break;
                }
                buf[idx] = '0';
                idx--;
            }
        }

        int split = (totalLen + 1) - fracDigits;
        int intStart = 0;
        while (intStart < split - 1 && buf[intStart] == '0') intStart++;
        intPart = new string(buf, intStart, split - intStart);
        fracPart = fracDigits > 0 ? new string(buf, split, fracDigits) : string.Empty;

        bool allZero = intPart == "0";
        if (allZero)
        {
            for (int i = 0; i < fracPart.Length; i++)
            {
                if (fracPart[i] != '0')
                {
                    allZero = false;
                    break;
                }
            }
        }
        isNegative = !allZero && num.Negative;
    }

    private static string ApplyGrouping(string intDigits, char groupSep)
    {
        if (intDigits.Length <= 3) return intDigits;
        var sb = new StringBuilder(intDigits.Length + (intDigits.Length / 3));
        int firstGroup = intDigits.Length % 3;
        if (firstGroup == 0) firstGroup = 3;
        sb.Append(intDigits, 0, firstGroup);
        for (int i = firstGroup; i < intDigits.Length; i += 3)
        {
            sb.Append(groupSep);
            sb.Append(intDigits, i, 3);
        }
        return sb.ToString();
    }

    private static string FormatNumericWithOptions(
        DecimalDigits num,
        NumFormatKind kind,
        int numDig,
        int incLead,
        int useParens,
        int group,
        in FormatLocale loc)
    {
        if (kind == NumFormatKind.Percent)
        {
            num = num.Scale10(2);
        }
        int digits = numDig == -1
            ? (kind == NumFormatKind.Currency ? loc.MonDigits : loc.NumDigits)
            : numDig;
        bool leadingZero = incLead == -2 ? loc.LeadingZero : incLead != 0;
        bool grouping = group == -2 ? loc.UseGrouping : group != 0;

        RoundFixed(in num, digits, out bool isNeg, out string intPart, out string fracPart);

        char decSep = kind == NumFormatKind.Currency ? loc.MonDecimalSep : loc.Profile.DecimalSep;
        char grpSep = kind == NumFormatKind.Currency ? loc.MonGroupSep : loc.Profile.GroupSep;

        string intStr;
        if (!leadingZero && intPart == "0")
        {
            intStr = string.Empty;
        }
        else
        {
            intStr = grouping ? ApplyGrouping(intPart, grpSep) : intPart;
        }

        string body = digits > 0 ? string.Concat(intStr, decSep, fracPart) : intStr;

        if (kind == NumFormatKind.Number)
        {
            if (!isNeg) return body;
            bool parens = useParens == -2 ? (loc.NegNumberFormat == 0) : useParens != 0;
            if (parens) return "(" + body + ")";
            return loc.NegNumberFormat switch
            {
                2 => "- " + body,
                3 => body + "-",
                4 => body + " -",
                _ => "-" + body,
            };
        }

        if (kind == NumFormatKind.Percent)
        {
            if (!isNeg) return body + "%";
            bool parens = useParens == -2 ? (loc.NegNumberFormat == 0) : useParens != 0;
            return parens ? "(" + body + "%)" : "-" + body + "%";
        }

        // Currency
        string sym = loc.Profile.CurrencySymbol;
        if (!isNeg)
        {
            return loc.PosCurrencyFormat switch
            {
                1 => body + sym,
                2 => sym + " " + body,
                3 => body + " " + sym,
                _ => sym + body,
            };
        }
        bool curParens = useParens == -2
            ? loc.NegCurrencyFormat is 0 or 4 or 14 or 15
            : useParens != 0;
        if (curParens)
        {
            return loc.PosCurrencyFormat switch
            {
                1 => "(" + body + sym + ")",
                2 => "(" + sym + " " + body + ")",
                3 => "(" + body + " " + sym + ")",
                _ => "(" + sym + body + ")",
            };
        }
        return loc.NegCurrencyFormat switch
        {
            0 => "-" + sym + body,
            1 => "-" + sym + body,
            2 => sym + "-" + body,
            3 => sym + body + "-",
            4 => "-" + body + sym,
            5 => "-" + body + sym,
            6 => body + "-" + sym,
            7 => body + sym + "-",
            8 => "-" + body + " " + sym,
            9 => "-" + sym + " " + body,
            10 => body + " " + sym + "-",
            11 => sym + " " + body + "-",
            12 => sym + " -" + body,
            13 => body + "- " + sym,
            14 => "-" + sym + " " + body,
            15 => "-" + body + " " + sym,
            _ => "-" + sym + body,
        };
    }

    // ---- Date/Time helpers ----------------------------------------------------------------------------------------------

    private static int TryConvertVariantToDateForFormat(NativeVariant* input, in LocaleProfile profile, out double oaDate)
    {
        oaDate = 0;
        VarType vt = (VarType)input->Vt;
        if ((vt & (VarType.ByRef | VarType.Array)) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (IsKnownInvalidVarType(vt))
        {
            return OleAut.DISP_E_BADVARTYPE;
        }
        if (!IsSupportedScalarVarType(vt))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (vt == VarType.Null)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        if (vt == VarType.Date)
        {
            // oleaut32 passes VT_DATE directly to VarUdateFromDate (which returns E_INVALIDARG out-of-range, not DISP_E_OVERFLOW).
            oaDate = input->Double;
            return OleAut.S_OK;
        }
        if (vt == VarType.Decimal && !IsValidDecimal(input))
        {
            return OleAut.E_INVALIDARG;
        }
        NativeVariant tmp = default;
        tmp.Vt = (ushort)VarType.Date;
        int hr = ConvertToDate(input, vt, profile.Lcid, &tmp);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        oaDate = tmp.Double;
        return OleAut.S_OK;
    }

    private static int FormatNamedDateTime(double oaDate, int namedFormat, in FormatLocale loc, out string formatted)
    {
        formatted = string.Empty;
        OleUDate ud;
        int hr = VarUdateFromDateCore(oaDate, 0, &ud);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        formatted = namedFormat switch
        {
            0 => FormatGeneralDate(ud.St, in loc),
            1 => FormatWinDatePattern(ud.St, loc.LongDatePattern, in loc),
            2 => FormatWinDatePattern(ud.St, loc.Profile.ShortDatePattern, in loc),
            3 => FormatWinDatePattern(ud.St, loc.Profile.LongTimePattern, in loc),
            4 => $"{ud.St.Hour:D2}{loc.TimeSep}{ud.St.Minute:D2}",
            _ => string.Empty,
        };
        return OleAut.S_OK;
    }

    private static string FormatGeneralDate(in OleSystemTime st, in FormatLocale loc)
    {
        bool hasDate = st.Year != 1899 || st.Month != 12 || st.Day != 30;
        bool hasTime = st.Hour != 0 || st.Minute != 0 || st.Second != 0;
        if (hasDate && hasTime)
        {
            return FormatWinDatePattern(st, loc.Profile.ShortDatePattern, in loc) + " " + FormatWinDatePattern(st, loc.Profile.LongTimePattern, in loc);
        }
        if (hasDate)
        {
            return FormatWinDatePattern(st, loc.Profile.ShortDatePattern, in loc);
        }
        return FormatWinDatePattern(st, loc.Profile.LongTimePattern, in loc);
    }

    /// <summary>Formats a Windows GetDateFormat/GetTimeFormat pattern (supports d/dd/ddd/dddd, M/MM/MMM/MMMM, y/yy/yyyy, h/hh/H/HH, m/mm, s/ss, t/tt, and '...' literals).</summary>
    private static string FormatWinDatePattern(in OleSystemTime st, string pattern, in FormatLocale loc)
    {
        var sb = new StringBuilder(32);
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            if (c == '\'')
            {
                i++;
                while (i < pattern.Length)
                {
                    if (pattern[i] == '\'')
                    {
                        i++;
                        if (i < pattern.Length && pattern[i] == '\'')
                        {
                            sb.Append('\'');
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    else
                    {
                        sb.Append(pattern[i++]);
                    }
                }
                continue;
            }
            int start = i;
            while (i < pattern.Length && pattern[i] == c) i++;
            int w = i - start;
            switch (c)
            {
                case 'y':
                    if (w <= 2) sb.Append((st.Year % 100).ToString("D2", CultureInfo.InvariantCulture));
                    else sb.Append(st.Year.ToString("D4", CultureInfo.InvariantCulture));
                    break;
                case 'M':
                    if (w == 1) sb.Append(st.Month.ToString(CultureInfo.InvariantCulture));
                    else if (w == 2) sb.Append(st.Month.ToString("D2", CultureInfo.InvariantCulture));
                    else if (w == 3) sb.Append(loc.AbbrevMonths[st.Month - 1]);
                    else sb.Append(loc.FullMonths[st.Month - 1]);
                    break;
                case 'd':
                    if (w == 1) sb.Append(st.Day.ToString(CultureInfo.InvariantCulture));
                    else if (w == 2) sb.Append(st.Day.ToString("D2", CultureInfo.InvariantCulture));
                    else if (w == 3) sb.Append(loc.AbbrevWeekdays[st.DayOfWeek]);
                    else sb.Append(loc.FullWeekdays[st.DayOfWeek]);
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
                    string des = st.Hour < 12 ? loc.Profile.AmDesignator : loc.Profile.PmDesignator;
                    sb.Append(w == 1 && des.Length > 0 ? des[..1] : des);
                    break;
                default:
                    sb.Append(c, w);
                    break;
            }
        }
        return sb.ToString();
    }

    // ---- VarFormat engine -----------------------------------------------------------------------------------------------

    private static int FormatCoreString(
        NativeVariant* input,
        VarType vt,
        ReadOnlySpan<char> fmt,
        int firstDay,
        int firstWeek,
        in FormatLocale loc,
        out string? result)
    {
        result = null;

        // 1. Empty / null format -> general string conversion.
        if (fmt.IsEmpty)
        {
            int gHr = FormatGeneralVariant(input, vt, in loc, out string gStr);
            if (gHr != OleAut.S_OK) return gHr;
            result = (vt is VarType.Null or VarType.Empty || (vt == VarType.Bstr && gStr.Length == 0)) ? null : gStr;
            return OleAut.S_OK;
        }

        // 2. Named formats (case-insensitive exact match).
        if (TryFormatNamed(input, vt, fmt, in loc, out string? namedRes, out int namedHr))
        {
            result = namedRes;
            return namedHr;
        }

        // 3. Split custom format into up to 4 sections on unquoted, unescaped ';'.
        Span<Range> sections = stackalloc Range[4];
        int sectionCount = SplitFormatSections(fmt, sections);

        // Classify section 0 (and subsequent sections only for numeric/date disambiguation;
        // text formats take precedence when text placeholders/case tokens appear without numeric tokens,
        // so literals in section 1 like '@;empty' are not misread as date letters).
        ClassifyFormat(fmt, sections[..sectionCount], out bool hasText, out bool hasNum, out bool hasDate);

        if (hasText && !hasNum)
        {
            return FormatCustomText(input, vt, fmt, sections[..sectionCount], in loc, out result);
        }

        if (hasDate && !hasNum)
        {
            return FormatCustomDate(input, vt, fmt, sections[..sectionCount], firstDay, firstWeek, in loc, out result);
        }

        // Numeric (or pure-literal multi-section like 'pos;neg;zero;nil').
        return FormatCustomNumeric(input, vt, fmt, sections[..sectionCount], in loc, out result);
    }

    private static int FormatGeneralVariant(NativeVariant* input, VarType vt, in FormatLocale loc, out string result)
    {
        result = string.Empty;
        if (vt is VarType.Null or VarType.Empty)
        {
            return OleAut.S_OK;
        }
        if (vt == VarType.Bstr)
        {
            ReadOnlySpan<char> span = BstrSpan(input->Pointer);
            result = new string(span.Length > 255 ? span[..255] : span);
            return OleAut.S_OK;
        }
        if (vt == VarType.Bool)
        {
            result = *(short*)&input->Int64 != 0 ? "True" : "False";
            return OleAut.S_OK;
        }
        if (vt == VarType.Date)
        {
            return FormatNamedDateTime(input->Double, 0, in loc, out result);
        }
        NativeVariant bstrVar = default;
        bstrVar.Vt = (ushort)VarType.Bstr;
        int hr = ConvertToBstr(input, vt, loc.Profile.Lcid, VariantAlphaBool, &bstrVar);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        result = new string(BstrSpan(bstrVar.Pointer));
        FreeBstr(bstrVar.Pointer);
        return OleAut.S_OK;
    }

    private static bool TryFormatNamed(
        NativeVariant* input,
        VarType vt,
        ReadOnlySpan<char> fmt,
        in FormatLocale loc,
        out string? result,
        out int hr)
    {
        result = null;
        hr = OleAut.S_OK;

        if (fmt.Equals("General Number", StringComparison.OrdinalIgnoreCase))
        {
            if (vt is VarType.Null or VarType.Empty) return true;
            int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
            if (numHr != OleAut.S_OK)
            {
                if (vt == VarType.Bstr)
                {
                    hr = FormatGeneralVariant(input, vt, in loc, out string g);
                    result = g.Length == 0 ? null : g;
                    return true;
                }
                hr = numHr;
                return true;
            }
            if (vt == VarType.Bool)
            {
                result = *(short*)&input->Int64 != 0 ? "-1" : "0";
                return true;
            }
            if (vt == VarType.Bstr)
            {
                result = FormatGeneralNumberDigits(num, loc.Profile.DecimalSep);
                return true;
            }
            if (vt == VarType.Date)
            {
                result = FormatFloatingForLocale(input->Double, 15, loc.Profile.DecimalSep);
                return true;
            }
            hr = FormatGeneralVariant(input, vt, in loc, out string g2);
            result = g2;
            return true;
        }
        if (fmt.Equals("Currency", StringComparison.OrdinalIgnoreCase))
        {
            if (vt is VarType.Null or VarType.Empty) return true;
            int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
            if (numHr != OleAut.S_OK)
            {
                if (vt == VarType.Bstr)
                {
                    hr = FormatGeneralVariant(input, vt, in loc, out string g);
                    result = g.Length == 0 ? null : g;
                    return true;
                }
                hr = numHr;
                return true;
            }
            result = FormatNumericWithOptions(num, NumFormatKind.Currency, -1, -2, -2, -2, in loc);
            return true;
        }
        if (fmt.Equals("Fixed", StringComparison.OrdinalIgnoreCase))
        {
            if (vt is VarType.Null or VarType.Empty) return true;
            int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
            if (numHr != OleAut.S_OK)
            {
                if (vt == VarType.Bstr)
                {
                    hr = FormatGeneralVariant(input, vt, in loc, out string g);
                    result = g.Length == 0 ? null : g;
                    return true;
                }
                hr = numHr;
                return true;
            }
            result = FormatNumericWithOptions(num, NumFormatKind.Number, 2, -1, 0, 0, in loc);
            return true;
        }
        if (fmt.Equals("Standard", StringComparison.OrdinalIgnoreCase))
        {
            if (vt is VarType.Null or VarType.Empty) return true;
            int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
            if (numHr != OleAut.S_OK)
            {
                if (vt == VarType.Bstr)
                {
                    hr = FormatGeneralVariant(input, vt, in loc, out string g);
                    result = g.Length == 0 ? null : g;
                    return true;
                }
                hr = numHr;
                return true;
            }
            result = FormatNumericWithOptions(num, NumFormatKind.Number, 2, -1, 0, -1, in loc);
            return true;
        }
        if (fmt.Equals("Percent", StringComparison.OrdinalIgnoreCase))
        {
            if (vt is VarType.Null or VarType.Empty) return true;
            int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
            if (numHr != OleAut.S_OK)
            {
                if (vt == VarType.Bstr)
                {
                    hr = FormatGeneralVariant(input, vt, in loc, out string g);
                    result = g.Length == 0 ? null : g;
                    return true;
                }
                hr = numHr;
                return true;
            }
            result = FormatNumericWithOptions(num, NumFormatKind.Percent, 2, -1, 0, 0, in loc);
            return true;
        }
        if (fmt.Equals("Scientific", StringComparison.OrdinalIgnoreCase))
        {
            if (vt is VarType.Null or VarType.Empty) return true;
            int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
            if (numHr != OleAut.S_OK)
            {
                if (vt == VarType.Bstr)
                {
                    hr = FormatGeneralVariant(input, vt, in loc, out string g);
                    result = g.Length == 0 ? null : g;
                    return true;
                }
                hr = numHr;
                return true;
            }
            result = FormatScientific(num, intDigits: 1, fracDigits: 2, minFracDigits: 2, hasDecimalPoint: true, expChar: 'E', expShowPlus: true, expMinDigits: 2, loc.Profile.DecimalSep);
            return true;
        }
        if (fmt.Equals("Yes/No", StringComparison.OrdinalIgnoreCase)
            || fmt.Equals("True/False", StringComparison.OrdinalIgnoreCase)
            || fmt.Equals("On/Off", StringComparison.OrdinalIgnoreCase))
        {
            if (vt is VarType.Null or VarType.Empty) return true;
            int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
            if (numHr != OleAut.S_OK)
            {
                if (vt == VarType.Bstr)
                {
                    hr = FormatGeneralVariant(input, vt, in loc, out string g);
                    result = g.Length == 0 ? null : g;
                    return true;
                }
                hr = numHr;
                return true;
            }
            bool truth = !num.IsZero;
            if (fmt[0] is 'Y' or 'y') result = truth ? "Yes" : "No";
            else if (fmt[0] is 'T' or 't') result = truth ? "True" : "False";
            else result = truth ? "On" : "Off";
            return true;
        }

        int dtNamed = -1;
        bool isMediumDate = false;
        bool isMediumTime = false;
        if (fmt.Equals("General Date", StringComparison.OrdinalIgnoreCase)) dtNamed = 0;
        else if (fmt.Equals("Long Date", StringComparison.OrdinalIgnoreCase)) dtNamed = 1;
        else if (fmt.Equals("Medium Date", StringComparison.OrdinalIgnoreCase)) isMediumDate = true;
        else if (fmt.Equals("Short Date", StringComparison.OrdinalIgnoreCase)) dtNamed = 2;
        else if (fmt.Equals("Long Time", StringComparison.OrdinalIgnoreCase)) dtNamed = 3;
        else if (fmt.Equals("Medium Time", StringComparison.OrdinalIgnoreCase)) isMediumTime = true;
        else if (fmt.Equals("Short Time", StringComparison.OrdinalIgnoreCase)) dtNamed = 4;
        else return false;

        if (vt is VarType.Null or VarType.Empty) return true;
        int dHr = TryConvertVariantToDateForFormat(input, loc.Profile, out double oaDate);
        if (dHr != OleAut.S_OK)
        {
            if (vt == VarType.Bstr)
            {
                ReadOnlySpan<char> span = BstrSpan(input->Pointer);
                string s = new(span.Length > 255 ? span[..255] : span);
                result = s.Length == 0 ? null : s;
                return true;
            }
            hr = dHr;
            return true;
        }
        if (isMediumDate)
        {
            OleUDate ud;
            hr = VarUdateFromDateCore(oaDate, 0, &ud);
            if (hr == OleAut.S_OK)
            {
                result = $"{ud.St.Day:D2}-{loc.AbbrevMonths[ud.St.Month - 1]}-{ud.St.Year % 100:D2}";
            }
            return true;
        }
        if (isMediumTime)
        {
            OleUDate ud;
            hr = VarUdateFromDateCore(oaDate, 0, &ud);
            if (hr == OleAut.S_OK)
            {
                int h12 = ud.St.Hour % 12;
                if (h12 == 0) h12 = 12;
                string ap = ud.St.Hour < 12 ? loc.Profile.AmDesignator : loc.Profile.PmDesignator;
                result = string.IsNullOrEmpty(ap)
                    ? $"{h12:D2}{loc.TimeSep}{ud.St.Minute:D2}"
                    : $"{h12:D2}{loc.TimeSep}{ud.St.Minute:D2} {ap}";
            }
            return true;
        }
        hr = FormatNamedDateTime(oaDate, dtNamed, in loc, out string dtOut);
        result = dtOut;
        return true;
    }

    private static string FormatGeneralNumberDigits(in DecimalDigits num, char decSep)
    {
        if (num.IsZero) return "0";
        int exp = num.Exponent - 1;
        int len = num.Digits.Length;
        // oleaut32 VarFormat("General Number") emits fixed-point within Decimal range (up to 28 digits)
        // and scientific notation for out-of-Decimal-range magnitudes like "1e300" / "1e-300".
        bool useFixed = (exp >= 0 && exp < 28) || (exp < 0 && (-exp - 1 + len) <= 28);
        if (!useFixed)
        {
            int fracDigits = Math.Max(0, Math.Min(len - 1, 14));
            return FormatScientific(num, intDigits: 1, fracDigits: fracDigits, minFracDigits: 0, hasDecimalPoint: false, expChar: 'E', expShowPlus: true, expMinDigits: 2, decSep);
        }
        var sb = new StringBuilder(32);
        if (num.Negative) sb.Append('-');
        if (num.Exponent >= len)
        {
            sb.Append(num.Digits);
            sb.Append('0', num.Exponent - len);
        }
        else if (num.Exponent > 0)
        {
            sb.Append(num.Digits, 0, num.Exponent);
            sb.Append(decSep);
            sb.Append(num.Digits, num.Exponent, len - num.Exponent);
        }
        else
        {
            sb.Append('0');
            sb.Append(decSep);
            sb.Append('0', -num.Exponent);
            sb.Append(num.Digits);
        }
        return sb.ToString();
    }

    private static int SplitFormatSections(ReadOnlySpan<char> fmt, Span<Range> sections)
    {
        int count = 0;
        int start = 0;
        bool inQuotes = false;
        for (int i = 0; i < fmt.Length; i++)
        {
            char c = fmt[i];
            if (c == '\\' && !inQuotes && i + 1 < fmt.Length)
            {
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (c == ';' && !inQuotes && count < 3)
            {
                sections[count++] = new Range(start, i);
                start = i + 1;
            }
        }
        sections[count++] = new Range(start, fmt.Length);
        return count;
    }

    private static void ClassifyFormat(ReadOnlySpan<char> fmt, ReadOnlySpan<Range> sections, out bool hasText, out bool hasNum, out bool hasDate)
    {
        hasText = false;
        hasNum = false;
        hasDate = false;
        for (int s = 0; s < sections.Length; s++)
        {
            ReadOnlySpan<char> sec = fmt[sections[s]];
            bool inQuotes = false;
            for (int i = 0; i < sec.Length; i++)
            {
                char c = sec[i];
                if (c == '\\' && !inQuotes && i + 1 < sec.Length)
                {
                    i++;
                    continue;
                }
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }
                if (inQuotes) continue;

                switch (c)
                {
                    case '@':
                    case '&':
                    case '<':
                    case '>':
                    case '!':
                        hasText = true;
                        break;
                    case '0':
                    case '#':
                    case '%':
                        hasNum = true;
                        break;
                    case 'e':
                    case 'E':
                        if (i + 1 < sec.Length && sec[i + 1] is '+' or '-')
                        {
                            hasNum = true;
                            i++;
                        }
                        break;
                    case 'y':
                    case 'Y':
                    case 'm':
                    case 'M':
                    case 'd':
                    case 'D':
                    case 'w':
                    case 'W':
                    case 'q':
                    case 'Q':
                    case 'h':
                    case 'H':
                    case 'n':
                    case 'N':
                    case 's':
                    case 'S':
                    case 'c':
                    case 'C':
                        hasDate = true;
                        break;
                    case 't':
                    case 'T':
                        if (i + 4 < sec.Length
                            && sec[i + 1] is 't' or 'T'
                            && sec[i + 2] is 't' or 'T'
                            && sec[i + 3] is 't' or 'T'
                            && sec[i + 4] is 't' or 'T')
                        {
                            hasDate = true;
                            i += 4;
                        }
                        break;
                    case '/':
                    case ':':
                        hasDate = true;
                        break;
                    case 'a':
                    case 'A':
                        if (MatchAmPmToken(sec, i, out int tokLen, out _))
                        {
                            hasDate = true;
                            i += tokLen - 1;
                        }
                        break;
                }
            }
        }
    }

    // ---- Custom text format (@, &, <, >, !) -----------------------------------------------------------------------------

    private static int FormatCustomText(
        NativeVariant* input,
        VarType vt,
        ReadOnlySpan<char> fmt,
        ReadOnlySpan<Range> sections,
        in FormatLocale loc,
        out string? result)
    {
        result = null;
        string text;
        if (vt is VarType.Null or VarType.Empty)
        {
            text = string.Empty;
        }
        else
        {
            int hr = FormatGeneralVariant(input, vt, in loc, out text);
            if (hr != OleAut.S_OK) return hr;
        }

        ReadOnlySpan<char> sec;
        if (text.Length == 0)
        {
            if (sections.Length >= 2)
            {
                sec = fmt[sections[1]];
                if (sec.IsEmpty)
                {
                    result = null;
                    return OleAut.S_OK;
                }
            }
            else if (vt is VarType.Null or VarType.Empty)
            {
                result = null;
                return OleAut.S_OK;
            }
            else
            {
                sec = fmt[sections[0]];
            }
        }
        else
        {
            sec = fmt[sections[0]];
        }

        bool toLower = false;
        bool toUpper = false;
        bool leftToRight = false;
        int placeholders = 0;
        {
            bool inQ = false;
            for (int i = 0; i < sec.Length; i++)
            {
                char c = sec[i];
                if (c == '\\' && !inQ && i + 1 < sec.Length) { i++; continue; }
                if (c == '"') { inQ = !inQ; continue; }
                if (inQ) continue;
                if (c == '<') toLower = true;
                else if (c == '>') toUpper = true;
                else if (c == '!') leftToRight = true;
                else if (c is '@' or '&') placeholders++;
            }
        }

        if (toLower && !toUpper) text = MapCaseWinNls(text, upper: false);
        else if (toUpper && !toLower) text = MapCaseWinNls(text, upper: true);

        if (placeholders == 0)
        {
            var sb = new StringBuilder(text.Length + sec.Length);
            bool hasLiteral = false;
            bool inQ = false;
            for (int i = 0; i < sec.Length; i++)
            {
                char c = sec[i];
                if (c == '\\' && !inQ && i + 1 < sec.Length) { sb.Append(sec[++i]); hasLiteral = true; continue; }
                if (c == '"') { inQ = !inQ; continue; }
                if (inQ) { sb.Append(c); hasLiteral = true; continue; }
                if (c is '<' or '>' or '!') continue;
                sb.Append(c);
                hasLiteral = true;
            }
            string outStr = hasLiteral ? sb.ToString() : text;
            result = outStr.Length == 0 && (vt is VarType.Null or VarType.Empty || (vt == VarType.Bstr && text.Length == 0)) ? null : outStr;
            return OleAut.S_OK;
        }

        var outSb = new StringBuilder(Math.Max(text.Length, sec.Length));
        if (leftToRight)
        {
            // oleaut32 '!' mode: when input <= placeholders, left-aligns and right-pads;
            // when input > placeholders, right-aligns by taking the trailing `placeholders` characters.
            int ti = text.Length > placeholders ? text.Length - placeholders : 0;
            bool inQ = false;
            for (int i = 0; i < sec.Length; i++)
            {
                char c = sec[i];
                if (c == '\\' && !inQ && i + 1 < sec.Length) { outSb.Append(sec[++i]); continue; }
                if (c == '"') { inQ = !inQ; continue; }
                if (inQ) { outSb.Append(c); continue; }
                if (c is '<' or '>' or '!') continue;
                if (c == '@') outSb.Append(ti < text.Length ? text[ti++] : ' ');
                else if (c == '&') { if (ti < text.Length) outSb.Append(text[ti++]); }
                else outSb.Append(c);
            }
        }
        else
        {
            // Default (no '!') mode: when input <= placeholders, right-aligns and left-pads;
            // when input > placeholders, fills left-to-right and appends overflow after the final placeholder.
            int ti = 0;
            int pSeen = 0;
            bool inQ = false;
            for (int i = 0; i < sec.Length; i++)
            {
                char c = sec[i];
                if (c == '\\' && !inQ && i + 1 < sec.Length) { outSb.Append(sec[++i]); continue; }
                if (c == '"') { inQ = !inQ; continue; }
                if (inQ) { outSb.Append(c); continue; }
                if (c is '<' or '>' or '!') continue;
                if (c is '@' or '&')
                {
                    int remainingPlaceholders = placeholders - pSeen;
                    int remainingChars = text.Length - ti;
                    if (text.Length > placeholders)
                    {
                        outSb.Append(text[ti++]);
                    }
                    else if (remainingChars >= remainingPlaceholders)
                    {
                        outSb.Append(text[ti++]);
                    }
                    else if (c == '@')
                    {
                        outSb.Append(' ');
                    }
                    pSeen++;
                }
                else
                {
                    outSb.Append(c);
                }
            }
            while (ti < text.Length) outSb.Append(text[ti++]);
        }
        result = outSb.ToString();
        return OleAut.S_OK;
    }

    // ---- Custom numeric format ------------------------------------------------------------------------------------------

    private static int FormatCustomNumeric(
        NativeVariant* input,
        VarType vt,
        ReadOnlySpan<char> fmt,
        ReadOnlySpan<Range> sections,
        in FormatLocale loc,
        out string? result)
    {
        result = null;
        if (vt == VarType.Null)
        {
            if (sections.Length >= 4)
            {
                result = ExtractLiteralText(fmt[sections[3]]);
            }
            return OleAut.S_OK;
        }
        if (vt == VarType.Empty)
        {
            return OleAut.S_OK;
        }
        if (vt == VarType.Bstr)
        {
            ReadOnlySpan<char> bstrSpan = BstrSpanToNul(input->Pointer);
            if (bstrSpan.IsEmpty)
            {
                return OleAut.S_OK;
            }
        }

        int numHr = TryValidateAndExtractNumber(input, loc.Profile, out DecimalDigits num);
        if (numHr != OleAut.S_OK)
        {
            if (vt == VarType.Bstr)
            {
                // oleaut32 VarFormat returns non-numeric strings unchanged (truncated to 255 chars) for numeric patterns.
                ReadOnlySpan<char> span = BstrSpan(input->Pointer);
                result = new string(span.Length > 255 ? span[..255] : span);
                return OleAut.S_OK;
            }
            return numHr;
        }

        // Select section: 0=pos, 1=neg, 2=zero, 3=null.
        ReadOnlySpan<char> sec;
        bool autoMinus = false;
        if (num.IsZero)
        {
            if (sections.Length >= 3)
            {
                sec = fmt[sections[2]];
                if (sec.IsEmpty) sec = fmt[sections[0]];
            }
            else
            {
                sec = fmt[sections[0]];
            }
        }
        else if (num.Negative)
        {
            if (sections.Length >= 2)
            {
                sec = fmt[sections[1]];
                if (sec.IsEmpty)
                {
                    sec = fmt[sections[0]];
                    autoMinus = true;
                }
            }
            else
            {
                sec = fmt[sections[0]];
                autoMinus = true;
            }
        }
        else
        {
            sec = fmt[sections[0]];
        }

        result = FormatNumericSection(num, sec, autoMinus, in loc);
        return OleAut.S_OK;
    }

    private static string ExtractLiteralText(ReadOnlySpan<char> sec)
    {
        var sb = new StringBuilder(sec.Length);
        bool inQ = false;
        for (int i = 0; i < sec.Length; i++)
        {
            char c = sec[i];
            if (c == '\\' && !inQ && i + 1 < sec.Length) { sb.Append(sec[++i]); continue; }
            if (c == '"') { inQ = !inQ; continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string FormatNumericSection(DecimalDigits num, ReadOnlySpan<char> sec, bool autoMinus, in FormatLocale loc)
    {
        // First pass: inspect placeholders, decimal point, grouping/scaling commas, percent, scientific notation.
        int dotIndex = -1;
        int expIndex = -1;
        char expChar = 'E';
        bool expShowPlus = false;
        int intPlaceholders = 0;
        int fracPlaceholders = 0;
        int minFracDigits = 0;
        int expMinDigits = 0;
        int percentCount = 0;
        bool hasGrouping = false;
        int scalingCommas = 0;
        bool anyDigitPlaceholder = false;
        int firstIntPlaceholderPos = -1;
        int lastIntPlaceholderPos = -1;
        int firstIntZeroIndex = -1; // 0-based index among integer placeholders of leftmost '0'

        bool inQ = false;
        for (int i = 0; i < sec.Length; i++)
        {
            char c = sec[i];
            if (c == '\\' && !inQ && i + 1 < sec.Length) { i++; continue; }
            if (c == '"') { inQ = !inQ; continue; }
            if (inQ) continue;

            if (expIndex >= 0)
            {
                if (c is '0' or '#') expMinDigits += (c == '0' ? 1 : 0);
                continue;
            }

            if (c is 'e' or 'E' && i + 1 < sec.Length && sec[i + 1] is '+' or '-')
            {
                expIndex = i;
                expChar = c;
                expShowPlus = sec[i + 1] == '+';
                i++;
                continue;
            }
            if (c == '.' && dotIndex < 0)
            {
                dotIndex = i;
                continue;
            }
            if (c is '0' or '#')
            {
                anyDigitPlaceholder = true;
                if (dotIndex < 0)
                {
                    if (firstIntPlaceholderPos < 0) firstIntPlaceholderPos = i;
                    if (c == '0' && firstIntZeroIndex < 0) firstIntZeroIndex = intPlaceholders;
                    intPlaceholders++;
                    lastIntPlaceholderPos = i;
                }
                else
                {
                    fracPlaceholders++;
                    if (c == '0') minFracDigits = fracPlaceholders;
                }
                continue;
            }
            if (c == '%')
            {
                percentCount++;
                continue;
            }
        }

        // Pure literal section (e.g. 'pos;neg;zero;nil'): no digit placeholders -> emit literals directly.
        if (!anyDigitPlaceholder)
        {
            return ExtractLiteralText(sec);
        }

        // Identify grouping commas (between first and last integer placeholder) and scaling commas
        // (any unquoted comma after lastIntPlaceholderPos up to '.' / 'E' / end, matching oleaut32).
        int endIntScan = dotIndex >= 0 ? dotIndex : (expIndex >= 0 ? expIndex : sec.Length);
        if (lastIntPlaceholderPos >= 0)
        {
            inQ = false;
            for (int i = firstIntPlaceholderPos + 1; i < endIntScan; i++)
            {
                char c = sec[i];
                if (c == '\\' && !inQ && i + 1 < endIntScan) { i++; continue; }
                if (c == '"') { inQ = !inQ; continue; }
                if (inQ) continue;
                if (c == ',')
                {
                    if (i < lastIntPlaceholderPos) hasGrouping = true;
                    else if (i > lastIntPlaceholderPos) scalingCommas++;
                }
            }
        }

        // Apply % (*100) and scaling commas (/1000).
        int scaleDelta = (percentCount * 2) - (scalingCommas * 3);
        if (scaleDelta != 0)
        {
            num = num.Scale10(scaleDelta);
        }

        if (expIndex >= 0)
        {
            return FormatCustomScientific(num, sec, autoMinus, intPlaceholders, fracPlaceholders, minFracDigits, dotIndex >= 0, expIndex, expChar, expShowPlus, expMinDigits, in loc);
        }

        RoundFixed(in num, fracPlaceholders, out bool isNeg, out string intPart, out string fracPart);
        bool emitMinus = autoMinus && isNeg;

        // Required minimum integer digits = from leftmost '0' through the rightmost integer placeholder
        // (e.g. "0##" -> 3, "#0#" -> 2, "###" -> 0).
        int intMinZeros = firstIntZeroIndex >= 0 ? (intPlaceholders - firstIntZeroIndex) : 0;
        string effInt = (intPart == "0" && intMinZeros == 0) ? string.Empty : intPart;

        int effFracLen = fracPart.Length;
        while (effFracLen > minFracDigits && fracPart[effFracLen - 1] == '0') effFracLen--;
        string effFrac = fracPart[..effFracLen];

        string paddedInt = effInt.Length < intMinZeros
            ? new string('0', intMinZeros - effInt.Length) + effInt
            : effInt;

        var sb = new StringBuilder(sec.Length + paddedInt.Length + effFrac.Length + 8);
        if (emitMinus) sb.Append('-');

        // Emit integer part aligned right-to-left across integer placeholders (preserving interleaved literals like "00-00"
        // and prepending overflow digits at the first placeholder; for fraction-only patterns like ".00" with 0 integer
        // placeholders, emit paddedInt immediately before dotIndex).
        int intSkip = intPlaceholders - paddedInt.Length; // >0 means leading '#' placeholders stay empty; <0 means overflow
        int pIdx = 0;
        int dPos = 0;
        int fi = 0;
        inQ = false;
        for (int i = 0; i < sec.Length; i++)
        {
            char c = sec[i];
            if (c == '\\' && !inQ && i + 1 < sec.Length)
            {
                sb.Append(sec[++i]);
                continue;
            }
            if (c == '"')
            {
                inQ = !inQ;
                continue;
            }
            if (inQ)
            {
                sb.Append(c);
                continue;
            }
            if (dotIndex < 0 || i < dotIndex)
            {
                if (c is '0' or '#')
                {
                    if (intSkip < 0 && pIdx == 0)
                    {
                        int overflowTake = (-intSkip) + 1;
                        for (int t = 0; t < overflowTake; t++)
                        {
                            AppendDigitWithGrouping(sb, paddedInt, dPos++, hasGrouping, loc.Profile.GroupSep);
                        }
                    }
                    else if (pIdx >= intSkip && dPos < paddedInt.Length)
                    {
                        AppendDigitWithGrouping(sb, paddedInt, dPos++, hasGrouping, loc.Profile.GroupSep);
                    }
                    pIdx++;
                }
                else if (c == ',' && firstIntPlaceholderPos >= 0 && i > firstIntPlaceholderPos)
                {
                    // Grouping or scaling comma after first integer placeholder: consumed, not emitted literally.
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (i == dotIndex)
            {
                if (intPlaceholders == 0 && paddedInt.Length > 0)
                {
                    sb.Append(hasGrouping && paddedInt.Length > 3 ? ApplyGrouping(paddedInt, loc.Profile.GroupSep) : paddedInt);
                }
                // oleaut32 VarFormat unconditionally emits the locale decimal separator when the format contains '.'
                // (evidence/r-expr-1b/fmt-numeric-patterns #491: Format(1.5, '0.') -> "2.", calibrated against oleaut32.dll).
                sb.Append(loc.Profile.DecimalSep);
            }
            else
            {
                if (c is '0' or '#')
                {
                    if (fi < effFrac.Length)
                    {
                        sb.Append(effFrac[fi++]);
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
        }
        return sb.ToString();
    }

    private static string FormatCustomScientific(
        DecimalDigits num,
        ReadOnlySpan<char> sec,
        bool autoMinus,
        int intPlaceholders,
        int fracPlaceholders,
        int minFracDigits,
        bool hasDecimalPoint,
        int expIndex,
        char expChar,
        bool expShowPlus,
        int expMinDigits,
        in FormatLocale loc)
    {
        string core = FormatScientific(num, Math.Max(1, intPlaceholders), fracPlaceholders, minFracDigits, hasDecimalPoint, expChar, expShowPlus, Math.Max(1, expMinDigits), loc.Profile.DecimalSep);
        bool hasMinus = core.StartsWith('-');
        if (hasMinus)
        {
            core = core[1..];
        }
        // Preserve any prefix/suffix literals around the numeric/exponent span, hoisting '-' before prefix when autoMinus.
        int firstToken = -1, lastToken = -1;
        bool inQ = false;
        for (int i = 0; i < sec.Length; i++)
        {
            char c = sec[i];
            if (c == '\\' && !inQ && i + 1 < sec.Length) { i++; continue; }
            if (c == '"') { inQ = !inQ; continue; }
            if (inQ) continue;
            if (c is '0' or '#' or '.' or ',' || i == expIndex || i == expIndex + 1)
            {
                if (firstToken < 0) firstToken = i;
                lastToken = i;
            }
        }
        string sign = (autoMinus && hasMinus) ? "-" : string.Empty;
        string prefix = firstToken > 0 ? ExtractLiteralText(sec[..firstToken]) : string.Empty;
        string suffix = lastToken >= 0 && lastToken + 1 < sec.Length ? ExtractLiteralText(sec[(lastToken + 1)..]) : string.Empty;
        return string.Concat(sign, prefix, core, suffix);
    }

    private static string FormatScientific(
        in DecimalDigits num,
        int intDigits,
        int fracDigits,
        int minFracDigits,
        bool hasDecimalPoint,
        char expChar,
        bool expShowPlus,
        int expMinDigits,
        char decSep)
    {
        if (num.IsZero)
        {
            string zInt = new('0', intDigits);
            string zFrac = minFracDigits > 0
                ? decSep + new string('0', minFracDigits)
                : (hasDecimalPoint ? decSep.ToString() : string.Empty);
            string zSign = expShowPlus ? "+" : string.Empty;
            string zExp = new('0', expMinDigits);
            return string.Concat(zInt, zFrac, expChar, zSign, zExp);
        }

        int totalSig = intDigits + fracDigits;
        int adjExp = num.Exponent - intDigits;

        // Round num.Digits to totalSig digits (half away from zero).
        char[] buf = new char[totalSig + 1];
        buf[0] = '0';
        for (int i = 0; i < totalSig; i++)
        {
            buf[1 + i] = i < num.Digits.Length ? num.Digits[i] : '0';
        }
        if (totalSig < num.Digits.Length && num.Digits[totalSig] >= '5')
        {
            int idx = totalSig;
            while (idx >= 0)
            {
                if (buf[idx] < '9') { buf[idx]++; break; }
                buf[idx] = '0';
                idx--;
            }
        }
        int start = 1;
        if (buf[0] != '0')
        {
            start = 0;
            adjExp++;
        }

        int effFrac = fracDigits;
        while (effFrac > minFracDigits && buf[start + intDigits + effFrac - 1] == '0')
        {
            effFrac--;
        }

        var sb = new StringBuilder(totalSig + 12);
        if (num.Negative) sb.Append('-');
        sb.Append(buf, start, intDigits);
        if (effFrac > 0)
        {
            sb.Append(decSep);
            sb.Append(buf, start + intDigits, effFrac);
        }
        else if (hasDecimalPoint)
        {
            sb.Append(decSep);
        }
        sb.Append(expChar);
        if (adjExp < 0) sb.Append('-');
        else if (expShowPlus) sb.Append('+');
        string absExp = Math.Abs(adjExp).ToString(CultureInfo.InvariantCulture);
        if (absExp.Length < expMinDigits) sb.Append('0', expMinDigits - absExp.Length);
        sb.Append(absExp);
        return sb.ToString();
    }

    // ---- Custom date/time format ----------------------------------------------------------------------------------------

    private enum AmPmKind : byte
    {
        None,
        UpperFull,  // AM/PM
        LowerFull,  // am/pm
        UpperShort, // A/P
        LowerShort, // a/p
        Locale,     // AMPM / ampm
    }

    private static bool MatchAmPmToken(ReadOnlySpan<char> sec, int i, out int length, out AmPmKind kind)
    {
        length = 0;
        kind = AmPmKind.None;
        ReadOnlySpan<char> rem = sec[i..];
        if (rem.Length >= 5 && rem[..5].Equals("AM/PM", StringComparison.Ordinal))
        {
            length = 5; kind = AmPmKind.UpperFull; return true;
        }
        if (rem.Length >= 5 && rem[..5].Equals("am/pm", StringComparison.Ordinal))
        {
            length = 5; kind = AmPmKind.LowerFull; return true;
        }
        if (rem.Length >= 5 && rem[..5].Equals("AM/PM", StringComparison.OrdinalIgnoreCase))
        {
            length = 5; kind = char.IsUpper(rem[0]) ? AmPmKind.UpperFull : AmPmKind.LowerFull; return true;
        }
        if (rem.Length >= 4 && rem[..4].Equals("AMPM", StringComparison.OrdinalIgnoreCase))
        {
            length = 4; kind = AmPmKind.Locale; return true;
        }
        if (rem.Length >= 3 && rem[..3].Equals("A/P", StringComparison.Ordinal))
        {
            length = 3; kind = AmPmKind.UpperShort; return true;
        }
        if (rem.Length >= 3 && rem[..3].Equals("a/p", StringComparison.Ordinal))
        {
            length = 3; kind = AmPmKind.LowerShort; return true;
        }
        if (rem.Length >= 3 && rem[..3].Equals("A/P", StringComparison.OrdinalIgnoreCase))
        {
            length = 3; kind = char.IsUpper(rem[0]) ? AmPmKind.UpperShort : AmPmKind.LowerShort; return true;
        }
        return false;
    }

    private static int FormatCustomDate(
        NativeVariant* input,
        VarType vt,
        ReadOnlySpan<char> fmt,
        ReadOnlySpan<Range> sections,
        int firstDay,
        int firstWeek,
        in FormatLocale loc,
        out string? result)
    {
        result = null;
        if (vt == VarType.Null)
        {
            return OleAut.S_OK;
        }

        double oaDate;
        int dHr = TryConvertVariantToDateForFormat(input, loc.Profile, out oaDate);
        if (dHr != OleAut.S_OK)
        {
            // If input is a numeric BSTR (e.g. "45356"), try numeric -> OA Date; else return non-date string unchanged.
            if (vt == VarType.Bstr)
            {
                ReadOnlySpan<char> span = BstrSpanToNul(input->Pointer);
                if (span.IsEmpty)
                {
                    return OleAut.S_OK;
                }
                if (TryParseStringToDecimalDigits(span, loc.Profile, out _) == OleAut.S_OK)
                {
                    NativeVariant r8 = default;
                    r8.Vt = (ushort)VarType.R8;
                    if (ConvertFromBstr(input->Pointer, loc.Profile.Lcid, VarType.R8, &r8) == OleAut.S_OK
                        && double.IsFinite(r8.Double)
                        && r8.Double > MinOaDateExclusive && r8.Double < MaxOaDateExclusive)
                    {
                        oaDate = r8.Double;
                        dHr = OleAut.S_OK;
                    }
                }
                if (dHr != OleAut.S_OK)
                {
                    ReadOnlySpan<char> rawSpan = BstrSpan(input->Pointer);
                    result = new string(rawSpan.Length > 255 ? rawSpan[..255] : rawSpan);
                    return OleAut.S_OK;
                }
            }
            else
            {
                return dHr;
            }
        }

        OleUDate ud;
        int uHr = VarUdateFromDateCore(oaDate, 0, &ud);
        if (uHr != OleAut.S_OK)
        {
            return uHr;
        }

        ReadOnlySpan<char> sec = fmt[sections[0]];
        result = FormatCustomDateSection(ud, sec, firstDay, firstWeek, in loc);
        return OleAut.S_OK;
    }

    private static string FormatCustomDateSection(in OleUDate ud, ReadOnlySpan<char> sec, int firstDay, int firstWeek, in FormatLocale loc)
    {
        // Pre-scan for any AM/PM token to determine 12-hour vs 24-hour clock.
        bool use12Hour = false;
        {
            bool inQ = false;
            for (int i = 0; i < sec.Length; i++)
            {
                char c = sec[i];
                if (c == '\\' && !inQ && i + 1 < sec.Length) { i++; continue; }
                if (c == '"') { inQ = !inQ; continue; }
                if (inQ) continue;
                if (c is 'a' or 'A' && MatchAmPmToken(sec, i, out int len, out _))
                {
                    use12Hour = true;
                    i += len - 1;
                }
            }
        }

        OleSystemTime st = ud.St;
        var sb = new StringBuilder(sec.Length + 16);
        bool prevWasHour = false;
        bool inQuotes = false;
        int idx = 0;
        while (idx < sec.Length)
        {
            char c = sec[idx];
            if (c == '\\' && !inQuotes && idx + 1 < sec.Length)
            {
                sb.Append(sec[idx + 1]);
                idx += 2;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                idx++;
                continue;
            }
            if (inQuotes)
            {
                sb.Append(c);
                idx++;
                continue;
            }

            if (c is 'a' or 'A' && MatchAmPmToken(sec, idx, out int amLen, out AmPmKind amKind))
            {
                bool isAm = st.Hour < 12;
                sb.Append(amKind switch
                {
                    AmPmKind.UpperFull => isAm ? "AM" : "PM",
                    AmPmKind.LowerFull => isAm ? "am" : "pm",
                    AmPmKind.UpperShort => isAm ? "A" : "P",
                    AmPmKind.LowerShort => isAm ? "a" : "p",
                    AmPmKind.Locale => isAm ? loc.Profile.AmDesignator : loc.Profile.PmDesignator,
                    _ => string.Empty,
                });
                idx += amLen;
                prevWasHour = false;
                continue;
            }

            char lower = char.ToLowerInvariant(c);
            int maxRun = lower switch
            {
                'c' or 'q' or '/' or ':' => 1,
                'h' or 'n' or 's' or 'w' => 2,
                'y' or 'm' => 4,
                't' => 5,
                'd' => 6,
                _ => int.MaxValue,
            };
            int runStart = idx;
            while (idx < sec.Length && (idx - runStart) < maxRun && char.ToLowerInvariant(sec[idx]) == lower) idx++;
            int w = idx - runStart;
            if (lower == 'y' && w == 3)
            {
                // oleaut32 parses "yyy" as "yy" + "y" (2-digit year followed by day-of-year).
                w = 2;
                idx = runStart + 2;
            }

            switch (lower)
            {
                case 'c':
                    for (int k = 0; k < w; k++) sb.Append(FormatGeneralDate(st, in loc));
                    prevWasHour = false;
                    break;
                case 'd':
                    if (w == 1) sb.Append(st.Day.ToString(CultureInfo.InvariantCulture));
                    else if (w == 2) sb.Append(st.Day.ToString("D2", CultureInfo.InvariantCulture));
                    else if (w == 3) sb.Append(loc.AbbrevWeekdays[st.DayOfWeek]);
                    else if (w == 4) sb.Append(loc.FullWeekdays[st.DayOfWeek]);
                    else if (w == 5) sb.Append(FormatWinDatePattern(st, loc.Profile.ShortDatePattern, in loc));
                    else sb.Append(FormatWinDatePattern(st, loc.LongDatePattern, in loc));
                    prevWasHour = false;
                    break;
                case 'w':
                    if (w == 1)
                    {
                        int effFirst = firstDay == 0
                            ? (loc.Profile.FirstDayOfWeekWin == 6 ? 1 : loc.Profile.FirstDayOfWeekWin + 2)
                            : firstDay;
                        int wd = (((st.DayOfWeek + 1) - effFirst + 7) % 7) + 1;
                        sb.Append(wd.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        int weekNum = ComputeWeekOfYear(ud, firstDay, firstWeek, in loc);
                        sb.Append(weekNum.ToString(CultureInfo.InvariantCulture));
                    }
                    prevWasHour = false;
                    break;
                case 'm':
                    {
                        // oleaut32 VarFormat treats m/mm as minute only when immediately preceded by h/hh (not when followed by s/ss;
                        // evidence/r-expr-1b/fmt-date-patterns #267: Format(#2024-03-05 14:07:09#, 'mm:ss') -> "03:09").
                        bool isMinute = prevWasHour;
                        if (isMinute && w <= 2)
                        {
                            sb.Append(w == 2 ? st.Minute.ToString("D2", CultureInfo.InvariantCulture) : st.Minute.ToString(CultureInfo.InvariantCulture));
                        }
                        else if (w == 1) sb.Append(st.Month.ToString(CultureInfo.InvariantCulture));
                        else if (w == 2) sb.Append(st.Month.ToString("D2", CultureInfo.InvariantCulture));
                        else if (w == 3) sb.Append(loc.AbbrevMonths[st.Month - 1]);
                        else sb.Append(loc.FullMonths[st.Month - 1]);
                        prevWasHour = false;
                        break;
                    }
                case 'q':
                    sb.Append((((st.Month - 1) / 3) + 1).ToString(CultureInfo.InvariantCulture));
                    prevWasHour = false;
                    break;
                case 'y':
                    if (w == 1) sb.Append(ud.DayOfYear.ToString(CultureInfo.InvariantCulture));
                    else if (w == 2) sb.Append((st.Year % 100).ToString("D2", CultureInfo.InvariantCulture));
                    else sb.Append(st.Year.ToString("D4", CultureInfo.InvariantCulture));
                    prevWasHour = false;
                    break;
                case 'h':
                    {
                        int h = st.Hour;
                        if (use12Hour)
                        {
                            h %= 12;
                            if (h == 0) h = 12;
                        }
                        sb.Append(w >= 2 ? h.ToString("D2", CultureInfo.InvariantCulture) : h.ToString(CultureInfo.InvariantCulture));
                        prevWasHour = true;
                        break;
                    }
                case 'n':
                    sb.Append(w >= 2 ? st.Minute.ToString("D2", CultureInfo.InvariantCulture) : st.Minute.ToString(CultureInfo.InvariantCulture));
                    prevWasHour = false;
                    break;
                case 's':
                    sb.Append(w >= 2 ? st.Second.ToString("D2", CultureInfo.InvariantCulture) : st.Second.ToString(CultureInfo.InvariantCulture));
                    prevWasHour = false;
                    break;
                case 't':
                    if (w >= 5) sb.Append(FormatWinDatePattern(st, loc.Profile.LongTimePattern, in loc));
                    else sb.Append(sec.Slice(runStart, w));
                    prevWasHour = false;
                    break;
                case '/':
                    sb.Append(loc.DateSep, w);
                    break;
                case ':':
                    sb.Append(loc.TimeSep, w);
                    break;
                default:
                    sb.Append(sec.Slice(runStart, w));
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>VBA / oleaut32 week-of-year calculation matching <c>DatePart('ww', ...)</c> and <c>VarFormat(..., "ww")</c>.</summary>
    private static int ComputeWeekOfYear(in OleUDate ud, int firstDay, int firstWeek, in FormatLocale loc)
    {
        int effFdow = firstDay == 0
            ? (loc.Profile.FirstDayOfWeekWin == 6 ? 1 : loc.Profile.FirstDayOfWeekWin + 2)
            : firstDay;
        int effFwoy = firstWeek == 0
            ? loc.Profile.FirstWeekOfYearWin switch { 1 => 3, 2 => 2, _ => 1 }
            : firstWeek;

        int year = ud.St.Year;
        int dayOfYear = ud.DayOfYear;
        int jan1Dow = (int)new DateOnly(year, 1, 1).DayOfWeek + 1; // 1=Sun..7=Sat

        int week = WeekNumberInYear(dayOfYear, jan1Dow, effFdow, effFwoy);
        if (week == 0)
        {
            // Belongs to last week of previous year.
            int prevYear = year - 1;
            int prevDays = DateTime.IsLeapYear(prevYear) ? 366 : 365;
            int prevJan1Dow = (int)new DateOnly(prevYear, 1, 1).DayOfWeek + 1;
            return WeekNumberInYear(prevDays, prevJan1Dow, effFdow, effFwoy);
        }
        if (effFwoy == 2 && week == 53)
        {
            // Check whether Dec 29..31 belongs to week 1 of next year (ISO-style first 4 days).
            // Compute Jan 1 of year+1 modularly so year == 9999 never overflows DateOnly.
            int yearDays = DateTime.IsLeapYear(year) ? 366 : 365;
            int nextJan1Dow = ((jan1Dow - 1 + yearDays) % 7) + 1;
            int nextOffset = (nextJan1Dow - effFdow + 7) % 7;
            int daysInNextFirstWeek = 7 - nextOffset;
            if (daysInNextFirstWeek >= 4)
            {
                int daysRemainingAfterToday = yearDays - dayOfYear;
                int todayOffset = ((ud.St.DayOfWeek + 1) - effFdow + 7) % 7;
                if (todayOffset + daysRemainingAfterToday < 3)
                {
                    return 1;
                }
            }
        }
        return week;
    }

    private static int WeekNumberInYear(int dayOfYear, int jan1Dow, int effFdow, int effFwoy)
    {
        int jan1Offset = (jan1Dow - effFdow + 7) % 7; // 0..6 days into week before Jan 1
        int firstWeekDays = 7 - jan1Offset;
        int minDaysInWeek1 = effFwoy switch
        {
            2 => 4, // vbFirstFourDays
            3 => 7, // vbFirstFullWeek
            _ => 1, // vbFirstJan1
        };
        if (firstWeekDays >= minDaysInWeek1)
        {
            return ((dayOfYear - 1 + jan1Offset) / 7) + 1;
        }
        // Jan 1's partial week belongs to previous year (week 0); week 1 starts at dayOfYear = firstWeekDays + 1.
        if (dayOfYear <= firstWeekDays)
        {
            return 0;
        }
        return ((dayOfYear - 1 - firstWeekDays) / 7) + 1;
    }

    private static string MapCaseWinNls(string text, bool upper)
    {
        if (text.Length == 0) return text;
        return string.Create(text.Length, (text, upper), static (dest, state) =>
        {
            string s = state.text;
            bool up = state.upper;
            Span<char> pair = stackalloc char[2];
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    var rune = new Rune(c, s[i + 1]);
                    Rune mapped = up ? Rune.ToUpperInvariant(rune) : Rune.ToLowerInvariant(rune);
                    if (mapped.EncodeToUtf16(pair) == 2)
                    {
                        dest[i] = pair[0];
                        dest[i + 1] = pair[1];
                    }
                    else
                    {
                        dest[i] = c;
                        dest[i + 1] = s[i + 1];
                    }
                    i++;
                    continue;
                }
                dest[i] = char.IsSurrogate(c) ? c : MapWinCaseBmp(c, up);
            }
        });
    }

    private static void AppendDigitWithGrouping(StringBuilder sb, string digits, int index, bool hasGrouping, char groupSep)
    {
        sb.Append(digits[index]);
        if (hasGrouping)
        {
            int remainingAfter = digits.Length - 1 - index;
            if (remainingAfter > 0 && (remainingAfter % 3) == 0)
            {
                sb.Append(groupSep);
            }
        }
    }
}
