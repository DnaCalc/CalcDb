using System.Buffers.Binary;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Format;

namespace CalcDb.Sql;

/// <summary>Result of compiling SQL text (and optional Connect string) into MSysQueries role rows for CreateQueryDef.</summary>
public readonly record struct QueryDefinitionCompilation(QueryFamily Family, IReadOnlyList<QueryRow>? Rows, SqlFailure? Failure)
{
    public bool Succeeded => Rows is not null && Failure is null;

    public static QueryDefinitionCompilation Ok(QueryFamily family, IReadOnlyList<QueryRow> rows) => new(family, rows, null);

    public static QueryDefinitionCompilation Fail(SqlFailure failure) => new(default, null, failure);
}

/// <summary>
/// Compiles a single-table Access SQL query definition into the exact <see cref="QueryFamily"/> and encounter-ordered
/// <see cref="QueryRow"/> sequence that ACE writes to <c>MSysQueries</c> (II-06 §8; qualified.md <c>R-CAT-1 CAT-Q r-q39</c>;
/// <c>evidence/r-q39-querydef-bytes</c>). Reuses <see cref="SqlParser"/>, <see cref="ActionParser"/>, and
/// <see cref="DdlParser"/> without binding table or column names (<c>r-cat-1b/qd-create-invalid-sql</c>,
/// <c>r-dao-1-err-1/draft-querydef</c>: missing tables and columns succeed at create time; syntax errors fail 3129, 3142,
/// or 3075). Every shape not decided by <c>r-q39</c> is refused by name.
/// </summary>
public static class QueryDefinitionCompiler
{
    private const short TypeMakeTable = 2;
    private const short TypeAppend = 3;
    private const short TypeUpdate = 4;
    private const short TypeDelete = 5;
    private const short TypeCrosstab = 6;
    private const short TypeDataDefinition = 7;
    private const short TypePassThrough = 8;
    private const short TypeUnion = 9;

    private const short OptionStar = 0x0001;
    private const short OptionDistinct = 0x0002;
    private const short OptionOwnerAccess = 0x0004;
    private const short OptionDistinctRow = 0x0008;
    private const short OptionTop = 0x0010;
    private const short OptionPercent = 0x0020;
    private const short JoinInnerFlag = 1;
    private const short JoinLeftFlag = 2;
    private const short JoinRightFlag = 3;
    private const short OptionUnionDistinct = 0x0003;
    private const short OptionUnionAll = 0x0001;

    private const short AppendValuesFlag = unchecked((short)0x8000);
    private const short CrosstabPivotFlag = 1;
    private const short CrosstabGroupFlag = 2;

    /// <summary>
    /// Compile <paramref name="sql"/> (and optional pass-through <paramref name="connect"/>) into <c>MSysQueries</c> rows.
    /// When <paramref name="isAdoDdl"/> is true (ADO <c>CREATE VIEW</c> / <c>CREATE PROCEDURE</c>,
    /// <c>r-q50-jk44-ddl-vis/ddl-view-create-drop-*</c>, <c>ddl-proc-create-exec-drop-*</c>), the <c>Start (0x00)</c> row
    /// carries <c>Flag = 1</c> instead of DAO's <c>Flag = 0</c>.
    /// </summary>
    public static QueryDefinitionCompilation Compile(string sql, string? connect = null, bool isAdoDdl = false, bool allowOwnerAccess = false)
    {
        if (!string.IsNullOrEmpty(connect))
        {
            return CompilePassThrough(sql, connect);
        }
        if (string.IsNullOrWhiteSpace(sql))
        {
            // r-cat-1b/qd-create-invalid-sql call 37: CreateQueryDef("QEmptySql", "") -> 3129.
            return QueryDefinitionCompilation.Fail(SqlFailure.Ace(SqlPhase.Parse, 3129, SqlParser.InvalidStatement));
        }

        short startFlag = isAdoDdl ? (short)1 : (short)0;
        string lead = LeadKeyword(sql);
        if (lead.Equals("SELECT", StringComparison.OrdinalIgnoreCase) || lead == "(")
        {
            return CompileSelectOrUnion(sql, startFlag);
        }
        if (lead.Equals("UPDATE", StringComparison.OrdinalIgnoreCase)
            || lead.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
            || lead.Equals("INSERT", StringComparison.OrdinalIgnoreCase))
        {
            return CompileAction(sql, startFlag);
        }
        if (lead.Equals("TRANSFORM", StringComparison.OrdinalIgnoreCase))
        {
            return CompileCrosstab(sql, startFlag);
        }
        if (lead.Equals("CREATE", StringComparison.OrdinalIgnoreCase)
            || lead.Equals("ALTER", StringComparison.OrdinalIgnoreCase)
            || lead.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            return CompileDdl(sql);
        }
        if (lead.Equals("GRANT", StringComparison.OrdinalIgnoreCase)
            || lead.Equals("REVOKE", StringComparison.OrdinalIgnoreCase))
        {
            return Open("NotModelled.QueryDefDdlStatement", $"CreateQueryDef of DDL statement starting with '{lead}' (only CREATE TABLE, DROP TABLE, and ALTER TABLE are recorded in r-q39/ddl-accdb and r-def-expr-sql/sql-querydef-create-texts)");
        }
        if (lead.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase))
        {
            return Open("NotModelled.QueryDefProcedure", "CreateQueryDef of a PROCEDURE statement (not recorded in r-q39)");
        }
        // r-cat-1b/qd-create-invalid-sql call 4 ("SELEC ID FROM T;"), r-dao-1-err-1/draft-querydef call 27 ("SELEC ID FROM T"): 3129.
        return QueryDefinitionCompilation.Fail(SqlFailure.Ace(SqlPhase.Parse, 3129, SqlParser.InvalidStatement));
    }

    /// <summary>
    /// Classify the <see cref="QueryFamily"/> of a temporary QueryDef (<c>CreateQueryDef("", sql)</c>) without imposing
    /// saved-query byte-layout restrictions (temporary QueryDefs write no bytes and answer SQL, Type, Parameters,
    /// OpenRecordset and Execute directly over the statement).
    /// </summary>
    public static QueryFamily? ClassifyFamily(string sql, string? connect = null)
    {
        if (!string.IsNullOrEmpty(connect))
        {
            return QueryFamily.PassThrough;
        }
        if (string.IsNullOrWhiteSpace(sql))
        {
            return QueryFamily.Select;
        }
        string lead = LeadKeyword(sql);
        if (lead.Equals("SELECT", StringComparison.OrdinalIgnoreCase) || lead == "(")
        {
            using SelectSyntax? parsed = SqlParser.ParseForDefinition(sql, out _);
            if (parsed is null)
            {
                return QueryFamily.Select;
            }
            if (parsed.IsUnion)
            {
                return QueryFamily.Union;
            }
            return parsed.IntoTarget is not null ? QueryFamily.MakeTable : QueryFamily.Select;
        }
        if (lead.Equals("UPDATE", StringComparison.OrdinalIgnoreCase))
        {
            return QueryFamily.Update;
        }
        if (lead.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return QueryFamily.Delete;
        }
        if (lead.Equals("INSERT", StringComparison.OrdinalIgnoreCase))
        {
            return QueryFamily.Append;
        }
        if (lead.Equals("TRANSFORM", StringComparison.OrdinalIgnoreCase))
        {
            return QueryFamily.Crosstab;
        }
        if (lead.Equals("CREATE", StringComparison.OrdinalIgnoreCase)
            || lead.Equals("ALTER", StringComparison.OrdinalIgnoreCase)
            || lead.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            return QueryFamily.DataDefinition;
        }
        return null;
    }

    private static QueryDefinitionCompilation CompilePassThrough(string sql, string connect)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return Open("NotModelled.PassThroughEmptySql", "CreateQueryDef of a pass-through query with empty SQL (r-q39/passthrough-accdb records non-empty SQL)");
        }
        // r-q39-querydef-bytes/passthrough-accdb: [0x00, 0xFF, 0x01(Flag=8, Name1=connect, Expression=sql)].
        var b = new RowBuilder();
        b.Add(QueryAttributes.Type, flag: TypePassThrough, name1: connect, expression: sql);
        return QueryDefinitionCompilation.Ok(QueryFamily.PassThrough, b.Build());
    }

    private static QueryDefinitionCompilation CompileSelectOrUnion(string sql, short startFlag = 0)
    {
        using SelectSyntax? select = SqlParser.ParseForDefinition(sql, out SqlFailure? failure);
        if (select is null)
        {
            return QueryDefinitionCompilation.Fail(failure!);
        }
        if (select.WithOwnerAccess && (select.IsUnion || select.IntoTarget is not null))
        {
            return Open("NotModelled.QueryDefOwnerAccess", "CreateQueryDef combining WITH OWNERACCESS OPTION with UNION or SELECT INTO (only plain SELECT WITH OWNERACCESS OPTION is recorded in r-q-expr-sql/act-owneraccess-routes and r-q50-jk44-ddl-vis/ddl-view-create-drop-*)");
        }
        if (select.IsUnion)
        {
            return CompileUnion(select, startFlag);
        }
        if (select.IntoTarget is not null)
        {
            return CompileSelectInto(select, startFlag);
        }
        return CompileSelect(select, startFlag);
    }

    private static QueryDefinitionCompilation CompileSelect(SelectSyntax select, short startFlag = 0)
    {
        // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 calls 11-14, 70[2] QHavingNoGroup):
        // DAO CreateQueryDef of SELECT ... FROM T HAVING ... without GROUP BY emits Attribute=0x0A (Having) with zero
        // GroupBy rows. ADO DDL (startFlag != 0) remains refused.
        if (select.Having is not null && select.GroupBy.Count == 0 && startFlag != 0)
        {
            return Open("NotModelled.QueryDefHaving", "CreateQueryDef with HAVING without GROUP BY in ADO DDL (only DAO ACCDB is recorded in evidence/r-q114-engine-edges/querydef-complex-shapes-accdb)");
        }
        bool isBareStar = select.Items is [{ Star: true, StarSource: null }];
        if (ValidateParameters(select.Parameters, allowBigIntAndDateTime2: startFlag == 0, allowValue: startFlag == 0 && !isBareStar, allowFormPath: startFlag == 0 && !isBareStar) is { } paramRefusal)
        {
            return paramRefusal;
        }

        string src = select.Source;
        if (isBareStar)
        {
            bool hasUnrecordedStarParams = select.Parameters.Count > 0
                && (startFlag != 0
                    || select.Where is null
                    || select.Parameters.Count != 1
                    || select.Parameters[0].DaoType is not (NativeTypes.Long or NativeTypes.Currency)
                    || select.Parameters[0].FieldType != select.Parameters[0].DaoType
                    || select.Parameters[0].TextSize is not null);
            if (select.Predicate != SelectPredicate.All
                || select.Top is not null
                || select.GroupBy.Count > 0
                || select.Having is not null
                || hasUnrecordedStarParams
                || select.OrderBy.Count > 0
                || select.WithOwnerAccess)
            {
                return Open("NotModelled.QueryDefStarWithClauses", "CreateQueryDef of SELECT * with DISTINCT/TOP/GROUP BY/HAVING/ORDER BY/WITH OWNERACCESS OPTION or unrecorded PARAMETERS shape (only DAO SELECT * FROM T [WHERE ...] and single Long/Currency PARAMETERS ...; SELECT * FROM T WHERE ... are recorded in r-q39/select-star-*, r-fix-wire-ado/create-ado5, r-fmt-1/create-*-querydef, r-fmt-2-pres-1/create-pres*-accdb, and r-cplx-rebuild/create-rb-rich-*)");
            }
            if (ValidateSingleSource(select, out string? starTable) is { } starSourceRefusal)
            {
                return starSourceRefusal;
            }
            // r-q39-querydef-bytes/select-star-accdb/mdb: [0x00, 0xFF, 0x05(Name1=T), 0x03(Flag=1)].
            // r-fix-wire-ado/create-ado5 QEmpty (`SELECT * FROM K WHERE 1=0;`): [0x00, 0xFF, 0x05(Name1=K), 0x08(Expr), 0x03(Flag=1)].
            // r-cplx-rebuild/create-rb-rich-accdb (pg 55 slots 0..5), create-rb-rich-mdb (pg 32 slots 0..5),
            // r-fmt-1/create-accdb-querydef (pg 46 slots 6..11), create-mdb-querydef (pg 23 slots 6..11),
            // r-fmt-2-pres-1/create-pres-accdb: [0x00, 0xFF, 0x02(Parameter)*, 0x05(Name1=T), 0x08(Expr), 0x03(Flag=1)].
            var sb = new RowBuilder(startFlag);
            EmitParameters(sb, select.Parameters);
            sb.Add(QueryAttributes.Source, name1: starTable);
            if (select.Where is { } starWhere)
            {
                sb.Add(QueryAttributes.Where, expression: starWhere.Text(src));
            }
            sb.Add(QueryAttributes.Options, flag: OptionStar);
            return QueryDefinitionCompilation.Ok(QueryFamily.Select, sb.Build());
        }

        bool hasMixedStar = select.Items.Any(static i => i.Star);
        bool hasBareStarInMixed = false;
        if (hasMixedStar)
        {
            // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
            // (b7e897c326.a1 qTableStarPlusStar: SELECT T.*, * FROM T [ORDER BY ...]) and
            // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 calls 19-30, 70[5..7]:
            // QMixedStarJoin SELECT T1.*, T2.B FROM T1 INNER JOIN T2 ON ...,
            // QMixedStarExpr SELECT *, ID + 1 AS X FROM T1 -> Output(ID+1 AS X) + Options(Flag=1),
            // QMixedStarWhere SELECT T1.*, * FROM T1 WHERE ID > 0 -> Output(T1.*) + Where + Options(Flag=1)).
            if (startFlag != 0
                || select.Parameters.Count > 0
                || select.Predicate != SelectPredicate.All
                || select.Top is not null
                || select.GroupBy.Count > 0
                || select.Having is not null
                || select.WithOwnerAccess)
            {
                return Open("NotModelled.QueryDefMixedStar", "CreateQueryDef with table.* or mixed * and DISTINCT/TOP/GROUP BY/HAVING/PARAMETERS/WITH OWNERACCESS or ADO DDL (only plain DAO ACCDB mixed-star SELECT [WHERE/ORDER BY] is recorded in r-q84 and r-q114)");
            }
            int bareStarCount = 0;
            int tableStarCount = 0;
            int nonStarCount = 0;
            bool bareStarBeforeTableStar = false;
            foreach (SelectItem item in select.Items)
            {
                if (item.Star && item.StarSource is null)
                {
                    bareStarCount++;
                    if (tableStarCount == 0)
                    {
                        bareStarBeforeTableStar = true;
                    }
                }
                else if (item.Star && item.StarSource is not null)
                {
                    tableStarCount++;
                }
                else
                {
                    nonStarCount++;
                }
            }
            // Keep unrecorded shapes refused:
            // - multiple bare *, standalone `SELECT T.*` with no other outputs, `SELECT *, T.*` (bare * before T.*),
            //   or `SELECT col, *` where bare * follows non-star expressions without table.*.
            bool admittedTableStarPlusBareStar = tableStarCount == 1 && bareStarCount == 1 && nonStarCount == 0 && !bareStarBeforeTableStar;
            bool admittedBareStarPlusExpr = bareStarCount == 1 && tableStarCount == 0 && nonStarCount >= 1 && select.Items[0].Star && select.Items[0].StarSource is null;
            bool admittedTableStarPlusExpr = tableStarCount >= 1 && bareStarCount == 0 && nonStarCount >= 1;
            if (!admittedTableStarPlusBareStar && !admittedBareStarPlusExpr && !admittedTableStarPlusExpr)
            {
                return Open("NotModelled.QueryDefMixedStar", "CreateQueryDef mixed-star projection shape is not recorded in r-q84 or r-q114");
            }
            hasBareStarInMixed = bareStarCount == 1;
        }
        if (select.WithOwnerAccess
            && (select.Predicate != SelectPredicate.All
                || select.Top is not null
                || select.Parameters.Count > 0
                || select.Where is not null
                || select.GroupBy.Count > 0
                || select.Having is not null
                || select.From.Count != 1
                || select.From[0] is not NamedSource))
        {
            return Open("NotModelled.QueryDefOwnerAccess", "CreateQueryDef combining WITH OWNERACCESS OPTION with other clauses, multiple sources, derived table, or JOIN (only plain single-table SELECT [ORDER BY] WITH OWNERACCESS OPTION is observed in r-q50-jk44-ddl-vis/ddl-view-create-drop-* and r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb)");
        }
        bool allowZeroSources = startFlag == 0
            && select.From.Count == 0
            && select.Parameters.Count == 0
            && select.Where is null
            && select.GroupBy.Count == 0
            && select.Having is null
            && select.OrderBy.Count == 0
            && select.Predicate == SelectPredicate.All
            && select.Top is null
            && !select.WithOwnerAccess
            && select.Items is [{ Alias: null, Star: false }];
        bool allowDerivedInJoin = startFlag == 0
            && select.Parameters.Count == 0
            && select.Predicate == SelectPredicate.All
            && select.Top is null
            && select.GroupBy.Count == 0
            && select.Having is null
            && !select.WithOwnerAccess
            && select.From is
            [
                JoinSource
            {
                Kind: JoinKind.Inner,
                Left: SubquerySource or NamedSource,
                Right: SubquerySource or NamedSource,
            }
            ];
        if (ValidateFrom(select, out List<QuerySourceSpec> sources, out List<QueryJoinSpec> joins, allowCommaAndDerived: true, allowMultiPredicateInnerJoin: startFlag == 0, allowZeroSources: allowZeroSources, allowNonUnionDerived: startFlag == 0, allowDerivedInJoin: allowDerivedInJoin) is { } fromRefusal)
        {
            return fromRefusal;
        }
        if (hasMixedStar)
        {
            foreach (SelectItem item in select.Items)
            {
                if (item.Star && item.StarSource is { } starQual)
                {
                    if (ValidatePlainIdentifier(starQual, "table.* qualifier") is { } starQualRefusal)
                    {
                        return starQualRefusal;
                    }
                    if (!sources.Any(s => string.Equals(s.Alias ?? s.Name, starQual, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Open("NotModelled.QueryDefMixedStar", $"CreateQueryDef table.* qualifier '{starQual}' does not match any FROM source");
                    }
                }
            }
            if (hasBareStarInMixed && joins.Count > 0)
            {
                return Open("NotModelled.QueryDefJoin", "CreateQueryDef with bare * and further outputs over a JOIN is not recorded");
            }
            if (hasBareStarInMixed && (sources.Count != 1 || sources[0].Name is null || sources[0].Alias is not null))
            {
                return Open("NotModelled.QueryDefMixedStar", "CreateQueryDef with bare * and further outputs over multiple, aliased, or derived sources is not recorded");
            }
        }

        var b = new RowBuilder(startFlag);
        EmitParameters(b, select.Parameters);
        foreach (SelectItem item in select.Items)
        {
            if (item.Star)
            {
                if (item.StarSource is { } starQual)
                {
                    b.Add(QueryAttributes.Output, flag: 0, expression: $"{starQual}.*");
                }
                continue;
            }
            if (ValidatePlainIdentifier(item.Alias, "output alias") is { } aliasRefusal)
            {
                return aliasRefusal;
            }
            b.Add(QueryAttributes.Output, flag: 0, name1: item.Alias, expression: item.Expression!.Text(src));
        }
        EmitFrom(b, sources, joins);
        if (select.Where is { } where)
        {
            b.Add(QueryAttributes.Where, expression: where.Text(src));
        }
        foreach (Fragment group in select.GroupBy)
        {
            // r-cat-1/querydefs QGroup & r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1 QGroupMulti):
            // GroupBy(0x09, Flag=0, Expression) in encounter order followed by optional Having(0x0A).
            b.Add(QueryAttributes.GroupBy, flag: 0, expression: group.Text(src));
        }
        if (select.Having is { } having)
        {
            b.Add(QueryAttributes.Having, expression: having.Text(src));
        }
        foreach (OrderItem order in select.OrderBy)
        {
            // r-q39-querydef-bytes/select-where-order-accdb/mdb: DESC stores Name1 = "d", ASC stores Name1 = null.
            b.Add(QueryAttributes.OrderBy, name1: order.Descending ? "d" : null, expression: order.Expression.Text(src));
        }
        if (hasBareStarInMixed)
        {
            b.Add(QueryAttributes.Options, flag: OptionStar);
            return QueryDefinitionCompilation.Ok(QueryFamily.Select, b.Build());
        }
        if (select.WithOwnerAccess)
        {
            // r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb V2 &
            // evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1 QOwner):
            // Options(0x03, Flag=0x0004) follows OrderBy(0x0B), last in MSysQueries.
            b.Add(QueryAttributes.Options, flag: OptionOwnerAccess);
        }
        if (select.Predicate == SelectPredicate.Distinct && select.Top is not null)
        {
            return Open("NotModelled.QueryDefPredicateWithTop", "CreateQueryDef combining DISTINCT with TOP (only DISTINCTROW TOP n is recorded in r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb)");
        }
        if (select.Predicate == SelectPredicate.DistinctRow && select.Top is { Percent: true })
        {
            return Open("NotModelled.QueryDefPredicateWithTop", "CreateQueryDef combining DISTINCTROW with TOP ... PERCENT (only non-PERCENT DISTINCTROW TOP n is recorded in r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb)");
        }
        if (select.Predicate == SelectPredicate.Distinct)
        {
            // r-cat-1/querydefs QDistinct (`SELECT DISTINCT A FROM T;`): Options(0x03, Flag=2) last.
            b.Add(QueryAttributes.Options, flag: OptionDistinct);
        }
        else if (select.Predicate == SelectPredicate.DistinctRow && select.Top is { } distinctRowTop)
        {
            // r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb (r-q73-q3.a1 QGroupTop):
            // `SELECT DISTINCTROW TOP 5 ...`: single Options(0x03, Flag=0x0018, Name1=count) last.
            b.Add(QueryAttributes.Options, flag: (short)(OptionDistinctRow | OptionTop), name1: distinctRowTop.Text);
        }
        else if (select.Predicate == SelectPredicate.DistinctRow)
        {
            // r-cat-1/querydefs QDistinctRow (`SELECT DISTINCTROW T.A FROM T INNER JOIN U ...;`): Options(0x03, Flag=8) last.
            b.Add(QueryAttributes.Options, flag: OptionDistinctRow);
        }
        else if (select.Top is { } top)
        {
            // r-cat-1/querydefs QTop (`TOP 2`), QTopPercent (`TOP 50 PERCENT`): Options(0x03, Flag=0x10|0x20, Name1=count) last.
            short topFlags = (short)(OptionTop | (top.Percent ? OptionPercent : 0));
            b.Add(QueryAttributes.Options, flag: topFlags, name1: top.Text);
        }
        return QueryDefinitionCompilation.Ok(QueryFamily.Select, b.Build());
    }

    private readonly record struct QuerySourceSpec(string? Name, string? Alias, string? Expression = null);

    private readonly record struct QueryJoinSpec(short Flag, string LeftKey, string RightKey, string On);

    private static QueryDefinitionCompilation? ValidateFrom(
        SelectSyntax select,
        out List<QuerySourceSpec> sources,
        out List<QueryJoinSpec> joins,
        bool allowCommaAndDerived = false,
        bool allowMultiPredicateInnerJoin = false,
        bool allowZeroSources = false,
        bool allowNonUnionDerived = false,
        bool allowDerivedInJoin = false)
    {
        sources = [];
        joins = [];
        if (select.From.Count == 0)
        {
            // evidence/r-def-expr-sql/sql-querydef-create-texts (de3cc11c88.a1 call 114 Q21):
            // plain FROM-less DAO SELECT (`SELECT 1`) emits [Start(0), End, Output(0, Expr)*] with no Source rows.
            return allowZeroSources ? null : Open("NotModelled.QueryDefMultipleSources", "CreateQueryDef with 0 FROM sources");
        }
        if (select.From.Count > 1)
        {
            if (allowCommaAndDerived && select.From.All(static s => s is NamedSource))
            {
                // evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb (f35ce21199.a1 qCommaReserved):
                // comma-joined named FROM sources emit Attribute=5 (Source) rows in encounter order with no Attribute=7 (Join) rows.
                foreach (SourceSyntax s in select.From)
                {
                    if (CollectFromNode(s, select.Source, sources, joins, out _, allowDerived: false) is { } itemRefusal)
                    {
                        return itemRefusal;
                    }
                }
                return null;
            }
            return Open("NotModelled.QueryDefMultipleSources", $"CreateQueryDef with {select.From.Count} FROM sources (only one source, JOIN tree, or comma list of named tables is modelled)");
        }
        return CollectFromNode(
            select.From[0],
            select.Source,
            sources,
            joins,
            out _,
            allowDerived: allowCommaAndDerived,
            allowNonUnionDerived: allowNonUnionDerived,
            allowDerivedInJoin: allowDerivedInJoin,
            allowMultiPredicateInnerJoin: allowMultiPredicateInnerJoin,
            allowDelimitedSourceName: select.From[0] is NamedSource { Alias: null });
    }

    private static QueryDefinitionCompilation? CollectFromNode(
        SourceSyntax node,
        string sourceText,
        List<QuerySourceSpec> sources,
        List<QueryJoinSpec> joins,
        out List<string> keys,
        bool allowDerived = false,
        bool allowNonUnionDerived = false,
        bool allowDerivedInJoin = false,
        bool allowMultiPredicateInnerJoin = false,
        bool allowDelimitedSourceName = false)
    {
        keys = [];
        switch (node)
        {
            case NamedSource named:
                if (named.ExternalConnect is not null)
                {
                    return Open("NotModelled.QueryDefExternalSource", "CreateQueryDef with external connect string on FROM source");
                }
                if ((allowDelimitedSourceName && named.Alias is null
                        ? ValidateStoredIdentifier(named.Name, "FROM source")
                        : ValidatePlainIdentifier(named.Name, "FROM source")) is { } nameRefusal)
                {
                    return nameRefusal;
                }
                if (ValidatePlainIdentifier(named.Alias, "FROM alias") is { } aliasRefusal)
                {
                    return aliasRefusal;
                }
                sources.Add(new QuerySourceSpec(named.Name, named.Alias));
                keys.Add(named.ScopeName);
                return null;

            case JoinSource join:
                bool derivedChild = allowDerivedInJoin && join.Kind == JoinKind.Inner;
                if (CollectFromNode(join.Left, sourceText, sources, joins, out List<string> leftKeys, allowDerived: derivedChild, allowNonUnionDerived: derivedChild && allowNonUnionDerived) is { } leftFailure)
                {
                    return leftFailure;
                }
                if (CollectFromNode(join.Right, sourceText, sources, joins, out List<string> rightKeys, allowDerived: derivedChild, allowNonUnionDerived: derivedChild && allowNonUnionDerived) is { } rightFailure)
                {
                    return rightFailure;
                }
                if (join.Kind == JoinKind.Inner)
                {
                    if (HasNestedNonDirectOuterJoin(join.Left) || HasNestedNonDirectOuterJoin(join.Right))
                    {
                        return Open("NotModelled.QueryDefJoin", "CreateQueryDef of INNER JOIN over a non-direct outer join is not recorded");
                    }
                    // evidence/r-q84-ready-gate/sql-inner-over-chained-left-join-and-qdef-right-join-accdb (4cd1e8028b.a1 calls 28, 30, 31):
                    // INNER JOIN referencing the Null-extended (right) side of a direct LEFT JOIN operand fails DAO 3296
                    // ("JOIN expression not supported.") in CreateQueryDef; referencing the preserved (left) side is admitted.
                    if (CheckInnerOverDirectOuterOperand(join.Left, join.On.Syntax.Root) is { } leftInnerCheck)
                    {
                        return leftInnerCheck;
                    }
                    if (CheckInnerOverDirectOuterOperand(join.Right, join.On.Syntax.Root) is { } rightInnerCheck)
                    {
                        return rightInnerCheck;
                    }
                }
                string? leftKey = join.Left is NamedSource lNamed
                    ? lNamed.ScopeName
                    : join.Left is SubquerySource { Alias: { } lSubAlias }
                        ? lSubAlias
                        : FindEndpointKey(join.On.Syntax.Root, leftKeys);
                string? rightKey = join.Right is NamedSource rNamed
                    ? rNamed.ScopeName
                    : join.Right is SubquerySource { Alias: { } rSubAlias }
                        ? rSubAlias
                        : FindEndpointKey(join.On.Syntax.Root, rightKeys);
                if (leftKey is null || rightKey is null)
                {
                    return Open("NotModelled.QueryDefJoin", "CreateQueryDef nested JOIN whose ON clause does not identify the joined side by qualifier");
                }
                short joinFlag = join.Kind switch
                {
                    JoinKind.Inner => JoinInnerFlag,
                    JoinKind.Left => JoinLeftFlag,
                    _ => JoinRightFlag,
                };
                if (join.On.Syntax.Root is
                    {
                        Kind: CalcDb.Expressions.SyntaxKind.Binary,
                        Operation: CalcDb.Values.Scalar.ScalarOperation.And or CalcDb.Values.Scalar.ScalarOperation.Or,
                    } compoundOn)
                {
                    // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
                    // (b7e897c326.a1 qDiamondJoin): 2-predicate equality INNER JOIN ON (A.x = B.x) AND (A.y = B.y)
                    // emits two Attribute=7 (Join) rows in encounter order with outer parentheses stripped.
                    if (allowMultiPredicateInnerJoin
                        && join.Kind == JoinKind.Inner
                        && join.Left is NamedSource { Alias: null }
                        && join.Right is NamedSource { Alias: null }
                        && TrySplitTwoEqualityJoinConjuncts(join.On, compoundOn, sourceText, leftKey, rightKey, out string leftExpr, out string rightExpr))
                    {
                        joins.Add(new QueryJoinSpec(JoinInnerFlag, leftKey, rightKey, leftExpr));
                        joins.Add(new QueryJoinSpec(JoinInnerFlag, leftKey, rightKey, rightExpr));
                    }
                    else
                    {
                        return Open("NotModelled.QueryDefJoin", "CreateQueryDef JOIN with compound ON clause other than two-predicate equality INNER JOIN (only two-predicate INNER JOIN ON (A.x = B.x) AND (A.y = B.y) is recorded in evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb)");
                    }
                }
                else
                {
                    joins.Add(new QueryJoinSpec(joinFlag, leftKey, rightKey, join.On.Text(sourceText)));
                }
                keys.AddRange(leftKeys);
                keys.AddRange(rightKeys);
                return null;

            case SubquerySource sub:
                if (allowDerived
                    && !sub.IsBracketDot
                    && sub.Alias is { } subAlias
                    && sub.InnerStart < sub.InnerEnd
                    && (sub.Query.IsUnion || allowNonUnionDerived)
                    && sub.Query.Parameters.Count == 0
                    && !sub.Query.WithOwnerAccess)
                {
                    if (ValidatePlainIdentifier(subAlias, "FROM alias") is { } subAliasRefusal)
                    {
                        return subAliasRefusal;
                    }
                    // evidence/r-q81-ready-gate/createquerydef-aliased-join-and-derived-from-accdb (f35ce21199.a1 qDerivedUnion)
                    // and evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 calls 31-38, 70[8..9]
                    // QSubqFrom, QSubqJoined): aliased parenthesized derived-table FROM stores Attribute=5 (Source) with
                    // Name1=null, Name2=alias, Expression=inner SQL.
                    string innerSql = sourceText[sub.InnerStart..sub.InnerEnd].Trim();
                    sources.Add(new QuerySourceSpec(Name: null, Alias: subAlias, Expression: innerSql));
                    keys.Add(subAlias);
                    return null;
                }
                return Open("NotModelled.QueryDefSubquery", "CreateQueryDef with an unaliased, bracket-dot, or unrecorded subquery in FROM (only aliased parenthesized derived-table FROM is recorded in r-q81 and r-q114)");

            default:
                return Open("NotModelled.QueryDefSource", "CreateQueryDef with an unrecorded FROM source shape");
        }
    }

    private static bool HasAnyOuterJoin(SourceSyntax node) =>
        node is JoinSource j && (j.Kind != JoinKind.Inner || HasAnyOuterJoin(j.Left) || HasAnyOuterJoin(j.Right));

    private static bool HasNestedNonDirectOuterJoin(SourceSyntax operand) =>
        operand is JoinSource j && (HasAnyOuterJoin(j.Left) || HasAnyOuterJoin(j.Right));

    private static QueryDefinitionCompilation? CheckInnerOverDirectOuterOperand(SourceSyntax operand, CalcDb.Expressions.SyntaxNode? onRoot)
    {
        if (operand is not JoinSource { Kind: not JoinKind.Inner } outer)
        {
            return null;
        }
        if (outer.Kind == JoinKind.Right)
        {
            return Open("NotModelled.QueryDefJoin", "CreateQueryDef of INNER JOIN over a RIGHT JOIN is not recorded");
        }
        var nullableKeys = new List<string>();
        CollectScopeKeys(outer.Right, nullableKeys);
        return OnReferencesAnyQualifier(onRoot, nullableKeys)
            ? QueryDefinitionCompilation.Fail(SqlFailure.Ace(SqlPhase.Bind, 3296, "JOIN expression not supported."))
            : null;
    }

    private static void CollectScopeKeys(SourceSyntax node, List<string> keys)
    {
        switch (node)
        {
            case NamedSource named:
                keys.Add(named.ScopeName);
                break;
            case JoinSource join:
                CollectScopeKeys(join.Left, keys);
                CollectScopeKeys(join.Right, keys);
                break;
            case SubquerySource { Alias: { } alias }:
                keys.Add(alias);
                break;
        }
    }

    private static bool OnReferencesAnyQualifier(CalcDb.Expressions.SyntaxNode? root, List<string> candidateKeys) =>
        FindEndpointKey(root, candidateKeys) is not null;

    private static string? FindEndpointKey(CalcDb.Expressions.SyntaxNode? root, List<string> candidateKeys)
    {
        if (root is null)
        {
            return null;
        }
        foreach (CalcDb.Expressions.SyntaxNode cur in BoundSelect.Walk(root))
        {
            if (cur.Kind == CalcDb.Expressions.SyntaxKind.Name && cur.Text is { } name)
            {
                int dot = name.IndexOf('.');
                if (dot > 0)
                {
                    string q = name[..dot];
                    if (q.Length >= 2 && q[0] == '[' && q[^1] == ']')
                    {
                        q = q[1..^1];
                    }
                    foreach (string k in candidateKeys)
                    {
                        if (string.Equals(q, k, StringComparison.OrdinalIgnoreCase))
                        {
                            return k;
                        }
                    }
                }
            }
        }
        return null;
    }

    private static void EmitFrom(RowBuilder b, List<QuerySourceSpec> sources, List<QueryJoinSpec> joins)
    {
        foreach (QueryJoinSpec j in joins)
        {
            b.Add(QueryAttributes.Join, flag: j.Flag, name1: j.LeftKey, name2: j.RightKey, expression: j.On);
        }
        foreach (QuerySourceSpec s in sources)
        {
            b.Add(QueryAttributes.Source, name1: s.Name, name2: s.Alias, expression: s.Expression);
        }
    }

    private static bool TrySplitTwoEqualityJoinConjuncts(
        Fragment onFragment,
        CalcDb.Expressions.SyntaxNode compoundOn,
        string sourceText,
        string leftKey,
        string rightKey,
        out string leftExpr,
        out string rightExpr)
    {
        leftExpr = "";
        rightExpr = "";
        if (compoundOn.Operation != CalcDb.Values.Scalar.ScalarOperation.And
            || !IsQualifiedEqualityBetween(compoundOn.Left, leftKey, rightKey)
            || !IsQualifiedEqualityBetween(compoundOn.Right, leftKey, rightKey))
        {
            return false;
        }
        StripOuterParenBounds(sourceText, onFragment.Start, onFragment.End, out int innerStart, out int innerEnd);
        int andOffset = compoundOn.Offset;
        if (andOffset <= innerStart || andOffset + 3 >= innerEnd)
        {
            return false;
        }
        ReadOnlySpan<char> leftSpan = StripBalancedOuterParens(sourceText.AsSpan(innerStart, andOffset - innerStart));
        ReadOnlySpan<char> rightSpan = StripBalancedOuterParens(sourceText.AsSpan(andOffset + 3, innerEnd - (andOffset + 3)));
        if (leftSpan.IsEmpty || rightSpan.IsEmpty)
        {
            return false;
        }
        leftExpr = leftSpan.ToString();
        rightExpr = rightSpan.ToString();
        return true;
    }

    private static bool IsQualifiedEqualityBetween(CalcDb.Expressions.SyntaxNode? node, string leftKey, string rightKey) =>
        node is
        {
            Kind: CalcDb.Expressions.SyntaxKind.Binary,
            Operation: CalcDb.Values.Scalar.ScalarOperation.Equal,
            Left: { Kind: CalcDb.Expressions.SyntaxKind.Name, Text: { } leftName },
            Right: { Kind: CalcDb.Expressions.SyntaxKind.Name, Text: { } rightName },
        }
        && HasQualifier(leftName, leftKey)
        && HasQualifier(rightName, rightKey);

    private static bool HasQualifier(string qualifiedName, string expectedQualifier)
    {
        int dot = -1;
        bool inBracket = false;
        for (int i = 0; i < qualifiedName.Length; i++)
        {
            char c = qualifiedName[i];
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
                if (dot >= 0)
                {
                    // Reject 3+ part names such as MVF Table.Column.Value.
                    return false;
                }
                dot = i;
            }
        }
        if (dot <= 0 || dot >= qualifiedName.Length - 1)
        {
            return false;
        }
        string q = qualifiedName[..dot];
        if (q.Length >= 2 && q[0] == '[' && q[^1] == ']')
        {
            q = q[1..^1];
        }
        return string.Equals(q, expectedQualifier, StringComparison.OrdinalIgnoreCase);
    }

    private static void StripOuterParenBounds(string source, int start, int end, out int innerStart, out int innerEnd)
    {
        innerStart = start;
        innerEnd = end;
        while (innerStart < innerEnd && char.IsWhiteSpace(source[innerStart]))
        {
            innerStart++;
        }
        while (innerEnd > innerStart && char.IsWhiteSpace(source[innerEnd - 1]))
        {
            innerEnd--;
        }
        while (innerEnd - innerStart >= 2 && source[innerStart] == '(' && source[innerEnd - 1] == ')')
        {
            if (!WrapsEntireSpan(source.AsSpan(innerStart, innerEnd - innerStart)))
            {
                break;
            }
            innerStart++;
            innerEnd--;
            while (innerStart < innerEnd && char.IsWhiteSpace(source[innerStart]))
            {
                innerStart++;
            }
            while (innerEnd > innerStart && char.IsWhiteSpace(source[innerEnd - 1]))
            {
                innerEnd--;
            }
        }
    }

    private static ReadOnlySpan<char> StripBalancedOuterParens(ReadOnlySpan<char> span)
    {
        span = span.Trim();
        while (span.Length >= 2 && span[0] == '(' && span[^1] == ')' && WrapsEntireSpan(span))
        {
            span = span[1..^1].Trim();
        }
        return span;
    }

    private static bool WrapsEntireSpan(ReadOnlySpan<char> span)
    {
        int depth = 0;
        bool inSingle = false;
        bool inDouble = false;
        bool inBracket = false;
        for (int i = 0; i < span.Length - 1; i++)
        {
            char c = span[i];
            if (inSingle)
            {
                if (c == '\'')
                {
                    inSingle = false;
                }
                continue;
            }
            if (inDouble)
            {
                if (c == '"')
                {
                    inDouble = false;
                }
                continue;
            }
            if (inBracket)
            {
                if (c == ']')
                {
                    inBracket = false;
                }
                continue;
            }
            if (c == '\'')
            {
                inSingle = true;
                continue;
            }
            if (c == '"')
            {
                inDouble = true;
                continue;
            }
            if (c == '[')
            {
                inBracket = true;
                continue;
            }
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return false;
                }
            }
        }
        return depth == 1;
    }

    private static QueryDefinitionCompilation CompileSelectInto(SelectSyntax select, short startFlag = 0)
    {
        if (select.Parameters.Count > 0)
        {
            return Open("NotModelled.QueryDefActionParameters", "CreateQueryDef of SELECT INTO with PARAMETERS (undecided in r-q39)");
        }
        if (select.Predicate != SelectPredicate.All || select.Top is not null || select.GroupBy.Count > 0 || select.Having is not null || select.OrderBy.Count > 0)
        {
            return Open("NotModelled.QueryDefSelectIntoClause", "CreateQueryDef of SELECT INTO with DISTINCT/TOP/GROUP BY/HAVING/ORDER BY (undecided in r-q39)");
        }
        if (select.Items.Any(static i => i.Star))
        {
            return Open("NotModelled.QueryDefSelectIntoStar", "CreateQueryDef of SELECT * INTO (undecided in r-q39)");
        }
        if (ValidateSingleSource(select, out string? tableName) is { } sourceRefusal)
        {
            return sourceRefusal;
        }
        if (ValidatePlainIdentifier(select.IntoTarget, "INTO target table") is { } intoRefusal)
        {
            return intoRefusal;
        }
        if (ContainsSubquery(select.Where) || select.Items.Any(static i => ContainsSubquery(i.Expression)))
        {
            return Open("NotModelled.QueryDefActionSubquery", "CreateQueryDef of SELECT INTO with a subquery is not recorded");
        }

        // r-q39-querydef-bytes/action-select-into-accdb: [0x00, 0xFF, 0x06*, 0x01(Flag=2, Name1=target), 0x05(Name1=src), 0x08?].
        string src = select.Source;
        var b = new RowBuilder(startFlag);
        foreach (SelectItem item in select.Items)
        {
            if (ValidatePlainIdentifier(item.Alias, "output alias") is { } aliasRefusal)
            {
                return aliasRefusal;
            }
            b.Add(QueryAttributes.Output, flag: 0, name1: item.Alias, expression: item.Expression!.Text(src));
        }
        b.Add(QueryAttributes.Type, flag: TypeMakeTable, name1: select.IntoTarget);
        b.Add(QueryAttributes.Source, name1: tableName);
        if (select.Where is { } where)
        {
            b.Add(QueryAttributes.Where, expression: where.Text(src));
        }
        return QueryDefinitionCompilation.Ok(QueryFamily.MakeTable, b.Build());
    }

    private static QueryDefinitionCompilation CompileUnion(SelectSyntax select, short startFlag = 0)
    {
        if (select.Parameters.Count > 0)
        {
            // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 calls 51-57, 70[11] QUnionParams):
            // DAO ACCDB UNION with PARAMETERS emits Attribute=0x02 Parameter rows before the X7YZ_____1/Type(9)/X7YZ_____2 rows.
            if (startFlag != 0)
            {
                return Open("NotModelled.QueryDefUnionParameters", "CreateQueryDef of UNION with PARAMETERS in ADO DDL (only DAO ACCDB is recorded in evidence/r-q114-engine-edges/querydef-complex-shapes-accdb)");
            }
            if (ValidateParameters(select.Parameters) is { } unionParamRefusal)
            {
                return unionParamRefusal;
            }
        }
        if (select.Unions.Count is < 1 or > 2)
        {
            return Open("NotModelled.QueryDefMultiUnion", $"CreateQueryDef of a {select.Unions.Count + 1}-arm UNION (only 2-arm and 3-arm UNIONs are recorded in r-q39 and r-cat-1/create-accdb-queries)");
        }
        if (select.ParenthesizedArm || select.Unions.Any(static u => u.Select.ParenthesizedArm))
        {
            return Open("NotModelled.QueryDefParenthesizedUnion", "CreateQueryDef of parenthesized UNION arms (undecided in r-q39)");
        }
        if (ValidateUnionArm(select) is { } firstRefusal)
        {
            return firstRefusal;
        }
        foreach (UnionArm arm in select.Unions)
        {
            if (ValidateUnionArm(arm.Select) is { } armRefusal)
            {
                return armRefusal;
            }
        }

        // r-q39-querydef-bytes/union-accdb & union-all-accdb, r-cat-1/create-accdb-queries #52 (QUnion3),
        // r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb (083e1da065.a1),
        // r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 QUnionParams):
        // [0x00, 0xFF, 0x02(Parameter)*, 0x05(Name2="X7YZ_____1", Expr=arms[0..N-2]+" "), 0x01(Flag=9), 0x05(Name2="X7YZ_____2", Expr=lastArm), 0x03(Flag=3|1), 0x0B(OrderBy)*].
        string src = select.Source;
        var firstArms = new StringBuilder();
        firstArms.Append(src[select.ArmStart..select.ArmEnd].Trim());
        for (int i = 0; i < select.Unions.Count - 1; i++)
        {
            UnionArm mid = select.Unions[i];
            firstArms.Append(mid.All ? " UNION ALL " : " UNION ");
            firstArms.Append(mid.Select.Source[mid.Select.ArmStart..mid.Select.ArmEnd].Trim());
        }
        firstArms.Append(' ');
        UnionArm last = select.Unions[^1];
        int lastEnd = select.UnionOrderBy.Count > 0 && last.Select.OrderByStart is int orderStart
            ? orderStart
            : last.Select.ArmEnd;
        string armLast = last.Select.Source[last.Select.ArmStart..lastEnd].Trim();
        var b = new RowBuilder(startFlag);
        EmitParameters(b, select.Parameters);
        b.Add(QueryAttributes.Source, name2: "X7YZ_____1", expression: firstArms.ToString());
        b.Add(QueryAttributes.Type, flag: TypeUnion);
        b.Add(QueryAttributes.Source, name2: "X7YZ_____2", expression: armLast);
        b.Add(QueryAttributes.Options, flag: last.All ? OptionUnionAll : OptionUnionDistinct);
        foreach (OrderItem order in select.UnionOrderBy)
        {
            b.Add(QueryAttributes.OrderBy, name1: order.Descending ? "d" : null, expression: order.Expression.Text(src));
        }
        return QueryDefinitionCompilation.Ok(QueryFamily.Union, b.Build());
    }

    private static QueryDefinitionCompilation? ValidateUnionArm(SelectSyntax arm)
    {
        if (arm.Predicate != SelectPredicate.All || arm.Top is not null || arm.GroupBy.Count > 0 || arm.Having is not null || arm.OrderBy.Count > 0 || arm.IntoTarget is not null)
        {
            return Open("NotModelled.QueryDefUnionArmClause", "CreateQueryDef of a UNION arm with DISTINCT/TOP/GROUP BY/HAVING/ORDER BY (undecided in r-q39)");
        }
        return ValidateSingleSource(arm, out _);
    }

    private static QueryDefinitionCompilation CompileAction(string sql, short startFlag = 0)
    {
        using ActionSyntax? action = ActionParser.Parse(sql, out SqlFailure? failure);
        if (action is null)
        {
            return QueryDefinitionCompilation.Fail(failure!);
        }
        if (action.Parameters.Count > 0)
        {
            if (action.Kind is not (ActionKind.Update or ActionKind.InsertValues or ActionKind.Delete))
            {
                return Open("NotModelled.QueryDefActionParameters", $"CreateQueryDef of {action.Kind} with PARAMETERS (only UPDATE, INSERT VALUES, and DELETE are recorded in r-cat-1b/create-qd, r-ado-1b/create-main, r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-*, and r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl)");
            }
            if (ValidateParameters(action.Parameters, allowBigIntAndDateTime2: startFlag == 0 && action.Kind == ActionKind.InsertValues) is { } actionParamRefusal)
            {
                return actionParamRefusal;
            }
        }
        if (action.WithOwnerAccess)
        {
            return Open("NotModelled.QueryDefOwnerAccess", "CreateQueryDef with WITH OWNERACCESS OPTION (undecided in r-q39)");
        }
        if (action.TargetAlias is not null)
        {
            return Open("NotModelled.QueryDefTargetAlias", $"CreateQueryDef of {action.Kind} with aliased target table (undecided in r-q39)");
        }
        bool allowDelimitedActionTarget = action.Kind is ActionKind.Update or ActionKind.Delete or ActionKind.InsertValues
            && action.UpdateFrom is null
            && action.DeleteFrom is null;
        if ((allowDelimitedActionTarget
                ? ValidateStoredIdentifier(action.TargetName, "target table")
                : ValidatePlainIdentifier(action.TargetName, "target table")) is { } targetRefusal)
        {
            return targetRefusal;
        }

        if (ContainsSubquery(action.Where))
        {
            return Open("NotModelled.QueryDefActionSubquery", $"CreateQueryDef of {action.Kind} with a WHERE subquery is not recorded");
        }

        string src = action.Source;
        var b = new RowBuilder(startFlag);
        EmitParameters(b, action.Parameters);
        switch (action.Kind)
        {
            case ActionKind.Update:
                if (action.UpdateFrom is { } updateFrom)
                {
                    // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
                    // (b7e897c326.a1 qUpdJoinDistinctRow): UPDATE DISTINCTROW A INNER JOIN B ON ... SET qual.col = ...
                    // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 calls 43-50, 70[3..4]
                    // QJoinedUpd, QJoinedUpdLeft): UPDATE A INNER/LEFT JOIN B ON ... SET qual.col = ... (without DISTINCTROW).
                    bool admittedJoinedUpdate = startFlag == 0
                        && action.Parameters.Count == 0
                        && updateFrom.From is
                        [
                            JoinSource
                        {
                            Kind: JoinKind.Inner or JoinKind.Left,
                            Left: NamedSource { Alias: null, ExternalConnect: null },
                            Right: NamedSource { Alias: null, ExternalConnect: null },
                        } joinSrc
                        ]
                        && !(action.UpdateDistinctRow && joinSrc.Kind != JoinKind.Inner)
                        && !action.Assignments.Any(static a => a.Qualifier is null);
                    if (!admittedJoinedUpdate)
                    {
                        return Open("NotModelled.QueryDefJoinedUpdate", "CreateQueryDef of joined/multi-table UPDATE other than DAO ACCDB INNER/LEFT JOIN (or DISTINCTROW INNER JOIN) with qualified SET targets (recorded in r-q84 and r-q114)");
                    }
                    var updSources = new List<QuerySourceSpec>();
                    var updJoins = new List<QueryJoinSpec>();
                    if (CollectFromNode(updateFrom.From[0], src, updSources, updJoins, out List<string> updKeys, allowDerived: false, allowMultiPredicateInnerJoin: false) is { } updJoinRefusal)
                    {
                        return updJoinRefusal;
                    }
                    b.Add(QueryAttributes.Type, flag: TypeUpdate);
                    EmitFrom(b, updSources, updJoins);
                    foreach (SetAssignment a in action.Assignments)
                    {
                        if (ValidatePlainIdentifier(a.Qualifier, "SET qualifier") is { } qualRefusal)
                        {
                            return qualRefusal;
                        }
                        if (ValidatePlainIdentifier(a.Column, "SET column") is { } colRefusal)
                        {
                            return colRefusal;
                        }
                        if (!updKeys.Any(k => string.Equals(k, a.Qualifier, StringComparison.OrdinalIgnoreCase)))
                        {
                            return Open("NotModelled.QueryDefJoinedUpdate", $"CreateQueryDef joined UPDATE SET qualifier '{a.Qualifier}' does not match any joined source");
                        }
                        b.Add(QueryAttributes.Output, flag: 0, name2: $"{a.Qualifier}.{a.Column}", expression: a.Value.Text(src));
                    }
                    if (action.Where is { } joinedUpdWhere)
                    {
                        b.Add(QueryAttributes.Where, expression: joinedUpdWhere.Text(src));
                    }
                    if (action.UpdateDistinctRow)
                    {
                        b.Add(QueryAttributes.Options, flag: OptionDistinctRow);
                    }
                    return QueryDefinitionCompilation.Ok(QueryFamily.Update, b.Build());
                }
                if (action.UpdateDistinctRow && (startFlag != 0 || action.Parameters.Count > 0))
                {
                    return Open("NotModelled.QueryDefUpdateDistinctRow", "CreateQueryDef of UPDATE DISTINCTROW with PARAMETERS or ADO DDL (only DAO UPDATE DISTINCTROW without PARAMETERS is recorded in evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb)");
                }
                if (action.Assignments.Any(static a => a.Qualifier is not null)
                    && (startFlag != 0 || action.Parameters.Count > 0 || !action.UpdateDistinctRow))
                {
                    return Open("NotModelled.QueryDefQualifiedSet", "CreateQueryDef of UPDATE with table-qualified SET target without DISTINCTROW (only DAO UPDATE DISTINCTROW with qualified SET is recorded in evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb)");
                }
                // r-q39-querydef-bytes/action-update-accdb & action-update-mdb: [0x00, 0xFF, 0x01(4), 0x05(T), 0x06(0, Name2=col, Expr=val)*, 0x08?].
                // r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb (b7e897c326.a1 qUpdDistinctRow):
                // [0x00, 0xFF, 0x01(4), 0x05(T), 0x06(0, Name2=T.col, Expr=val)*, 0x08?, 0x03(8)].
                b.Add(QueryAttributes.Type, flag: TypeUpdate);
                b.Add(QueryAttributes.Source, name1: action.TargetName);
                foreach (SetAssignment a in action.Assignments)
                {
                    if (a.Qualifier is not null)
                    {
                        if (ValidatePlainIdentifier(a.Qualifier, "SET qualifier") is { } qualRefusal)
                        {
                            return qualRefusal;
                        }
                        if (!string.Equals(a.Qualifier, action.TargetName, StringComparison.OrdinalIgnoreCase))
                        {
                            return Open("NotModelled.QueryDefQualifiedSet", $"CreateQueryDef UPDATE SET qualifier '{a.Qualifier}' does not match target table '{action.TargetName}'");
                        }
                    }
                    if ((a.Qualifier is null
                            ? ValidateStoredIdentifier(a.Column, "SET column")
                            : ValidatePlainIdentifier(a.Column, "SET column")) is { } colRefusal)
                    {
                        return colRefusal;
                    }
                    string targetCol = a.Qualifier is { } qual ? $"{qual}.{a.Column}" : a.Column;
                    b.Add(QueryAttributes.Output, flag: 0, name2: targetCol, expression: a.Value.Text(src));
                }
                if (action.Where is { } updWhere)
                {
                    b.Add(QueryAttributes.Where, expression: updWhere.Text(src));
                }
                if (action.UpdateDistinctRow)
                {
                    b.Add(QueryAttributes.Options, flag: OptionDistinctRow);
                }
                return QueryDefinitionCompilation.Ok(QueryFamily.Update, b.Build());

            case ActionKind.Delete:
                if (action.DeleteFrom is not null)
                {
                    return Open("NotModelled.QueryDefJoinedDelete", "CreateQueryDef of joined/multi-table DELETE is not recorded");
                }
                if (action.DeleteDistinctRow)
                {
                    return Open("NotModelled.QueryDefDeleteDistinctRow", "CreateQueryDef of DELETE DISTINCTROW is not recorded");
                }
                if (action.DeleteTargetExpression is not null && !action.DeleteTargetIsBareStar && !action.DeleteTargetIsQualified)
                {
                    return Open("NotModelled.QueryDefDeleteTarget", $"CreateQueryDef of DELETE with unqualified target '{action.DeleteTargetExpression}' is not recorded");
                }
                // r-q39-querydef-bytes/action-delete-accdb & r-fix-expr-sql/querydef-create-texts-reopen (Rf3):
                // DELETE [ * ] FROM T [WHERE ...] -> [0x00, 0xFF, 0x01(5), 0x05(T), 0x08?].
                // r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb (r-q73-q3.a1 QDelCol, QDelStar):
                // DELETE D.X / DELETE D.* emits Output(0x06, Flag=0, Expression=target).
                b.Add(QueryAttributes.Type, flag: TypeDelete);
                if (action.DeleteTargetIsQualified && action.DeleteTargetExpression is { } delTargetExpr)
                {
                    if (action.Parameters.Count > 0)
                    {
                        return Open("NotModelled.QueryDefActionParameters", "CreateQueryDef of parameterized DELETE with an explicit qualified target (only bare PARAMETERS ... DELETE FROM is recorded in d131660665.a1)");
                    }
                    if (ValidatePlainIdentifier(action.DeleteQualifier, "DELETE target qualifier") is { } delQualRefusal)
                    {
                        return delQualRefusal;
                    }
                    if (action.DeleteTargetColumn is not null
                        && ValidatePlainIdentifier(action.DeleteTargetColumn, "DELETE target column") is { } delColRefusal)
                    {
                        return delColRefusal;
                    }
                    string expectedPlain = action.DeleteTargetColumn is null
                        ? $"{action.DeleteQualifier}.*"
                        : $"{action.DeleteQualifier}.{action.DeleteTargetColumn}";
                    if (!string.Equals(delTargetExpr, expectedPlain, StringComparison.Ordinal))
                    {
                        return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef DELETE target '{delTargetExpr}' uses bracketed or spaced formatting not recorded in r-q73-q3");
                    }
                    b.Add(QueryAttributes.Output, flag: 0, expression: delTargetExpr);
                }
                b.Add(QueryAttributes.Source, name1: action.TargetName);
                if (action.Where is { } delWhere)
                {
                    b.Add(QueryAttributes.Where, expression: delWhere.Text(src));
                }
                return QueryDefinitionCompilation.Ok(QueryFamily.Delete, b.Build());

            case ActionKind.InsertValues:
                if (action.TargetColumns is null || action.TargetColumns.Count != action.Values.Count)
                {
                    return Open("NotModelled.QueryDefInsertValuesShape", "CreateQueryDef of INSERT INTO ... VALUES without an explicit matching column list (undecided in r-q39)");
                }
                // r-q39-querydef-bytes/action-insert-values-accdb: [0x00, 0xFF, 0x01(3, Name1=T), 0x06(0x8000, Name2=col, Expr=val)*].
                // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 131, 157-158):
                // delimited table/column names (spaces, hyphens, reserved keywords, backticks) are stored unbracketed in Name1/Name2;
                // a '.' inside a bracketed column name (e.g. [a.b]) fails DAO 3126 ("Invalid bracketing of name '[a.b]'.").
                b.Add(QueryAttributes.Type, flag: TypeAppend, name1: action.TargetName);
                for (int i = 0; i < action.TargetColumns.Count; i++)
                {
                    if (ValidateStoredIdentifier(action.TargetColumns[i], "INSERT target column") is { } colRefusal)
                    {
                        return colRefusal;
                    }
                    b.Add(QueryAttributes.Output, flag: AppendValuesFlag, name2: action.TargetColumns[i], expression: action.Values[i].Text(src));
                }
                return QueryDefinitionCompilation.Ok(QueryFamily.Append, b.Build());

            case ActionKind.InsertSelect:
                if (action.TargetColumns is null || action.SourceSelect is not { } sourceSelect || !action.SourceSelectHasFrom)
                {
                    return Open("NotModelled.QueryDefInsertSelectShape", "CreateQueryDef of INSERT INTO ... SELECT without explicit columns and FROM (undecided in r-q39)");
                }
                if (sourceSelect.Predicate != SelectPredicate.All || sourceSelect.Top is not null || sourceSelect.GroupBy.Count > 0
                    || sourceSelect.Having is not null || sourceSelect.Items.Any(static i => i.Star))
                {
                    return Open("NotModelled.QueryDefInsertSelectClause", "CreateQueryDef of INSERT INTO ... SELECT with DISTINCT/TOP/GROUP BY/HAVING/* (undecided in r-q39)");
                }
                if (sourceSelect.Items.Count != action.TargetColumns.Count)
                {
                    return Open("NotModelled.QueryDefInsertSelectArity", "CreateQueryDef of INSERT INTO ... SELECT with mismatched column and expression counts (undecided in r-q39)");
                }
                if (ValidateSingleSource(sourceSelect, out string? sourceTable) is { } insSourceRefusal)
                {
                    return insSourceRefusal;
                }
                if (ContainsSubquery(sourceSelect.Where)
                    || sourceSelect.Items.Any(static i => ContainsSubquery(i.Expression))
                    || sourceSelect.OrderBy.Any(static o => ContainsSubquery(o.Expression)))
                {
                    return Open("NotModelled.QueryDefActionSubquery", "CreateQueryDef of INSERT INTO ... SELECT with a subquery is not recorded");
                }
                // r-q39-querydef-bytes/action-insert-select-accdb: [0x00, 0xFF, 0x01(3, Name1=target), 0x06(0, Name2=col, Expr=expr)*, 0x05(src), 0x08?].
                b.Add(QueryAttributes.Type, flag: TypeAppend, name1: action.TargetName);
                for (int i = 0; i < action.TargetColumns.Count; i++)
                {
                    if (ValidatePlainIdentifier(action.TargetColumns[i], "INSERT target column") is { } colRefusal)
                    {
                        return colRefusal;
                    }
                    b.Add(QueryAttributes.Output, flag: 0, name2: action.TargetColumns[i], expression: sourceSelect.Items[i].Expression!.Text(src));
                }
                b.Add(QueryAttributes.Source, name1: sourceTable);
                if (sourceSelect.Where is { } insWhere)
                {
                    b.Add(QueryAttributes.Where, expression: insWhere.Text(src));
                }
                foreach (OrderItem order in sourceSelect.OrderBy)
                {
                    b.Add(QueryAttributes.OrderBy, name1: order.Descending ? "d" : null, expression: order.Expression.Text(src));
                }
                return QueryDefinitionCompilation.Ok(QueryFamily.Append, b.Build());

            default:
                return Open("NotModelled.QueryDefActionKind", $"CreateQueryDef of action kind {action.Kind}");
        }
    }

    private static QueryDefinitionCompilation CompileCrosstab(string sql, short startFlag = 0)
    {
        using CrosstabSyntax? xtab = SqlParser.ParseCrosstab(sql, out SqlFailure? failure);
        if (xtab is null)
        {
            return QueryDefinitionCompilation.Fail(failure!);
        }
        SelectSyntax select = xtab.Select;
        if (xtab.HasPivotIn)
        {
            // evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb (8117ccb851.a1 call 22, page 46 & page 47 slot 3),
            // evidence/r-sql-2-3/create-sel-accdb (4f8e6789fe.a1 call 91 QXFixed; sealed fixture r-sql-2-3-sel-accdb.accdb), and
            // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 calls 58-64, 70[0] QCrosstabParams):
            // DAO CreateQueryDef of TRANSFORM ... PIVOT expr In ("Q1","Q2",...) or PIVOT expr IN ('b', 'a', 'zz')
            // (with optional Long/Text(n) PARAMETERS on DAO ACCDB) stores Attribute=9 Flag=1 Expression=pivotExpr and
            // Attribute=6 Flag=1 Expression=full pivot clause text.
            // Mixed quote styles, empty/whitespace-only or embedded-quote text literals, non-text literals, and ADO-DDL stay refused.
            bool admittedPivotIn = startFlag == 0
                && !string.IsNullOrWhiteSpace(xtab.PivotClauseText)
                && xtab.PivotIn is { Count: > 0 } pivotIn
                && (pivotIn.All(static item => item.Kind == PivotInItemKind.TextLiteral
                        && !string.IsNullOrWhiteSpace(item.UnescapedText)
                        && !item.UnescapedText.Contains('\'')
                        && !item.UnescapedText.Contains('"')
                        && item.RawText.Length >= 2
                        && item.RawText[0] == '"'
                        && item.RawText[^1] == '"')
                    || pivotIn.All(static item => item.Kind == PivotInItemKind.TextLiteral
                        && !string.IsNullOrWhiteSpace(item.UnescapedText)
                        && !item.UnescapedText.Contains('\'')
                        && !item.UnescapedText.Contains('"')
                        && item.RawText.Length >= 2
                        && item.RawText[0] == '\''
                        && item.RawText[^1] == '\''));
            if (!admittedPivotIn)
            {
                return Open("NotModelled.QueryDefPivotIn", "CreateQueryDef of a crosstab with PIVOT ... IN (...) other than DAO uniformly single- or double-quoted non-empty text literals (recorded in r-q82, r-sql-2-3, and r-q114)");
            }
        }
        if (select.Parameters.Count > 0)
        {
            // evidence/r-sql-2-3/create-sel-accdb (4f8e6789fe.a1 call 89 QXtab) &
            // evidence/r-q114-engine-edges/querydef-complex-shapes-accdb (e2b8846bfb.a1 calls 58-64, 70[0] QCrosstabParams):
            // DAO ACCDB CreateQueryDef of PARAMETERS ...; TRANSFORM ... [PIVOT ... IN (...)] emits Attribute=2 rows
            // immediately before Attribute=1 (Flag=6). Admits Long and Text(n) parameters with plain or bracketed
            // single-segment names (no spaces inside brackets, no form-path '!', no Value/DateTime, no ADO-DDL).
            bool admittedCrosstabParam = startFlag == 0
                && select.Parameters.All(static p =>
                    ((p.DaoType == NativeTypes.Long && p.FieldType == NativeTypes.Long && p.TextSize is null)
                     || (p.DaoType == NativeTypes.Text && p.FieldType == NativeTypes.Text && p.TextSize is > 0))
                    && IsPlainOrSimpleBracketedParamName(p.Name));
            if (!admittedCrosstabParam)
            {
                return Open("NotModelled.QueryDefCrosstabParameters", "CreateQueryDef of a crosstab with unrecorded PARAMETERS shape (only DAO ACCDB Long/Text(n) parameters with plain or simple bracketed names are recorded in r-sql-2-3 and r-q114)");
            }
        }
        if (select.WithOwnerAccess)
        {
            return Open("NotModelled.QueryDefOwnerAccess", "CreateQueryDef of a crosstab with WITH OWNERACCESS OPTION (undecided in r-q39)");
        }
        if (select.Predicate != SelectPredicate.All || select.Top is not null || select.Having is not null || select.OrderBy.Count > 0 || select.GroupBy.Count != 1)
        {
            return Open("NotModelled.QueryDefCrosstabClause", "CreateQueryDef of a crosstab with DISTINCT/TOP/HAVING/ORDER BY or GROUP BY count other than 1 (only single-term GROUP BY is recorded in r-q39/crosstab-accdb)");
        }
        if (ValidatePlainIdentifier(xtab.TransformAlias, "TRANSFORM alias") is { } xtabAliasRefusal)
        {
            return xtabAliasRefusal;
        }
        if (select.Items.Any(static i => i.Star))
        {
            return Open("NotModelled.QueryDefCrosstabStar", "CreateQueryDef of a crosstab with * (undecided in r-q39)");
        }
        if (ValidateFrom(select, out List<QuerySourceSpec> sources, out List<QueryJoinSpec> joins) is { } sourceRefusal)
        {
            return sourceRefusal;
        }

        // r-q39-querydef-bytes/crosstab-accdb, r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1 QXtUnaliased),
        // and r-sql-2-3/create-sel-accdb (4f8e6789fe.a1 QXtab, QXFixed):
        // [0x00, 0xFF, 0x02(Parameter)?, 0x01(6), 0x06(0, Name1=alias?, Expr=transform), 0x06(2, Expr=rowHeader)*, 0x07*, 0x05+, 0x08?, 0x09(2, Expr=group), 0x09(1, Expr=pivot), 0x06(1, Expr=pivotOrInClause)].
        string src = select.Source;
        var b = new RowBuilder(startFlag);
        EmitParameters(b, select.Parameters);
        b.Add(QueryAttributes.Type, flag: TypeCrosstab);
        b.Add(QueryAttributes.Output, flag: 0, name1: xtab.TransformAlias, expression: xtab.Transform.Text(src));
        foreach (SelectItem item in select.Items)
        {
            if (ValidatePlainIdentifier(item.Alias, "crosstab row-header alias") is { } itemAliasRefusal)
            {
                return itemAliasRefusal;
            }
            b.Add(QueryAttributes.Output, flag: CrosstabGroupFlag, name1: item.Alias, expression: item.Expression!.Text(src));
        }
        EmitFrom(b, sources, joins);
        if (select.Where is { } where)
        {
            b.Add(QueryAttributes.Where, expression: where.Text(src));
        }
        foreach (Fragment g in select.GroupBy)
        {
            b.Add(QueryAttributes.GroupBy, flag: CrosstabGroupFlag, expression: g.Text(src));
        }
        string pivotText = xtab.Pivot.Text(src);
        string pivotOutputText = xtab.HasPivotIn ? xtab.PivotClauseText! : pivotText;
        b.Add(QueryAttributes.GroupBy, flag: CrosstabPivotFlag, expression: pivotText);
        b.Add(QueryAttributes.Output, flag: CrosstabPivotFlag, expression: pivotOutputText);
        return QueryDefinitionCompilation.Ok(QueryFamily.Crosstab, b.Build());
    }

    private static QueryDefinitionCompilation CompileDdl(string sql)
    {
        DdlStatement? ddl = DdlParser.Parse(sql, out SqlFailure? failure);
        if (ddl is null)
        {
            return QueryDefinitionCompilation.Fail(failure!);
        }
        if (ddl is not (CreateTableStatement or DropTableStatement or AlterTableStatement))
        {
            return Open("NotModelled.QueryDefDdlStatement", $"CreateQueryDef of DDL {ddl.GetType().Name} (only CREATE TABLE, DROP TABLE, and ALTER TABLE are recorded in r-q39/ddl-accdb and r-def-expr-sql/sql-querydef-create-texts)");
        }
        // r-q39-querydef-bytes/ddl-accdb & r-def-expr-sql/sql-querydef-create-texts (Q28/Q29/Q30): [0x00, 0xFF, 0x01(Flag=7, Expression=sql)].
        var b = new RowBuilder();
        b.Add(QueryAttributes.Type, flag: TypeDataDefinition, expression: sql);
        return QueryDefinitionCompilation.Ok(QueryFamily.DataDefinition, b.Build());
    }

    /// <summary>
    /// Renders a saved query's SQL text via <see cref="QuerySql.Render"/>, plus the recorded single-output unaliased
    /// FROM-less DAO SELECT shape (<c>SELECT 1;\r\n</c>, <c>evidence/r-def-expr-sql/sql-querydef-create-texts</c> Q21).
    /// </summary>
    public static RenderedSql RenderSql(SavedQuery query)
    {
        RenderedSql rendered = QuerySql.Render(query);
        if (rendered.Text is not null)
        {
            return rendered;
        }
        if (query.OrderingFailure is not null)
        {
            return rendered;
        }
        if (TryRenderRq114SavedQuery(query) is { } rq114Text)
        {
            return RenderedSql.Of(rq114Text);
        }
        if (query.Family != QueryFamily.Select)
        {
            return rendered;
        }
        string? outputExpression = null;
        foreach (QueryRow row in query.Rows)
        {
            if (row.Attribute == QueryAttributes.Start)
            {
                if ((row.Flag ?? 0) != 0)
                {
                    return rendered;
                }
                continue;
            }
            if (row.Attribute == QueryAttributes.End)
            {
                continue;
            }
            if (row.Attribute != QueryAttributes.Output
                || (row.Flag ?? 0) != 0
                || row.Name1 is not null
                || row.Name2 is not null
                || string.IsNullOrEmpty(row.Expression)
                || outputExpression is not null)
            {
                return rendered;
            }
            outputExpression = row.Expression;
        }
        return outputExpression is not null ? RenderedSql.Of($"SELECT {outputExpression};\r\n") : rendered;
    }

    private static bool IsPlainOrSimpleBracketedParamName(string name)
    {
        if (name.Length >= 3 && name[0] == '[' && name[^1] == ']')
        {
            return ValidatePlainIdentifier(name[1..^1], "parameter name") is null;
        }
        return ValidatePlainIdentifier(name, "parameter name") is null;
    }

    /// <summary>
    /// Renders the four <c>evidence/r-q114-engine-edges/querydef-complex-shapes-accdb</c> (<c>e2b8846bfb.a1</c>)
    /// saved-query shapes not yet handled inside <see cref="QuerySql.Render"/>:
    /// (1) <c>UNION</c> with <c>PARAMETERS</c> (<c>QUnionParams</c>),
    /// (2) <c>UPDATE</c> with <c>INNER</c>/<c>LEFT JOIN</c> without <c>DISTINCTROW</c> (<c>QJoinedUpd</c>, <c>QJoinedUpdLeft</c>),
    /// (3) <c>SELECT &lt;expr&gt;, *</c> and <c>SELECT T.*, * WHERE ...</c> (<c>QMixedStarExpr</c>, <c>QMixedStarWhere</c>), and
    /// (4) <c>SELECT</c> with a derived-table <c>Source</c> inside an <c>INNER JOIN</c> (<c>QSubqJoined</c>).
    /// </summary>
    private static string? TryRenderRq114SavedQuery(SavedQuery q)
    {
        const string line = "\r\n";
        if (q.Family == QueryFamily.Union && q.DeclaredParameters.Count > 0)
        {
            QueryRow[] fragments = [.. q.Role(QueryAttributes.Source)];
            if (fragments is not [{ Name2: "X7YZ_____1", Expression: { } first }, { Name2: "X7YZ_____2", Expression: { } second }]
                || q.Rows.Any(r => r.Attribute is not (QueryAttributes.Start or QueryAttributes.End or QueryAttributes.Parameter or QueryAttributes.Type or QueryAttributes.Source or QueryAttributes.Options or QueryAttributes.OrderBy)))
            {
                return null;
            }
            QueryRow[] optRows = [.. q.Role(QueryAttributes.Options)];
            if (optRows.Length > 1)
            {
                return null;
            }
            short opts = optRows.Length == 0 ? (short)0 : optRows[0].Flag ?? 0;
            if ((opts & ~(OptionStar | OptionDistinct)) != 0)
            {
                return null;
            }
            var sb = new StringBuilder();
            if (!TryAppendParameters(q.DeclaredParameters, sb))
            {
                return null;
            }
            string firstTrimmed = first.TrimEnd(' ');
            string joiner = (opts & OptionDistinct) != 0 ? "UNION " : "UNION ALL ";
            QueryRow[] orderRows = [.. q.Role(QueryAttributes.OrderBy)];
            sb.Append(firstTrimmed);
            if (!firstTrimmed.EndsWith('\n') && !firstTrimmed.EndsWith('\r'))
            {
                sb.Append(' ');
            }
            sb.Append(joiner).Append(orderRows.Length > 0 ? second.TrimEnd(' ') : second);
            if (!TryAppendOrderBy(orderRows, sb))
            {
                return null;
            }
            sb.Append(';').Append(line);
            return sb.ToString();
        }

        if (q.Family == QueryFamily.Update)
        {
            QueryRow[] joins = [.. q.Role(QueryAttributes.Join)];
            QueryRow[] sources = [.. q.Role(QueryAttributes.Source)];
            QueryRow[] outputs = [.. q.Role(QueryAttributes.Output)];
            QueryRow[] optRows = [.. q.Role(QueryAttributes.Options)];
            short opts = optRows.Length == 1 ? optRows[0].Flag ?? 0 : (short)0;
            if (optRows.Length > 1
                || (opts != 0 && opts != OptionDistinctRow)
                || q.DeclaredParameters.Count > 0
                || joins is not [{ Flag: 1 or 2, Name1: { } lKey, Name2: { } rKey, Expression: { } onExpr }]
                || string.Equals(lKey, rKey, StringComparison.OrdinalIgnoreCase)
                || sources.Length != 2
                || sources.Any(s => s.Name1 is null || s.Name2 is not null || s.Expression is not null)
                || !sources.Any(s => string.Equals(s.Name1, lKey, StringComparison.OrdinalIgnoreCase))
                || !sources.Any(s => string.Equals(s.Name1, rKey, StringComparison.OrdinalIgnoreCase))
                || outputs.Length == 0
                || outputs.Any(o => o.Name2 is null || o.Expression is null || o.Name1 is not null || (o.Flag ?? 0) != 0))
            {
                return null;
            }
            string op = joins[0].Flag == 1 ? " INNER JOIN " : " LEFT JOIN ";
            var sb = new StringBuilder();
            sb.Append("UPDATE ");
            if ((opts & OptionDistinctRow) != 0)
            {
                sb.Append("DISTINCTROW ");
            }
            sb.Append(QuoteRenderIdentifier(lKey)).Append(op).Append(QuoteRenderIdentifier(rKey)).Append(" ON ").Append(onExpr)
              .Append(" SET ")
              .AppendJoin(", ", outputs.Select(o => $"{QuoteRenderColumnTarget(o.Name2!)} = {o.Expression}"));
            QueryRow[] whereRows = [.. q.Role(QueryAttributes.Where)];
            if (whereRows.Length > 1)
            {
                return null;
            }
            if (whereRows.Length == 1 && whereRows[0].Expression is { } whereExpr)
            {
                sb.Append(line).Append("WHERE ").Append(whereExpr);
            }
            sb.Append(';').Append(line);
            return sb.ToString();
        }

        if (q.Family == QueryFamily.Select)
        {
            QueryRow[] optRows = [.. q.Role(QueryAttributes.Options)];
            if (optRows.Length > 1)
            {
                return null;
            }
            short opts = optRows.Length == 1 ? optRows[0].Flag ?? 0 : (short)0;
            QueryRow[] outputs = [.. q.Role(QueryAttributes.Output)];
            QueryRow[] sources = [.. q.Role(QueryAttributes.Source)];
            QueryRow[] joins = [.. q.Role(QueryAttributes.Join)];
            QueryRow[] whereRows = [.. q.Role(QueryAttributes.Where)];
            QueryRow[] orderRows = [.. q.Role(QueryAttributes.OrderBy)];
            if (whereRows.Length > 1
                || q.DeclaredParameters.Count > 0
                || q.Role(QueryAttributes.GroupBy).Any()
                || q.Role(QueryAttributes.Having).Any()
                || outputs.Length == 0
                || outputs.Any(o => o.Expression is null || (o.Flag ?? 0) != 0 || o.Name2 is not null))
            {
                return null;
            }
            if (opts == OptionStar
                && joins.Length == 0
                && sources is [{ Name1: { } tableName, Name2: null, Expression: null }])
            {
                foreach (QueryRow o in outputs)
                {
                    if (o.Expression is { } expr && expr.EndsWith(".*", StringComparison.Ordinal))
                    {
                        if (o.Name1 is not null
                            || expr.Length <= 2
                            || !string.Equals(expr[..^2], tableName, StringComparison.OrdinalIgnoreCase))
                        {
                            return null;
                        }
                    }
                }
                var sb = new StringBuilder();
                sb.Append("SELECT ");
                for (int i = 0; i < outputs.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }
                    sb.Append(outputs[i].Name1 is { } alias ? $"{outputs[i].Expression} AS {QuoteRenderIdentifier(alias)}" : outputs[i].Expression);
                }
                sb.Append(", *").Append(line).Append("FROM ").Append(QuoteRenderIdentifier(tableName));
                if (whereRows.Length == 1 && whereRows[0].Expression is { } whereExpr)
                {
                    sb.Append(line).Append("WHERE ").Append(whereExpr);
                }
                if (!TryAppendOrderBy(orderRows, sb))
                {
                    return null;
                }
                sb.Append(';').Append(line);
                return sb.ToString();
            }
            if (opts == 0
                && joins is [{ Flag: 1, Name1: { } jl, Name2: { } jr, Expression: { } jon }]
                && !string.Equals(jl, jr, StringComparison.OrdinalIgnoreCase)
                && sources.Length == 2
                && sources.Any(s => s.Name1 is null && s.Name2 is not null && s.Expression is not null))
            {
                string? FormatLeaf(string key)
                {
                    foreach (QueryRow s in sources)
                    {
                        string skey = s.Name2 ?? s.Name1 ?? "";
                        if (string.Equals(skey, key, StringComparison.OrdinalIgnoreCase))
                        {
                            return s.Name1 is null
                                ? $"({s.Expression})  AS {QuoteRenderIdentifier(s.Name2!)}"
                                : s.Name2 is { } alias ? $"{QuoteRenderIdentifier(s.Name1)} AS {QuoteRenderIdentifier(alias)}" : QuoteRenderIdentifier(s.Name1);
                        }
                    }
                    return null;
                }
                if (FormatLeaf(jl) is not { } leftSql || FormatLeaf(jr) is not { } rightSql)
                {
                    return null;
                }
                var sb = new StringBuilder();
                sb.Append("SELECT ");
                for (int i = 0; i < outputs.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }
                    sb.Append(outputs[i].Name1 is { } alias ? $"{outputs[i].Expression} AS {QuoteRenderIdentifier(alias)}" : outputs[i].Expression);
                }
                sb.Append(line).Append("FROM ").Append(leftSql).Append(" INNER JOIN ").Append(rightSql).Append(" ON ").Append(jon);
                if (whereRows.Length == 1 && whereRows[0].Expression is { } whereExpr)
                {
                    sb.Append(line).Append("WHERE ").Append(whereExpr);
                }
                if (!TryAppendOrderBy(orderRows, sb))
                {
                    return null;
                }
                sb.Append(';').Append(line);
                return sb.ToString();
            }
        }
        return null;
    }

    private static string QuoteRenderIdentifier(string name)
    {
        if (name.Length == 0 || (name.Length >= 2 && name[0] == '[' && name[^1] == ']' && !name.AsSpan(1, name.Length - 2).Contains(']')))
        {
            return name;
        }
        if (!(char.IsLetter(name[0]) || name[0] == '_')
            || ReservedSqlKeywords.Contains(name)
            || string.Equals(name, "SECTION", StringComparison.OrdinalIgnoreCase))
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

    private static string QuoteRenderColumnTarget(string name)
    {
        if (name.Length >= 2 && name[0] == '[' && name[^1] == ']' && !name.AsSpan(1, name.Length - 2).Contains(']'))
        {
            return name;
        }
        int dot = name.IndexOf('.');
        if (dot > 0 && dot < name.Length - 1)
        {
            return $"{QuoteRenderIdentifier(name[..dot])}.{QuoteRenderIdentifier(name[(dot + 1)..])}";
        }
        return QuoteRenderIdentifier(name);
    }

    private static bool TryAppendParameters(IReadOnlyList<CalcDb.Catalog.QueryParameter> declared, StringBuilder sb)
    {
        sb.Append("PARAMETERS ");
        for (int i = 0; i < declared.Count; i++)
        {
            CalcDb.Catalog.QueryParameter p = declared[i];
            string? typeName = p.NativeType switch
            {
                0 => "Value",
                NativeTypes.Boolean => "Bit",
                NativeTypes.Byte => "Byte",
                NativeTypes.Integer => "Short",
                NativeTypes.Long => "Long",
                NativeTypes.Currency => "Currency",
                NativeTypes.Double => "IEEEDouble",
                NativeTypes.DateTime => "DateTime",
                NativeTypes.Text => "Text",
                NativeTypes.BigInt => "BigInt",
                NativeTypes.ExtendedDateTime => "DateTime2",
                _ => null,
            };
            if (typeName is null)
            {
                return false;
            }
            sb.Append(i == 0 ? "" : ", ").Append(QuoteRenderIdentifier(p.Name)).Append(' ').Append(typeName);
            if (p.NativeType == NativeTypes.Text)
            {
                int size = p.TextSize is > 0 and int s ? s : 255;
                sb.Append(" ( ").Append(size).Append(" )");
            }
        }
        sb.Append(";\r\n");
        return true;
    }

    private static bool TryAppendOrderBy(QueryRow[] orderRows, StringBuilder sb)
    {
        if (orderRows.Length == 0)
        {
            return true;
        }
        sb.Append("\r\nORDER BY ");
        for (int i = 0; i < orderRows.Length; i++)
        {
            QueryRow t = orderRows[i];
            bool desc = t.Name1 is "D" or "d";
            if (t.Expression is null || (t.Name1 is not null && !desc))
            {
                return false;
            }
            sb.Append(t.Expression).Append(desc ? " DESC" : "");
            if (i < orderRows.Length - 1)
            {
                sb.Append(desc ? " , " : ", ");
            }
        }
        return true;
    }

    private static QueryDefinitionCompilation? ValidateSingleSource(SelectSyntax select, out string? tableName)
    {
        tableName = null;
        if (select.From.Count != 1)
        {
            return Open("NotModelled.QueryDefMultipleSources", $"CreateQueryDef with {select.From.Count} FROM sources (only one source is recorded in r-q39)");
        }
        switch (select.From[0])
        {
            case NamedSource { ExternalConnect: not null }:
                return Open("NotModelled.QueryDefExternalSource", "CreateQueryDef with external connect string on FROM source");
            case NamedSource { Alias: null } named:
                if (ValidatePlainIdentifier(named.Name, "FROM source") is { } nameRefusal)
                {
                    return nameRefusal;
                }
                tableName = named.Name;
                return null;
            case NamedSource aliased:
                return Open("NotModelled.QueryDefSourceAlias", $"CreateQueryDef with aliased FROM source '{aliased.Name} AS {aliased.Alias}' (undecided in r-q39)");
            case JoinSource:
                return Open("NotModelled.QueryDefJoin", "CreateQueryDef with a JOIN (undecided in r-q39)");
            case SubquerySource:
                return Open("NotModelled.QueryDefSubquery", "CreateQueryDef with a subquery in FROM (undecided in r-q39)");
            default:
                return Open("NotModelled.QueryDefSource", "CreateQueryDef with an unrecorded FROM source shape");
        }
    }

    private static QueryDefinitionCompilation? ValidateParameters(
        IReadOnlyList<ParameterDeclaration> parameters,
        bool allowBigIntAndDateTime2 = false,
        bool allowValue = false,
        bool allowFormPath = false)
    {
        foreach (ParameterDeclaration p in parameters)
        {
            if (ValidateParameterName(p.Name, allowFormPath) is { } nameRefusal)
            {
                return nameRefusal;
            }
            if (p.DaoType is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long or NativeTypes.Currency or NativeTypes.Double or NativeTypes.DateTime
                && p.FieldType == p.DaoType
                && p.TextSize is null)
            {
                continue;
            }
            if (p.DaoType == NativeTypes.Text && p.FieldType == NativeTypes.Text && p.TextSize is > 0)
            {
                continue;
            }
            // evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb (8117ccb851.a1 call 20, page 46 row 0cc0):
            // DAO CreateQueryDef PARAMETERS ... Value (DaoType=10=dbText, FieldType=0) stores Attribute=0x02, Flag=0, LvExtra=Null.
            if (allowValue && p.DaoType == NativeTypes.Text && p.FieldType == 0 && p.TextSize is null)
            {
                continue;
            }
            // r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb & bi-params-ado-cmd-accdb (page 47: QBiSel, QBiRange, QBiIns):
            // DAO CreateQueryDef PARAMETERS p BigInt (DaoType=19=NativeTypes.BigInt, FieldType=16=dbBigInt) writes Attribute=0x02, Flag=19 (0x0013), LvExtra=Null.
            // r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb & dt2-params-ado-cmd-accdb (page 47: QDtSel, QDtRange, QDtIns):
            // DAO CreateQueryDef PARAMETERS p DateTime2 (DaoType=20=NativeTypes.ExtendedDateTime, FieldType=26=dbDateTimeExtended) writes Attribute=0x02, Flag=20 (0x0014), LvExtra=Null.
            if (allowBigIntAndDateTime2
                && ((p.DaoType == NativeTypes.BigInt && p.FieldType == 16)
                    || (p.DaoType == NativeTypes.ExtendedDateTime && p.FieldType == 26))
                && p.TextSize is null)
            {
                continue;
            }
            return Open("NotModelled.QueryDefParameterType", $"CreateQueryDef PARAMETERS type {p.DaoType} (field {p.FieldType?.ToString() ?? "null"}, size {p.TextSize?.ToString() ?? "none"}): not recorded in r-q39/r-q47/r-q49/r-q75/r-q82");
        }
        return null;
    }

    private static QueryDefinitionCompilation? ValidateParameterName(string name, bool allowFormPath)
    {
        if (allowFormPath && ContainsBangOutsideBrackets(name))
        {
            // evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb (8117ccb851.a1 calls 18, 20, page 46):
            // form-path parameter names such as Forms![Sales Dialog]!StartDate and [__Subform1].Form!OrderID keep per-segment bracketing in MSysQueries.Name1.
            int segStart = 0;
            bool inBracket = false;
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
                        return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef parameter path '{name}' has an empty segment");
                    }
                    string seg = name[segStart..i];
                    QueryDefinitionCompilation? segRefusal = seg[0] == '['
                        ? ValidateBracketedSegment(seg, name)
                        : ValidatePlainIdentifier(seg, "parameter path segment");
                    if (segRefusal is not null)
                    {
                        return segRefusal;
                    }
                    segStart = i + 1;
                }
            }
            return inBracket
                ? Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef parameter path '{name}' has an unclosed bracket")
                : null;
        }
        if (name.Length >= 3 && name[0] == '[' && name[^1] == ']')
        {
            return ValidateBracketedSegment(name, name);
        }
        return ValidatePlainIdentifier(name, "parameter name");
    }

    private static bool ContainsBangOutsideBrackets(string name)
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
            else if (c == '!' && !inBracket)
            {
                return true;
            }
        }
        return false;
    }

    private static QueryDefinitionCompilation? ValidateBracketedSegment(string segment, string fullName)
    {
        if (segment.Length < 3 || segment[0] != '[' || segment[^1] != ']')
        {
            return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef parameter name '{fullName}' has malformed bracket delimiters");
        }
        ReadOnlySpan<char> inner = segment.AsSpan(1, segment.Length - 2);
        if (inner.IsWhiteSpace())
        {
            return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef parameter name '{fullName}' is whitespace-only");
        }
        foreach (char c in inner)
        {
            if (c is '[' or ']' || char.IsControl(c))
            {
                return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef parameter name '{fullName}' contains disallowed control/bracket characters");
            }
        }
        return null;
    }

    private static readonly HashSet<string> ReservedSqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "ORDER", "GROUP", "BY", "HAVING", "AS", "INTO", "SET", "VALUES",
        "UNION", "ALL", "DISTINCT", "DISTINCTROW", "TOP", "PARAMETERS", "TRANSFORM", "PIVOT", "IN",
        "ON", "JOIN", "INNER", "LEFT", "RIGHT", "UPDATE", "DELETE", "INSERT", "CREATE", "ALTER",
        "DROP", "TABLE", "WITH", "AND", "OR", "NOT", "IS", "NULL", "LIKE", "BETWEEN", "TRUE", "FALSE", "YES", "NO", "OFF",
    };

    /// <summary>
    /// Validates a stored <c>MSysQueries</c> <c>Name1</c>/<c>Name2</c> identifier for the delimited-identifier
    /// QueryDef roles recorded in <c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c>
    /// (<c>3ecc609562.a1</c> calls 131-171: <c>SELECT</c> single-table <c>FROM</c>, <c>INSERT ... VALUES</c> target
    /// table/columns, unqualified <c>UPDATE</c> target table/columns, and single-table <c>DELETE</c> target table).
    /// Bracketed names containing <c>'.'</c> fail with ACE 3126 (<c>"Invalid bracketing of name '[...]'."</c>);
    /// spaces, hyphens, reserved keywords, and backtick-unwrapped names are stored unbracketed in <c>Name1</c>/<c>Name2</c>
    /// and re-bracketed by <c>QuerySql</c> on render.
    /// </summary>
    private static QueryDefinitionCompilation? ValidateStoredIdentifier(string? name, string role)
    {
        if (name is null)
        {
            return null;
        }
        if (name.Contains('.'))
        {
            return QueryDefinitionCompilation.Fail(
                SqlFailure.Ace(SqlPhase.Parse, 3126, $"Invalid bracketing of name '[{name}]'."));
        }
        if (name.Length == 0 || name.Length > 64 || !(char.IsLetter(name[0]) || name[0] == '_') || name[^1] == ' ')
        {
            return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef {role} '{name}' requires unrecorded delimiter handling (not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb)");
        }
        foreach (char c in name)
        {
            bool valid = char.IsLetterOrDigit(c)
                || c == '_'
                || c == ' '
                || c == '-'
                || (c > 0x7F && !char.IsWhiteSpace(c) && !char.IsControl(c));
            if (!valid)
            {
                return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef {role} '{name}' contains delimiter character '{c}' not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
            }
        }
        return null;
    }

    private static QueryDefinitionCompilation? ValidatePlainIdentifier(string? name, string role)
    {
        if (name is null)
        {
            return null;
        }
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_') || ReservedSqlKeywords.Contains(name))
        {
            return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef {role} '{name}' requires delimiter bracketing (MSysQueries Name1/Name2 bracketing is not recorded in r-q39)");
        }
        foreach (char c in name)
        {
            // r-cat-1/create-accdb-queries & r-cat-1/sql-round-trip (QUnicode: SELECT ID AS [Bä€] ...):
            // MSysQueries stores non-ASCII non-whitespace/non-control characters unbracketed and QuerySql renders them verbatim.
            bool valid = char.IsLetterOrDigit(c)
                || c == '_'
                || (c > 0x7F && !char.IsWhiteSpace(c) && !char.IsControl(c));
            if (!valid)
            {
                return Open("NotModelled.QueryDefDelimitedIdentifier", $"CreateQueryDef {role} '{name}' requires delimiter bracketing (MSysQueries Name1/Name2 bracketing is not recorded in r-q39)");
            }
        }
        return null;
    }

    private static void EmitParameters(RowBuilder b, IReadOnlyList<ParameterDeclaration> parameters)
    {
        foreach (ParameterDeclaration p in parameters)
        {
            short storedFlag = p.FieldType == 0 ? (short)0 : (short)p.DaoType;
            b.AddParameter(p.Name, storedFlag, p.TextSize);
        }
    }

    private static string LeadKeyword(string sql)
    {
        int nul = sql.IndexOf('\0', StringComparison.Ordinal);
        ReadOnlySpan<char> span = (nul >= 0 ? sql.AsSpan(0, nul) : sql.AsSpan()).TrimStart();
        if (StartsWithKeyword(span, "PARAMETERS"))
        {
            int semi = SqlParser.FindTopLevelSemicolon(span);
            if (semi < 0)
            {
                // Incomplete PARAMETERS clause: let SqlParser report ACE's 3139.
                return "SELECT";
            }
            span = span[(semi + 1)..].TrimStart();
        }
        if (span.Length == 0)
        {
            return "";
        }
        if (span[0] == '(')
        {
            return "(";
        }
        int end = 0;
        while (end < span.Length && (char.IsLetterOrDigit(span[end]) || span[end] == '_'))
        {
            end++;
        }
        return span[..end].ToString();
    }

    private static bool StartsWithKeyword(ReadOnlySpan<char> text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
        && (text.Length == word.Length || !(char.IsLetterOrDigit(text[word.Length]) || text[word.Length] == '_'));

    private static bool ContainsSubquery(Fragment? fragment) =>
        fragment?.Syntax.Root is { } root
        && BoundSelect.Walk(root).Any(static n =>
            n.Kind is CalcDb.Expressions.SyntaxKind.Subquery
                or CalcDb.Expressions.SyntaxKind.Exists
                or CalcDb.Expressions.SyntaxKind.InSubquery
                or CalcDb.Expressions.SyntaxKind.QuantifiedComparison);

    private static QueryDefinitionCompilation Open(string name, string detail) =>
        QueryDefinitionCompilation.Fail(SqlFailure.Open(SqlPhase.Parse, name, detail));

    private sealed class RowBuilder
    {
        private readonly List<QueryRow> _rows = [];
        private readonly Dictionary<byte, int> _ordinals = [];
        private bool _lvExtraStickyZero;

        public RowBuilder(short startFlag = 0)
        {
            // Every saved query begins with Start (0x00, Flag=0 for DAO / Flag=1 for ADO VIEW/PROCEDURE) followed by End (0xFF, Flag=null).
            Add(QueryAttributes.Start, flag: startFlag);
            Add(QueryAttributes.End);
        }

        public void AddParameter(string name, short nativeType, int? textSize)
        {
            // r-ado-1b/create-main & create-mdb (QSet: PARAMETERS pS Text(50), pI Long):
            // once a Text(n) parameter sets _lvExtraStickyZero, subsequent non-Text Parameter rows also store LvExtra = 0.
            Add(QueryAttributes.Parameter, flag: nativeType, lvExtra: textSize, name1: name);
            if (textSize is not null)
            {
                // r-q39-querydef-bytes/select-params-accdb & select-params-mdb: after a Text(n) parameter sets LvExtra,
                // every later MSysQueries row of the same query stores LvExtra = 0 instead of Null.
                _lvExtraStickyZero = true;
            }
        }

        public void Add(byte attribute, short? flag = null, int? lvExtra = null, string? name1 = null, string? name2 = null, string? expression = null, bool overrideSticky = false)
        {
            int next = _ordinals.TryGetValue(attribute, out int prev) ? prev + 1 : 1;
            _ordinals[attribute] = next;
            byte[] order = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(order, next);
            int? storedLvExtra = overrideSticky ? lvExtra : (lvExtra ?? (_lvExtraStickyZero ? 0 : null));
            _rows.Add(new QueryRow(default, 0, attribute, expression, flag, storedLvExtra, name1, name2, order));
        }

        public IReadOnlyList<QueryRow> Build() => _rows;
    }
}
