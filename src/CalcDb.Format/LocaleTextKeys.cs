namespace CalcDb.Format;

/// <summary>
/// Truthful coverage tier of a <see cref="TextSortOrder"/> in <see cref="LocaleTextKeys"/> (W-04/international-key-domain,
/// H-08, II-05 §§4–5, R-SORT-3). Distinguishes full General descriptors, sentinel sort orders, sampled non-ASCII
/// locales, and ASCII-only recorded locales without overclaiming unprobed code points.
/// </summary>
public enum LocaleTextKeyCoverage
{
    /// <summary>Unrecorded sort order; fails closed as <c>NotModelled.SortOrder</c>.</summary>
    Unsupported = 0,

    /// <summary>General / General-Legacy sort order backed by the full <see cref="SortDescriptors"/> weight table.</summary>
    GeneralFullTable,

    /// <summary>
    /// Recorded catalog-only unsupported-OS LANGID sentinel (<c>0x9999/0</c>): <c>MSysObjects</c> ASCII keys use
    /// General-Legacy weights while user-table collation/indexing is unsupported by the OS (ACE 3228).
    /// </summary>
    CatalogOnlyUnsupportedSentinel,

    /// <summary>
    /// Recorded invalid-LANGID corpus-validation sentinel (<c>0xFFFF/0</c>, <c>r-q62</c>/<c>r-q101</c>): ASCII-only
    /// over General-Legacy base weights; all non-ASCII code units fail closed.
    /// </summary>
    InvalidSentinelAsciiOnly,

    /// <summary>
    /// Recorded non-General locale whose recorded sampled non-ASCII repertoire is verified (either via explicit
    /// weight/digraph/secondary override rules or verified General-Legacy base weights on sampled non-ASCII code units),
    /// while unrecorded non-ASCII code units still fail closed as <c>NotModelled.SortOrder</c>.
    /// </summary>
    RecordedSampledNonAscii,

    /// <summary>
    /// Recorded non-General locale that currently uses General-Legacy ASCII weights only with no non-ASCII repertoire
    /// recorded yet (Latvian <c>0x0426</c>); all non-ASCII code units fail closed as <c>NotModelled.SortOrder</c>.
    /// </summary>
    AsciiOnlyRecorded,

    /// <summary>
    /// Recorded non-General locale verified to use the full <see cref="SortDescriptors.GeneralLegacy"/> weight table
    /// without locale overrides (UK English <c>0x0809</c>, Russian <c>0x0419</c>, Greek <c>0x0408</c>).
    /// </summary>
    GeneralLegacyFullTableRecorded,
}

/// <summary>
/// Text index-key weight encoding for recorded non-General sort orders over the <see cref="SortDescriptors.GeneralLegacy"/>
/// base table (II-05 §4–5; R-SORT-3): Spanish 0x040A, German 0x0407, French 0x040C, Czech 0x0405, Swedish 0x041D,
/// Japanese 0x0411, plus the single-token locales recorded in <c>r-q60</c> and <c>r-q62</c>. Unrecorded locales or
/// unrecorded non-ASCII characters return <c>false</c> so callers fail closed as <c>NotModelled.SortOrder</c>.
/// </summary>
public static class LocaleTextKeys
{
    public const ushort ArabicId = 1025;            // 0x0401
    public const ushort SpanishId = 1034;           // 0x040A
    public const ushort SpanishModernId = 3082;     // 0x0C0A
    public const ushort SwedishId = 1053;           // 0x041D
    public const ushort GermanId = 1031;            // 0x0407
    public const byte GermanPhonebookReserved = 1;  // 0x00010407 (66567)
    public const ushort CzechId = 1029;             // 0x0405
    public const ushort DanishId = 1030;            // 0x0406
    public const ushort GreekId = 1032;             // 0x0408
    public const ushort HebrewId = 1037;            // 0x040D
    public const ushort JapaneseId = 1041;          // 0x0411
    public const ushort KoreanId = 1042;            // 0x0412
    public const ushort RussianId = 1049;           // 0x0419
    public const ushort ThaiId = 1054;              // 0x041E
    public const ushort TurkishId = 1055;           // 0x041F
    public const ushort SlovenianId = 1060;         // 0x0424
    public const ushort LithuanianId = 1063;        // 0x0427
    public const ushort ChineseSimplifiedId = 2052; // 0x0804
    public const ushort UkEnglishId = 2057;         // 0x0809
    public const ushort EstonianId = 1061;    // 0x0425
    public const ushort LatvianId = 1062;     // 0x0426
    public const ushort NorwegianId = 1044;   // 0x0414
    public const ushort FinnishId = 1035;     // 0x040B
    public const ushort IcelandicId = 1039;   // 0x040F
    public const ushort ItalianId = 1040;     // 0x0410
    public const ushort PolishId = 1045;      // 0x0415
    public const ushort HungarianId = 1038;   // 0x040E
    public const ushort FrenchId = 1036;      // 0x040C
    public const ushort DutchId = 1043;       // 0x0413
    public const ushort InvalidId = 0xFFFF;
    public const ushort UnsupportedLang9999Id = 0x9999;

    internal readonly record struct OverrideWeight(byte Primary0, byte Primary1, byte PrimaryLength, byte Secondary, int AdvanceChars, byte Primary2 = 0, byte SecondaryCount = 1);

    /// <summary>
    /// Whether <paramref name="order"/> is the recorded catalog-only unsupported-OS LANGID sentinel (<c>0x9999/0</c> in
    /// <c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c> <c>88d96758fb.a1</c>
    /// <c>lang-9999.accdb</c>) whose <c>MSysObjects</c> ASCII keys use General-Legacy weights while user-table
    /// collation/indexing is unsupported by the operating system (ACE 3228). (<c>0xFFFF/0</c> remains in
    /// <see cref="IsSupported"/> for <c>r-q62</c>/<c>r-q101</c> corpus validation.)
    /// </summary>
    public static bool IsCatalogOnlyUnsupportedSentinel(TextSortOrder order) =>
        order is { Reserved: 0, Version: 0, Identifier: UnsupportedLang9999Id };

    /// <summary>Whether <paramref name="order"/> is one of the recorded version-0 non-General sort orders.</summary>
    public static bool IsSupported(TextSortOrder order) =>
        order.Version == 0
        && ((order.Reserved == 0 && order.Identifier is
                GermanId or FrenchId or SwedishId or CzechId or JapaneseId or SpanishId or SpanishModernId or
                TurkishId or LithuanianId or HungarianId or RussianId or GreekId or DanishId or
                NorwegianId or DutchId or UkEnglishId or EstonianId or LatvianId or FinnishId or
                IcelandicId or ItalianId or PolishId or SlovenianId or HebrewId or ArabicId or
                ThaiId or ChineseSimplifiedId or KoreanId or InvalidId)
            || (order.Identifier == GermanId && order.Reserved == GermanPhonebookReserved));

    /// <summary>
    /// Whether <paramref name="order"/> is admitted for user-table text indexing/collation (excludes both the
    /// catalog-only unsupported-OS sentinel <c>0x9999/0</c> and the invalid-LANGID corpus sentinel <c>0xFFFF/0</c>).
    /// </summary>
    public static bool IsUserTableSupported(TextSortOrder order) =>
        SortDescriptors.For(order, out _) is not null
        || (IsSupported(order) && order.Identifier != InvalidId);

    /// <summary>
    /// Returns the truthful coverage tier for <paramref name="order"/> matching the exact admission and override rules
    /// implemented by <see cref="LocaleTextKeys"/> and <see cref="SortDescriptors"/> (W-04/international-key-domain, H-08).
    /// </summary>
    public static LocaleTextKeyCoverage GetCoverage(TextSortOrder order)
    {
        if (SortDescriptors.For(order, out _) is not null)
        {
            return LocaleTextKeyCoverage.GeneralFullTable;
        }
        if (IsCatalogOnlyUnsupportedSentinel(order))
        {
            return LocaleTextKeyCoverage.CatalogOnlyUnsupportedSentinel;
        }
        if (!IsSupported(order))
        {
            return LocaleTextKeyCoverage.Unsupported;
        }
        if (order.Identifier == InvalidId)
        {
            return LocaleTextKeyCoverage.InvalidSentinelAsciiOnly;
        }
        if (order.Identifier == LatvianId)
        {
            return LocaleTextKeyCoverage.AsciiOnlyRecorded;
        }
        if (order.Identifier is UkEnglishId or RussianId or GreekId)
        {
            return LocaleTextKeyCoverage.GeneralLegacyFullTableRecorded;
        }
        return LocaleTextKeyCoverage.RecordedSampledNonAscii;
    }

    /// <summary>
    /// Whether <paramref name="order"/> defines explicit locale-specific weight/digraph/modifier overrides in
    /// <see cref="LocaleTextKeys"/> or French backward-secondary reversal in <see cref="TextKeys"/> (as distinct from
    /// locales whose recorded repertoire encodes identically to <see cref="SortDescriptors.GeneralLegacy"/>).
    /// </summary>
    public static bool HasExplicitWeightOverrides(TextSortOrder order) =>
        order.Version == 0
        && ((order.Identifier == GermanId && order.Reserved == GermanPhonebookReserved)
            || (order.Reserved == 0 && order.Identifier is
                FrenchId or SwedishId or CzechId or JapaneseId or SpanishId or SpanishModernId or
                TurkishId or LithuanianId or HungarianId or DanishId or NorwegianId or EstonianId or
                FinnishId or IcelandicId or PolishId or SlovenianId or ChineseSimplifiedId or KoreanId));

    /// <summary>Upper bound on payload bytes (excluding field marker) for <paramref name="units"/> key units.</summary>
    public static int MaxPayloadBytes(int units = TextKeys.MaxIndexedUnits) =>
        TextKeys.MaxPayloadBytes(SortDescriptors.GeneralLegacy, units);

    /// <summary>Upper bound on full field bytes (marker + payload) for <paramref name="units"/> key units.</summary>
    public static int MaxFieldBytesFor(int units) => 1 + MaxPayloadBytes(units);

    /// <summary>
    /// Write marker + payload for <paramref name="value"/> under <paramref name="order"/> into <paramref name="destination"/>.
    /// Returns <c>false</c> if <paramref name="order"/> or any character/digraph in the value is not recorded.
    /// </summary>
    public static bool TryEncodeField(
        TextSortOrder order,
        KeyValue value,
        bool ascending,
        Span<byte> destination,
        out int written,
        TextKeyExtent extent = TextKeyExtent.IndexedPrefix)
    {
        written = 0;
        if (value.Kind == KeyValueKind.Null)
        {
            if (destination.Length < 1)
            {
                return false;
            }
            destination[0] = ascending ? (byte)0x00 : (byte)0xFF;
            written = 1;
            return true;
        }
        if (value.Kind != KeyValueKind.Text)
        {
            return false;
        }
        return TryEncode(order, value.Text.Span, ascending, destination, out written, extent);
    }

    /// <summary>
    /// Write marker (0x7F/0x80) + collation payload for non-null <paramref name="text"/> under <paramref name="order"/>.
    /// </summary>
    public static bool TryEncode(
        TextSortOrder order,
        ReadOnlySpan<char> text,
        bool ascending,
        Span<byte> destination,
        out int written,
        TextKeyExtent extent = TextKeyExtent.IndexedPrefix) =>
        TryEncodeCore(order, text, ascending, destination, out written, extent, reverseFrenchSecondary: true);

    /// <summary>
    /// Write marker (0x7F/0x80) + collation payload with forward (unreversed) secondary weights even for French
    /// (<c>0x040C</c>), for indexed <c>LIKE '&lt;prefix&gt;*'</c> prefix matching
    /// (<c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c> <c>88d96758fb.a1</c> call 380).
    /// </summary>
    public static bool TryEncodeForwardSecondary(
        TextSortOrder order,
        ReadOnlySpan<char> text,
        bool ascending,
        Span<byte> destination,
        out int written,
        TextKeyExtent extent = TextKeyExtent.IndexedPrefix) =>
        TryEncodeCore(order, text, ascending, destination, out written, extent, reverseFrenchSecondary: false);

    private static bool TryEncodeCore(
        TextSortOrder order,
        ReadOnlySpan<char> text,
        bool ascending,
        Span<byte> destination,
        out int written,
        TextKeyExtent extent,
        bool reverseFrenchSecondary)
    {
        written = 0;
        if (SortDescriptors.For(order, out _) is { } general)
        {
            return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, general), ascending, KeyValue.OfText(text.ToArray()), out written, extent);
        }
        if (!IsCatalogSupported(order))
        {
            return false;
        }

        ReadOnlySpan<char> units = TextKeys.KeyUnits(text, extent);
        if (!ValidateAndCheck(order, units))
        {
            return false;
        }

        int needed = 1 + MaxPayloadBytes(units.Length);
        if (destination.Length >= needed)
        {
            destination[0] = ascending ? (byte)0x7F : (byte)0x80;
            int payloadLen = TextKeys.EncodeLocale(order, units, ascending, destination[1..], reverseFrenchSecondary);
            written = 1 + payloadLen;
            return true;
        }

        byte[]? rented = needed > 8192 ? System.Buffers.ArrayPool<byte>.Shared.Rent(needed) : null;
        Span<byte> scratch = rented is null ? stackalloc byte[needed] : rented.AsSpan(0, needed);
        try
        {
            scratch[0] = ascending ? (byte)0x7F : (byte)0x80;
            int actualLen = 1 + TextKeys.EncodeLocale(order, units, ascending, scratch[1..], reverseFrenchSecondary);
            if (actualLen > destination.Length)
            {
                return false;
            }
            scratch[..actualLen].CopyTo(destination);
            written = actualLen;
            return true;
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static bool IsRecordedExtendedRepertoire(char c) =>
        c is 'ä' or 'Ä' or 'ö' or 'Ö' or 'ü' or 'Ü' or 'ß' or 'é' or 'É' or 'è' or 'à' or 'œ' or 'ç' or 'č' or 'Č' or 'ř' or 'š' or 'ñ' or 'å' or 'あ' or 'ア' or 'ｱ' or '亜';

    private static bool IsRecordedGerman0407Extra(char c) =>
        c is 'ø' or 'α' or 'ά' or 'β' or 'ς' or 'σ' or 'а' or 'б' or 'в' or 'е' or 'ё' or 'я' or 'Я';

    // Exact 112 non-ASCII UTF-16 code units proved in evidence/r-sort-3/compact-accdb-to-accdb-czech,
    // evidence/r-sort-3/compact-accdb-to-accdb-german, evidence/r-sort-3/compact-accdb-to-accdb-japanese,
    // and evidence/r-sort-3/compact-accdb-to-accdb-swedish
    // (12e34cd2, 067c40ba, dabd64cc, 27de8234). Any non-ASCII unit outside the recorded sets stays refused.
    private static bool IsRecordedRSort3CorpusChar(char c) =>
        c is '\u0080' or '\u009F' or '\u00A0' or '\u00A9' or '\u00AD' or '\u00B2' or '\u00B5' or '\u00BD'
            or '\u00C5' or '\u00C6' or '\u00C9' or '\u00D6' or '\u00D8' or '\u00DC' or '\u00DF' or '\u00E5'
            or '\u00E6' or '\u00E8' or '\u00E9' or '\u00EA' or '\u00EB' or '\u00F1' or '\u00F6' or '\u00F8'
            or '\u00FC' or '\u0113' or '\u0130' or '\u0131' or '\u0132' or '\u0133' or '\u0152' or '\u0153'
            or '\u017F' or '\u01C4' or '\u01C5' or '\u01C6' or '\u0300' or '\u0301' or '\u0303' or '\u0308'
            or '\u030A' or '\u0323' or '\u0338' or '\u0345' or '\u03A9' or '\u1E9E' or '\u2003' or '\u200B'
            or '\u2028' or '\u2122' or '\u2126' or '\u212A' or '\u212B' or '\u2160' or '\u2460' or '\u3000'
            or '\u3041' or '\u3042' or '\u3044' or '\u3046' or '\u30A1' or '\u30A2' or '\u30A4' or '\u30A6'
            or '\u30FC' or '\u338F' or '\u3400' or '\u4E00' or '\u4E01' or '\u4E09' or '\u4E2D' or '\u4E8C'
            or '\u56FD' or '\u570B' or '\u6C49' or '\u6F22' or '\u9FFF' or '\uAC00' or '\uAC01' or '\uD7FF'
            or '\uD800' or '\uD834' or '\uD835' or '\uD83D' or '\uD840' or '\uDBFF' or '\uDC00' or '\uDC01'
            or '\uDD1E' or '\uDE00' or '\uDFFF' or '\uE000' or '\uF900' or '\uFB00' or '\uFB01' or '\uFB02'
            or '\uFB03' or '\uFEFF' or '\uFF11' or '\uFF21' or '\uFF22' or '\uFF23' or '\uFF41' or '\uFF42'
            or '\uFF43' or '\uFF70' or '\uFF71' or '\uFF72' or '\uFF73' or '\uFFFD' or '\uFFFE' or '\uFFFF';

    private static bool ValidateAndCheck(TextSortOrder order, ReadOnlySpan<char> units)
    {
        ushort id = order.Identifier;
        // r-sort-3b/create-lu (d4311d5e), r-sort-3b/lu-seek-ops (d2d78e1dbe.a1), r-sort-3b/locale-russian (853de104),
        // r-q66-ready-gate/schema-accept-fr-and-lu-unique-accdb (216d483f43.a1): 0x0809, 0x0419, and 0x0408 encode with
        // the full GeneralLegacy weight table and no locale overrides.
        if (id is UkEnglishId or RussianId or GreekId)
        {
            return true;
        }
        if (id == GermanId && order.Reserved == GermanPhonebookReserved)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-de-phone-accdb):
            // German Phonebook (0x00010407) admits ASCII plus recorded ä, Ä, ö, ü, ß.
            foreach (char c in units)
            {
                if (c >= 0x80 && c is not ('ä' or 'Ä' or 'ö' or 'ü' or 'ß'))
                {
                    return false;
                }
            }
            return true;
        }
        if (id == SpanishModernId)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-es-mod-accdb, after-es-mod-mdb):
            // Spanish Modern (0x0C0A) admits ASCII plus ñ, Ñ (no ch/ll digraph contractions).
            foreach (char c in units)
            {
                if (c >= 0x80 && c is not ('ñ' or 'Ñ'))
                {
                    return false;
                }
            }
            return true;
        }
        if (id == ItalianId)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-it-accdb, after-it-mdb):
            // Italian (0x0410) admits ASCII plus recorded accented vowels à, á, è, é, ò, ù with GeneralLegacy weights.
            foreach (char c in units)
            {
                if (c >= 0x80 && c is not ('à' or 'á' or 'è' or 'é' or 'ò' or 'ù'))
                {
                    return false;
                }
            }
            return true;
        }
        if (id == CzechId)
        {
            // evidence/r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-cs.accdb p45):
            // 0x0405 (1029/0) also admits 'ý' (GeneralLegacy 0x76 sec 0x0E) and 'ž' (0x79 0x05).
            // evidence/r-q85-ready-gate/locale-text-keys-french-spanish-danish-czech-accdb (8f142b2930.a1 pCs q85-loc-cs.accdb p45):
            // 0x0405 (1029/0) also admits 'ť' (GeneralLegacy 0x6D sec 0x14; "žluť" = 7F 79 05 5E 6F 6D 01 02 02 02 14 00).
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-cs-mdb):
            // 0x0405 (1029/0) also admits 'ě' (0x51 sec 0x14) and 'ů' (0x6F sec 0x1A) with GeneralLegacy weights.
            foreach (char c in units)
            {
                if (c >= 0x80 && !(IsRecordedExtendedRepertoire(c) || IsRecordedRSort3CorpusChar(c) || c is 'ý' or 'ž' or 'ť' or 'ě' or 'ů'))
                {
                    return false;
                }
            }
            return true;
        }
        if (id is GermanId or SwedishId or JapaneseId)
        {
            // evidence/r-q95-ready-gate/sort-nonlatin-locales-and-kana-accents-accdb-mdb (a8bbf5906f.a1 after-japanese):
            // 0x0411 (1041/0) also encodes recorded katakana/hiragana 'か', 'が', 'カ', 'ｶ' (and their prolonged-mark forms) with GeneralLegacy weights.
            foreach (char c in units)
            {
                if (c >= 0x80 && !(IsRecordedExtendedRepertoire(c) || IsRecordedRSort3CorpusChar(c)
                    || (id == GermanId && IsRecordedGerman0407Extra(c))
                    || (id == JapaneseId && c is 'か' or 'が' or 'カ' or 'ｶ')))
                {
                    return false;
                }
            }
            return true;
        }
        bool isFullLocale = id is FrenchId or SpanishId;
        if (isFullLocale)
        {
            foreach (char c in units)
            {
                // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 call 370):
                // French 0x040C also admits 'æ' (GeneralLegacy expansion to 'ae').
                if (c >= 0x80 && !(IsRecordedExtendedRepertoire(c) || c is 'á' or 'Á' or 'ô' or 'Ô' or 'ë' or 'Ë' || (id == FrenchId && c is 'ê' or 'æ')))
                {
                    return false;
                }
            }
            return true;
        }
        if (id == DanishId)
        {
            foreach (char c in units)
            {
                if (c >= 0x80 && c is not ('æ' or 'Æ' or 'ä' or 'Ä' or 'å' or 'Å' or 'ø' or 'Ø' or 'ö' or 'Ö' or 'ü' or 'Ü' or 'ß'
                    or 'α' or 'ά' or 'β' or 'ς' or 'σ' or 'а' or 'б' or 'в' or 'е' or 'ё' or 'я' or 'Я'))
                {
                    return false;
                }
            }
            return true;
        }
        if (id == NorwegianId)
        {
            foreach (char c in units)
            {
                if (c >= 0x80 && c is not ('æ' or 'Æ' or 'ø' or 'Ø' or 'å' or 'Å'))
                {
                    return false;
                }
            }
            return true;
        }

        if (id == PolishId)
        {
            // evidence/r-q73-lab-ready-gate/textkeys-general-modifier-prolonged-and-polish-accdb-mdb (r-q73-q2.a1 after-polish-close p45/p46) &
            // evidence/r-q95-ready-gate/sort-nonlatin-locales-and-kana-accents-accdb-mdb (a8bbf5906f.a1 after-polish):
            // 0x0415 (1045/0) admits the recorded Polish letters and leaves unrecorded diacritics (e.g. 'Ę', 'Ń', 'Ś', 'Ź') refused.
            foreach (char c in units)
            {
                if (c >= 0x80 && c is not ('ą' or 'Ą' or 'ć' or 'Ć' or 'ę' or 'ł' or 'Ł' or 'ń' or 'ó' or 'ś' or 'ź' or 'ż' or 'Ż'))
                {
                    return false;
                }
            }
            return true;
        }
        if (id == KoreanId)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 after-ko-accdb p7/p45,
            // after-ko-mdb p7/p22): Korean 0x0412 reorders Hangul before Latin (+0x72 shift on ASCII letters).
            // Admit only the exact characters witnessed on page 7 (MSysObjects) and page 45/22 (IX_W):
            // recorded ASCII letters (a,b,c,d,e,g,h,i,j,l,m,n,o,p,q,r,s,t,u,x,y), '_', and Hangul 가, 나, 다, 하.
            foreach (char c in units)
            {
                if (!IsRecordedKoreanChar(c))
                {
                    return false;
                }
            }
            return true;
        }
        // r-q60 / r-q62 / r-q75 / r-q101 recorded single-token and ASCII locales keep strict refusal guards for unrecorded sequences.
        for (int i = 0; i < units.Length; i++)
        {
            char c = units[i];
            if (c >= 0x80)
            {
                // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1):
                // Finnish 0x040B (after-fi-accdb, after-fi-mdb, after-cmp-fi),
                // Slovenian 0x0424 (after-sl-accdb, after-sl-mdb, after-cmp-sl, after-cmp-sl-mdb),
                // Hebrew 0x040D (after-he-accdb, after-he-mdb, after-cmp-he),
                // Arabic 0x0401 (after-ar-accdb, after-ar-mdb),
                // Thai 0x041E (after-th-accdb, after-th-mdb),
                // Chinese Simplified 0x0804 (after-zh-accdb, after-zh-mdb).
                if (id == FinnishId && c is 'å' or 'ä' or 'ö' or 'ü' or 'č' or 'š' or 'ž' or 'א' or 'ב' or 'ת')
                {
                    continue;
                }
                if (id == SlovenianId && c is 'č' or 'š' or 'ž' or 'å' or 'ä' or 'ö' or 'א' or 'ב' or 'ת')
                {
                    continue;
                }
                if (id == HebrewId && c is 'א' or 'ב' or 'ג' or 'ת' or 'å' or 'ä' or 'ö' or 'č' or 'š' or 'ž')
                {
                    continue;
                }
                if (id == ArabicId && c is 'ا' or 'ب' or 'ت' or 'ي')
                {
                    continue;
                }
                if (id == ThaiId && c is 'ก' or 'ข' or 'ค' or 'ฮ')
                {
                    continue;
                }
                if (id == ChineseSimplifiedId && c is '一' or '中' or '国' or '人')
                {
                    continue;
                }
                // r-q66-ready-gate/schema-accept-fr-and-lu-unique-accdb (216d483f43.a1 calls 80-81): 'æ' expands to 'ae' (4A 51).
                if (id == LithuanianId && c is 'ą' or 'č' or 'š' or 'æ')
                {
                    continue;
                }
                // r-q75-lab-ready-gate/non-english-collations-keys-accdb (7c93677578.a1 after-tr-close page 45) &
                // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-tr.accdb page 45):
                // Turkish 0x041F admits lower and upper diacritics Ç/ç, Ğ/ğ, İ/ı, Ö/ö, Ş/ş, Ü/ü.
                if (id == TurkishId && c is 'ç' or 'Ç' or 'ğ' or 'Ğ' or 'ı' or 'İ' or 'ö' or 'Ö' or 'ş' or 'Ş' or 'ü' or 'Ü')
                {
                    continue;
                }
                // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-et.accdb page 45):
                // Estonian 0x0425 admits recorded Estonian diacritics; unrecorded non-ASCII remains refused.
                if (id == EstonianId && c is 'š' or 'Š' or 'ž' or 'Ž' or 'õ' or 'Õ' or 'ä' or 'Ä' or 'ö' or 'Ö' or 'ü' or 'Ü')
                {
                    continue;
                }
                // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1):
                // Hungarian 0x040E (after-hu-accdb, after-hu-mdb), Icelandic 0x040F (after-is-mdb), Dutch 0x0413 (after-nl-accdb, after-nl-mdb).
                if (id == HungarianId && c is 'á' or 'ó' or 'ö' or 'ő' or 'ú' or 'ü' or 'ű')
                {
                    continue;
                }
                if (id == IcelandicId && c is 'ð' or 'þ' or 'æ' or 'ö')
                {
                    continue;
                }
                if (id == DutchId && c is 'ĳ' or 'ë')
                {
                    continue;
                }
                return false;
            }
            if (id == HungarianId && i + 1 < units.Length)
            {
                // Refuse unrecorded Hungarian geminate (doubled) contractions such as ccs/Ccs/ddz/ddzs/ggy/lly/nny/ssz/tty/zzs.
                if (i + 2 < units.Length
                    && char.ToUpperInvariant(c) == char.ToUpperInvariant(units[i + 1])
                    && IsHungarianDigraphStart(units[i + 1], units[i + 2]))
                {
                    return false;
                }
                if (c == 'd' && units[i + 1] == 'z' && i + 2 < units.Length)
                {
                    if (units[i + 2] == 's')
                    {
                        // Refuse unrecorded overlapping boundary after dzs (e.g. dzsz).
                        if (i + 3 < units.Length && IsHungarianDigraphStart(units[i + 2], units[i + 3]))
                        {
                            return false;
                        }
                        i += 2;
                        continue;
                    }
                    if (units[i + 2] == 'S')
                    {
                        return false;
                    }
                }
                if ((c == 'c' && units[i + 1] == 's')
                    || (c == 'd' && units[i + 1] == 'z')
                    || (c == 'g' && units[i + 1] == 'y')
                    || (c == 'l' && units[i + 1] == 'y')
                    || (c == 'n' && units[i + 1] == 'y')
                    || (c == 's' && units[i + 1] == 'z')
                    || ((c is 't' or 'T') && units[i + 1] == 'y')
                    || (c == 'z' && units[i + 1] == 's'))
                {
                    // Refuse unrecorded overlapping digraph boundaries such as csz, szs, szS.
                    if (i + 2 < units.Length && IsHungarianDigraphStart(units[i + 1], units[i + 2]))
                    {
                        return false;
                    }
                    i++;
                    continue;
                }
                if (IsHungarianDigraphStart(c, units[i + 1]))
                {
                    return false;
                }
            }
        }
        return true;
    }

    internal static bool TryGetModifierOverride(TextSortOrder order, char c, out byte modifier)
    {
        // evidence/r-sort-3/compact-accdb-to-accdb-czech (12e34cd2): U+0308 alone encodes as 7F 01 03 00 and o+U+0308 as 7F 64 01 05 00.
        if (order.Identifier == CzechId && c == '\u0308')
        {
            modifier = 0x03;
            return true;
        }
        modifier = 0;
        return false;
    }

    /// <summary>
    /// If <paramref name="order"/> overrides the character or digraph at <paramref name="index"/>, returns the
    /// number of UTF-16 code units consumed by that override and its positional offset advance (<see cref="OverrideWeight.SecondaryCount"/>).
    /// </summary>
    public static bool TryGetOverrideAdvance(TextSortOrder order, ReadOnlySpan<char> units, int index, out int advanceChars, out int offsetAdvance)
    {
        if (TryGetOverride(order, units, index, out OverrideWeight weight))
        {
            advanceChars = weight.AdvanceChars;
            offsetAdvance = weight.SecondaryCount;
            return true;
        }
        advanceChars = 0;
        offsetAdvance = 0;
        return false;
    }

    // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-da/nb/cs/es.accdb page 45):
    // ASCII digraph contractions apply only to xy, Xy, and XY; lowercase+uppercase (xY) never contracts.
    private static bool IsDigraphCaseMatch(char first, char second, char lo1, char hi1, char lo2, char hi2) =>
        (first == lo1 && second == lo2) || (first == hi1 && (second == lo2 || second == hi2));

    internal static bool TryGetOverride(TextSortOrder order, ReadOnlySpan<char> units, int index, out OverrideWeight weight)
    {
        char c = units[index];
        ushort id = order.Identifier;

        if (id == SwedishId)
        {
            // r-q53-conv-abspos-subq-loc/createdb-swedish-041d-*, r-q63-ready-gate/sort-non-general-collation-keys-accdb (sv-041D),
            // and r-sort-3/compact-accdb-to-accdb-swedish (27de8234):
            // w/W -> 71 (sec 03), ü/Ü -> 76 (sec 7B), å/Å -> 79 05, ä/Ä -> 79 07, ö/Ö -> 79 08, ø/Ø -> 79 08 (sec 1E).
            switch (c)
            {
                case 'w' or 'W': weight = new OverrideWeight(0x71, 0x00, 1, 0x03, 1); return true;
                case 'ü' or 'Ü': weight = new OverrideWeight(0x76, 0x00, 1, 0x7B, 1); return true;
                case 'å' or 'Å': weight = new OverrideWeight(0x79, 0x05, 2, 0x02, 1); return true;
                case 'ä' or 'Ä': weight = new OverrideWeight(0x79, 0x07, 2, 0x02, 1); return true;
                case 'ö' or 'Ö': weight = new OverrideWeight(0x79, 0x08, 2, 0x02, 1); return true;
                case 'ø' or 'Ø': weight = new OverrideWeight(0x79, 0x08, 2, 0x1E, 1); return true;
            }
        }
        else if (id == DanishId)
        {
            // r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1.json q67-loc-0406 g06/o06),
            // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-da.accdb page 45):
            // u < ue < ü < z < ä < ø < ö < å < aa < Greek < Cyrillic; å (sec 02) != aa (sec 03); aA does not contract.
            if (index + 1 < units.Length && IsDigraphCaseMatch(c, units[index + 1], 'a', 'A', 'a', 'A'))
            {
                weight = new OverrideWeight(0x79, 0x09, 2, 0x03, 2);
                return true;
            }
            switch (c)
            {
                case 'ü' or 'Ü': weight = new OverrideWeight(0x76, 0x00, 1, 0x7B, 1); return true;
                case 'æ' or 'Æ': weight = new OverrideWeight(0x79, 0x04, 2, 0x02, 1); return true;
                case 'ä' or 'Ä': weight = new OverrideWeight(0x79, 0x04, 2, 0x13, 1); return true;
                case 'ø' or 'Ø': weight = new OverrideWeight(0x79, 0x06, 2, 0x02, 1); return true;
                case 'ö' or 'Ö': weight = new OverrideWeight(0x79, 0x06, 2, 0x13, 1); return true;
                case 'å' or 'Å': weight = new OverrideWeight(0x79, 0x09, 2, 0x02, 1); return true;
            }
        }
        else if (id == NorwegianId)
        {
            // r-q67-ready-gate/sort3-np-and-delete-burst-accdb (ed7353154e.a1.json q67-no-0414 p45),
            // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-nb.accdb page 45):
            // æ/Æ -> 79 04, ø/Ø -> 79 06, å/Å -> 79 09 (sec 02), aa/Aa/AA -> 79 09 (sec 03); aA does not contract.
            if (index + 1 < units.Length && IsDigraphCaseMatch(c, units[index + 1], 'a', 'A', 'a', 'A'))
            {
                weight = new OverrideWeight(0x79, 0x09, 2, 0x03, 2);
                return true;
            }
            switch (c)
            {
                case 'æ' or 'Æ': weight = new OverrideWeight(0x79, 0x04, 2, 0x02, 1); return true;
                case 'ø' or 'Ø': weight = new OverrideWeight(0x79, 0x06, 2, 0x02, 1); return true;
                case 'å' or 'Å': weight = new OverrideWeight(0x79, 0x09, 2, 0x02, 1); return true;
            }
        }
        else if (id == CzechId)
        {
            // r-q60-ready-gate, r-q61-ready-gate (384812b39c.a1 cz-1250-128), r-q63-ready-gate (0185fad55b.a1 cz-0405),
            // r-sort-3/compact-accdb-to-accdb-czech (12e34cd2), and
            // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-cs.accdb page 45):
            // ch/Ch/CH -> 58 03 (cH does not contract), č/Č -> 4E 03, ř -> 6A 04, š -> 6C 07, ž -> 79 05,
            // ë -> 51 sec 05, İ -> 59 sec 04, Ǆ/ǅ/ǆ -> 4F 79 05 (2 placeholders), ä/ö/ü -> GeneralLegacy primary with sec 0x05.
            if (index + 1 < units.Length && IsDigraphCaseMatch(c, units[index + 1], 'c', 'C', 'h', 'H'))
            {
                weight = new OverrideWeight(0x58, 0x03, 2, 0x02, 2);
                return true;
            }
            switch (c)
            {
                case 'č' or 'Č': weight = new OverrideWeight(0x4E, 0x03, 2, 0x02, 1); return true;
                case 'ř': weight = new OverrideWeight(0x6A, 0x04, 2, 0x02, 1); return true;
                case 'š': weight = new OverrideWeight(0x6C, 0x07, 2, 0x02, 1); return true;
                case 'ž': weight = new OverrideWeight(0x79, 0x05, 2, 0x02, 1); return true;
                case 'ä' or 'Ä': weight = new OverrideWeight(0x4A, 0x00, 1, 0x05, 1); return true;
                case 'ë': weight = new OverrideWeight(0x51, 0x00, 1, 0x05, 1); return true;
                case 'İ': weight = new OverrideWeight(0x59, 0x00, 1, 0x04, 1); return true;
                case 'ö' or 'Ö': weight = new OverrideWeight(0x64, 0x00, 1, 0x05, 1); return true;
                case 'ü' or 'Ü': weight = new OverrideWeight(0x6F, 0x00, 1, 0x05, 1); return true;
                case 'Ǆ' or 'ǅ' or 'ǆ': weight = new OverrideWeight(0x4F, 0x79, 3, 0x02, 1, Primary2: 0x05, SecondaryCount: 2); return true;
            }
        }
        else if (id == SpanishId)
        {
            // r-q51-codecs-props-compact/locale-create-spanish-*, r-q63-ready-gate (0185fad55b.a1 es-040A),
            // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-es.accdb page 45):
            // ch/Ch/CH -> 4E 04 (cH does not contract), ll/Ll/LL -> 5F 04 (lL does not contract), ñ -> 63 04.
            if (index + 1 < units.Length && IsDigraphCaseMatch(c, units[index + 1], 'c', 'C', 'h', 'H'))
            {
                weight = new OverrideWeight(0x4E, 0x04, 2, 0x02, 2);
                return true;
            }
            if (index + 1 < units.Length && IsDigraphCaseMatch(c, units[index + 1], 'l', 'L', 'l', 'L'))
            {
                weight = new OverrideWeight(0x5F, 0x04, 2, 0x02, 2);
                return true;
            }
            if (c == 'ñ')
            {
                weight = new OverrideWeight(0x63, 0x04, 2, 0x02, 1);
                return true;
            }
        }
        else if (id == JapaneseId)
        {
            // r-q61-ready-gate (384812b39c.a1 jp-932-128), r-q63-ready-gate (0185fad55b.a1 jp-0411),
            // and r-sort-3/compact-accdb-to-accdb-japanese (dabd64cc):
            switch (c)
            {
                case '亜': weight = new OverrideWeight(0x81, 0x08, 2, 0x02, 1); return true;
                case '一': weight = new OverrideWeight(0x81, 0x56, 2, 0x02, 1); return true;
                case '漢': weight = new OverrideWeight(0x82, 0xB6, 2, 0x02, 1); return true;
                case '国': weight = new OverrideWeight(0x84, 0xDC, 2, 0x02, 1); return true;
                case '三': weight = new OverrideWeight(0x85, 0x61, 2, 0x02, 1); return true;
                case '中': weight = new OverrideWeight(0x88, 0xBA, 2, 0x02, 1); return true;
                case '丁': weight = new OverrideWeight(0x88, 0xD1, 2, 0x02, 1); return true;
                case '二': weight = new OverrideWeight(0x89, 0xF6, 2, 0x02, 1); return true;
                case '國': weight = new OverrideWeight(0x8F, 0x47, 2, 0x02, 1); return true;
                case '豈': weight = new OverrideWeight(0x98, 0x6A, 2, 0x02, 1); return true;
            }
        }
        else if (id == TurkishId)
        {
            // r-q60-ready-gate, r-q75-lab-ready-gate (7c93677578.a1 after-tr-close page 45),
            // r-q77-lab-ready-gate (ee68f07012.a1 q77-tr.accdb after-tr-close page 45):
            // ç/Ç -> 4E 03, ğ/Ğ -> 56 02, I/ı -> 58 06, İ -> 59, ö/Ö -> 65 02, ş/Ş -> 6C 07, ü/Ü -> 70 03 (sec 0x02).
            switch (c)
            {
                case 'ç' or 'Ç': weight = new OverrideWeight(0x4E, 0x03, 2, 0x02, 1); return true;
                case 'ğ' or 'Ğ': weight = new OverrideWeight(0x56, 0x02, 2, 0x02, 1); return true;
                case 'I' or 'ı': weight = new OverrideWeight(0x58, 0x06, 2, 0x02, 1); return true;
                case 'İ': weight = new OverrideWeight(0x59, 0x00, 1, 0x02, 1); return true;
                case 'ö' or 'Ö': weight = new OverrideWeight(0x65, 0x02, 2, 0x02, 1); return true;
                case 'ş' or 'Ş': weight = new OverrideWeight(0x6C, 0x07, 2, 0x02, 1); return true;
                case 'ü' or 'Ü': weight = new OverrideWeight(0x70, 0x03, 2, 0x02, 1); return true;
            }
        }
        else if (id == EstonianId)
        {
            // r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations (ee68f07012.a1 q77-et.accdb after-et-close page 45):
            // š/Š -> 6C 06, z/Z -> 6C 07, ž/Ž -> 6C 08, v/V -> 70 03 (sec 02), w/W -> 70 03 (sec 03),
            // õ/Õ -> 71, ä/Ä -> 72 02, ö/Ö -> 73, ü/Ü -> 74 02 (all sec 0x02 except w/W).
            switch (c)
            {
                case 'š' or 'Š': weight = new OverrideWeight(0x6C, 0x06, 2, 0x02, 1); return true;
                case 'z' or 'Z': weight = new OverrideWeight(0x6C, 0x07, 2, 0x02, 1); return true;
                case 'ž' or 'Ž': weight = new OverrideWeight(0x6C, 0x08, 2, 0x02, 1); return true;
                case 'v' or 'V': weight = new OverrideWeight(0x70, 0x03, 2, 0x02, 1); return true;
                case 'w' or 'W': weight = new OverrideWeight(0x70, 0x03, 2, 0x03, 1); return true;
                case 'õ' or 'Õ': weight = new OverrideWeight(0x71, 0x00, 1, 0x02, 1); return true;
                case 'ä' or 'Ä': weight = new OverrideWeight(0x72, 0x02, 2, 0x02, 1); return true;
                case 'ö' or 'Ö': weight = new OverrideWeight(0x73, 0x00, 1, 0x02, 1); return true;
                case 'ü' or 'Ü': weight = new OverrideWeight(0x74, 0x02, 2, 0x02, 1); return true;
            }
        }
        else if (id == LithuanianId)
        {
            // r-q60-ready-gate: 'y' -> 5A 02.
            // r-q65-ready-gate/lithuanian-collation-like-order-and-czech-compact-accdb (61637487c6.a1 q65-lt.accdb p46):
            // 'ą' -> 4A (sec 0F), while 'č' (4D sec 14) and 'š' (6B sec 14) follow GeneralLegacy.
            switch (c)
            {
                case 'y' or 'Y': weight = new OverrideWeight(0x5A, 0x02, 2, 0x02, 1); return true;
                case 'ą': weight = new OverrideWeight(0x4A, 0x00, 1, 0x0F, 1); return true;
            }
        }
        else if (id == PolishId)
        {
            // evidence/r-q73-lab-ready-gate/textkeys-general-modifier-prolonged-and-polish-accdb-mdb (r-q73-q2.a1 after-polish-close p45/p46) &
            // evidence/r-q95-ready-gate/sort-nonlatin-locales-and-kana-accents-accdb-mdb (a8bbf5906f.a1 after-polish):
            // ą/Ą -> 4B 03, ć/Ć -> 4E 02, ę -> 52 02, ł/Ł -> 5F 05, ń -> 63 03, ó -> 65 02, ś -> 6C 07, ź -> 79 03, ż/Ż -> 79 04 (all sec 0x02; ch/cz stay two Latin letters).
            switch (c)
            {
                case 'ą' or 'Ą': weight = new OverrideWeight(0x4B, 0x03, 2, 0x02, 1); return true;
                case 'ć' or 'Ć': weight = new OverrideWeight(0x4E, 0x02, 2, 0x02, 1); return true;
                case 'ę': weight = new OverrideWeight(0x52, 0x02, 2, 0x02, 1); return true;
                case 'ł' or 'Ł': weight = new OverrideWeight(0x5F, 0x05, 2, 0x02, 1); return true;
                case 'ń': weight = new OverrideWeight(0x63, 0x03, 2, 0x02, 1); return true;
                case 'ó': weight = new OverrideWeight(0x65, 0x02, 2, 0x02, 1); return true;
                case 'ś': weight = new OverrideWeight(0x6C, 0x07, 2, 0x02, 1); return true;
                case 'ź': weight = new OverrideWeight(0x79, 0x03, 2, 0x02, 1); return true;
                case 'ż' or 'Ż': weight = new OverrideWeight(0x79, 0x04, 2, 0x02, 1); return true;
            }
        }
        else if (id == GermanId && order.Reserved == GermanPhonebookReserved)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-de-phone-accdb):
            // German Phonebook (0x00010407 -> Identifier=0x0407, Reserved=1, Version=0): ä/Ä -> ae (4A 51), ö -> oe (64 51), ü -> ue (6F 51).
            switch (c)
            {
                case 'ä' or 'Ä': weight = new OverrideWeight(0x4A, 0x51, 2, 0x02, 1, SecondaryCount: 2); return true;
                case 'ö': weight = new OverrideWeight(0x64, 0x51, 2, 0x02, 1, SecondaryCount: 2); return true;
                case 'ü': weight = new OverrideWeight(0x6F, 0x51, 2, 0x02, 1, SecondaryCount: 2); return true;
            }
        }
        else if (id == SpanishModernId)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-es-mod-accdb, after-es-mod-mdb):
            // Spanish Modern (0x0C0A): ñ/Ñ -> 63 04 (sec 02); ch and ll do NOT contract.
            if (c is 'ñ' or 'Ñ')
            {
                weight = new OverrideWeight(0x63, 0x04, 2, 0x02, 1);
                return true;
            }
        }
        else if (id == IcelandicId)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-is-mdb):
            // Icelandic (0x040F): ð -> 50 02, þ -> 79 03, æ -> 79 04, ö -> 79 05 (all sec 02).
            switch (c)
            {
                case 'ð': weight = new OverrideWeight(0x50, 0x02, 2, 0x02, 1); return true;
                case 'þ': weight = new OverrideWeight(0x79, 0x03, 2, 0x02, 1); return true;
                case 'æ': weight = new OverrideWeight(0x79, 0x04, 2, 0x02, 1); return true;
                case 'ö': weight = new OverrideWeight(0x79, 0x05, 2, 0x02, 1); return true;
            }
        }
        else if (id == HungarianId)
        {
            // r-q62-ready-gate ('ty'/'Ty' -> 6E 06) and
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-hu-accdb, after-hu-mdb):
            // dzs -> 50 05, cs -> 4E 05, dz -> 50 03, gy -> 56 03, ly -> 5F 05, ny -> 63 06, sz -> 6C 08, ty/Ty -> 6E 06, zs -> 79 09;
            // ö -> 65 02 (sec 02), ő -> 65 02 (sec 1B), ü -> 70 03 (sec 02), ű -> 70 03 (sec 1B).
            if (c == 'd' && index + 2 < units.Length && units[index + 1] == 'z' && units[index + 2] == 's')
            {
                weight = new OverrideWeight(0x50, 0x05, 2, 0x02, 3);
                return true;
            }
            if (index + 1 < units.Length)
            {
                char n = units[index + 1];
                if (c == 'c' && n == 's') { weight = new OverrideWeight(0x4E, 0x05, 2, 0x02, 2); return true; }
                if (c == 'd' && n == 'z') { weight = new OverrideWeight(0x50, 0x03, 2, 0x02, 2); return true; }
                if (c == 'g' && n == 'y') { weight = new OverrideWeight(0x56, 0x03, 2, 0x02, 2); return true; }
                if (c == 'l' && n == 'y') { weight = new OverrideWeight(0x5F, 0x05, 2, 0x02, 2); return true; }
                if (c == 'n' && n == 'y') { weight = new OverrideWeight(0x63, 0x06, 2, 0x02, 2); return true; }
                if (c == 's' && n == 'z') { weight = new OverrideWeight(0x6C, 0x08, 2, 0x02, 2); return true; }
                if ((c is 't' or 'T') && n == 'y') { weight = new OverrideWeight(0x6E, 0x06, 2, 0x02, 2); return true; }
                if (c == 'z' && n == 's') { weight = new OverrideWeight(0x79, 0x09, 2, 0x02, 2); return true; }
            }
            switch (c)
            {
                case 'ö': weight = new OverrideWeight(0x65, 0x02, 2, 0x02, 1); return true;
                case 'ő': weight = new OverrideWeight(0x65, 0x02, 2, 0x1B, 1); return true;
                case 'ü': weight = new OverrideWeight(0x70, 0x03, 2, 0x02, 1); return true;
                case 'ű': weight = new OverrideWeight(0x70, 0x03, 2, 0x1B, 1); return true;
            }
        }

        else if (id == FinnishId)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 after-fi-accdb p45,
            // after-fi-mdb p22, after-cmp-fi p44):
            // w/W -> 71 (sec 03), ü -> 76 (sec 7B), å -> 79 05, ä -> 79 07, ö -> 79 08 (sec 02).
            switch (c)
            {
                case 'w' or 'W': weight = new OverrideWeight(0x71, 0x00, 1, 0x03, 1); return true;
                case 'ü': weight = new OverrideWeight(0x76, 0x00, 1, 0x7B, 1); return true;
                case 'å': weight = new OverrideWeight(0x79, 0x05, 2, 0x02, 1); return true;
                case 'ä': weight = new OverrideWeight(0x79, 0x07, 2, 0x02, 1); return true;
                case 'ö': weight = new OverrideWeight(0x79, 0x08, 2, 0x02, 1); return true;
            }
        }
        else if (id == SlovenianId)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 after-sl-accdb p45,
            // after-sl-mdb p22, after-cmp-sl p44, after-cmp-sl-mdb p21):
            // č -> 4E 0F, š -> 6C 07, ž -> 79 04 (all sec 02).
            switch (c)
            {
                case 'č': weight = new OverrideWeight(0x4E, 0x0F, 2, 0x02, 1); return true;
                case 'š': weight = new OverrideWeight(0x6C, 0x07, 2, 0x02, 1); return true;
                case 'ž': weight = new OverrideWeight(0x79, 0x04, 2, 0x02, 1); return true;
            }
        }
        else if (id == ChineseSimplifiedId)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 after-zh-accdb p45,
            // after-zh-mdb p22): Pinyin order 国 (94 CA) < 人 (B4 C2) < 一 (C8 B5) < 中 (D1 D8).
            switch (c)
            {
                case '国': weight = new OverrideWeight(0x94, 0xCA, 2, 0x02, 1); return true;
                case '人': weight = new OverrideWeight(0xB4, 0xC2, 2, 0x02, 1); return true;
                case '一': weight = new OverrideWeight(0xC8, 0xB5, 2, 0x02, 1); return true;
                case '中': weight = new OverrideWeight(0xD1, 0xD8, 2, 0x02, 1); return true;
            }
        }
        else if (id == KoreanId)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 after-ko-accdb p7/p45,
            // after-ko-mdb p7/p22): Hangul sorts before Latin (가 4A 03 < 나 4E A8 < 다 51 04 < 하 74 71 < a BC);
            // recorded Latin letters shift +0x72 above GeneralLegacy primary weights while '_' stays 2B 03.
            switch (c)
            {
                case '가': weight = new OverrideWeight(0x4A, 0x03, 2, 0x02, 1); return true;
                case '나': weight = new OverrideWeight(0x4E, 0xA8, 2, 0x02, 1); return true;
                case '다': weight = new OverrideWeight(0x51, 0x04, 2, 0x02, 1); return true;
                case '하': weight = new OverrideWeight(0x74, 0x71, 2, 0x02, 1); return true;
                case 'a' or 'A': weight = new OverrideWeight(0xBC, 0x00, 1, 0x02, 1); return true;
                case 'b' or 'B': weight = new OverrideWeight(0xBE, 0x00, 1, 0x02, 1); return true;
                case 'c' or 'C': weight = new OverrideWeight(0xBF, 0x00, 1, 0x02, 1); return true;
                case 'd' or 'D': weight = new OverrideWeight(0xC1, 0x00, 1, 0x02, 1); return true;
                case 'e' or 'E': weight = new OverrideWeight(0xC3, 0x00, 1, 0x02, 1); return true;
                case 'g' or 'G': weight = new OverrideWeight(0xC7, 0x00, 1, 0x02, 1); return true;
                case 'h' or 'H': weight = new OverrideWeight(0xC9, 0x00, 1, 0x02, 1); return true;
                case 'i' or 'I': weight = new OverrideWeight(0xCB, 0x00, 1, 0x02, 1); return true;
                case 'j' or 'J': weight = new OverrideWeight(0xCD, 0x00, 1, 0x02, 1); return true;
                case 'l' or 'L': weight = new OverrideWeight(0xD0, 0x00, 1, 0x02, 1); return true;
                case 'm' or 'M': weight = new OverrideWeight(0xD2, 0x00, 1, 0x02, 1); return true;
                case 'n' or 'N': weight = new OverrideWeight(0xD4, 0x00, 1, 0x02, 1); return true;
                case 'o' or 'O': weight = new OverrideWeight(0xD6, 0x00, 1, 0x02, 1); return true;
                case 'p' or 'P': weight = new OverrideWeight(0xD8, 0x00, 1, 0x02, 1); return true;
                case 'q' or 'Q': weight = new OverrideWeight(0xDA, 0x00, 1, 0x02, 1); return true;
                case 'r' or 'R': weight = new OverrideWeight(0xDB, 0x00, 1, 0x02, 1); return true;
                case 's' or 'S': weight = new OverrideWeight(0xDD, 0x00, 1, 0x02, 1); return true;
                case 't' or 'T': weight = new OverrideWeight(0xDF, 0x00, 1, 0x02, 1); return true;
                case 'u' or 'U': weight = new OverrideWeight(0xE1, 0x00, 1, 0x02, 1); return true;
                case 'x' or 'X': weight = new OverrideWeight(0xE7, 0x00, 1, 0x02, 1); return true;
                case 'y' or 'Y': weight = new OverrideWeight(0xE8, 0x00, 1, 0x02, 1); return true;
            }
        }

        weight = default;
        return false;
    }

    private static bool IsHungarianDigraphStart(char a, char b)
    {
        char u1 = char.ToUpperInvariant(a);
        char u2 = char.ToUpperInvariant(b);
        return (u1 == 'T' && u2 == 'Y')
            || (u1 == 'C' && u2 == 'S')
            || (u1 == 'D' && u2 == 'Z')
            || (u1 == 'G' && u2 == 'Y')
            || (u1 == 'L' && u2 == 'Y')
            || (u1 == 'N' && u2 == 'Y')
            || (u1 == 'S' && u2 == 'Z')
            || (u1 == 'Z' && u2 == 'S');
    }

    /// <summary>
    /// Compares two ASCII <c>[A-Za-z_]</c> names under Korean (<c>0x0412</c>) strictly when their comparison
    /// separates on recorded Korean characters (<see cref="IsRecordedKoreanChar"/>) before reaching any unwitnessed
    /// letter (<c>f, k, v, w, z</c>) or digit (e.g. <c>IX_W</c> vs <c>PK_T</c> separates at <c>'I'</c> <c>0xCB</c>
    /// vs <c>'P'</c> <c>0xD8</c>; <c>evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb</c>
    /// <c>6c8cade405.a1</c> <c>after-ko-accdb</c> p7/p42, <c>after-ko-mdb</c> p7/p19). Returns <c>false</c> when the
    /// comparison reaches any unrecorded character so callers fail closed.
    /// </summary>
    public static bool TryCompareRecordedKoreanPrefix(ReadOnlySpan<char> left, ReadOnlySpan<char> right, out int comparison)
    {
        comparison = 0;
        var ko = new TextSortOrder(KoreanId, 0, 0);
        int minLen = Math.Min(left.Length, right.Length);
        Span<byte> bufA = stackalloc byte[16];
        Span<byte> bufB = stackalloc byte[16];
        for (int i = 0; i < minLen; i++)
        {
            char a = left[i];
            char b = right[i];
            if (!IsRecordedKoreanChar(a) || !IsRecordedKoreanChar(b))
            {
                return false;
            }
            if (!TryEncode(ko, left.Slice(i, 1), ascending: true, bufA, out int lenA, TextKeyExtent.IndexedPrefix)
                || !TryEncode(ko, right.Slice(i, 1), ascending: true, bufB, out int lenB, TextKeyExtent.IndexedPrefix))
            {
                return false;
            }
            int cmp = bufA[..lenA].SequenceCompareTo(bufB[..lenB]);
            if (cmp != 0)
            {
                comparison = cmp;
                return true;
            }
        }
        if (left.Length == right.Length)
        {
            comparison = 0;
            return true;
        }
        char next = left.Length > right.Length ? left[minLen] : right[minLen];
        if (!IsRecordedKoreanChar(next))
        {
            return false;
        }
        comparison = left.Length.CompareTo(right.Length);
        return true;
    }

    private static bool IsRecordedKoreanChar(char c) =>
        c is '가' or '나' or '다' or '하' or '_'
            or 'a' or 'A' or 'b' or 'B' or 'c' or 'C' or 'd' or 'D' or 'e' or 'E'
            or 'g' or 'G' or 'h' or 'H' or 'i' or 'I' or 'j' or 'J' or 'l' or 'L'
            or 'm' or 'M' or 'n' or 'N' or 'o' or 'O' or 'p' or 'P' or 'q' or 'Q'
            or 'r' or 'R' or 's' or 'S' or 't' or 'T' or 'u' or 'U' or 'x' or 'X'
            or 'y' or 'Y';

    /// <summary>
    /// Whether <paramref name="order"/> can encode ASCII catalog keys (<c>MSysObjects.ParentIdName</c>, logical index
    /// name ordering): includes <see cref="IsSupported"/> plus the unsupported-OS-locale sentinel <c>0x9999/0</c>
    /// (<c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c> <c>88d96758fb.a1</c>
    /// <c>lang-9999.accdb</c> page 7). User-table text indexing/sorting remains excluded via
    /// <see cref="IsCatalogOnlyUnsupportedSentinel"/>.
    /// </summary>
    public static bool IsCatalogSupported(TextSortOrder order) =>
        IsSupported(order) || IsCatalogOnlyUnsupportedSentinel(order);
}
