using System.Text;

namespace CalcDb.Com.Odbc;

/// <summary>Classification of an incoming ODBC SQL statement text for honest scope enforcement.</summary>
internal enum OdbcStatementClassification : byte
{
    SelectQuery = 1,
    DmlAction = 2,
    DdlStatement = 3,
    UnsupportedVerb = 4,
    Empty = 5,
}

/// <summary>
/// Result of preprocessing an ODBC SQL statement (II-14 §31: decode positional <c>?</c> markers at the ODBC surface
/// and bind directly into shared <c>CalcDb.Sql</c> without introducing an independent SQL dialect).
/// </summary>
internal sealed record OdbcPreprocessedSql(
    OdbcStatementClassification Classification,
    string LeadingKeyword,
    string RawSql,
    string TranslatedSql,
    string[] PositionalParameterNames);

/// <summary>
/// Scans ODBC SQL text outside string literals (<c>'...'</c>, <c>"..."</c>), bracketed identifiers (<c>[...]</c>),
/// Access date literals (<c>#...#</c>), and SQL comments (<c>--...</c>, <c>/*...*/</c>) to:
/// <list type="bullet">
/// <item>Distinguish read-only <c>SELECT</c>/<c>TRANSFORM</c>/<c>TABLE</c>/<c>PARAMETERS ...; SELECT</c> queries from DML/DDL statements belonging to <c>W-L6/mutation-transaction-cancel</c> (<c>p2bs</c>).</item>
/// <item>Translate positional ODBC <c>?</c> parameter markers into unique bracketed parameter names for <c>CalcDb.Sql</c> left-to-right positional binding.</item>
/// </list>
/// </summary>
internal static class OdbcSqlPreprocessor
{
    public static OdbcPreprocessedSql Preprocess(string rawSql)
    {
        if (string.IsNullOrWhiteSpace(rawSql))
        {
            return new OdbcPreprocessedSql(OdbcStatementClassification.Empty, string.Empty, rawSql, string.Empty, []);
        }

        string leadingKeyword = ReadEffectiveStatementKeyword(rawSql);
        if (leadingKeyword.Length == 0)
        {
            return new OdbcPreprocessedSql(OdbcStatementClassification.Empty, string.Empty, rawSql, string.Empty, []);
        }

        OdbcStatementClassification classification = ClassifyKeyword(leadingKeyword);
        if (classification is OdbcStatementClassification.DdlStatement or OdbcStatementClassification.UnsupportedVerb)
        {
            return new OdbcPreprocessedSql(
                classification,
                leadingKeyword,
                rawSql,
                rawSql,
                []);
        }

        string prefix = ChooseCollisionFreePrefix(rawSql);
        StringBuilder sb = new(rawSql.Length + 32);
        List<string> positionalNames = [];
        RewriteSegment(rawSql, 0, rawSql.Length, prefix, sb, positionalNames);

        return new OdbcPreprocessedSql(
            classification,
            leadingKeyword,
            rawSql,
            sb.ToString(),
            [.. positionalNames]);
    }

    private static void RewriteSegment(
        string rawSql,
        int startOffset,
        int endOffset,
        string prefix,
        StringBuilder sb,
        List<string> positionalNames)
    {
        int i = startOffset;
        while (i < endOffset)
        {
            char c = rawSql[i];

            if (c == '\'')
            {
                int start = i++;
                while (i < endOffset)
                {
                    if (rawSql[i] == '\'')
                    {
                        i++;
                        if (i < endOffset && rawSql[i] == '\'')
                        {
                            i++;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            if (c == '"')
            {
                int start = i++;
                while (i < endOffset)
                {
                    if (rawSql[i] == '"')
                    {
                        i++;
                        if (i < endOffset && rawSql[i] == '"')
                        {
                            i++;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            if (c == '`')
            {
                int start = i;
                SkipQuotedBounded(rawSql, ref i, endOffset, '`');
                sb.Append(rawSql, start, i - start);
                continue;
            }

            if (c == '[')
            {
                int start = i++;
                while (i < endOffset && rawSql[i] != ']')
                {
                    i++;
                }
                if (i < endOffset)
                {
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            if (c == '#')
            {
                int start = i++;
                while (i < endOffset && rawSql[i] != '#')
                {
                    i++;
                }
                if (i < endOffset)
                {
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            if (c == '-' && i + 1 < endOffset && rawSql[i + 1] == '-')
            {
                int start = i;
                i += 2;
                while (i < endOffset && rawSql[i] is not ('\r' or '\n'))
                {
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            if (c == '/' && i + 1 < endOffset && rawSql[i + 1] == '*')
            {
                int start = i;
                i += 2;
                while (i + 1 < endOffset && !(rawSql[i] == '*' && rawSql[i + 1] == '/'))
                {
                    i++;
                }
                i = i + 1 < endOffset ? i + 2 : endOffset;
                sb.Append(rawSql, start, i - start);
                continue;
            }

            // ODBC scalar function escape {fn <expr>} (r-odbc-1-dm/odbc-abi-desc-and-stmt-attrs-accdb:
            // ACE evaluates {fn UCASE('abc')} identically under SQL_NOSCAN_OFF and SQL_NOSCAN_ON).
            if (c == '{' && TryFindFnEscapeBounds(rawSql, i, endOffset, out int innerStart, out int innerEnd, out int closePos))
            {
                if (sb.Length > 0 && IsIdentChar(sb[^1]))
                {
                    sb.Append(' ');
                }
                RewriteSegment(rawSql, innerStart, innerEnd, prefix, sb, positionalNames);
                if (closePos + 1 < endOffset && IsIdentChar(rawSql[closePos + 1]) && sb.Length > 0 && !char.IsWhiteSpace(sb[^1]))
                {
                    sb.Append(' ');
                }
                i = closePos + 1;
                continue;
            }

            if (c == '?')
            {
                int ordinal = positionalNames.Count + 1;
                string paramName = $"{prefix}{ordinal}";
                positionalNames.Add(paramName);
                sb.Append('[');
                sb.Append(paramName);
                sb.Append(']');
                i++;
                continue;
            }

            sb.Append(c);
            i++;
        }
    }

    private static bool TryFindFnEscapeBounds(
        string sql,
        int openBracePos,
        int endOffset,
        out int innerStart,
        out int innerEnd,
        out int closeBracePos)
    {
        innerStart = 0;
        innerEnd = 0;
        closeBracePos = 0;

        int i = openBracePos + 1;
        while (i < endOffset && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }
        if (i + 2 >= endOffset ||
            (sql[i] is not ('f' or 'F')) ||
            (sql[i + 1] is not ('n' or 'N')) ||
            !char.IsWhiteSpace(sql[i + 2]))
        {
            return false;
        }

        i += 2;
        while (i < endOffset && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }
        int contentStart = i;
        int braceDepth = 1;

        while (i < endOffset)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                SkipQuotedBounded(sql, ref i, endOffset, c);
                continue;
            }
            if (c == '[')
            {
                i++;
                while (i < endOffset && sql[i] != ']') i++;
                if (i < endOffset) i++;
                continue;
            }
            if (c == '#')
            {
                i++;
                while (i < endOffset && sql[i] != '#') i++;
                if (i < endOffset) i++;
                continue;
            }
            if (c == '-' && i + 1 < endOffset && sql[i + 1] == '-')
            {
                i += 2;
                while (i < endOffset && sql[i] is not ('\r' or '\n')) i++;
                continue;
            }
            if (c == '/' && i + 1 < endOffset && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < endOffset && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                i = i + 1 < endOffset ? i + 2 : endOffset;
                continue;
            }
            if (c == '{')
            {
                braceDepth++;
                i++;
                continue;
            }
            if (c == '}')
            {
                braceDepth--;
                if (braceDepth == 0)
                {
                    int contentEnd = i;
                    while (contentEnd > contentStart && char.IsWhiteSpace(sql[contentEnd - 1]))
                    {
                        contentEnd--;
                    }
                    innerStart = contentStart;
                    innerEnd = contentEnd;
                    closeBracePos = i;
                    return true;
                }
            }
            i++;
        }
        return false;
    }

    private static bool IsIdentChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    private static void SkipQuotedBounded(string sql, ref int i, int endOffset, char quote)
    {
        i++;
        while (i < endOffset)
        {
            if (sql[i] == quote)
            {
                i++;
                if (i < endOffset && sql[i] == quote)
                {
                    i++;
                    continue;
                }
                break;
            }
            i++;
        }
    }

    private static string ChooseCollisionFreePrefix(string sql)
    {
        string prefix = "__odbc_p";
        while (sql.Contains(prefix, StringComparison.OrdinalIgnoreCase))
        {
            prefix += "_";
        }
        return prefix;
    }

    private static OdbcStatementClassification ClassifyKeyword(string keyword)
    {
        if (keyword.Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("SELECT_INTO", StringComparison.OrdinalIgnoreCase))
        {
            return OdbcStatementClassification.DmlAction;
        }
        if (keyword.Equals("CREATE", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("ALTER", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            return OdbcStatementClassification.DdlStatement;
        }
        if (keyword.Equals("GRANT", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("REVOKE", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("EXEC", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase) ||
            keyword.Equals("CALL", StringComparison.OrdinalIgnoreCase))
        {
            return OdbcStatementClassification.UnsupportedVerb;
        }
        return OdbcStatementClassification.SelectQuery;
    }

    /// <summary>
    /// Reads the leading SQL verb, skipping leading whitespace, comments, parenthesized UNION arms,
    /// and any optional Access <c>PARAMETERS ...;</c> preamble.
    /// </summary>
    private static string ReadEffectiveStatementKeyword(string sql)
    {
        int i = 0;
        SkipWhitespaceAndComments(sql, ref i);
        string first = ReadWord(sql, ref i);
        if (first.Equals("PARAMETERS", StringComparison.OrdinalIgnoreCase))
        {
            // Advance past the terminating ';' of the PARAMETERS declaration list (skipping comments/quotes/brackets).
            while (i < sql.Length)
            {
                SkipWhitespaceAndComments(sql, ref i);
                if (i >= sql.Length)
                {
                    break;
                }
                char c = sql[i];
                if (c is '\'' or '"' or '`')
                {
                    SkipQuoted(sql, ref i, c);
                    continue;
                }
                if (c == '[')
                {
                    SkipBracketed(sql, ref i);
                    continue;
                }
                if (c == ';')
                {
                    i++;
                    break;
                }
                i++;
            }
            SkipWhitespaceAndComments(sql, ref i);
            while (i < sql.Length && sql[i] == '(')
            {
                i++;
                SkipWhitespaceAndComments(sql, ref i);
            }
            first = ReadWord(sql, ref i);
        }
        else if (first.Length == 0 && i < sql.Length && sql[i] == '(')
        {
            while (i < sql.Length && sql[i] == '(')
            {
                i++;
                SkipWhitespaceAndComments(sql, ref i);
            }
            first = ReadWord(sql, ref i);
        }

        // Also detect SELECT ... INTO ... (make-table action query) as DML action, including after PARAMETERS or '('!
        if (first.Equals("SELECT", StringComparison.OrdinalIgnoreCase) && ContainsTopLevelSelectInto(sql, i))
        {
            return "SELECT_INTO";
        }

        return first;
    }

    private static bool ContainsTopLevelSelectInto(string sql, int pos)
    {
        int depth = 0;
        int i = pos;
        int n = sql.Length;
        while (i < n)
        {
            SkipWhitespaceAndComments(sql, ref i);
            if (i >= n)
            {
                break;
            }
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                SkipQuoted(sql, ref i, c);
                continue;
            }
            if (c == '[')
            {
                SkipBracketed(sql, ref i);
                continue;
            }
            if (c == '#')
            {
                i++;
                while (i < n && sql[i] != '#')
                {
                    i++;
                }
                if (i < n)
                {
                    i++;
                }
                continue;
            }
            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }
            if (c == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
                i++;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                string word = ReadWord(sql, ref i);
                if (depth == 0)
                {
                    if (word.Equals("INTO", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    if (word.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
                continue;
            }
            i++;
        }
        return false;
    }

    private static void SkipWhitespaceAndComments(string sql, ref int i)
    {
        int n = sql.Length;
        while (i < n)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
                continue;
            }
            if (sql[i] == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                i += 2;
                while (i < n && sql[i] is not ('\r' or '\n'))
                {
                    i++;
                }
                continue;
            }
            if (sql[i] == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(sql[i] == '*' && sql[i + 1] == '/'))
                {
                    i++;
                }
                i = i + 1 < n ? i + 2 : n;
                continue;
            }
            break;
        }
    }

    private static string ReadWord(string sql, ref int i)
    {
        int start = i;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }
        return sql.Substring(start, i - start);
    }

    private static void SkipQuoted(string sql, ref int i, char quote)
    {
        i++;
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                i++;
                if (i < sql.Length && sql[i] == quote)
                {
                    i++;
                    continue;
                }
                break;
            }
            i++;
        }
    }

    private static void SkipBracketed(string sql, ref int i)
    {
        i++;
        while (i < sql.Length && sql[i] != ']')
        {
            i++;
        }
        if (i < sql.Length)
        {
            i++;
        }
    }
}
