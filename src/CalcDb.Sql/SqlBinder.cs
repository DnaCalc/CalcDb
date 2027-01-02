using System.Globalization;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

public sealed partial class BoundSelect
{
    /// <summary>Parse and bind a statement.</summary>
    public static BoundSelect? Prepare(string sql, ISqlDatabase database, out SqlFailure? failure, bool ansi92Like = false, ExpressionHostContext? hostContext = null) =>
        Prepare(sql, database, out failure, ansi92Like, hostContext, bindContext: null);

    internal static BoundSelect? Prepare(string sql, ISqlDatabase database, out SqlFailure? failure, bool ansi92Like, ExpressionHostContext? hostContext, SqlBindContext? bindContext)
    {
        SelectSyntax? syntax = SqlParser.Parse(sql, out failure);
        return syntax is null ? null : Bind(syntax, database, ownsSyntax: true, parameters: [], out failure, ansi92Like: ansi92Like, hostContext: hostContext, bindContext: bindContext, allowCorrelatedExistsTop: bindContext is null || bindContext.RecursionDepth == 0);
    }

    /// <summary>
    /// Bind a parsed statement; it takes the syntax over (disposed with the binding, or at once on failure). The
    /// declarations bind first (II-11 §2), then the arms, each in its own scope, then a union's output shape (§15).
    /// </summary>
    public static BoundSelect? Bind(SelectSyntax syntax, ISqlDatabase database, out SqlFailure? failure, bool ansi92Like = false, ExpressionHostContext? hostContext = null) =>
        Bind(syntax, database, ownsSyntax: true, parameters: [], out failure, ansi92Like: ansi92Like, hostContext: hostContext, allowCorrelatedExistsTop: true);

    internal static BoundSelect? BindWithParameters(
        SelectSyntax syntax,
        ISqlDatabase database,
        List<QueryParameter> parameters,
        out SqlFailure? failure,
        bool allowRepeatedSingleSourceColumn = false,
        bool allowDuplicateOutputNames = false,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null) =>
        Bind(syntax, database, ownsSyntax: false, parameters, out failure, allowRepeatedSingleSourceColumn, allowDuplicateOutputNames: allowDuplicateOutputNames, ansi92Like: ansi92Like, hostContext: hostContext, isActionSelect: true);

    internal static BoundSelect? BindSubquery(
        SelectSyntax syntax,
        ISqlDatabase database,
        List<QueryParameter> parameters,
        OuterScopeChain outerChain,
        out SqlFailure? failure,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null) =>
        Bind(syntax, database, ownsSyntax: false, parameters, out failure, allowRepeatedSingleSourceColumn: false, outerChain: outerChain, ansi92Like: ansi92Like, hostContext: hostContext, bindContext: bindContext);

    internal static BoundSelect? BindDomainAggregate(
        string domainName,
        string exprText,
        ExpressionSyntax exprSyntax,
        string criteriaText,
        ExpressionSyntax? criteriaSyntax,
        ISqlDatabase database,
        out SqlFailure? failure,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null)
    {
        string source = criteriaText.Length > 0
            ? $"SELECT {exprText} FROM [{domainName}] WHERE {criteriaText}"
            : $"SELECT {exprText} FROM [{domainName}]";
        var syntax = new SelectSyntax(source);
        const int exprStart = 7;
        int exprEnd = exprStart + exprText.Length;
        int fromStart = exprEnd + 6;
        syntax.Items.Add(new SelectItem(new Fragment(exprSyntax, exprStart, exprEnd), Star: false, StarSource: null, Alias: null, Offset: exprStart));
        syntax.From.Add(new NamedSource(domainName, Alias: null, Offset: fromStart));
        if (criteriaSyntax is not null && criteriaText.Length > 0)
        {
            int critStart = source.Length - criteriaText.Length;
            syntax.Where = new Fragment(criteriaSyntax, critStart, source.Length);
        }
        BoundSelect? plan = Bind(
            syntax,
            database,
            ownsSyntax: false,
            parameters: [],
            out failure,
            ansi92Like: ansi92Like || database.Context.Ansi92Like,
            hostContext: hostContext,
            bindContext: bindContext);
        if (plan is not null)
        {
            plan.IsDomainAggregate = true;
        }
        return plan;
    }

    internal static BoundSelect? BindDomainQuerySource(
        string domainName,
        bool isCountStar,
        string exprText,
        ExpressionSyntax? exprSyntax,
        string criteriaText,
        ExpressionSyntax? criteriaSyntax,
        ISqlDatabase database,
        out SqlFailure? failure,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null)
    {
        ExpressionSyntax? countOneSyntax = null;
        try
        {
            string itemText = isCountStar ? "1" : exprText;
            ExpressionSyntax itemSyntax = isCountStar
                ? (countOneSyntax = ExpressionSyntax.Parse("1"))
                : exprSyntax!;
            string source = criteriaText.Length > 0
                ? $"SELECT {itemText} FROM [{domainName}] WHERE {criteriaText}"
                : $"SELECT {itemText} FROM [{domainName}]";
            var syntax = new SelectSyntax(source);
            const int exprStart = 7;
            int exprEnd = exprStart + itemText.Length;
            int fromStart = exprEnd + 6;
            syntax.Items.Add(new SelectItem(new Fragment(itemSyntax, exprStart, exprEnd), Star: false, StarSource: null, Alias: null, Offset: exprStart));
            syntax.From.Add(new NamedSource(domainName, Alias: null, Offset: fromStart));
            if (criteriaSyntax is not null && criteriaText.Length > 0)
            {
                int critStart = source.Length - criteriaText.Length;
                syntax.Where = new Fragment(criteriaSyntax, critStart, source.Length);
            }
            BoundSelect? plan = Bind(
                syntax,
                database,
                ownsSyntax: false,
                parameters: [],
                out failure,
                ansi92Like: ansi92Like || database.Context.Ansi92Like,
                hostContext: hostContext,
                bindContext: bindContext);
            if (plan is not null)
            {
                plan.IsDomainAggregate = true;
                plan.SuppressUnboundExpressionProjection = true;
            }
            return plan;
        }
        finally
        {
            countOneSyntax?.Dispose();
        }
    }

    internal static BoundSelect? BindUpdateSources(
        SelectSyntax syntax,
        ISqlDatabase database,
        List<QueryParameter> parameters,
        out SqlFailure? failure,
        ExpressionHostContext? hostContext = null)
    {
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var bound = new BoundSelect(syntax, database.Context, parameters, ownsSyntax: false, effectiveHostContext);
        bound.BoundSchemaGeneration = database.SchemaGeneration;
        failure = new Binder(bound, syntax, database, allowRepeatedSingleSourceColumn: false).RunFromOnly();
        if (failure is not null)
        {
            bound.Dispose();
            return null;
        }
        bound.Portability = bound.ComputePortability();
        return bound;
    }

    private static BoundSelect? Bind(
        SelectSyntax syntax,
        ISqlDatabase database,
        bool ownsSyntax,
        List<QueryParameter> parameters,
        out SqlFailure? failure,
        bool allowRepeatedSingleSourceColumn = false,
        OuterScopeChain? outerChain = null,
        bool allowDuplicateOutputNames = false,
        bool allowViewExpansion = true,
        HashSet<string>? expandingViews = null,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null,
        bool allowCorrelatedExistsTop = false,
        bool isActionSelect = false)
    {
        SqlBindContext effectiveBindContext = bindContext ?? new SqlBindContext(allowViewExpansion, expandingViews, recursionDepth: 0);
        ExpressionContext context = ansi92Like ? database.Context.WithAnsi92Like(true) : database.Context;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var bound = new BoundSelect(syntax, context, parameters, ownsSyntax, effectiveHostContext);
        bound.BoundSchemaGeneration = database.SchemaGeneration;
        if (effectiveBindContext.RecursionDepth > SqlBindContext.MaxRecursionDepth)
        {
            failure = SqlFailure.Ace(SqlPhase.Bind, 3360, "Query is too complex.");
            bound.Dispose();
            return null;
        }
        failure = bound.Declare(syntax.Parameters);
        if (failure is null && ownsSyntax && CountSelects(syntax) > 50)
        {
            // qualified.md R-SQL-1 SQL-B: 50 SELECT keywords open, 51 fail 3360 (r-sql-13b/union-arm-count: 50 top-level
            // arms open, 51 fail; 50 arms inside a derived table = 51 SELECT keywords and fail 3360).
            failure = SqlFailure.Ace(SqlPhase.Bind, 3360, "Query is too complex.");
        }
        if (failure is null && syntax.IsUnion)
        {
            failure = bound.BindUnion(database, outerChain, effectiveBindContext, isActionSelect);
        }
        else if (failure is null)
        {
            failure = new Binder(bound, syntax, database, allowRepeatedSingleSourceColumn, outerChain, allowDuplicateOutputNames, effectiveBindContext, allowCorrelatedExistsTop: allowCorrelatedExistsTop, isActionSelect: isActionSelect).Run();
        }
        if (failure is not null)
        {
            bound.Dispose();
            return null;
        }
        bound.CheckParameterCount();
        bound.Portability = bound.ComputePortability();
        return bound;
    }

    /// <summary>
    /// A union (II-11 §15; qualified.md R-SQL-1 SQL-UNION-01..04): each arm bound in its own scope with the statement's
    /// parameters, the output columns named by the first arm and typed by <see cref="UnionTypes"/>, and the final ORDER
    /// BY over those columns. Arms of different arity fail 3307.
    /// </summary>
    private SqlFailure? BindUnion(ISqlDatabase database, OuterScopeChain? outerChain = null, SqlBindContext? bindContext = null, bool isActionSelect = false)
    {
        Arms = [];
        var syntaxes = new List<SelectSyntax> { _syntax };
        foreach (UnionArm arm in _syntax.Unions)
        {
            syntaxes.Add(arm.Select);
            ArmAll.Add(arm.All);
        }
        foreach (SelectSyntax s in syntaxes)
        {
            var arm = new BoundSelect(s, Context, ParameterList, ownsSyntax: false, HostContext);
            Arms.Add(arm);
            if (new Binder(arm, s, database, allowRepeatedSingleSourceColumn: false, outerChain: outerChain, bindContext: bindContext, isUnionArm: true, isActionSelect: isActionSelect).Run() is { } armFailure)
            {
                return armFailure;
            }
            arm.Portability = arm.ComputePortability();
        }
        if (Arms.Any(a => a.HasForeignParameterMarker || a.HasQuestionParameterMarker))
        {
            return SqlFailure.Open(SqlPhase.Bind, "NotModelled.ParameterMarker", "foreign parameter marker (@/:/?) in a UNION query is not recorded");
        }
        int width = Arms[0].ColumnList.Count;
        if (Arms.Any(a => a.ColumnList.Count != width))
        {
            return SqlFailure.Ace(SqlPhase.Bind, 3307, "The number of columns in the two selected tables or queries of a union query do not match.");
        }
        var conversions = new UnionConversion[width];
        var sizes = new int?[width];
        var columnOpen = new string?[width];
        for (int i = 0; i < width; i++)
        {
            if (UnionTypes.Column(Arms, ArmAll, i, out conversions[i], out sizes[i]) is { } typeFailure)
            {
                if (ParameterList.Count > 0 && Arms.Any(a => a.ColumnList[i].TypeOpen == "NotModelled.ParameterFieldType"))
                {
                    UnionTypeFailure ??= typeFailure;
                    columnOpen[i] = typeFailure.NotModelled;
                    continue;
                }
                return typeFailure;
            }
        }
        var output = new UnionScope(Arms[0].ColumnList, Arms[0].SourceList, conversions);
        for (int i = 0; i < width; i++)
        {
            if (columnOpen[i] is { } openName)
            {
                ExpressionProgram fallback = ExpressionProgram.Bind(
                    new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Null, Value = ScalarLiterals.Null },
                    output,
                    Context,
                    HostContext,
                    out _)!;
                ColumnList.Add(new ResultColumn(Arms[0].ColumnList[i].Name, fallback)
                {
                    TypeRule = ColumnTypeRule.NotModelled,
                    TypeOpen = openName,
                    Origin = ColumnOrigin.Union,
                    SourceTable = "",
                    SourceField = "",
                });
                continue;
            }
            UnionConversion conversion = conversions[i];
            int? size = sizes[i];
            bool isExtDt = conversion.DaoType == 26;
            bool isGuid = conversion.DaoType == 15;
            bool allowBinarySlot = conversion.Target == (VarType.Array | VarType.UI1) && !isExtDt;
            var slotSchema = new FixedDerivedSlot(new SlotBinding(i, conversion.Target, conversion.DaoType == 1 ? StaticType.Boolean : StaticType.Value, OperandOrigin.Derived, IsExtendedDateTime: isExtDt, IsGuid: isGuid, AllowBareBinary: allowBinarySlot, AllowBareGuid: isGuid));
            ExpressionProgram program = ExpressionProgram.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = Arms[0].ColumnList[i].Name }, slotSchema, Context, HostContext, out ExpressionFailure? f, allowBareBinary: allowBinarySlot, allowBareGuid: isGuid)!;
            if (f is not null)
            {
                return SqlFailure.Of(f, SqlPhase.Bind, Source, 0, Source.Length);
            }
            ColumnList.Add(new ResultColumn(Arms[0].ColumnList[i].Name, program)
            {
                TypeRule = ColumnTypeRule.Bound,
                FieldType = UnionTypes.DaoType(conversion),
                Size = size,
                DecimalPrecision = conversion.DecimalPrecision,
                DecimalScale = conversion.DecimalScale,
                Origin = ColumnOrigin.Union,
                SourceTable = "",
                SourceField = "",
                Union = conversion,
            });
        }
        foreach (OrderItem o in _syntax.UnionOrderBy)
        {
            SyntaxNode root = o.Expression.Syntax.Root!;
            int sign = 1;
            SyntaxNode numNode = root;
            if (root is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } neg })
            {
                sign = -1;
                numNode = neg;
            }
            if (numNode is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } && numNode.Value.Vt == (ushort)VarType.I4)
            {
                long raw = sign * numNode.Value.Int64;
                if (raw < 1 || raw > width)
                {
                    // r-sql-13b/union-order-by-forms call 55 & r-cat-1/order-variants (#64-#66, #94-#97): 3070 precedes 3351.
                    return SqlFailure.Ace(SqlPhase.Bind, 3070, $"The Microsoft Access database engine does not recognize '{o.Expression.Text(Source).Trim()}' as a valid field name or expression.");
                }
            }
        }
        foreach (OrderItem o in _syntax.UnionOrderBy)
        {
            if (o.Expression.Syntax.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } numNode)
            {
                if (numNode.Value.Vt == (ushort)VarType.I4)
                {
                    int pos = (int)numNode.Value.Int64;
                    if (pos >= 1 && pos <= width)
                    {
                        // r-sql-13b/union-order-by-forms calls 45 (ORDER BY 1 DESC) and 105 (ORDER BY 2, 1):
                        // 1-based ordinal selects slot (pos - 1) directly (safe even with duplicate output column names).
                        UnionConversion conv = conversions[pos - 1];
                        bool posGuid = conv.DaoType == 15;
                        var posSchema = new FixedDerivedSlot(new SlotBinding(
                            pos - 1,
                            conv.Target,
                            conv.DaoType == 1 ? StaticType.Boolean : StaticType.Value,
                            OperandOrigin.Derived,
                            IsExtendedDateTime: conv.DaoType == 26,
                            IsGuid: posGuid,
                            AllowBareBinary: conv.DaoType is 9 or 11,
                            AllowBareGuid: posGuid));
                        ExpressionProgram? posKey = ExpressionProgram.Bind(
                            new SyntaxNode { Kind = SyntaxKind.Name, Text = Arms[0].ColumnList[pos - 1].Name },
                            posSchema,
                            Context,
                            HostContext,
                            out ExpressionFailure? pf,
                            allowBareBinary: conv.DaoType == 9,
                            allowBareGuid: posGuid);
                        if (pf is not null)
                        {
                            return SqlFailure.Of(pf, SqlPhase.Bind, Source, o.Expression.Start, o.Expression.End);
                        }
                        Order.Add(new OrderKey(posKey!, o.Descending, MemoPrefix: conv.DaoType == 12, IsGuid: posGuid));
                        continue;
                    }
                    return SqlFailure.Ace(SqlPhase.Bind, 3070, $"The Microsoft Access database engine does not recognize '{o.Expression.Text(Source).Trim()}' as a valid field name or expression.");
                }
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.OrderByNumber", "ORDER BY a non-integer number over a union");
            }
            if (o.Expression.Syntax.Root is not { Kind: SyntaxKind.Name })
            {
                // r-sql-13b/union-order-by-forms calls 65 (v + 1 -> v+1) and 145 (IIf(v Is Null, 0, 1) -> IIf(v Is Null,0,1)):
                // non-column ORDER BY expression over a union fails 3351 with operator/comma spaces compacted.
                string compacted = CompactExpressionQuote(o.Expression.Text(Source).Trim());
                return SqlFailure.Ace(SqlPhase.Bind, 3351, $"The ORDER BY expression ({compacted}) includes fields that are not selected by the query. Only those fields requested in the first query can be included in an ORDER BY expression.");
            }
            UnionConversion? namedConv = output.Substitute(o.Expression.Syntax.Root!) is { } namedSlot
                && namedSlot.Slot >= 0
                && namedSlot.Slot < conversions.Length
                ? conversions[namedSlot.Slot]
                : null;
            bool namedGuid = namedConv?.DaoType == 15;
            ExpressionProgram? key = ExpressionProgram.Bind(
                o.Expression.Syntax.Root!,
                output,
                Context,
                HostContext,
                out ExpressionFailure? f,
                allowBareBinary: namedConv?.DaoType == 9,
                allowBareGuid: namedGuid);
            if (f is not null)
            {
                return SqlFailure.Of(f, SqlPhase.Bind, Source, o.Expression.Start, o.Expression.End);
            }
            Order.Add(new OrderKey(key!, o.Descending, MemoPrefix: namedConv?.DaoType == 12, IsGuid: namedGuid));
        }
        return null;
    }

    private sealed partial class Binder(BoundSelect bound, SelectSyntax syntax, ISqlDatabase database, bool allowRepeatedSingleSourceColumn = false, OuterScopeChain? outerChain = null, bool allowDuplicateOutputNames = false, SqlBindContext? bindContext = null, bool isUnionArm = false, bool allowCorrelatedExistsTop = false, bool isActionSelect = false)
    {
        private readonly ExpressionContext _context = bound.Context;
        private readonly ExpressionHostContext? _hostContext = bound.HostContext;
        private readonly SqlBindContext _bindContext = bindContext ?? new SqlBindContext();
        private SourceScope _scope = null!;
        private SqlFailure? _deferredSystemTableFailure;
        private bool _bindingJoinOn;
        private SqlFailure? _mvfJoinBindRefusal;
        private (SyntaxNode Node, CorrelatedExistsTopPlacement Placement)? _topLevelWhereExists;

        private static SqlFailure Open(string name, string detail) => SqlFailure.Open(SqlPhase.Bind, name, detail);

        private SqlFailure Of(ExpressionFailure f, Fragment where) => SqlFailure.Of(f, SqlPhase.Bind, syntax.Source, where.Start, where.End);

        internal static int? InferDomainExpressionFieldType(
            SyntaxNode exprRoot,
            SourceScope scope,
            List<SourceSlot> sources,
            List<BoundSubquery> subqueries,
            ISqlDatabase database,
            ExpressionHostContext? hostContext,
            out bool coerceToText)
        {
            coerceToText = false;
            var dummySyntax = new SelectSyntax("");
            using var dummyBound = new BoundSelect(dummySyntax, database.Context, [], ownsSyntax: false, hostContext);
            dummyBound.SourceList.AddRange(sources);
            dummyBound.Subqueries.AddRange(subqueries);
            try
            {
                var binder = new Binder(dummyBound, dummySyntax, database) { _scope = scope };
                StaticTypeResult st = binder.StaticTypeOf(exprRoot, null);
                coerceToText = st.FieldType == 10 && binder.IsMixedTextOrderConditional(exprRoot);
                // Only commit a static DAO Field.Type when InnerMatchesDao is true so mixed-arm IIf/Switch/Choose,
                // CVar, and nested DLookup expressions evaluate per row without false-positive static rejections.
                return st.InnerMatchesDao ? st.FieldType : null;
            }
            finally
            {
                dummyBound.Subqueries.Clear();
            }
        }

        public SqlFailure? Run()
        {
            if (Sources(allowMixedFrom: true) is { } sourceFailure)
            {
                return sourceFailure;
            }
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Alias is { } a)
                {
                    aliases.Add(a);
                }
            }
            _scope = new SourceScope(bound.SourceList, aliases, bound.ParameterList, syntax.Source, outerChain, BindEmbeddedSubquery, TryBindComplexProperty, bound.ComplexExpansionList, BindEmbeddedSubquery);
            // Unqualified uses bind to a declared parameter before same-named source columns (SourceScope.Substitute),
            // while qualified names (e.g. TG.R) still bind to the table column (SourceScope.Resolve):
            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 173-180).
            if (bound.Tree is { } tree)
            {
                if (JoinChecks(tree) is { } joinFailure)
                {
                    return joinFailure;
                }
                if (ValidateMvfJoinTree(tree) is { } mvfTreeFailure)
                {
                    return mvfTreeFailure;
                }
            }
            bool grouped = syntax.IsCrosstab || syntax.GroupBy.Count > 0 || Expressions().Any(f => Walk(f.Syntax.Root!).Any(n => AggregateOf(n) is not null));
            if (syntax.Where is { } where)
            {
                if (Walk(where.Syntax.Root!).Any(n => AggregateOf(n) is not null))
                {
                    // r-sql-13b/group-aggregate-placement call 5: SELECT g FROM GA WHERE Sum(v) > 5 GROUP BY g -> 3096.
                    return SqlFailure.Ace(SqlPhase.Bind, 3096, $"Cannot have aggregate function in WHERE clause ({CompactExpressionQuote(where.Text(syntax.Source).Trim())}).");
                }
                _scope.InWhere = true;
                // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 call 216):
                // WHERE cannot reference a SELECT-list alias; ACE treats it as an unbound parameter (3061).
                _scope.TreatAliasesAsParameters = true;
                if (allowCorrelatedExistsTop
                    && _bindContext.RecursionDepth == 0
                    && outerChain is null
                    && !isUnionArm
                    && syntax.IntoTarget is null
                    && !syntax.IsCrosstab
                    && !grouped
                    && syntax.Top is null
                    && syntax.Predicate == SelectPredicate.All
                    && bound.Tree is null
                    && bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is null)
                {
                    SyntaxNode whereRoot = where.Syntax.Root!;
                    if (whereRoot.Kind == SyntaxKind.Exists)
                    {
                        _topLevelWhereExists = (whereRoot, CorrelatedExistsTopPlacement.TopLevelWherePositive);
                    }
                    else if (whereRoot is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Not, Left: { Kind: SyntaxKind.Exists } negatedExists })
                    {
                        _topLevelWhereExists = (negatedExists, CorrelatedExistsTopPlacement.TopLevelWhereNegated);
                    }
                }
                SqlFailure? wf;
                try
                {
                    wf = Program(where, _scope, out ExpressionProgram? w);
                    if (wf is null)
                    {
                        bound.SetWhere(w!);
                    }
                }
                finally
                {
                    _topLevelWhereExists = null;
                    _scope.TreatAliasesAsParameters = false;
                    _scope.InWhere = false;
                }
                if (wf is not null)
                {
                    return _deferredSystemTableFailure is not null && wf.Number != 3112
                        ? _deferredSystemTableFailure
                        : wf;
                }
            }
            if (_deferredSystemTableFailure is not null)
            {
                return _deferredSystemTableFailure;
            }
            ClassifyTwoTable();
            ClassifySingleTableWhere();
            if (Aliases(grouped) is { } aliasFailure)
            {
                return aliasFailure;
            }
            SqlFailure? failure = syntax.IsCrosstab
                ? BindCrosstab()
                : grouped ? BindGrouped() : BindPlain();
            if (failure is not null)
            {
                return failure;
            }
            if (bound.ComplexExpansionList.Count > 0
                && bound.Subqueries.Any(static s => s.Kind == SubqueryKind.Exists && s.OuterBindings.Count > 0 && s.Plan.Top is not null))
            {
                return Open("NotModelled.CorrelatedExistsTop", "correlated EXISTS with TOP in a SELECT projecting complex/MVF properties (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
            }
            if (bound.HasMvfInnerJoin)
            {
                foreach (SelectItem item in syntax.Items)
                {
                    if (!item.Star
                        && item.Alias is null
                        && item.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } itemName }
                        && !itemName.Contains('.'))
                    {
                        return Open("NotModelled.MvfInnerJoinUnqualifiedOutput", $"unqualified output column '{itemName}' in an MVF .Value INNER JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                    }
                }
            }
            if (bound.ColumnList.Count > 255)
            {
                // qualified.md R-SQL-1 SQL-B: 255 output columns open, 256 fail 3190.
                return SqlFailure.Ace(SqlPhase.Bind, 3190, "Too many fields defined.");
            }
            if (bound.ShadowedAlias is { } shadowed && !bound.ColumnList.Any(static c => c.FoldsAtOpen))
            {
                return Open("NotModelled.AliasShadowsColumn", $"alias '{shadowed}' is also a field name and is referenced in the statement");
            }
            if (Collisions() is { } collision)
            {
                return collision;
            }
            if (syntax.Predicate == SelectPredicate.Distinct && Distinct() is { } distinctFailure)
            {
                return distinctFailure;
            }
            if (bound.SourceList.Any(s => s.Subquery?.HasForeignParameterMarker == true || s.Subquery?.HasQuestionParameterMarker == true)
                || bound.Subqueries.Any(q => q.Plan.HasForeignParameterMarker || q.Plan.HasQuestionParameterMarker))
            {
                return Open("NotModelled.ParameterMarker", "foreign parameter marker (@/:/?) inside a derived table or subquery is not recorded");
            }
            if (_scope.ForeignParameterMarkerCount > 1)
            {
                return Open("NotModelled.ParameterMarker", "multiple foreign parameter markers (@/:) in one SELECT (not recorded)");
            }
            if (_scope.ForeignParameterMarkerCount == 1)
            {
                if (bound.ParameterList.Count > 1 || syntax.Parameters.Count > 0 || outerChain is not null || bound.IsCrosstab)
                {
                    return Open("NotModelled.ParameterMarker", "foreign parameter marker (@/:) combined with other parameters, subqueries, or crosstab is not recorded");
                }
                bound.HasForeignParameterMarker = true;
            }
            if (_scope.QuestionParameterMarkerCount > 0)
            {
                if (outerChain is not null || bound.IsCrosstab)
                {
                    return Open("NotModelled.ParameterMarker", "positional parameter marker (?) inside a subquery or crosstab is not recorded");
                }
                bound.HasQuestionParameterMarker = true;
                if (_scope.HasNonWhereQuestionParameterMarker)
                {
                    bound.HasNonWhereQuestionParameterMarker = true;
                }
            }
            return null;
        }

        public SqlFailure? RunFromOnly()
        {
            if (Sources(allowMixedFrom: false) is { } sourceFailure)
            {
                return sourceFailure;
            }
            _scope = new SourceScope(bound.SourceList, [], bound.ParameterList, syntax.Source, outerChain, BindEmbeddedSubquery, TryBindComplexProperty, bound.ComplexExpansionList, BindEmbeddedSubquery);
            if (bound.Tree is { } tree)
            {
                if (JoinChecks(tree) is { } joinFailure)
                {
                    return joinFailure;
                }
                if (ValidateMvfJoinTree(tree) is { } mvfTreeFailure)
                {
                    return mvfTreeFailure;
                }
            }
            if (_deferredSystemTableFailure is not null)
            {
                return _deferredSystemTableFailure;
            }
            // Joined UPDATE/DELETE carries its WHERE on ActionSyntax.Where (so syntax.Where is null here) and runs
            // on ResultKind.Snapshot; ClassifyTwoTable enables ProduceTwoTable order and R-SORT-3 collision checks.
            ClassifyTwoTable();
            return null;
        }

        /// <summary>
        /// The aliases (qualified.md "refusals of a SELECT's output"): a repeated alias is 3062, an alias with '!' 3125, in
        /// list order; other punctuation in an alias is not decided.
        /// </summary>
        private SqlFailure? Aliases(bool grouped)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var shadowedAliasesSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int itemIdx = 0; itemIdx < syntax.Items.Count; itemIdx++)
            {
                SelectItem item = syntax.Items[itemIdx];
                if (item.Alias is not { } alias)
                {
                    continue;
                }
                if (alias.Contains('!'))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3125, $"'{alias}' is not a valid name. Make sure that it does not include invalid characters or punctuation and that it is not too long.");
                }
                if (alias.IndexOfAny(['.', '`', '[', ']']) >= 0 || alias.StartsWith(' ') || alias.Any(char.IsControl))
                {
                    return Open("NotModelled.AliasName", $"alias '{alias}': whether ACE takes this punctuation is not recorded");
                }
                if (!seen.Add(alias))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3062, $"Duplicate output alias '{alias}'.");
                }
                // r-sql-1/order-nulls-text (#66: SELECT id AS t, t AS x FROM S ORDER BY t): in a plain single-table
                // non-DISTINCT (non-grouped, non-MakeTable, non-INSERT-SELECT) query, a later bare aliased SELECT item
                // referencing an earlier bare-column (non-parameter, non-chained) shadowing alias resolves to that
                // earlier column (x binds to S.id while ORDER BY t still binds to S.t); undeclared-parameter targets,
                // multi-hop chains, compound expressions, unaliased items, forward refs, WHERE/GROUP BY/HAVING stay refused.
                bool plainBareAlias = !grouped && !allowDuplicateOutputNames && !allowRepeatedSingleSourceColumn
                    && syntax.Predicate != SelectPredicate.Distinct
                    && bound.SourceList.Count == 1
                    && item.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } srcName }
                    && _scope.Slot(srcName) is not null
                    && !_scope.IsDeclaredParameter(srcName)
                    && !shadowedAliasesSeen.Contains(srcName);
                if (_scope.Slot(alias) is not null)
                {
                    shadowedAliasesSeen.Add(alias);
                }
                if (_scope.Slot(alias) is not null && AllExpressions().Any(f => !ReferenceEquals(f, item.Expression)
                    && !syntax.OrderBy.Any(o => ReferenceEquals(o.Expression, f))
                    && !(!grouped && !syntax.IsCrosstab && !isActionSelect && !allowDuplicateOutputNames && !allowRepeatedSingleSourceColumn && syntax.Predicate == SelectPredicate.All && syntax.Top is null && syntax.IntoTarget is null && outerChain is null && _bindContext.RecursionDepth == 0 && bound.SourceList.Count == 1 && bound.SourceList[0].Subquery is null && ReferenceEquals(syntax.Where, f))
                    && !(allowDuplicateOutputNames && syntax.Items.Any(other => ReferenceEquals(other.Expression, f) && other.Alias is null && other.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } bare } && string.Equals(bare, alias, StringComparison.OrdinalIgnoreCase)))
                    && !(plainBareAlias && IsLaterBareAliasedSelectItem(f, itemIdx, alias))
                    && Walk(f.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Name && string.Equals(n.Text, alias, StringComparison.OrdinalIgnoreCase))))
                {
                    // r-sql-1/order-nulls-text: in SELECT id AS t, t AS x FROM S the second t is the alias (x is id), where
                    // a field t exists; which non-ORDER-BY/WHERE clauses take the alias over the field is not recorded.
                    // In ORDER BY, r-sql-13b/order-expression-forms #125/#135 (SELECT id AS g FROM GA ORDER BY g, id / GA.g, id)
                    // proves a name matching a base column resolves to the table column, not the shadowing alias.
                    // In WHERE on a plain single-table SELECT / UNION arm, evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion
                    // (b14a7ad016.a1 calls 24-28: SELECT 1 AS Id, Null AS Tag FROM T WHERE ID = 1 UNION ALL ...) and
                    // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 call 216)
                    // prove WHERE binds strictly to the base table column rather than the shadowing SELECT alias.
                    // Defer the NotModelled.AliasShadowsColumn refusal until after expression binding and open-time constant
                    // folding (r-expr-1b/info-stored-null-handling #11, r-q-wire/obs-engine-versus-expression-errors #24).
                    bound.ShadowedAlias ??= alias;
                }
                if (item.Expression is { } e && Walk(e.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Name && string.Equals(n.Text, alias, StringComparison.OrdinalIgnoreCase)))
                {
                    // r-expr-1/b-integer-conversion: CByte(D) AS d is 3103.
                    return SqlFailure.Ace(SqlPhase.Bind, 3103, $"Circular reference caused by alias '{alias}' in query definition's SELECT list.");
                }
            }
            // r-sql-13b/order-position-forms #105: SELECT id AS v, v AS id FROM GA ORDER BY 1 -> 3103 for alias 'v'.
            // Detect multi-step alias reference cycles in SELECT list order.
            var aliasMap = new Dictionary<string, SyntaxNode>(StringComparer.OrdinalIgnoreCase);
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Alias is { } a && item.Expression?.Syntax.Root is { } r)
                {
                    aliasMap[a] = r;
                }
            }
            if (aliasMap.Count >= 2)
            {
                foreach (SelectItem item in syntax.Items)
                {
                    if (item.Alias is not { } startAlias)
                    {
                        continue;
                    }
                    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var stack = new Stack<string>();
                    stack.Push(startAlias);
                    while (stack.Count > 0)
                    {
                        string cur = stack.Pop();
                        if (!aliasMap.TryGetValue(cur, out SyntaxNode? exprRoot))
                        {
                            continue;
                        }
                        foreach (SyntaxNode n in Walk(exprRoot))
                        {
                            if (n.Kind == SyntaxKind.Name && n.Text is { } dep && aliasMap.ContainsKey(dep))
                            {
                                if (string.Equals(dep, startAlias, StringComparison.OrdinalIgnoreCase))
                                {
                                    return SqlFailure.Ace(SqlPhase.Bind, 3103, $"Circular reference caused by alias '{startAlias}' in query definition's SELECT list.");
                                }
                                if (visited.Add(dep))
                                {
                                    stack.Push(dep);
                                }
                            }
                        }
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Output names that collide. Two or more unaliased field columns of one name from different sources — whether
        /// written qualified (<c>SELECT a.id, b.id</c>, r-sql-1/b-output-names) or expanded by <c>*</c> / <c>s.*</c>
        /// (<c>SELECT * FROM PA INNER JOIN CH …</c>, r-def-cursor-dao/join-field-names-and-lookup) — are named <c>q.f</c>;
        /// inside <c>INSERT INTO T (c1, c2, ...) SELECT ...</c>, repeating an unqualified unaliased base column of a single
        /// non-subquery source table is allowed (evidence/r-q27-autonumber-txn/ins-clean-two-pages, ins-dup-fail-two-pages:
        /// <c>SELECT K, P, P, P, P</c>); other collisions rename by a rule not identified (<c>R.lid, R.lid</c> gives
        /// "Expr1001", "lid"; an alias equal to another column's name renames that column, r-expr-1/b-floating-fidelity).
        /// </summary>
        private static int? BareSourceOf(ResultColumn c)
        {
            if (c.Program.BareField is { } bf)
            {
                return bf.Source;
            }
            if (c.Program.BareSlot is int ds && ds >= DerivedSlot0 && ds < ComplexSlot0)
            {
                return DecodeDerivedSlot(ds).SourceIndex;
            }
            return null;
        }

        private SqlFailure? Collisions()
        {
            if (allowDuplicateOutputNames && bound.SourceList.Count == 1)
            {
                return null;
            }
            foreach (IGrouping<string, ResultColumn> same in bound.ColumnList.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                List<ResultColumn> group = [.. same];
                if (allowRepeatedSingleSourceColumn
                    && bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is null
                    && group.All(c => c.Program.BareField is { Source: 0 }
                        && c.Root is { Kind: SyntaxKind.Name, Text: { } nameText }
                        && !nameText.Contains('.')
                        && !syntax.Items.Any(i => i.Alias is not null && ReferenceEquals(i.Expression?.Syntax.Root, c.Root))))
                {
                    continue;
                }
                bool unaliasedQualifiedOrStar = group.All(c => BareSourceOf(c) is int srcIdx
                    && (c.Root is null
                        ? bound.SourceList[srcIdx].ScopeName.Length > 0
                        : (c.Root is { Kind: SyntaxKind.Name, Text: { } t } && t.Contains('.')
                            && !syntax.Items.Any(i => i.Alias is { } a && ReferenceEquals(i.Expression?.Syntax.Root, c.Root)))));
                if (unaliasedQualifiedOrStar && group.Select(BareSourceOf).Distinct().Count() == group.Count)
                {
                    foreach (ResultColumn c in group)
                    {
                        int at = bound.ColumnList.IndexOf(c);
                        string qualifiedName = c.Root is null
                            ? $"{bound.SourceList[BareSourceOf(c)!.Value].ScopeName}.{c.Name}"
                            : c.Root.Text!;
                        ResultColumn qualified = Renamed(c, qualifiedName);
                        qualified.IsCollisionDisambiguated = true;
                        bound.ColumnList[at] = qualified;
                    }
                    continue;
                }
                if (!allowRepeatedSingleSourceColumn
                    && group.Count == 2
                    && BareSourceOf(group[0]) is int s0
                    && BareSourceOf(group[1]) is int s1
                    && s0 == s1
                    && group[0].Root is { Kind: SyntaxKind.Name }
                    && group[1].Root is { Kind: SyntaxKind.Name }
                    && !syntax.Items.Any(i => i.Alias is not null && (ReferenceEquals(i.Expression?.Syntax.Root, group[0].Root) || ReferenceEquals(i.Expression?.Syntax.Root, group[1].Root))))
                {
                    // r-sql-1/b-output-names #26 (SELECT L.*, R.lid, R.lid -> "Expr1001", "lid") and
                    // r-sql-13b/sub-derived-table-forms #85 (SELECT a, a FROM JA -> "Expr1000", "a"):
                    // an unaliased same-source duplicate pair renames the first to Expr{1000 + itemIndex} and keeps the second.
                    int itemIndex = syntax.Items.FindIndex(i => i.Alias is null && ReferenceEquals(i.Expression?.Syntax.Root, group[0].Root));
                    if (itemIndex >= 0)
                    {
                        string renamed = $"Expr{1000 + itemIndex}";
                        if (!bound.ColumnList.Any(c => string.Equals(c.Name, renamed, StringComparison.OrdinalIgnoreCase)))
                        {
                            int at = bound.ColumnList.IndexOf(group[0]);
                            bound.ColumnList[at] = Renamed(group[0], renamed);
                            continue;
                        }
                    }
                }
                return Open("NotModelled.DuplicateOutputName", $"two output columns named '{same.Key}' (ACE renames one by a rule not identified)");
            }
            return null;
        }

        /// <summary>Every expression of the arm: the select items, WHERE, GROUP BY, HAVING and ORDER BY.</summary>
        private IEnumerable<Fragment> AllExpressions()
        {
            foreach (Fragment f in Expressions())
            {
                yield return f;
            }
            if (syntax.Where is { } w)
            {
                yield return w;
            }
            foreach (Fragment g in syntax.GroupBy)
            {
                yield return g;
            }
        }

        private IEnumerable<Fragment> Expressions()
        {
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Expression is { } e)
                {
                    yield return e;
                }
            }
            if (syntax.Having is { } h)
            {
                yield return h;
            }
            foreach (OrderItem o in syntax.OrderBy)
            {
                yield return o.Expression;
            }
        }

        private SqlFailure? Program(Fragment fragment, ExpressionSchema scope, out ExpressionProgram? program, bool allowBareBinary = false, bool allowBareGuid = false, bool allowBareComplex = false) =>
            Program(fragment.Syntax.Root!, fragment, scope, out program, allowBareBinary, allowBareGuid, allowBareComplex);

        private SqlFailure? Program(SyntaxNode node, Fragment fragment, ExpressionSchema scope, out ExpressionProgram? program, bool allowBareBinary = false, bool allowBareGuid = false, bool allowBareComplex = false)
        {
            _mvfJoinBindRefusal = null;
            program = ExpressionProgram.Bind(node, scope, _context, _hostContext, out ExpressionFailure? failure, allowBareBinary, allowBareGuid, allowBareComplex);
            if (_mvfJoinBindRefusal is { } mvfRefusal)
            {
                _mvfJoinBindRefusal = null;
                _ = program?.ReleaseHostFunctions();
                program = null;
                return mvfRefusal;
            }
            if (failure is null)
            {
                return null;
            }
            SqlFailure f = Of(failure, fragment);
            // r-sql-13b/group-aggregate-placement, group-expression-forms, r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*:
            // CompactExpressionQuote produces ACE's exact 3122 excerpt ('h='x'', 'v Mod 2', 'g', 'Left(S,2)').
            return f.Number == 3122 ? f with { ExcerptExact = true, Quote = SqlFailure.AggregateExpression } : f;
        }

        private SyntaxNode ExpandPriorAliases(SyntaxNode node, Dictionary<string, SyntaxNode> priorAliases)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is { } name
                && priorAliases.TryGetValue(name, out SyntaxNode? target)
                && _scope.Slot(name) is null
                && !_scope.IsDeclaredParameter(name))
            {
                return target;
            }
            SyntaxNode? newLeft = node.Left is { } left ? ExpandPriorAliases(left, priorAliases) : null;
            SyntaxNode? newRight = node.Right is { } right ? ExpandPriorAliases(right, priorAliases) : null;
            SyntaxNode[]? newItems = null;
            if (node.Items.Count > 0)
            {
                for (int i = 0; i < node.Items.Count; i++)
                {
                    SyntaxNode child = node.Items[i];
                    SyntaxNode expanded = ExpandPriorAliases(child, priorAliases);
                    if (newItems is null && !ReferenceEquals(expanded, child))
                    {
                        newItems = [.. node.Items];
                    }
                    if (newItems is not null)
                    {
                        newItems[i] = expanded;
                    }
                }
            }
            if (ReferenceEquals(newLeft, node.Left) && ReferenceEquals(newRight, node.Right) && newItems is null)
            {
                return node;
            }
            return new SyntaxNode
            {
                Kind = node.Kind,
                Operation = node.Operation,
                Literal = node.Literal,
                Value = node.Value,
                Text = node.Text,
                RawText = node.RawText,
                Bracketed = node.Bracketed,
                IsParameterMarker = node.IsParameterMarker,
                Alike = node.Alike,
                Bytes = node.Bytes,
                Negated = node.Negated,
                DoubledDelimiter = node.DoubledDelimiter,
                Left = newLeft,
                Right = newRight,
                Items = newItems ?? node.Items,
                Subquery = node.Subquery,
                QuantifierAll = node.QuantifierAll,
                Offset = node.Offset,
                CloseOffset = node.CloseOffset,
            };
        }

        private SqlFailure? BindPlain()
        {
            if (syntax.Having is { } having)
            {
                // evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts calls 29-37:
                // HAVING without GROUP BY or aggregates fails 3091 before column/expression validation.
                return SqlFailure.Ace(SqlPhase.Bind, 3091, $"HAVING clause ({CompactExpressionQuote(having.Text(syntax.Source).Trim())}) without grouping or aggregation.");
            }
            // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 208-215):
            // a SELECT expression may reference an earlier sibling SELECT alias when unshadowed by source columns.
            var priorAliases = new Dictionary<string, SyntaxNode>(StringComparer.OrdinalIgnoreCase);
            var shadowedExpandedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
            // (b7e897c326.a1 calls 74-78 qTableStarPlusStar): plain unaliased single-table SELECT T.*, * FROM T [ORDER BY ...]
            // deduplicates the trailing bare * ("Output All Fields") so T's columns appear once (Fields.Count = T.Columns.Count)
            // while still binding ORDER BY below.
            bool deduplicateTableStarPlusStar =
                syntax.Items is [{ Star: true, StarSource: { } tableStarQual }, { Star: true, StarSource: null }]
                && bound.SourceList.Count == 1
                && bound.SourceList[0].Subquery is null
                && syntax.From is [NamedSource { Alias: null }]
                && syntax.Predicate == SelectPredicate.All
                && syntax.Top is null
                && syntax.Where is null
                && syntax.Parameters.Count == 0
                && !syntax.WithOwnerAccess
                && syntax.IntoTarget is null
                && string.Equals(tableStarQual, bound.SourceList[0].ScopeName, StringComparison.OrdinalIgnoreCase);
            // evidence/r-def-expr-sql/sql-nonstandard-clauses-select calls 238, 245:
            // plain single-unaliased-table "SELECT *, ID FROM Dm" and "SELECT ID, * FROM Dm WHERE ID = 1"
            // deduplicate the bare unqualified column so each table column appears once (Fields.Count = T.Columns.Count).
            string? deduplicatedStarColumn = null;
            bool skipBareColAfterStar = false;
            if (!deduplicateTableStarPlusStar
                && bound.SourceList.Count == 1
                && bound.SourceList[0].Subquery is null
                && syntax.From is [NamedSource { Alias: null }]
                && syntax.Predicate == SelectPredicate.All
                && syntax.Top is null
                && syntax.Parameters.Count == 0
                && !syntax.WithOwnerAccess
                && syntax.IntoTarget is null
                && syntax.Items.Count == 2)
            {
                if (syntax.Items[0] is { Star: true, StarSource: null }
                    && syntax.Items[1] is { Star: false, Alias: null, Expression.Syntax.Root: { Kind: SyntaxKind.Name, Text: { } trailingCol, IsParameterMarker: false } }
                    && !trailingCol.Contains('.') && !trailingCol.Contains('!')
                    && _scope.Slot(trailingCol) is not null)
                {
                    deduplicatedStarColumn = trailingCol;
                    skipBareColAfterStar = true;
                }
                else if (syntax.Items[1] is { Star: true, StarSource: null }
                    && syntax.Items[0] is { Star: false, Alias: null, Expression.Syntax.Root: { Kind: SyntaxKind.Name, Text: { } leadingCol, IsParameterMarker: false } }
                    && !leadingCol.Contains('.') && !leadingCol.Contains('!')
                    && bound.SourceList[0].Table.Columns.Count > 0
                    && string.Equals(leadingCol, bound.SourceList[0].Table.Columns[0].Name, StringComparison.OrdinalIgnoreCase)
                    && _scope.Slot(leadingCol) is not null)
                {
                    deduplicatedStarColumn = leadingCol;
                }
            }
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Star)
                {
                    if (deduplicateTableStarPlusStar && item.StarSource is null)
                    {
                        continue;
                    }
                    if (Star(item, skipColumn: !skipBareColAfterStar ? deduplicatedStarColumn : null) is { } sf)
                    {
                        return sf;
                    }
                    continue;
                }
                if (skipBareColAfterStar && ReferenceEquals(item, syntax.Items[1]))
                {
                    continue;
                }
                SyntaxNode rawRoot = item.Expression!.Syntax.Root!;
                SyntaxNode effectiveRoot;
                bool expandedFromShadowedAlias = false;
                if (!allowDuplicateOutputNames
                    && !allowRepeatedSingleSourceColumn
                    && syntax.Predicate != SelectPredicate.Distinct
                    && bound.SourceList.Count == 1
                    && item.Alias is not null
                    && rawRoot is { Kind: SyntaxKind.Name, Text: { } bareAliasRef }
                    && !shadowedExpandedAliases.Contains(bareAliasRef)
                    && priorAliases.TryGetValue(bareAliasRef, out SyntaxNode? shadowedTarget)
                    && shadowedTarget is { Kind: SyntaxKind.Name, Text: { } targetColName }
                    && _scope.Slot(targetColName) is not null
                    && !_scope.IsDeclaredParameter(bareAliasRef)
                    && !_scope.IsDeclaredParameter(targetColName))
                {
                    // r-sql-1/order-nulls-text (#66): SELECT id AS t, t AS x FROM S ORDER BY t binds x to S.id.
                    effectiveRoot = shadowedTarget;
                    expandedFromShadowedAlias = _scope.Slot(bareAliasRef) is not null;
                }
                else
                {
                    effectiveRoot = priorAliases.Count > 0
                        ? ExpandPriorAliases(rawRoot, priorAliases)
                        : rawRoot;
                }
                _scope.AllowBangTableQualifier = bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is null
                    && item.Alias is null
                    && effectiveRoot is { Kind: SyntaxKind.Name, Text: { } bangCandidate }
                    && bangCandidate.Contains('!');
                _scope.AllowDerivedDistinctBinaryGuid = syntax.Predicate == SelectPredicate.Distinct
                    && syntax.GroupBy.Count == 0
                    && bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is not null
                    && bound.SourceList[0].SavedQueryName is null
                    && effectiveRoot is { Kind: SyntaxKind.Name };
                if (IsIncompatibleBinaryGuidConditional(effectiveRoot))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                }
                ExpressionProgram? program = null;
                IIfProjectionPlan? conditionalPlan = null;
                SqlFailure? programFailure;
                if (TryBindRecordedIIfProjection(effectiveRoot, item.Expression!, out program, out conditionalPlan, out programFailure))
                {
                    _scope.AllowBangTableQualifier = false;
                    _scope.AllowDerivedDistinctBinaryGuid = false;
                }
                else
                {
                    programFailure = Program(effectiveRoot, item.Expression!, _scope, out program, allowBareBinary: true, allowBareGuid: true, allowBareComplex: true);
                    _scope.AllowBangTableQualifier = false;
                    _scope.AllowDerivedDistinctBinaryGuid = false;
                }
                if (programFailure is not null)
                {
                    conditionalPlan?.Dispose();
                    _ = program?.ReleaseHostFunctions();
                    return programFailure;
                }
                if (item.Alias is null && program!.BareField is not null)
                {
                    string rawBangCheck = item.Expression!.Text(syntax.Source);
                    if (rawBangCheck.Contains('!') && (rawBangCheck[0] == '[') != (rawBangCheck[^1] == ']'))
                    {
                        conditionalPlan?.Dispose();
                        _ = program.ReleaseHostFunctions();
                        return Open("NotModelled.BangColumnName", $"mixed-bracket bang column reference '{rawBangCheck}' is not recorded");
                    }
                }
                ResultColumn column = Column(item, program!, effectiveRoot);
                if (conditionalPlan is not null)
                {
                    column.ConditionalPlan = conditionalPlan;
                    Computed(column, effectiveRoot);
                }
                else if (program!.BareField is { } field)
                {
                    Stored(column, field);
                }
                else if (program.BareSlot is int slot && slot >= ParameterSlot0)
                {
                    Parameter(column, bound.ParameterList[slot - ParameterSlot0]);
                }
                else if (program.BareSubquery is int subId && bound.Subqueries[subId].Kind == SubqueryKind.Scalar)
                {
                    // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, subq-grp-decagg-ado-*, r-sql-1/sub-scalar:
                    // a bare scalar subquery column inherits its inner single column's FieldType, Size, and Decimal precision/scale.
                    ResultColumn innerCol = bound.Subqueries[subId].Plan.Columns[0];
                    column.Origin = ColumnOrigin.Expression;
                    column.IsScalarSubquery = true;
                    column.TypeRule = innerCol.TypeRule == ColumnTypeRule.Bound ? ColumnTypeRule.Bound : ColumnTypeRule.NotModelled;
                    column.FieldType = innerCol.TypeRule == ColumnTypeRule.Bound ? innerCol.FieldType : null;
                    column.TypeOpen = innerCol.TypeRule == ColumnTypeRule.Bound ? null : (innerCol.TypeOpen ?? "NotModelled.ScalarSubqueryFieldType");
                    column.Size = innerCol.Size;
                    column.DecimalPrecision = innerCol.DecimalPrecision;
                    column.DecimalScale = innerCol.DecimalScale;
                    column.SourceTable = "";
                    column.SourceField = "";
                }
                else if (program.BareSlot is int outerSlot && outerSlot >= OuterSlot0 && outerSlot < DerivedSlot0 && outerChain is not null)
                {
                    OuterBinding ob = outerChain.Binding(outerSlot);
                    column.Origin = ColumnOrigin.Expression;
                    if (ob.Expression.BareField is { } outerField)
                    {
                        int? ft = ColumnFacts.DaoType(outerField.Column);
                        column.TypeRule = ft is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound;
                        column.FieldType = ft;
                        column.TypeOpen = ft is null ? "NotModelled.FieldType" : null;
                        column.Size = ColumnFacts.Size(outerField.Column);
                    }
                    else
                    {
                        column.TypeRule = ColumnTypeRule.NotModelled;
                        column.TypeOpen = "NotModelled.OuterColumnFieldType";
                    }
                    column.SourceTable = "";
                    column.SourceField = "";
                }
                else if (program.BareSlot is int derivedSlot && derivedSlot >= DerivedSlot0 && derivedSlot < ComplexSlot0)
                {
                    (int dSrc, int dCol) = DecodeDerivedSlot(derivedSlot);
                    ResultColumn innerCol = bound.SourceList[dSrc].Subquery!.Columns[dCol];
                    column.Origin = ColumnOrigin.DerivedColumn;
                    column.DerivedInnerColumn = innerCol;
                    column.DerivedSourceIndex = dSrc;
                    column.DerivedColumnIndex = dCol;
                    column.TypeRule = innerCol.TypeRule;
                    column.FieldType = innerCol.FieldType;
                    column.TypeOpen = innerCol.TypeOpen;
                    column.Size = innerCol.Size;
                    column.DecimalPrecision = innerCol.DecimalPrecision;
                    column.DecimalScale = innerCol.DecimalScale;
                    if (innerCol.Origin == ColumnOrigin.Union)
                    {
                        // r-sql-1/eq-cross-type, r-sql-1/union-error-order: a column from a derived UNION table has SourceTable = "" and SourceField = "".
                        column.SourceTable = "";
                        column.SourceField = "";
                    }
                    else
                    {
                        // r-cat-1/querydefs (7[13].10[0].3 QNested): non-union derived/saved-query columns propagate inner SourceTable/SourceField like Star.
                        column.SourceTable = innerCol.SourceTable;
                        column.SourceField = innerCol.SourceField;
                        column.SameTableMultiColumnSourceTable = innerCol.SameTableMultiColumnSourceTable;
                    }
                }
                else if (program.BareSlot is int complexSlot && complexSlot >= ComplexSlot0 && complexSlot < ParameterSlot0)
                {
                    ComplexValueExpansion exp = bound.ComplexExpansionList[complexSlot - ComplexSlot0];
                    int? ft = ColumnFacts.DaoType(exp.ValueColumn);
                    column.Origin = ColumnOrigin.BaseColumn;
                    column.TypeRule = ft is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound;
                    column.FieldType = ft;
                    column.TypeOpen = ft is null ? "NotModelled.FieldType" : null;
                    column.Size = ColumnFacts.Size(exp.ValueColumn);
                    column.SourceTable = bound.SourceList[exp.SourceIndex].TableName;
                    column.SourceField = exp.ComplexColumn.Name + "." + exp.ValueColumn.Name;
                }
                else
                {
                    Computed(column, effectiveRoot);
                }
                bound.ColumnList.Add(column);
                if (item.Alias is { } itemAlias)
                {
                    priorAliases[itemAlias] = effectiveRoot;
                    if (expandedFromShadowedAlias)
                    {
                        shadowedExpandedAliases.Add(itemAlias);
                    }
                }
            }
            foreach (OrderItem o in syntax.OrderBy)
            {
                if (TryOrderPosition(o, out _, out SqlFailure? pf) && pf is not null)
                {
                    return pf;
                }
            }
            foreach (OrderItem o in syntax.OrderBy)
            {
                ExpressionProgram? key;
                SyntaxNode keyRoot;
                IIfProjectionPlan? orderConditional = null;
                int outputColumnIndex = -1;
                if (TryOrderPosition(o, out int pos, out SqlFailure? pf))
                {
                    if (pf is not null)
                    {
                        return pf;
                    }
                    ResultColumn target = bound.ColumnList[pos - 1];
                    if (BindPlainPositionKey(target, o, out key, out keyRoot) is { } posBindFail)
                    {
                        return posBindFail;
                    }
                    outputColumnIndex = pos - 1;
                }
                else
                {
                    keyRoot = o.Expression.Syntax.Root!;
                    if (IsIncompatibleBinaryGuidConditional(keyRoot))
                    {
                        return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                    }
                    if (TryBindRecordedIIfProjection(keyRoot, o.Expression, out key, out orderConditional, out SqlFailure? condFail, allowGroupBy: true))
                    {
                        if (condFail is not null)
                        {
                            return condFail;
                        }
                    }
                    else
                    {
                        bool allowBareBinary = Field(keyRoot) is { TypeCode: NativeTypes.Binary };
                        bool allowBareGuid = Field(keyRoot) is { TypeCode: NativeTypes.Guid };
                        _scope.TreatAliasesAsParameters = true;
                        SqlFailure? f;
                        try
                        {
                            f = Program(o.Expression, _scope, out key, allowBareBinary, allowBareGuid);
                        }
                        finally
                        {
                            _scope.TreatAliasesAsParameters = false;
                        }
                        if (f is not null)
                        {
                            return f;
                        }
                    }
                }
                int? derivedFieldType = key!.BareSlot is int ds
                    && ds >= DerivedSlot0
                    && ds < ComplexSlot0
                    && DecodeDerivedSlot(ds) is (int ordSrc, int ordCol)
                    && ordSrc < bound.SourceList.Count
                    && bound.SourceList[ordSrc].Subquery is { } sub
                    ? sub.Columns[ordCol].FieldType
                    : null;
                int? complexFieldType = key.BareSlot is int cs
                    && cs >= ComplexSlot0
                    && cs < ParameterSlot0
                    && cs - ComplexSlot0 < bound.ComplexExpansionList.Count
                    ? ColumnFacts.DaoType(bound.ComplexExpansionList[cs - ComplexSlot0].ValueColumn)
                    : null;
                if (derivedFieldType == 11 || complexFieldType == 11)
                {
                    if (outputColumnIndex < 0)
                    {
                        _ = key.ReleaseHostFunctions();
                    }
                    return Open("NotModelled.LongValueOrder", "ORDER BY over a derived or complex OLE / LongBinary column (r-sql-13b/memo-order-scope; R-SORT-3 Length510)");
                }
                bool memoPrefix = derivedFieldType == 12 || complexFieldType == 12;
                if (key!.Fields.Any(b => EffectiveType(b.Column) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary))
                {
                    if (key.BareField is { Column: { } bfMemo } && EffectiveType(bfMemo) == NativeTypes.Memo)
                    {
                        // qualified.md R-SORT-3 Length510, r-sql-13b/memo-order-scope: ORDER BY Memo compares the first 255 UTF-16 units.
                        memoPrefix = true;
                    }
                    else if (key.BareField is { Column: { } bfBin } && EffectiveType(bfBin) == NativeTypes.Binary)
                    {
                        // evidence/r-q51-codecs-props-compact/bin-desc-keys-accdb, bin-desc-keys-mdb: ORDER BY BINARY/VARBINARY compares stored bytes.
                    }
                    else if (!key.Fields.Any(b => EffectiveType(b.Column) is NativeTypes.Ole or NativeTypes.Binary)
                        && IsNonMemoOrderExpression(keyRoot))
                    {
                        // r-sql-13b/memo-order-scope #25 (Left(m, 255)), r-sql-13b/memo-distinct-scope #35 (Len(m)):
                        // expressions over Memo fields whose result is bounded Text (<= 255) or numeric/boolean are not Memo-typed.
                    }
                    else if (!key.Fields.Any(b => EffectiveType(b.Column) is NativeTypes.Ole or NativeTypes.Binary || b.Column.CalculatedResultType is not null)
                        && IsMemoConcatLiteralOrderExpression(keyRoot))
                    {
                        // r-sql-13b/memo-order-scope #35 (ORDER BY m & '', id): stored Memo concatenated with a string literal
                        // sorts on the first 255 UTF-16 code units (p = 256..1000 tie and fall through to id ASC).
                        // Calculated Memo expressions stay NotModelled.LongValueOrder (Wave67ParityItem4Tests).
                        memoPrefix = true;
                    }
                    else
                    {
                        if (outputColumnIndex < 0)
                        {
                            _ = key.ReleaseHostFunctions();
                        }
                        return Open("NotModelled.LongValueOrder", "ORDER BY over a Memo expression, OLE or Binary expression (r-sql-13b/memo-order-scope; R-SORT-3 Length510)");
                    }
                }
                if (IsThreeWayMixedIIf(keyRoot) || IsIncompatibleBinaryGuidConditional(keyRoot))
                {
                    // evidence/r-q108-ready-gate (3-way nested IIf) & evidence/r-q126-order-agg-union (m27, m30 Binary/GUID + Numeric):
                    // fails ACE 3464 at bind/open.
                    if (outputColumnIndex < 0)
                    {
                        _ = key.ReleaseHostFunctions();
                        orderConditional?.Dispose();
                    }
                    return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                }
                if (IsMixedBigIntStoredDecimalConditional(keyRoot))
                {
                    // evidence/r-q126-order-agg-union/mixed-order-group-distinct-accdb (m44):
                    // ACE ORDER BY over mixed (BigInt, StoredDecimal) IIf/Switch places non-null Decimal arm values before NULL;
                    // refuse cleanly rather than silently diverging from the sealed record.
                    if (outputColumnIndex < 0)
                    {
                        _ = key.ReleaseHostFunctions();
                        orderConditional?.Dispose();
                    }
                    return Open("NotModelled.MixedOrderTypes", "ORDER BY over mixed BigInt and StoredDecimal conditional expression is not modelled (r-q126 m44)");
                }
                bool coerceToText = IsMixedTextOrderConditional(keyRoot);
                bool isGuid = key.BareField?.Column.TypeCode == NativeTypes.Guid || derivedFieldType == 15 || complexFieldType == 15;
                bound.Order.Add(new OrderKey(key!, o.Descending, memoPrefix, coerceToText, isGuid, outputColumnIndex, orderConditional));
            }
            return null;
        }

        private SlotBinding? TryBindComplexProperty(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name || !name.Contains('.'))
            {
                return null;
            }
            SourceSlot? s = null;
            string? colName = null;
            string? propName = null;
            bool isJoinedMvfOn = false;
            if (bound.SourceList.Count == 1 && bound.SourceList[0].Subquery is null && bound.Tree is null)
            {
                s = bound.SourceList[0];
                int firstDot = name.IndexOf('.');
                int lastDot = name.LastIndexOf('.');
                if (firstDot == lastDot && firstDot > 0)
                {
                    colName = UnbracketIdent(name[..firstDot]);
                    propName = UnbracketIdent(name[(firstDot + 1)..]);
                }
                else if (TrySplitThreePartName(name, out string qualifier, out string midCol, out string leafProp))
                {
                    if (!string.Equals(qualifier, s.ScopeName, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                    colName = midCol;
                    propName = leafProp;
                }
            }
            else if (bound.Tree is not null && TrySplitThreePartName(name, out string joinQual, out string joinCol, out string joinProp))
            {
                s = bound.SourceList.FirstOrDefault(slot => slot.Subquery is null && string.Equals(joinQual, slot.ScopeName, StringComparison.OrdinalIgnoreCase));
                colName = joinCol;
                propName = joinProp;
                if (!_bindingJoinOn)
                {
                    if (s is not null && TryFindBoundComplexExpansion(name) is { } existing)
                    {
                        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 88, 95, 102):
                        // SELECT / WHERE / GROUP BY / ORDER BY referencing the same MVF .Value already bound in JOIN ON
                        // reuses its existing ComplexValueExpansion slot.
                        int? existingDaoType = ColumnFacts.DaoType(existing.ValueColumn);
                        bool existingIsBool = existingDaoType == 1;
                        bool existingIsGuid = existingDaoType == 15;
                        return new SlotBinding(
                            ComplexSlot0 + existing.SlotIndex,
                            existingIsBool ? VarType.Bool : DeclaredVarTypeOfFieldType(existingDaoType),
                            existingIsBool ? StaticType.Boolean : StaticType.Value,
                            OperandOrigin.Derived,
                            existingDaoType == 26,
                            IsGuid: existingIsGuid,
                            AllowBareBinary: existingDaoType is 9 or 11,
                            AllowBareGuid: existingIsGuid);
                    }
                    if (s?.Column(colName) is { TypeCode: NativeTypes.Complex } cc && (cc.ExtendedFlags & 0x20) == 0)
                    {
                        _mvfJoinBindRefusal = Open("NotModelled.MvfJoinClause", $"3-part complex reference '{name}' outside JOIN ON in a joined query is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                    }
                    return null;
                }
                isJoinedMvfOn = true;
            }
            else
            {
                return null;
            }
            if (s is null || string.IsNullOrEmpty(colName) || string.IsNullOrEmpty(propName))
            {
                return null;
            }
            if (s.Column(colName) is not { TypeCode: NativeTypes.Complex } complexCol || (complexCol.ExtendedFlags & 0x20) != 0)
            {
                return null;
            }
            IReadOnlyList<ComplexColumnInfo>? complexCols = database.ComplexColumns(s.TableName, s.Table, out _);
            ComplexColumnInfo? info = complexCols?.FirstOrDefault(c => string.Equals(c.ColumnName, complexCol.Name, StringComparison.OrdinalIgnoreCase));
            if (info is null)
            {
                return null;
            }
            if (isJoinedMvfOn)
            {
                if (info.ComplexTypeObjectId == ComplexColumnsCatalog.ComplexTypeAttachmentObjectId)
                {
                    _mvfJoinBindRefusal = Open("NotModelled.MvfJoinAttachment", $"JOIN ON '{name}' references an Attachment complex column (only MVF .Value joins are recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                    return null;
                }
                if (info.DaoComplexType is not (>= 102 and <= 109))
                {
                    _mvfJoinBindRefusal = Open("NotModelled.MvfJoinType", $"JOIN ON '{name}' references complex column type {info.ComplexTypeObjectId} (only MVF .Value joins are recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                    return null;
                }
                if (!string.Equals(propName, "Value", StringComparison.OrdinalIgnoreCase))
                {
                    _mvfJoinBindRefusal = Open("NotModelled.MvfJoinMember", $"JOIN ON '{name}' references complex member '.{propName}' (only '.Value' is recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                    return null;
                }
            }
            if (database.OpenComplexFlatTable(info.FlatTableId, out _) is not { } flatTable)
            {
                return null;
            }
            ColumnDescriptor? fkCol = flatTable.Columns.FirstOrDefault(c => (c.ExtendedFlags & 0x08) != 0);
            ColumnDescriptor? valCol = flatTable.Columns.FirstOrDefault(c => ComplexColumnsCatalog.IsValueColumn(c) && string.Equals(c.Name, propName, StringComparison.OrdinalIgnoreCase));
            if (fkCol is null || valCol is null)
            {
                return null;
            }
            int existingIdx = bound.ComplexExpansionList.FindIndex(e =>
                e.SourceIndex == s.Index
                && e.ComplexColumn.Ordinal == complexCol.Ordinal
                && e.ValueColumn.Ordinal == valCol.Ordinal);
            if (existingIdx < 0)
            {
                var readerSchema = new FixedField(new ColumnBinding(0, valCol));
                ExpressionProgram? valReader = ExpressionProgram.Bind(
                    new SyntaxNode { Kind = SyntaxKind.Name, Text = valCol.Name },
                    readerSchema,
                    _context,
                    _hostContext,
                    out ExpressionFailure? bindFail,
                    allowBareBinary: true,
                    allowBareGuid: true);
                if (valReader is null || bindFail is not null)
                {
                    _ = valReader?.ReleaseHostFunctions();
                    return null;
                }
                existingIdx = bound.ComplexExpansionList.Count;
                bound.ComplexExpansionList.Add(new ComplexValueExpansion(s.Index, complexCol, info, flatTable, fkCol, valCol, valReader, existingIdx));
            }
            int? daoType = ColumnFacts.DaoType(valCol);
            bool isBool = daoType == 1;
            bool isGuid = daoType == 15;
            return new SlotBinding(
                ComplexSlot0 + existingIdx,
                isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(daoType),
                isBool ? StaticType.Boolean : StaticType.Value,
                OperandOrigin.Derived,
                daoType == 26,
                IsGuid: isGuid,
                AllowBareBinary: daoType is 9 or 11,
                AllowBareGuid: isGuid);
        }

        private ResultColumn Column(SelectItem item, ExpressionProgram program, SyntaxNode? rootOverride = null)
        {
            string name;
            if (item.Alias is { } alias)
            {
                name = alias;
            }
            else if (program.BareField is { } field)
            {
                string rawExpr = item.Expression!.Text(syntax.Source);
                if (rawExpr.Contains('!'))
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting calls 126, 133:
                    // SELECT [Dm]![ID] -> "Dm]![ID", SELECT Dm!ID -> "Dm!ID".
                    name = rawExpr.Length >= 2 && rawExpr[0] == '[' && rawExpr[^1] == ']'
                        ? rawExpr[1..^1]
                        : rawExpr;
                }
                else if (rawExpr.Length >= 2 && rawExpr[0] == '[' && rawExpr[^1] == ']'
                    && rawExpr.IndexOf(']', 1) == rawExpr.Length - 1 && rawExpr.Contains('.'))
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting call 140:
                    // SELECT [Dm.ID] -> "Dm.ID" (single bracketed token, distinct from [Dm].[ID] -> "ID").
                    name = rawExpr[1..^1];
                }
                else
                {
                    // evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb (be9be34e8c.a1 calls 131, 135, 139, 143):
                    // INNER JOIN on MVF .Value returns table-qualified field names (Book.Title, Member.MName, Borrow.BRW_ID);
                    // LEFT JOIN on MVF .Value returns unqualified field names (BRW_ID, Title).
                    name = bound.HasMvfInnerJoin
                        ? bound.SourceList[field.Source].ScopeName + "." + field.Column.Name
                        : field.Column.Name;
                }
            }
            else if (program.BareSlot is int derivedSlot && derivedSlot >= DerivedSlot0 && derivedSlot < ComplexSlot0)
            {
                (int colSrc, int colIdx) = DecodeDerivedSlot(derivedSlot);
                name = bound.SourceList[colSrc].Subquery!.Columns[colIdx].Name;
            }
            else if (program.BareSlot is int complexSlot && complexSlot >= ComplexSlot0 && complexSlot < ParameterSlot0)
            {
                ComplexValueExpansion exp = bound.ComplexExpansionList[complexSlot - ComplexSlot0];
                name = exp.ComplexColumn.Name + "." + exp.ValueColumn.Name;
            }
            else if (program.BareSlot is int slot && slot >= ParameterSlot0)
            {
                // r-expr-1/b-floating-fidelity, r-sql-1/b-name-resolution: a bare parameter is named as written ("pa",
                // "[pe]", "nosuch"), not ExprNNNN.
                name = item.Expression!.Text(syntax.Source);
            }
            else
            {
                // qualified.md R-SQL-1 SQL-B, r-sql-1/b-output-names #36, r-sql-13b/order-position-forms #95:
                // an unnamed expression is Expr1000 + 0-based output column index (SELECT id, v + 1 -> Expr1001).
                name = "Expr" + (1000 + bound.ColumnList.Count).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return new ResultColumn(name, program, rootOverride ?? item.Expression!.Syntax.Root);
        }

        /// <summary><c>*</c> and <c>s.*</c>: every column of the sources in field order (II-11 §2), bound once.</summary>
        private SqlFailure? Star(SelectItem item, string? skipColumn = null)
        {
            if (bound.HasMvfInnerJoin)
            {
                return Open("NotModelled.MvfInnerJoinStar", "SELECT * / table.* with an MVF .Value INNER JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            }
            foreach (SourceSlot s in bound.SourceList)
            {
                if (item.StarSource is { } q && !string.Equals(q, s.ScopeName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (s.Subquery is { } sub)
                {
                    // r-sql-13b/union-syntax-forms call 125: SELECT * FROM (SELECT a FROM JA UNION SELECT b FROM JB) AS u WHERE u.a > 1;
                    // evidence/r-q106-ready-gate/sql-derived-tables-and-action-subqueries-accdb-mdb (a3cf534d2f.a1 calls 50-68, 141-152):
                    // SELECT d.*, T2.* and SELECT * over a derived table joined or comma-listed with another FROM source.
                    for (int i = 0; i < sub.Columns.Count; i++)
                    {
                        ResultColumn innerCol = sub.Columns[i];
                        s.ReferencedColumns![i] = true;
                        bool isBool = innerCol.FieldType == 1 || innerCol.Program.Type == StaticType.Boolean;
                        var slotBinding = new SlotBinding(EncodeDerivedSlot(s.Index, i), isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(innerCol.FieldType), isBool ? StaticType.Boolean : StaticType.Value, OperandOrigin.Derived, innerCol.FieldType == 26, IsGuid: innerCol.FieldType == 15, AllowBareBinary: innerCol.FieldType is 9 or 11);
                        var schema = new FixedDerivedSlot(slotBinding);
                        ExpressionProgram program = ExpressionProgram.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = innerCol.Name }, schema, _context, _hostContext, out ExpressionFailure? failure, allowBareBinary: true, allowBareGuid: true)!;
                        if (failure is not null)
                        {
                            return SqlFailure.Of(failure, SqlPhase.Bind, syntax.Source, item.Offset, item.Offset + 1);
                        }
                        var column = new ResultColumn(innerCol.Name, program)
                        {
                            Origin = ColumnOrigin.DerivedColumn,
                            DerivedInnerColumn = innerCol,
                            DerivedSourceIndex = s.Index,
                            DerivedColumnIndex = i,
                            TypeRule = innerCol.TypeRule,
                            FieldType = innerCol.FieldType,
                            TypeOpen = innerCol.TypeOpen,
                            Size = innerCol.Size,
                            DecimalPrecision = innerCol.DecimalPrecision,
                            DecimalScale = innerCol.DecimalScale,
                            SourceTable = innerCol.Origin == ColumnOrigin.Union ? "" : innerCol.SourceTable,
                            SourceField = innerCol.Origin == ColumnOrigin.Union ? "" : innerCol.SourceField,
                            SameTableMultiColumnSourceTable = innerCol.Origin == ColumnOrigin.Union ? null : innerCol.SameTableMultiColumnSourceTable,
                        };
                        bound.ColumnList.Add(column);
                    }
                    continue;
                }
                foreach (ColumnDescriptor c in s.Table.Columns)
                {
                    if (skipColumn is not null && string.Equals(c.Name, skipColumn, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (c.TypeCode == NativeTypes.Complex && (c.ExtendedFlags & 0x20) != 0)
                    {
                        continue;
                    }
                    var schema = new FixedField(new ColumnBinding(s.Index, c));
                    ExpressionProgram program = ExpressionProgram.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = c.Name }, schema, _context, _hostContext, out ExpressionFailure? failure, allowBareBinary: true, allowBareGuid: true, allowBareComplex: true)!;
                    if (failure is not null)
                    {
                        return SqlFailure.Of(failure, SqlPhase.Bind, syntax.Source, item.Offset, item.Offset + 1);
                    }
                    var column = new ResultColumn(c.Name, program);
                    Stored(column, program.BareField!.Value);
                    bound.ColumnList.Add(column);
                }
            }
            return null;
        }

        private string CallText(SyntaxNode node, Fragment fragment)
        {
            if (node.Offset >= 0 && node.CloseOffset >= node.Offset && node.CloseOffset < syntax.Source.Length)
            {
                return syntax.Source[node.Offset..(node.CloseOffset + 1)].Trim();
            }
            return fragment.Text(syntax.Source).Trim();
        }
    }

    internal static bool IsDomainFunctionName(string name) =>
        name.Equals("DLookup", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DCount", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DSum", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DMin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DMax", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DAvg", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DFirst", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DLast", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DStDev", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DStDevP", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DVar", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DVarP", StringComparison.OrdinalIgnoreCase);

    internal static bool BindDomainExpressions(
        TableDefinition table,
        string tableName,
        string exprText,
        SyntaxNode? exprRoot,
        string criteriaText,
        SyntaxNode? criteriaRoot,
        ISqlDatabase database,
        out DomainPlan? plan,
        out SqlFailure? failure,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null,
        bool ansi92Like = false)
    {
        plan = null;
        failure = null;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        bool effectiveAnsi92Like = ansi92Like || database.Context.Ansi92Like;
        ExpressionContext effectiveContext = effectiveAnsi92Like ? database.Context.WithAnsi92Like(true) : database.Context;
        var sources = new List<SourceSlot>(1) { new(0, tableName, tableName, table) };
        var parameters = new List<QueryParameter>();
        var subqueries = new List<BoundSubquery>();
        var scope = new SourceScope(
            sources,
            [],
            parameters,
            "",
            outerChain: null,
            (node, enclosing, left) => BindEmbeddedSubqueryCore(node, enclosing, left, parameters, subqueries, database, effectiveAnsi92Like, effectiveHostContext, bindContext));

        ExpressionProgram? exprProgram = null;
        ExpressionProgram? criteriaProgram = null;
        try
        {
            int? exprFieldType = null;
            bool exprCoerceToText = false;
            if (exprRoot is not null)
            {
                scope.InWhere = false;
                exprProgram = ExpressionProgram.Bind(exprRoot, scope, effectiveContext, effectiveHostContext, out ExpressionFailure? exprErr, allowBareBinary: true, allowBareGuid: true);
                if (exprErr is not null)
                {
                    failure = SqlFailure.Of(exprErr, SqlPhase.Bind, exprText, 0, exprText.Length) with { FromDomainFunction = true };
                    return false;
                }
                if (exprProgram!.BareField is null)
                {
                    exprFieldType = Binder.InferDomainExpressionFieldType(exprRoot, scope, sources, subqueries, database, effectiveHostContext, out exprCoerceToText);
                }
            }
            if (criteriaRoot is not null)
            {
                scope.InWhere = true;
                criteriaProgram = ExpressionProgram.Bind(criteriaRoot, scope, effectiveContext, effectiveHostContext, out ExpressionFailure? critErr, allowBareBinary: false);
                if (critErr is not null)
                {
                    failure = SqlFailure.Of(critErr, SqlPhase.Bind, criteriaText, 0, criteriaText.Length) with { FromDomainFunction = true };
                    return false;
                }
            }
            if (parameters.Count > 0)
            {
                // r-q52-ddl-make-domain/domain-null-empty-errors-dao-*, domain-ado-*:
                // an unresolved field in expr or criteria fails 3061 ("Too few parameters. Expected N.").
                failure = SqlFailure.Ace(SqlPhase.Bind, 3061, SqlMessages.TooFewParameters(parameters.Count)) with { FromDomainFunction = true };
                return false;
            }
            PortabilityRequirements portability = PortabilityRequirements.UnionAll([
                exprProgram?.Portability,
                criteriaProgram?.Portability,
                ..subqueries.Select(s => s.Plan.Portability),
            ]);
            plan = new DomainPlan(exprProgram, criteriaProgram, subqueries, portability, exprFieldType, exprCoerceToText);
            exprProgram = null;
            criteriaProgram = null;
            subqueries = [];
            return true;
        }
        finally
        {
            _ = exprProgram?.ReleaseHostFunctions();
            _ = criteriaProgram?.ReleaseHostFunctions();
            foreach (BoundSubquery sub in subqueries)
            {
                sub.Dispose();
            }
        }
    }
}
