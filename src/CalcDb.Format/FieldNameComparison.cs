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
    private static bool IsRecordedExtraLocale(TextSortOrder order) =>
        order is { Reserved: 0, Version: 0 }
        && order.Identifier is 1029 or 1030 or 1032 or 1034 or 1041 or 1049 or 1053 or 1055 or 1063;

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

    private static bool IsTurkishICaseConflict(string a, string b) =>
        (a.Contains('i') || a.Contains('I') || b.Contains('i') || b.Contains('I'))
        && !string.Equals(a, b, StringComparison.Ordinal)
        && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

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
    /// and recorded extra locales (<c>0x0405</c>, <c>0x0406</c>, <c>0x0408</c>, <c>0x040A</c>, <c>0x0411</c>,
    /// <c>0x0419</c>, <c>0x041D</c>, <c>0x041F</c>, <c>0x0427</c>).
    /// </summary>
    public static FieldNameClash FieldNameClashOf(
        IEnumerable<string> earlier,
        string name,
        TextSortOrder? sortOrder,
        out string? undecided)
    {
        undecided = null;
        if (sortOrder is not { Reserved: 0 } so)
        {
            return ExactOrUndecided(earlier, name, sortOrder, out undecided);
        }
        if (so.Identifier == TextSortOrder.GeneralIdentifier && so.Version is 0 or 1
            && SortDescriptors.For(so, out _) is { } sort)
        {
            string? possible = null;
            string? possibleReason = null;
            string nameFormC = name.Normalize(NormalizationForm.FormC);
            bool nameHasEmptyKey = HasEmptyGeneralKeyChar(sort, nameFormC);
            bool nameIsAscii = IsAsciiOnly(name);
            bool nameHasNonLatin1 = HasNonLatin1(nameFormC);
            foreach (string e in earlier)
            {
                if (string.Equals(e, name, StringComparison.Ordinal))
                {
                    return FieldNameClash.Duplicate;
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
                bool ordinalCiEqual = string.Equals(eFormC, nameFormC, StringComparison.OrdinalIgnoreCase);
                if (ordinalCiEqual)
                {
                    // b3dde04c73.a1 #17, #137: ƒ / Ƒ admitted under General (1033/1) and Jet 4 MDB (1033/0).
                    if (IsUnorderedPair(eFormC, nameFormC, "\u0192", "\u0191"))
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
                    if (so.Version == 1 && IsUnorderedPair(eFormC, nameFormC, "\u00e4", "\u00e1"))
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
                    && SameLengthMatchingAsciiPositions(eFormC, nameFormC))
                {
                    // b3dde04c73.a1 #18: d / đ admitted under General (1033/1).
                    if (so.Version == 1 && IsUnorderedPair(eFormC, nameFormC, "d", "\u0111"))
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
        if (so is { Identifier: 1031, Version: 0 })
        {
            string nameFormC = name.Normalize(NormalizationForm.FormC);
            bool nameAscii = IsAsciiOnly(name);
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
                string eFormC = e.Normalize(NormalizationForm.FormC);
                // b3dde04c73.a1 #30-32: German (0x0407) admits a/ä and ae/ä, refuses ss/ß (3380).
                if (IsUnorderedPair(eFormC, nameFormC, "ss", "\u00df"))
                {
                    return FieldNameClash.Duplicate;
                }
                if (IsUnorderedPair(eFormC, nameFormC, "a", "\u00e4")
                    || IsUnorderedPair(eFormC, nameFormC, "ae", "\u00e4"))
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
            bool nameAscii = IsAsciiOnly(name);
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
    /// locales while requiring FormC/OrdinalIgnoreCase and General (<c>1033/0</c>) agreement on non-ASCII pairs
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
        if (sortOrder is { Reserved: 0 } so && IsAsciiOnly(existing) && IsAsciiOnly(candidate)
            && ((so.Identifier == TextSortOrder.GeneralIdentifier && so.Version is 0 or 1)
                || (so is { Identifier: 1031, Version: 0 })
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
        if (sortOrder is not { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 })
        {
            undecided = $"constraint/index name '{candidate}' against '{existing}' under sort order {sortOrder?.ToString() ?? "unknown"}: non-ASCII comparison is not recorded";
            return FieldNameClash.Undecided;
        }
        FieldNameClash general = FieldNameClashOf([existing], candidate, sortOrder, out undecided);
        if (general == FieldNameClash.Undecided)
        {
            return FieldNameClash.Undecided;
        }
        bool ordinalCi = string.Equals(
            existing.Normalize(NormalizationForm.FormC),
            candidate.Normalize(NormalizationForm.FormC),
            StringComparison.OrdinalIgnoreCase);
        bool generalMatch = general == FieldNameClash.Duplicate;
        if (ordinalCi != generalMatch)
        {
            undecided = $"constraint/index name '{candidate}' against '{existing}': FormC/OrdinalIgnoreCase and General (1033/0) sort order disagree";
            return FieldNameClash.Undecided;
        }
        return generalMatch ? FieldNameClash.Duplicate : FieldNameClash.None;
    }
}
