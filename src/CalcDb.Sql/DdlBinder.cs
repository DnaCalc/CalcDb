using System.Text;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql;

/// <summary>
/// A database host that supports native SQL DDL execution through <see cref="SchemaWriter"/>
/// (W-07/native-metadata-write stretch 2; II-06, II-11 §28). Extends <see cref="ISqlActionDatabase"/> so
/// <see cref="ActionExecutor.Execute(string, ISqlActionDatabase, int, IReadOnlyList{CalcDb.Values.Scalar.NativeVariant?}?, ActionErrorSource)"/>
/// dispatches DDL statements seamlessly when the host implements this interface.
/// </summary>
public interface ISqlSchemaDatabase : ISqlActionDatabase
{
    /// <summary>Open a <see cref="SchemaWriter"/> over the database's current published catalog, or null with a refusal reason.</summary>
    SchemaWriter? OpenSchemaWriter(out string? failure);

    /// <summary>Notify the host that a schema change was accepted/published with file extent <paramref name="extentPages"/> so cached catalog/TableDef views refresh.</summary>
    void OnSchemaPublished(ulong extentPages);

    /// <summary>Current OLE Automation DATE bits for MSysObjects DateCreate / DateUpdate.</summary>
    ulong NowDateBits();

    /// <summary>Whether <paramref name="name"/> names a linked table in MSysObjects (Type 4 or 6; ACE 3611 for ALTER/INDEX).</summary>
    bool IsLinkedTable(string name);

    /// <summary>Whether <paramref name="tableName"/> participates in any relationship in MSysRelationships (ACE 3281 on DROP TABLE).</summary>
    bool IsTableInRelationship(string tableName);

    /// <summary>Whether <paramref name="columnName"/> on <paramref name="tableName"/> participates in a relationship (ACE 3383 on ALTER TABLE DROP COLUMN).</summary>
    bool IsColumnInRelationship(string tableName, string columnName);

    /// <summary>Whether <paramref name="indexName"/> on <paramref name="tableName"/> backs a relationship (ACE 3281 on DROP INDEX / DROP CONSTRAINT).</summary>
    bool IsIndexInRelationship(string tableName, string indexName);

    /// <summary>Current file extent in pages (used to guard SchemaWriter's inline-map range &lt; 512).</summary>
    ulong PageCount { get; }

    /// <summary>Whether <paramref name="tableName"/> currently has an open Recordset or table lock in this session (ACE 3211).</summary>
    bool IsTableInUse(string tableName);

    /// <summary>Whether <paramref name="constraintName"/> names a relationship involving <paramref name="tableName"/>.</summary>
    bool HasRelationshipNamed(string tableName, string constraintName);

    /// <summary>Database header sort order for DDL field-name collation checks, or null when only <see cref="ISqlDatabase.Context"/> is known.</summary>
    TextSortOrder? SchemaSortOrder => null;
}

/// <summary>The typed <see cref="SchemaWriter"/> operations that <see cref="DdlBinder"/> can lower to.</summary>
public enum BoundDdlKind : byte
{
    CreateTable,
    CreateIndex,
    DropTable,
    AddCheckConstraint,
    AddForeignKey,
    AlterAddColumn,
    AlterModifyColumn,
    AlterDropColumn,
    DropIndex,
    DropForeignKey,
    DropCheckConstraint,
    CreateQuery,
    DropQuery,
}

/// <summary>
/// A bound SQL DDL statement lowered to one of <see cref="SchemaWriter"/>'s typed requests.
/// Statements valid in ACE whose physical mutation is not yet modelled in
/// <see cref="SchemaWriter"/> do not produce a <see cref="BoundDdl"/>; <see cref="DdlBinder"/> returns a named
/// <c>NotModelled.*</c> refusal instead of guessing bytes.
/// </summary>
public sealed record BoundDdl(
    DdlStatement Syntax,
    BoundDdlKind Kind,
    CreateTableRequest? CreateTable = null,
    CreateIndexRequest? CreateIndex = null,
    DropTableRequest? DropTable = null,
    AddCheckConstraintRequest? AddCheckConstraint = null,
    AddForeignKeyRequest? AddForeignKey = null,
    AlterAddColumnRequest? AlterAddColumn = null,
    AlterModifyColumnRequest? AlterModifyColumn = null,
    AlterDropColumnRequest? AlterDropColumn = null,
    DropIndexRequest? DropIndex = null,
    DeleteRelationRequest? DropForeignKey = null,
    DropCheckConstraintRequest? DropCheckConstraint = null,
    CreateQueryDefRequest? CreateQuery = null,
    string? DropQueryName = null);

/// <summary>
/// Access SQL DDL binder (W-07/native-metadata-write stretch 2; II-11 §28): validates ACE's recorded bind rules and
/// exact error numbers (3001, 3010, 3018, 3090, 3125, 3190, 3259, 3277, 3280, 3281, 3283, 3285, 3368, 3371, 3372,
/// 3375, 3376, 3380, 3381, 3382, 3383, 3409, 3609, 3611, 3626, 3755) before lowering supported forms to
/// <see cref="SchemaWriter"/>'s typed requests or named <c>NotModelled.*</c> refusals.
/// </summary>
public static class DdlBinder
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    /// <summary>
    /// Object-name rule (R-CAT-1 CAT-B; r-def-expr-sql/ddl-name-and-size-limits, r-dao-1-err-1/err-invalid-names):
    /// 1..64 UTF-16 code units, no leading space (trailing space is allowed), no <c>. ! [ ] `</c>, and no ASCII
    /// control character (&lt; 0x20, e.g. tab/CR/LF).
    /// </summary>
    public static bool IsValidObjectName(string name)
    {
        if (name.Length is 0 or > 64 || name[0] == ' ')
        {
            return false;
        }
        foreach (char c in name)
        {
            if (c < 0x20 || c is '.' or '!' or '[' or ']' or '`')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>NFC + case-insensitive name key (R-CAT-1 CAT-B; r-q15-ddl-open/dup-create-sql).</summary>
    internal static string NameKey(string name) => name.Normalize(NormalizationForm.FormC);

    private static bool NamesEqual(string a, string b) =>
        string.Equals(NameKey(a), NameKey(b), StringComparison.OrdinalIgnoreCase);

    private static TextSortOrder? ResolveDdlSortOrder(ISqlDatabase database)
    {
        if (database is ISqlSchemaDatabase { SchemaSortOrder: { } headerSort })
        {
            return headerSort;
        }
        return database.Context.SortOrderIdentity switch
        {
            "1033/0" => new TextSortOrder(TextSortOrder.GeneralIdentifier, 0, 0),
            "1033/1" => new TextSortOrder(TextSortOrder.GeneralIdentifier, 0, 1),
            _ => null,
        };
    }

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
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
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

    /// <summary>
    /// Field-name comparison for SQL DDL across General Legacy (<c>1033/0</c> ACCDB/Jet 4 MDB), General (<c>1033/1</c>
    /// ACE 2010), German (<c>0x0407</c>), and recorded extra locales (<c>0x0405</c>, <c>0x0406</c>, <c>0x0408</c>,
    /// <c>0x040A</c>, <c>0x0411</c>, <c>0x0419</c>, <c>0x041D</c>, <c>0x041F</c>, <c>0x0427</c>): extends
    /// <see cref="SchemaWriter.FieldNameClashOf"/> with <c>r-q61-ready-gate/ddl-field-name-pair-and-index-shape-accdb-mdb</c>
    /// (<c>b3dde04c73.a1</c>) and <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>.
    /// </summary>
    private static FieldNameClash DdlFieldNameClashOf(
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
                if (IsUnorderedPair(eFormC, nameFormC, "ss", "\u00df")
                    || IsUnorderedPair(eFormC, nameFormC, "SS", "\u00df"))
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

        static FieldNameClash ExactOrUndecided(IEnumerable<string> list, string candidate, TextSortOrder? so, out string? why)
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
    }

    /// <summary>
    /// Column lookup comparison for constraints, CREATE INDEX, and ALTER TABLE (b3dde04c73.a1 #19-22, #133-136:
    /// <c>P10 (ID, Aa, Fé, ss)</c> + <c>IX_L1 (aa)</c>, <c>IX_L2 (Fe\u0301)</c>, <c>IX_L3 (ß)</c> follow
    /// <see cref="DdlFieldNameClashOf"/>).
    /// </summary>
    private static FieldNameClash DdlFieldNameLookupClashOf(
        string existing,
        string candidate,
        TextSortOrder? sortOrder,
        out string? undecided) =>
        DdlFieldNameClashOf([existing], candidate, sortOrder, out undecided);

    /// <summary>
    /// Constraint/index name collision comparison in CREATE TABLE / ALTER TABLE: extends ASCII comparisons across
    /// recorded locales while preserving <see cref="SchemaWriter.FieldNameLookupClashOf"/> on unrecorded non-ASCII
    /// constraint-name pairs (e.g. <c>[ae]</c> vs <c>[æ]</c> in <c>UqUndecided</c>).
    /// </summary>
    private static FieldNameClash DdlConstraintNameLookupClashOf(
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
        return SchemaWriter.FieldNameLookupClashOf(existing, candidate, sortOrder, out undecided);
    }

    /// <summary>
    /// Resolve <paramref name="candidate"/> against <paramref name="available"/> using
    /// <see cref="DdlFieldNameLookupClashOf"/>.
    /// </summary>
    private static bool TryResolveFieldName(
        string candidate,
        IReadOnlyList<string> available,
        TextSortOrder? sortOrder,
        out int matchedIndex,
        out SqlFailure? undecided)
    {
        matchedIndex = -1;
        undecided = null;
        for (int i = 0; i < available.Count; i++)
        {
            switch (DdlFieldNameLookupClashOf(available[i], candidate, sortOrder, out string? why))
            {
                case FieldNameClash.Undecided:
                    undecided = BindOpen("NotModelled.DdlFieldNamePair", why!);
                    return false;
                case FieldNameClash.Duplicate:
                    if (matchedIndex >= 0)
                    {
                        undecided = BindOpen("NotModelled.DdlFieldNamePair", $"field name '{candidate}' matches multiple columns ({available[matchedIndex]} and {available[i]})");
                        return false;
                    }
                    matchedIndex = i;
                    break;
            }
        }
        return true;
    }

    /// <summary>Parse and bind a SQL DDL statement against <paramref name="database"/>.</summary>
    public static BoundDdl? Prepare(string sql, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        DdlStatement? stmt = DdlParser.Parse(sql, out failure, allowAdoCheck: route == SchemaRoute.Ado);
        if (stmt is null)
        {
            return null;
        }
        return Bind(stmt, database, out failure, route);
    }

    /// <summary>Bind a parsed <see cref="DdlStatement"/> against <paramref name="database"/>.</summary>
    public static BoundDdl? Bind(DdlStatement statement, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql) =>
        statement switch
        {
            CreateTableStatement ct => BindCreateTable(ct, database, out failure, route),
            CreateIndexStatement ci => BindCreateIndex(ci, database, out failure, route),
            DropTableStatement dt => BindDropTable(dt, database, out failure),
            DropIndexStatement di => BindDropIndex(di, database, out failure, route),
            AlterTableStatement at => BindAlterTable(at, database, out failure, route),
            CreateViewStatement cv => BindCreateView(cv, out failure, route),
            DropViewStatement dv => BindDropQuery(dv, dv.ViewName, out failure, route),
            CreateProcedureStatement cp => BindCreateProcedure(cp, out failure, route),
            DropProcedureStatement dp => BindDropQuery(dp, dp.ProcedureName, out failure, route),
            _ => Fail(SqlFailure.Open(SqlPhase.Bind, "NotModelled.DdlKind", statement.Kind.ToString()), out failure),
        };

    private static BoundDdl? Fail(SqlFailure f, out SqlFailure? failure)
    {
        failure = f;
        return null;
    }

    private static SqlFailure BindAce(int number, string message) => SqlFailure.Ace(SqlPhase.Bind, number, message);

    private static SqlFailure BindOpen(string name, string detail) => SqlFailure.Open(SqlPhase.Bind, name, detail);

    internal static TableDefinition? FindTable(ISqlDatabase database, string name) =>
        database.Table(name) ?? database.Table(NameKey(name));

    internal static bool IsLinked(ISqlDatabase database, string name) =>
        database is ISqlSchemaDatabase sd && (sd.IsLinkedTable(name) || sd.IsLinkedTable(NameKey(name)));

    // ---- CREATE TABLE ----------------------------------------------------------------------------------------------

    private static BoundDdl? BindCreateTable(CreateTableStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        if (!IsValidObjectName(stmt.TableName))
        {
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.TableName)), out failure);
        }
        // r-q15-ddl-open/dup-create-sql, r-def-expr-sql/ddl-name-and-size-limits: duplicate table name is 3010 (not 3264).
        if (FindTable(database, stmt.TableName) is not null || IsLinked(database, stmt.TableName))
        {
            return Fail(BindAce(3010, SqlMessages.TableAlreadyExists(stmt.TableName)), out failure);
        }
        // r-def-expr-sql/ddl-name-and-size-limits: > 255 columns fails 3190.
        if (stmt.Columns.Count > 255)
        {
            return Fail(BindAce(3190, SqlMessages.TooManyFields), out failure);
        }

        var columns = new List<DdlColumnDef>(stmt.Columns.Count);
        var colNames = new List<string>(stmt.Columns.Count);
        int counterCount = 0;
        bool hasPrimaryKey = false;
        bool pkIsInline = false;
        int totalIndexes = 0;
        var deferredInlineFks = new List<(DdlColumnDef Col, DdlColumnConstraint Fk)>();
        var primaryKeys = new List<(string? Name, IReadOnlyList<string> Columns)>();
        var uniqueConstraints = new List<(string? Name, IReadOnlyList<string> Columns)>();
        var uniqueIsInline = new List<bool>();
        var foreignKeys = new List<(string? Name, IReadOnlyList<string> Columns, string RefTable, IReadOnlyList<string>? RefColumns, bool OnDeleteCascade, bool OnUpdateCascade)>();
        var checkConstraints = new List<(string? Name, string Expression)>();

        TextSortOrder? sortOrder = ResolveDdlSortOrder(database);
        foreach (DdlColumnDef col in stmt.Columns)
        {
            if (!IsValidObjectName(col.Name))
            {
                return Fail(BindAce(3125, SqlMessages.InvalidObjectName(col.Name)), out failure);
            }
            // The one field-name rule (DdlFieldNameClashOf): r-def-expr-sql/ddl-column-clauses Cc20/Cc21,
            // r-q28-schema-write-open/pair-sql-*, and r-q61-ready-gate/ddl-field-name-pair-and-index-shape-accdb-mdb
            // -> 3380 using the duplicate column's spelling; a pair no record decides is refused by name.
            switch (DdlFieldNameClashOf(colNames, col.Name, sortOrder, out string? undecided))
            {
                case FieldNameClash.Duplicate:
                    return Fail(BindAce(3380, SqlMessages.FieldAlreadyExists(col.Name, stmt.TableName)), out failure);
                case FieldNameClash.Undecided:
                    return Fail(BindOpen("NotModelled.DdlFieldNamePair", undecided!), out failure);
            }
            columns.Add(col);
            colNames.Add(col.Name);
            if (ValidateDataType(col.Name, col.DataType, ref counterCount) is { } typeErr)
            {
                return Fail(typeErr, out failure);
            }
            foreach (DdlColumnConstraint cc in col.Constraints)
            {
                if (cc.Name is not null && !IsValidObjectName(cc.Name))
                {
                    return Fail(BindAce(3125, SqlMessages.InvalidObjectName(cc.Name)), out failure);
                }
                if (cc.Kind == DdlConstraintKind.PrimaryKey)
                {
                    if (hasPrimaryKey)
                    {
                        return Fail(BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists), out failure);
                    }
                    hasPrimaryKey = true;
                    pkIsInline = true;
                    primaryKeys.Add((cc.Name, [col.Name]));
                    totalIndexes++;
                }
                else if (cc.Kind == DdlConstraintKind.Unique)
                {
                    uniqueConstraints.Add((cc.Name, [col.Name]));
                    uniqueIsInline.Add(true);
                    totalIndexes++;
                }
                else if (cc.Kind == DdlConstraintKind.ForeignKey)
                {
                    deferredInlineFks.Add((col, cc));
                    foreignKeys.Add((cc.Name, [col.Name], cc.RefTable!, cc.RefColumns, cc.OnDeleteCascade, cc.OnUpdateCascade));
                    totalIndexes++;
                }
            }
        }

        foreach (DdlTableConstraint tc in stmt.TableConstraints)
        {
            if (tc.Name is not null && !IsValidObjectName(tc.Name))
            {
                return Fail(BindAce(3125, SqlMessages.InvalidObjectName(tc.Name)), out failure);
            }
            if (tc.Kind == DdlConstraintKind.Check)
            {
                checkConstraints.Add((tc.Name, tc.CheckExpression ?? ""));
                continue;
            }
            if (tc.Kind == DdlConstraintKind.PrimaryKey)
            {
                if (hasPrimaryKey)
                {
                    return Fail(BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists), out failure);
                }
                hasPrimaryKey = true;
            }
            if (tc.Columns.Count > 10)
            {
                return Fail(BindAce(3277, SqlMessages.TooManyIndexFields), out failure);
            }
            var seenCols = new List<string>(tc.Columns.Count);
            foreach (string c in tc.Columns)
            {
                if (!TryResolveFieldName(c, seenCols, sortOrder, out int seenIdx, out SqlFailure? dupUndecided))
                {
                    return Fail(dupUndecided!, out failure);
                }
                if (seenIdx >= 0)
                {
                    return Fail(BindAce(3285, SqlMessages.InvalidIndexDefinition), out failure);
                }
                seenCols.Add(c);
                if (!TryResolveFieldName(c, colNames, sortOrder, out int colIdx, out SqlFailure? lookupUndecided))
                {
                    return Fail(lookupUndecided!, out failure);
                }
                if (colIdx < 0 || columns[colIdx].DataType.Kind == DdlTypeKind.LongBinary)
                {
                    return Fail(BindAce(3409, SqlMessages.InvalidIndexOrRelationField(c)), out failure);
                }
            }
            if (tc.Kind == DdlConstraintKind.PrimaryKey)
            {
                primaryKeys.Add((tc.Name, tc.Columns));
            }
            else if (tc.Kind == DdlConstraintKind.Unique)
            {
                uniqueConstraints.Add((tc.Name, tc.Columns));
                uniqueIsInline.Add(false);
            }
            else if (tc.Kind == DdlConstraintKind.ForeignKey)
            {
                foreignKeys.Add((tc.Name, tc.Columns, tc.RefTable!, tc.RefColumns, tc.OnDeleteCascade, tc.OnUpdateCascade));
            }
            totalIndexes++;
        }

        // Validate foreign keys now that all columns and self-table PK/UNIQUE constraints are known (supports self-FK Fx6).
        foreach ((DdlColumnDef col, DdlColumnConstraint fk) in deferredInlineFks)
        {
            if (ValidateForeignKey(database, sortOrder, stmt.TableName, columns, primaryKeys, uniqueConstraints, [col.Name], fk.RefTable!, fk.RefColumns) is { } fkErr)
            {
                return Fail(fkErr, out failure);
            }
        }
        foreach (DdlTableConstraint tc in stmt.TableConstraints)
        {
            if (tc.Kind == DdlConstraintKind.ForeignKey)
            {
                if (ValidateForeignKey(database, sortOrder, stmt.TableName, columns, primaryKeys, uniqueConstraints, tc.Columns, tc.RefTable!, tc.RefColumns) is { } fkErr)
                {
                    return Fail(fkErr, out failure);
                }
            }
        }

        if (totalIndexes > 32)
        {
            return Fail(BindOpen("NotModelled.DdlTooManyTableConstraints", "more than 32 constraints in CREATE TABLE (3626 is recorded only for CREATE INDEX)"), out failure);
        }

        // ---- Lowering to SchemaWriter.CreateTableRequest ----

        if (stmt.Columns.Count == 0)
        {
            // r-def-expr-sql/ddl-column-clauses (Cc19): ACE accepts empty table; SchemaWriter requires >= 1 column.
            return Fail(BindOpen("NotModelled.DdlEmptyTable", "CREATE TABLE without columns is not modelled in SchemaWriter"), out failure);
        }

        // Preserve declaration order (r-q15-ddl-open/columns-z-a proved ACE writes columns in declaration order).
        var fields = new List<NewField>(stmt.Columns.Count);
        int firstLvalIdx = -1;
        for (int i = 0; i < stmt.Columns.Count; i++)
        {
            DdlColumnDef col = stmt.Columns[i];
            bool required = col.Nullability == DdlNullability.NotNull;
            if (required && col.DataType.Kind is not (DdlTypeKind.Long or DdlTypeKind.Text or DdlTypeKind.Memo))
            {
                // evidence/r-q34-ddl-sweep/nn-* records NOT NULL on LONG, TEXT, and MEMO only.
                return Fail(BindOpen("NotModelled.DdlColumnNotNull", $"NOT NULL on {col.DataType.Kind} column '{col.Name}' is not recorded (evidence/r-q34-ddl-sweep/nn-long-accdb-dao, nn-text-accdb-dao, nn-memo-accdb-dao)"), out failure);
            }
            if (col.WithCompression && (route != SchemaRoute.Ado
                || col.DataType.Kind is not (DdlTypeKind.Text or DdlTypeKind.Memo)
                || col.Nullability != DdlNullability.Unspecified
                || col.Constraints.Count > 0))
            {
                return Fail(BindOpen("NotModelled.DdlWithCompression", $"WITH COMPRESSION on {route} {col.DataType.Kind} column '{col.Name}' with modifiers/constraints is recorded only for nullable, unconstrained ADO Text and Memo (evidence/r-q36-publication-bytes/create-feff-*)"), out failure);
            }
            if (col.DefaultExpression is not null && route != SchemaRoute.Ado)
            {
                return Fail(BindOpen("NotModelled.DdlDefault", $"DEFAULT on {route} CREATE TABLE column '{col.Name}' is not recorded (DAO rejects DEFAULT with 3290)"), out failure);
            }
            NewField boundField;
            switch (col.DataType.Kind)
            {
                case DdlTypeKind.YesNo:
                    boundField = new NewField(col.Name, NewFieldType.YesNo);
                    break;
                case DdlTypeKind.Byte:
                    boundField = new NewField(col.Name, NewFieldType.Byte);
                    break;
                case DdlTypeKind.Short:
                    boundField = new NewField(col.Name, NewFieldType.Short);
                    break;
                case DdlTypeKind.Long:
                    boundField = new NewField(col.Name, NewFieldType.Long, Required: required);
                    break;
                case DdlTypeKind.Counter:
                    if (col.DataType.Seed is int seed)
                    {
                        if (col.DataType.Increment is not int inc)
                        {
                            return Fail(BindOpen("NotModelled.DdlCounterSingleArg", $"single-argument COUNTER({seed}) on column '{col.Name}' is not recorded in r-q21-ddl-types"), out failure);
                        }
                        long initial = (long)seed - inc;
                        if (initial is < int.MinValue or > int.MaxValue)
                        {
                            return Fail(BindOpen("NotModelled.DdlCounterOverflow", $"COUNTER({seed}, {inc}) on column '{col.Name}': seed - increment overflows signed 32-bit int"), out failure);
                        }
                        boundField = new NewField(col.Name, NewFieldType.Counter, Seed: seed, Increment: inc);
                    }
                    else
                    {
                        boundField = new NewField(col.Name, NewFieldType.Counter);
                    }
                    break;
                case DdlTypeKind.Currency:
                    boundField = new NewField(col.Name, NewFieldType.Currency);
                    break;
                case DdlTypeKind.Single:
                    boundField = new NewField(col.Name, NewFieldType.Single);
                    break;
                case DdlTypeKind.Double:
                    boundField = new NewField(col.Name, NewFieldType.Double);
                    break;
                case DdlTypeKind.DateTime:
                    boundField = new NewField(col.Name, NewFieldType.DateTime);
                    break;
                case DdlTypeKind.Binary:
                {
                    // r-q21-ddl-types/col-binary-bare: bare BINARY defaults to 510 bytes (fixed).
                    int size = col.DataType.Size ?? 510;
                    if (size is < 1 or > 510)
                    {
                        return Fail(BindOpen("NotModelled.DdlBinarySize", $"BINARY({size}) on column '{col.Name}' is outside 1..510 (bounds not probed in r-q21-ddl-types)"), out failure);
                    }
                    boundField = new NewField(col.Name, NewFieldType.Binary, size);
                    break;
                }
                case DdlTypeKind.VarBinary:
                {
                    // r-q21-ddl-types Open: bare VARBINARY default length and upper bounds were not probed.
                    if (col.DataType.Size is not int size)
                    {
                        return Fail(BindOpen("NotModelled.DdlVarBinaryDefaultSize", $"bare VARBINARY on column '{col.Name}': default length is not probed in r-q21-ddl-types"), out failure);
                    }
                    if (size is < 1 or > 510)
                    {
                        return Fail(BindOpen("NotModelled.DdlBinarySize", $"VARBINARY({size}) on column '{col.Name}' is outside 1..510 (bounds not probed in r-q21-ddl-types)"), out failure);
                    }
                    boundField = new NewField(col.Name, NewFieldType.VarBinary, size);
                    break;
                }
                case DdlTypeKind.Text:
                {
                    int size = col.DataType.Size ?? 255;
                    if (size == 0)
                    {
                        // r-def-expr-sql/ddl-type-names-accdb accepts TEXT(0); SchemaWriter requires 1..255.
                        return Fail(BindOpen("NotModelled.DdlTextZeroSize", $"TEXT(0) on column '{col.Name}' is not modelled in SchemaWriter"), out failure);
                    }
                    boundField = new NewField(col.Name, NewFieldType.Text, size, Required: required, UnicodeCompression: col.WithCompression);
                    break;
                }
                case DdlTypeKind.Memo:
                    if (firstLvalIdx < 0)
                    {
                        firstLvalIdx = i;
                    }
                    boundField = new NewField(col.Name, NewFieldType.Memo, Required: required, UnicodeCompression: col.WithCompression);
                    break;
                case DdlTypeKind.LongBinary:
                    if (firstLvalIdx < 0)
                    {
                        firstLvalIdx = i;
                    }
                    boundField = new NewField(col.Name, NewFieldType.Ole);
                    break;
                case DdlTypeKind.Guid:
                    boundField = new NewField(col.Name, NewFieldType.Guid);
                    break;
                case DdlTypeKind.BigInt:
                    boundField = new NewField(col.Name, NewFieldType.BigInt);
                    break;
                case DdlTypeKind.DateTime2:
                    boundField = new NewField(col.Name, NewFieldType.DateTime2);
                    break;
                case DdlTypeKind.Decimal:
                {
                    if (route != SchemaRoute.Ado)
                    {
                        return Fail(BindOpen("NotModelled.DdlFieldType", $"CREATE TABLE column '{col.Name}' type Decimal is recorded only on the ADO route"), out failure);
                    }
                    int precision;
                    int scale;
                    bool implicitPrecision = false;
                    if (col.DataType.Precision is null)
                    {
                        // r-q21-ddl-types/col-decimal-ado-bare: bare DECIMAL defaults to (18, 0) on ACCDB (MDB unprobed, gated in SchemaWriter).
                        precision = 18;
                        scale = 0;
                        implicitPrecision = true;
                    }
                    else if (col.DataType.Scale is not int s)
                    {
                        return Fail(BindOpen("NotModelled.DdlDecimalSingleArg", $"single-argument DECIMAL({col.DataType.Precision}) on column '{col.Name}' is not probed in r-q21-ddl-types"), out failure);
                    }
                    else
                    {
                        precision = col.DataType.Precision.Value;
                        scale = s;
                    }
                    if (precision is < 1 or > 28)
                    {
                        // evidence/r-q-wire/dec-ddl-precision-limits calls 23, 28, 48: DECIMAL(29,0), DECIMAL(38,0), DECIMAL(0,0) -> ACE 3700.
                        return Fail(BindAce(3700, SqlMessages.InvalidDecimalPrecision), out failure);
                    }
                    if (scale < 0 || scale > precision)
                    {
                        // evidence/r-q-wire/dec-ddl-precision-limits call 33: DECIMAL(28,29) -> ACE 3701.
                        return Fail(BindAce(3701, SqlMessages.InvalidDecimalScale), out failure);
                    }
                    boundField = new NewField(col.Name, NewFieldType.Decimal, Precision: (byte)precision, Scale: (byte)scale, ImplicitDecimalPrecision: implicitPrecision);
                    break;
                }
                default:
                    return Fail(BindOpen("NotModelled.DdlFieldType", $"CREATE TABLE column '{col.Name}' type {col.DataType.Kind} is not modelled in SchemaWriter"), out failure);
            }
            if (col.DefaultExpression is not null)
            {
                boundField = boundField with { DefaultValue = col.DefaultExpression };
            }
            fields.Add(boundField);
        }

        List<NewIndex>? indexes = null;
        if (primaryKeys.Count == 1)
        {
            (string? rawPkName, IReadOnlyList<string> pkCols) = primaryKeys[0];
            // evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb: unnamed PRIMARY KEY generates Index_<8HEX>_<4HEX>_<4HEX>.
            bool pkGenerated = rawPkName is null;
            string pkName = rawPkName ?? SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
            if (pkCols.Count is < 1 or > 2)
            {
                return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", $"PRIMARY KEY with {pkCols.Count} columns is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/fk-table-2col-accdb-dao records 1-2 columns)"), out failure);
            }
            if (pkCols.Count > 1 && (uniqueConstraints.Count > 0 || firstLvalIdx >= 0 || foreignKeys.Count > 0))
            {
                return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", "2-column PRIMARY KEY combined with UNIQUE, FOREIGN KEY, or Memo/LongBinary columns is not modelled in SchemaWriter"), out failure);
            }
            var pkBoundCols = new List<string>(pkCols.Count);
            var pkBoundTypes = new List<DdlTypeKind>(pkCols.Count);
            int firstPkIdx = -1;
            int lastIndexedIdx = -1;
            foreach (string pkColName in pkCols)
            {
                if (!TryResolveFieldName(pkColName, colNames, sortOrder, out int pkIdx, out SqlFailure? pkUndecided) || pkIdx < 0)
                {
                    return Fail(pkUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(pkColName)), out failure);
                }
                DdlColumnDef pkCol = columns[pkIdx];
                pkBoundTypes.Add(pkCol.DataType.Kind);
                if (pkCol.Nullability == DdlNullability.NotNull && route != SchemaRoute.Ado)
                {
                    return Fail(BindOpen("NotModelled.DdlColumnNotNull", $"NOT NULL on PRIMARY KEY column '{pkCol.Name}' on {route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO)"), out failure);
                }
                pkBoundCols.Add(pkCol.Name);
                if (firstPkIdx < 0)
                {
                    firstPkIdx = pkIdx;
                }
                if (pkIdx > lastIndexedIdx)
                {
                    lastIndexedIdx = pkIdx;
                }
            }
            bool isRecordedTextLongPairPk = pkCols.Count == 2
                && route == SchemaRoute.Sql
                && pkBoundTypes[0] == DdlTypeKind.Text
                && pkBoundTypes[1] == DdlTypeKind.Long;
            if (!isRecordedTextLongPairPk)
            {
                for (int i = 0; i < pkBoundTypes.Count; i++)
                {
                    if (pkBoundTypes[i] is not (DdlTypeKind.Long or DdlTypeKind.Counter))
                    {
                        return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", $"PRIMARY KEY on {pkBoundTypes[i]} column '{pkBoundCols[i]}' is not modelled in SchemaWriter"), out failure);
                    }
                }
            }
            indexes = [new NewIndex(pkName, pkBoundCols, PrimaryKey: true, IsGeneratedName: pkGenerated)];

            if (uniqueConstraints.Count > 0)
            {
                // evidence/r-q34-ddl-sweep/uq-col-*, uq-table-2col-accdb-dao, lval-pk-uq-alltypes-*:
                // record one named inline or table-level UNIQUE constraint on 1-2 ascending Long/Text columns declared
                // after an inline single-column PRIMARY KEY; leave every other UNIQUE shape refused by name.
                if (uniqueConstraints.Count > 1 || !pkIsInline)
                {
                    return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "UNIQUE constraints other than one named UNIQUE constraint after an inline PRIMARY KEY are not modelled in SchemaWriter"), out failure);
                }
                (string? uqName, IReadOnlyList<string> uqCols) = uniqueConstraints[0];
                if (uqName is null)
                {
                    return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "unnamed UNIQUE constraints are not modelled in SchemaWriter"), out failure);
                }
                if (uqCols.Count is < 1 or > 2)
                {
                    return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE constraint with {uqCols.Count} columns is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/uq-* records 1-2 columns)"), out failure);
                }
                var uqBoundCols = new List<string>(uqCols.Count);
                foreach (string uqColName in uqCols)
                {
                    if (!TryResolveFieldName(uqColName, colNames, sortOrder, out int uqIdx, out SqlFailure? uqUndecided) || uqIdx < 0)
                    {
                        return Fail(uqUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(uqColName)), out failure);
                    }
                    DdlColumnDef uqCol = columns[uqIdx];
                    if (uqCol.DataType.Kind is not (DdlTypeKind.Long or DdlTypeKind.Text) || uqIdx <= firstPkIdx)
                    {
                        return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE on {uqCol.DataType.Kind} column '{uqCol.Name}' is not recorded (evidence/r-q34-ddl-sweep/uq-* and lval-pk-uq-alltypes-* record Long/Text columns after PRIMARY KEY)"), out failure);
                    }
                    if (uqCol.Nullability == DdlNullability.NotNull && route != SchemaRoute.Ado)
                    {
                        return Fail(BindOpen("NotModelled.DdlColumnNotNull", $"NOT NULL on UNIQUE column '{uqCol.Name}' on {route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO)"), out failure);
                    }
                    if (uqCol.WithCompression)
                    {
                        return Fail(BindOpen("NotModelled.DdlWithCompression", $"WITH COMPRESSION on UNIQUE column '{uqCol.Name}' is not recorded (evidence/r-q36-publication-bytes/create-feff-*)"), out failure);
                    }
                    uqBoundCols.Add(uqCol.Name);
                    if (uqIdx > lastIndexedIdx)
                    {
                        lastIndexedIdx = uqIdx;
                    }
                }
                if (firstLvalIdx >= 0 && !uniqueIsInline[0])
                {
                    return Fail(BindOpen("NotModelled.DdlLvalWithInlineConstraint", "table-level UNIQUE constraint alongside Memo/LongBinary columns is not recorded (evidence/r-q34-ddl-sweep/lval-pk-uq-alltypes-* records inline constraints only)"), out failure);
                }
                switch (DdlConstraintNameLookupClashOf(pkName, uqName, sortOrder, out string? clashUndecided))
                {
                    case FieldNameClash.Duplicate:
                        return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE constraint '{uqName}' clashes with PRIMARY KEY '{pkName}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                    case FieldNameClash.Undecided:
                        return Fail(BindOpen("NotModelled.DdlFieldNamePair", clashUndecided!), out failure);
                }
                indexes.Add(new NewIndex(uqName, uqBoundCols, PrimaryKey: false, Unique: true));
            }

            if (firstLvalIdx >= 0)
            {
                if (!pkIsInline)
                {
                    return Fail(BindOpen("NotModelled.DdlLvalWithInlineConstraint", "table-level PRIMARY KEY alongside Memo/LongBinary columns is not recorded (evidence/r-q34-ddl-sweep/lval-pk-memo-accdb-dao records inline constraints only)"), out failure);
                }
                if (firstLvalIdx <= lastIndexedIdx)
                {
                    return Fail(BindOpen("NotModelled.DdlLvalWithInlineConstraint", "Memo/LongBinary column declared before an inline PRIMARY KEY or UNIQUE column is not recorded (evidence/r-q34-ddl-sweep/lval-pk-memo-accdb-dao and lval-pk-uq-alltypes-accdb-dao declare every LVAL column after every indexed column)"), out failure);
                }
            }
        }
        else if (uniqueConstraints.Count > 0)
        {
            return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "UNIQUE constraints without a PRIMARY KEY are not modelled in SchemaWriter"), out failure);
        }

        NewForeignKey? foreignKey = null;
        if (foreignKeys.Count > 0)
        {
            if (foreignKeys.Count > 1)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", "multiple FOREIGN KEY constraints in one CREATE TABLE are not modelled in SchemaWriter"), out failure);
            }
            if (primaryKeys.Count != 1 || indexes is null || indexes[0].Fields.Count != 1)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", "CREATE TABLE with FOREIGN KEY requires one single-column PRIMARY KEY (evidence/r-q34-ddl-sweep/fk-*)"), out failure);
            }
            if (uniqueConstraints.Count > 0 && route != SchemaRoute.Ado)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", "CREATE TABLE combining FOREIGN KEY with UNIQUE on non-ADO route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO)"), out failure);
            }
            if (stmt.Columns.Any(c => c.Nullability == DdlNullability.NotNull) && route != SchemaRoute.Ado)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", "CREATE TABLE combining FOREIGN KEY with NOT NULL columns on non-ADO route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO)"), out failure);
            }

            (string? fkName, IReadOnlyList<string> fkCols, string refTableName, IReadOnlyList<string>? refCols, bool onDeleteCascade, bool onUpdateCascade) = foreignKeys[0];
            if (fkName is null)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", "unnamed FOREIGN KEY constraint is not modelled in SchemaWriter"), out failure);
            }
            if ((onDeleteCascade || onUpdateCascade) && route != SchemaRoute.Ado)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKeyAction", "ON DELETE/UPDATE CASCADE is recorded only on the ADO route (evidence/r-q34-ddl-sweep/fk-cascade-*-ado, r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*)"), out failure);
            }
            if (NamesEqual(stmt.TableName, refTableName))
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", "self-referencing FOREIGN KEY is not modelled in SchemaWriter"), out failure);
            }
            if (fkCols.Count is < 1 or > 2)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", $"FOREIGN KEY with {fkCols.Count} columns is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/fk-* records 1-2 columns)"), out failure);
            }
            var fkBoundCols = new List<string>(fkCols.Count);
            foreach (string fkColName in fkCols)
            {
                if (!TryResolveFieldName(fkColName, colNames, sortOrder, out int fkIdx, out SqlFailure? fkUndecided) || fkIdx < 0)
                {
                    return Fail(fkUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColName)), out failure);
                }
                DdlColumnDef fkCol = columns[fkIdx];
                if (fkCol.DataType.Kind != DdlTypeKind.Long)
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", $"FOREIGN KEY on {fkCol.DataType.Kind} column '{fkCol.Name}' is not recorded (evidence/r-q34-ddl-sweep/fk-* records Long columns only)"), out failure);
                }
                foreach (string pkColName in indexes[0].Fields)
                {
                    switch (DdlFieldNameLookupClashOf(pkColName, fkCol.Name, sortOrder, out string? pkFkUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return Fail(BindOpen("NotModelled.DdlForeignKey", $"CREATE TABLE FOREIGN KEY '{fkName}' overlaps child PRIMARY KEY column '{pkColName}' (1-to-1 / PK-overlapping FOREIGN KEY is not recorded in evidence/r-q34-ddl-sweep/fk-*)"), out failure);
                        case FieldNameClash.Undecided:
                            return Fail(BindOpen("NotModelled.DdlFieldNamePair", pkFkUndecided!), out failure);
                    }
                }
                fkBoundCols.Add(fkCol.Name);
            }
            switch (DdlConstraintNameLookupClashOf(indexes[0].Name, fkName, sortOrder, out string? fkClashUndecided))
            {
                case FieldNameClash.Duplicate:
                    return Fail(BindOpen("NotModelled.DdlForeignKey", $"FOREIGN KEY '{fkName}' clashes with PRIMARY KEY '{indexes[0].Name}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                case FieldNameClash.Undecided:
                    return Fail(BindOpen("NotModelled.DdlFieldNamePair", fkClashUndecided!), out failure);
            }
            if (!TryResolveReferencedColumns(database, sortOrder, refTableName, refCols, out List<string>? refBoundCols, out SqlFailure? refFailure))
            {
                return Fail(refFailure!, out failure);
            }
            if (database is ISqlSchemaDatabase sdParentUse && sdParentUse.IsTableInUse(refTableName))
            {
                return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", $"held referenced parent table '{refTableName}' in CREATE TABLE FOREIGN KEY"), out failure);
            }
            foreignKey = new NewForeignKey(fkName, fkBoundCols, refTableName, refBoundCols!, onDeleteCascade, onUpdateCascade);
        }

        NewCheckConstraint? checkConstraint = null;
        if (checkConstraints.Count > 0)
        {
            if (route != SchemaRoute.Ado)
            {
                return Fail(BindAce(3289, SqlMessages.ConstraintSyntaxError), out failure);
            }
            if (checkConstraints.Count > 1)
            {
                return Fail(BindOpen("NotModelled.DdlCreateTableCheck", "multiple CHECK constraints in one CREATE TABLE are not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records one)"), out failure);
            }
            (string? chkName, string chkExpr) = checkConstraints[0];
            if (chkName is null)
            {
                return Fail(BindOpen("NotModelled.DdlCreateTableCheck", "unnamed CHECK constraint in CREATE TABLE is not recorded"), out failure);
            }
            if (!TryBindCreateTableCheckColumn(chkExpr, columns, colNames, sortOrder, out string? chkColName, out SqlFailure? chkFail))
            {
                return Fail(chkFail!, out failure);
            }
            checkConstraint = new NewCheckConstraint(chkName, chkColName!, chkExpr.Trim());
        }

        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.CreateTable, CreateTable: new CreateTableRequest(stmt.TableName, fields, route, indexes, foreignKey, CheckConstraint: checkConstraint));
    }

    private static bool TryBindCreateTableCheckColumn(
        string expression,
        IReadOnlyList<DdlColumnDef> columns,
        IReadOnlyList<string> colNames,
        TextSortOrder? sortOrder,
        out string? columnName,
        out SqlFailure? failure)
    {
        columnName = null;
        failure = null;
        string trimmed = expression.Trim();
        if (CheckConstraintExpression.TryParse(trimmed, out CheckConstraintExpression? single, out _))
        {
            if (!TryResolveFieldName(single!.ColumnName, colNames, sortOrder, out int idx, out SqlFailure? undecided))
            {
                failure = undecided;
                return false;
            }
            if (idx < 0)
            {
                failure = BindOpen("NotModelled.DdlCheckUnknownColumn", $"CHECK constraint references unknown column '{single.ColumnName}'");
                return false;
            }
            columnName = columns[idx].Name;
            return true;
        }
        // r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb: "Score >= 0 AND Score <= 100"
        int andIdx = trimmed.IndexOf(" AND ", StringComparison.OrdinalIgnoreCase);
        if (andIdx > 0 && trimmed.IndexOf(" AND ", andIdx + 5, StringComparison.OrdinalIgnoreCase) < 0)
        {
            string left = trimmed[..andIdx].Trim();
            string right = trimmed[(andIdx + 5)..].Trim();
            if (CheckConstraintExpression.TryParse(left, out CheckConstraintExpression? leftParsed, out _)
                && CheckConstraintExpression.TryParse(right, out CheckConstraintExpression? rightParsed, out _)
                && leftParsed!.LiteralKind == CheckLiteralKind.Long
                && rightParsed!.LiteralKind == CheckLiteralKind.Long)
            {
                if (!TryResolveFieldName(leftParsed.ColumnName, colNames, sortOrder, out int lIdx, out SqlFailure? lUndecided))
                {
                    failure = lUndecided;
                    return false;
                }
                if (!TryResolveFieldName(rightParsed.ColumnName, colNames, sortOrder, out int rIdx, out SqlFailure? rUndecided))
                {
                    failure = rUndecided;
                    return false;
                }
                if (lIdx >= 0 && lIdx == rIdx && columns[lIdx].DataType.Kind == DdlTypeKind.Long)
                {
                    columnName = columns[lIdx].Name;
                    return true;
                }
            }
        }
        failure = BindOpen("NotModelled.DdlCheckExpression", $"CHECK expression '{trimmed}' in CREATE TABLE is outside the recorded single-column comparison / Long AND-range subset");
        return false;
    }

    // ---- CREATE/DROP VIEW & PROCEDURE (ADO) ------------------------------------------------------------------------

    private static BoundDdl? BindCreateView(CreateViewStatement stmt, out SqlFailure? failure, SchemaRoute route)
    {
        if (route != SchemaRoute.Ado)
        {
            return Fail(BindAce(3290, SqlMessages.CreateTableSyntaxError), out failure);
        }
        if (!IsValidObjectName(stmt.ViewName))
        {
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.ViewName)), out failure);
        }
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(stmt.SelectSql, isAdoDdl: true, allowOwnerAccess: true);
        if (!compiled.Succeeded)
        {
            return Fail(compiled.Failure!, out failure);
        }
        if (compiled.Family != QueryFamily.Select)
        {
            return Fail(BindOpen("NotModelled.DdlCreateViewBody", $"CREATE VIEW '{stmt.ViewName}' with non-SELECT body ({compiled.Family}) is not recorded"), out failure);
        }
        if (compiled.Rows!.Any(r => r.Attribute == QueryAttributes.Parameter))
        {
            return Fail(BindOpen("NotModelled.DdlCreateViewParameters", $"CREATE VIEW '{stmt.ViewName}' with PARAMETERS is not recorded (r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb)"), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.CreateQuery, CreateQuery: new CreateQueryDefRequest(stmt.ViewName, compiled.Family, compiled.Rows!, IsAdoDdl: true));
    }

    private static BoundDdl? BindCreateProcedure(CreateProcedureStatement stmt, out SqlFailure? failure, SchemaRoute route)
    {
        if (route != SchemaRoute.Ado)
        {
            return Fail(BindAce(3290, SqlMessages.CreateTableSyntaxError), out failure);
        }
        if (!IsValidObjectName(stmt.ProcedureName))
        {
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.ProcedureName)), out failure);
        }
        string effectiveSql = stmt.BodySql;
        if (stmt.Parameters.Count > 0)
        {
            var sb = new StringBuilder("PARAMETERS ");
            for (int i = 0; i < stmt.Parameters.Count; i++)
            {
                DdlProcedureParameter p = stmt.Parameters[i];
                if (i > 0)
                {
                    sb.Append(", ");
                }
                sb.Append(p.Name).Append(' ');
                switch (p.DataType.Kind)
                {
                    case DdlTypeKind.Long:
                        sb.Append("Long");
                        break;
                    case DdlTypeKind.Text when p.DataType.Size is > 0 and int sz:
                        sb.Append("Text(").Append(sz).Append(')');
                        break;
                    default:
                        return Fail(BindOpen("NotModelled.DdlProcedureParameterType", $"CREATE PROCEDURE parameter '{p.Name}' of type {p.DataType.Kind} (size {p.DataType.Size?.ToString() ?? "none"}) is not recorded (r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-* records LONG and TEXT(n))"), out failure);
                }
            }
            sb.Append("; ").Append(stmt.BodySql);
            effectiveSql = sb.ToString();
        }
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(effectiveSql, isAdoDdl: true);
        if (!compiled.Succeeded)
        {
            return Fail(compiled.Failure!, out failure);
        }
        if (compiled.Family is not (QueryFamily.Select or QueryFamily.Update))
        {
            return Fail(BindOpen("NotModelled.DdlCreateProcedureBody", $"CREATE PROCEDURE '{stmt.ProcedureName}' with body family {compiled.Family} is not recorded (r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-* records SELECT and UPDATE)"), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.CreateQuery, CreateQuery: new CreateQueryDefRequest(stmt.ProcedureName, compiled.Family, compiled.Rows!, IsAdoDdl: true));
    }

    private static BoundDdl? BindDropQuery(DdlStatement stmt, string name, out SqlFailure? failure, SchemaRoute route)
    {
        if (route != SchemaRoute.Ado)
        {
            return Fail(BindAce(3295, SqlMessages.DropSyntaxError), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.DropQuery, DropQueryName: name);
    }

    private static bool TryResolveReferencedColumns(
        ISqlDatabase database,
        TextSortOrder? sortOrder,
        string refTableName,
        IReadOnlyList<string>? refColumns,
        out List<string>? resolvedColumns,
        out SqlFailure? failure)
    {
        resolvedColumns = null;
        failure = null;
        TableDefinition? refTable = FindTable(database, refTableName);
        if (refTable is null)
        {
            failure = BindAce(3371, SqlMessages.CannotFindTableOrConstraint);
            return false;
        }
        if (refColumns is null)
        {
            LogicalIndex? pkLogical = refTable.LogicalIndexes.FirstOrDefault(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType);
            PhysicalIndex? pkPhys = pkLogical is null ? null : refTable.PhysicalIndexes.FirstOrDefault(pi => pi.Number == pkLogical.PhysicalNumber);
            if (pkPhys is null)
            {
                failure = BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                return false;
            }
            var cols = new List<string>(pkPhys.Columns.Count);
            foreach (IndexColumn ic in pkPhys.Columns)
            {
                ColumnDescriptor? c = refTable.Columns.FirstOrDefault(col => col.PhysicalNumber == ic.PhysicalNumber);
                if (c is null)
                {
                    failure = BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                    return false;
                }
                cols.Add(c.Name);
            }
            resolvedColumns = cols;
            return true;
        }
        IReadOnlyList<string> refColNames = [.. refTable.Columns.Select(col => col.Name)];
        var explicitCols = new List<string>(refColumns.Count);
        foreach (string rc in refColumns)
        {
            if (!TryResolveFieldName(rc, refColNames, sortOrder, out int rcIdx, out SqlFailure? rcUndecided))
            {
                failure = rcUndecided;
                return false;
            }
            if (rcIdx < 0)
            {
                failure = BindAce(3409, SqlMessages.InvalidIndexOrRelationField(rc));
                return false;
            }
            explicitCols.Add(refTable.Columns[rcIdx].Name);
        }
        resolvedColumns = explicitCols;
        return true;
    }

    private static SqlFailure? ValidateDataType(string colName, DdlDataType dataType, ref int counterCount)
    {
        if (dataType.Kind == DdlTypeKind.Counter)
        {
            if (dataType.Increment == 0)
            {
                // r-def-expr-sql/ddl-counter-seed-increment: Cs4 COUNTER(1, 0) -> 3001.
                return BindAce(3001, SqlMessages.InvalidArgument);
            }
            counterCount++;
            if (counterCount > 1)
            {
                // r-def-expr-sql/ddl-counter-seed-increment: Cs11 -> 3090.
                return BindAce(3090, SqlMessages.MultipleAutoNumber);
            }
        }
        if (dataType.Kind == DdlTypeKind.Text && dataType.Size > 255)
        {
            // r-def-expr-sql/ddl-type-names-accdb: TEXT(256) / VARCHAR(256) -> 3382.
            return BindAce(3382, SqlMessages.FieldSizeTooLong(colName));
        }
        return null;
    }

    private static SqlFailure? ValidateForeignKey(
        ISqlDatabase database,
        TextSortOrder? sortOrder,
        string? creatingTable,
        IReadOnlyList<DdlColumnDef>? creatingCols,
        List<(string? Name, IReadOnlyList<string> Columns)>? creatingPks,
        List<(string? Name, IReadOnlyList<string> Columns)>? creatingUqs,
        IReadOnlyList<string> fkColumns,
        string refTableName,
        IReadOnlyList<string>? refColumns,
        TableDefinition? alterSourceTable = null)
    {
        IReadOnlyList<string>? creatingColNames = creatingCols is null ? null : [.. creatingCols.Select(c => c.Name)];
        bool selfRef = creatingTable is not null && NamesEqual(creatingTable, refTableName);
        if (selfRef)
        {
            IReadOnlyList<string> targetCols;
            if (refColumns is null)
            {
                if (creatingPks is null || creatingPks.Count == 0)
                {
                    return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                }
                targetCols = creatingPks[0].Columns;
            }
            else
            {
                targetCols = refColumns;
                foreach (string rc in targetCols)
                {
                    if (!TryResolveFieldName(rc, creatingColNames!, sortOrder, out int rcIdx, out SqlFailure? rcUndecided))
                    {
                        return rcUndecided;
                    }
                    if (rcIdx < 0)
                    {
                        return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(rc));
                    }
                }
            }
            if (fkColumns.Count != targetCols.Count)
            {
                return BindAce(3368, SqlMessages.RelationshipColumnMismatch);
            }
            for (int i = 0; i < fkColumns.Count; i++)
            {
                if (!TryResolveFieldName(fkColumns[i], creatingColNames!, sortOrder, out int fkIdx, out SqlFailure? fkUndecided))
                {
                    return fkUndecided;
                }
                if (fkIdx < 0)
                {
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColumns[i]));
                }
                if (!TryResolveFieldName(targetCols[i], creatingColNames!, sortOrder, out int pkIdx, out SqlFailure? pkUndecided))
                {
                    return pkUndecided;
                }
                if (pkIdx < 0)
                {
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(targetCols[i]));
                }
                byte fkType = DdlTypeToNativeType(creatingCols![fkIdx].DataType.Kind);
                byte pkType = DdlTypeToNativeType(creatingCols![pkIdx].DataType.Kind);
                if (fkType != pkType)
                {
                    return BindOpen("NotModelled.DdlForeignKeyTypeMismatch", "foreign key column type mismatch in SQL DDL (3368 is recorded only for DAO CreateRelation and SQL column-count mismatch)");
                }
            }
            if (!TryMatchesConstraint(creatingPks, targetCols, sortOrder, out bool matchesPk, out SqlFailure? pkMatchUndecided))
            {
                return pkMatchUndecided;
            }
            if (!TryMatchesConstraint(creatingUqs, targetCols, sortOrder, out bool matchesUq, out SqlFailure? uqMatchUndecided))
            {
                return uqMatchUndecided;
            }
            if (!matchesPk && !matchesUq)
            {
                return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
            }
            return null;
        }

        TableDefinition? refTable = FindTable(database, refTableName);
        if (refTable is null)
        {
            // r-def-expr-sql/ddl-fk-actions: Fx3 REFERENCES Nope (ID) -> 3371.
            return BindAce(3371, SqlMessages.CannotFindTableOrConstraint);
        }

        List<ColumnDescriptor> targetDescriptors;
        if (refColumns is null)
        {
            LogicalIndex? pkLogical = refTable.LogicalIndexes.FirstOrDefault(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType);
            PhysicalIndex? pkPhys = pkLogical is null ? null : refTable.PhysicalIndexes.FirstOrDefault(pi => pi.Number == pkLogical.PhysicalNumber);
            if (pkPhys is null)
            {
                return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
            }
            targetDescriptors = [];
            foreach (IndexColumn ic in pkPhys.Columns)
            {
                ColumnDescriptor? c = refTable.Columns.FirstOrDefault(col => col.PhysicalNumber == ic.PhysicalNumber);
                if (c is null)
                {
                    return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                }
                targetDescriptors.Add(c);
            }
        }
        else
        {
            IReadOnlyList<string> refColNames = [.. refTable.Columns.Select(col => col.Name)];
            targetDescriptors = new List<ColumnDescriptor>(refColumns.Count);
            foreach (string rc in refColumns)
            {
                if (!TryResolveFieldName(rc, refColNames, sortOrder, out int rcIdx, out SqlFailure? rcUndecided))
                {
                    return rcUndecided;
                }
                if (rcIdx < 0)
                {
                    // r-def-expr-sql/ddl-fk-actions: Fx4 REFERENCES Fp1 (Nope) -> 3409.
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(rc));
                }
                targetDescriptors.Add(refTable.Columns[rcIdx]);
            }
        }

        if (fkColumns.Count != targetDescriptors.Count)
        {
            // r-def-expr-sql/ddl-fk-actions: Fx2, Fx8 -> 3368.
            return BindAce(3368, SqlMessages.RelationshipColumnMismatch);
        }
        IReadOnlyList<string>? alterColNames = alterSourceTable is null ? null : [.. alterSourceTable.Columns.Select(c => c.Name)];
        for (int i = 0; i < fkColumns.Count; i++)
        {
            byte fkType;
            int foundCreating = -1;
            if (creatingColNames is not null)
            {
                if (!TryResolveFieldName(fkColumns[i], creatingColNames, sortOrder, out foundCreating, out SqlFailure? fkUndecided))
                {
                    return fkUndecided;
                }
            }
            if (foundCreating >= 0)
            {
                fkType = DdlTypeToNativeType(creatingCols![foundCreating].DataType.Kind);
            }
            else if (alterColNames is not null)
            {
                if (!TryResolveFieldName(fkColumns[i], alterColNames, sortOrder, out int foundExisting, out SqlFailure? fkUndecided))
                {
                    return fkUndecided;
                }
                if (foundExisting < 0)
                {
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColumns[i]));
                }
                fkType = alterSourceTable!.Columns[foundExisting].TypeCode;
            }
            else
            {
                return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColumns[i]));
            }
            if (fkType != targetDescriptors[i].TypeCode)
            {
                return BindOpen("NotModelled.DdlForeignKeyTypeMismatch", "foreign key column type mismatch in SQL DDL (3368 is recorded only for DAO CreateRelation and SQL column-count mismatch)");
            }
        }

        bool targetHasUnique = refTable.PhysicalIndexes.Any(pi =>
            pi.Unique(D.IndexDescriptor)
            && pi.Columns.Count == targetDescriptors.Count
            && Enumerable.Range(0, targetDescriptors.Count).All(i => pi.Columns[i].PhysicalNumber == targetDescriptors[i].PhysicalNumber));
        if (!targetHasUnique)
        {
            // r-def-expr-sql/ddl-fk-actions: Fx5 REFERENCES Fc1 (PID) -> 3609.
            return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
        }
        return null;
    }

    private static bool TryMatchesConstraint(
        List<(string? Name, IReadOnlyList<string> Columns)>? list,
        IReadOnlyList<string> cols,
        TextSortOrder? sortOrder,
        out bool matched,
        out SqlFailure? undecided)
    {
        matched = false;
        undecided = null;
        if (list is null)
        {
            return true;
        }
        foreach ((_, IReadOnlyList<string> c) in list)
        {
            if (c.Count != cols.Count)
            {
                continue;
            }
            bool allMatch = true;
            for (int i = 0; i < cols.Count; i++)
            {
                switch (DdlFieldNameLookupClashOf(c[i], cols[i], sortOrder, out string? why))
                {
                    case FieldNameClash.Undecided:
                        undecided = BindOpen("NotModelled.DdlFieldNamePair", why!);
                        return false;
                    case FieldNameClash.None:
                        allMatch = false;
                        break;
                }
                if (!allMatch)
                {
                    break;
                }
            }
            if (allMatch)
            {
                matched = true;
                return true;
            }
        }
        return true;
    }

    private static byte DdlTypeToNativeType(DdlTypeKind kind) => kind switch
    {
        DdlTypeKind.YesNo => NativeTypes.Boolean,
        DdlTypeKind.Byte => NativeTypes.Byte,
        DdlTypeKind.Short => NativeTypes.Integer,
        DdlTypeKind.Long or DdlTypeKind.Counter => NativeTypes.Long,
        DdlTypeKind.Currency => NativeTypes.Currency,
        DdlTypeKind.Single => NativeTypes.Single,
        DdlTypeKind.Double => NativeTypes.Double,
        DdlTypeKind.DateTime => NativeTypes.DateTime,
        DdlTypeKind.Binary or DdlTypeKind.VarBinary => NativeTypes.Binary,
        DdlTypeKind.Text => NativeTypes.Text,
        DdlTypeKind.LongBinary => NativeTypes.Ole,
        DdlTypeKind.Memo => NativeTypes.Memo,
        DdlTypeKind.Guid => NativeTypes.Guid,
        DdlTypeKind.Numeric => NativeTypes.Numeric,
        _ => 0,
    };

    // ---- CREATE [UNIQUE] INDEX -------------------------------------------------------------------------------------

    private static BoundDdl? BindCreateIndex(CreateIndexStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        bool linked = IsLinked(database, stmt.TableName);
        TableDefinition? table = linked ? null : FindTable(database, stmt.TableName);
        bool inUse = table is not null && database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(stmt.TableName);

        if (!IsValidObjectName(stmt.IndexName))
        {
            if (linked || table is null || inUse)
            {
                return Fail(BindOpen("NotModelled.DdlErrorPrecedence", $"invalid index name '{stmt.IndexName}' against linked, missing, or in-use table '{stmt.TableName}'"), out failure);
            }
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.IndexName)), out failure);
        }
        if (linked)
        {
            return Fail(BindAce(3611, SqlMessages.CannotDdlLinkedTable), out failure);
        }
        if (table is null)
        {
            // r-def-expr-sql/ddl-index-forms: ix9 ON Nope -> 3371.
            return Fail(BindAce(3371, SqlMessages.CannotFindTableOrConstraint), out failure);
        }

        TextSortOrder? sortOrder = ResolveDdlSortOrder(database);
        SqlFailure? indexErr = ValidateCreateIndexBody(stmt, table, sortOrder, out List<ColumnDescriptor>? boundCols);
        if (inUse)
        {
            if (indexErr is not null)
            {
                return Fail(indexErr.IsNotModelled
                    ? indexErr
                    : BindOpen("NotModelled.DdlTableInUsePrecedence", $"held table '{stmt.TableName}' meets another CREATE INDEX error ({indexErr.Number})"), out failure);
            }
            // Recorded: CREATE UNIQUE INDEX on a held table fails 3211 before runtime duplicate-row 3022.
            return Fail(BindAce(3211, SqlMessages.TableInUse(stmt.TableName)), out failure);
        }
        if (indexErr is not null)
        {
            return Fail(indexErr, out failure);
        }

        // ---- Lowering to SchemaWriter.CreateIndexRequest ----

        bool primary = (stmt.Options & DdlIndexOptions.Primary) != 0;
        bool disallowNull = (stmt.Options & DdlIndexOptions.DisallowNull) != 0;
        bool ignoreNull = (stmt.Options & DdlIndexOptions.IgnoreNull) != 0;
        if ((primary && (disallowNull || ignoreNull)) || (disallowNull && ignoreNull))
        {
            return Fail(BindOpen("NotModelled.DdlIndexOptions", "combining WITH PRIMARY with DISALLOW/IGNORE NULL, or DISALLOW NULL with IGNORE NULL, is not recorded in r-q21-ddl-types"), out failure);
        }
        // b3dde04c73.a1 & sort3-fr-accdb / sort3-fr-mdb: allow recorded 3-column non-unique (Text, Long, Double) shape IX_FKN3
        // and 2-column non-unique (Double, Text) shape IX_FDK alongside existing 1-2 col and 3-col UNIQUE Long shapes.
        bool allowedThreeColMixedFr = stmt.Columns.Count == 3
            && route == SchemaRoute.Sql
            && !stmt.Unique && !primary && !disallowNull && !ignoreNull
            && !stmt.Columns.Any(c => c.Descending)
            && boundCols![0].TypeCode == NativeTypes.Text
            && boundCols[1].TypeCode == NativeTypes.Long
            && boundCols[2].TypeCode == NativeTypes.Double;
        if (stmt.Columns.Count is < 1 or > 3
            || (stmt.Columns.Count == 3 && !allowedThreeColMixedFr && (!stmt.Unique || primary || disallowNull || ignoreNull || !boundCols!.All(c => c.TypeCode == NativeTypes.Long))))
        {
            return Fail(BindOpen("NotModelled.DdlIndexShape", $"CREATE INDEX with {stmt.Columns.Count} columns is not modelled in SchemaWriter (r-q11/r-q21 record 1–2 columns; r-q58 records 3-column UNIQUE Long)"), out failure);
        }
        bool hasExtendedTwoColMix = stmt.Columns.Count == 2
            && !stmt.Unique
            && !primary
            && !disallowNull
            && !ignoreNull
            && ((boundCols![0].TypeCode == NativeTypes.Long && stmt.Columns[0].Descending
                && boundCols[1].TypeCode == NativeTypes.Double && !stmt.Columns[1].Descending)
                || (route == SchemaRoute.Sql
                    && boundCols[0].TypeCode == NativeTypes.Double && !stmt.Columns[0].Descending
                    && boundCols[1].TypeCode == NativeTypes.Text && !stmt.Columns[1].Descending));
        for (int i = 0; i < boundCols!.Count; i++)
        {
            ColumnDescriptor col = boundCols[i];
            if (col.TypeCode is NativeTypes.Long or NativeTypes.Text)
            {
                continue;
            }
            if (col.TypeCode is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Memo
                or NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt or NativeTypes.ExtendedDateTime)
            {
                bool allowedDoubleIgnoreNull = col.TypeCode == NativeTypes.Double && ignoreNull && !primary && !stmt.Unique && !disallowNull && stmt.Columns.Count == 1;
                bool allowedMixedDouble = col.TypeCode == NativeTypes.Double && (hasExtendedTwoColMix || allowedThreeColMixedFr);
                if (route != SchemaRoute.Sql || (!allowedMixedDouble && (stmt.Columns.Count != 1 || primary || disallowNull || (ignoreNull && !allowedDoubleIgnoreNull))))
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", $"CREATE INDEX on native type 0x{col.TypeCode:X2} via {route} with {stmt.Columns.Count} column(s) or PRIMARY/DISALLOW NULL/IGNORE NULL options is not recorded (r-q44/r-q47/r-q49/r-q51/r-q59 record supported options only)"), out failure);
                }
                if (col.TypeCode == NativeTypes.Memo && stmt.Columns[i].Descending)
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", "descending CREATE INDEX on Memo (0x0C) is not recorded (evidence/r-q44-ddl-alter-types/ixtype-memo-* records ascending only)"), out failure);
                }
                if (stmt.Unique && col.TypeCode is NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt)
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", $"CREATE UNIQUE INDEX on native type 0x{col.TypeCode:X2} is not recorded (r-q47/r-q51 record non-unique single-column CREATE INDEX only)"), out failure);
                }
                if (stmt.Unique && col.TypeCode == NativeTypes.ExtendedDateTime && stmt.Columns[i].Descending)
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", "descending CREATE UNIQUE INDEX on ExtendedDateTime (0x14) is not recorded (r-q49 records ascending UNIQUE only)"), out failure);
                }
                continue;
            }
            return Fail(BindOpen("NotModelled.DdlIndexKeyType", $"CREATE INDEX on native type 0x{col.TypeCode:X2} is not modelled in SchemaWriter (r-q11/r-q21/r-q44/r-q47/r-q49/r-q51 record Long, Text, Double, DateTime, GUID, Memo, Numeric, Binary, BigInt, and ExtendedDateTime)"), out failure);
        }

        var newIndex = new NewIndex(
            stmt.IndexName,
            [.. boundCols.Select(c => c.Name)],
            PrimaryKey: primary,
            Unique: stmt.Unique,
            DisallowNull: disallowNull,
            IgnoreNull: ignoreNull,
            Descending: stmt.Columns.Any(c => c.Descending) ? [.. stmt.Columns.Select(c => c.Descending)] : null);

        failure = null;
        return new BoundDdl(
            stmt,
            BoundDdlKind.CreateIndex,
            CreateIndex: new CreateIndexRequest(stmt.TableName, newIndex, route));
    }

    private static SqlFailure? ValidateCreateIndexBody(
        CreateIndexStatement stmt,
        TableDefinition table,
        TextSortOrder? sortOrder,
        out List<ColumnDescriptor>? boundCols)
    {
        boundCols = null;
        if (stmt.Columns.Count > 10)
        {
            // r-def-expr-sql/ddl-name-and-size-limits: IX_W11 -> 3277.
            return BindAce(3277, SqlMessages.TooManyIndexFields);
        }
        if (table.LogicalIndexes.Any(li => NamesEqual(li.Name, stmt.IndexName)))
        {
            // r-cat-1/names: duplicate index name -> 3375.
            return BindAce(3375, SqlMessages.IndexAlreadyExists(stmt.TableName, stmt.IndexName));
        }
        if ((stmt.Options & DdlIndexOptions.Primary) != 0
            && table.LogicalIndexes.Any(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType))
        {
            // r-def-expr-sql/ddl-index-forms: ix4/ix5 WITH PRIMARY when PK exists -> 3283.
            return BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists);
        }

        IReadOnlyList<string> tableColNames = [.. table.Columns.Select(c => c.Name)];
        var seenCols = new List<string>(stmt.Columns.Count);
        var cols = new List<ColumnDescriptor>(stmt.Columns.Count);
        foreach (DdlIndexColumn ic in stmt.Columns)
        {
            if (!TryResolveFieldName(ic.Name, seenCols, sortOrder, out int seenIdx, out SqlFailure? dupUndecided))
            {
                return dupUndecided;
            }
            if (seenIdx >= 0)
            {
                // r-def-expr-sql/ddl-index-forms: ixg ON Dm (N, N) -> 3285.
                return BindAce(3285, SqlMessages.InvalidIndexDefinition);
            }
            seenCols.Add(ic.Name);
            if (!TryResolveFieldName(ic.Name, tableColNames, sortOrder, out int colIdx, out SqlFailure? lookupUndecided))
            {
                return lookupUndecided;
            }
            if (colIdx < 0 || table.Columns[colIdx].TypeCode == NativeTypes.Ole)
            {
                // r-def-expr-sql/ddl-index-forms (ix8), r-q-cursor-dao/index-nonindexable-types -> 3409.
                return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(ic.Name));
            }
            cols.Add(table.Columns[colIdx]);
        }

        if (table.LogicalIndexes.Count >= 32)
        {
            // r-def-expr-sql/ddl-name-and-size-limits: IX_X33 -> 3626.
            return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
        }
        boundCols = cols;
        return null;
    }

    // ---- DROP TABLE ------------------------------------------------------------------------------------------------

    private static BoundDdl? BindDropTable(DropTableStatement stmt, ISqlDatabase database, out SqlFailure? failure)
    {
        if (stmt.TableNames.Count > 1)
        {
            // Only the all-present multi-name DROP TABLE success is recorded; any multi-name DROP TABLE is refused by name (B11).
            return Fail(BindOpen("NotModelled.DdlMultiDropTable", "DROP TABLE with multiple tables in one statement is not modelled"), out failure);
        }

        string name = stmt.TableNames[0];
        if (IsLinked(database, name))
        {
            return Fail(BindOpen("NotModelled.DdlDropLinkedTable", $"DROP TABLE of linked table '{name}' is not modelled in SchemaWriter"), out failure);
        }
        if (FindTable(database, name) is null)
        {
            // r-def-expr-sql/ddl-drop-and-missing-objects, r-sql-2-3/act-ddl-objects: missing table -> 3376.
            return Fail(BindAce(3376, SqlMessages.TableDoesNotExist(name)), out failure);
        }
        bool inUse = database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(name);
        bool inRel = database is ISqlSchemaDatabase sd && sd.IsTableInRelationship(name);
        if (inUse && inRel)
        {
            return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", $"held table '{name}' meets relationship error 3281 in DROP TABLE"), out failure);
        }
        if (inUse)
        {
            return Fail(BindAce(3211, SqlMessages.TableInUse(name)), out failure);
        }
        if (inRel)
        {
            // r-def-expr-sql/ddl-drop-and-missing-objects, r-def-cat-txn/cat-drop-table-in-relation -> 3281.
            return Fail(BindAce(3281, SqlMessages.CannotDeleteRelatedObject), out failure);
        }

        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.DropTable, DropTable: new DropTableRequest(name, SchemaRoute.Sql));
    }

    // ---- DROP INDEX ------------------------------------------------------------------------------------------------

    private static BoundDdl? BindDropIndex(DropIndexStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        if (IsLinked(database, stmt.TableName))
        {
            return Fail(BindAce(3611, SqlMessages.CannotDdlLinkedTable), out failure);
        }
        TableDefinition? table = FindTable(database, stmt.TableName);
        if (table is null)
        {
            // r-def-expr-sql/ddl-index-forms: DROP INDEX ix2 ON Nope -> 3371.
            return Fail(BindAce(3371, SqlMessages.CannotFindTableOrConstraint), out failure);
        }
        bool inUse = database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(stmt.TableName);
        LogicalIndex? index = table.LogicalIndexes.FirstOrDefault(li => NamesEqual(li.Name, stmt.IndexName));
        bool inRel = index is not null && database is ISqlSchemaDatabase sd && sd.IsIndexInRelationship(stmt.TableName, index.Name);
        if (inUse)
        {
            if (inRel)
            {
                return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", $"held table '{stmt.TableName}' meets relationship error 3281 in DROP INDEX"), out failure);
            }
            // r-def-cursor-dao/err-drop-missing-index-column: open recordset on T yields 3211 for plain DROP INDEX and before 3372.
            return Fail(BindAce(3211, SqlMessages.TableInUse(stmt.TableName)), out failure);
        }
        if (index is null)
        {
            // r-def-expr-sql/ddl-index-forms, r-def-cursor-dao/err-drop-missing-index-column -> 3372.
            return Fail(BindAce(3372, SqlMessages.NoSuchIndex(stmt.IndexName, stmt.TableName)), out failure);
        }
        if (inRel)
        {
            // r-def-expr-sql/ddl-drop-and-missing-objects -> 3281.
            return Fail(BindAce(3281, SqlMessages.CannotDeleteRelatedObject), out failure);
        }
        if (route != SchemaRoute.Sql)
        {
            return Fail(BindOpen("NotModelled.DdlDropIndex", $"DROP INDEX on {route} route is not recorded (evidence/r-q44-ddl-alter-types/dropcon-drop-index-* records DAO/SQL only)"), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.DropIndex, DropIndex: new DropIndexRequest(stmt.TableName, index.Name, route));
    }

    // ---- ALTER TABLE -----------------------------------------------------------------------------------------------

    private static BoundDdl? BindAlterTable(AlterTableStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        if (IsLinked(database, stmt.TableName))
        {
            // r-def-cat-txn/link-drop-delete-and-alter-link -> 3611.
            return Fail(BindAce(3611, SqlMessages.CannotDdlLinkedTable), out failure);
        }
        TableDefinition? table = FindTable(database, stmt.TableName);
        if (table is null)
        {
            // r-def-expr-sql/ddl-alter-column-forms: ALTER TABLE Nope ADD COLUMN Z LONG -> 3371.
            return Fail(BindAce(3371, SqlMessages.CannotFindTableOrConstraint), out failure);
        }
        bool inUse = database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(stmt.TableName);
        string? fkParentName = stmt.Action is AddConstraintAlterAction { Constraint: { Kind: DdlConstraintKind.ForeignKey, RefTable: { } refTable } }
            ? refTable
            : null;
        SqlFailure? dropFkParentErr = null;
        if (fkParentName is null && stmt.Action is DropConstraintAlterAction dropConAction)
        {
            LogicalIndex? dropFkIdx = table.LogicalIndexes.FirstOrDefault(li =>
                li.IndexType == 2 && li.RelatedTableType == 0x02 && NamesEqual(li.Name, dropConAction.ConstraintName));
            if (dropFkIdx is not null && database is ISqlSchemaDatabase sdRel)
            {
                SchemaWriter? relWriter = sdRel.OpenSchemaWriter(out string? relWriterFail);
                if (relWriter is null)
                {
                    dropFkParentErr = BindOpen("NotModelled.DdlAlterTable", $"cannot resolve parent table for FK constraint '{dropFkIdx.Name}': {relWriterFail}");
                }
                else if (!relWriter.TryGetRelationParentTable(dropFkIdx.Name, out fkParentName, out string? relLookupFail))
                {
                    dropFkParentErr = BindOpen("NotModelled.DdlAlterTable", $"cannot resolve parent table for FK constraint '{dropFkIdx.Name}': {relLookupFail}");
                }
            }
        }
        bool parentInUse = fkParentName is not null && database is ISqlSchemaDatabase sdParentUse && sdParentUse.IsTableInUse(fkParentName);
        SqlFailure? actionErr = ValidateAlterAction(stmt, table, database, route, out BoundDdl? boundPlan);
        if (inUse)
        {
            // r-def-cursor-dao/err-drop-missing-index-column: 3211 is recorded for plain ALTER TABLE DROP COLUMN and before 3381.
            // r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb (ALTER TABLE DROP COLUMN): ACE checks exclusive table access (3211).
            // r-fix-wire-ado/str-schema-change-isolated #8 (ALTER TABLE S ADD COLUMN X TEXT(10) on held table):
            // 3211 applies to valid modelled ADD COLUMN; unrecorded held-table ADD COLUMN types (TEXT(0), DOUBLE) stay NotModelled.DdlTableInUsePrecedence.
            if ((stmt.Action is DropColumnsAlterAction && actionErr is null or { IsNotModelled: true } or { Number: 3381 })
                || (stmt.Action is AddColumnsAlterAction && actionErr is null))
            {
                return Fail(BindAce(3211, SqlMessages.TableInUse(stmt.TableName)), out failure);
            }
            string detail = actionErr is null || actionErr.IsNotModelled
                ? $"held table '{stmt.TableName}' in ALTER TABLE ({stmt.Action.GetType().Name})"
                : $"held table '{stmt.TableName}' meets ALTER TABLE error ({actionErr.Number})";
            return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", detail), out failure);
        }
        if (parentInUse)
        {
            string fkKind = stmt.Action is DropConstraintAlterAction ? "DROP CONSTRAINT FOREIGN KEY" : "ADD CONSTRAINT FOREIGN KEY";
            string detail = actionErr is null || actionErr.IsNotModelled
                ? $"held referenced parent table '{fkParentName}' in ALTER TABLE {fkKind}"
                : $"held referenced parent table '{fkParentName}' meets ALTER TABLE error ({actionErr.Number})";
            return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", detail), out failure);
        }
        if (actionErr is not null)
        {
            return Fail(actionErr, out failure);
        }
        if (dropFkParentErr is not null)
        {
            return Fail(dropFkParentErr, out failure);
        }
        failure = null;
        return boundPlan;
    }

    private static SqlFailure? ValidateAlterAction(
        AlterTableStatement stmt,
        TableDefinition table,
        ISqlDatabase database,
        SchemaRoute route,
        out BoundDdl? boundPlan)
    {
        boundPlan = null;
        TextSortOrder? sortOrder = ResolveDdlSortOrder(database);
        IReadOnlyList<string> tableColNames = [.. table.Columns.Select(c => c.Name)];
        switch (stmt.Action)
        {
            case AddColumnsAlterAction addCols:
            {
                int counterCount = table.Columns.Count(c => c.IsAutoNumber);
                var addedCols = new List<DdlColumnDef>(addCols.Columns.Count);
                var addedColNames = new List<string>(addCols.Columns.Count);
                bool hasPk = table.LogicalIndexes.Any(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType);
                foreach (DdlColumnDef col in addCols.Columns)
                {
                    if (!IsValidObjectName(col.Name))
                    {
                        return BindAce(3125, SqlMessages.InvalidObjectName(col.Name));
                    }
                    if (!TryResolveFieldName(col.Name, tableColNames, sortOrder, out int existingIdx, out SqlFailure? existingUndecided))
                    {
                        return existingUndecided!;
                    }
                    if (!TryResolveFieldName(col.Name, addedColNames, sortOrder, out int addedIdx, out SqlFailure? addedUndecided))
                    {
                        return addedUndecided!;
                    }
                    if (existingIdx >= 0 || addedIdx >= 0)
                    {
                        // r-def-expr-sql/ddl-alter-column-forms: ADD COLUMN ID LONG -> 3380.
                        return BindAce(3380, SqlMessages.FieldAlreadyExists(col.Name, stmt.TableName));
                    }
                    addedCols.Add(col);
                    addedColNames.Add(col.Name);
                    if (ValidateDataType(col.Name, col.DataType, ref counterCount) is { } typeErr)
                    {
                        return typeErr;
                    }
                    foreach (DdlColumnConstraint cc in col.Constraints)
                    {
                        if (cc.Name is not null && !IsValidObjectName(cc.Name))
                        {
                            return BindAce(3125, SqlMessages.InvalidObjectName(cc.Name));
                        }
                        if (cc.Kind == DdlConstraintKind.PrimaryKey)
                        {
                            if (hasPk)
                            {
                                return BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists);
                            }
                            hasPk = true;
                        }
                        else if (cc.Kind == DdlConstraintKind.ForeignKey)
                        {
                            if (ValidateForeignKey(database, sortOrder, null, addedCols, null, null, [col.Name], cc.RefTable!, cc.RefColumns, table) is { } fkErr)
                            {
                                return fkErr;
                            }
                        }
                    }
                }
                if (table.Columns.Count + addCols.Columns.Count > 255)
                {
                    return BindAce(3190, SqlMessages.TooManyFields);
                }
                if (addCols.Columns.Count != 1)
                {
                    return BindOpen("NotModelled.DdlAlterTable", "ALTER TABLE ADD COLUMN with multiple columns in one statement is not modelled in SchemaWriter");
                }
                DdlColumnDef addCol = addCols.Columns[0];
                if (addCol.Constraints.Count > 0)
                {
                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' with inline constraints is not modelled in SchemaWriter");
                }
                if (addCol.WithCompression)
                {
                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' WITH COMPRESSION is not modelled in SchemaWriter");
                }
                if (addCol.Nullability == DdlNullability.Null)
                {
                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' with explicit NULL clause is not modelled in SchemaWriter");
                }
                bool addRequired = addCol.Nullability == DdlNullability.NotNull;
                if (addRequired && addCol.DataType.Kind is not (DdlTypeKind.Long or DdlTypeKind.Text))
                {
                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' {addCol.DataType.Kind} NOT NULL is not recorded (evidence/r-q44/add-notnull-*, add-text-notnull-empty-* and r-q49/ddl-default-alter-ado-* record LONG and TEXT NOT NULL only)");
                }
                if (addCol.DefaultExpression is not null && route != SchemaRoute.Ado)
                {
                    return BindOpen("NotModelled.DdlDefault", $"ALTER TABLE ADD COLUMN '{addCol.Name}' DEFAULT on {route} route is not recorded");
                }
                NewField addField;
                switch (addCol.DataType.Kind)
                {
                    case DdlTypeKind.Long:
                        addField = new NewField(addCol.Name, NewFieldType.Long, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    case DdlTypeKind.Text:
                    {
                        int size = addCol.DataType.Size ?? 255;
                        if (size == 0)
                        {
                            return BindOpen("NotModelled.DdlTextZeroSize", $"TEXT(0) on ALTER TABLE ADD COLUMN '{addCol.Name}' is not modelled in SchemaWriter");
                        }
                        addField = new NewField(addCol.Name, NewFieldType.Text, Size: size, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    }
                    case DdlTypeKind.DateTime:
                        addField = new NewField(addCol.Name, NewFieldType.DateTime, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    case DdlTypeKind.Memo:
                        addField = new NewField(addCol.Name, NewFieldType.Memo, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    case DdlTypeKind.BigInt:
                        addField = new NewField(addCol.Name, NewFieldType.BigInt, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    case DdlTypeKind.DateTime2:
                        addField = new NewField(addCol.Name, NewFieldType.DateTime2, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    case DdlTypeKind.Guid:
                        addField = new NewField(addCol.Name, NewFieldType.Guid, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    case DdlTypeKind.YesNo:
                        addField = new NewField(addCol.Name, NewFieldType.YesNo, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    case DdlTypeKind.Decimal:
                    {
                        if (route != SchemaRoute.Ado)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' DECIMAL is recorded only on the ADO route");
                        }
                        if (addCol.DataType.Precision is not int decPrec || addCol.DataType.Scale is not int decScale)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' DECIMAL without explicit (precision, scale) is not recorded");
                        }
                        if (decPrec is < 1 or > 28 || decScale < 0 || decScale > decPrec)
                        {
                            return BindOpen("NotModelled.DdlDecimalPrecision", $"DECIMAL({decPrec}, {decScale}) on ALTER TABLE ADD COLUMN '{addCol.Name}' is outside 1..28 / 0..precision");
                        }
                        addField = new NewField(addCol.Name, NewFieldType.Decimal, Precision: (byte)decPrec, Scale: (byte)decScale, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                        break;
                    }
                    default:
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' of type {addCol.DataType.Kind} is not recorded (evidence/r-q44 and r-q49 record Long, Text, DateTime, Memo, BigInt, and DateTime2)");
                }
                boundPlan = new BoundDdl(
                    stmt,
                    BoundDdlKind.AlterAddColumn,
                    AlterAddColumn: new AlterAddColumnRequest(stmt.TableName, addField, route));
                return null;
            }

            case AddConstraintAlterAction addCon:
            {
                DdlTableConstraint tc = addCon.Constraint;
                if (tc.Kind == DdlConstraintKind.Check)
                {
                    if (route != SchemaRoute.Ado)
                    {
                        // DAO ANSI-89 mode: evidence/r-q34-ddl-sweep/alt-check-empty-accdb-dao -> 3289.
                        return BindAce(3289, SqlMessages.ConstraintSyntaxError);
                    }
                    if (tc.Name is null)
                    {
                        return BindOpen("NotModelled.DdlUnnamedCheckConstraint", "unnamed CHECK constraint in ALTER TABLE is not recorded");
                    }
                    if (!IsValidObjectName(tc.Name))
                    {
                        return BindAce(3125, SqlMessages.InvalidObjectName(tc.Name));
                    }
                    string? checkFailure = null;
                    if (string.IsNullOrWhiteSpace(tc.CheckExpression)
                        || !CheckConstraintExpression.TryParse(tc.CheckExpression, out CheckConstraintExpression? parsedCheck, out checkFailure))
                    {
                        return BindOpen("NotModelled.DdlCheckExpression", checkFailure ?? "CHECK expression is outside the recorded single-column comparison subset");
                    }
                    if (!TryResolveFieldName(parsedCheck!.ColumnName, tableColNames, sortOrder, out int checkColIdx, out SqlFailure? checkColUndecided))
                    {
                        return checkColUndecided!;
                    }
                    if (checkColIdx < 0)
                    {
                        return BindOpen("NotModelled.DdlCheckUnknownColumn", $"CHECK constraint '{tc.Name}' references unknown column '{parsedCheck.ColumnName}' on table '{stmt.TableName}'");
                    }
                    ColumnDescriptor checkCol = table.Columns[checkColIdx];
                    if ((parsedCheck.LiteralKind == CheckLiteralKind.Long && checkCol.TypeCode != NativeTypes.Long)
                        || (parsedCheck.LiteralKind == CheckLiteralKind.Text && checkCol.TypeCode != NativeTypes.Text))
                    {
                        return BindOpen("NotModelled.DdlCheckExpression", $"CHECK constraint '{tc.Name}' compares {checkCol.Name} (type 0x{checkCol.TypeCode:X2}) against {parsedCheck.LiteralKind} literal");
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.AddCheckConstraint,
                        AddCheckConstraint: new AddCheckConstraintRequest(stmt.TableName, tc.Name, checkCol.Name, parsedCheck.Expression, route));
                    return null;
                }

                if (tc.Name is not null && !IsValidObjectName(tc.Name))
                {
                    return BindAce(3125, SqlMessages.InvalidObjectName(tc.Name));
                }
                if (tc.Kind == DdlConstraintKind.PrimaryKey
                    && table.LogicalIndexes.Any(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType))
                {
                    // r-def-expr-sql/ddl-alter-column-forms: ADD [CONSTRAINT ...] PRIMARY KEY when PK exists -> 3283.
                    return BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists);
                }
                if (tc.Columns.Count > 10)
                {
                    return BindAce(3277, SqlMessages.TooManyIndexFields);
                }
                var seen = new List<string>(tc.Columns.Count);
                var boundCols = new List<ColumnDescriptor>(tc.Columns.Count);
                foreach (string c in tc.Columns)
                {
                    if (!TryResolveFieldName(c, seen, sortOrder, out int seenIdx, out SqlFailure? dupUndecided))
                    {
                        return dupUndecided!;
                    }
                    if (seenIdx >= 0)
                    {
                        return BindAce(3285, SqlMessages.InvalidIndexDefinition);
                    }
                    seen.Add(c);
                    if (!TryResolveFieldName(c, tableColNames, sortOrder, out int colIdx, out SqlFailure? lookupUndecided))
                    {
                        return lookupUndecided!;
                    }
                    if (colIdx < 0 || table.Columns[colIdx].TypeCode == NativeTypes.Ole)
                    {
                        return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(c));
                    }
                    boundCols.Add(table.Columns[colIdx]);
                }
                if (tc.Kind == DdlConstraintKind.ForeignKey)
                {
                    if (ValidateForeignKey(database, sortOrder, null, null, null, null, tc.Columns, tc.RefTable!, tc.RefColumns, table) is { } fkErr)
                    {
                        return fkErr;
                    }
                    if (table.LogicalIndexes.Count >= 32)
                    {
                        return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
                    }
                    if (tc.OnDeleteCascade)
                    {
                        return BindOpen("NotModelled.DdlForeignKeyAction", "ALTER TABLE ADD CONSTRAINT FOREIGN KEY ... ON DELETE CASCADE is not recorded (evidence/r-q34-ddl-sweep/fk-cascade-* records CREATE TABLE via ADO only)");
                    }
                    if (tc.Name is null)
                    {
                        return BindOpen("NotModelled.DdlUnnamedConstraint", "unnamed FOREIGN KEY constraint in ALTER TABLE is not modelled in SchemaWriter");
                    }
                    if (NamesEqual(stmt.TableName, tc.RefTable!))
                    {
                        return BindOpen("NotModelled.DdlForeignKey", "self-referencing FOREIGN KEY in ALTER TABLE is not modelled in SchemaWriter");
                    }
                    foreach (LogicalIndex existingIdx in table.LogicalIndexes)
                    {
                        switch (DdlConstraintNameLookupClashOf(existingIdx.Name, tc.Name, sortOrder, out string? clashUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return BindOpen("NotModelled.DdlDuplicateConstraintName", $"constraint '{tc.Name}' clashes with existing index '{existingIdx.Name}' on table '{stmt.TableName}'");
                            case FieldNameClash.Undecided:
                                return BindOpen("NotModelled.DdlFieldNamePair", clashUndecided!);
                        }
                    }
                    if (route != SchemaRoute.Sql)
                    {
                        return BindOpen("NotModelled.DdlForeignKey", $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY on {route} route is not recorded (only DAO/SQL is recorded: evidence/r-q34-ddl-sweep/alt-fk-*)");
                    }
                    if (boundCols.Count is < 1 or > 2)
                    {
                        return BindOpen("NotModelled.DdlForeignKey", $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY with {boundCols.Count} columns is not modelled in SchemaWriter (r-q34/r-q59 record 1–2 column Long FOREIGN KEY only)");
                    }
                    foreach (ColumnDescriptor col in boundCols)
                    {
                        if (col.TypeCode != NativeTypes.Long || col.IsAutoNumber)
                        {
                            return BindOpen("NotModelled.DdlForeignKey", $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY on {(col.IsAutoNumber ? "Counter" : $"native type 0x{col.TypeCode:X2}")} column '{col.Name}' is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/alt-fk-* records Long columns only)");
                        }
                        foreach (LogicalIndex li in table.LogicalIndexes)
                        {
                            if (table.PhysicalOf(li) is not { } pi)
                            {
                                continue;
                            }
                            bool isPkOrUnique = li.IndexType == D.IndexDescriptor.PrimaryKeyType
                                || (pi.Flags & D.IndexDescriptor.UniqueFlag) != 0;
                            if (isPkOrUnique && pi.Columns.Any(ic => ic.PhysicalNumber == col.PhysicalNumber))
                            {
                                return BindOpen("NotModelled.DdlForeignKey", $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY overlapping existing PRIMARY KEY or UNIQUE index '{li.Name}' column '{col.Name}' is not recorded (1-to-1 FK grbit/index sharing is not recorded in evidence/r-q34-ddl-sweep/alt-fk-*)");
                            }
                        }
                    }
                    if (!TryResolveReferencedColumns(database, sortOrder, tc.RefTable!, tc.RefColumns, out List<string>? refBoundCols, out SqlFailure? refFailure))
                    {
                        return refFailure!;
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.AddForeignKey,
                        AddForeignKey: new AddForeignKeyRequest(
                            stmt.TableName,
                            new NewForeignKey(tc.Name, [.. boundCols.Select(c => c.Name)], tc.RefTable!, refBoundCols!),
                            route));
                    return null;
                }
                if (table.LogicalIndexes.Count >= 32)
                {
                    return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
                }

                // ALTER TABLE ADD CONSTRAINT UNIQUE / PRIMARY KEY lowers to SchemaWriter.CreateIndex
                // (evidence/r-q34-ddl-sweep/alt-uq-*, alt-pk-*, evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb).
                if (tc.Name is null && tc.Kind != DdlConstraintKind.PrimaryKey)
                {
                    return BindOpen("NotModelled.DdlUnnamedConstraint", $"unnamed {tc.Kind} constraint in ALTER TABLE is not modelled in SchemaWriter");
                }
                string constraintName = tc.Name ?? SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
                foreach (LogicalIndex existingIdx in table.LogicalIndexes)
                {
                    switch (DdlConstraintNameLookupClashOf(existingIdx.Name, constraintName, sortOrder, out string? clashUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return BindOpen("NotModelled.DdlDuplicateConstraintName", $"constraint '{constraintName}' clashes with existing index '{existingIdx.Name}' on table '{stmt.TableName}'");
                        case FieldNameClash.Undecided:
                            return BindOpen("NotModelled.DdlFieldNamePair", clashUndecided!);
                    }
                }
                if (boundCols.Count is < 1 or > 2)
                {
                    return BindOpen("NotModelled.DdlIndexShape", $"ALTER TABLE ADD CONSTRAINT with {boundCols.Count} columns is not modelled in SchemaWriter (r-q11/r-q21/r-q34 record 1–2 columns)");
                }
                foreach (ColumnDescriptor col in boundCols)
                {
                    if (col.TypeCode is not (NativeTypes.Long or NativeTypes.Text))
                    {
                        return BindOpen("NotModelled.DdlIndexKeyType", $"ALTER TABLE ADD CONSTRAINT on native type 0x{col.TypeCode:X2} is not modelled in SchemaWriter (r-q11/r-q21/r-q34 record Long and Text)");
                    }
                }
                var newIndex = new NewIndex(
                    constraintName,
                    [.. boundCols.Select(c => c.Name)],
                    PrimaryKey: tc.Kind == DdlConstraintKind.PrimaryKey,
                    Unique: tc.Kind == DdlConstraintKind.Unique,
                    IsGeneratedName: tc.Name is null);
                boundPlan = new BoundDdl(
                    stmt,
                    BoundDdlKind.CreateIndex,
                    CreateIndex: new CreateIndexRequest(stmt.TableName, newIndex, route));
                return null;
            }

            case AlterColumnAlterAction alterCol:
            {
                if (!TryResolveFieldName(alterCol.ColumnName, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                {
                    return lookupUndecided!;
                }
                if (existingIdx < 0)
                {
                    // r-def-expr-sql/ddl-alter-column-forms: ALTER COLUMN Nope LONG -> 3018.
                    return BindAce(3018, SqlMessages.CouldNotFindField);
                }
                ColumnDescriptor existing = table.Columns[existingIdx];
                if (alterCol.DataType.Kind == DdlTypeKind.Counter && !existing.IsAutoNumber)
                {
                    // r-def-expr-sql/ddl-alter-column-forms: changing a non-AutoNumber column to COUNTER fails 3259;
                    // r-fix-fmt-sort/fmt2b-au-reseed-ladder: ALTER COLUMN ID COUNTER(seed, inc) on an existing AutoNumber succeeds.
                    return BindAce(3259, SqlMessages.InvalidFieldDataType);
                }
                int dummyCounter = 0;
                if (ValidateDataType(alterCol.ColumnName, alterCol.DataType, ref dummyCounter) is { } typeErr)
                {
                    return typeErr;
                }
                NewFieldType targetType = default;
                int targetSize = 0;
                switch (alterCol.DataType.Kind)
                {
                    case DdlTypeKind.Counter:
                    {
                        if (alterCol.Nullability != DdlNullability.Unspecified || alterCol.DefaultExpression is not null)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' COUNTER with NULL/NOT NULL or DEFAULT is not recorded");
                        }
                        int seed = 1;
                        int inc = 1;
                        if (alterCol.DataType.Seed is int explicitSeed)
                        {
                            if (alterCol.DataType.Increment is not int explicitInc)
                            {
                                return BindOpen("NotModelled.DdlCounterSingleArg", $"single-argument COUNTER({explicitSeed}) in ALTER COLUMN '{existing.Name}' is not recorded");
                            }
                            long initial = (long)explicitSeed - explicitInc;
                            if (initial is < int.MinValue or > int.MaxValue)
                            {
                                return BindOpen("NotModelled.DdlCounterOverflow", $"COUNTER({explicitSeed}, {explicitInc}) on ALTER COLUMN '{existing.Name}': seed - increment overflows signed 32-bit int");
                            }
                            seed = explicitSeed;
                            inc = explicitInc;
                        }
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.AlterModifyColumn,
                            AlterModifyColumn: new AlterModifyColumnRequest(
                                stmt.TableName,
                                existing.Name,
                                AlterColumnKind.ReseedCounter,
                                Route: route,
                                CounterSeed: seed,
                                CounterIncrement: inc));
                        return null;
                    }
                    case DdlTypeKind.Long:
                        targetType = NewFieldType.Long;
                        break;
                    case DdlTypeKind.Double:
                        targetType = NewFieldType.Double;
                        break;
                    case DdlTypeKind.Text:
                    {
                        int sz = alterCol.DataType.Size ?? 255;
                        if (sz == 0)
                        {
                            return BindOpen("NotModelled.DdlTextZeroSize", $"TEXT(0) in ALTER TABLE ALTER COLUMN '{existing.Name}' is not modelled in SchemaWriter");
                        }
                        targetType = NewFieldType.Text;
                        targetSize = sz;
                        break;
                    }
                    default:
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' to type {alterCol.DataType.Kind} is not recorded (evidence/r-q44 and r-q49 record Long, Double, and Text)");
                }
                bool sameTypeAndSize =
                    (existing.TypeCode == NativeTypes.Long && !existing.IsAutoNumber && targetType == NewFieldType.Long)
                    || (existing.TypeCode == NativeTypes.Double && targetType == NewFieldType.Double)
                    || (existing.TypeCode == NativeTypes.Text && targetType == NewFieldType.Text && existing.Length == targetSize * 2);
                if (sameTypeAndSize)
                {
                    if (alterCol.DefaultExpression is not null)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' keeping type/size while setting DEFAULT is not recorded (use SET DEFAULT or change Text width as in r-q49/ddl-default-alter-ado-*)");
                    }
                    if (alterCol.Nullability == DdlNullability.NotNull)
                    {
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.AlterModifyColumn,
                            AlterModifyColumn: new AlterModifyColumnRequest(stmt.TableName, existing.Name, AlterColumnKind.SetRequired, Route: route));
                        return null;
                    }
                    if (alterCol.Nullability == DdlNullability.Null)
                    {
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.AlterModifyColumn,
                            AlterModifyColumn: new AlterModifyColumnRequest(stmt.TableName, existing.Name, AlterColumnKind.ClearRequiredNoOp, Route: route));
                        return null;
                    }
                    return BindOpen("NotModelled.DdlAlterTable", $"no-op ALTER TABLE ALTER COLUMN '{existing.Name}' with unchanged type/size and no NULL/NOT NULL clause is not recorded");
                }
                if (alterCol.Nullability != DdlNullability.Unspecified)
                {
                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' combining a type/size change with {alterCol.Nullability} is not recorded");
                }
                boundPlan = new BoundDdl(
                    stmt,
                    BoundDdlKind.AlterModifyColumn,
                    AlterModifyColumn: new AlterModifyColumnRequest(
                        stmt.TableName,
                        existing.Name,
                        AlterColumnKind.ModifyTypeOrSize,
                        TargetType: targetType,
                        TargetSize: targetSize,
                        Route: route,
                        DefaultValue: alterCol.DefaultExpression));
                return null;
            }

            case SetDefaultAlterAction setDef:
            {
                if (!TryResolveFieldName(setDef.ColumnName, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                {
                    return lookupUndecided!;
                }
                if (existingIdx < 0)
                {
                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{setDef.ColumnName}' SET DEFAULT on nonexistent column is not recorded");
                }
                boundPlan = new BoundDdl(
                    stmt,
                    BoundDdlKind.AlterModifyColumn,
                    AlterModifyColumn: new AlterModifyColumnRequest(
                        stmt.TableName,
                        table.Columns[existingIdx].Name,
                        AlterColumnKind.SetDefault,
                        Route: route,
                        DefaultValue: setDef.DefaultExpression));
                return null;
            }

            case DropDefaultAlterAction dropDef:
            {
                if (!TryResolveFieldName(dropDef.ColumnName, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                {
                    return lookupUndecided!;
                }
                if (existingIdx < 0)
                {
                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{dropDef.ColumnName}' DROP DEFAULT on nonexistent column is not recorded");
                }
                boundPlan = new BoundDdl(
                    stmt,
                    BoundDdlKind.AlterModifyColumn,
                    AlterModifyColumn: new AlterModifyColumnRequest(
                        stmt.TableName,
                        table.Columns[existingIdx].Name,
                        AlterColumnKind.DropDefault,
                        Route: route));
                return null;
            }

            case DropColumnsAlterAction dropCols:
            {
                string? canonicalSingle = null;
                foreach (string name in dropCols.ColumnNames)
                {
                    if (!TryResolveFieldName(name, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                    {
                        return lookupUndecided!;
                    }
                    if (existingIdx < 0)
                    {
                        // r-def-expr-sql/ddl-alter-column-forms, r-def-cursor-dao/err-drop-missing-index-column -> 3381.
                        return BindAce(3381, SqlMessages.NoFieldNamed(name, stmt.TableName));
                    }
                    ColumnDescriptor existing = table.Columns[existingIdx];
                    if (database is ISqlSchemaDatabase sd && sd.IsColumnInRelationship(stmt.TableName, existing.Name))
                    {
                        // r-def-cat-txn/cat-drop-column-in-relation -> 3383.
                        return BindAce(3383, SqlMessages.CannotDeleteRelatedField(name));
                    }
                    bool inIndex = table.PhysicalIndexes.Any(pi => pi.Columns.Any(ic => ic.PhysicalNumber == existing.PhysicalNumber));
                    if (inIndex)
                    {
                        // r-def-expr-sql/ddl-alter-column-forms, r-sql-2-3/act-ddl-columns-indexes, r-q44/dropcol-indexed-* -> 3280.
                        return BindAce(3280, SqlMessages.CannotDeleteIndexedField);
                    }
                    canonicalSingle ??= existing.Name;
                }
                if (dropCols.ColumnNames.Count != 1 || canonicalSingle is null)
                {
                    return BindOpen("NotModelled.DdlAlterTable", "ALTER TABLE DROP COLUMN with multiple columns in one statement is not modelled in SchemaWriter");
                }
                boundPlan = new BoundDdl(
                    stmt,
                    BoundDdlKind.AlterDropColumn,
                    AlterDropColumn: new AlterDropColumnRequest(stmt.TableName, canonicalSingle, route));
                return null;
            }

            case DropConstraintAlterAction dropCon:
            {
                // Skip hidden parent-side relationship link indexes (IndexType == 2, RelatedTableType == 0x01, e.g. ".rB");
                // only user indexes and child-side FK indexes (IndexType == 2, RelatedTableType == 0x02) are constraints on this table.
                LogicalIndex? idx = table.LogicalIndexes.FirstOrDefault(li =>
                    !(li.IndexType == 2 && li.RelatedTableType == 0x01)
                    && NamesEqual(li.Name, dropCon.ConstraintName));
                if (idx is not null)
                {
                    // r-txn-1/ddl-relation-querydef-property-rollback, r-q44/dropcon-fk-*: dropping a child foreign-key constraint
                    // (IndexType == 2, RelatedTableType == 0x02) removes the relationship itself; dropping a primary/unique index
                    // referenced by a relationship fails 3281.
                    if (idx.IndexType == 2)
                    {
                        if (idx.RelatedTableType != 0x02)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT on FK index '{idx.Name}' with RelatedTableType=0x{idx.RelatedTableType:X2} is not recorded");
                        }
                        if (route != SchemaRoute.Sql)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT (foreign key) on {route} route is not recorded (evidence/r-q44-ddl-alter-types/dropcon-fk-* records DAO/SQL only)");
                        }
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.DropForeignKey,
                            DropForeignKey: new DeleteRelationRequest(idx.Name, route));
                        return null;
                    }
                    if (database is ISqlSchemaDatabase sd && sd.IsIndexInRelationship(stmt.TableName, idx.Name))
                    {
                        // r-def-expr-sql/ddl-drop-and-missing-objects -> 3281.
                        return BindAce(3281, SqlMessages.CannotDeleteRelatedObject);
                    }
                    if (route != SchemaRoute.Sql)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT (index/PK/UNIQUE) on {route} route is not recorded (evidence/r-q44-ddl-alter-types/dropcon-pk-*, dropcon-uq-* record DAO/SQL only)");
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.DropIndex,
                        DropIndex: new DropIndexRequest(stmt.TableName, idx.Name, route));
                    return null;
                }
                if (database is ISqlSchemaDatabase sd2 && sd2.HasRelationshipNamed(stmt.TableName, dropCon.ConstraintName))
                {
                    return BindOpen("NotModelled.DdlAlterTable", "ALTER TABLE DROP CONSTRAINT (foreign key without matching child FK index) is not modelled in SchemaWriter");
                }
                if (database is ISqlSchemaDatabase sdCheck)
                {
                    SchemaWriter? checkWriter = sdCheck.OpenSchemaWriter(out string? checkWriterFail);
                    if (checkWriter is null)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"cannot inspect CHECK constraints on '{stmt.TableName}': {checkWriterFail}");
                    }
                    if (!checkWriter.TryHasCheckConstraint(stmt.TableName, dropCon.ConstraintName, out bool hasCheck, out string? checkFail))
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"cannot inspect CHECK constraints on '{stmt.TableName}': {checkFail}");
                    }
                    if (hasCheck)
                    {
                        if (route != SchemaRoute.Ado)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT on CHECK constraint '{dropCon.ConstraintName}' via {route} is not recorded (evidence/r-q44-ddl-alter-types/dropcon-check-* records ADO only)");
                        }
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.DropCheckConstraint,
                            DropCheckConstraint: new DropCheckConstraintRequest(stmt.TableName, dropCon.ConstraintName, route));
                        return null;
                    }
                }
                // r-def-expr-sql/ddl-drop-and-missing-objects: ALTER TABLE Dp2 DROP CONSTRAINT Nope -> 3755.
                return BindAce(3755, SqlMessages.CheckConstraintDoesNotExist(dropCon.ConstraintName));
            }

            default:
                return BindOpen("NotModelled.DdlAlterTable", stmt.Action.GetType().Name);
        }
    }
}

/// <summary>
/// SQL DDL execution service (W-07/native-metadata-write stretch 2; II-11 §28): parses, binds and lowers DDL
/// statements to <see cref="SchemaWriter"/> on <see cref="ISqlSchemaDatabase"/>, returning
/// <see cref="ActionOutcome.OkDdl"/> on success (preserving the caller's last successful DML <c>RecordsAffected</c>,
/// <c>r-def-expr-sql/ddl-counter-seed-increment</c> and <c>r-sql-2-3/act-ddl-columns-indexes</c>) or an exact ACE
/// error / named <c>NotModelled.*</c> refusal.
/// </summary>
public static class DdlExecutor
{
    private const int DbInconsistent = 16;
    private const int DbConsistent = 32;
    private const int DbFailOnError = 128;
    private const int AdmittedOptionsMask = DbInconsistent | DbConsistent | DbFailOnError;

    /// <summary>Parse, bind and execute a SQL DDL statement.</summary>
    public static ActionOutcome Execute(
        string sql,
        ISqlActionDatabase database,
        int options = 0,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null)
    {
        if ((options & ~AdmittedOptionsMask) != 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ExecuteOptions", $"Execute options 0x{options:X} outside dbFailOnError/dbConsistent/dbInconsistent"));
        }
        if (database.ReadOnly)
        {
            return ExecuteOnReadOnly(sql, database, source);
        }
        SchemaRoute route = source == ActionErrorSource.Ado ? SchemaRoute.Ado : SchemaRoute.Sql;
        DdlStatement? stmt = DdlParser.Parse(sql, out SqlFailure? failure, allowAdoCheck: route == SchemaRoute.Ado);
        if (stmt is null)
        {
            if (failure is { IsNotModelled: false, Number: 3292 }
                && database is ISqlSchemaDatabase decSchemaDb
                && decSchemaDb.OpenSchemaWriter(out _) is { } decWriter
                && decWriter.HasPendingRolledBackPages(database.Workspace))
            {
                if (acceptsFailure is null || acceptsFailure(failure))
                {
                    SchemaOutcome flushOutcome = decWriter.FlushPendingRolledBackPages(database.Workspace);
                    if (flushOutcome.PublishedAny)
                    {
                        decSchemaDb.OnSchemaPublished(flushOutcome.ExtentPages);
                    }
                    if (!flushOutcome.Succeeded && flushOutcome.Accepted.Open != MutationOpen.None)
                    {
                        return ActionOutcome.Fail(SqlFailure.Open(
                            SqlPhase.Execute,
                            $"NotModelled.SchemaAccept.{flushOutcome.Accepted.Open}",
                            flushOutcome.Accepted.Detail ?? flushOutcome.Accepted.Open.ToString()));
                    }
                }
            }
            return ActionOutcome.Fail(failure!);
        }
        BoundDdl? plan = DdlBinder.Bind(stmt, database, out failure, route);
        if (plan is null)
        {
            // Colliding SQL/ADO CREATE TABLE (3380) is not a no-op on ACE: it increments MSysObjects/MSysACEs
            // UniqueEntryCount and writes two page-0 commits (r-q28-schema-write-open/pair-sql-*, pair-ado-*).
            // Skip that side effect if the caller will refuse 3380 so nothing is written.
            if (stmt is CreateTableStatement ct && failure is { IsNotModelled: false, Number: 3380 })
            {
                if (acceptsFailure is not null && !acceptsFailure(failure))
                {
                    return ActionOutcome.Fail(failure);
                }
                return ExecuteDuplicateCreateTable(ct, failure, database, route);
            }
            return ActionOutcome.Fail(failure!);
        }
        return Execute(plan, database, options, source, acceptsFailure);
    }

    private static ActionOutcome ExecuteDuplicateCreateTable(
        CreateTableStatement ct,
        SqlFailure bindFailure,
        ISqlActionDatabase database,
        SchemaRoute route)
    {
        if (database is not ISqlSchemaDatabase schemaDb)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaHost", "database host does not implement ISqlSchemaDatabase"));
        }
        if (database.Workspace.Depth > 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.TransactionalDdlOverlay", "DDL inside an active Workspace transaction is not yet visible to subsequent catalog reads"));
        }
        SchemaWriter? writer = schemaDb.OpenSchemaWriter(out string? writerFailure);
        if (writer is null)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        var request = new CreateTableRequest(
            ct.TableName,
            [.. ct.Columns.Select(c => new NewField(c.Name, NewFieldType.Long))],
            route);
        SchemaOutcome outcome = writer.CreateTable(database.Workspace, request, schemaDb.NowDateBits(), schemaDb.NowDateBits());
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            schemaDb.OnSchemaPublished(outcome.ExtentPages);
        }
        if (outcome.Refused is { } refused)
        {
            if (refused.Error == 3380)
            {
                return ActionOutcome.Fail(bindFailure);
            }
            if (refused.Error is int errNum)
            {
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, errNum, $"ACE schema error {errNum}"));
            }
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", refused.NotWritten ?? "SchemaWriter refused request"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, mutErr.Number, mutErr.Describe()));
        }
        return ActionOutcome.Fail(SqlFailure.Open(
            SqlPhase.Execute,
            $"NotModelled.SchemaAccept.{outcome.Accepted.Open}",
            outcome.Accepted.Detail ?? outcome.Accepted.Open.ToString()));
    }

    /// <summary>Execute a bound SQL DDL plan through <see cref="SchemaWriter"/>.</summary>
    public static ActionOutcome Execute(
        BoundDdl plan,
        ISqlActionDatabase database,
        int options = 0,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null)
    {
        if ((options & ~AdmittedOptionsMask) != 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ExecuteOptions", $"Execute options 0x{options:X} outside dbFailOnError/dbConsistent/dbInconsistent"));
        }
        if (database.ReadOnly)
        {
            return ReadOnlyBoundRefusal(plan, source);
        }
        if (database is not ISqlSchemaDatabase schemaDb)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaHost", "database host does not implement ISqlSchemaDatabase"));
        }
        if (database.Workspace.Depth > 1
            || (database.Workspace.Depth == 1 && plan.Kind is not (BoundDdlKind.CreateTable or BoundDdlKind.DropTable)))
        {
            // 4nfc (evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb, txnddl-commit-rollback-mdb,
            // evidence/r-q28-schema-write-open/txn-sql-create-commit, txn-sql-create-rollback):
            // only depth-1 SQL CREATE TABLE and DROP TABLE are recorded inside BeginTrans.
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.TransactionalDdlOverlay", $"DDL {plan.Kind} inside Workspace transaction depth {database.Workspace.Depth} is not recorded (qualified.md R-TXN-1 4nfc Open)"));
        }
        if (plan.Kind is BoundDdlKind.CreateTable
            or BoundDdlKind.CreateIndex
            or BoundDdlKind.AddCheckConstraint
            or BoundDdlKind.AddForeignKey
            or BoundDdlKind.AlterAddColumn
            or BoundDdlKind.AlterModifyColumn
            && schemaDb.PageCount >= 510)
        {
            // SchemaWriter encodes inline maps with basePage=0 (MapPages.Initialize), which
            // only admits page numbers < 512 (CalcDb.Format/IndexPages.cs EncodeInline). Refuse honestly instead of throwing.
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriterInlineMapRange", $"file has {schemaDb.PageCount} pages; SchemaWriter's inline map encoder only handles pages < 512"));
        }
        SchemaWriter? writer = schemaDb.OpenSchemaWriter(out string? writerFailure);
        if (writer is null)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }

        Func<int, bool>? acceptsError = acceptsFailure is null
            ? null
            : errNum => acceptsFailure(SqlFailure.Ace(SqlPhase.Execute, errNum, FormatSchemaErrorMessage(errNum, plan)));

        SchemaOutcome outcome = plan.Kind switch
        {
            BoundDdlKind.CreateTable => writer.CreateTable(database.Workspace, plan.CreateTable!, schemaDb.NowDateBits(), schemaDb.NowDateBits(), acceptsError),
            BoundDdlKind.CreateIndex => writer.CreateIndex(database.Workspace, plan.CreateIndex!, schemaDb.NowDateBits(), acceptsError),
            BoundDdlKind.DropTable => writer.DropTable(database.Workspace, plan.DropTable!),
            BoundDdlKind.AddCheckConstraint => writer.AddCheckConstraint(database.Workspace, plan.AddCheckConstraint!, schemaDb.NowDateBits(), schemaDb.NowDateBits()),
            BoundDdlKind.AddForeignKey => writer.AddForeignKey(database.Workspace, plan.AddForeignKey!, schemaDb.NowDateBits(), schemaDb.NowDateBits()),
            BoundDdlKind.AlterAddColumn => writer.AlterAddColumn(database.Workspace, plan.AlterAddColumn!, schemaDb.NowDateBits(), acceptsError),
            BoundDdlKind.AlterModifyColumn => writer.AlterModifyColumn(database.Workspace, plan.AlterModifyColumn!, schemaDb.NowDateBits()),
            BoundDdlKind.AlterDropColumn => writer.AlterDropColumn(database.Workspace, plan.AlterDropColumn!, schemaDb.NowDateBits()),
            BoundDdlKind.DropIndex => writer.DropIndex(database.Workspace, plan.DropIndex!, schemaDb.NowDateBits()),
            BoundDdlKind.DropForeignKey => writer.DeleteRelation(database.Workspace, plan.DropForeignKey!, schemaDb.NowDateBits()),
            BoundDdlKind.DropCheckConstraint => writer.DropCheckConstraint(database.Workspace, plan.DropCheckConstraint!, schemaDb.NowDateBits()),
            BoundDdlKind.CreateQuery => writer.CreateQueryDef(database.Workspace, plan.CreateQuery!, schemaDb.NowDateBits(), schemaDb.NowDateBits(), out _),
            BoundDdlKind.DropQuery => writer.DeleteQueryDef(database.Workspace, plan.DropQueryName!, out _, isAdoDdl: true),
            _ => new SchemaOutcome(new SchemaRefusal(null, plan.Kind.ToString()), default, 0),
        };

        if (outcome.PublishedAny || outcome.Succeeded)
        {
            schemaDb.OnSchemaPublished(outcome.ExtentPages);
        }
        if (outcome.Succeeded)
        {
            // r-def-expr-sql/ddl-counter-seed-increment, r-sql-2-3/act-ddl-columns-indexes:
            // successful DDL preserves the database's last successful DML RecordsAffected (0 before any DML).
            return ActionOutcome.OkDdl();
        }

        if (outcome.Refused is { } refused)
        {
            if (refused.Error is int errNum)
            {
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, errNum, FormatSchemaErrorMessage(errNum, plan)));
            }
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", refused.NotWritten ?? "SchemaWriter refused request"));
        }

        if (outcome.Accepted.Error is { } mutErr)
        {
            return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, mutErr.Number, mutErr.Describe()));
        }
        return ActionOutcome.Fail(SqlFailure.Open(
            SqlPhase.Execute,
            $"NotModelled.SchemaAccept.{outcome.Accepted.Open}",
            outcome.Accepted.Detail ?? outcome.Accepted.Open.ToString()));
    }

    private static string FormatSchemaErrorMessage(int errNum, BoundDdl plan) => errNum switch
    {
        3000 => SqlMessages.TypeMismatch,
        3001 => SqlMessages.InvalidArgument,
        3010 => SqlMessages.TableAlreadyExists(plan.CreateTable?.Name ?? ""),
        3022 => SqlMessages.DuplicateIndexValue,
        3058 => SqlMessages.NullInIndex,
        3125 => SqlMessages.InvalidObjectName(plan.CreateTable?.Name ?? plan.CreateIndex?.Index.Name ?? plan.AddCheckConstraint?.ConstraintName ?? plan.AddForeignKey?.ForeignKey.Name ?? ""),
        3259 => SqlMessages.InvalidFieldDataType,
        3280 => SqlMessages.CannotDeleteIndexedField,
        3355 => FormatUnrecognizedDefaultMessage(plan),
        3372 => SqlMessages.NoSuchIndex(plan.DropIndex?.IndexName ?? "", plan.DropIndex?.Table ?? ""),
        3755 => SqlMessages.CheckConstraintDoesNotExist(plan.DropCheckConstraint?.ConstraintName ?? ""),
        _ => $"ACE schema error {errNum}",
    };

    private static string FormatUnrecognizedDefaultMessage(BoundDdl plan)
    {
        if (plan.CreateTable is { } ct)
        {
            foreach (NewField f in ct.Fields)
            {
                if (f.DefaultValue is not null
                    && SchemaWriter.ClassifyDefaultValue(f.Type, f.DefaultValue, out string? fieldName, out _) == DefaultValueCheckKind.UnrecognizedField
                    && fieldName is not null)
                {
                    return SqlMessages.UnrecognizedFieldInDefault(fieldName, ct.Name);
                }
            }
        }
        return "ACE schema error 3355";
    }

    /// <summary>
    /// DDL on a read-only Database handle (R-SQL-2 / R-LOCK-1; qualified.md, <c>r-q43-schema-lval-index/ro-ddl-disc-accdb</c>):
    /// <list type="bullet">
    /// <item>DAO <c>DROP TABLE &lt;missing&gt;</c> raises 3376 before checking read-only (both alone and beside a peer
    /// writable handle: calls 10, 22).</item>
    /// <item>Recorded DAO DDL targets (<c>DROP TABLE &lt;existing&gt;</c>, <c>CREATE TABLE &lt;new&gt;</c>,
    /// <c>CREATE INDEX ... ON &lt;existing&gt;</c>, <c>ALTER TABLE &lt;existing&gt; ADD COLUMN ...</c>: calls 11–14)
    /// keep <c>NotModelled.ReadOnlyAction</c> until the host layer checks peer writable handles, carrying structured
    /// <see cref="ReadOnlyActionInfo"/> for 3370 (<c>Cannot modify the design of table '&lt;T&gt;'. It is in a read-only database.</c>).</item>
    /// <item>ADO <c>Mode=Read</c> DDL and other unrecorded DDL forms stay plain <c>NotModelled.ReadOnlyAction</c> (<see cref="SqlFailure.ReadOnlyInfo"/> null).</item>
    /// </list>
    /// </summary>
    private static ActionOutcome ExecuteOnReadOnly(string sql, ISqlActionDatabase database, ActionErrorSource source)
    {
        if (source == ActionErrorSource.Ado)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle"));
        }
        DdlStatement? stmt = DdlParser.Parse(sql, out _, allowAdoCheck: false);
        switch (stmt)
        {
            case DropTableStatement { TableNames.Count: 1 } drop:
            {
                string name = drop.TableNames[0];
                if (!DdlBinder.IsLinked(database, name))
                {
                    if (DdlBinder.FindTable(database, name) is null)
                    {
                        // r-q43-schema-lval-index/ro-ddl-disc-accdb calls 10 & 22: missing-table 3376 precedes read-only check.
                        return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Bind, 3376, SqlMessages.TableDoesNotExist(name)));
                    }
                    // Call 11: valid DROP TABLE <existing> -> 3370 when alone.
                    if (DdlBinder.Bind(drop, database, out _, SchemaRoute.Sql) is not null)
                    {
                        return ReadOnlyDdlRefusal(name);
                    }
                }
                break;
            }
            case CreateTableStatement ct:
            {
                // Call 12: valid CREATE TABLE <new> -> 3370 when alone; invalid forms (e.g. duplicate column 3380,
                // invalid type 3292, existing table 3010) and BIGINT/DATETIME2 (3370 vs MDB 3001 precedence unrecorded)
                // keep ReadOnlyInfo null.
                if (!ct.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2)
                    && DdlBinder.Bind(ct, database, out _, SchemaRoute.Sql) is not null)
                {
                    return ReadOnlyDdlRefusal(ct.TableName);
                }
                break;
            }
            case CreateIndexStatement ci:
            {
                // Call 13: valid CREATE INDEX IX_V ON T (V) -> 3370 when alone.
                if (DdlBinder.Bind(ci, database, out _, SchemaRoute.Sql) is not null)
                {
                    return ReadOnlyDdlRefusal(ci.TableName);
                }
                break;
            }
            case AlterTableStatement { Action: AddColumnsAlterAction addCols } at:
            {
                // Call 14: valid ALTER TABLE T ADD COLUMN W LONG -> 3370 when alone. DdlBinder.Bind validates the
                // table, column names, types and constraints without writing and succeeds (or returns NotModelled.DdlAlterTable
                // for valid-but-unmodelled ADD shapes) only when no bind error (3371, 3380, 3292, 3211, ...) precedes it.
                if (!addCols.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2))
                {
                    BoundDdl? bound = DdlBinder.Bind(at, database, out SqlFailure? bindFailure, SchemaRoute.Sql);
                    if (bound is not null || bindFailure is { NotModelled: "NotModelled.DdlAlterTable" })
                    {
                        return ReadOnlyDdlRefusal(at.TableName);
                    }
                }
                break;
            }
        }
        return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle"));
    }

    private static ActionOutcome ReadOnlyBoundRefusal(BoundDdl plan, ActionErrorSource source)
    {
        if (source == ActionErrorSource.Ado)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle"));
        }
        return plan.Kind switch
        {
            BoundDdlKind.DropTable when plan.Syntax is DropTableStatement { TableNames.Count: 1 } drop => ReadOnlyDdlRefusal(drop.TableNames[0]),
            BoundDdlKind.CreateTable when plan.Syntax is CreateTableStatement create
                && !create.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2) => ReadOnlyDdlRefusal(create.TableName),
            BoundDdlKind.CreateIndex when plan.Syntax is CreateIndexStatement index => ReadOnlyDdlRefusal(index.TableName),
            BoundDdlKind.AlterAddColumn when plan.Syntax is AlterTableStatement { Action: AddColumnsAlterAction addCols } at
                && !addCols.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2) => ReadOnlyDdlRefusal(at.TableName),
            _ => ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle")),
        };
    }

    private static ActionOutcome ReadOnlyDdlRefusal(string tableName) => ActionOutcome.Fail(
        SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle") with
        {
            ReadOnlyInfo = new ReadOnlyActionInfo(3370, SqlMessages.CannotModifyTableDesign(tableName), tableName),
        });
}
