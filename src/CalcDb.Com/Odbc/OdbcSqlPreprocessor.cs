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

        int i = 0;
        int n = rawSql.Length;
        while (i < n)
        {
            char c = rawSql[i];

            // Single-quoted string literal ('...' with '' escape).
            if (c == '\'')
            {
                int start = i++;
                while (i < n)
                {
                    if (rawSql[i] == '\'')
                    {
                        i++;
                        if (i < n && rawSql[i] == '\'')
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

            // Double-quoted string/identifier literal ("..." with "" escape).
            if (c == '"')
            {
                int start = i++;
                while (i < n)
                {
                    if (rawSql[i] == '"')
                    {
                        i++;
                        if (i < n && rawSql[i] == '"')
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

            // Backtick-quoted identifier (`...` with `` escape; matches SQL_IDENTIFIER_QUOTE_CHAR = "`").
            if (c == '`')
            {
                int start = i;
                SkipQuoted(rawSql, ref i, '`');
                sb.Append(rawSql, start, i - start);
                continue;
            }

            // Bracketed Access identifier ([...]).
            if (c == '[')
            {
                int start = i++;
                while (i < n && rawSql[i] != ']')
                {
                    i++;
                }
                if (i < n)
                {
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            // Access date literal (#...#).
            if (c == '#')
            {
                int start = i++;
                while (i < n && rawSql[i] != '#')
                {
                    i++;
                }
                if (i < n)
                {
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            // Line comment (-- ...).
            if (c == '-' && i + 1 < n && rawSql[i + 1] == '-')
            {
                int start = i;
                i += 2;
                while (i < n && rawSql[i] is not ('\r' or '\n'))
                {
                    i++;
                }
                sb.Append(rawSql, start, i - start);
                continue;
            }

            // Block comment (/* ... */).
            if (c == '/' && i + 1 < n && rawSql[i + 1] == '*')
            {
                int start = i;
                i += 2;
                while (i + 1 < n && !(rawSql[i] == '*' && rawSql[i + 1] == '/'))
                {
                    i++;
                }
                i = i + 1 < n ? i + 2 : n;
                sb.Append(rawSql, start, i - start);
                continue;
            }

            // Positional ODBC parameter marker '?'.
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

        return new OdbcPreprocessedSql(
            classification,
            leadingKeyword,
            rawSql,
            sb.ToString(),
            [.. positionalNames]);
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
