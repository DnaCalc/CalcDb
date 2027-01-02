using CalcDb.Expressions;

namespace CalcDb.Sql;

/// <summary>An expression of a statement: its parse (the one expression grammar, II-10 §2) and its source span.</summary>
public sealed record Fragment(ExpressionSyntax Syntax, int Start, int End)
{
    public string Text(string source) => source[Start..End].TrimEnd();
}

/// <summary>The duplicate predicate of a SELECT (II-11 §11): ALL (the default), DISTINCT or DISTINCTROW.</summary>
public enum SelectPredicate : byte
{
    All,
    Distinct,
    DistinctRow,
}

/// <summary>An outer or inner join of two sources (II-11 §8).</summary>
public enum JoinKind : byte
{
    Inner,
    Left,
    Right,
}

/// <summary>A FROM source (II-11 §2 SourceSyntax): a named table or query, or a join of two sources.</summary>
public abstract record SourceSyntax(int Offset);

/// <summary>A table or saved query by name, with its alias and optional external connect string when it has them.</summary>
public sealed record NamedSource(string Name, string? Alias, int Offset, string? ExternalConnect = null) : SourceSyntax(Offset)
{
    /// <summary>The name the statement's scope knows it by.</summary>
    public string ScopeName => Alias ?? Name;
}

/// <summary><c>(SELECT …) [AS alias]</c>, a derived table in FROM (r-sort-3/equality-accdb, r-sort-3b/memo-equality-sql, r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb).</summary>
public sealed record SubquerySource(SelectSyntax Query, string? Alias, int Offset, int InnerStart = 0, int InnerEnd = 0, bool IsBracketDot = false) : SourceSyntax(Offset)
{
    public string ScopeName => Alias ?? "";
}

/// <summary><c>left [INNER|LEFT|RIGHT] JOIN right ON condition</c>.</summary>
public sealed record JoinSource(JoinKind Kind, SourceSyntax Left, SourceSyntax Right, Fragment On, int Offset) : SourceSyntax(Offset);

/// <summary>A select-list item: <c>*</c>, <c>source.*</c>, or an expression with its alias.</summary>
public sealed record SelectItem(Fragment? Expression, bool Star, string? StarSource, string? Alias, int Offset);

/// <summary>An ORDER BY key.</summary>
public sealed record OrderItem(Fragment Expression, bool Descending);

/// <summary>TOP n or TOP n PERCENT (II-11 §12), with the number as written.</summary>
public readonly record struct TopClause(double Count, bool Percent, string Text);

/// <summary>
/// A PARAMETERS declaration (II-11 §2 parameter_declarations; qualified.md R-SQL-3 SQL-META parameters): its name as
/// written, its DAO type (DataTypeEnum, Parameter.Type) and the Field.Type of a column that projects it bare, which is
/// the same except for BigInt (16, Parameter.Type 19) and Value (0, Parameter.Type 10; not identified, null)
/// (r-sql-13b/params-declared-type-names).
/// </summary>
public sealed record ParameterDeclaration(string Name, int DaoType, int? FieldType, int? TextSize = null);

/// <summary>A later arm of a UNION with the operator before it (II-11 §15: each UNION/ALL token kept with its arm).</summary>
public readonly record struct UnionArm(bool All, SelectSyntax Select);

/// <summary>
/// A parsed statement (II-11 §2 QuerySyntax: the declarations, the body, the source and the spans, no binding): a SELECT,
/// whose first arm is this object's own clauses, with its later UNION arms and the union's final ORDER BY. Owns its
/// expressions' literal texts until <see cref="Dispose"/>; the binder takes over the ones its programs keep.
/// </summary>
public sealed class SelectSyntax : IDisposable
{
    internal SelectSyntax(string source)
    {
        Source = source;
    }

    public string Source { get; }

    /// <summary>The PARAMETERS declarations, in order (a statement's, never an arm's).</summary>
    public List<ParameterDeclaration> Parameters { get; } = [];

    /// <summary>The arms after the first, in order; empty for a plain SELECT.</summary>
    public List<UnionArm> Unions { get; } = [];

    /// <summary>The ORDER BY of a union, over its output (written after the last arm).</summary>
    public List<OrderItem> UnionOrderBy { get; } = [];

    public bool IsUnion => Unions.Count > 0;

    public SelectPredicate Predicate { get; internal set; }

    public TopClause? Top { get; internal set; }

    public List<SelectItem> Items { get; } = [];

    /// <summary>The target table of a make-table <c>SELECT ... INTO target FROM ...</c>, or null.</summary>
    public string? IntoTarget { get; internal set; }

    /// <summary>Whether <c>WITH OWNERACCESS OPTION</c> appeared at the end of the statement.</summary>
    public bool WithOwnerAccess { get; internal set; }

    /// <summary>The comma-separated FROM sources, in order.</summary>
    public List<SourceSyntax> From { get; } = [];

    public Fragment? Where { get; internal set; }

    public List<Fragment> GroupBy { get; } = [];

    public Fragment? Having { get; internal set; }

    public List<OrderItem> OrderBy { get; } = [];

    /// <summary>The parsed TRANSFORM ... PIVOT clause when this statement is a crosstab query, else null.</summary>
    internal CrosstabClause? Crosstab { get; set; }

    public bool IsCrosstab => Crosstab is not null;

    /// <summary>Source span of this SELECT arm (used by UNION definition storage, r-q39).</summary>
    internal int ArmStart { get; set; }

    internal int ArmEnd { get; set; }

    internal int? OrderByStart { get; set; }

    internal bool ParenthesizedArm { get; set; }

    internal bool IsTableArm { get; set; }

    /// <summary>Every expression of the statement, for disposal.</summary>
    internal List<Fragment> Fragments { get; } = [];

    public void Dispose()
    {
        foreach (Fragment f in Fragments)
        {
            f.Syntax.Dispose();
        }
        Fragments.Clear();
        foreach (SourceSyntax source in From)
        {
            DisposeSource(source);
        }
        foreach (UnionArm arm in Unions)
        {
            arm.Select.Dispose();
        }
    }

    internal static void DisposeSource(SourceSyntax? source)
    {
        switch (source)
        {
            case SubquerySource sub:
                sub.Query.Dispose();
                break;
            case JoinSource join:
                DisposeSource(join.Left);
                DisposeSource(join.Right);
                break;
        }
    }
}

/// <summary>Classification of a parsed item inside a crosstab <c>PIVOT expr IN (...)</c> fixed heading list.</summary>
internal enum PivotInItemKind : byte
{
    Raw = 0,
    TextLiteral = 1,
    DateLiteral = 2,
}

/// <summary>An item inside a crosstab <c>PIVOT expr IN (...)</c> fixed heading list.</summary>
internal sealed record PivotInItem(
    string RawText,
    bool IsQuoted,
    int Offset,
    PivotInItemKind Kind = PivotInItemKind.Raw,
    string? UnescapedText = null,
    double? DateValue = null);

/// <summary>
/// A parsed Access crosstab clause (<c>TRANSFORM expr [AS alias] SELECT ... FROM ... GROUP BY ... PIVOT expr [IN (...)]</c>)
/// attached to <see cref="SelectSyntax.Crosstab"/>; its fragments live in <see cref="SelectSyntax.Fragments"/>.
/// </summary>
internal sealed class CrosstabClause(
    Fragment transform,
    string? transformAlias,
    Fragment pivot,
    IReadOnlyList<PivotInItem>? pivotIn,
    string? pivotClauseText = null)
{
    public Fragment Transform { get; } = transform;

    public string? TransformAlias { get; } = transformAlias;

    public Fragment Pivot { get; } = pivot;

    public IReadOnlyList<PivotInItem>? PivotIn { get; } = pivotIn;

    public string? PivotClauseText { get; } = pivotClauseText;
}

/// <summary>
/// A parsed Access crosstab query (<c>TRANSFORM expr [AS alias] SELECT ... FROM ... GROUP BY ... PIVOT expr [IN (...)]</c>,
/// r-q39 crosstab-accdb). Owns its <see cref="Select"/> and its expression fragments until <see cref="Dispose"/>.
/// </summary>
internal sealed class CrosstabSyntax(Fragment transform, string? transformAlias, SelectSyntax select, Fragment pivot, bool hasPivotIn) : IDisposable
{
    public Fragment Transform { get; } = transform;

    public string? TransformAlias { get; } = transformAlias;

    public SelectSyntax Select { get; } = select;

    public Fragment Pivot { get; } = pivot;

    public bool HasPivotIn { get; } = hasPivotIn;

    public IReadOnlyList<PivotInItem>? PivotIn => Select.Crosstab?.PivotIn;

    public string? PivotClauseText => Select.Crosstab?.PivotClauseText;

    public void Dispose() => Select.Dispose();
}

/// <summary>
/// The Access SELECT grammar (W-06/parser-binder-scan, II-11 §2), over the one expression grammar: the statement's words
/// and punctuation are read here, each expression by <see cref="ExpressionSyntax.ParseFragment"/>, which stops where a
/// clause word, a comma or the end follows. Covered: <c>SELECT [ALL|DISTINCT|DISTINCTROW] [TOP n [PERCENT]] items FROM
/// sources [WHERE e] [GROUP BY e, …] [HAVING e] [ORDER BY e [ASC|DESC], …] [;]</c>, items <c>*</c>, <c>s.*</c> and
/// <c>e [AS alias]</c>, sources a name with an optional alias, a comma list and <c>INNER|LEFT [OUTER]|RIGHT [OUTER] JOIN
/// … ON …</c>, a chain of joins only parenthesized (R-SQL-1 SQL-B: unparenthesised chains fail 3075); a leading
/// <c>PARAMETERS name type, …;</c>; <c>TRANSFORM … PIVOT … [IN (…)]</c> crosstabs; arms joined by <c>UNION [ALL]</c>,
/// each optionally parenthesized, with the union's ORDER BY after the last. Other statements and forms (<c>IN 'file'</c>) are named not-modelled cases.
/// </summary>
public static class SqlParser
{
    /// <summary>3141, the SELECT statement's own syntax error (r-sql-2-3/top-arguments: TOP 0, TOP -1; r-q25-nz-3141/baseline, alias-int-alone: unbracketed reserved word after AS).</summary>
    public const string SelectSyntaxError = "The SELECT statement includes a reserved word or an argument name that is misspelled or missing, or the punctuation is incorrect.";

    /// <summary>3143 (r-def-expr-sql/crosstab-syntax-errors, r-sql-13b/pivot-in-list-forms).</summary>
    public const string TransformSyntaxError = "Syntax error in TRANSFORM statement.";

    /// <summary>3318 (r-def-expr-sql/crosstab-syntax-errors #126, #138: TOP inside TRANSFORM).</summary>
    public const string TopNotAllowedInTransform = "Values specified in a TOP clause are not allowed in delete queries or reports.";

    /// <summary>3131, the FROM clause syntax error (r-q25-nz-3141/alias-int-positions, alias-from-words, alias-more-words; r-def-expr-sql/sql-insert-values-forms; r-sql-13b/union-syntax-forms).</summary>
    public const string FromSyntaxError = "Syntax error in FROM clause.";

    /// <summary>3450, incomplete query clause (r-q25-nz-3141/alias-from-words #107: FROM Mx AS UNION).</summary>
    public const string IncompleteQueryClause = "Syntax error in query. Incomplete query clause.";

    /// <summary>3139 (r-sql-13b/params-declaration-syntax, params-declared-type-names).</summary>
    public const string ParameterClauseError = "Syntax error in PARAMETER clause.";

    /// <summary>3129 (r-sql-13b/params-declaration-syntax: two PARAMETERS clauses; union-syntax-forms: UNION DISTINCT, UNION CORRESPONDING).</summary>
    public const string InvalidStatement = "Invalid SQL statement; expected 'DELETE', 'INSERT', 'PROCEDURE', 'SELECT', or 'UPDATE'.";

    /// <summary>3257 (r-def-expr-sql/sql-nonstandard-clauses-select call 70: SELECT ID FROM Dm WITH (NOLOCK)).</summary>
    public const string WithClauseSyntaxError = "Syntax error in WITH OWNERACCESS OPTION declaration.";

    /// <summary>
    /// The declared type names (qualified.md R-SQL-3 SQL-META parameters, r-sql-13b/params-declared-type-names): their
    /// DAO types, or 0 for the names ACE refuses with 3139.
    /// </summary>
    private static readonly Dictionary<string, int> ParameterTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Bit"] = 1,
        ["YesNo"] = 1,
        ["Byte"] = 2,
        ["Short"] = 3,
        ["SmallInt"] = 3,
        ["Long"] = 4,
        ["Integer"] = 4,
        ["Int"] = 4,
        ["Currency"] = 5,
        ["Money"] = 5,
        ["IEEESingle"] = 6,
        ["Single"] = 6,
        ["Real"] = 6,
        ["IEEEDouble"] = 7,
        ["Double"] = 7,
        ["Float"] = 7,
        ["Numeric"] = 7,
        ["DateTime"] = 8,
        ["Date"] = 8,
        ["Binary"] = 9,
        ["Text"] = 10,
        ["Char"] = 10,
        ["VarChar"] = 10,
        ["Value"] = 10,
        ["LongBinary"] = 11,
        ["LongText"] = 12,
        ["Guid"] = 15,
        ["BigInt"] = 19,
        ["DateTime2"] = 20,
        ["Decimal"] = 0,
        ["Memo"] = 0,
        ["Counter"] = 0,
        ["Boolean"] = 0,
        ["Variant"] = 0,
        ["TinyInt"] = 0,
        ["DateTimeExtended"] = 0,
        ["Object"] = 0,
        ["OLEObject"] = 0,
    };

    [Flags]
    private enum WordRole : byte
    {
        None = 0,

        /// <summary>Stops bare names (<c>s.*</c>, <c>FROM table</c>, bare <c>FROM t alias</c>).</summary>
        Clause = 1,

        /// <summary>
        /// Refused unbracketed after <c>AS</c> in a SELECT list (3141) and in <c>FROM ... AS</c> (3131, except <c>UNION</c> 3450):
        /// exactly the 66 words refused across r-q25-nz-3141/alias-type-words (24), r-q25-nz-3141/alias-clause-words (31),
        /// r-q25-nz-3141/alias-from-words, and r-q25-nz-3141/alias-more-words (11). The 39 accepted words and unprobed words
        /// do not carry this flag.
        /// </summary>
        ReservedAlias = 2,
    }

    private static readonly Dictionary<string, WordRole> ReservedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // 27 clause words, all refused after AS (24 in r-q25-nz-3141/alias-clause-words + 3 in alias-more-words / alias-from-words):
        ["SELECT"] = WordRole.Clause | WordRole.ReservedAlias,
        ["FROM"] = WordRole.Clause | WordRole.ReservedAlias,
        ["WHERE"] = WordRole.Clause | WordRole.ReservedAlias,
        ["GROUP"] = WordRole.Clause | WordRole.ReservedAlias,
        ["HAVING"] = WordRole.Clause | WordRole.ReservedAlias,
        ["ORDER"] = WordRole.Clause | WordRole.ReservedAlias,
        ["BY"] = WordRole.Clause | WordRole.ReservedAlias,
        ["AS"] = WordRole.Clause | WordRole.ReservedAlias,
        ["ON"] = WordRole.Clause | WordRole.ReservedAlias,
        ["INNER"] = WordRole.Clause | WordRole.ReservedAlias,
        ["LEFT"] = WordRole.Clause | WordRole.ReservedAlias,
        ["RIGHT"] = WordRole.Clause | WordRole.ReservedAlias,
        ["JOIN"] = WordRole.Clause | WordRole.ReservedAlias,
        ["UNION"] = WordRole.Clause | WordRole.ReservedAlias,
        ["ASC"] = WordRole.Clause | WordRole.ReservedAlias,
        ["DESC"] = WordRole.Clause | WordRole.ReservedAlias,
        ["IN"] = WordRole.Clause | WordRole.ReservedAlias,
        ["TOP"] = WordRole.Clause | WordRole.ReservedAlias,
        ["DISTINCT"] = WordRole.Clause | WordRole.ReservedAlias,
        ["DISTINCTROW"] = WordRole.Clause | WordRole.ReservedAlias,
        ["ALL"] = WordRole.Clause | WordRole.ReservedAlias,
        ["WITH"] = WordRole.Clause | WordRole.ReservedAlias,
        ["TRANSFORM"] = WordRole.Clause | WordRole.ReservedAlias,
        ["PIVOT"] = WordRole.Clause | WordRole.ReservedAlias,
        ["OUTER"] = WordRole.Clause | WordRole.ReservedAlias,
        ["PERCENT"] = WordRole.Clause | WordRole.ReservedAlias,
        ["PARAMETERS"] = WordRole.Clause | WordRole.ReservedAlias,

        // 7 additional clause/DML words refused in r-q25-nz-3141/alias-clause-words and alias-from-words:
        ["INTO"] = WordRole.ReservedAlias,
        ["TABLE"] = WordRole.ReservedAlias,
        ["SET"] = WordRole.ReservedAlias,
        ["VALUES"] = WordRole.ReservedAlias,
        ["UPDATE"] = WordRole.ReservedAlias,
        ["DELETE"] = WordRole.ReservedAlias,
        ["INSERT"] = WordRole.ReservedAlias,

        // 24 type words refused in r-q25-nz-3141/alias-type-words and alias-from-words:
        ["INT"] = WordRole.ReservedAlias,
        ["INTEGER"] = WordRole.ReservedAlias,
        ["LONG"] = WordRole.ReservedAlias,
        ["SHORT"] = WordRole.ReservedAlias,
        ["BYTE"] = WordRole.ReservedAlias,
        ["SINGLE"] = WordRole.ReservedAlias,
        ["DOUBLE"] = WordRole.ReservedAlias,
        ["CURRENCY"] = WordRole.ReservedAlias,
        ["TEXT"] = WordRole.ReservedAlias,
        ["DATE"] = WordRole.ReservedAlias,
        ["DATETIME"] = WordRole.ReservedAlias,
        ["YESNO"] = WordRole.ReservedAlias,
        ["BIT"] = WordRole.ReservedAlias,
        ["BINARY"] = WordRole.ReservedAlias,
        ["GUID"] = WordRole.ReservedAlias,
        ["CHAR"] = WordRole.ReservedAlias,
        ["VARCHAR"] = WordRole.ReservedAlias,
        ["NUMERIC"] = WordRole.ReservedAlias,
        ["FLOAT"] = WordRole.ReservedAlias,
        ["REAL"] = WordRole.ReservedAlias,
        ["VALUE"] = WordRole.ReservedAlias,
        ["STRING"] = WordRole.ReservedAlias,
        ["NUMBER"] = WordRole.ReservedAlias,
        ["TIMESTAMP"] = WordRole.ReservedAlias,

        // 8 additional words refused in r-q25-nz-3141/alias-more-words (alongside OUTER, PERCENT, PARAMETERS above):
        ["OWNERACCESS"] = WordRole.ReservedAlias,
        ["TIME"] = WordRole.ReservedAlias,
        ["LONGTEXT"] = WordRole.ReservedAlias,
        ["LONGBINARY"] = WordRole.ReservedAlias,
        ["VARBINARY"] = WordRole.ReservedAlias,
        ["MONEY"] = WordRole.ReservedAlias,
        ["SMALLINT"] = WordRole.ReservedAlias,
        ["UNIQUE"] = WordRole.ReservedAlias,
    };

    private static bool HasRole(string word, WordRole role) =>
        role != WordRole.None && ReservedWords.TryGetValue(word, out WordRole flags) && (flags & role) != 0;

    /// <summary>
    /// Parse a statement. The text ends at its first NUL (qualified.md "refusals of a SELECT's output"); 65534 units or
    /// more fail 3035, and between 65001 and 65533 the limit is not identified (R-SQL-1 SQL-B limits).
    /// </summary>
    public static SelectSyntax? Parse(string source, out SqlFailure? failure)
    {
        if (!NormalizeSource(ref source, out failure))
        {
            return null;
        }
        var p = new Parser(source);
        var statement = new SelectSyntax(source);
        // r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb: trailing WITH OWNERACCESS OPTION
        // on SELECT is accepted so QueryDef.Parameters and SELECT binding work on views created with that option.
        failure = p.Select(statement, allowWith: true);
        if (failure is null && p.BadName)
        {
            failure = SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
        }
        if (failure is not null)
        {
            statement.Dispose();
            return null;
        }
        return statement;
    }

    internal static bool NormalizeSource(ref string source, out SqlFailure? failure)
    {
        int nul = source.IndexOf('\0', StringComparison.Ordinal);
        if (nul >= 0)
        {
            source = source[..nul];
        }
        if (source.Length >= 65534)
        {
            failure = SqlFailure.Ace(SqlPhase.Parse, 3035, "System resource exceeded.");
            return false;
        }
        if (source.Length > 65000)
        {
            failure = SqlFailure.Open(SqlPhase.Parse, "NotModelled.StatementLength", $"{source.Length} units: the length limit lies between 65000 and 65534");
            return false;
        }
        failure = null;
        return true;
    }

    /// <summary>
    /// Scans <paramref name="text"/> for the first top-level <c>;</c> outside single/double-quoted strings (with doubled
    /// escapes), <c>[...]</c> bracketed identifiers, <c>`...`</c> backtick identifiers, and <c>#...#</c> date literals
    /// (II-11, R-SQL-1, R-SQL-2, BUG-CRB-023).
    /// </summary>
    internal static int FindTopLevelSemicolon(ReadOnlySpan<char> text)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"')
            {
                i++;
                while (i < text.Length)
                {
                    if (text[i] == c)
                    {
                        i++;
                        if (i < text.Length && text[i] == c)
                        {
                            i++;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (c is '[' or '`' or '#')
            {
                char close = c == '[' ? ']' : c;
                int end = text[(i + 1)..].IndexOf(close);
                if (end < 0)
                {
                    return -1;
                }
                i += 1 + end + 1;
                continue;
            }
            if (c == ';')
            {
                return i;
            }
            i++;
        }
        return -1;
    }

    internal static SqlFailure? ParseLeadingParameters(string source, ref int position, List<ParameterDeclaration> parameters)
    {
        var p = new Parser(source, position);
        var scratch = new SelectSyntax(source);
        try
        {
            SqlFailure? failure = p.LeadingParameters(scratch);
            if (failure is not null)
            {
                return failure;
            }
            parameters.AddRange(scratch.Parameters);
            position = p.Position;
            return null;
        }
        finally
        {
            scratch.Dispose();
        }
    }

    /// <summary>
    /// Parse the SELECT body of an <c>INSERT INTO … SELECT …</c> starting at <paramref name="position"/>: handles both
    /// standard SELECT with FROM and FROM-less constant SELECT (<c>INSERT INTO U (ID, K) SELECT 602, 'y'</c>,
    /// r-def-expr-sql/sql-insert-values-forms), refuses UNION with 3131 (same record), and leaves <paramref name="position"/>
    /// before any trailing <c>WITH OWNERACCESS OPTION</c> or <c>;</c>.
    /// </summary>
    internal static SelectSyntax? ParseInsertSelect(string source, ref int position, out bool hasFrom, out SqlFailure? failure)
    {
        var p = new Parser(source, position);
        var statement = new SelectSyntax(source);
        failure = p.InsertSelectBody(statement, out hasFrom);
        if (failure is null && p.BadName)
        {
            failure = SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
        }
        if (failure is not null)
        {
            statement.Dispose();
            return null;
        }
        position = p.Position;
        return statement;
    }

    internal static bool ParseEmbeddedSubquery(string source, int start, out object? subquery, out int end, out ExpressionFailure? failure) =>
        Parser.ParseNestedSelect(source, start, armDepth: 1, out subquery, out end, out failure);

    internal static SelectSyntax? ParseUpdateFrom(string source, ref int position, IReadOnlyList<ParameterDeclaration> parameters, out SqlFailure? failure)
    {
        var p = new Parser(source, position) { StopAtSet = true };
        var statement = new SelectSyntax(source);
        statement.Parameters.AddRange(parameters);
        failure = p.UpdateFrom(statement);
        if (failure is null && p.BadName)
        {
            failure = SqlFailure.Ace(SqlPhase.Parse, 3144, "Syntax error in UPDATE statement.");
        }
        if (failure is not null)
        {
            statement.Dispose();
            return null;
        }
        position = p.Position;
        return statement;
    }

    internal static SelectSyntax? ParseDeleteFrom(string source, ref int position, IReadOnlyList<ParameterDeclaration> parameters, out SqlFailure? failure)
    {
        var p = new Parser(source, position);
        var statement = new SelectSyntax(source);
        statement.Parameters.AddRange(parameters);
        failure = p.UpdateFrom(statement);
        if (failure is null && p.BadName)
        {
            failure = SqlFailure.Ace(SqlPhase.Parse, 3131, "Syntax error in FROM clause.");
        }
        if (failure is not null)
        {
            statement.Dispose();
            return null;
        }
        position = p.Position;
        return statement;
    }

    /// <summary>
    /// Parse a SELECT, SELECT INTO or UNION statement for saved-query definition compilation (<see cref="QueryDefinitionCompiler"/>):
    /// reuses the one SELECT grammar while also accepting <c>SELECT ... INTO target FROM ...</c> and recognizing trailing
    /// <c>WITH OWNERACCESS OPTION</c> so the definition compiler can refuse undecided clauses explicitly by name.
    /// </summary>
    internal static SelectSyntax? ParseForDefinition(string source, out SqlFailure? failure)
    {
        if (!NormalizeSource(ref source, out failure))
        {
            return null;
        }
        var p = new Parser(source);
        var statement = new SelectSyntax(source);
        failure = p.Select(statement, allowInto: true, allowWith: true);
        if (failure is null && p.BadName)
        {
            failure = SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
        }
        if (failure is not null)
        {
            statement.Dispose();
            return null;
        }
        return statement;
    }

    /// <summary>
    /// Parse a single-table <c>TRANSFORM expr [AS alias] SELECT ... FROM ... GROUP BY ... PIVOT expr [;]</c> statement
    /// for saved-query definition compilation (<see cref="QueryDefinitionCompiler"/>; r-q39 crosstab-accdb).
    /// </summary>
    internal static CrosstabSyntax? ParseCrosstab(string source, out SqlFailure? failure)
    {
        if (!NormalizeSource(ref source, out failure))
        {
            return null;
        }
        var p = new Parser(source);
        var statement = new SelectSyntax(source);
        failure = p.Crosstab(statement, out Fragment? transform, out string? transformAlias, out Fragment? pivot, out bool hasPivotIn);
        if (failure is null && p.BadName)
        {
            failure = SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
        }
        if (failure is not null)
        {
            statement.Dispose();
            return null;
        }
        return new CrosstabSyntax(transform!, transformAlias, statement, pivot!, hasPivotIn);
    }

    /// <summary>
    /// Parse a nested SQL <c>SELECT</c> (including <c>UNION</c> arms) inside an expression (<c>(SELECT …)</c>,
    /// <c>EXISTS (SELECT …)</c>, <c>IN (SELECT …)</c>, <c>ANY</c>/<c>ALL (SELECT …)</c>). Used as the
    /// <see cref="SubqueryParser"/> callback for <see cref="ExpressionSyntax.Parse"/> and
    /// <see cref="ExpressionSyntax.ParseFragment"/>.
    /// </summary>
    internal static bool TryParseNestedSelect(string source, int start, out object? subquery, out int end, out ExpressionFailure? failure) =>
        Parser.ParseNestedSelect(source, start, armDepth: 1, out subquery, out end, out failure);

    private sealed class Parser(string s, int start = 0)
    {
        private int _p = start;

        public int Position => _p;

        /// <summary>The depth of parenthesized arms the position is inside: there a ')' ends a clause.</summary>
        private int _armDepth;

        public bool StopAtSet { get; init; }

        public SqlFailure? UpdateFrom(SelectSyntax statement)
        {
            do
            {
                if (Source(statement, out SourceSyntax? src) is { } sf)
                {
                    return sf;
                }
                statement.From.Add(src!);
            }
            while (TakeSymbol(','));
            return null;
        }

        internal static bool ParseNestedSelect(string source, int start, int armDepth, out object? subquery, out int end, out ExpressionFailure? failure)
        {
            subquery = null;
            end = start;
            failure = null;
            var subParser = new Parser(source, start) { _armDepth = armDepth };
            var inner = new SelectSyntax(source);
            SqlFailure? sf = subParser.QueryBody(inner);
            if (sf is null && subParser.BadName)
            {
                sf = SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
            }
            if (sf is not null)
            {
                inner.Dispose();
                failure = sf.IsNotModelled
                    ? ExpressionFailure.Open(ExpressionPhase.Parse, sf.NotModelled!, sf.Message) with { Site = subParser.Position }
                    : ExpressionFailure.Ace(ExpressionPhase.Parse, sf.Number, sf.Message) with { Site = subParser.Position };
                return false;
            }
            subquery = inner;
            end = subParser.Position;
            return true;
        }

        private bool ParseSubquery(string source, int start, out object? subquery, out int end, out ExpressionFailure? failure) =>
            ParseNestedSelect(source, start, _armDepth + 1, out subquery, out end, out failure);

        private static SqlFailure Open(string name, string detail) => SqlFailure.Open(SqlPhase.Parse, name, detail);

        /// <summary>A bracketed name followed by another ']' was read.</summary>
        public bool BadName { get; private set; }

        private static bool IsSqlWhiteSpace(char c) =>
            c is ' ' or '\t' or '\r' or '\n' or '\v' or '\f';

        private void Skip()
        {
            while (_p < s.Length && IsSqlWhiteSpace(s[_p]))
            {
                _p++;
            }
        }

        private bool AtEnd()
        {
            Skip();
            return _p >= s.Length;
        }

        private static bool IsNonAsciiWhiteSpace(char c) => c > 0x7F && char.IsWhiteSpace(c);

        private static bool IsWordStart(char c) =>
            char.IsLetter(c) || c == '_' || (c > 0x7F && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.CurrencySymbol);

        private static bool IsWordPart(char c) =>
            char.IsLetterOrDigit(c) || c == '_' || (c > 0x7F && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.CurrencySymbol);

        /// <summary>The word at the position (letters, digits, _), without consuming it.</summary>
        private string? PeekWord()
        {
            Skip();
            int q = _p;
            if (q >= s.Length || !IsWordStart(s[q]))
            {
                return null;
            }
            while (q < s.Length && IsWordPart(s[q]))
            {
                q++;
            }
            return s[_p..q];
        }

        private bool IsWord(string word)
        {
            string? found = PeekWord();
            if (found is null || !string.Equals(found, word, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            // r-def-expr-sql/sql-text-framing-forms calls 112, 119, 126, 133:
            // non-ASCII whitespace (\u00A0, \u3000, \u2003) is not a token separator in ACE SQL.
            return _p + found.Length >= s.Length || !IsNonAsciiWhiteSpace(s[_p + found.Length]);
        }

        private bool TakeWord(string word)
        {
            if (!IsWord(word))
            {
                return false;
            }
            _p += word.Length;
            return true;
        }

        private bool IsSymbol(char c)
        {
            Skip();
            return _p < s.Length && s[_p] == c;
        }

        private bool TakeSymbol(char c)
        {
            if (!IsSymbol(c))
            {
                return false;
            }
            _p++;
            return true;
        }

        /// <summary>
        /// A name: <c>[any text]</c>, <c>`any text`</c> (qualified.md R-SQL-1 SQL-B, corrected: backticks quote names as
        /// brackets do, r-q3-sql/backtick-names) or a word that does not carry any role in <paramref name="disallowed"/>.
        /// </summary>
        private string? Name(WordRole disallowed = WordRole.Clause)
        {
            Skip();
            if (_p < s.Length && s[_p] is '[' or '`')
            {
                char closing = s[_p] == '[' ? ']' : '`';
                int close = s.IndexOf(closing, _p + 1);
                if (close < 0)
                {
                    return null;
                }
                string name = s[(_p + 1)..close];
                _p = close + 1;
                if (closing == ']' && _p < s.Length && s[_p] == ']')
                {
                    // r-sql-1/b-brackets: [x]]y] is 3141 (no escaped bracket).
                    BadName = true;
                }
                return name;
            }
            string? word = PeekWord();
            if (word is null || HasRole(word, disallowed))
            {
                return null;
            }
            _p += word.Length;
            return word;
        }

        private SqlFailure? Expression(SelectSyntax statement, out Fragment? fragment, bool allowForeignParameterMarkers = false)
        {
            Skip();
            int start = _p;
            ExpressionSyntax syntax = ExpressionSyntax.ParseFragment(s, start, ParseSubquery, out int end, allowForeignParameterMarkers: allowForeignParameterMarkers);
            if (syntax.Failure is not null && TryRewriteBareBracedGuids(s, start, out string rewritten, out List<(int RewrittenEnd, int Delta)> guidOffsets))
            {
                ExpressionSyntax retried = ExpressionSyntax.ParseFragment(rewritten, start, null, out int rewrittenEnd, allowForeignParameterMarkers: allowForeignParameterMarkers);
                if (retried.Failure is null)
                {
                    syntax.Dispose();
                    int addedBeforeEnd = 0;
                    foreach ((int rEnd, int delta) in guidOffsets)
                    {
                        if (rEnd <= rewrittenEnd)
                        {
                            addedBeforeEnd += delta;
                        }
                    }
                    syntax = retried;
                    end = rewrittenEnd - addedBeforeEnd;
                }
                else
                {
                    retried.Dispose();
                }
            }
            if (syntax.Failure is { } f)
            {
                syntax.Dispose();
                fragment = null;
                int clauseEnd = ScanClauseExpressionEnd(start);
                if (ContainsUnquotedIdentityToken(s, start, clauseEnd))
                {
                    // ACE supports @@IDENTITY (last inserted AutoNumber; r-fix-fmt-sort/fmt2b-au-reseed-ladder),
                    // whereas arbitrary @@FOO fails ACE 3075 (r-q129 lx_at2_foo). Keep @@IDENTITY honestly NotModelled.
                    return Open("NotModelled.IdentityQuery", "SELECT @@IDENTITY is not modelled");
                }
                if (!f.IsNotModelled && Depth(start, s.Length) >= 31)
                {
                    return new SqlFailure(SqlPhase.Parse, 3075, SqlFailure.TruncateAceDescription($"Expression too complex{SqlFailure.QueryExpression}{s[start..].TrimEnd()}'.")) { ExcerptExact = false };
                }
                if (f.NotModelled == "NotModelled.Subquery" && IsUnparenthesizedExistsSelect(start))
                {
                    // r-sql-13b/sub-exists-vs-in-null call 125: WHERE EXISTS SELECT * FROM CX fails 3075
                    // "Syntax error in query expression 'EXISTS SELECT * FROM CX'."
                    (int spanEnd, bool hasTrailingClause) = ScanUnparenthesizedExistsEnd(start);
                    return new SqlFailure(SqlPhase.Parse, 3075, $"Syntax error{SqlFailure.QueryExpression}{s[start..spanEnd].TrimEnd()}'.") { ExcerptExact = !hasTrailingClause };
                }
                if (f.Message == ExpressionMessages.CommaSyntax || f.FullClauseExcerpt)
                {
                    int spanEnd = clauseEnd;
                    if (f.Message == ExpressionMessages.SyntaxError && spanEnd < s.Length && s[spanEnd] == ';')
                    {
                        spanEnd++;
                    }
                    return SqlFailure.Of(f with { Site = spanEnd, ExactExcerpt = true }, SqlPhase.Parse, s, start, spanEnd);
                }
                return SqlFailure.Of(f, SqlPhase.Parse, s, start, end);
            }
            fragment = new Fragment(syntax, start, end);
            statement.Fragments.Add(fragment);
            _p = end;
            return Complexity(fragment);
        }

        private static bool ContainsUnquotedIdentityToken(string source, int start, int end)
        {
            const string token = "@@IDENTITY";
            int p = start;
            char quote = '\0';
            while (p < end)
            {
                char c = source[p];
                if (quote != '\0')
                {
                    if (quote == '[')
                    {
                        if (c == ']')
                        {
                            quote = '\0';
                        }
                    }
                    else if (c == quote)
                    {
                        if (quote is '\'' or '"' && p + 1 < end && source[p + 1] == quote)
                        {
                            p += 2;
                            continue;
                        }
                        quote = '\0';
                    }
                    p++;
                    continue;
                }
                if (c == '#' && TrySkipClosedDateLiteral(source, start, p, out int afterDate) && afterDate <= end)
                {
                    p = afterDate;
                    continue;
                }
                if (c is '\'' or '"' or '[' or '`')
                {
                    quote = c;
                    p++;
                    continue;
                }
                if (c == '@'
                    && p + token.Length <= end
                    && source.AsSpan(p, token.Length).Equals(token, StringComparison.OrdinalIgnoreCase)
                    && (p == start || (!IsWordPart(source[p - 1]) && source[p - 1] != '@'))
                    && (p + token.Length == end || !IsWordPart(source[p + token.Length])))
                {
                    return true;
                }
                p++;
            }
            return false;
        }

        private static bool TryRewriteBareBracedGuids(
            string source,
            int start,
            out string rewritten,
            out List<(int RewrittenEnd, int Delta)> offsets)
        {
            rewritten = string.Empty;
            offsets = [];
            if (source.IndexOf('{', start) < 0)
            {
                return false;
            }
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 call 256):
            // ACE SQL accepts bare braced GUID literals {00000000-0000-0000-0000-000000000000} inside expressions such as
            // IIf(IsNull(G), {00000000-0000-0000-0000-000000000000}, G) identically to {guid {...}}.
            var sb = new System.Text.StringBuilder(source.Length + 16);
            sb.Append(source, 0, start);
            int p = start;
            char quote = '\0';
            while (p < source.Length)
            {
                char c = source[p];
                if (quote != '\0')
                {
                    sb.Append(c);
                    if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                    {
                        if (quote is '\'' or '"' && p + 1 < source.Length && source[p + 1] == quote)
                        {
                            sb.Append(source[p + 1]);
                            p += 2;
                            continue;
                        }
                        quote = '\0';
                    }
                    p++;
                    continue;
                }
                if (c == '#')
                {
                    if (TrySkipClosedDateLiteral(source, start, p, out int afterDate))
                    {
                        sb.Append(source, p, afterDate - p);
                        p = afterDate;
                        continue;
                    }
                    sb.Append(c);
                    p++;
                    continue;
                }
                if (c is '\'' or '"' or '[')
                {
                    quote = c;
                    sb.Append(c);
                    p++;
                    continue;
                }
                if (c == '{' && p + 38 <= source.Length && source[p + 37] == '}'
                    && Guid.TryParseExact(source.AsSpan(p, 38), "B", out _))
                {
                    // Skip already-wrapped {guid {...}} inner braces.
                    bool alreadyWrapped = sb.Length >= 6
                        && sb.ToString(sb.Length - 6, 6).Equals("{guid ", StringComparison.OrdinalIgnoreCase);
                    if (!alreadyWrapped)
                    {
                        sb.Append("{guid ");
                        sb.Append(source, p, 38);
                        sb.Append('}');
                        offsets.Add((sb.Length, 7));
                        p += 38;
                        continue;
                    }
                }
                sb.Append(c);
                p++;
            }
            if (offsets.Count == 0)
            {
                return false;
            }
            rewritten = sb.ToString();
            return true;
        }

        private int ScanClauseExpressionEnd(int start, bool skipFirstKeyword = false, bool stopAtFrom = true, bool stopAtAs = true)
        {
            int p = start;
            int depth = 0;
            char quote = '\0';
            while (p < s.Length)
            {
                char c = s[p];
                if (quote != '\0')
                {
                    if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                    {
                        quote = '\0';
                    }
                    p++;
                    continue;
                }
                if (c == '#')
                {
                    // r-def-expr-sql/expr-literals-numeric-suffix-radix call 238 (&HFF# AS v, VarType(&HFF#)):
                    // skip a '#' span only when it is a well-bounded date literal (not a suffix after a word/digit
                    // and not crossing ',', ';', ')', or a SQL clause keyword before its closing '#').
                    if (TrySkipClosedDateLiteral(s, start, p, out int afterDate))
                    {
                        p = afterDate;
                        continue;
                    }
                    p++;
                    continue;
                }
                if (c is '\'' or '"' or '[' or '`')
                {
                    quote = c;
                    p++;
                    continue;
                }
                if (c == '(')
                {
                    depth++;
                    p++;
                    continue;
                }
                if (c == ')')
                {
                    if (depth == 0)
                    {
                        break;
                    }
                    depth--;
                    p++;
                    continue;
                }
                if (depth == 0)
                {
                    if (c is ';' or ',')
                    {
                        break;
                    }
                    if (char.IsLetter(c) && (p == start || (!IsWordPart(s[p - 1]) && s[p - 1] is not ('.' or '!'))))
                    {
                        int wEnd = p;
                        while (wEnd < s.Length && IsWordPart(s[wEnd]))
                        {
                            wEnd++;
                        }
                        ReadOnlySpan<char> word = s.AsSpan(p, wEnd - p);
                        if ((!skipFirstKeyword || p > start)
                            && ((stopAtFrom && word.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                                || word.Equals("WHERE", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("GROUP", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("HAVING", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("ORDER", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("UNION", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("INTO", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("WITH", StringComparison.OrdinalIgnoreCase)
                                || (stopAtAs && word.Equals("AS", StringComparison.OrdinalIgnoreCase))
                                || word.Equals("ASC", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("DESC", StringComparison.OrdinalIgnoreCase)
                                || word.Equals("PIVOT", StringComparison.OrdinalIgnoreCase)))
                        {
                            break;
                        }
                        p = wEnd;
                        continue;
                    }
                }
                p++;
            }
            return p;
        }

        /// <summary>
        /// The expression limits of R-SQL-1 SQL-B: parentheses nested 31 deep fail 3075 "Expression too complex" and 28
        /// open; an AND chain of 97 opens, 98 failed 3072 and 100 3360. Between the recorded points the limit is named.
        /// </summary>
        private int Depth(int start, int end)
        {
            int depth = 0, deepest = 0;
            for (int i = start; i < end; i++)
            {
                char c = s[i];
                if (c is '\'' or '"')
                {
                    i++;
                    while (i < end)
                    {
                        if (s[i] == c)
                        {
                            if (i + 1 < end && s[i + 1] == c)
                            {
                                i += 2;
                                continue;
                            }
                            break;
                        }
                        i++;
                    }
                    continue;
                }
                if (c is '[' or '`' or '#')
                {
                    char close = c == '[' ? ']' : c;
                    int closePos = s.IndexOf(close, i + 1, end - (i + 1));
                    if (closePos < 0)
                    {
                        break;
                    }
                    i = closePos;
                    continue;
                }
                depth += c == '(' ? 1 : c == ')' ? -1 : 0;
                deepest = Math.Max(deepest, depth);
            }
            return deepest;
        }

        private bool IsUnparenthesizedExistsSelect(int start)
        {
            int p = start;
            if (p + 6 > s.Length || !s.AsSpan(p, 6).Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            p += 6;
            if (p >= s.Length || !char.IsWhiteSpace(s[p]))
            {
                return false;
            }
            while (p < s.Length && char.IsWhiteSpace(s[p]))
            {
                p++;
            }
            return p + 6 <= s.Length
                && s.AsSpan(p, 6).Equals("SELECT", StringComparison.OrdinalIgnoreCase)
                && (p + 6 == s.Length || !IsWordPart(s[p + 6]));
        }

        private static void CollectSubquerySpans(SyntaxNode? node, List<(int Start, int End)> spans)
        {
            if (node is null)
            {
                return;
            }
            if (node.Subquery is not null && node.CloseOffset >= node.Offset)
            {
                CollectSubquerySpans(node.Left, spans);
                spans.Add((node.Offset, node.CloseOffset));
                return;
            }
            CollectSubquerySpans(node.Left, spans);
            CollectSubquerySpans(node.Right, spans);
            for (int i = 0; i < node.Items.Count; i++)
            {
                CollectSubquerySpans(node.Items[i], spans);
            }
        }

        private SqlFailure? Complexity(Fragment fragment)
        {
            // r-sql-13b/sub-nesting-depth calls 5..55: expression parenthesis depth is per-expression, not cumulative
            // across nested SELECT subqueries (32 and 49 nested subqueries open; 50 nested = 51 SELECTs fail 3360 in binder).
            List<(int Start, int End)>? subSpans = null;
            if (fragment.Syntax.Root is { } root)
            {
                var found = new List<(int Start, int End)>();
                CollectSubquerySpans(root, found);
                if (found.Count > 0)
                {
                    found.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                    subSpans = found;
                }
            }
            int depth = 0, deepest = 0, ands = 0, spanIdx = 0;
            for (int i = fragment.Start; i < fragment.End; i++)
            {
                if (subSpans is not null)
                {
                    while (spanIdx < subSpans.Count && subSpans[spanIdx].End < i)
                    {
                        spanIdx++;
                    }
                    if (spanIdx < subSpans.Count && i >= subSpans[spanIdx].Start && i <= subSpans[spanIdx].End)
                    {
                        i = subSpans[spanIdx].End;
                        continue;
                    }
                }
                char c = s[i];
                // II-11 / R-SQL-1 (BUG-CRB-023): skip string literals, bracket/backtick identifiers, and #date# literals
                // so characters like '(' in [Amount (USD)] or AND inside identifiers/literals do not corrupt complexity counts.
                if (c is '\'' or '"')
                {
                    i++;
                    while (i < fragment.End)
                    {
                        if (s[i] == c)
                        {
                            if (i + 1 < fragment.End && s[i + 1] == c)
                            {
                                i += 2;
                                continue;
                            }
                            break;
                        }
                        i++;
                    }
                    continue;
                }
                if (c is '[' or '`' or '#')
                {
                    char close = c == '[' ? ']' : c;
                    int closePos = s.IndexOf(close, i + 1, fragment.End - (i + 1));
                    if (closePos < 0)
                    {
                        break;
                    }
                    i = closePos;
                    continue;
                }
                switch (c)
                {
                    case '(':
                        deepest = Math.Max(deepest, ++depth);
                        break;
                    case ')':
                        depth--;
                        break;
                    case 'A' or 'a' when i + 3 <= fragment.End && s.AsSpan(i, 3).Equals("AND", StringComparison.OrdinalIgnoreCase)
                        && (i == 0 || !IsWordPart(s[i - 1])) && (i + 3 == s.Length || !IsWordPart(s[i + 3])):
                        ands++;
                        break;
                }
            }
            if (deepest >= 31)
            {
                return new SqlFailure(SqlPhase.Parse, 3075, SqlFailure.TruncateAceDescription($"Expression too complex{SqlFailure.QueryExpression}{fragment.Text(s)}'.")) { ExcerptExact = true };
            }
            if (deepest > 28)
            {
                return Open("NotModelled.ExpressionDepth", $"parentheses {deepest} deep: the limit lies between 28 and 31");
            }
            // r-sql-1/b-limit-and-nesting: 50 ANDs open (qualified.md follow-up: up to 97 conjuncts = 96 ANDs open),
            // 98..99 ANDs (calls 16, 26) fail 3072 "Expression too complex", and >= 100 ANDs (calls 36, 46, 56, 66)
            // fail 3360 "Query is too complex."; 97 ANDs (98 conjuncts) sits at the unrecorded single-count boundary.
            if (ands >= 100)
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3360, "Query is too complex.");
            }
            if (ands is 98 or 99)
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3072, "Expression too complex");
            }
            return ands == 97 ? Open("NotModelled.AndChain", "97 ANDs (98 conjuncts): boundary between 97 conjuncts opening and 98 ANDs failing 3072 is unrecorded") : null;
        }

        /// <summary>An expression followed by something its clause cannot continue with: ACE reads to the clause end and reports it.</summary>
        private SqlFailure MissingOperator(int start, bool trimLastChar = false, bool stopAtFrom = true, bool stopAtAs = true)
        {
            Skip();
            int stop = _p < s.Length ? ScanClauseExpressionEnd(_p, skipFirstKeyword: true, stopAtFrom: stopAtFrom, stopAtAs: stopAtAs) : _p;
            while (stop > start && IsSqlWhiteSpace(s[stop - 1]))
            {
                stop--;
            }
            if (stop <= _p && _p < s.Length)
            {
                stop = _p;
                while (stop < s.Length && !IsSqlWhiteSpace(s[stop]))
                {
                    stop++;
                }
            }
            bool trimmed = trimLastChar && stop == s.Length && stop > start + 1 && s[stop - 1] != ';';
            if (trimmed)
            {
                stop--;
            }
            return new SqlFailure(SqlPhase.Parse, 3075, $"Syntax error (missing operator){SqlFailure.QueryExpression}{s[start..stop]}'.") { ExcerptExact = trimmed };
        }

        public SqlFailure? LeadingParameters(SelectSyntax statement)
        {
            if (TakeWord("PARAMETERS") && Parameters(statement) is { } declarations)
            {
                return declarations;
            }
            if (IsWord("PARAMETERS"))
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3129, InvalidStatement);
            }
            return null;
        }

        /// <summary>
        /// A statement: <c>[PARAMETERS …;] arm {UNION [ALL] arm} [;]</c> (II-11 §2, §15). The last arm's ORDER BY is the
        /// union's; an ORDER BY on an earlier arm is not recorded. UNION is left-associative: each operator keeps its arm.
        /// </summary>
        public SqlFailure? Select(SelectSyntax statement, bool allowInto = false, bool allowWith = false)
        {
            if (LeadingParameters(statement) is { } declarations)
            {
                return declarations;
            }
            int parenSave = _p;
            if (TakeSymbol('(') && IsWord("TRANSFORM"))
            {
                _armDepth++;
                if (Crosstab(statement, out _, out _, out _, out _, parseParameters: false) is { } nestedXtabFailure)
                {
                    _armDepth--;
                    return nestedXtabFailure;
                }
                _armDepth--;
                if (!TakeSymbol(')'))
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
                }
                if (allowWith && TakeWord("WITH"))
                {
                    if (!TakeWord("OWNERACCESS") || !TakeWord("OPTION"))
                    {
                        return Open("NotModelled.SqlSyntax", $"WITH clause at {_p} (ACE's answer not recorded)");
                    }
                    statement.WithOwnerAccess = true;
                }
                if (TakeSymbol(';'))
                {
                    if (!AtEnd())
                    {
                        return SqlFailure.Ace(SqlPhase.Parse, 3142, SqlMessages.CharactersAfterEnd);
                    }
                    return null;
                }
                if (!AtEnd())
                {
                    return Open("NotModelled.SqlSyntax", $"text after the statement at {_p} (ACE's answer not recorded)");
                }
                return null;
            }
            _p = parenSave;
            if (IsWord("TRANSFORM"))
            {
                return Crosstab(statement, out _, out _, out _, out _, parseParameters: false);
            }
            if (QueryBody(statement, allowInto, allowWith) is { } bodyFailure)
            {
                return bodyFailure;
            }
            if (allowWith && TakeWord("WITH"))
            {
                if (!TakeWord("OWNERACCESS") || !TakeWord("OPTION"))
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3257, WithClauseSyntaxError);
                }
                statement.WithOwnerAccess = true;
            }
            if (TakeSymbol(';'))
            {
                if (!AtEnd())
                {
                    // r-def-expr-sql/sql-text-framing-forms (#93, #150, #163), r-fix-wire-ado/ado-execute-update-compound (#29),
                    // r-str-ado-act/ado-execute-results (#42): tokens after the terminating semicolon fail 3142.
                    return SqlFailure.Ace(SqlPhase.Parse, 3142, SqlMessages.CharactersAfterEnd);
                }
                return null;
            }
            if (!AtEnd())
            {
                return Open("NotModelled.SqlSyntax", $"text after the statement at {_p} (ACE's answer not recorded)");
            }
            return null;
        }

        public SqlFailure? Crosstab(SelectSyntax statement, out Fragment? transform, out string? transformAlias, out Fragment? pivot, out bool hasPivotIn, bool parseParameters = true)
        {
            transform = null;
            transformAlias = null;
            pivot = null;
            hasPivotIn = false;
            if (parseParameters && LeadingParameters(statement) is { } declarations)
            {
                return declarations;
            }
            if (!TakeWord("TRANSFORM"))
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3129, InvalidStatement);
            }
            if (Expression(statement, out transform) is { } transformFailure)
            {
                return transformFailure;
            }
            if (TakeWord("AS"))
            {
                transformAlias = Name(WordRole.ReservedAlias);
                if (transformAlias is null || BadName)
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                }
            }
            if (IsSymbol(',') || !IsWord("SELECT"))
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
            }
            if (ArmBody(statement, allowNoFrom: false, allowWith: false, out _, allowInto: false, allowPivot: true) is { } bodyFailure)
            {
                return bodyFailure;
            }
            if (statement.Top is not null)
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3318, TopNotAllowedInTransform);
            }
            if (statement.Having is not null || statement.GroupBy.Count == 0)
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
            }
            if (!TakeWord("PIVOT"))
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
            }
            if (ParsePivotClause(statement, out pivot, out List<PivotInItem>? pivotIn, out string? pivotClauseText) is { } pivotFailure)
            {
                return pivotFailure;
            }
            hasPivotIn = pivotIn is not null;
            statement.Crosstab = new CrosstabClause(transform!, transformAlias, pivot!, pivotIn, pivotClauseText);
            if (_armDepth > 0)
            {
                return null;
            }
            if (TakeWord("WITH"))
            {
                if (!TakeWord("OWNERACCESS") || !TakeWord("OPTION"))
                {
                    return Open("NotModelled.SqlSyntax", $"WITH clause at {_p} (ACE's answer not recorded)");
                }
                statement.WithOwnerAccess = true;
            }
            if (TakeSymbol(';'))
            {
                if (!AtEnd())
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3142, SqlMessages.CharactersAfterEnd);
                }
                return null;
            }
            if (!AtEnd())
            {
                return Open("NotModelled.SqlSyntax", $"text after the statement at {_p} (ACE's answer not recorded)");
            }
            return null;
        }

        private SqlFailure? ParsePivotClause(SelectSyntax statement, out Fragment? pivot, out List<PivotInItem>? pivotIn, out string? pivotClauseText)
        {
            pivot = null;
            pivotIn = null;
            pivotClauseText = null;
            Skip();
            int pivotStart = _p;
            int inOffset = FindPivotInKeyword(pivotStart);
            if (inOffset < 0)
            {
                if (Expression(statement, out pivot) is { } pivotFailure)
                {
                    return pivotFailure;
                }
                if (IsSymbol(','))
                {
                    int commaStop = ScanPivotTailEnd(pivotStart);
                    return new SqlFailure(SqlPhase.Parse, 3075, $"Syntax error (comma){SqlFailure.QueryExpression}{s[pivotStart..commaStop]}'.") { ExcerptExact = false };
                }
                if (!AtEnd() && !IsSymbol(';') && !(_armDepth > 0 && IsSymbol(')')) && !IsWord("WITH"))
                {
                    // r-def-expr-sql/crosstab-syntax-errors calls 49, 154, 175: quote runs to statement end (including commas after UNION).
                    int tailStop = ScanPivotTailEnd(pivotStart);
                    return new SqlFailure(SqlPhase.Parse, 3075, $"Syntax error (missing operator){SqlFailure.QueryExpression}{s[pivotStart..tailStop]}'.") { ExcerptExact = false };
                }
                return null;
            }
            string pivotSlice = s[..inOffset];
            ExpressionSyntax pivotSyntax = ExpressionSyntax.ParseFragment(pivotSlice, pivotStart, ParseSubquery, out int pivotEnd);
            // II-11 / R-SQL-1 (BUG-CRB-023): dispose pivotSyntax on every early exit before ownership transfers to statement.Fragments.
            bool pivotAdopted = false;
            try
            {
                if (pivotSyntax.Failure is { } pf)
                {
                    if (!pf.IsNotModelled && Depth(pivotStart, inOffset) >= 31)
                    {
                        return new SqlFailure(SqlPhase.Parse, 3075, $"Expression too complex{SqlFailure.QueryExpression}{s[pivotStart..inOffset].TrimEnd()}'.") { ExcerptExact = false };
                    }
                    return SqlFailure.Of(pf, SqlPhase.Parse, s, pivotStart, inOffset);
                }
                int trimmedEnd = inOffset;
                while (trimmedEnd > pivotStart && char.IsWhiteSpace(s[trimmedEnd - 1]))
                {
                    trimmedEnd--;
                }
                if (pivotEnd < trimmedEnd)
                {
                    _p = pivotEnd;
                    Skip();
                    if (IsSymbol(','))
                    {
                        int commaStop = ScanPivotTailEnd(pivotStart);
                        return new SqlFailure(SqlPhase.Parse, 3075, $"Syntax error (comma){SqlFailure.QueryExpression}{s[pivotStart..commaStop]}'.") { ExcerptExact = false };
                    }
                    return MissingOperator(pivotStart);
                }
                pivot = new Fragment(pivotSyntax, pivotStart, pivotEnd);
                statement.Fragments.Add(pivot);
                pivotAdopted = true;
            }
            finally
            {
                if (!pivotAdopted)
                {
                    pivotSyntax.Dispose();
                }
            }
            if (Complexity(pivot) is { } complexFailure)
            {
                return complexFailure;
            }
            _p = inOffset;
            TakeWord("IN");
            if (!TakeSymbol('('))
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
            }
            Skip();
            if (TakeSymbol(')'))
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
            }
            if (ParsePivotInItems(pivotStart, out pivotIn) is { } itemsFailure)
            {
                return itemsFailure;
            }
            pivotClauseText = s[pivotStart.._p].Trim();
            if (IsWord("IN"))
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
            }
            if (!AtEnd() && !IsSymbol(';') && !(_armDepth > 0 && IsSymbol(')')) && !IsWord("WITH"))
            {
                return MissingOperator(pivotStart);
            }
            return null;
        }

        private int FindPivotInKeyword(int start)
        {
            int p = start;
            int depth = 0;
            char quote = '\0';
            while (p < s.Length)
            {
                char c = s[p];
                if (quote != '\0')
                {
                    if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                    {
                        quote = '\0';
                    }
                    p++;
                    continue;
                }
                if (c is '\'' or '"' or '[' or '`' or '#')
                {
                    quote = c;
                    p++;
                    continue;
                }
                if (c == '(')
                {
                    depth++;
                    p++;
                    continue;
                }
                if (c == ')')
                {
                    if (depth == 0)
                    {
                        break;
                    }
                    depth--;
                    p++;
                    continue;
                }
                if (depth == 0)
                {
                    if (c == ';')
                    {
                        break;
                    }
                    if (char.IsLetter(c) && (p == start || (!IsWordPart(s[p - 1]) && s[p - 1] is not ('.' or '!'))))
                    {
                        int wEnd = p;
                        while (wEnd < s.Length && IsWordPart(s[wEnd]))
                        {
                            wEnd++;
                        }
                        ReadOnlySpan<char> word = s.AsSpan(p, wEnd - p);
                        if (word.Equals("IN", StringComparison.OrdinalIgnoreCase))
                        {
                            return p;
                        }
                        if (word.Equals("WITH", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                        p = wEnd;
                        continue;
                    }
                }
                p++;
            }
            return -1;
        }

        private int ScanPivotTailEnd(int start)
        {
            int p = start;
            char quote = '\0';
            int depth = 0;
            while (p < s.Length)
            {
                char c = s[p];
                if (quote != '\0')
                {
                    if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                    {
                        quote = '\0';
                    }
                    p++;
                    continue;
                }
                if (c is '\'' or '"' or '[' or '`' or '#')
                {
                    quote = c;
                    p++;
                    continue;
                }
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    if (depth == 0 && _armDepth > 0)
                    {
                        break;
                    }
                    depth = Math.Max(0, depth - 1);
                }
                else if (depth == 0 && c == ';')
                {
                    break;
                }
                p++;
            }
            while (p > start && char.IsWhiteSpace(s[p - 1]))
            {
                p--;
            }
            return p;
        }

        private SqlFailure? ParsePivotInItems(int pivotStart, out List<PivotInItem>? items)
        {
            items = [];
            while (true)
            {
                Skip();
                int itemStart = _p;
                char quote = '\0';
                while (_p < s.Length)
                {
                    char c = s[_p];
                    if (quote != '\0')
                    {
                        if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                        {
                            quote = '\0';
                        }
                        _p++;
                        continue;
                    }
                    if (c is '\'' or '"' or '[' or '`' or '#')
                    {
                        quote = c;
                        _p++;
                        continue;
                    }
                    if (c == '(')
                    {
                        // r-sql-13b/pivot-in-list-forms #35: nested calls like IN (UCase('a'), 'b') fail 3075 Missing ), ], or Item.
                        _p++;
                        char innerQuote = '\0';
                        while (_p < s.Length)
                        {
                            char ic = s[_p++];
                            if (innerQuote != '\0')
                            {
                                if ((innerQuote == '[' && ic == ']') || (innerQuote != '[' && ic == innerQuote))
                                {
                                    innerQuote = '\0';
                                }
                            }
                            else if (ic is '\'' or '"' or '[' or '`' or '#')
                            {
                                innerQuote = ic;
                            }
                            else if (ic == ')')
                            {
                                break;
                            }
                        }
                        return new SqlFailure(SqlPhase.Parse, 3075, $"{StripInExpression(ExpressionMessages.MissingParenthesis)}{SqlFailure.QueryExpression}{s[pivotStart.._p].TrimEnd()}'.") { ExcerptExact = true };
                    }
                    if (c is ',' or ')')
                    {
                        break;
                    }
                    _p++;
                }
                if (_p >= s.Length)
                {
                    return new SqlFailure(SqlPhase.Parse, 3075, $"{StripInExpression(ExpressionMessages.MissingParenthesis)}{SqlFailure.QueryExpression}{s[pivotStart..].TrimEnd()}'.") { ExcerptExact = false };
                }
                int itemEnd = _p;
                string raw = s[itemStart..itemEnd].Trim();
                if (raw.Length == 0)
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
                }
                bool isQuoted = raw.Length >= 2 && ((raw[0] == '\'' && raw[^1] == '\'') || (raw[0] == '"' && raw[^1] == '"'));
                bool looksSelect = raw.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                    && (raw.Length == 6 || char.IsWhiteSpace(raw[6]));
                if (looksSelect)
                {
                    // r-sql-13b/pivot-in-list-forms call 85: PIVOT p IN (SELECT p FROM PV) treats the text as a literal heading.
                    items.Add(new PivotInItem(raw, isQuoted, itemStart));
                }
                else
                {
                    using ExpressionSyntax parsed = ExpressionSyntax.ParseFragment(raw, 0, ParseSubquery, out int consumed);
                    if (parsed.Failure is { } itemFailure)
                    {
                        int stop = FindCloseParenAfter(_p);
                        return new SqlFailure(SqlPhase.Parse, 3075, $"{StripInExpression(itemFailure.Message)}{SqlFailure.QueryExpression}{s[pivotStart..stop].TrimEnd()}'.") { ExcerptExact = false };
                    }
                    int rawLen = raw.Length;
                    while (consumed < rawLen && char.IsWhiteSpace(raw[consumed]))
                    {
                        consumed++;
                    }
                    if (consumed < rawLen)
                    {
                        // r-sql-13b/pivot-in-list-forms #185: PIVOT p IN ('a' 'b') fails 3075 "Syntax error (missing operator) in query expression 'p IN ('a' 'b')'."
                        int stop = FindCloseParenAfter(_p);
                        return new SqlFailure(SqlPhase.Parse, 3075, $"{StripInExpression(ExpressionMessages.MissingOperator)}{SqlFailure.QueryExpression}{s[pivotStart..stop].TrimEnd()}'.") { ExcerptExact = true };
                    }
                    SyntaxNode? root = parsed.Root;
                    if (root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } unescaped })
                    {
                        items.Add(new PivotInItem(raw, IsQuoted: true, itemStart, PivotInItemKind.TextLiteral, UnescapedText: unescaped));
                    }
                    else if (root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Date } && root.Value.Vt == (ushort)CalcDb.Foundation.VarType.Date)
                    {
                        items.Add(new PivotInItem(raw, IsQuoted: false, itemStart, PivotInItemKind.DateLiteral, DateValue: root.Value.Double));
                    }
                    else if (root is { Kind: SyntaxKind.Literal }
                        || root is { Kind: SyntaxKind.Unary, Operation: CalcDb.Values.Scalar.ScalarOperation.Negate, Left: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } }
                        || root is { Kind: SyntaxKind.Name }
                        || (isQuoted && root is { Kind: SyntaxKind.Binary, Operation: CalcDb.Values.Scalar.ScalarOperation.Concatenate, Left: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text }, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text } }))
                    {
                        // r-sql-13b/pivot-in-list-forms calls 5, 25 ('a' & ''), 45, 55, 75 ([p1]), 115 (-5), 155 (True/False), 165 (-1),
                        // r-sql-13b/pivot-parameter-positions pp0 (pa).
                        items.Add(new PivotInItem(raw, isQuoted, itemStart));
                    }
                    else
                    {
                        return Open("NotModelled.PivotInExpression", $"non-literal expression '{raw}' in PIVOT ... IN (...) (not recorded in r-sql-13b/pivot-in-list-forms)");
                    }
                }
                if (TakeSymbol(','))
                {
                    continue;
                }
                if (TakeSymbol(')'))
                {
                    return null;
                }
                return SqlFailure.Ace(SqlPhase.Parse, 3143, TransformSyntaxError);
            }
        }

        private static string StripInExpression(string message)
        {
            const string Suffix = " in expression.";
            return message.EndsWith(Suffix, StringComparison.Ordinal) ? message[..^Suffix.Length] : message;
        }

        private int FindCloseParenAfter(int p)
        {
            char quote = '\0';
            while (p < s.Length)
            {
                char c = s[p++];
                if (quote != '\0')
                {
                    if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                    {
                        quote = '\0';
                    }
                }
                else if (c is '\'' or '"' or '[' or '`' or '#')
                {
                    quote = c;
                }
                else if (c == ')')
                {
                    return p;
                }
            }
            return s.Length;
        }

        private SqlFailure? QueryBody(SelectSyntax statement, bool allowInto = false, bool allowWith = false)
        {
            if (Arm(statement, allowInto, allowWith) is { } first)
            {
                return first;
            }
            SelectSyntax last = statement;
            while (TakeWord("UNION"))
            {
                bool all = TakeWord("ALL");
                if (IsWord("DISTINCT") || IsWord("CORRESPONDING"))
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3129, InvalidStatement);
                }
                if (AtEnd() || IsSymbol(';') || (_armDepth > 0 && IsSymbol(')')))
                {
                    // r-sql-13b/union-syntax-forms calls 105, 115: trailing UNION without a following arm fails 3450.
                    return SqlFailure.Ace(SqlPhase.Parse, 3450, "Syntax error in query. Incomplete query clause.");
                }
                var arm = new SelectSyntax(s);
                statement.Unions.Add(new UnionArm(all, arm));
                if (Arm(arm, allowInto: false, allowWith) is { } armFailure)
                {
                    return armFailure;
                }
                last = arm;
            }
            if (statement.IsUnion)
            {
                if (statement.Unions.Any(u => u.All)
                    && (statement.OrderBy.Count > 0 || statement.Unions.Take(statement.Unions.Count - 1).Any(u => u.Select.OrderBy.Count > 0)))
                {
                    // r-sql-13b/union-order-by-forms call 85 records pre-UNION ORDER BY on pure distinct UNION only.
                    return Open("NotModelled.ArmOrderBy", "an ORDER BY on an arm of a UNION ALL chain (ACE's answer not recorded)");
                }
                statement.UnionOrderBy.AddRange(last.OrderBy);
                last.OrderBy.Clear();
            }
            return null;
        }

        /// <summary>
        /// <c>PARAMETERS name type [(n)], …;</c> (qualified.md R-SQL-3 SQL-META parameters; r-sql-13b/params-declaration-syntax):
        /// a missing ';', a missing type, an empty list, a trailing comma, <c>[p]] 2]</c> and the refused type names fail
        /// 3139. A name may be bracketed, dotted (<c>CX.x</c>) or a keyword (<c>[Date]</c>). A length is read for Text only.
        /// </summary>
        private SqlFailure? Parameters(SelectSyntax statement)
        {
            SqlFailure clause = SqlFailure.Ace(SqlPhase.Parse, 3139, ParameterClauseError);
            do
            {
                string? name = ParameterName();
                if (name is null || BadName)
                {
                    return clause;
                }
                string? typeWord = PeekWord();
                if (typeWord is null)
                {
                    return clause;
                }
                _p += typeWord.Length;
                if (!ParameterTypes.TryGetValue(typeWord, out int type))
                {
                    return Open("NotModelled.ParameterType", $"PARAMETERS type '{typeWord}' (not among the recorded names)");
                }
                if (type == 0)
                {
                    return clause;
                }
                int? textSize = null;
                if (TakeSymbol('('))
                {
                    Skip();
                    int digits = _p;
                    while (_p < s.Length && char.IsAsciiDigit(s[_p]))
                    {
                        _p++;
                    }
                    int digitsEnd = _p;
                    bool allowsLength = (type == 10 && !typeWord.Equals("Value", StringComparison.OrdinalIgnoreCase)) || type == 9;
                    if (!allowsLength || digitsEnd == digits || !TakeSymbol(')'))
                    {
                        return Open("NotModelled.ParameterLength", $"a length on a {typeWord} parameter (only Text/Char/VarChar/Binary ( n ) is recorded)");
                    }
                    if (!int.TryParse(s.AsSpan(digits, digitsEnd - digits), System.Globalization.CultureInfo.InvariantCulture, out int parsedSize))
                    {
                        return Open("NotModelled.ParameterLength", $"parameter length '{s[digits..digitsEnd]}' overflows Int32");
                    }
                    textSize = parsedSize;
                }
                statement.Parameters.Add(new ParameterDeclaration(name, type, typeWord.ToUpperInvariant() switch { "VALUE" => 0, "BIGINT" => 16, "DATETIME2" => 26, _ => type }, textSize));
            }
            while (TakeSymbol(','));
            return TakeSymbol(';') ? null : clause;
        }

        /// <summary>
        /// A parameter's name as written, brackets kept (r-sql-13b/params-declaration-syntax: <c>[p 1]</c> is named "[p 1]";
        /// evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb 8117ccb851.a1 calls 18, 20:
        /// <c>Forms![Sales Dialog]!StartDate</c> and <c>[__Subform1].Form!OrderID</c> preserve per-segment brackets across '.' and '!').
        /// </summary>
        private string? ParameterName()
        {
            Skip();
            int start = _p;
            if (Name(WordRole.None) is null)
            {
                return null;
            }
            while (_p < s.Length && s[_p] is '.' or '!')
            {
                _p++;
                if (_p >= s.Length || char.IsWhiteSpace(s[_p]))
                {
                    return null;
                }
                if (Name(WordRole.None) is null)
                {
                    return null;
                }
            }
            return s[start.._p];
        }

        /// <summary>One SELECT arm, bare or in parentheses (r-sql-13b/union-syntax-forms: <c>(SELECT a FROM JA) UNION (SELECT b FROM JB)</c>; r-def-expr-sql/sql-text-framing-forms call 287: <c>((SELECT 1 AS v FROM One))</c>).</summary>
        private SqlFailure? Arm(SelectSyntax statement, bool allowInto = false, bool allowWith = false)
        {
            Skip();
            int save = _p;
            statement.ArmStart = save;
            int parens = 0;
            while (TakeSymbol('('))
            {
                parens++;
            }
            if (parens > 0 && IsWord("SELECT"))
            {
                statement.ParenthesizedArm = true;
                _armDepth += parens;
                SqlFailure? inner = ArmBody(statement, allowNoFrom: false, allowWith, out _, allowInto, allowPivot: false, allowTableArm: false);
                _armDepth -= parens;
                if (inner is not null)
                {
                    return inner;
                }
                for (int i = 0; i < parens; i++)
                {
                    if (!TakeSymbol(')'))
                    {
                        return Open("NotModelled.SqlSyntax", $"an unclosed parenthesized SELECT at {_p} (ACE's answer not recorded)");
                    }
                }
                statement.ArmEnd = _p;
                return null;
            }
            _p = save;
            SqlFailure? result = ArmBody(statement, allowNoFrom: false, allowWith, out _, allowInto, allowPivot: false, allowTableArm: true);
            statement.ArmEnd = _p;
            return result;
        }

        public SqlFailure? InsertSelectBody(SelectSyntax statement, out bool hasFrom)
        {
            SqlFailure? f = ArmBody(statement, allowNoFrom: true, allowWith: true, out hasFrom, allowInto: false, allowPivot: false);
            if (f is not null)
            {
                return f;
            }
            if (IsWord("UNION"))
            {
                // r-def-expr-sql/sql-insert-values-forms: INSERT INTO U ... SELECT ... UNION SELECT ... fails 3131.
                return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
            }
            return null;
        }

        private SqlFailure? ArmBody(SelectSyntax statement) => ArmBody(statement, allowNoFrom: false, allowWith: false, out _, allowInto: false, allowPivot: false);

        private SqlFailure? ArmBody(SelectSyntax statement, bool allowNoFrom, bool allowWith, out bool hasFrom, bool allowInto = false, bool allowPivot = false, bool allowTableArm = false)
        {
            hasFrom = false;
            int tableOffset = _p;
            if (allowTableArm && TakeWord("TABLE"))
            {
                // r-sql-13b/union-syntax-forms calls 85, 95 (SELECT d, e FROM JD UNION TABLE JD; TABLE JD UNION ALL TABLE JD)
                // and r-def-expr-sql/sql-nonstandard-clauses-select call 98 (TABLE Dm): TABLE <name> expands to SELECT * FROM <name>.
                string? tableName = Name(WordRole.Clause);
                if (tableName is null || BadName)
                {
                    return Open("NotModelled.Statement", "malformed TABLE <name> syntax (not recorded)");
                }
                statement.IsTableArm = true;
                statement.Items.Add(new SelectItem(null, true, null, null, tableOffset));
                statement.From.Add(new NamedSource(tableName, null, tableOffset));
                hasFrom = true;
                if (!AtEnd() && !IsSymbol(';') && !IsWord("UNION") && !(allowWith && IsWord("WITH")) && !(_armDepth > 0 && IsSymbol(')')))
                {
                    return Open("NotModelled.SqlSyntax", $"text after TABLE {tableName} at {_p} (ACE's answer not recorded)");
                }
                return null;
            }
            if (!TakeWord("SELECT"))
            {
                string? word = PeekWord();
                if (word is not null && word.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
                    && _p + 6 < s.Length && IsNonAsciiWhiteSpace(s[_p + 6]))
                {
                    // r-def-expr-sql/sql-text-framing-forms calls 112, 126, 133 (SELECT\u00A01, SELECT\u30001, SELECT\u2003 1):
                    // non-ASCII whitespace is not a token separator in ACE SQL -> 3129 InvalidStatement.
                    return SqlFailure.Ace(SqlPhase.Parse, 3129, InvalidStatement);
                }
                return Open("NotModelled.Statement", $"a statement starting {word ?? "with punctuation"}: only SELECT is parsed in W-06/parser-binder-scan");
            }
            if (TakeWord("DISTINCTROW"))
            {
                statement.Predicate = SelectPredicate.DistinctRow;
            }
            else if (TakeWord("DISTINCT"))
            {
                statement.Predicate = SelectPredicate.Distinct;
            }
            else
            {
                TakeWord("ALL");
            }
            if (TakeWord("TOP"))
            {
                if (Top(statement) is { } topFailure)
                {
                    return topFailure;
                }
            }
            do
            {
                if (Item(statement, allowWith, allowInto, allowForeignParameterMarkers: true) is { } itemFailure)
                {
                    return itemFailure;
                }
            }
            while (TakeSymbol(','));
            if (allowInto && TakeWord("INTO"))
            {
                string? target = Name(WordRole.Clause);
                if (target is null || BadName)
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                }
                if (TakeWord("IN"))
                {
                    return Open("NotModelled.ExternalDatabase", "SELECT INTO ... IN 'file' (external target not recorded)");
                }
                statement.IntoTarget = target;
            }
            if (!TakeWord("FROM"))
            {
                if (allowNoFrom && (AtEnd() || IsSymbol(';') || (allowWith && IsWord("WITH"))))
                {
                    return null;
                }
                if (_armDepth == 0 && IsSymbol(';'))
                {
                    int saved = _p;
                    TakeSymbol(';');
                    if (!AtEnd())
                    {
                        // r-fix-wire-ado/ado-execute-update-compound (#29), r-str-ado-act/ado-execute-results (#42):
                        // "SELECT 1 AS A; SELECT 2 AS B" -> 3142.
                        return SqlFailure.Ace(SqlPhase.Parse, 3142, SqlMessages.CharactersAfterEnd);
                    }
                    _p = saved;
                }
                // r-q52-ddl-make-domain/domain-all-scalar-dao-* (SELECT DCount(...), DSum(...), DLookup(...)),
                // r-def-expr-sql/sql-text-framing-forms (SELECT 1, SELECT 1 AS v, SELECT 1 AS v;):
                // plain FROM-less SELECT with no *, DISTINCT/DISTINCTROW, or TOP produces 1 row.
                bool plainNoFrom = statement.Predicate == SelectPredicate.All
                    && statement.Top is null
                    && statement.IntoTarget is null
                    && !statement.Items.Any(static i => i.Star);
                if (plainNoFrom && (AtEnd() || (_armDepth == 0 && IsSymbol(';')) || (_armDepth > 0 && IsSymbol(')'))))
                {
                    return null;
                }
                if (AtEnd() || (_armDepth == 0 && IsSymbol(';')) || (_armDepth > 0 && IsSymbol(')')))
                {
                    if (statement.Predicate == SelectPredicate.All && statement.Top is null && statement.IntoTarget is null
                        && statement.Items is [{ Star: true, StarSource: null }])
                    {
                        // r-def-expr-sql/sql-text-framing-forms call 224: "SELECT *" -> 3066.
                        return SqlFailure.Ace(SqlPhase.Parse, 3066, "Query must have at least one destination field.");
                    }
                    return Open("NotModelled.NoFrom", "a SELECT without FROM");
                }
                return MissingOperator(statement.Items[^1].Offset);
            }
            hasFrom = true;
            do
            {
                if (Source(statement, out SourceSyntax? source) is { } sourceFailure)
                {
                    return sourceFailure;
                }
                statement.From.Add(source!);
            }
            while (TakeSymbol(','));
            if (IsSymbol('.'))
            {
                // r-sql-13b/sub-derived-table-forms #147: Jet bracketed derived table [SELECT ...]. AS d is not modelled.
                return Open("NotModelled.SqlSyntax", "Jet bracketed derived table '[SELECT ...].' in FROM");
            }
            if (!AtEnd() && !IsSymbol(';') && !IsWord("WHERE") && !IsWord("GROUP") && !IsWord("HAVING") && !IsWord("ORDER")
                && !IsWord("UNION") && !(allowWith && IsWord("WITH")) && !(allowPivot && IsWord("PIVOT")) && !(_armDepth > 0 && IsSymbol(')')))
            {
                // r-sql-13b/union-syntax-forms (INTERSECT/EXCEPT/MINUS SELECT), r-sql-13b/join-keyword-forms #5..#45
                // (FULL OUTER JOIN, FULL JOIN, CROSS JOIN, NATURAL JOIN, bare JOIN): unexpected token after FROM is 3131.
                return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
            }
            if (TakeWord("WHERE"))
            {
                string[] whereFollowers = allowPivot ? ["GROUP", "HAVING", "ORDER", "PIVOT"] : allowWith ? ["GROUP", "HAVING", "ORDER", "WITH"] : ["GROUP", "HAVING", "ORDER"];
                if (AtEnd() || IsSymbol(';') || (_armDepth > 0 && IsSymbol(')')) || whereFollowers.Any(IsWord))
                {
                    // r-def-expr-sql/sql-text-framing-forms call 147: "SELECT 1 AS v FROM ONE WHERE" -> 3145.
                    return SqlFailure.Ace(SqlPhase.Parse, 3145, "Syntax error in WHERE clause.");
                }
                if (Clause(statement, out Fragment? where, allowForeignParameterMarkers: true, whereFollowers) is { } f)
                {
                    return f;
                }
                statement.Where = where;
            }
            if (TakeWord("GROUP"))
            {
                if (!TakeWord("BY"))
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3132, "Syntax error in GROUP BY clause.");
                }
                string[] groupFollowers = allowPivot
                    ? ["HAVING", "ORDER", "PIVOT"]
                    : allowWith
                        ? ["HAVING", "ORDER", "WITH", "PIVOT"]
                        : ["HAVING", "ORDER", "PIVOT"];
                if (AtEnd() || IsSymbol(';') || (_armDepth > 0 && IsSymbol(')')) || groupFollowers.Any(IsWord))
                {
                    // r-def-expr-sql/sql-text-framing-forms call 364: "SELECT 1 AS v FROM One GROUP BY" -> 3132.
                    return SqlFailure.Ace(SqlPhase.Parse, 3132, "Syntax error in GROUP BY clause.");
                }
                do
                {
                    if (Clause(statement, out Fragment? key, allowForeignParameterMarkers: true, groupFollowers) is { } f)
                    {
                        return f;
                    }
                    statement.GroupBy.Add(key!);
                }
                while (TakeSymbol(','));
            }
            if (TakeWord("HAVING"))
            {
                string[] havingFollowers = allowPivot ? ["ORDER", "PIVOT"] : allowWith ? ["ORDER", "WITH"] : ["ORDER"];
                if (Clause(statement, out Fragment? having, allowForeignParameterMarkers: true, havingFollowers) is { } f)
                {
                    return f;
                }
                statement.Having = having;
            }
            int beforeOrderBy = _p;
            if (TakeWord("ORDER"))
            {
                statement.OrderByStart = beforeOrderBy;
                if (!TakeWord("BY"))
                {
                    return Open("NotModelled.SqlSyntax", "ORDER without BY (ACE's answer not recorded)");
                }
                string[] orderFollowers = allowPivot ? ["ASC", "DESC", "PIVOT"] : allowWith ? ["ASC", "DESC", "WITH"] : ["ASC", "DESC"];
                if (AtEnd() || IsSymbol(';') || (_armDepth > 0 && IsSymbol(')')) || orderFollowers.Any(IsWord))
                {
                    // r-def-expr-sql/sql-text-framing-forms call 357: "SELECT 1 AS v FROM One ORDER BY" -> 3138.
                    return SqlFailure.Ace(SqlPhase.Parse, 3138, "Syntax error in ORDER BY clause.");
                }
                do
                {
                    if (Clause(statement, out Fragment? key, allowForeignParameterMarkers: true, orderFollowers) is { } f)
                    {
                        return f;
                    }
                    if (FindSubquery(key!.Syntax.Root!) is { } orderSub)
                    {
                        // r-sql-13b/order-expression-forms #643, sub-correlated-select-list #695:
                        // a subquery in ORDER BY fails 3075 with quote ending before the closing ')'.
                        int stop = orderSub.CloseOffset > key.Start && orderSub.CloseOffset <= s.Length ? orderSub.CloseOffset : key.End;
                        string quote = s[key.Start..Math.Max(key.Start, stop)].TrimEnd();
                        return new SqlFailure(SqlPhase.Parse, 3075, $"Syntax error{SqlFailure.QueryExpression}{quote}'.") { ExcerptExact = false };
                    }
                    bool descending = TakeWord("DESC");
                    if (!descending)
                    {
                        TakeWord("ASC");
                    }
                    if (IsWord("ASC") || IsWord("DESC"))
                    {
                        // r-sql-13b/order-expression-forms #155: ORDER BY id ASC DESC -> 3138.
                        return SqlFailure.Ace(SqlPhase.Parse, 3138, "Syntax error in ORDER BY clause.");
                    }
                    statement.OrderBy.Add(new OrderItem(key!, descending));
                }
                while (TakeSymbol(','));
            }
            if (!AtEnd() && !IsSymbol(';') && !IsWord("UNION") && !(allowWith && IsWord("WITH")) && !(allowPivot && IsWord("PIVOT")) && !(_armDepth > 0 && IsSymbol(')')))
            {
                if (!allowPivot && IsWord("PIVOT"))
                {
                    // r-def-expr-sql/crosstab-syntax-errors call 21: SELECT G FROM Dm GROUP BY G PIVOT S -> 3131.
                    return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
                }
                return Open("NotModelled.SqlSyntax", $"text after the statement at {_p} (ACE's answer not recorded)");
            }
            return null;
        }

        /// <summary>
        /// TOP n [PERCENT] (qualified.md R-SQL-3 SQL-TOP; r-sql-13b/top-expression-forms, top-parameter-forms):
        /// <c>+2</c>, <c>&amp;H2</c>, <c>2E0</c>, <c>1E1</c>, <c>2.0</c>, <c>2.5</c> (returns 2) and 2147483647 are accepted;
        /// 0, -1, <c>-0</c>, <c>0 PERCENT</c>, &gt;100 PERCENT, &gt;2147483647, parenthesized values, expressions,
        /// strings, identifiers, keywords, and parameters fail 3141.
        /// </summary>
        private SqlFailure? Top(SelectSyntax statement)
        {
            Skip();
            int start = _p;
            double value;
            string text;
            if (_p + 1 < s.Length && s[_p] == '&')
            {
                if (s[_p + 1] is 'H' or 'h')
                {
                    _p += 2;
                    int hexStart = _p;
                    while (_p < s.Length && Uri.IsHexDigit(s[_p]))
                    {
                        _p++;
                    }
                    text = s[start.._p];
                    if (_p == hexStart || !(_p >= s.Length || char.IsWhiteSpace(s[_p])))
                    {
                        return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                    }
                    if (!ulong.TryParse(s.AsSpan(hexStart, _p - hexStart), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong hexVal))
                    {
                        return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                    }
                    if (hexVal == 0 || hexVal > int.MaxValue)
                    {
                        return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                    }
                    if (hexVal >= 0x8000)
                    {
                        // &H8000..&HFFFF sign-extension in TOP is unprobed (only &H2 is recorded in r-sql-13b/top-expression-forms).
                        return Open("NotModelled.TopArgument", $"TOP {text}: hex literal >= &H8000 is not decided by the records");
                    }
                    value = hexVal;
                }
                else
                {
                    return Open("NotModelled.TopArgument", $"TOP {s[start..Math.Min(s.Length, start + 4)]}…: non-hex & literal is not decided by the records");
                }
            }
            else
            {
                while (_p < s.Length && (char.IsAsciiDigit(s[_p]) || s[_p] is '.' or '+' or '-' or 'e' or 'E'))
                {
                    if (s[_p] is '+' or '-' && _p > start && s[_p - 1] is not ('e' or 'E'))
                    {
                        break;
                    }
                    _p++;
                }
                text = s[start.._p];
                string digits = text.TrimStart('+', '-');
                if (digits.Length == 0 || !char.IsAsciiDigit(digits[0]) || !(_p >= s.Length || char.IsWhiteSpace(s[_p]))
                    || !double.TryParse(digits, System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowExponent, System.Globalization.CultureInfo.InvariantCulture, out value))
                {
                    // r-sql-13b/top-expression-forms calls 5..35, 115..165 and top-parameter-forms calls 5..101:
                    // parenthesized values, arithmetic/calls, strings, subqueries, identifiers, keywords, and parameters fail 3141.
                    return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                }
            }
            bool percent = TakeWord("PERCENT");
            if (value <= 0 || text.StartsWith('-') || (percent && value > 100) || value > int.MaxValue)
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
            }
            if (IsWord("WITH"))
            {
                // r-def-expr-sql/sql-select-modifier-order call 140: SELECT TOP 1 WITH TIES G FROM Dm ORDER BY G -> 3141.
                return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
            }
            statement.Top = new TopClause(value, percent, text);
            return null;
        }

        private string? ReadAliasName(WordRole disallowed, bool allowQuoted, out SqlFailure? aliasFailure)
        {
            aliasFailure = null;
            Skip();
            if (_p < s.Length && s[_p] is '[' or '`')
            {
                char closing = s[_p] == '[' ? ']' : '`';
                int close = s.IndexOf(closing, _p + 1);
                if (close < 0)
                {
                    return null;
                }
                string inner = s[(_p + 1)..close];
                _p = close + 1;
                if (closing == ']' && _p < s.Length && s[_p] == ']')
                {
                    BadName = true;
                }
                if (closing == ']' && allowQuoted)
                {
                    if (inner.Length == 0)
                    {
                        // r-def-expr-sql/sql-foreign-identifier-quoting call 266: SELECT ID AS [] FROM Dm -> 3068.
                        aliasFailure = SqlFailure.Ace(SqlPhase.Parse, 3068, "Not a valid alias name.");
                        return null;
                    }
                    if (inner.Trim(' ').Length == 0)
                    {
                        // r-def-expr-sql/sql-foreign-identifier-quoting call 273: SELECT ID AS [ ] FROM Dm -> 3126.
                        aliasFailure = SqlFailure.Ace(SqlPhase.Parse, 3126, $"Invalid bracketing of name '{inner}'.");
                        return null;
                    }
                }
                return inner;
            }
            if (allowQuoted && _p < s.Length && s[_p] is '\'' or '"')
            {
                // r-def-expr-sql/sql-foreign-identifier-quoting calls 224, 231: SELECT ID AS 'x' / AS "x" keep quotes in Field.Name.
                char q = s[_p];
                int close = s.IndexOf(q, _p + 1);
                if (close < 0)
                {
                    return null;
                }
                if (close == _p + 1 || (close + 1 < s.Length && s[close + 1] == q))
                {
                    // Empty ('' / "") or escaped ('a''b') quoted aliases have no retained ACE record.
                    aliasFailure = Open("NotModelled.AliasName", $"quoted alias at {_p}: empty or escaped quoted alias is not recorded");
                    return null;
                }
                string quoted = s[_p..(close + 1)];
                _p = close + 1;
                return quoted;
            }
            if (_p < s.Length && char.IsAsciiDigit(s[_p]))
            {
                // r-def-expr-sql/sql-foreign-identifier-quoting calls 168, 175: FROM Dm AS 1x / SELECT ID AS 1x -> "1x".
                // Pure numeric aliases (e.g. AS 5 in r-q25-nz-3141/alias-precedence-forms) stay refused.
                int start = _p;
                int q = _p;
                bool hasLetterOrUnderscore = false;
                while (q < s.Length && IsWordPart(s[q]))
                {
                    if (IsWordStart(s[q]))
                    {
                        hasLetterOrUnderscore = true;
                    }
                    q++;
                }
                if (!hasLetterOrUnderscore)
                {
                    return null;
                }
                _p = q;
                return s[start..q];
            }
            string? word = PeekWord();
            if (word is null || HasRole(word, disallowed))
            {
                return null;
            }
            _p += word.Length;
            return word;
        }

        private SqlFailure? Item(SelectSyntax statement, bool allowWith = false, bool allowInto = false, bool allowForeignParameterMarkers = false)
        {
            Skip();
            int offset = _p;
            if (IsWord("FROM") || AtEnd() || IsSymbol(';') || (statement.Items.Count == 0 && IsSymbol(',')) || (_armDepth > 0 && IsSymbol(')')))
            {
                // r-str-ado-act/ado-errors #24 ("SELECT FROM WHERE"),
                // r-def-expr-sql/sql-text-framing-forms #217 ("SELECT"), #315 ("SELECT 1 AS v,  FROM One"), #322 ("SELECT , 1 AS v FROM One"):
                return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
            }
            if (TakeSymbol('*'))
            {
                if (IsWord("AS"))
                {
                    // r-def-expr-sql/expr-nonjet-function-names call 665: SELECT * AS v FROM One -> 3141.
                    return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                }
                statement.Items.Add(new SelectItem(null, true, null, null, offset));
                return null;
            }
            int save = _p;
            if (Name() is { } qualifier && TakeSymbol('.') && TakeSymbol('*'))
            {
                statement.Items.Add(new SelectItem(null, true, qualifier, null, offset));
                return null;
            }
            _p = save;
            if (Expression(statement, out Fragment? expression, allowForeignParameterMarkers: allowForeignParameterMarkers) is { } f)
            {
                return HasInvalidTopLevelAlias(offset, allowWith)
                    ? SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError)
                    : f;
            }
            string? alias = null;
            if (TakeWord("AS"))
            {
                alias = ReadAliasName(WordRole.ReservedAlias, allowQuoted: true, out SqlFailure? aliasFailure);
                if (aliasFailure is not null)
                {
                    return aliasFailure;
                }
                if (alias is null || BadName)
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                }
                if (alias.Length > 64)
                {
                    // evidence/r-def-expr-sql/str-sql-text-edge-bytes (#161: 64-char alias succeeds; #168: 65-char alias fails 3068).
                    return SqlFailure.Ace(SqlPhase.Parse, 3068, "Not a valid alias name.");
                }
            }
            statement.Items.Add(new SelectItem(expression, false, null, alias, offset));
            if (!IsSymbol(',') && !IsWord("FROM") && !(allowInto && IsWord("INTO")) && !AtEnd() && !(_armDepth == 0 && IsSymbol(';')) && !(_armDepth > 0 && IsSymbol(')')) && !(allowWith && (IsSymbol(';') || IsWord("WITH"))))
            {
                if (alias is not null)
                {
                    // r-def-expr-sql/sql-text-framing-forms calls 119 ("SELECT 1 AS v FROM\u00A0One") and 168 ("SELECT 1 AS v /* c */ FROM One"):
                    // unexpected tokens after an aliased SELECT item fail 3141.
                    return SqlFailure.Ace(SqlPhase.Parse, 3141, SelectSyntaxError);
                }
                if (expression!.Syntax.Root is { Kind: SyntaxKind.Name } && IsSymbol('.'))
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting calls 147, 154, 161 ("Dm . ID", "Dm. ID", "[Dm] . [ID]"):
                    // whitespace around '.' in a qualified name fails 3075 "Invalid use of '.', '!', or '()'." with the final char trimmed.
                    int dotStop = ScanClauseExpressionEnd(_p, skipFirstKeyword: true);
                    while (dotStop > offset && IsSqlWhiteSpace(s[dotStop - 1]))
                    {
                        dotStop--;
                    }
                    if (dotStop > offset + 1)
                    {
                        dotStop--;
                    }
                    return new SqlFailure(SqlPhase.Parse, 3075, $"Invalid use of '.', '!', or '()'.{SqlFailure.QueryExpression}{s[offset..dotStop]}'.") { ExcerptExact = true };
                }
                return MissingOperator(offset);
            }
            return null;
        }

        /// <summary>
        /// When an item's expression fails to parse (3075), scan the current SELECT item at parenthesis depth 0 for a
        /// top-level <c>AS</c> followed by a reserved word or an unclosed bracketed/backticked name
        /// (r-q25-nz-3141/alias-int-precedence #20; r-q25-nz-3141/alias-precedence-forms #8, #11, #14, #17, #23, #26, #35, #38:
        /// <c>AS inT</c>, <c>AS FROM</c>, unclosed <c>AS [inT</c>, and <c>AS OUTER</c> fail 3141, while <c>AS 5</c>,
        /// <c>AS [x]]y]</c>, <c>CAST(1 AS LONG) AS v</c>, and a later item's <c>AS inT</c> keep the expression's own failure).
        /// </summary>
        private bool HasInvalidTopLevelAlias(int start, bool allowWith)
        {
            int savedP = _p;
            bool savedBad = BadName;
            try
            {
                _p = start;
                int depth = 0;
                char prev = '\0';
                while (!AtEnd())
                {
                    char c = s[_p];
                    if (c is '\'' or '"')
                    {
                        _p++;
                        while (_p < s.Length)
                        {
                            if (s[_p++] == c)
                            {
                                if (_p < s.Length && s[_p] == c)
                                {
                                    _p++;
                                    continue;
                                }
                                break;
                            }
                        }
                        prev = c;
                        continue;
                    }
                    if (c == '#')
                    {
                        int close = s.IndexOf('#', _p + 1);
                        if (close < 0)
                        {
                            return false;
                        }
                        _p = close + 1;
                        prev = '#';
                        continue;
                    }
                    if (c is '[' or '`')
                    {
                        if (Name(WordRole.None) is null)
                        {
                            return false;
                        }
                        prev = c;
                        continue;
                    }
                    if (c == '(')
                    {
                        depth++;
                        _p++;
                        prev = '(';
                        continue;
                    }
                    if (c == ')')
                    {
                        if (depth > 0)
                        {
                            depth--;
                        }
                        else if (_armDepth > 0)
                        {
                            return false;
                        }
                        _p++;
                        prev = ')';
                        continue;
                    }
                    if (depth == 0 && c is ',' or ';')
                    {
                        return false;
                    }
                    if (PeekWord() is { } word)
                    {
                        _p += word.Length;
                        if (depth == 0 && prev is not ('.' or '!'))
                        {
                            if (word.Equals("FROM", StringComparison.OrdinalIgnoreCase)
                                || (allowWith && word.Equals("WITH", StringComparison.OrdinalIgnoreCase)))
                            {
                                return false;
                            }
                            if (word.Equals("AS", StringComparison.OrdinalIgnoreCase))
                            {
                                Skip();
                                if (_p < s.Length && s[_p] is '[' or '`')
                                {
                                    return Name(WordRole.None) is null;
                                }
                                return PeekWord() is { } alias && HasRole(alias, WordRole.ReservedAlias);
                            }
                        }
                        prev = 'A';
                        continue;
                    }
                    prev = c;
                    _p++;
                }
                return false;
            }
            finally
            {
                _p = savedP;
                BadName = savedBad;
            }
        }

        private static SyntaxNode? FindSubquery(SyntaxNode node)
        {
            if (node.Kind is SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison)
            {
                return node;
            }
            if (node.Left is { } l && FindSubquery(l) is { } fl)
            {
                return fl;
            }
            if (node.Right is { } r && FindSubquery(r) is { } fr)
            {
                return fr;
            }
            for (int i = 0; i < node.Items.Count; i++)
            {
                if (FindSubquery(node.Items[i]) is { } fi)
                {
                    return fi;
                }
            }
            return null;
        }

        /// <summary>A clause expression that one of <paramref name="followers"/>, a comma, <c>;</c> or the end must follow.</summary>
        private SqlFailure? Clause(SelectSyntax statement, out Fragment? fragment, params string[] followers) =>
            Clause(statement, out fragment, allowForeignParameterMarkers: false, followers);

        private SqlFailure? Clause(SelectSyntax statement, out Fragment? fragment, bool allowForeignParameterMarkers, params string[] followers)
        {
            Skip();
            int start = _p;
            if (Expression(statement, out fragment, allowForeignParameterMarkers: allowForeignParameterMarkers) is { } f)
            {
                return f;
            }
            if (AtEnd() || IsSymbol(',') || IsSymbol(';') || IsWord("UNION") || (_armDepth > 0 && IsSymbol(')')) || followers.Any(IsWord))
            {
                return null;
            }
            if (IsSymbol(')'))
            {
                // r-def-expr-sql/sql-text-framing-forms call 350: WHERE ID = 1) -> 3075 "Extra ) in query expression 'ID = 1)'."
                int stop = ScanClauseExpressionEnd(_p + 1, skipFirstKeyword: true, stopAtFrom: false);
                while (stop > start && IsSqlWhiteSpace(s[stop - 1]))
                {
                    stop--;
                }
                return new SqlFailure(SqlPhase.Parse, 3075, $"Extra ){SqlFailure.QueryExpression}{s[start..stop]}'.") { ExcerptExact = true };
            }
            return MissingOperator(start, stopAtFrom: false);
        }

        /// <summary>A FROM source: a primary, then joins; a chain of two joins needs parentheses around the first.</summary>
        private SqlFailure? Source(SelectSyntax statement, out SourceSyntax? source)
        {
            if (Primary(statement, out source) is { } f)
            {
                SelectSyntax.DisposeSource(source);
                source = null;
                return f;
            }
            while (JoinWord() is { } kind)
            {
                int at = _p;
                if (Primary(statement, out SourceSyntax? right) is { } rf)
                {
                    SelectSyntax.DisposeSource(right);
                    SelectSyntax.DisposeSource(source);
                    source = null;
                    return rf;
                }
                if (!TakeWord("ON"))
                {
                    SelectSyntax.DisposeSource(right);
                    SelectSyntax.DisposeSource(source);
                    source = null;
                    return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
                }
                Skip();
                int onStart = _p;
                if (Expression(statement, out Fragment? on) is { } of)
                {
                    SelectSyntax.DisposeSource(right);
                    SelectSyntax.DisposeSource(source);
                    source = null;
                    return of;
                }
                if (on!.Syntax.Root is { } onRoot && FindSubquery(onRoot) is not null)
                {
                    // evidence/r-def-expr-sql/sql-join-syntax-forms (0de19f645c.a1 calls 189, 196):
                    // a subquery inside JOIN ... ON fails DAO 3075 ("Syntax error in query expression '<on>'."),
                    // trimming the final character when the ON expression ends at the end of the SQL text without ';'.
                    int stop = _p;
                    while (stop > onStart && IsSqlWhiteSpace(s[stop - 1]))
                    {
                        stop--;
                    }
                    bool trimmed = stop == s.Length && stop > onStart + 1 && s[stop - 1] != ';';
                    if (trimmed)
                    {
                        stop--;
                    }
                    string excerpt = s[onStart..stop];
                    on.Syntax.Dispose();
                    SelectSyntax.DisposeSource(right);
                    SelectSyntax.DisposeSource(source);
                    source = null;
                    return new SqlFailure(SqlPhase.Parse, 3075, $"Syntax error{SqlFailure.QueryExpression}{excerpt}'.") { ExcerptExact = trimmed };
                }
                if (JoinWord(peekOnly: true) is not null || IsWord("ON"))
                {
                    // r-sql-1/b-join-nesting #36, r-sql-13b/join-nesting-four-tables #25/#35/#45/#55/#95/#115
                    // (unparenthesized JOIN), r-def-expr-sql/sql-join-syntax-forms #70/#91/#203 (with AS alias in next JOIN),
                    // and r-sql-13b/join-keyword-forms #95 (duplicate ON):
                    // ACE reads on into the next JOIN or duplicate ON (past AS aliases) and omits the final character in the 3075 quote.
                    SelectSyntax.DisposeSource(right);
                    SelectSyntax.DisposeSource(source);
                    source = null;
                    return MissingOperator(onStart, trimLastChar: true, stopAtAs: false);
                }
                source = new JoinSource(kind, source!, right!, on!, at);
            }
            return null;
        }

        /// <summary><c>INNER JOIN</c>, <c>LEFT [OUTER] JOIN</c> or <c>RIGHT [OUTER] JOIN</c>, consumed unless <paramref name="peekOnly"/>.</summary>
        private JoinKind? JoinWord(bool peekOnly = false)
        {
            int save = _p;
            JoinKind? kind = TakeWord("INNER") ? JoinKind.Inner : TakeWord("LEFT") ? JoinKind.Left : TakeWord("RIGHT") ? JoinKind.Right : null;
            if (kind is JoinKind.Left or JoinKind.Right)
            {
                TakeWord("OUTER");
            }
            if (kind is null || !TakeWord("JOIN"))
            {
                _p = save;
                return null;
            }
            if (peekOnly)
            {
                _p = save;
            }
            return kind;
        }

        private SqlFailure? Primary(SelectSyntax statement, out SourceSyntax? source)
        {
            Skip();
            int offset = _p;
            source = null;
            if (TakeSymbol('('))
            {
                if (IsWord("SELECT"))
                {
                    Skip();
                    int innerStart = _p;
                    var inner = new SelectSyntax(s);
                    _armDepth++;
                    SqlFailure? subFailure = QueryBody(inner);
                    _armDepth--;
                    if (subFailure is not null)
                    {
                        inner.Dispose();
                        return subFailure;
                    }
                    int innerEnd = _p;
                    if (!TakeSymbol(')'))
                    {
                        inner.Dispose();
                        return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
                    }
                    if (SourceAlias(out string? subAlias) is { } aliasFailure)
                    {
                        inner.Dispose();
                        return aliasFailure;
                    }
                    source = new SubquerySource(inner, subAlias, offset, InnerStart: innerStart, InnerEnd: innerEnd);
                    return null;
                }
                if (Source(statement, out source) is { } f)
                {
                    SelectSyntax.DisposeSource(source);
                    source = null;
                    return f;
                }
                if (!TakeSymbol(')'))
                {
                    SelectSyntax.DisposeSource(source);
                    source = null;
                    return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
                }
                return null;
            }
            if (_p < s.Length && s[_p] is '"' or '\'')
            {
                // r-def-expr-sql/sql-foreign-identifier-quoting calls 21, 28: FROM "Dm" / FROM 'Dm' -> 3450.
                return SqlFailure.Ace(SqlPhase.Parse, 3450, IncompleteQueryClause);
            }
            bool bracketed = _p < s.Length && s[_p] == '[';
            string? name = Name();
            if (name is null)
            {
                return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
            }
            if (name.StartsWith("ODBC;", StringComparison.OrdinalIgnoreCase) && TakeSymbol('.'))
            {
                string? externalTable = Name();
                if (externalTable is null)
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
                }
                if (SourceAlias(out string? extAlias) is { } extAliasFailure)
                {
                    return extAliasFailure;
                }
                source = new NamedSource(externalTable, extAlias, offset, ExternalConnect: name);
                return null;
            }
            if (bracketed && TakeSymbol('.'))
            {
                ReadOnlySpan<char> trimmed = name.AsSpan().TrimStart();
                if (trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                    && (trimmed.Length == 6 || IsSqlWhiteSpace(trimmed[6]) || trimmed[6] is '(' or '*'))
                {
                    // r-sql-13b/sub-derived-table-forms #35, r-def-expr-sql/sql-nonstandard-clauses-select #154/#161:
                    // Jet bracket-dot derived table [SELECT ...[;]]. [AS] alias (optional inner ';', alias required; missing alias -> 3450).
                    var subParser = new Parser(name) { _armDepth = _armDepth + 1 };
                    var inner = new SelectSyntax(name);
                    SqlFailure? subFailure = subParser.QueryBody(inner);
                    if (subFailure is null)
                    {
                        subParser.TakeSymbol(';');
                        subParser.Skip();
                        if (subParser._p < name.Length)
                        {
                            subFailure = SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
                        }
                    }
                    if (subFailure is not null)
                    {
                        inner.Dispose();
                        return subFailure;
                    }
                    if (SourceAlias(out string? subAlias) is { } subAliasFailure)
                    {
                        inner.Dispose();
                        return subAliasFailure;
                    }
                    if (subAlias is null)
                    {
                        inner.Dispose();
                        return SqlFailure.Ace(SqlPhase.Parse, 3450, IncompleteQueryClause);
                    }
                    source = new SubquerySource(inner, subAlias, offset, IsBracketDot: true);
                    return null;
                }
                return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
            }
            if (!bracketed && TakeSymbol('.'))
            {
                if (AtEnd() || IsSymbol(';') || (_armDepth > 0 && IsSymbol(')')))
                {
                    // r-def-expr-sql/sql-text-framing-forms call 266: SELECT * FROM One. -> 3450.
                    return SqlFailure.Ace(SqlPhase.Parse, 3450, IncompleteQueryClause);
                }
                return Open("NotModelled.SqlSyntax", $"dot-qualified source '{name}.' in FROM (ACE's answer not recorded)");
            }
            if (IsWord("IN"))
            {
                return Open("NotModelled.ExternalSource", "FROM … IN 'file' (II-11 §2 external IN)");
            }
            if (SourceAlias(out string? alias) is { } namedAliasFailure)
            {
                return namedAliasFailure;
            }
            source = new NamedSource(name, alias, offset);
            return null;
        }

        private SqlFailure? SourceAlias(out string? alias)
        {
            alias = null;
            if (TakeWord("AS"))
            {
                if (IsWord("UNION"))
                {
                    // r-q25-nz-3141/alias-from-words #107: FROM Mx AS UNION fails 3450 (the 65 other reserved words fail 3131).
                    return SqlFailure.Ace(SqlPhase.Parse, 3450, IncompleteQueryClause);
                }
                alias = ReadAliasName(WordRole.ReservedAlias, allowQuoted: false, out _);
                if (alias is null)
                {
                    return SqlFailure.Ace(SqlPhase.Parse, 3131, FromSyntaxError);
                }
            }
            else if (!(StopAtSet && IsWord("SET")) && Name() is { } bare)
            {
                alias = bare;
            }
            return null;
        }

        private (int End, bool HasTrailingClause) ScanUnparenthesizedExistsEnd(int start)
        {
            int p = start;
            char quote = '\0';
            bool sawFrom = false;
            bool hasTrailingClause = false;
            while (p < s.Length)
            {
                char c = s[p];
                if (quote != '\0')
                {
                    if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                    {
                        quote = '\0';
                    }
                    p++;
                    continue;
                }
                if (c is '\'' or '"' or '[' or '`' or '#')
                {
                    quote = c;
                    p++;
                    continue;
                }
                if (c == ';')
                {
                    break;
                }
                if (IsWordStart(c) && (p == start || !IsWordPart(s[p - 1])))
                {
                    int wEnd = p + 1;
                    while (wEnd < s.Length && IsWordPart(s[wEnd]))
                    {
                        wEnd++;
                    }
                    ReadOnlySpan<char> word = s.AsSpan(p, wEnd - p);
                    if (word.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                    {
                        sawFrom = true;
                    }
                    else if (sawFrom
                        && (word.Equals("WHERE", StringComparison.OrdinalIgnoreCase)
                            || word.Equals("GROUP", StringComparison.OrdinalIgnoreCase)
                            || word.Equals("HAVING", StringComparison.OrdinalIgnoreCase)
                            || word.Equals("ORDER", StringComparison.OrdinalIgnoreCase)
                            || word.Equals("UNION", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasTrailingClause = true;
                    }
                    p = wEnd;
                    continue;
                }
                p++;
            }
            return (p, hasTrailingClause);
        }
    }

    /// <summary>
    /// Shared date-literal span check for clause-end scanners (<see cref="Parser.ScanClauseExpressionEnd"/> and
    /// <see cref="ActionParser"/>): returns <see langword="true"/> only when <c>'#'</c> at <paramref name="openHash"/>
    /// does not immediately follow an identifier/digit suffix (such as <c>&amp;HFF#</c> or <c>1#</c>) and has a closing
    /// <c>'#'</c> with no intervening <c>','</c>, <c>';'</c>, <c>')'</c>, or standalone SQL clause keyword.
    /// </summary>
    internal static bool TrySkipClosedDateLiteral(string s, int exprStart, int openHash, out int afterClose)
    {
        afterClose = openHash;
        if (openHash > exprStart && (char.IsLetterOrDigit(s[openHash - 1]) || s[openHash - 1] == '_'))
        {
            return false;
        }
        int closeHash = s.IndexOf('#', openHash + 1);
        if (closeHash < 0)
        {
            return false;
        }
        int p = openHash + 1;
        while (p < closeHash)
        {
            char ch = s[p];
            if (ch is ',' or ';' or ')')
            {
                return false;
            }
            if (char.IsLetter(ch) && (p == openHash + 1 || (!char.IsLetterOrDigit(s[p - 1]) && s[p - 1] is not ('_' or '.' or '!'))))
            {
                int wEnd = p;
                while (wEnd < closeHash && (char.IsLetterOrDigit(s[wEnd]) || s[wEnd] == '_'))
                {
                    wEnd++;
                }
                ReadOnlySpan<char> word = s.AsSpan(p, wEnd - p);
                if (word.Equals("AS", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("FROM", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("WHERE", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("GROUP", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("HAVING", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("ORDER", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("UNION", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("INTO", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("WITH", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("PIVOT", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("SET", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("VALUES", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                p = wEnd;
                continue;
            }
            p++;
        }
        afterClose = closeHash + 1;
        return true;
    }
}