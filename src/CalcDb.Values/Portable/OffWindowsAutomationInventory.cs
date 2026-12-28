using CalcDb.Foundation;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Portable;

/// <summary>
/// Support classification for an off-Windows Automation entry point or domain slice
/// (<c>W-02/offwin-automation-inventory</c>, <c>M-07</c>, <c>O-FOUNDATION-OFFWIN</c>).
/// </summary>
public enum AutomationCapabilitySupport
{
    /// <summary>
    /// Implemented by <see cref="StandIns"/> and verified byte-for-byte against Windows 11 <c>oleaut32.dll</c> /
    /// <c>kernel32.dll</c> in <c>StandInComparisonTests</c>.
    /// </summary>
    Supported,

    /// <summary>
    /// Explicitly refused with a documented <c>HRESULT</c> (such as <c>E_NOTIMPL</c> /
    /// <see cref="PortableHResults.E_NOTIMPL"/>, <see cref="PortableHResults.DISP_E_BADVARTYPE"/>, or
    /// <see cref="PortableHResults.E_INVALIDARG"/>), never approximated.
    /// </summary>
    ExplicitlyRefused,
}

/// <summary>
/// One structured row in the off-Windows Automation capability inventory
/// (<c>W-02/offwin-automation-inventory</c>, <c>M-07</c>, <c>O-FOUNDATION-OFFWIN</c>).
/// </summary>
public sealed record AutomationCapabilityEntry
{
    public required string Operation { get; init; }
    public required string Category { get; init; }
    public required string TypeDomain { get; init; }
    public required string FlagAndLocaleDomain { get; init; }
    public required AutomationCapabilitySupport Support { get; init; }
    public int? RefusalHResult { get; init; }
    public required string OwnershipContract { get; init; }
    public required string Notes { get; init; }
}

/// <summary>
/// Immutable, test-verified inventory of off-Windows Automation capabilities provided by
/// <see cref="StandIns"/> (<c>W-02/offwin-automation-inventory</c>, <c>M-07</c>, <c>O-FOUNDATION-OFFWIN</c>,
/// Book <c>v1.2.1</c>, <c>docs/work/oleaut32-usage.md</c>).
/// </summary>
public sealed record OffWindowsAutomationInventorySnapshot
{
    public required string ScopeId { get; init; }
    public required string ContractAuthority { get; init; }
    public required IReadOnlyList<uint> ProfiledLcids { get; init; }
    public required IReadOnlyList<uint> DefaultAliasLcids { get; init; }
    public required IReadOnlyList<VarType> SupportedScalarVarTypes { get; init; }
    public required IReadOnlyList<AutomationCapabilityEntry> Entries { get; init; }

    public IReadOnlyList<AutomationCapabilityEntry> SupportedEntries =>
        [.. Entries.Where(static e => e.Support == AutomationCapabilitySupport.Supported)];

    public IReadOnlyList<AutomationCapabilityEntry> ExplicitlyRefusedEntries =>
        [.. Entries.Where(static e => e.Support == AutomationCapabilitySupport.ExplicitlyRefused)];

    public IReadOnlyList<AutomationCapabilityEntry> GetByOperation(string operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return [.. Entries.Where(e => string.Equals(e.Operation, operation, StringComparison.Ordinal))];
    }

    public IReadOnlyList<AutomationCapabilityEntry> GetByCategory(string category)
    {
        ArgumentNullException.ThrowIfNull(category);
        return [.. Entries.Where(e => string.Equals(e.Category, category, StringComparison.Ordinal))];
    }

    /// <summary>Returns <c>true</c> if <paramref name="lcid"/> resolves to a calibrated stand-in locale profile.</summary>
    public bool IsProfiledLocale(uint lcid) => StandIns.TryGetLocaleProfile(lcid, out _);
}

/// <summary>
/// Truthful runtime inventory of off-Windows Automation support and explicit refusals
/// (<c>W-02/offwin-automation-inventory</c>, <c>M-07</c>, <c>O-FOUNDATION-OFFWIN</c>, Book <c>v1.2.1</c>).
/// Shared by <see cref="StandIns.CapabilityInventory"/> and verified directly against <see cref="StandIns.Table"/>
/// in <c>OffWindowsAutomationInventoryTests</c>.
/// </summary>
public static class OffWindowsAutomationInventory
{
    public static OffWindowsAutomationInventorySnapshot Current { get; } = Build();

    private static OffWindowsAutomationInventorySnapshot Build()
    {
        uint[] profiled = StandIns.CanonicalProfiledLcids.ToArray();
        uint[] aliases = StandIns.AliasProfiledLcids.ToArray();
        VarType[] scalars = StandIns.SupportedScalarTypes.ToArray();

        AutomationCapabilityEntry[] entries =
        [
            // ---- BSTR & VARIANT Lifetime / Ownership ------------------------------------------------------------
            new()
            {
                Operation = "SysAllocStringByteLen / SysStringByteLen / SysStringLen / SysFreeString",
                Category = "Lifetime",
                TypeDomain = "BSTR (exact byte length, odd byte lengths, embedded NUL)",
                FlagAndLocaleDomain = "Locale-independent; rejects len > int.MaxValue - 16 with null",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Single process allocator (NativeMemory block with 4-byte length prefix + 2-byte NUL); caller owns and frees via SysFreeString.",
                Notes = "Verified byte-for-byte against oleaut32.dll (StandInComparisonTests).",
            },
            new()
            {
                Operation = "VariantInit",
                Category = "Lifetime",
                TypeDomain = "All 24-byte NativeVariant slots",
                FlagAndLocaleDomain = "Locale-independent; null pointer is no-op",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Zeroes all 24 bytes without freeing prior contents (matching oleaut32.dll).",
                Notes = "Verified byte-for-byte against oleaut32.dll (StandInComparisonTests).",
            },
            new()
            {
                Operation = "VariantClear",
                Category = "Lifetime",
                TypeDomain = "Scalars, BSTR, VT_UNKNOWN/VT_DISPATCH, VT_ARRAY (non-record), VT_BYREF (non-owning clear)",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Frees owned BSTR/SAFEARRAY or Releases COM pointer and zeroes freed pointer before setting VT_EMPTY; ByRef sets VT_EMPTY without freeing referent; locked array returns DISP_E_ARRAYISLOCKED leaving VARIANT intact.",
                Notes = "Verified against oleaut32.dll (StandInComparisonTests).",
            },
            new()
            {
                Operation = "VariantClear",
                Category = "Lifetime",
                TypeDomain = "VT_RECORD (or VT_ARRAY containing FADF_RECORD / VT_RECORD element)",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Returns E_NOTIMPL (NotAvailableOnPlatform) without mutating v->Vt or corrupting/freeing record pointers.",
                Notes = "M-07 / O-FOUNDATION-OFFWIN: IRecordInfo is not present off Windows.",
            },
            new()
            {
                Operation = "VariantClear",
                Category = "Lifetime",
                TypeDomain = "Invalid / unknown VARTYPE tags",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.DISP_E_BADVARTYPE,
                OwnershipContract = "Returns DISP_E_BADVARTYPE without mutating VARIANT state.",
                Notes = "Exact COM refusal.",
            },
            new()
            {
                Operation = "VariantCopy",
                Category = "Lifetime",
                TypeDomain = "Scalars, BSTR, VT_UNKNOWN/VT_DISPATCH, typed VT_ARRAY, VT_BYREF (shallow pointer copy)",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Stages deep copies (BSTR/SAFEARRAY/AddRef) BEFORE clearing destination; on dest-clear failure frees staged copy and preserves destination intact.",
                Notes = "Safe against self-aliasing and locked destinations.",
            },
            new()
            {
                Operation = "VariantCopy",
                Category = "Lifetime",
                TypeDomain = "VT_RECORD",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Returns E_NOTIMPL (NotAvailableOnPlatform) without clearing or corrupting destination.",
                Notes = "M-07: fixed dead-code ordering where VT_RECORD previously fell into DISP_E_BADVARTYPE.",
            },
            new()
            {
                Operation = "VariantCopyInd",
                Category = "Lifetime",
                TypeDomain = "Non-ByRef values, VT_BYREF|VT_VARIANT (non-nested), VT_BYREF|VT_ARRAY (typed), VT_BYREF|<scalar/BSTR/interface>",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Dereferences once and stages owned payload copy BEFORE clearing destination (safe for self-aliased VT_BYREF -> &dest->Pointer).",
                Notes = "Supports II-13 §9 T-INT-37 alias-safe capture.",
            },
            new()
            {
                Operation = "VariantCopyInd",
                Category = "Lifetime",
                TypeDomain = "Nested VT_BYREF -> VT_BYREF, VT_BYREF|VT_RECORD, VT_BYREF|VT_DECIMAL, VT_RECORD",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Returns E_NOTIMPL (NotAvailableOnPlatform) without clearing destination.",
                Notes = "M-07 / O-FOUNDATION-OFFWIN explicit refusal.",
            },

            // ---- SAFEARRAY --------------------------------------------------------------------------------------
            new()
            {
                Operation = "SafeArrayCreate / SafeArrayDestroy / SafeArrayRedim",
                Category = "SafeArray",
                TypeDomain = "Multi-dimensional arrays of UI1/I1/I2/UI2/Bool/I4/UI4/R4/Int/UInt/Error/I8/UI8/R8/CY/Date/Decimal/BSTR/Unknown/Dispatch/Variant",
                FlagAndLocaleDomain = "TargetDeclarations.WindowsX64 descriptor layout (16-byte hidden prefix + 24-byte header + reversed rgsabound)",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Destroy enforces cLocks == 0 (DISP_E_ARRAYISLOCKED), clears owned elements (zeroing slots to prevent double-free), and frees data+descriptor; Redim checks FADF_FIXEDSIZE and cLocks.",
                Notes = "Verified descriptor bytes, bounds, locks, and leftmost-fastest indexing in StandInComparisonTests.",
            },
            new()
            {
                Operation = "SafeArrayDestroy / SafeArrayRedim",
                Category = "SafeArray",
                TypeDomain = "FADF_RECORD arrays (including 0-element record arrays)",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Returns E_NOTIMPL (NotAvailableOnPlatform) before clearing or freeing descriptor/data, preventing corruption or leaks.",
                Notes = "M-07: guarded before element loop so 0-length FADF_RECORD arrays never erroneously free.",
            },
            new()
            {
                Operation = "SafeArrayCopy (via VariantCopy / VariantCopyInd)",
                Category = "SafeArray",
                TypeDomain = "Untyped arrays lacking FADF_HAVEVARTYPE and FADF_HAVEIID, or FADF_RECORD arrays",
                FlagAndLocaleDomain = "Locale-independent",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Returns E_NOTIMPL (NotAvailableOnPlatform) with copy=0 and zero allocations leaked; partial copy failures destroy the newly allocated destination array cleanly.",
                Notes = "M-07: validates dims, element size, null data, and FADF_RECORD before allocating.",
            },
            new()
            {
                Operation = "SafeArrayGetDim / SafeArrayGetElemsize / SafeArrayGetLBound / SafeArrayGetUBound / SafeArrayGetVartype / SafeArrayLock / SafeArrayUnlock / SafeArrayPtrOfIndex / SafeArrayAccessData / SafeArrayUnaccessData",
                Category = "SafeArray",
                TypeDomain = "All created SAFEARRAY descriptors",
                FlagAndLocaleDomain = "1-based API dimension numbers; leftmost dimension varies fastest",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Borrowed pointers only; AccessData/Lock increment cLocks, UnaccessData/Unlock decrement cLocks (E_UNEXPECTED on underflow).",
                Notes = "Verified byte-for-byte against oleaut32.dll (StandInComparisonTests).",
            },

            // ---- Conversions ------------------------------------------------------------------------------------
            new()
            {
                Operation = "VariantChangeTypeEx",
                Category = "Conversions",
                TypeDomain = "13 scalar types (Empty, Null, UI1, I2, I4, I8, R4, R8, Currency, Date, Bool, Decimal, Bstr)",
                FlagAndLocaleDomain = "flags in {0, VARIANT_ALPHABOOL (0x0002)}; 13 profiled LCIDs (+ default/es aliases); digits-only BSTR fast path",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Computes result before clearing dest; frees temporary BSTR if dest clear fails; enforces exact oleaut32 rounding (half-to-even, R8/R4->I8 [-2^62, 2^62)).",
                Notes = "Verified byte-for-byte across matrix in StandInComparisonTests.",
            },
            new()
            {
                Operation = "VariantChangeTypeEx",
                Category = "Conversions",
                TypeDomain = "VT_BYREF, VT_ARRAY, VT_RECORD, VT_DISPATCH, VT_UNKNOWN, non-finite float->BSTR, odd-byte-length BSTR->scalar, unprofiled LCID (e.g. 1041), or flags outside {0, VARIANT_ALPHABOOL}",
                FlagAndLocaleDomain = "Unsupported flags/types/LCIDs",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Returns E_NOTIMPL (NotAvailableOnPlatform) without clearing destination (invalid unknown VARTYPE returns DISP_E_BADVARTYPE).",
                Notes = "M-07 / O-FOUNDATION-OFFWIN: never approximates unprofiled locales or IDispatch default-property coercion.",
            },

            // ---- Comparison -------------------------------------------------------------------------------------
            new()
            {
                Operation = "VarCmp",
                Category = "Comparison",
                TypeDomain = "13 scalar types (Empty, Null, UI1, I2, I4, I8, R4, R8, Currency, Date, Bool, Decimal, pure ASCII alphanumeric [0-9A-Za-z]* Bstr)",
                FlagAndLocaleDomain = "flags in {0, NORM_IGNORECASE (0x0001)}; finite numeric/date all LCIDs; ASCII alphanumeric BSTR under {0x0409, 0x007F, 0x1C09, 0x0809}",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Read-only; returns VARCMP_LT(0)/EQ(1)/GT(2)/NULL(3) or error HRESULT without mutating inputs.",
                Notes = "Verified byte-for-byte against oleaut32.dll (StandInComparisonTests).",
            },
            new()
            {
                Operation = "VarCmp",
                Category = "Comparison",
                TypeDomain = "VT_BYREF, VT_ARRAY, VT_RECORD, non-ASCII / punctuation / space / control / embedded-NUL BSTR, non-English BSTR collation, any NaN comparison, or flags outside {0, NORM_IGNORECASE}",
                FlagAndLocaleDomain = "Unsupported flags/types/BSTR characters/locales",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Read-only; returns E_NOTIMPL (NotAvailableOnPlatform); invalid unknown VARTYPE returns DISP_E_BADVARTYPE.",
                Notes = "ACE text comparisons use PortableTextCollation above VarCmp, not oleaut32 VarCmp.",
            },

            // ---- Arithmetic -------------------------------------------------------------------------------------
            new()
            {
                Operation = "VarAdd / VarSub / VarMul / VarDiv / VarIdiv / VarMod / VarPow / VarNeg / VarAbs / VarInt / VarFix / VarRound",
                Category = "Arithmetic",
                TypeDomain = "13 scalar types (Empty, Null, UI1, I2, I4, I8, R4, R8, Currency, Date, Bool, Decimal, numeric/concat Bstr under invariant/en-US numeric grammar)",
                FlagAndLocaleDomain = "Locale-independent (matching oleaut32 arithmetic entry points)",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Computes result before clearing dest; frees temporary BSTR if dest clear fails; matches oleaut32 widening, Null propagation, 0/0 overflow, and I8 edge rules.",
                Notes = "Verified byte-for-byte against oleaut32.dll (StandInComparisonTests).",
            },
            new()
            {
                Operation = "VarAdd / VarSub / VarMul / VarDiv / VarIdiv / VarMod / VarPow / VarNeg / VarAbs / VarInt / VarFix / VarRound",
                Category = "Arithmetic",
                TypeDomain = "VT_BYREF, VT_ARRAY, VT_RECORD, VT_DISPATCH, VT_UNKNOWN, or locale-decimal comma BSTR arithmetic",
                FlagAndLocaleDomain = "Unsupported operand forms",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Returns E_NOTIMPL (NotAvailableOnPlatform) without clearing destination; invalid unknown VARTYPE returns DISP_E_BADVARTYPE.",
                Notes = "Verified in StandInComparisonTests.",
            },

            // ---- Formatting -------------------------------------------------------------------------------------
            new()
            {
                Operation = "VarFormat / VarFormatNumber / VarFormatCurrency / VarFormatPercent / VarFormatDateTime / VarWeekdayName / VarMonthName",
                Category = "Formatting",
                TypeDomain = "Scalar values; 16 named formats + custom numeric/date/time/text formats",
                FlagAndLocaleDomain = "flags == 0; 13 profiled LCIDs (default stand-in locale 0x0409)",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Allocates freshly owned output BSTR via stand-in allocator; sets *bstr = 0 on error.",
                Notes = "Calibrated against Windows 11 oleaut32.dll & GetLocaleInfoW (1,552+ cases in StandInComparisonTests).",
            },
            new()
            {
                Operation = "VarFormat / VarFormatNumber / VarFormatCurrency / VarFormatPercent / VarFormatDateTime / VarWeekdayName / VarMonthName",
                Category = "Formatting",
                TypeDomain = "VT_BYREF, VT_ARRAY, VT_RECORD, or non-zero flags",
                FlagAndLocaleDomain = "flags != 0 or unprofiled LCID",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Sets *bstr = 0 and returns E_NOTIMPL (NotAvailableOnPlatform) with zero leaks.",
                Notes = "O-FOUNDATION-OFFWIN explicit refusal.",
            },

            // ---- Decimal & Date ---------------------------------------------------------------------------------
            new()
            {
                Operation = "VarDecFromStr / VarBstrFromDec / VarUdateFromDate / VarDateFromUdate / VarDateFromStr",
                Category = "DateAndDecimal",
                TypeDomain = "Exact 96-bit DECIMAL, OA Date [-657434..2958465] <-> UDATE, localized date/time strings",
                FlagAndLocaleDomain = "VarDecFromStr/VarBstrFromDec/VarUdate*/VarDateFromUdate: flags == 0; VarDateFromStr: flags in {0, VAR_TIMEVALUEONLY, VAR_DATEVALUEONLY}; 13 profiled LCIDs",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Zero-allocation date/decimal parsing; VarBstrFromDec allocates owned BSTR and zeroes *bstr on error.",
                Notes = "Verified byte-for-byte in StandInComparisonTests.",
            },
            new()
            {
                Operation = "VarDecFromStr / VarBstrFromDec / VarUdateFromDate / VarDateFromUdate / VarDateFromStr",
                Category = "DateAndDecimal",
                TypeDomain = "Unsupported flags or unprofiled LCIDs (e.g. 1041 ja-JP)",
                FlagAndLocaleDomain = "Non-zero flags (except VAR_TIMEVALUEONLY/VAR_DATEVALUEONLY on VarDateFromStr) or unprofiled LCID",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Leaves outputs zeroed/unchanged and returns E_NOTIMPL (NotAvailableOnPlatform).",
                Notes = "Verified in StandInComparisonTests.",
            },

            // ---- Locale & CodePage (kernel32 stand-ins) ---------------------------------------------------------
            new()
            {
                Operation = "GetUserDefaultLCID / IsValidLocale / GetLocaleInfoW / LCMapStringW / LCMapStringA / WideCharToMultiByte / MultiByteToWideChar",
                Category = "LocaleAndCodePage",
                TypeDomain = "MS-LCID validity table; GetLocaleInfoW (LOCALE_IDEFAULTANSICODEPAGE, LOCALE_IFIRSTDAYOFWEEK, LOCALE_IFIRSTWEEKOFYEAR) across 13 profiled LCIDs; CP-1252 (and CP_ACP=0) & CP-1254 exhaustive BMP best-fit; LCMapStringW/A uppercase/lowercase mapping",
                FlagAndLocaleDomain = "GetUserDefaultLCID returns 0 off Windows (portable hosts pass explicit session LCID); WideCharToMultiByte/MultiByteToWideChar/LCMapStringA admit strictly CP-1252 and CP-1254",
                Support = AutomationCapabilitySupport.Supported,
                OwnershipContract = "Writes strictly within caller-supplied buffers; returns required length when output length is 0.",
                Notes = "Verified against Windows 11 kernel32.dll (63,488-char BMP CP-1252 & CP-1254 tables in StandInComparisonTests).",
            },
            new()
            {
                Operation = "GetLocaleInfoW / LCMapStringA / WideCharToMultiByte / MultiByteToWideChar",
                Category = "LocaleAndCodePage",
                TypeDomain = "Unprofiled LCIDs, LCTYPEs outside {IDEFAULTANSICODEPAGE, IFIRSTDAYOFWEEK, IFIRSTWEEKOFYEAR}, or code pages outside {0 (CP_ACP->1252), 1252, 1254} (including CP-1251 and UTF-8 65001)",
                FlagAndLocaleDomain = "Unsupported locale metadata / code pages",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Win32-signature functions return 0 (length/error sentinel) without mutating destination buffers; never approximates uncalibrated code pages.",
                Notes = "M-07 / O-FOUNDATION-OFFWIN: CP-1251 is reported by GetLocaleInfoW(0x0419, IDEFAULTANSICODEPAGE) metadata only; WideCharToMultiByte/MultiByteToWideChar return 0 for CP-1251/UTF-8.",
            },

            // ---- COM Platform Services outside conversion subset ------------------------------------------------
            new()
            {
                Operation = "CreateErrorInfo / SetErrorInfo / CreateTypeLib2 / LoadTypeLibEx",
                Category = "ComServices",
                TypeDomain = "Windows COM thread IErrorInfo slot and .tlb persistence",
                FlagAndLocaleDomain = "All arguments (null out-pointer returns E_INVALIDARG)",
                Support = AutomationCapabilitySupport.ExplicitlyRefused,
                RefusalHResult = PortableHResults.E_NOTIMPL,
                OwnershipContract = "Zeroes out-pointer and returns E_NOTIMPL (NotAvailableOnPlatform); portable hosts use PortableErrorSlot and PortableTypeLibrary.",
                Notes = "Belongs to W-02/portable-services rather than oleaut32 conversion subset (oleaut32-usage.md).",
            },
        ];

        return new OffWindowsAutomationInventorySnapshot
        {
            ScopeId = "W-02/offwin-automation-inventory",
            ContractAuthority = "O-FOUNDATION-OFFWIN / Book v1.2.1 / docs/work/oleaut32-usage.md",
            ProfiledLcids = profiled,
            DefaultAliasLcids = aliases,
            SupportedScalarVarTypes = scalars,
            Entries = entries,
        };
    }
}
