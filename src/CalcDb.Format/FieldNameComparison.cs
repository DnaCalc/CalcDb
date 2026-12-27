using System.Globalization;
using System.Text;

namespace CalcDb.Format;

/// <summary>How a new table's field name compares with the fields before it, as far as the records decide (R-CAT-1 CAT-B).</summary>
public enum FieldNameClash : byte
{
    /// <summary>Distinct from every earlier field.</summary>
    None,

    /// <summary>
    /// The name of an earlier field, exactly or up to the case/collation equivalence recorded for the sort order:
    /// SQL/ADO CREATE TABLE fails 3380, SQL SELECT INTO duplicate column or attached TableDef.Fields.Append fails 3191.
    /// </summary>
    Duplicate,

    /// <summary>
    /// Possibly the name of an earlier field under a comparison no record decides:
    /// see <see cref="FieldNameComparison.FieldNameClashOf"/>.
    /// </summary>
    Undecided,
}

/// <summary>
/// Shared catalog and SQL DDL field-name, column-lookup, and constraint-name collision rules
/// (<c>evidence/r-q28-schema-write-open/pair-*</c>, <c>evidence/r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>,
/// <c>evidence/r-q61-ready-gate/ddl-field-name-pair-and-index-shape-accdb-mdb</c> <c>b3dde04c73.a1</c>).
/// </summary>
public static class FieldNameComparison
{
    // evidence/r-q60-ready-gate/locale-v256-and-extra-locales-accdb,
    // evidence/r-q61-ready-gate/ddl-field-name-pair-and-index-shape-accdb-mdb (b3dde04c73.a1),
    // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1), and
    // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1:
    // CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, W TEXT(30)) under Finnish 0x040B, Slovenian 0x0424,
    // Hebrew 0x040D, Arabic 0x0401, Thai 0x041E, Chinese Simplified 0x0804, and Korean 0x0412).
    private static bool IsRecordedExtraLocale(TextSortOrder order) =>
        (order is { Reserved: 0, Version: 0 }
            && order.Identifier is 1025 or 1029 or 1030 or 1032 or 1034 or 1035 or 1036 or 1037 or 1038 or 1039 or 1040 or 1041 or 1042 or 1043 or 1044 or 1045 or 1049 or 1053 or 1054 or 1055 or 1060 or 1061 or 1063 or 2052 or 2057 or 3082 or LocaleTextKeys.UnsupportedLang9999Id)
        || order is { Identifier: 1031, Reserved: 1, Version: 0 };

    private static bool IsRecordedLocaleNonAsciiClash(string a, string b, TextSortOrder so, out bool isDuplicate)
    {
        isDuplicate = false;
        string af = a.Normalize(NormalizationForm.FormC);
        string bf = b.Normalize(NormalizationForm.FormC);
        if (so.Identifier == 2057)
        {
            // r-q64-ready-gate/ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb (7569501987.a1 calls 12-21):
            // UK English (0x0809): ae/æ, ss/ß, Fé/Fe\u0301 (FormC) collide (3380 / match lookup); e/é is distinct.
            if (string.Equals(af, bf, StringComparison.Ordinal)
                || IsUnorderedPair(af, bf, "ae", "\u00e6")
                || IsUnorderedPair(af, bf, "ss", "\u00df"))
            {
                isDuplicate = true;
                return true;
            }
            if (IsUnorderedPair(af, bf, "e", "\u00e9"))
            {
                isDuplicate = false;
                return true;
            }
            return false;
        }
        if (so.Identifier == 1063)
        {
            // 7569501987.a1 calls 28-41 (0x0427 Lithuanian): Baltic diacritic pairs are distinct (a/ą, c/č, e/ę, e/ė, s/š, u/ų, u/ū, z/ž).
            if (IsUnorderedPair(af, bf, "a", "\u0105")
                || IsUnorderedPair(af, bf, "c", "\u010d")
                || IsUnorderedPair(af, bf, "e", "\u0119")
                || IsUnorderedPair(af, bf, "e", "\u0117")
                || IsUnorderedPair(af, bf, "s", "\u0161")
                || IsUnorderedPair(af, bf, "u", "\u0173")
                || IsUnorderedPair(af, bf, "u", "\u016b")
                || IsUnorderedPair(af, bf, "z", "\u017e"))
            {
                isDuplicate = false;
                return true;
            }
            return false;
        }
        if (so.Identifier == 1029)
        {
            // 7569501987.a1 calls 48-62 (0x0405 Czech): ss/ß collides (3380); Czech caron/ring pairs are distinct.
            if (IsUnorderedPair(af, bf, "ss", "\u00df"))
            {
                isDuplicate = true;
                return true;
            }
            if (IsUnorderedPair(af, bf, "c", "\u010d")
                || IsUnorderedPair(af, bf, "r", "\u0159")
                || IsUnorderedPair(af, bf, "s", "\u0161")
                || IsUnorderedPair(af, bf, "z", "\u017e")
                || IsUnorderedPair(af, bf, "u", "\u016f")
                || IsUnorderedPair(af, bf, "e", "\u011b")
                || IsUnorderedPair(af, bf, "d", "\u010f")
                || IsUnorderedPair(af, bf, "t", "\u0165")
                || IsUnorderedPair(af, bf, "n", "\u0148"))
            {
                isDuplicate = false;
                return true;
            }
            return false;
        }
        if (so.Identifier == 1053)
        {
            // 7569501987.a1 calls 84-93 (0x041D Swedish): ae/æ collides (3380); a/å, a/ä, o/ö, y/ü are distinct.
            if (IsUnorderedPair(af, bf, "ae", "\u00e6"))
            {
                isDuplicate = true;
                return true;
            }
            if (IsUnorderedPair(af, bf, "a", "\u00e5")
                || IsUnorderedPair(af, bf, "a", "\u00e4")
                || IsUnorderedPair(af, bf, "o", "\u00f6")
                || IsUnorderedPair(af, bf, "y", "\u00fc"))
            {
                isDuplicate = false;
                return true;
            }
            return false;
        }
        if (so.Identifier == 1034)
        {
            // 7569501987.a1 calls 100-103 (0x040A Spanish): n/ñ is distinct (ll/LL and ch/CH are ASCII duplicates).
            if (IsUnorderedPair(af, bf, "n", "\u00f1"))
            {
                isDuplicate = false;
                return true;
            }
            return false;
        }
        return false;
    }

    private static bool IsAsciiOnly(string value)
    {
        foreach (char ch in value)
        {
            if (!char.IsAscii(ch))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsTurkishICaseConflict(string a, string b)
    {
        if (a.Length != b.Length || !string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i] && (a[i] is 'i' or 'I' || b[i] is 'i' or 'I'))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsRecordedAsciiPairClash(string existing, string candidate, TextSortOrder sortOrder, out bool undecided)
    {
        undecided = false;
        if (TrailingSpaces(existing) != TrailingSpaces(candidate))
        {
            if (string.Equals(existing.TrimEnd(' '), candidate.TrimEnd(' '), StringComparison.OrdinalIgnoreCase))
            {
                undecided = true;
            }
            return false;
        }
        if (sortOrder.Identifier == 1055 && IsTurkishICaseConflict(existing, candidate))
        {
            undecided = true;
            return false;
        }
        if (sortOrder.Identifier == LocaleTextKeys.UnsupportedLang9999Id
            && !string.Equals(existing, candidate, StringComparison.Ordinal)
            && string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase))
        {
            // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 8-9):
            // only distinct ASCII names (ID/S, PK_T9/IX_S) are recorded under LANGID=0x9999; case-only ASCII clashes are unrecorded.
            undecided = true;
            return false;
        }
        return string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase);
    }

    private static int TrailingSpaces(string value)
    {
        int count = 0;
        for (int i = value.Length - 1; i >= 0 && value[i] == ' '; i--)
        {
            count++;
        }
        return count;
    }

    private static bool HasSurrogate(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsSurrogate(ch))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasEmptyGeneralKeyChar(SortDescriptor sort, string value)
    {
        foreach (char ch in value)
        {
            if (char.IsSurrogate(ch) || sort.ClassOf(ch) == TextRecordClass.Ignored)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasNonLatin1(string value)
    {
        foreach (char ch in value)
        {
            if (ch > '\u00FF')
            {
                return true;
            }
        }
        return false;
    }

    private static bool SameLengthMatchingAsciiPositions(string ca, string cb)
    {
        if (ca.Length != cb.Length)
        {
            return false;
        }
        for (int i = 0; i < ca.Length; i++)
        {
            char x = ca[i];
            char y = cb[i];
            if (char.IsAscii(x) && char.IsAscii(y) && x != y
                && !(char.IsAsciiLetter(x) && char.IsAsciiLetter(y) && (x | 0x20) == (y | 0x20)))
            {
                return false;
            }
        }
        return true;
    }

    private static string StripNonSpacingMarks(string value)
    {
        string decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static bool HasWidthOrKana(string value)
    {
        foreach (char ch in value)
        {
            if (ch == '\u3000'
                || (ch is >= '\u3040' and <= '\u30FF')
                || (ch is >= '\u31F0' and <= '\u31FF')
                || (ch is >= '\uFF00' and <= '\uFFEF'))
            {
                return true;
            }
        }
        return false;
    }

    private static string FoldWidthAndKana(string value)
    {
        string normalized = value.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length);
        foreach (char ch in normalized)
        {
            sb.Append(ch is (>= '\u30A1' and <= '\u30F6') or '\u30FD' or '\u30FE' ? (char)(ch - 0x60) : ch);
        }
        return sb.ToString();
    }

    private static bool IsUnorderedPair(string a, string b, string first, string second) =>
        (string.Equals(a, first, StringComparison.OrdinalIgnoreCase) && string.Equals(b, second, StringComparison.OrdinalIgnoreCase))
        || (string.Equals(a, second, StringComparison.OrdinalIgnoreCase) && string.Equals(b, first, StringComparison.OrdinalIgnoreCase));

    private static bool HasRecordedLocaleSkeletonMismatch(string formCA, string formCB, TextSortOrder so)
    {
        if (!ContainsOnlyRecordedLocaleChars(formCA, so.Identifier)
            || !ContainsOnlyRecordedLocaleChars(formCB, so.Identifier))
        {
            return false;
        }
        return !string.Equals(BaseSkeleton(formCA), BaseSkeleton(formCB), StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsOnlyRecordedLocaleChars(string formC, ushort identifier)
    {
        foreach (char ch in formC)
        {
            if (char.IsAscii(ch))
            {
                continue;
            }
            bool ok = identifier switch
            {
                2057 => ch is '\u00e6' or '\u00c6' or '\u00df' or '\u00e9' or '\u00c9',
                1063 => ch is '\u0105' or '\u0104' or '\u010d' or '\u010c' or '\u0119' or '\u0118' or '\u0117' or '\u0116' or '\u0161' or '\u0160' or '\u0173' or '\u0172' or '\u016b' or '\u016a' or '\u017e' or '\u017d',
                1029 => ch is '\u00df' or '\u010d' or '\u010c' or '\u0159' or '\u0158' or '\u0161' or '\u0160' or '\u017e' or '\u017d' or '\u016f' or '\u016e' or '\u011b' or '\u011a' or '\u010f' or '\u010e' or '\u0165' or '\u0164' or '\u0148' or '\u0147',
                1031 => ch is '\u00e4' or '\u00c4' or '\u00f6' or '\u00d6' or '\u00fc' or '\u00dc' or '\u00df' or '\u00e6' or '\u00c6',
                1053 => ch is '\u00e6' or '\u00c6' or '\u00e5' or '\u00c5' or '\u00e4' or '\u00c4' or '\u00f6' or '\u00d6' or '\u00fc' or '\u00dc',
                1034 => ch is '\u00f1' or '\u00d1',
                1045 => ch is '\u0105' or '\u0107' or '\u0142' or '\u0141' or '\u00f3' or '\u015b' or '\u017a' or '\u017c' or '\u017b',
                _ => false,
            };
            if (!ok)
            {
                return false;
            }
        }
        return true;
    }

    private static string BaseSkeleton(string formC)
    {
        string decomposed = formC.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            switch (ch)
            {
                case '\u00e6':
                case '\u00c6':
                    sb.Append("ae");
                    break;
                case '\u00df':
                    sb.Append("ss");
                    break;
                case '\u0142':
                case '\u0141':
                    sb.Append('l');
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }

    private static FieldNameClash ExactOrUndecided(IEnumerable<string> list, string candidate, TextSortOrder? so, out string? why)
    {
        why = null;
        string? first = null;
        foreach (string item in list)
        {
            if (string.Equals(item, candidate, StringComparison.Ordinal))
            {
                return FieldNameClash.Duplicate;
            }
            first ??= item;
        }
        if (first is null)
        {
            return FieldNameClash.None;
        }
        why = $"fields {first} and {candidate} under sort order {so?.ToString() ?? "unknown"}: field-name comparison is not recorded";
        return FieldNameClash.Undecided;
    }

    /// <summary>
    /// Field-name comparison across General Legacy (<c>1033/0</c>), General (<c>1033/1</c>), German (<c>0x0407</c>),
    /// German Phonebook (<c>0x00010407</c>), and recorded extra locales (<c>0x0405</c>, <c>0x0406</c>, <c>0x0408</c>,
    /// <c>0x040A</c>, <c>0x040C</c>, <c>0x040E</c>, <c>0x040F</c>, <c>0x0410</c>, <c>0x0411</c>, <c>0x0413</c>,
    /// <c>0x0414</c>, <c>0x0415</c>, <c>0x0419</c>, <c>0x041D</c>, <c>0x041F</c>, <c>0x0425</c>, <c>0x0427</c>,
    /// <c>0x0809</c>, <c>0x0C0A</c>).
    /// </summary>
    public static FieldNameClash FieldNameClashOf(
        IEnumerable<string> earlier,
        string name,
        TextSortOrder? sortOrder,
        out string? undecided)
    {
        undecided = null;
        if (sortOrder is not { } so || (so.Reserved != 0 && !IsRecordedExtraLocale(so)))
        {
            return ExactOrUndecided(earlier, name, sortOrder, out undecided);
        }
        if (so is { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 or 1 }
            && SortDescriptors.For(so, out _) is { } sort)
        {
            string? possible = null;
            string? possibleReason = null;
            bool nameHasSurrogate = HasSurrogate(name);
            string? nameFormC = nameHasSurrogate ? null : name.Normalize(NormalizationForm.FormC);
            bool nameHasEmptyKey = nameHasSurrogate || HasEmptyGeneralKeyChar(sort, nameFormC!);
            bool nameIsAscii = !nameHasSurrogate && IsAsciiOnly(name);
            bool nameHasNonLatin1 = !nameHasSurrogate && HasNonLatin1(nameFormC!);
            foreach (string e in earlier)
            {
                if (string.Equals(e, name, StringComparison.Ordinal))
                {
                    return FieldNameClash.Duplicate;
                }
                if (nameHasSurrogate || HasSurrogate(e))
                {
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = "code point with empty General sort key or surrogate: whether ACE ignores or distinguishes it in field names is not recorded";
                    }
                    continue;
                }
                string eFormC = e.Normalize(NormalizationForm.FormC);
                if (nameHasEmptyKey || HasEmptyGeneralKeyChar(sort, eFormC))
                {
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = "code point with empty General sort key or surrogate: whether ACE ignores or distinguishes it in field names is not recorded";
                    }
                    continue;
                }
                if ((HasWidthOrKana(e) || HasWidthOrKana(name))
                    && TextOrder.Compare(sort, FoldWidthAndKana(e), FoldWidthAndKana(name)) == 0)
                {
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = "width or kana pair: whether ACE takes full/half-width or hiragana/katakana pairs for one field name is not recorded";
                    }
                    continue;
                }
                bool generalEqual = TextOrder.Compare(sort, e, name) == 0;
                if (generalEqual)
                {
                    if (TrailingSpaces(e) != TrailingSpaces(name))
                    {
                        if (possible is null)
                        {
                            possible = e;
                            possibleReason = "trailing-space difference: whether ACE trims trailing spaces when comparing field names is not recorded";
                        }
                        continue;
                    }
                    return FieldNameClash.Duplicate;
                }
                bool ordinalCiEqual = string.Equals(eFormC, nameFormC!, StringComparison.OrdinalIgnoreCase);
                if (ordinalCiEqual)
                {
                    // b3dde04c73.a1 #17, #137: ƒ / Ƒ admitted under General (1033/1) and Jet 4 MDB (1033/0).
                    if (IsUnorderedPair(eFormC, nameFormC!, "\u0192", "\u0191"))
                    {
                        continue;
                    }
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = "ordinal case-insensitive and General sort order disagree: whether ACE takes them for one field name is not recorded";
                    }
                    continue;
                }
                if (!nameIsAscii && !IsAsciiOnly(e)
                    && string.Equals(StripNonSpacingMarks(e), StripNonSpacingMarks(name), StringComparison.OrdinalIgnoreCase))
                {
                    // b3dde04c73.a1 #16: ä / á admitted under General (1033/1).
                    if (so.Version == 1 && IsUnorderedPair(eFormC, nameFormC!, "\u00e4", "\u00e1"))
                    {
                        continue;
                    }
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = "two distinct diacritic forms of the same base letter: whether ACE takes them for one field name is not recorded";
                    }
                    continue;
                }
                if ((nameHasNonLatin1 || HasNonLatin1(eFormC))
                    && SameLengthMatchingAsciiPositions(eFormC, nameFormC!))
                {
                    // b3dde04c73.a1 #18: d / đ admitted under General (1033/1).
                    if (so.Version == 1 && IsUnorderedPair(eFormC, nameFormC!, "d", "\u0111"))
                    {
                        continue;
                    }
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = "non-Latin-1 letter pair: not recorded beyond d/đ";
                    }
                    continue;
                }
            }
            if (possible is null)
            {
                return FieldNameClash.None;
            }
            undecided = $"fields {possible} and {name}: {possibleReason}";
            return FieldNameClash.Undecided;
        }
        if (so is { Identifier: 1031, Reserved: 0, Version: 0 })
        {
            bool nameHasSurrogate = HasSurrogate(name);
            string? nameFormC = nameHasSurrogate ? null : name.Normalize(NormalizationForm.FormC);
            bool nameAscii = !nameHasSurrogate && IsAsciiOnly(name);
            string? possible = null;
            string? possibleReason = null;
            foreach (string e in earlier)
            {
                if (string.Equals(e, name, StringComparison.Ordinal))
                {
                    return FieldNameClash.Duplicate;
                }
                if (nameAscii && IsAsciiOnly(e))
                {
                    if (IsRecordedAsciiPairClash(e, name, so, out bool asciiUndecided))
                    {
                        return FieldNameClash.Duplicate;
                    }
                    if (asciiUndecided && possible is null)
                    {
                        possible = e;
                        possibleReason = "trailing-space difference under German sort order (0x0407)";
                    }
                    continue;
                }
                if (nameHasSurrogate || HasSurrogate(e))
                {
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = $"German sort order (0x0407) non-ASCII field-name pair '{e}' vs '{name}' is not recorded";
                    }
                    continue;
                }
                string eFormC = e.Normalize(NormalizationForm.FormC);
                // b3dde04c73.a1 #30-32 and 7569501987.a1 #69-77: German (0x0407) admits a/ä, ae/ä, o/ö, oe/ö, u/ü, ue/ü; refuses ss/ß and ae/Æ (3380).
                if (IsUnorderedPair(eFormC, nameFormC!, "ss", "\u00df")
                    || IsUnorderedPair(eFormC, nameFormC!, "ae", "\u00e6"))
                {
                    return FieldNameClash.Duplicate;
                }
                if (IsUnorderedPair(eFormC, nameFormC!, "a", "\u00e4")
                    || IsUnorderedPair(eFormC, nameFormC!, "ae", "\u00e4")
                    || IsUnorderedPair(eFormC, nameFormC!, "o", "\u00f6")
                    || IsUnorderedPair(eFormC, nameFormC!, "oe", "\u00f6")
                    || IsUnorderedPair(eFormC, nameFormC!, "u", "\u00fc")
                    || IsUnorderedPair(eFormC, nameFormC!, "ue", "\u00fc"))
                {
                    continue;
                }
                if (HasRecordedLocaleSkeletonMismatch(eFormC, nameFormC!, so))
                {
                    continue;
                }
                if (possible is null)
                {
                    possible = e;
                    possibleReason = $"German sort order (0x0407) non-ASCII field-name pair '{e}' vs '{name}' is not recorded";
                }
            }
            if (possible is null)
            {
                return FieldNameClash.None;
            }
            undecided = $"fields {possible} and {name}: {possibleReason}";
            return FieldNameClash.Undecided;
        }
        if (IsRecordedExtraLocale(so))
        {
            bool nameHasSurrogate = HasSurrogate(name);
            string? nameFormC = nameHasSurrogate ? null : name.Normalize(NormalizationForm.FormC);
            bool nameAscii = !nameHasSurrogate && IsAsciiOnly(name);
            string? possible = null;
            string? possibleReason = null;
            foreach (string e in earlier)
            {
                if (string.Equals(e, name, StringComparison.Ordinal))
                {
                    return FieldNameClash.Duplicate;
                }
                if (nameAscii && IsAsciiOnly(e))
                {
                    if (IsRecordedAsciiPairClash(e, name, so, out bool asciiUndecided))
                    {
                        return FieldNameClash.Duplicate;
                    }
                    if (asciiUndecided && possible is null)
                    {
                        possible = e;
                        possibleReason = $"ASCII casing/spacing edge under sort order {so}";
                    }
                    continue;
                }
                if (nameHasSurrogate || HasSurrogate(e))
                {
                    if (possible is null)
                    {
                        possible = e;
                        possibleReason = $"non-ASCII field-name pair under sort order {so} is not recorded";
                    }
                    continue;
                }
                if (IsRecordedLocaleNonAsciiClash(e, name, so, out bool localeDup))
                {
                    if (localeDup)
                    {
                        return FieldNameClash.Duplicate;
                    }
                    continue;
                }
                if (so.Reserved == 0 && HasRecordedLocaleSkeletonMismatch(e.Normalize(NormalizationForm.FormC), nameFormC!, so))
                {
                    continue;
                }
                if (possible is null)
                {
                    possible = e;
                    possibleReason = $"non-ASCII field-name pair under sort order {so} is not recorded";
                }
            }
            if (possible is null)
            {
                return FieldNameClash.None;
            }
            undecided = $"fields {possible} and {name}: {possibleReason}";
            return FieldNameClash.Undecided;
        }
        return ExactOrUndecided(earlier, name, sortOrder, out undecided);
    }

    /// <summary>
    /// Column lookup comparison for constraints, <c>CREATE INDEX</c>, <c>ALTER TABLE</c>, and DAO column rename
    /// (<c>b3dde04c73.a1</c> #19-22, #133-136: <c>P10</c> + <c>IX_L2 (Fe&#x301;)</c>, <c>IX_L3 (&#xDF;)</c>).
    /// </summary>
    public static FieldNameClash FieldNameLookupClashOf(
        string existing,
        string candidate,
        TextSortOrder? sortOrder,
        out string? undecided) =>
        FieldNameClashOf([existing], candidate, sortOrder, out undecided);

    /// <summary>
    /// Constraint, index, and relationship name collision comparison: extends ASCII comparisons across recorded
    /// locales while requiring FormC/OrdinalIgnoreCase and General (<c>1033/0</c>, <c>1033/1</c>) agreement on non-ASCII pairs
    /// (preserving <see cref="FieldNameClash.Undecided"/> on unrecorded pairs such as <c>[ae]</c> vs <c>[&#xE6;]</c>).
    /// </summary>
    public static FieldNameClash ConstraintNameLookupClashOf(
        string existing,
        string candidate,
        TextSortOrder? sortOrder,
        out string? undecided)
    {
        if (string.Equals(existing, candidate, StringComparison.Ordinal))
        {
            undecided = null;
            return FieldNameClash.Duplicate;
        }
        if (sortOrder is { } so && IsAsciiOnly(existing) && IsAsciiOnly(candidate)
            && (so is { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 or 1 }
                || so is { Identifier: 1031, Reserved: 0, Version: 0 }
                || IsRecordedExtraLocale(so)))
        {
            bool clash = IsRecordedAsciiPairClash(existing, candidate, so, out bool asciiUndecided);
            if (asciiUndecided)
            {
                undecided = $"constraint/index name '{candidate}' against '{existing}' under sort order {so}: casing or trailing-space edge is not recorded";
                return FieldNameClash.Undecided;
            }
            undecided = null;
            return clash ? FieldNameClash.Duplicate : FieldNameClash.None;
        }
        if (sortOrder is not { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 or 1 })
        {
            undecided = $"constraint/index name '{candidate}' against '{existing}' under sort order {sortOrder?.ToString() ?? "unknown"}: non-ASCII comparison is not recorded";
            return FieldNameClash.Undecided;
        }
        FieldNameClash general = FieldNameClashOf([existing], candidate, sortOrder, out undecided);
        if (general == FieldNameClash.Undecided)
        {
            return FieldNameClash.Undecided;
        }
        if (HasSurrogate(existing) || HasSurrogate(candidate))
        {
            undecided = $"constraint/index name '{candidate}' against '{existing}': UTF-16 surrogate comparison is not recorded";
            return FieldNameClash.Undecided;
        }
        bool ordinalCi = string.Equals(
            existing.Normalize(NormalizationForm.FormC),
            candidate.Normalize(NormalizationForm.FormC),
            StringComparison.OrdinalIgnoreCase);
        bool generalMatch = general == FieldNameClash.Duplicate;
        if (ordinalCi != generalMatch)
        {
            undecided = $"constraint/index name '{candidate}' against '{existing}': FormC/OrdinalIgnoreCase and General ({sortOrder}) sort order disagree";
            return FieldNameClash.Undecided;
        }
        return generalMatch ? FieldNameClash.Duplicate : FieldNameClash.None;
    }
}
