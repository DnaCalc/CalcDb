using System.Globalization;
using CalcDb.Foundation;
using System.Runtime.InteropServices;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Scalar;

/// <summary>
/// OLE Automation formatting, date decomposition/parsing, and locale string conversion helpers backed directly by
/// <see cref="OleAut"/> (oleaut32.dll + kernel32.dll; docs/work/oleaut32-usage.md).
/// Covers R-EXPR-1 Part C / EXPR-LOCALE: <c>Format</c>/<c>Format$</c>, <c>FormatNumber</c>/<c>FormatCurrency</c>/
/// <c>FormatPercent</c>/<c>FormatDateTime</c>, <c>WeekdayName</c>/<c>MonthName</c>, <c>VarUdateFromDate</c>/
/// <c>VarDateFromUdate</c>/<c>VarDateFromStr</c>, and <c>StrConv</c>.
/// </summary>
public static unsafe class ScalarFormat
{
    private const uint LocaleIDefaultAnsiCodePage = 0x00001004;
    private const uint LocaleIFirstDayOfWeek = 0x0000100C;
    private const uint LocaleIFirstWeekOfYear = 0x0000100D;
    private const uint LcidInstalled = 0x00000001;
    private const uint LcMapLowercase = 0x00000100;
    private const uint LcMapUppercase = 0x00000200;

    public const uint VarTimeValueOnly = 0x00000001;
    public const uint VarDateValueOnly = 0x00000002;

    /// <summary>Whether an HRESULT returned by <see cref="TryDateToUDate"/>/<see cref="TryUDateToDate"/> is DISP_E_OVERFLOW.</summary>
    public static bool IsOverflowHResult(int hr) => hr == OleAut.DISP_E_OVERFLOW;

    /// <summary>Map an oleaut32 VarFormat* HRESULT to a <see cref="ScalarOutcome"/> BSTR or ACE failure.</summary>
    private static ScalarOutcome MapFormatResult(in ScalarDescriptor d, int hr, nint bstr)
    {
        if (hr == OleAut.S_OK)
        {
            return ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = bstr,
            });
        }
        if (bstr != 0)
        {
            OleAut.SysFreeString(bstr);
        }
        return MapHResult(d, hr);
    }

    private static ScalarOutcome Fail(in ScalarDescriptor d, int number) =>
        ScalarOutcome.Fail(ScalarFailure.Ace(number, d.Site, d.Operation));

    private static ScalarOutcome Open(in ScalarDescriptor d, NotModelledCase @case) =>
        ScalarOutcome.Fail(ScalarFailure.Open(@case, d.Site, d.Operation));

    private static ScalarOutcome MapHResult(in ScalarDescriptor d, int hr) => hr switch
    {
        OleAut.NotAvailableOnPlatform => Open(d, NotModelledCase.UnmappedAutomationFailure),
        OleAut.DISP_E_OVERFLOW => Fail(d, AceError.Overflow),
        OleAut.DISP_E_TYPEMISMATCH => Fail(d, AceError.TypeMismatch),
        OleAut.DISP_E_DIVBYZERO => Fail(d, AceError.DivisionByZero),
        OleAut.E_INVALIDARG => Fail(d, AceError.InvalidProcedureCall),
        _ => Open(d, NotModelledCase.UnmappedAutomationFailure),
    };

    private static uint ResolveEffectiveLcid(uint lcid)
    {
        if (lcid != 0)
        {
            return lcid;
        }
        uint user = OleAut.GetUserDefaultLCID();
        return user != 0 ? user : 0x0409u;
    }

    private static ScalarOutcome? GuardFormatLcid(in ScalarDescriptor d, uint lcid)
    {
        if (lcid == 0)
        {
            return null;
        }
        uint activeLcid = OleAut.GetUserDefaultLCID();
        if (lcid != activeLcid)
        {
            return Open(d, NotModelledCase.FormatLocale);
        }
        return null;
    }

    private static bool TryResolveStandInFormatLcid(in ScalarDescriptor d, uint lcid, out uint effectiveLcid, out ScalarOutcome refusal)
    {
        effectiveLcid = lcid == 0 ? 0x0409u : lcid;
        if (!StandIns.TryGetLocaleProfile(effectiveLcid, out _))
        {
            refusal = Open(d, NotModelledCase.FormatLocale);
            return false;
        }
        refusal = default;
        return true;
    }

    /// <summary>
    /// <c>Format</c> / <c>Format$</c> via oleaut32 <c>VarFormat</c> (r-expr-1b/fmt-date-arguments, fmt-date-patterns,
    /// fmt-named-and-text-formats, fmt-numeric-patterns; r-expr-locale; r-q47-bigint-expr-edges/locale-*, meta-*).
    /// </summary>
    public static ScalarOutcome Format(in ScalarDescriptor d, in NativeVariant input, string? format, int firstDay, int firstWeek, uint lcid = 0)
    {
        NativeVariant copy = input;
        if (OleAut.Binding != OleAutBinding.Platform)
        {
            if (!TryResolveStandInFormatLcid(d, lcid, out uint effLcid, out ScalarOutcome refusal))
            {
                return refusal;
            }
            nint sbstr = 0;
            if (format is null)
            {
                int shr = StandIns.VarFormatCore(&copy, null, firstDay, firstWeek, 0, effLcid, &sbstr);
                return MapFormatResult(d, shr, sbstr);
            }
            fixed (char* fmtPtr = format)
            {
                int shr = StandIns.VarFormatCore(&copy, fmtPtr, firstDay, firstWeek, 0, effLcid, &sbstr);
                return MapFormatResult(d, shr, sbstr);
            }
        }
        if (GuardFormatLcid(d, lcid) is { } refused)
        {
            return refused;
        }
        if (format is null)
        {
            int hr = OleAut.VarFormat(&copy, null, firstDay, firstWeek, 0, out nint bstr);
            return MapFormatResult(d, hr, bstr);
        }
        fixed (char* fmtPtr = format)
        {
            int hr = OleAut.VarFormat(&copy, fmtPtr, firstDay, firstWeek, 0, out nint bstr);
            return MapFormatResult(d, hr, bstr);
        }
    }

    /// <summary><c>FormatNumber</c> via oleaut32 <c>VarFormatNumber</c> (r-expr-1b/sandbox-vba-library, r-q47-bigint-expr-edges/fmt-formatnumber-tristate-edges-accdb).</summary>
    public static ScalarOutcome FormatNumber(in ScalarDescriptor d, in NativeVariant input, int numDig, int incLead, int useParens, int group, uint lcid = 0)
    {
        NativeVariant copy = input;
        if (OleAut.Binding != OleAutBinding.Platform)
        {
            if (!TryResolveStandInFormatLcid(d, lcid, out uint effLcid, out ScalarOutcome refusal))
            {
                return refusal;
            }
            nint sbstr = 0;
            int shr = StandIns.VarFormatNumberCore(&copy, numDig, incLead, useParens, group, 0, effLcid, &sbstr);
            return MapFormatResult(d, shr, sbstr);
        }
        if (GuardFormatLcid(d, lcid) is { } refused)
        {
            return refused;
        }
        int hr = OleAut.VarFormatNumber(&copy, numDig, incLead, useParens, group, 0, out nint bstr);
        return MapFormatResult(d, hr, bstr);
    }

    /// <summary><c>FormatCurrency</c> via oleaut32 <c>VarFormatCurrency</c> (r-expr-1b/sandbox-vba-library, r-q47-bigint-expr-edges/fmt-formatnumber-tristate-edges-accdb).</summary>
    public static ScalarOutcome FormatCurrency(in ScalarDescriptor d, in NativeVariant input, int numDig, int incLead, int useParens, int group, uint lcid = 0)
    {
        NativeVariant copy = input;
        if (OleAut.Binding != OleAutBinding.Platform)
        {
            if (!TryResolveStandInFormatLcid(d, lcid, out uint effLcid, out ScalarOutcome refusal))
            {
                return refusal;
            }
            nint sbstr = 0;
            int shr = StandIns.VarFormatCurrencyCore(&copy, numDig, incLead, useParens, group, 0, effLcid, &sbstr);
            return MapFormatResult(d, shr, sbstr);
        }
        if (GuardFormatLcid(d, lcid) is { } refused)
        {
            return refused;
        }
        int hr = OleAut.VarFormatCurrency(&copy, numDig, incLead, useParens, group, 0, out nint bstr);
        return MapFormatResult(d, hr, bstr);
    }

    /// <summary><c>FormatPercent</c> via oleaut32 <c>VarFormatPercent</c> (r-expr-1b/sandbox-vba-library, r-q47-bigint-expr-edges/fmt-formatnumber-tristate-edges-accdb).</summary>
    public static ScalarOutcome FormatPercent(in ScalarDescriptor d, in NativeVariant input, int numDig, int incLead, int useParens, int group, uint lcid = 0)
    {
        NativeVariant copy = input;
        if (OleAut.Binding != OleAutBinding.Platform)
        {
            if (!TryResolveStandInFormatLcid(d, lcid, out uint effLcid, out ScalarOutcome refusal))
            {
                return refusal;
            }
            nint sbstr = 0;
            int shr = StandIns.VarFormatPercentCore(&copy, numDig, incLead, useParens, group, 0, effLcid, &sbstr);
            return MapFormatResult(d, shr, sbstr);
        }
        if (GuardFormatLcid(d, lcid) is { } refused)
        {
            return refused;
        }
        int hr = OleAut.VarFormatPercent(&copy, numDig, incLead, useParens, group, 0, out nint bstr);
        return MapFormatResult(d, hr, bstr);
    }

    /// <summary><c>FormatDateTime</c> via oleaut32 <c>VarFormatDateTime</c> (r-expr-1b/sandbox-vba-library).</summary>
    public static ScalarOutcome FormatDateTime(in ScalarDescriptor d, in NativeVariant input, int namedFormat, uint lcid = 0)
    {
        NativeVariant copy = input;
        if (OleAut.Binding != OleAutBinding.Platform)
        {
            if (!TryResolveStandInFormatLcid(d, lcid, out uint effLcid, out ScalarOutcome refusal))
            {
                return refusal;
            }
            nint sbstr = 0;
            int shr = StandIns.VarFormatDateTimeCore(&copy, namedFormat, 0, effLcid, &sbstr);
            return MapFormatResult(d, shr, sbstr);
        }
        if (GuardFormatLcid(d, lcid) is { } refused)
        {
            return refused;
        }
        int hr = OleAut.VarFormatDateTime(&copy, namedFormat, 0, out nint bstr);
        return MapFormatResult(d, hr, bstr);
    }

    /// <summary><c>WeekdayName</c> via oleaut32 <c>VarWeekdayName</c> (r-expr-1b/date-names, r-q47-bigint-expr-edges/meta-*).</summary>
    public static ScalarOutcome WeekdayName(in ScalarDescriptor d, int weekday, bool abbrev, int firstDay, uint lcid = 0)
    {
        if (OleAut.Binding != OleAutBinding.Platform)
        {
            if (!TryResolveStandInFormatLcid(d, lcid, out uint effLcid, out ScalarOutcome refusal))
            {
                return refusal;
            }
            nint sbstr = 0;
            int shr = StandIns.VarWeekdayNameCore(weekday, abbrev ? 1 : 0, firstDay, 0, effLcid, &sbstr);
            return MapFormatResult(d, shr, sbstr);
        }
        if (GuardFormatLcid(d, lcid) is { } refused)
        {
            return refused;
        }
        int hr = OleAut.VarWeekdayName(weekday, abbrev ? 1 : 0, firstDay, 0, out nint bstr);
        return MapFormatResult(d, hr, bstr);
    }

    /// <summary><c>MonthName</c> via oleaut32 <c>VarMonthName</c> (r-expr-1b/date-names).</summary>
    public static ScalarOutcome MonthName(in ScalarDescriptor d, int month, bool abbrev, uint lcid = 0)
    {
        if (OleAut.Binding != OleAutBinding.Platform)
        {
            if (!TryResolveStandInFormatLcid(d, lcid, out uint effLcid, out ScalarOutcome refusal))
            {
                return refusal;
            }
            nint sbstr = 0;
            int shr = StandIns.VarMonthNameCore(month, abbrev ? 1 : 0, 0, effLcid, &sbstr);
            return MapFormatResult(d, shr, sbstr);
        }
        if (GuardFormatLcid(d, lcid) is { } refused)
        {
            return refused;
        }
        int hr = OleAut.VarMonthName(month, abbrev ? 1 : 0, 0, out nint bstr);
        return MapFormatResult(d, hr, bstr);
    }

    /// <summary>Decompose an OLE Automation Date via oleaut32 <c>VarUdateFromDate</c> (r-expr-1b/date-*).</summary>
    public static bool TryDateToUDate(double oaDate, out OleUDate udate, out int hr)
    {
        hr = OleAut.VarUdateFromDate(oaDate, 0, out udate);
        return hr == OleAut.S_OK;
    }

    /// <summary>Compose an OLE Automation Date via oleaut32 <c>VarDateFromUdate</c> (r-expr-1b/date-*).</summary>
    public static bool TryUDateToDate(in OleUDate udate, out double oaDate, out int hr)
    {
        hr = OleAut.VarDateFromUdate(in udate, 0, out oaDate);
        return hr == OleAut.S_OK;
    }

    /// <summary>Parse a date/time string via oleaut32 <c>VarDateFromStr</c> under <paramref name="lcid"/> (r-expr-1b/date-component-functions).</summary>
    public static bool TryParseDateString(string text, uint lcid, uint flags, out double oaDate, out int hr)
    {
        fixed (char* ptr = text)
        {
            hr = OleAut.VarDateFromStr(ptr, lcid, flags, out oaDate);
            return hr == OleAut.S_OK;
        }
    }

    /// <summary>
    /// Resolve <c>vbUseSystemDayOfWeek</c> (0) to VBA FirstDayOfWeek (1=Sun..7=Sat) using <c>GetLocaleInfoW(LOCALE_IFIRSTDAYOFWEEK)</c>.
    /// Windows reports 0=Monday..6=Sunday; VBA maps 1=Sunday, 2=Monday..7=Saturday.
    /// </summary>
    public static int GetSystemFirstDayOfWeek(uint lcid)
    {
        uint effective = ResolveEffectiveLcid(lcid);
        char* buf = stackalloc char[16];
        int len = OleAut.GetLocaleInfoW(effective, LocaleIFirstDayOfWeek, buf, 16);
        if (len > 1 && int.TryParse(new ReadOnlySpan<char>(buf, len - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int winDay) && winDay is >= 0 and <= 6)
        {
            return winDay == 6 ? 1 : winDay + 2;
        }
        return 1; // vbSunday fallback
    }

    /// <summary>
    /// Resolve <c>vbUseSystem</c> (0) to VBA FirstWeekOfYear (1=Jan1, 2=FirstFourDays, 3=FirstFullWeek) using <c>GetLocaleInfoW(LOCALE_IFIRSTWEEKOFYEAR)</c>.
    /// Windows reports 0=Jan1, 1=FirstFullWeek, 2=FirstFourDays.
    /// </summary>
    public static int GetSystemFirstWeekOfYear(uint lcid)
    {
        uint effective = ResolveEffectiveLcid(lcid);
        char* buf = stackalloc char[16];
        int len = OleAut.GetLocaleInfoW(effective, LocaleIFirstWeekOfYear, buf, 16);
        if (len > 1 && int.TryParse(new ReadOnlySpan<char>(buf, len - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int winWeek))
        {
            return winWeek switch
            {
                0 => 1, // vbFirstJan1
                1 => 3, // vbFirstFullWeek
                2 => 2, // vbFirstFourDays
                _ => 1,
            };
        }
        return 1;
    }

    private static uint GetAnsiCodePage(uint lcid)
    {
        uint effective = ResolveEffectiveLcid(lcid);
        char* buf = stackalloc char[16];
        int len = OleAut.GetLocaleInfoW(effective, LocaleIDefaultAnsiCodePage, buf, 16);
        if (len > 1 && uint.TryParse(new ReadOnlySpan<char>(buf, len - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint cp) && cp != 0)
        {
            return cp;
        }
        return 0; // CP_ACP
    }

    /// <summary>
    /// <c>StrConv(string, conversion[, LCID])</c> (r-expr-1b/str-strconv-modes, r-def-expr-sql/str-concat-update-roundtrip,
    /// r-q47-bigint-expr-edges/locale-strconv-lcid-matrix-accdb).
    /// Admits modes 0 (none), 1 (vbUpperCase), 2 (vbLowerCase), 3 (vbProperCase), 64 (vbUnicode), and 128 (vbFromUnicode).
    /// Combined flags (5, 6, 7, 9, 10, 17, 20, 40, 65, 129, 192), DBCS/Kana flags (4, 8, 16, 32 on Western locale),
    /// negative/out-of-range flags, and invalid LCIDs fail error 5 (Invalid procedure call).
    /// </summary>
    public static ScalarOutcome StrConv(in ScalarDescriptor d, nint bstrInput, int conversion, uint requestedLcid, uint defaultLcid)
    {
        uint lcid = ResolveEffectiveLcid(requestedLcid == 0 ? defaultLcid : requestedLcid);
        if (requestedLcid != 0 && !OleAut.IsValidLocale(requestedLcid, LcidInstalled))
        {
            return Fail(d, AceError.InvalidProcedureCall);
        }
        if (conversion is not (0 or 1 or 2 or 3 or 64 or 128))
        {
            return Fail(d, AceError.InvalidProcedureCall);
        }
        if (conversion == 0)
        {
            nint copy = Bstrs.FromBytes(Bstrs.Bytes(bstrInput));
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy });
        }

        uint cp = GetAnsiCodePage(lcid);
        if (OleAut.Binding != OleAutBinding.Platform && cp is not (1252u or 1254u))
        {
            return Open(d, NotModelledCase.UnmappedAutomationFailure);
        }

        if (conversion == 64) // vbUnicode: raw BSTR bytes -> UTF-16 via ANSI code page
        {
            uint byteLen = OleAut.SysStringByteLen(bstrInput);
            if (byteLen == 0)
            {
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.Empty() });
            }
            int wideLen = OleAut.MultiByteToWideChar(cp, 0, (byte*)bstrInput, (int)byteLen, null, 0);
            if (wideLen <= 0)
            {
                return Fail(d, AceError.InvalidProcedureCall);
            }
            var state = new MultiByteToWideState(cp, (byte*)bstrInput, (int)byteLen);
            if (!Bstrs.TryFromUnits(
                    wideLen,
                    state,
                    static (dest, s) =>
                    {
                        fixed (char* destPtr = dest)
                        {
                            return OleAut.MultiByteToWideChar(s.CodePage, 0, s.Source, s.SourceByteLength, destPtr, dest.Length) > 0;
                        }
                    },
                    out nint result))
            {
                return Fail(d, AceError.InvalidProcedureCall);
            }
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = result });
        }

        ReadOnlySpan<char> chars = Bstrs.Chars(bstrInput);
        if (chars.Length == 0)
        {
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.Empty() });
        }

        if (conversion == 128) // vbFromUnicode: UTF-16 -> ANSI bytes stored directly in BSTR (preserving odd byte length)
        {
            fixed (char* widePtr = chars)
            {
                int byteLen = OleAut.WideCharToMultiByte(cp, 0, widePtr, chars.Length, null, 0);
                if (byteLen <= 0)
                {
                    return Fail(d, AceError.InvalidProcedureCall);
                }
                var state = new WideToMultiByteState(cp, widePtr, chars.Length);
                if (!Bstrs.TryFromBytes(
                        byteLen,
                        state,
                        static (dest, s) =>
                        {
                            fixed (byte* destPtr = dest)
                            {
                                return OleAut.WideCharToMultiByte(s.CodePage, 0, s.Source, s.SourceCharLength, destPtr, dest.Length) > 0;
                            }
                        },
                        out nint result))
                {
                    return Fail(d, AceError.InvalidProcedureCall);
                }
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = result });
            }
        }

        // Modes 1 (Upper), 2 (Lower), 3 (ProperCase): match ACE's ANSI LCMapStringA pipeline (r-q47/locale-strconv-lcid-matrix-accdb:
        // LCID 1033 maps 'iIİı' -> 'IIII'/'iiii'; LCID 1055 maps 'iIİı' -> 'IIİı'/'iiİı'; LCID 1031 keeps 'ß' -> 'STRAßE').
        fixed (char* widePtr = chars)
        {
            int byteLen = OleAut.WideCharToMultiByte(cp, 0, widePtr, chars.Length, null, 0);
            if (byteLen <= 0)
            {
                return Fail(d, AceError.InvalidProcedureCall);
            }
            byte[] ansi = new byte[byteLen];
            fixed (byte* ansiPtr = ansi)
            {
                if (OleAut.WideCharToMultiByte(cp, 0, widePtr, chars.Length, ansiPtr, byteLen) <= 0)
                {
                    return Fail(d, AceError.InvalidProcedureCall);
                }
                byte[] mapped;
                if (conversion is 1 or 2)
                {
                    uint mapFlags = conversion == 1 ? LcMapUppercase : LcMapLowercase;
                    int mappedLen = OleAut.LCMapStringA(lcid, mapFlags, ansiPtr, byteLen, null, 0);
                    if (mappedLen <= 0)
                    {
                        return Fail(d, AceError.InvalidProcedureCall);
                    }
                    mapped = new byte[mappedLen];
                    fixed (byte* outPtr = mapped)
                    {
                        if (OleAut.LCMapStringA(lcid, mapFlags, ansiPtr, byteLen, outPtr, mappedLen) <= 0)
                        {
                            return Fail(d, AceError.InvalidProcedureCall);
                        }
                    }
                }
                else
                {
                    // vbProperCase (3): lowercase all bytes, then uppercase start of string and any character after whitespace
                    // (0x00, 0x09..0x0D, 0x20), keeping 2-byte DBCS lead+trail sequences intact on DBCS code pages.
                    int lowerLen = OleAut.LCMapStringA(lcid, LcMapLowercase, ansiPtr, byteLen, null, 0);
                    if (lowerLen <= 0)
                    {
                        return Fail(d, AceError.InvalidProcedureCall);
                    }
                    mapped = new byte[lowerLen];
                    fixed (byte* outPtr = mapped)
                    {
                        if (OleAut.LCMapStringA(lcid, LcMapLowercase, ansiPtr, byteLen, outPtr, lowerLen) <= 0)
                        {
                            return Fail(d, AceError.InvalidProcedureCall);
                        }
                        byte* pair = stackalloc byte[2];
                        bool atWordStart = true;
                        for (int i = 0; i < lowerLen; i++)
                        {
                            byte b = outPtr[i];
                            if (b is 0x00 or 0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x20)
                            {
                                atWordStart = true;
                                continue;
                            }
                            if (i + 1 < lowerLen && IsDbcsLeadByte(cp, b))
                            {
                                if (atWordStart)
                                {
                                    int mappedBytes = OleAut.LCMapStringA(lcid, LcMapUppercase, outPtr + i, 2, pair, 2);
                                    if (mappedBytes <= 0)
                                    {
                                        return Fail(d, AceError.InvalidProcedureCall);
                                    }
                                    if (mappedBytes == 2)
                                    {
                                        outPtr[i] = pair[0];
                                        outPtr[i + 1] = pair[1];
                                    }
                                    atWordStart = false;
                                }
                                i++; // skip DBCS trail byte
                                continue;
                            }
                            if (atWordStart)
                            {
                                byte upper = b;
                                if (OleAut.LCMapStringA(lcid, LcMapUppercase, &b, 1, &upper, 1) <= 0)
                                {
                                    return Fail(d, AceError.InvalidProcedureCall);
                                }
                                outPtr[i] = upper;
                                atWordStart = false;
                            }
                        }
                    }
                }

                fixed (byte* mappedPtr = mapped)
                {
                    int wideOutLen = OleAut.MultiByteToWideChar(cp, 0, mappedPtr, mapped.Length, null, 0);
                    if (wideOutLen <= 0)
                    {
                        return Fail(d, AceError.InvalidProcedureCall);
                    }
                    var state = new MultiByteToWideState(cp, mappedPtr, mapped.Length);
                    if (!Bstrs.TryFromUnits(
                            wideOutLen,
                            state,
                            static (dest, s) =>
                            {
                                fixed (char* destPtr = dest)
                                {
                                    return OleAut.MultiByteToWideChar(s.CodePage, 0, s.Source, s.SourceByteLength, destPtr, dest.Length) > 0;
                                }
                            },
                            out nint result))
                    {
                        return Fail(d, AceError.InvalidProcedureCall);
                    }
                    return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = result });
                }
            }
        }
    }

    // Windows-1252 (ACP 1252) mapping for 0x80..0x9F (0xA0..0xFF is identity U+00A0..U+00FF).
    // Recorded in r-expr-1b/str-chr-asc-range (acp=1252: Chr(128) = '€', Chr(129) = U+0081, Chr(255) = 'ÿ', Asc('é') = 233).
    private static readonly char[] Cp1252High =
    [
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178',
    ];

    /// <summary>
    /// Maps non-ASCII text for <c>UCase</c>/<c>LCase</c> via Windows <c>LCMapStringW</c> (<c>LCMAP_UPPERCASE</c> /
    /// <c>LCMAP_LOWERCASE</c>, without <c>LCMAP_LINGUISTIC_CASING</c>), matching <c>r-expr-1b/str-case-folding</c>
    /// (preserves embedded NULs, lone surrogates, 'ı', 'ς', 'µ', 'ſ', 'ﬁ', 'K', 'ẞ'; folds Deseret surrogates).
    /// Returns false when the platform library is unavailable so callers refuse as <see cref="NotModelledCase.NonAsciiCase"/>.
    /// </summary>
    public static bool TryMapCase(ReadOnlySpan<char> units, bool upper, uint lcid, out nint bstr)
    {
        bstr = 0;
        if (units.IsEmpty)
        {
            bstr = Bstrs.Empty();
            return true;
        }
        uint effective = ResolveEffectiveLcid(lcid);
        uint flags = upper ? LcMapUppercase : LcMapLowercase;
        fixed (char* src = units)
        {
            int outLen = OleAut.LCMapStringW(effective, flags, src, units.Length, null, 0);
            if (outLen <= 0)
            {
                return false;
            }
            var state = new MapCaseState(effective, flags, src, units.Length);
            return Bstrs.TryFromUnits(
                outLen,
                state,
                static (dest, s) =>
                {
                    fixed (char* destPtr = dest)
                    {
                        return OleAut.LCMapStringW(s.Lcid, s.Flags, s.Source, s.SourceCharLength, destPtr, dest.Length) > 0;
                    }
                },
                out bstr);
        }
    }

    /// <summary>
    /// Maps <paramref name="code"/> (128..255) to its Windows-1252 UTF-16 character when the locale's ANSI code page is 1252
    /// (<c>r-expr-1b/str-chr-asc-range</c>, acp=1252). Returns false on other code pages so callers refuse as
    /// <see cref="NotModelledCase.ChrCodePage"/>.
    /// </summary>
    public static bool TryChrCp1252(int code, uint lcid, out char ch)
    {
        ch = '\0';
        if (code is < 128 or > 255)
        {
            return false;
        }
        if (GetAnsiCodePage(lcid) != 1252)
        {
            return false;
        }
        ch = code < 0xA0 ? Cp1252High[code - 0x80] : (char)code;
        return true;
    }

    /// <summary>
    /// Maps a non-ASCII UTF-16 character to its Windows-1252 byte (128..255) when the locale's ANSI code page is 1252
    /// (<c>r-expr-1b/str-chr-asc-range</c>, acp=1252: <c>Asc('é') = 233</c>, <c>Asc(Chr(128)) = 128</c>, <c>Asc(Chr(255)) = 255</c>).
    /// Returns false for unrecorded code pages or characters outside CP1252 so callers refuse as <c>NotModelled.AscCodePage</c>.
    /// </summary>
    public static bool TryAscCp1252(char ch, uint lcid, out byte code)
    {
        code = 0;
        if (ch <= 0x7F)
        {
            return false;
        }
        if (GetAnsiCodePage(lcid) != 1252)
        {
            return false;
        }
        if (ch is >= '\u00A0' and <= '\u00FF')
        {
            code = (byte)ch;
            return true;
        }
        for (int i = 0; i < Cp1252High.Length; i++)
        {
            if (Cp1252High[i] == ch)
            {
                code = (byte)(0x80 + i);
                return true;
            }
        }
        return false;
    }

    private static readonly delegate* unmanaged<uint, byte, int> s_isDbcsLeadByteEx = ResolveIsDbcsLeadByteEx();

    private static delegate* unmanaged<uint, byte, int> ResolveIsDbcsLeadByteEx()
    {
        if (OleAut.Binding == OleAutBinding.Platform
            && NativeLibrary.TryLoad("kernel32.dll", typeof(ScalarFormat).Assembly, DllImportSearchPath.System32, out nint kernel32)
            && NativeLibrary.TryGetExport(kernel32, "IsDBCSLeadByteEx", out nint export))
        {
            return (delegate* unmanaged<uint, byte, int>)export;
        }
        return null;
    }

    private static bool IsDbcsLeadByte(uint codePage, byte b) =>
        s_isDbcsLeadByteEx is not null
            ? s_isDbcsLeadByteEx(codePage, b) != 0
            : codePage switch
            {
                932 => b is (>= 0x81 and <= 0x9F) or (>= 0xE0 and <= 0xFC),
                936 or 949 or 950 => b is >= 0x81 and <= 0xFE,
                _ => false,
            };

    private readonly ref struct MultiByteToWideState(uint codePage, byte* source, int sourceByteLength)
    {
        public readonly uint CodePage = codePage;
        public readonly byte* Source = source;
        public readonly int SourceByteLength = sourceByteLength;
    }

    private readonly ref struct WideToMultiByteState(uint codePage, char* source, int sourceCharLength)
    {
        public readonly uint CodePage = codePage;
        public readonly char* Source = source;
        public readonly int SourceCharLength = sourceCharLength;
    }

    private readonly ref struct MapCaseState(uint lcid, uint flags, char* source, int sourceCharLength)
    {
        public readonly uint Lcid = lcid;
        public readonly uint Flags = flags;
        public readonly char* Source = source;
        public readonly int SourceCharLength = sourceCharLength;
    }
}
