using System.Text;

namespace CalcDb.Catalog;

/// <summary>The public SQL view of a saved query: the text, or the named reason it is not derived.</summary>
public readonly record struct RenderedSql(string? Text, string? NotModelled)
{
    public static RenderedSql Of(string text) => new(text, null);

    public static RenderedSql Refuse(string why) => new(null, why);
}

/// <summary>
/// QueryDef.SQL of a saved query, rendered from its role rows as ACE renders them at open (R-CAT-1 CAT-Q, qualified.md;
/// II-06 §10: a serializer of the public string, distinct from the stored expressions). Only the shapes the retained
/// records decide are rendered; every other shape is a named refusal, never a guessed text. The rules, each from the
/// reopened text of r-cat-1/querydefs and the CAT-Q matrix:
/// <list type="bullet">
/// <item>clauses on lines of their own, CR LF between them, and a closing <c>;</c> plus CR LF;</item>
/// <item>stored expressions verbatim; identifiers, aliases, parameters, <c>INSERT INTO</c> targets and
/// <c>UPDATE SET</c> targets bracket-quoted when containing spaces, punctuation, or reserved SQL keywords (e.g.
/// <c>[User Name]</c>, <c>[Ex Tax]</c>, while non-ASCII letter aliases such as <c>Bä€</c> stay bare);</item>
/// <item><c>PARAMETERS a Long, b Text ( 20 );</c> on the first line; projections joined by <c>", "</c>, an alias as
/// <c>expr AS alias</c>; <c>DISTINCT</c>, <c>DISTINCTROW</c>, <c>TOP n</c> and <c>TOP n PERCENT</c> from the option bits;</item>
/// <item>a descending sort term as <c>expr DESC</c> followed by <c>" , "</c> before the next term (CAT-Q's
/// <c>ORDER BY t.id DESC , t.a</c>);</item>
/// <item>DDL and pass-through: the type row's Expression alone, with nothing appended; UNION: the first fragment without
/// its trailing blanks, <c>UNION</c> or <c>UNION ALL</c> by option bit 0002, the second fragment, then <c>;</c> CR LF.</item>
/// </list>
/// </summary>
public static class QuerySql
{
    private const string Line = "\r\n";

    // Attribute-3 option bits (II-06 §8.1).
    private const short Star = 0x0001;
    private const short Distinct = 0x0002;
    private const short OwnerAccess = 0x0004;
    private const short DistinctRow = 0x0008;
    private const short Top = 0x0010;
    private const short Percent = 0x0020;

    // Crosstab output flags (II-06 §10.1): pivot 0001, ordinary output 0002, transform neither.
    private const short Pivot = 0x0001;
    private const short CrosstabOutput = 0x0002;

    public static RenderedSql Render(SavedQuery q)
    {
        if (q.OrderingFailure is { } ordering)
        {
            return RenderedSql.Refuse("the row ordering profile: " + ordering);
        }
        if (q.Family is not { } family)
        {
            return RenderedSql.Refuse($"query flag class 0x{q.FlagClass:X2}");
        }
        if (family != QueryFamily.PassThrough
            && q.Rows.Any(r => r.Attribute is QueryAttributes.ExternalDatabase
                && (!string.IsNullOrEmpty(r.Expression) || !string.IsNullOrEmpty(r.Name1) || !string.IsNullOrEmpty(r.Name2))))
        {
            return RenderedSql.Refuse("an external-database row (attribute 4)");
        }
        return family switch
        {
            QueryFamily.DataDefinition or QueryFamily.PassThrough => q.TypeRow?.Expression is { } verbatim
                ? RenderedSql.Of(verbatim.TrimEnd('\0'))
                : RenderedSql.Refuse($"a {family} query without type-row text"),
            QueryFamily.Union => Union(q),
            _ => Statement(q, family),
        };
    }

    private static RenderedSql Union(SavedQuery q)
    {
        QueryRow[] fragments = [.. q.Role(QueryAttributes.Source)];
        // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QUnionParams):
        // UNION queries may declare PARAMETERS (Attribute=2) rendered on the leading line.
        if (fragments is not [{ Name2: "X7YZ_____1", Expression: { } first }, { Name2: "X7YZ_____2", Expression: { } second }]
            || q.Rows.Any(r => r.Attribute is not (QueryAttributes.Start or QueryAttributes.End or QueryAttributes.Parameter or QueryAttributes.Type or QueryAttributes.Source or QueryAttributes.Options or QueryAttributes.OrderBy)))
        {
            return RenderedSql.Refuse("a UNION whose rows are not exactly the two fragment slots, parameters, options, and ORDER BY");
        }
        short options = Options(q, out string? optionFailure);
        if (optionFailure is not null || (options & ~(Star | Distinct)) != 0)
        {
            return RenderedSql.Refuse(optionFailure ?? $"UNION option bits 0x{options:X4}");
        }
        bool hasOrderBy = q.Role(QueryAttributes.OrderBy).Any();
        string firstTrimmed = first.TrimEnd(' ');
        string joiner = (options & Distinct) != 0 ? "UNION " : "UNION ALL ";
        var sql = new StringBuilder();
        if (Parameters(q, sql) is { } parameterFailure)
        {
            return RenderedSql.Refuse(parameterFailure);
        }
        sql.Append(firstTrimmed);
        if (!firstTrimmed.EndsWith('\n') && !firstTrimmed.EndsWith('\r'))
        {
            sql.Append(' ');
        }
        sql.Append(joiner).Append(hasOrderBy ? second.TrimEnd(' ') : second);
        if (OrderBy(q, sql) is { } orderFailure)
        {
            return RenderedSql.Refuse(orderFailure);
        }
        sql.Append(';').Append(Line);
        return RenderedSql.Of(sql.ToString());
    }

    private static RenderedSql Statement(SavedQuery q, QueryFamily family)
    {
        var sql = new StringBuilder();
        if (Parameters(q, sql) is { } parameterFailure)
        {
            return RenderedSql.Refuse(parameterFailure);
        }
        short options = Options(q, out string? optionFailure);
        if (optionFailure is not null)
        {
            return RenderedSql.Refuse(optionFailure);
        }
        bool ownerAccess = (options & OwnerAccess) != 0;
        if (ownerAccess && (family != QueryFamily.Select || (options & ~OwnerAccess) != 0
            || q.Role(QueryAttributes.Parameter).Any()
            || q.Role(QueryAttributes.Where).Any()
            || q.Role(QueryAttributes.GroupBy).Any()
            || q.Role(QueryAttributes.Having).Any()
            || q.Role(QueryAttributes.Join).Any()
            || q.Role(QueryAttributes.Source).ToArray() is not [{ Name1: not null, Expression: null }]))
        {
            return RenderedSql.Refuse("WITH OWNERACCESS OPTION combined with non-SELECT, PARAMETERS, WHERE, GROUP BY, HAVING, multiple/derived sources, JOIN, or other SELECT option bits (only plain single-table SELECT [ORDER BY] WITH OWNERACCESS OPTION is observed in r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb, and r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb)");
        }
        short selectOptions = (short)(options & ~OwnerAccess);
        QueryRow[] outputs = [.. q.Role(QueryAttributes.Output)];
        QueryRow? type = q.TypeRow;
        if (family != QueryFamily.Select && type is null)
        {
            return RenderedSql.Refuse($"a {family} query without its type row");
        }
        if (type is not null && (type.Name2 is not null || (family != QueryFamily.DataDefinition && type.Expression is not null)))
        {
            return RenderedSql.Refuse("a type row with an external target");
        }
        switch (family)
        {
            case QueryFamily.Select:
            case QueryFamily.MakeTable:
            case QueryFamily.Crosstab:
                {
                    QueryRow[] projected = outputs;
                    if (family == QueryFamily.Crosstab)
                    {
                        QueryRow[] transform = [.. outputs.Where(o => (o.Flag ?? 0) == 0)];
                        if (transform.Length != 1)
                        {
                            return RenderedSql.Refuse($"a crosstab with {transform.Length} transform rows");
                        }
                        sql.Append("TRANSFORM ").Append(Projection(transform[0])).Append(Line);
                        projected = [.. outputs.Where(o => o.Flag == CrosstabOutput)];
                    }
                    else if (outputs.Any(o => (o.Flag ?? 0) != 0 || o.Name2 is not null))
                    {
                        return RenderedSql.Refuse("a SELECT output row with flags or a target");
                    }
                    string? tableStarSource = family == QueryFamily.Select
                        && !q.Role(QueryAttributes.Parameter).Any()
                        && !q.Role(QueryAttributes.Join).Any()
                        && !q.Role(QueryAttributes.GroupBy).Any()
                        && !q.Role(QueryAttributes.Having).Any()
                        && q.Role(QueryAttributes.Source).ToArray() is [{ Name1: { } singleSourceName, Name2: null, Expression: null }]
                        ? singleSourceName
                        : null;
                    if (Select(sql, selectOptions, TopCount(q), projected, tableStarSource) is { } selectFailure)
                    {
                        return RenderedSql.Refuse(selectFailure);
                    }
                    if (family == QueryFamily.MakeTable)
                    {
                        if (type!.Name1 is not { } target)
                        {
                            return RenderedSql.Refuse("a make-table query without a target");
                        }
                        sql.Append(" INTO ").Append(QuoteIdentifier(target));
                    }
                    break;
                }
            case QueryFamily.Append:
                {
                    if (type!.Name1 is not { } target || outputs.Length == 0)
                    {
                        return RenderedSql.Refuse("an append query without a target or outputs");
                    }
                    string quotedTarget = QuoteIdentifier(target);
                    if (outputs.All(o => o.Expression is not null && o.Name1 is null && o.Flag == unchecked((short)0x8000)))
                    {
                        if (options != 0 || q.Role(QueryAttributes.Source).Any() || q.Role(QueryAttributes.Join).Any()
                            || q.Role(QueryAttributes.Where).Any() || q.Role(QueryAttributes.GroupBy).Any()
                            || q.Role(QueryAttributes.Having).Any() || q.Role(QueryAttributes.OrderBy).Any())
                        {
                            return RenderedSql.Refuse("an INSERT VALUES query with options or table clauses (not observed)");
                        }
                        bool allNamed = outputs.All(o => o.Name2 is not null);
                        bool allPositional = outputs.All(o => o.Name2 is null);
                        if (!allNamed && !allPositional)
                        {
                            return RenderedSql.Refuse("an INSERT VALUES query mixing named and positional outputs");
                        }
                        // r-q39-querydef-bytes/action-insert-values-accdb: INSERT INTO T ( ID, V, W )\r\nVALUES (1, 10, 'a');\r\n
                        sql.Append("INSERT INTO ").Append(quotedTarget);
                        if (allNamed)
                        {
                            sql.Append(" ( ").AppendJoin(", ", outputs.Select(o => QuoteIdentifier(o.Name2!))).Append(" )");
                        }
                        sql.Append(Line)
                           .Append("VALUES (").AppendJoin(", ", outputs.Select(o => o.Expression)).Append(");").Append(Line);
                        return RenderedSql.Of(sql.ToString());
                    }
                    if (outputs.Any(o => o.Name2 is null || (o.Flag ?? 0) != 0))
                    {
                        return RenderedSql.Refuse("an append query whose outputs are not all mapped to target columns");
                    }
                    sql.Append("INSERT INTO ").Append(quotedTarget).Append(" ( ").AppendJoin(", ", outputs.Select(o => QuoteIdentifier(o.Name2!))).Append(" )").Append(Line);
                    if (Select(sql, options, TopCount(q), outputs) is { } selectFailure)
                    {
                        return RenderedSql.Refuse(selectFailure);
                    }
                    break;
                }
            case QueryFamily.Update:
                {
                    QueryRow[] sources = [.. q.Role(QueryAttributes.Source)];
                    QueryRow[] joins = [.. q.Role(QueryAttributes.Join)];
                    if (outputs.Length == 0
                        || outputs.Any(o => o.Name2 is null || o.Expression is null || o.Name1 is not null || (o.Flag ?? 0) != 0)
                        || (options != 0 && options != DistinctRow))
                    {
                        return RenderedSql.Refuse("an UPDATE other than assignments to one table or DISTINCTROW INNER JOIN");
                    }
                    string targetSql;
                    if (joins.Length == 0)
                    {
                        if (sources is not [{ Name1: { } table, Name2: null, Expression: null }])
                        {
                            return RenderedSql.Refuse("an UPDATE other than assignments to one table");
                        }
                        targetSql = QuoteIdentifier(table);
                    }
                    else
                    {
                        // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
                        // (b7e897c326.a1 call 51[5].2 qUpdJoinDistinctRow): UPDATE DISTINCTROW A INNER JOIN B ON ... SET ...
                        // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QJoinedUpd, QJoinedUpdLeft):
                        // plain UPDATE A INNER/LEFT JOIN B ON ... SET ... (options=0, no PARAMETERS/GROUP BY/HAVING/ORDER BY).
                        bool distinctRowInner = options == DistinctRow && joins is [{ Flag: 1 }];
                        bool plainInnerOrLeft = options == 0
                            && joins is [{ Flag: 1 or 2 }]
                            && !q.Role(QueryAttributes.Parameter).Any()
                            && !q.Role(QueryAttributes.GroupBy).Any()
                            && !q.Role(QueryAttributes.Having).Any()
                            && !q.Role(QueryAttributes.OrderBy).Any();
                        if ((!distinctRowInner && !plainInnerOrLeft)
                            || sources.Length != 2
                            || sources.Any(s => s.Name1 is null || s.Name2 is not null || s.Expression is not null)
                            || ReduceJoinTree(sources, joins, out string? joinedTarget) is not null)
                        {
                            return RenderedSql.Refuse("an UPDATE other than assignments to one table, DISTINCTROW INNER JOIN, or plain INNER/LEFT JOIN");
                        }
                        targetSql = joinedTarget!;
                    }
                    // r-q39-querydef-bytes/action-update-accdb & action-update-mdb: UPDATE T SET V = 1, W = 'x'\r\nWHERE ID = 1;\r\n
                    // r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb (b7e897c326.a1 calls 51[4].2, 51[5].2):
                    // UPDATE DISTINCTROW <target> SET <qual.col> = <expr>\r\nWHERE ...;\r\n
                    sql.Append("UPDATE ");
                    if ((options & DistinctRow) != 0)
                    {
                        sql.Append("DISTINCTROW ");
                    }
                    sql.Append(targetSql).Append(" SET ")
                       .AppendJoin(", ", outputs.Select(o => $"{QuoteColumnTarget(o.Name2!)} = {o.Expression}"));
                    return Tail(q, sql, from: false, family);
                }
            case QueryFamily.Delete:
                {
                    if (options != 0)
                    {
                        return RenderedSql.Refuse("a DELETE with options");
                    }
                    if (outputs.Length == 0)
                    {
                        sql.Append("DELETE *");
                        break;
                    }
                    if (outputs.Any(o => o.Expression is null || o.Name1 is not null || o.Name2 is not null || (o.Flag ?? 0) != 0))
                    {
                        return RenderedSql.Refuse("a DELETE with unexpected output rows");
                    }
                    // evidence/r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb (r-q73-q3.a1 QDelCol, QDelStar):
                    // DELETE D.X / DELETE D.* stores the target expression(s) in Output rows.
                    sql.Append("DELETE ").AppendJoin(", ", outputs.Select(o => o.Expression));
                    break;
                }
            default:
                return RenderedSql.Refuse($"the {family} family");
        }
        return Tail(q, sql, from: true, family, ownerAccess, selectOptions);
    }

    private static string? Parameters(SavedQuery q, StringBuilder sql)
    {
        IReadOnlyList<QueryParameter> declared = q.DeclaredParameters;
        if (declared.Count == 0)
        {
            return null;
        }
        sql.Append("PARAMETERS ");
        for (int i = 0; i < declared.Count; i++)
        {
            QueryParameter p = declared[i];
            string? typeName = ParameterTypeName(p.NativeType);
            if (typeName is null)
            {
                return $"PARAMETERS type {p.NativeType} (its spelling is not observed)";
            }
            sql.Append(i == 0 ? "" : ", ").Append(FormatParameterName(p.Name)).Append(' ').Append(typeName);
            if (p.NativeType == CalcDb.Format.NativeTypes.Text)
            {
                int size = p.TextSize is > 0 and int s ? s : 255;
                sql.Append(" ( ").Append(size).Append(" )");
            }
        }
        sql.Append(';').Append(Line);
        return null;
    }

    /// <summary>The declaration type spellings the reopened SQL shows (r-cat-1/querydefs, r-q73-q3.a1, 0d71580177.a1, r-q79-ready-gate/querydef-bigint-dt2-sql-readback).</summary>
    private static string? ParameterTypeName(short nativeType) => nativeType switch
    {
        0 => "Value",
        CalcDb.Format.NativeTypes.Boolean => "Bit",
        CalcDb.Format.NativeTypes.Byte => "Byte",
        CalcDb.Format.NativeTypes.Integer => "Short",
        CalcDb.Format.NativeTypes.Long => "Long",
        CalcDb.Format.NativeTypes.Currency => "Currency",
        CalcDb.Format.NativeTypes.Double => "IEEEDouble",
        CalcDb.Format.NativeTypes.DateTime => "DateTime",
        CalcDb.Format.NativeTypes.Text => "Text",
        CalcDb.Format.NativeTypes.BigInt => "BigInt",
        CalcDb.Format.NativeTypes.ExtendedDateTime => "DateTime2",
        _ => null,
    };

    private static short Options(SavedQuery q, out string? failure)
    {
        failure = null;
        QueryRow[] rows = [.. q.Role(QueryAttributes.Options)];
        if (rows.Length > 1)
        {
            failure = "more than one options row";
            return 0;
        }
        return rows.Length == 0 ? (short)0 : rows[0].Flag ?? 0;
    }

    /// <summary>The TOP count, stored as text in the options row's Name1 (r-cat-1 query fixture: "2", "50").</summary>
    private static string? TopCount(SavedQuery q) => q.Role(QueryAttributes.Options).FirstOrDefault()?.Name1;

    private static string? Select(StringBuilder sql, short options, string? topCount, QueryRow[] outputs, string? tableStarSource = null)
    {
        if ((options & ~(Star | Distinct | DistinctRow | Top | Percent)) != 0 || ((options & Percent) != 0 && (options & Top) == 0)
            || ((options & Distinct) != 0 && (options & (DistinctRow | Top)) != 0))
        {
            return $"SELECT option bits 0x{options:X4} (a combination not observed)";
        }
        sql.Append("SELECT ");
        if ((options & Distinct) != 0)
        {
            sql.Append("DISTINCT ");
        }
        if ((options & DistinctRow) != 0)
        {
            sql.Append("DISTINCTROW ");
        }
        if ((options & Top) != 0)
        {
            if (topCount is null)
            {
                return "TOP without its count";
            }
            sql.Append("TOP ").Append(topCount).Append((options & Percent) != 0 ? " PERCENT " : " ");
        }
        if ((options & Star) != 0)
        {
            if (outputs.Length != 0)
            {
                // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
                // (b7e897c326.a1 call 51[3].2 qTableStarPlusStar) and
                // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QMixedStarExpr, QMixedStarWhere):
                // single-table plain SELECT with Options=Star (0x0001) and extra outputs renders outputs followed by ", *";
                // any "T.*" output must be unaliased and match the single FROM table name.
                if (tableStarSource is not null && options == Star)
                {
                    for (int i = 0; i < outputs.Length; i++)
                    {
                        QueryRow o = outputs[i];
                        if (o.Expression is null)
                        {
                            return "an output row without an expression";
                        }
                        if (o.Expression.EndsWith(".*", StringComparison.Ordinal))
                        {
                            if (o.Name1 is not null
                                || o.Expression.Length <= 2
                                || !string.Equals(o.Expression[..^2], tableStarSource, StringComparison.OrdinalIgnoreCase))
                            {
                                return "SELECT * with further outputs (not observed)";
                            }
                        }
                    }
                    for (int i = 0; i < outputs.Length; i++)
                    {
                        if (i > 0)
                        {
                            sql.Append(", ");
                        }
                        sql.Append(Projection(outputs[i]));
                    }
                    sql.Append(", *");
                    return null;
                }
                return "SELECT * with further outputs (not observed)";
            }
            sql.Append('*');
            return null;
        }
        if (outputs.Length == 0)
        {
            return "a SELECT without outputs";
        }
        for (int i = 0; i < outputs.Length; i++)
        {
            if (outputs[i].Expression is null)
            {
                return "an output row without an expression";
            }
            sql.Append(i == 0 ? "" : ", ").Append(Projection(outputs[i]));
        }
        return null;
    }

    private static string Projection(QueryRow output) => output.Name1 is { } alias ? $"{output.Expression} AS {QuoteIdentifier(alias)}" : output.Expression!;

    /// <summary>FROM, WHERE, GROUP BY, HAVING, PIVOT, ORDER BY, and optional WITH OWNERACCESS OPTION, then the closing semicolon.</summary>
    private static RenderedSql Tail(SavedQuery q, StringBuilder sql, bool from, QueryFamily family, bool ownerAccess = false, short selectOptions = 0)
    {
        if (from)
        {
            if (From(q, sql, family, selectOptions) is { } fromFailure)
            {
                return RenderedSql.Refuse(fromFailure);
            }
        }
        if (Single(q, QueryAttributes.Where, out string? where) is { } whereFailure)
        {
            return RenderedSql.Refuse(whereFailure);
        }
        if (where is not null)
        {
            sql.Append(Line).Append("WHERE ").Append(where);
        }
        QueryRow[] groups = [.. q.Role(QueryAttributes.GroupBy)];
        if (family == QueryFamily.Crosstab)
        {
            QueryRow[] pivots = [.. q.Role(QueryAttributes.Output).Where(o => o.Flag == Pivot)];
            QueryRow[] grouped = [.. groups.Where(g => g.Flag == CrosstabOutput)];
            if (pivots is not [{ Expression: { } pivot, Name1: null }] || grouped.Length == 0 || groups.Any(g => g.Flag is not (Pivot or CrosstabOutput)))
            {
                return RenderedSql.Refuse("a crosstab other than one pivot over grouped outputs");
            }
            sql.Append(Line).Append("GROUP BY ").AppendJoin(", ", grouped.Select(g => g.Expression));
            if (q.Role(QueryAttributes.Having).Any() || q.Role(QueryAttributes.OrderBy).Any())
            {
                return RenderedSql.Refuse("a crosstab with HAVING or ORDER BY (not observed)");
            }
            sql.Append(Line).Append("PIVOT ").Append(pivot);
        }
        else
        {
            if (groups.Any(g => (g.Flag ?? 0) != 0 || g.Expression is null))
            {
                return RenderedSql.Refuse("a GROUP BY row with flags");
            }
            if (groups.Length > 0)
            {
                sql.Append(Line).Append("GROUP BY ").AppendJoin(", ", groups.Select(g => g.Expression));
            }
            if (Single(q, QueryAttributes.Having, out string? having) is { } havingFailure)
            {
                return RenderedSql.Refuse(havingFailure);
            }
            if (having is not null)
            {
                sql.Append(Line).Append("HAVING ").Append(having);
            }
            if (OrderBy(q, sql) is { } orderFailure)
            {
                return RenderedSql.Refuse(orderFailure);
            }
        }
        if (ownerAccess)
        {
            // r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb V2: "SELECT ID\r\nFROM T\r\nWITH OWNERACCESS OPTION;\r\n"
            sql.Append(Line).Append("WITH OWNERACCESS OPTION");
        }
        sql.Append(';').Append(Line);
        return RenderedSql.Of(sql.ToString());
    }

    private static string? From(SavedQuery q, StringBuilder sql, QueryFamily family, short selectOptions)
    {
        QueryRow[] sources = [.. q.Role(QueryAttributes.Source)];
        QueryRow[] joins = [.. q.Role(QueryAttributes.Join)];
        if (sources.Length == 0
            || sources.Any(s => (s.Name1 is null && (s.Expression is null || s.Name2 is null || (s.Flag ?? 0) != 0 || family != QueryFamily.Select))
                || (s.Name1 is not null && s.Expression is not null)))
        {
            return "a source with an expression or no name (not observed)";
        }
        sql.Append(Line).Append("FROM ");
        if (joins.Length == 0)
        {
            if (sources.Length > 1)
            {
                if (family != QueryFamily.Select || sources.Any(s => s.Name1 is null))
                {
                    return "several sources without a join (not observed)";
                }
                // evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb (f35ce21199.a1 call 56[0].2 qCommaReserved):
                // comma-joined named sources render in encounter order separated by ", ".
                sql.AppendJoin(", ", sources.Select(FormatSourceLeaf));
                return null;
            }
            sql.Append(FormatSourceLeaf(sources[0]));
            return null;
        }
        if (sources.Any(s => s.Name1 is null))
        {
            // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QSubqJoined):
            // plain SELECT (options=0, no PARAMETERS/GROUP BY/HAVING) with a 2-source INNER JOIN including a derived table.
            bool recordedDerivedInnerJoin = family == QueryFamily.Select
                && selectOptions == 0
                && !q.Role(QueryAttributes.Parameter).Any()
                && !q.Role(QueryAttributes.GroupBy).Any()
                && !q.Role(QueryAttributes.Having).Any()
                && sources.Length == 2
                && sources.Count(s => s.Name1 is null) == 1
                && joins is [{ Flag: 1 }];
            if (!recordedDerivedInnerJoin)
            {
                return "a derived-table source inside a JOIN (not observed)";
            }
        }
        if (ReduceJoinTree(sources, joins, out string? joinSql, allowTwoPredicateInnerJoin: family == QueryFamily.Select) is { } joinFailure)
        {
            return joinFailure;
        }
        sql.Append(joinSql);
        return null;
    }

    private static string? ReduceJoinTree(QueryRow[] sources, QueryRow[] joins, out string? joinSql, bool allowTwoPredicateInnerJoin = false)
    {
        joinSql = null;
        // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
        // (b7e897c326.a1 call 51[0].2 qDiamondJoin): two INNER JOIN Attribute=7 rows for the same (Name1, Name2) pair
        // render in ACE LIFO order as "({expr2}) AND ({expr1})".
        if (allowTwoPredicateInnerJoin
            && sources.Length == 2
            && sources.All(static s => s.Name1 is not null && s.Name2 is null && s.Expression is null)
            && joins is [
            { Flag: 1, Name1: { } l0, Name2: { } r0, Expression: { } e0 },
            { Flag: 1, Name1: { } l1, Name2: { } r1, Expression: { } e1 }
            ]
            && string.Equals(l0, l1, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r0, r1, StringComparison.OrdinalIgnoreCase))
        {
            joins = [joins[0] with { Expression = $"({e1}) AND ({e0})" }];
        }
        var nodes = new List<FromNode>(sources.Length);
        foreach (QueryRow s in sources)
        {
            string key = s.Name2 ?? s.Name1!;
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { key };
            nodes.Add(new FromNode(FormatSourceLeaf(s), keys, IsJoin: false));
        }
        foreach (QueryRow j in joins)
        {
            if (j.Name1 is not { } leftKey || j.Name2 is not { } rightKey || j.Expression is not { } on || j.Flag is not (>= 1 and <= 3))
            {
                return "a join row with unsupported join kind or missing endpoints (not observed)";
            }
            int leftIdx = nodes.FindIndex(n => n.Keys.Contains(leftKey));
            int rightIdx = nodes.FindIndex(n => n.Keys.Contains(rightKey));
            if (leftIdx < 0 || rightIdx < 0 || leftIdx == rightIdx)
            {
                return "a join whose endpoints do not link distinct source subtrees (not observed)";
            }
            FromNode leftNode = nodes[leftIdx];
            FromNode rightNode = nodes[rightIdx];
            string op = j.Flag switch { 1 => " INNER JOIN ", 2 => " LEFT JOIN ", _ => " RIGHT JOIN " };
            string leftSql = leftNode.IsJoin ? $"({leftNode.Sql})" : leftNode.Sql;
            string rightSql = rightNode.IsJoin ? $"({rightNode.Sql})" : rightNode.Sql;
            var mergedKeys = new HashSet<string>(leftNode.Keys, StringComparer.OrdinalIgnoreCase);
            mergedKeys.UnionWith(rightNode.Keys);
            int keepIdx = Math.Min(leftIdx, rightIdx);
            int dropIdx = Math.Max(leftIdx, rightIdx);
            nodes[keepIdx] = new FromNode($"{leftSql}{op}{rightSql} ON {on}", mergedKeys, IsJoin: true);
            nodes.RemoveAt(dropIdx);
        }
        if (nodes.Count != 1)
        {
            return "a join graph that does not reduce to a single FROM tree (not observed)";
        }
        joinSql = nodes[0].Sql;
        return null;
    }

    private sealed record FromNode(string Sql, HashSet<string> Keys, bool IsJoin);

    private static string FormatSourceLeaf(QueryRow s) =>
        s.Name1 is null
            // evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb (f35ce21199.a1 call 56[2].2 qDerivedUnion):
            // derived-table Source (Name1=null, Expression=sql, Name2=alias) renders with two spaces before AS: "(<sql>)  AS <alias>".
            ? $"({s.Expression})  AS {QuoteIdentifier(s.Name2!)}"
            : s.Name2 is { } alias
                ? $"{QuoteIdentifier(s.Name1)} AS {QuoteIdentifier(alias)}"
                : QuoteIdentifier(s.Name1);

    private static string QuoteColumnTarget(string name)
    {
        if (name.Length >= 2 && name[0] == '[' && name[^1] == ']' && !name.AsSpan(1, name.Length - 2).Contains(']'))
        {
            return name;
        }
        int dot = FindDotOutsideBrackets(name);
        if (dot > 0 && dot < name.Length - 1)
        {
            return $"{QuoteIdentifier(name[..dot])}.{QuoteIdentifier(name[(dot + 1)..])}";
        }
        return QuoteIdentifier(name);
    }

    /// <summary>
    /// Formats a PARAMETERS name with per-segment bracketing across '.' and '!' separators outside brackets
    /// (evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb 8117ccb851.a1 calls 33[1].2, 33[2].2:
    /// Forms![Sales Dialog]!StartDate and [__Subform1].Form!OrderID keep per-segment bracketing).
    /// </summary>
    private static string FormatParameterName(string name)
    {
        if (name.Length == 0)
        {
            return name;
        }
        bool hasSeparator = false;
        bool inBracket = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == '[' && !inBracket)
            {
                inBracket = true;
            }
            else if (c == ']' && inBracket)
            {
                inBracket = false;
            }
            else if (!inBracket && c is '.' or '!')
            {
                hasSeparator = true;
                break;
            }
        }
        if (!hasSeparator)
        {
            return QuoteIdentifier(name);
        }

        var formatted = new StringBuilder(name.Length + 4);
        int segStart = 0;
        inBracket = false;
        for (int i = 0; i <= name.Length; i++)
        {
            bool atEnd = i == name.Length;
            char c = atEnd ? '\0' : name[i];
            if (!atEnd && c == '[' && !inBracket)
            {
                inBracket = true;
                continue;
            }
            if (!atEnd && c == ']' && inBracket)
            {
                inBracket = false;
                continue;
            }
            if (atEnd || (!inBracket && c is '.' or '!'))
            {
                if (i == segStart)
                {
                    return QuoteIdentifier(name);
                }
                formatted.Append(QuoteIdentifier(name[segStart..i]));
                if (!atEnd)
                {
                    formatted.Append(c);
                }
                segStart = i + 1;
            }
        }
        return formatted.ToString();
    }

    private static int FindDotOutsideBrackets(string name)
    {
        bool inBracket = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == '[' && !inBracket)
            {
                inBracket = true;
            }
            else if (c == ']' && inBracket)
            {
                inBracket = false;
            }
            else if (c == '.' && !inBracket)
            {
                return i;
            }
        }
        return -1;
    }

    private static string QuoteIdentifier(string name)
    {
        if (name.Length == 0 || (name.Length >= 2 && name[0] == '[' && name[^1] == ']' && !name.AsSpan(1, name.Length - 2).Contains(']')))
        {
            return name;
        }
        if (!(char.IsLetter(name[0]) || name[0] == '_') || ReservedSqlKeywords.Contains(name))
        {
            return $"[{name}]";
        }
        foreach (char c in name)
        {
            bool valid = char.IsLetterOrDigit(c)
                || c == '_'
                || (c > 0x7F && !char.IsWhiteSpace(c) && !char.IsControl(c));
            if (!valid)
            {
                return $"[{name}]";
            }
        }
        return name;
    }

    private static readonly HashSet<string> ReservedSqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "ORDER", "GROUP", "BY", "HAVING", "AS", "INTO", "SET", "VALUES",
        "UNION", "ALL", "DISTINCT", "DISTINCTROW", "TOP", "PARAMETERS", "TRANSFORM", "PIVOT", "IN",
        "ON", "JOIN", "INNER", "LEFT", "RIGHT", "UPDATE", "DELETE", "INSERT", "CREATE", "ALTER",
        "DROP", "TABLE", "WITH", "AND", "OR", "NOT", "IS", "NULL", "LIKE", "BETWEEN", "TRUE", "FALSE",
        // evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb (f35ce21199.a1 calls 56[0].2 qCommaReserved, 56[4].2 qSectionAlias):
        // SECTION is bracketed as [Section] in QueryDef.SQL readback.
        "SECTION",
    };

    private static string? OrderBy(SavedQuery q, StringBuilder sql)
    {
        QueryRow[] terms = [.. q.Role(QueryAttributes.OrderBy)];
        if (terms.Length == 0)
        {
            return null;
        }
        sql.Append(Line).Append("ORDER BY ");
        for (int i = 0; i < terms.Length; i++)
        {
            QueryRow t = terms[i];
            bool descending = t.Name1 is "D" or "d";
            if (t.Expression is null || (t.Name1 is not null && !descending))
            {
                return "an ORDER BY row other than an expression with an optional descending mark";
            }
            sql.Append(t.Expression).Append(descending ? " DESC" : "");
            if (i < terms.Length - 1)
            {
                // r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb (083e1da065.a1): DESC adds a space before ',', ASC does not.
                sql.Append(descending ? " , " : ", ");
            }
        }
        return null;
    }

    private static string? Single(SavedQuery q, byte attribute, out string? expression)
    {
        QueryRow[] rows = [.. q.Role(attribute)];
        expression = rows.Length == 1 ? rows[0].Expression : null;
        return rows.Length > 1 || (rows.Length == 1 && rows[0].Expression is null) ? $"attribute {attribute} rows other than one expression" : null;
    }
}
