using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

/// <summary>One bound <c>SET column = expression</c> assignment of an <c>UPDATE</c> action (II-11 §24).</summary>
public sealed record BoundAssignment(ColumnDescriptor Column, ExpressionProgram Value, Fragment Syntax, int SourceSlot = 0);

/// <summary>
/// A bound single-table action plan (W-07/actions; II-11 §§22–28): target table, destination columns, bound RHS/VALUES/WHERE
/// expressions, optional bound source <see cref="BoundSelect"/>, and the statement's parameter list (declared first, then
/// implicit in order of first use, sharing the same <see cref="QueryParameter"/> contract as <see cref="BoundSelect"/>).
/// </summary>
public sealed class BoundAction : IDisposable
{
    private readonly ActionSyntax _syntax;
    private readonly List<ExpressionProgram> _ownedExpressions = [];
    private readonly List<BoundSubquery> _subqueries = [];

    private BoundAction(
        ActionSyntax syntax,
        TableDefinition targetTable,
        ExpressionContext context,
        List<QueryParameter> parameters,
        SqlFailure? parametersFailure,
        ExpressionHostContext? hostContext = null)
    {
        _syntax = syntax;
        TargetName = syntax.TargetName;
        TargetTable = targetTable;
        Context = context;
        ParameterList = parameters;
        ParametersFailure = parametersFailure;
        HostContext = hostContext;
    }

    public ActionKind Kind => _syntax.Kind;

    public string Source => _syntax.Source;

    public string TargetName { get; private set; }

    public TableDefinition TargetTable { get; private set; }

    public BoundSelect? UpdateSelect { get; private set; }

    /// <summary>Whether <c>UPDATE DISTINCTROW</c> was specified.</summary>
    public bool UpdateDistinctRow => _syntax.UpdateDistinctRow;

    /// <summary>Whether <c>DELETE DISTINCTROW</c> was specified.</summary>
    public bool DeleteDistinctRow => _syntax.DeleteDistinctRow;

    internal int UpdateTargetSlot { get; private set; }

    internal IReadOnlyList<BoundSubquery> Subqueries => _subqueries;

    public ExpressionContext Context { get; }

    /// <summary>Optional host extension context attached when binding this action (null for standalone behavior).</summary>
    public ExpressionHostContext? HostContext { get; }

    /// <summary>Statement-level portability summary aggregated across all bound expressions and source SELECT (II-10 §22, RQ-EXPR-03).</summary>
    public PortabilityRequirements Portability { get; private set; } = PortabilityRequirements.Portable;

    /// <summary>Whether <c>WITH OWNERACCESS OPTION</c> was declared (R-SQL-2 SQL-OWNERACCESS).</summary>
    public bool WithOwnerAccess => _syntax.WithOwnerAccess;

    internal List<QueryParameter> ParameterList { get; }

    public IReadOnlyList<QueryParameter> Parameters => ParameterList;

    /// <summary>A deferred parameter metadata failure (e.g., 3060 conflicting declared types, or >=255 parameters).</summary>
    public SqlFailure? ParametersFailure { get; private set; }

    /// <summary>Destination columns of <c>INSERT INTO</c>, aligned with <see cref="InsertValues"/> or <see cref="SourceSelect"/>.</summary>
    public IReadOnlyList<ColumnDescriptor> InsertColumns => _insertColumns;

    /// <summary>Whether <c>INSERT INTO</c> named an explicit target column list (<c>INSERT INTO T (c1, …)</c>).</summary>
    internal bool HasExplicitInsertColumns => _syntax.TargetColumns is not null;

    /// <summary>Bound value expressions of <c>INSERT INTO … VALUES</c> or a FROM-less <c>INSERT INTO … SELECT</c>.</summary>
    public IReadOnlyList<ExpressionProgram> InsertValues => _insertValues;

    internal IReadOnlyList<Fragment> InsertValueFragments => _insertValueFragments;

    /// <summary>Bound source SELECT of <c>INSERT INTO … SELECT … FROM …</c>; null for VALUES or FROM-less SELECT.</summary>
    public BoundSelect? SourceSelect { get; private set; }

    /// <summary>Bound SET assignments of <c>UPDATE</c>, in textual order.</summary>
    public IReadOnlyList<BoundAssignment> Assignments => _assignments;

    /// <summary>Bound WHERE predicate of <c>UPDATE</c> or <c>DELETE</c>, or null.</summary>
    public ExpressionProgram? Where { get; private set; }

    /// <summary>Target table fields for <c>SELECT ... INTO</c> (R-SQL-2 SQL-ACT-MAKE; r-q52-ddl-make-domain/maketable-*).</summary>
    public IReadOnlyList<NewField> MakeTableFields => _makeTableFields;

    /// <summary>Whether <see cref="MakeTableFields"/> contains duplicate column names (fails 3191 via SchemaWriter rollback).</summary>
    public bool HasDuplicateMakeTableField { get; private set; }

    internal Fragment? WhereSyntax => _syntax.Where;

    private readonly List<ColumnDescriptor> _insertColumns = [];
    private readonly List<ExpressionProgram> _insertValues = [];
    private readonly List<Fragment> _insertValueFragments = [];
    private readonly List<BoundAssignment> _assignments = [];
    private readonly List<NewField> _makeTableFields = [];

    /// <summary>Parse and bind a single-table action statement.</summary>
    public static BoundAction? Prepare(string sql, ISqlDatabase database, out SqlFailure? failure, ExpressionHostContext? hostContext = null)
    {
        ActionSyntax? syntax = ActionParser.Parse(sql, out failure);
        return syntax is null ? null : Bind(syntax, database, out failure, hostContext);
    }

    /// <summary>Bind a parsed action statement, taking ownership of <paramref name="syntax"/>.</summary>
    public static BoundAction? Bind(ActionSyntax syntax, ISqlDatabase database, out SqlFailure? failure, ExpressionHostContext? hostContext = null)
    {
        if (syntax.Kind == ActionKind.MakeTable)
        {
            return BindMakeTable(syntax, database, out failure, hostContext);
        }
        bool isJoinedAction = (syntax.Kind == ActionKind.Update && syntax.UpdateFrom is not null)
            || (syntax.Kind == ActionKind.Delete && syntax.DeleteFrom is not null);
        TableDefinition? targetTable = null;
        if (!isJoinedAction)
        {
            if (database.IsQuery(syntax.TargetName))
            {
                // Updatable saved-query targets (e.g., INSERT INTO QT15, act-ins-mapping) are outside single-table stretch 1.
                syntax.Dispose();
                failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.QueryTargetAction", $"action target '{syntax.TargetName}' is a saved query (single-table base targets only in stretch 1)");
                return null;
            }
            targetTable = database.Table(syntax.TargetName);
            if (targetTable is null)
            {
                string name = syntax.TargetName;
                ActionKind kind = syntax.Kind;
                syntax.Dispose();
                if (database.TryResolveLinkedTableFailure(name) is { } linkedFailure)
                {
                    failure = linkedFailure;
                    return null;
                }
                // r-def-expr-sql/sql-insert-values-forms: missing INSERT target -> 3192.
                // r-sql-2-3/act-records-affected, r-def-expr-sql/sql-delete-forms: missing UPDATE/DELETE target -> 3078.
                failure = kind is ActionKind.InsertValues or ActionKind.InsertSelect
                    ? SqlFailure.Ace(SqlPhase.Bind, 3192, SqlMessages.NoOutputTable(name))
                    : SqlFailure.Ace(SqlPhase.Bind, 3078, SqlMessages.NoInputTable(name));
                return null;
            }
            if (database.IsSystemTable(syntax.TargetName, targetTable))
            {
                string name = syntax.TargetName;
                syntax.Dispose();
                failure = SqlFailure.Open(
                    SqlPhase.Bind,
                    "NotModelled.SystemTableAction",
                    $"action targeting system table '{name}' is not recorded");
                return null;
            }
        }

        var parameters = new List<QueryParameter>();
        SqlFailure? parametersFailure = null;
        BoundSelect.DeclareParameters(syntax.Parameters, parameters, ref parametersFailure);

        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var bound = new BoundAction(syntax, targetTable!, database.Context, parameters, parametersFailure, effectiveHostContext);
        failure = syntax.Kind switch
        {
            ActionKind.InsertValues => bound.BindInsertValues(),
            ActionKind.InsertSelect => bound.BindInsertSelect(database),
            ActionKind.Update => bound.BindUpdate(database),
            ActionKind.Delete => bound.BindDelete(database),
            _ => SqlFailure.Open(SqlPhase.Bind, "NotModelled.ActionKind", syntax.Kind.ToString()),
        };
        if (failure is not null)
        {
            bound.Dispose();
            return null;
        }
        if (bound.ParameterList.Count >= 255 && bound.ParametersFailure is null)
        {
            bound.ParametersFailure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.ParameterCount", $"{bound.ParameterList.Count} parameters: Parameters.Count fails from 255 used parameters on, unexplained");
        }
        bound.Portability = bound.ComputePortability();
        return bound;
    }

    private static BoundAction? BindMakeTable(ActionSyntax syntax, ISqlDatabase database, out SqlFailure? failure, ExpressionHostContext? hostContext = null)
    {
        if (database is ISqlActionDatabase actionDb && actionDb.Workspace.Depth > 0)
        {
            syntax.Dispose();
            failure = SqlFailure.Open(SqlPhase.Execute, "NotModelled.TransactionalDdlOverlay", "SELECT ... INTO inside an active Workspace transaction is not yet visible to subsequent catalog reads");
            return null;
        }
        // r-q52-ddl-make-domain/maketable-errors-dao-accdb, maketable-errors-dao-mdb call 27: invalid target name [Bad.Name] -> 3125.
        if (!SchemaWriter.IsValidName(syntax.TargetName))
        {
            string bad = syntax.TargetName;
            syntax.Dispose();
            failure = SqlFailure.Ace(SqlPhase.Bind, 3125, SqlMessages.InvalidObjectName(bad));
            return null;
        }
        // r-q52-ddl-make-domain/maketable-errors-dao-accdb, maketable-errors-dao-mdb calls 7, 12; maketable-ado-accdb, maketable-ado-mdb call 57;
        // r-cat-1/names (BUG-CRB-037): existing target TablesContainer object (local table, linked table, or saved QueryDef;
        // exact or case-insensitive) -> 3010 with statement spelling before source SELECT binding/scan.
        if (DdlBinder.FindTable(database, syntax.TargetName) is not null
            || DdlBinder.IsLinked(database, syntax.TargetName))
        {
            string existing = syntax.TargetName;
            syntax.Dispose();
            failure = SqlFailure.Ace(SqlPhase.Bind, 3010, SqlMessages.TableAlreadyExists(existing));
            return null;
        }
        switch (DdlBinder.LookupQuery(database, syntax.TargetName))
        {
            case DdlBinder.QueryNameLookup.Present:
                {
                    string existing = syntax.TargetName;
                    syntax.Dispose();
                    failure = SqlFailure.Ace(SqlPhase.Bind, 3010, SqlMessages.TableAlreadyExists(existing));
                    return null;
                }
            case DdlBinder.QueryNameLookup.UnreadableCatalog:
                syntax.Dispose();
                failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnreadableQueryCatalog", "MSysQueries could not be read to check TablesContainer collision");
                return null;
        }

        var parameters = new List<QueryParameter>();
        SqlFailure? parametersFailure = null;
        BoundSelect.DeclareParameters(syntax.Parameters, parameters, ref parametersFailure);

        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var bound = new BoundAction(syntax, targetTable: null!, database.Context, parameters, parametersFailure, effectiveHostContext);
        BoundSelect? boundSelect = BoundSelect.BindWithParameters(
            syntax.SourceSelect!,
            database,
            parameters,
            out SqlFailure? sf,
            allowDuplicateOutputNames: true,
            hostContext: effectiveHostContext);
        if (boundSelect is null)
        {
            bound.Dispose();
            failure = sf;
            return null;
        }
        bound.SourceSelect = boundSelect;
        if (boundSelect.ParametersFailure is { } pf)
        {
            bound.ParametersFailure ??= pf;
        }

        TextSortOrder? sortOrder = DdlBinder.ResolveDdlSortOrder(database);
        var seenNames = new List<string>(boundSelect.Columns.Count);
        foreach (ResultColumn col in boundSelect.Columns)
        {
            if (!SchemaWriter.IsValidName(col.Name))
            {
                bound.Dispose();
                failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.MakeTableInvalidColumnName", $"SELECT ... INTO invalid output column name '{col.Name}' (only invalid target table names are recorded in r-q52-ddl-make-domain/maketable-errors-dao-accdb)");
                return null;
            }
            switch (FieldNameComparison.FieldNameClashOf(seenNames, col.Name, sortOrder, out string? dupWhy))
            {
                case FieldNameClash.Duplicate:
                    bound.HasDuplicateMakeTableField = true;
                    break;
                case FieldNameClash.Undecided:
                    bound.Dispose();
                    failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.ActionFieldNamePair", dupWhy!);
                    return null;
            }
            seenNames.Add(col.Name);
            if (MapMakeTableField(col, out SqlFailure? fieldFail) is not { } field)
            {
                bound.Dispose();
                failure = fieldFail!;
                return null;
            }
            bound._makeTableFields.Add(field);
        }

        if (bound.ParameterList.Count >= 255 && bound.ParametersFailure is null)
        {
            bound.ParametersFailure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.ParameterCount", $"{bound.ParameterList.Count} parameters: Parameters.Count fails from 255 used parameters on, unexplained");
        }
        bound.Portability = bound.ComputePortability();
        failure = null;
        return bound;
    }

    /// <summary>
    /// Map a bound <see cref="ResultColumn"/> to a <see cref="NewField"/> for <c>SELECT ... INTO</c>:
    /// direct base columns preserve source type/size/fixedness and <c>AutoIncr</c> (r-q52-ddl-make-domain/maketable-basic-dao-*,
    /// maketable-ado-*, r-q47-bigint-expr-edges/bi-select-into-accdb, r-q49-dt2-draftprops/dt2-select-into-accdb; unrecorded
    /// base <c>GUID</c> stays refused as <c>NotModelled.MakeTableColumnType</c>);
    /// computed expressions and aggregates use fixed layout for recorded <c>Integer</c> (Type 3) and variable layout
    /// (<c>Attributes=2</c>) for recorded 4+ byte types (Long/Currency/Double/DateTime/Decimal/BigInt/Text(255)/VarBinary(510)),
    /// with bare <c>Null</c> becoming <c>VarBinary(510)</c> (r-q52-ddl-make-domain/maketable-expr-agg-dao-*,
    /// r-q47-bigint-expr-edges/meta-select-into-funcs-accdb; unrecorded computed YesNo/Byte/Single/Memo/DateTime2 stay refused).
    /// </summary>
    private static NewField? MapMakeTableField(ResultColumn col, out SqlFailure? failure)
    {
        failure = null;
        if (col.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey
            && !col.IsGroupExpressionKey
            && col.SourceColumn is { Column: { } src })
        {
            if (src.CalculatedResultType is not null || (src.ExtendedFlags & 0xC0) != 0)
            {
                return FailMakeTableField(col, "calculated column", out failure);
            }
            if (src.IsAutoNumber && src.TypeCode == NativeTypes.Long)
            {
                return new NewField(col.Name, NewFieldType.Counter);
            }
            return src.TypeCode switch
            {
                NativeTypes.Boolean => new NewField(col.Name, NewFieldType.YesNo),
                NativeTypes.Byte => new NewField(col.Name, NewFieldType.Byte),
                NativeTypes.Integer => new NewField(col.Name, NewFieldType.Short),
                NativeTypes.Long => new NewField(col.Name, NewFieldType.Long),
                NativeTypes.Currency => new NewField(col.Name, NewFieldType.Currency),
                NativeTypes.Single => new NewField(col.Name, NewFieldType.Single),
                NativeTypes.Double => new NewField(col.Name, NewFieldType.Double),
                NativeTypes.DateTime => new NewField(col.Name, NewFieldType.DateTime),
                NativeTypes.Text => new NewField(col.Name, NewFieldType.Text, Size: Math.Clamp(src.Length / 2, 1, 255)),
                NativeTypes.Memo => new NewField(col.Name, NewFieldType.Memo),
                NativeTypes.Ole => new NewField(col.Name, NewFieldType.Ole),
                NativeTypes.Binary => src.IsFixed
                    ? new NewField(col.Name, NewFieldType.Binary, Size: src.Length)
                    : new NewField(col.Name, NewFieldType.VarBinary, Size: src.Length),
                NativeTypes.Numeric => new NewField(col.Name, NewFieldType.Decimal, Precision: src.NumericPrecision, Scale: src.NumericScale),
                NativeTypes.BigInt => new NewField(col.Name, NewFieldType.BigInt),
                NativeTypes.ExtendedDateTime => new NewField(col.Name, NewFieldType.DateTime2),
                _ => FailMakeTableField(col, $"source column native type 0x{src.TypeCode:X2}", out failure),
            };
        }

        if (col.TypeRule == ColumnTypeRule.NullAtOpen && col.FieldType is null)
        {
            // r-q52-ddl-make-domain/maketable-expr-agg-dao-accdb, maketable-expr-agg-dao-mdb: Null AS NullCol -> Type=9 (dbBinary), Size=510, Attributes=2.
            return new NewField(col.Name, NewFieldType.VarBinary, Size: 510);
        }

        if (col.FieldType is not int daoType)
        {
            return FailMakeTableField(col, col.TypeOpen ?? "untyped expression", out failure);
        }

        return daoType switch
        {
            3 => new NewField(col.Name, NewFieldType.Short),
            4 => new NewField(col.Name, NewFieldType.Long, VariableLayout: true),
            5 => new NewField(col.Name, NewFieldType.Currency, VariableLayout: true),
            7 => new NewField(col.Name, NewFieldType.Double, VariableLayout: true),
            8 => new NewField(col.Name, NewFieldType.DateTime, VariableLayout: true),
            9 => new NewField(col.Name, NewFieldType.VarBinary, Size: col.Size is > 0 and <= 510 ? col.Size.Value : 510),
            10 => new NewField(col.Name, NewFieldType.Text, Size: col.Size is > 0 and <= 255 ? col.Size.Value : 255),
            16 => new NewField(col.Name, NewFieldType.BigInt),
            20 => new NewField(col.Name, NewFieldType.Decimal, Precision: col.DecimalPrecision ?? 28, Scale: col.DecimalScale ?? 0, VariableLayout: true),
            _ => FailMakeTableField(col, $"DAO FieldType {daoType}", out failure),
        };
    }

    private static NewField? FailMakeTableField(ResultColumn col, string detail, out SqlFailure? failure)
    {
        failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.MakeTableColumnType", $"SELECT ... INTO column '{col.Name}' ({detail}) is not modelled");
        return null;
    }

    private SqlFailure? BindInsertValues()
    {
        if (_syntax.TargetColumns is { } explicitCols)
        {
            if (ResolveTargetColumns(explicitCols) is { } colFailure)
            {
                return colFailure;
            }
            if (_insertColumns.Count != _syntax.Values.Count)
            {
                // r-err-1b/sql-insert-count-mismatch, r-def-expr-sql/sql-insert-values-forms: arity mismatch -> 3346.
                return SqlFailure.Ace(SqlPhase.Bind, 3346, SqlMessages.ValueFieldCountMismatch);
            }
        }
        else
        {
            // r-sql-2-3/act-ins-mapping, r-def-expr-sql/sql-insert-values-forms: omitted column list maps positionally.
            if (TargetTable.Columns.Any(c => c.CalculatedResultType is not null || (c.ExtendedFlags & 0xC0) != 0))
            {
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.InsertCalculatedColumn", $"INSERT without column list into table '{_syntax.TargetName}' containing calculated column(s) is not recorded");
            }
            if (TargetTable.Columns.Count != _syntax.Values.Count)
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3346, SqlMessages.ValueFieldCountMismatch);
            }
            _insertColumns.AddRange(TargetTable.Columns);
        }

        // Top-level and nested subqueries in VALUES (...) fail ACE 3067
        // (r-def-expr-sql/sql-insert-values-forms call 143; evidence/r-q125-sql-clauses/action-subqueries-{accdb,mdb} ins-val-subq, ins-val-nest).
        var scope = new BoundSelect.SourceScope([], [], ParameterList, Source);
        for (int i = 0; i < _syntax.Values.Count; i++)
        {
            Fragment value = _syntax.Values[i];
            if (HasSubquerySyntax(value.Syntax.Root!))
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3067, "Query input must contain at least one table or query.");
            }
            bool allowBareBinary = _insertColumns[i].TypeCode is NativeTypes.Binary or NativeTypes.Ole;
            if (BindExpression(value, scope, out ExpressionProgram? expr, allowBareBinary) is { } ef)
            {
                return ef;
            }
            _insertValues.Add(expr!);
            _insertValueFragments.Add(value);
        }
        return null;
    }

    private SqlFailure? BindInsertSelect(ISqlDatabase database)
    {
        SelectSyntax select = _syntax.SourceSelect!;
        if (_syntax.SourceSelectHasFrom)
        {
            // INSERT INTO T (c1, c2, ...) SELECT ... maps the SELECT's outputs by position rather than by name, so
            // repeated unqualified unaliased base columns of one source table (evidence/r-q27-autonumber-txn
            // ins-clean-two-pages, ins-dup-fail-two-pages: SELECT K, P, P, P, P) do not collide; other collisions stay refused.
            BoundSelect? boundSelect = BoundSelect.BindWithParameters(
                select,
                database,
                ParameterList,
                out SqlFailure? sf,
                allowRepeatedSingleSourceColumn: _syntax.TargetColumns is not null,
                hostContext: HostContext);
            if (boundSelect is null)
            {
                return sf;
            }
            SourceSelect = boundSelect;
            if (boundSelect.ParametersFailure is { } pf)
            {
                ParametersFailure ??= pf;
            }

            if (_syntax.TargetColumns is { } explicitCols)
            {
                if (ResolveTargetColumns(explicitCols) is { } colFailure)
                {
                    return colFailure;
                }
                if (_insertColumns.Count != boundSelect.Columns.Count)
                {
                    // r-sql-2-3/act-ins-mapping: mismatched SELECT column count -> 3346.
                    return SqlFailure.Ace(SqlPhase.Bind, 3346, SqlMessages.ValueFieldCountMismatch);
                }
            }
            else
            {
                // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 156-157):
                // INSERT INTO T SELECT ... without a target column list fails 3352 on any unaliased non-field expression;
                // aliased or bare-column items map by name and fail 3127 if unknown (R-SQL-2 ACT-INS-03).
                foreach (SelectItem item in select.Items)
                {
                    if (!item.Star && item.Alias is null && item.Expression is { } expr
                        && expr.Syntax.Root is not { Kind: SyntaxKind.Name })
                    {
                        return SqlFailure.Ace(SqlPhase.Bind, 3352, SqlMessages.NoDestinationFieldName(expr.Text(select.Source).Trim()));
                    }
                }
                var names = new List<string>(boundSelect.Columns.Count);
                foreach (ResultColumn col in boundSelect.Columns)
                {
                    names.Add(col.Name);
                }
                if (ResolveTargetColumns(names) is { } mapFailure)
                {
                    return mapFailure;
                }
            }
            return null;
        }

        // FROM-less constant SELECT inside INSERT (r-def-expr-sql/sql-insert-values-forms: INSERT INTO U (ID, K) SELECT 602, 'y').
        // Embedded subqueries in FROM-less INSERT ... SELECT fail ACE 3067
        // (evidence/r-q125-sql-clauses/action-subqueries-{accdb,mdb} ins-const-sel).
        var scope = new BoundSelect.SourceScope([], [], ParameterList, Source);
        var projectedNames = new List<string>(select.Items.Count);
        foreach (SelectItem item in select.Items)
        {
            if (item.Star || item.Expression is null)
            {
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.InsertConstantSelectStar", "SELECT * without FROM in INSERT INTO");
            }
            if (HasSubquerySyntax(item.Expression.Syntax.Root!))
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3067, "Query input must contain at least one table or query.");
            }
            if (BindExpression(item.Expression, scope, out ExpressionProgram? expr) is { } ef)
            {
                return ef;
            }
            _insertValues.Add(expr!);
            _insertValueFragments.Add(item.Expression);
            projectedNames.Add(item.Alias ?? "");
        }
        if (_syntax.TargetColumns is { } explicitConstCols)
        {
            if (ResolveTargetColumns(explicitConstCols) is { } colFailure)
            {
                return colFailure;
            }
            if (_insertColumns.Count != _insertValues.Count)
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3346, SqlMessages.ValueFieldCountMismatch);
            }
        }
        else
        {
            if (projectedNames.Any(string.IsNullOrEmpty))
            {
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.InsertConstantSelectMapping", "FROM-less INSERT INTO SELECT without target column list or aliases");
            }
            if (ResolveTargetColumns(projectedNames) is { } mapFailure)
            {
                return mapFailure;
            }
        }
        return null;
    }

    private (SubqueryBinding? Binding, ExpressionFailure? Failure) BindActionSubquery(
        ISqlDatabase database,
        SyntaxNode node,
        ExpressionSchema enclosingScope,
        OperandContract leftContract) =>
        BoundSelect.BindEmbeddedSubqueryCore(node, enclosingScope, leftContract, ParameterList, _subqueries, database, Context.Ansi92Like, HostContext, bindContext: null);

    private SqlFailure? BindUpdate(ISqlDatabase database)
    {
        if (_syntax.UpdateFrom is { } updateFrom)
        {
            return BindJoinedUpdate(database, updateFrom);
        }
        string scopeName = _syntax.TargetAlias ?? _syntax.TargetName;
        var slot = new SourceSlot(0, scopeName, _syntax.TargetName, TargetTable);
        var scope = new BoundSelect.SourceScope(
            [slot],
            [],
            ParameterList,
            Source,
            bindSubquery: (node, enclosing, leftContract) => BindActionSubquery(database, node, enclosing, leftContract));
        var seen = new HashSet<int>();
        string? unknownUnqualifiedColumn = null;

        foreach (SetAssignment a in _syntax.Assignments)
        {
            if (a.Qualifier is { } qual
                && !string.Equals(qual, scopeName, StringComparison.OrdinalIgnoreCase)
                && !(_syntax.TargetAlias is null && string.Equals(qual, _syntax.TargetName, StringComparison.OrdinalIgnoreCase)))
            {
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.QualifiedSetTarget", $"SET target qualifier '{qual}' does not match '{scopeName}'");
            }
            ColumnDescriptor? col = slot.Column(a.Column);
            if (col is null)
            {
                if (a.Qualifier is null && _syntax.Assignments.Count == 1)
                {
                    unknownUnqualifiedColumn = a.Column;
                    if (BindExpression(a.Value, scope, out _) is { } unkRhsFailure)
                    {
                        return unkRhsFailure;
                    }
                    continue;
                }
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnknownUpdateColumn", $"UPDATE SET target column '{a.Column}' is not a column of '{_syntax.TargetName}'");
            }
            if (col.CalculatedResultType is not null || (col.ExtendedFlags & 0xC0) != 0)
            {
                // evidence/r-q59-ready-gate/calc-field-expression-accdb call 54, evidence/r-q2-fmt-sort/calc-recompute-accdb call 141:
                // SQL UPDATE targeting a calculated column fails 3113 "Cannot update '<col>'; field not updateable."
                return SqlFailure.Ace(SqlPhase.Bind, 3113, $"Cannot update '{col.Name}'; field not updateable.");
            }
            if (!seen.Add(col.Ordinal))
            {
                // r-sql-2-3/act-upd-assign: UPDATE T SET V = 1, V = 2 -> 3063 Duplicate output destination 'V'.
                return SqlFailure.Ace(SqlPhase.Bind, 3063, SqlMessages.DuplicateDestination(a.Column));
            }
            if (HasSubquerySyntax(a.Value.Syntax.Root!))
            {
                // evidence/r-q125-sql-clauses/action-subqueries-{accdb,mdb} (upd-set-corr, upd-set-uncorr, upd-set-noagg):
                // subqueries in UPDATE SET fail ACE 3073 ("Operation must use an updateable query.").
                return SqlFailure.Ace(SqlPhase.Bind, 3073, SqlMessages.NotUpdateable);
            }
            bool allowBareBinary = col.TypeCode is NativeTypes.Binary or NativeTypes.Ole;
            bool allowBareGuid = col.TypeCode == NativeTypes.Guid;
            if (BindExpression(a.Value, scope, out ExpressionProgram? rhs, allowBareBinary, allowBareGuid) is { } rf)
            {
                return rf;
            }
            _assignments.Add(new BoundAssignment(col, rhs!, a.Value));
        }

        if (_syntax.Where is { } where)
        {
            scope.InWhere = true;
            if (BindExpression(where, scope, out ExpressionProgram? boundWhere) is { } wf)
            {
                return wf;
            }
            Where = boundWhere;
        }
        if (unknownUnqualifiedColumn is not null)
        {
            if (ParameterList.Count == 0)
            {
                // evidence/r-q2-ado-misc/ado-recordsaffected-byref calls #110, #117:
                // UPDATE K SET NoSuchColumn = 1 fails as an unbound parameter (3061 / 0x80040E10).
                return SqlFailure.Ace(SqlPhase.Bind, 3061, SqlMessages.TooFewParameters(1));
            }
            return SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnknownUpdateColumn", $"UPDATE SET target column '{unknownUnqualifiedColumn}' is not a column of '{_syntax.TargetName}'");
        }
        return null;
    }

    private SqlFailure? BindJoinedUpdate(ISqlDatabase database, SelectSyntax updateFrom)
    {
        BoundSelect? boundFrom = BoundSelect.BindUpdateSources(updateFrom, database, ParameterList, out SqlFailure? uf, HostContext);
        if (boundFrom is null)
        {
            return uf;
        }
        UpdateSelect = boundFrom;
        if (boundFrom.ParametersFailure is { } pf)
        {
            ParametersFailure ??= pf;
        }
        if (_syntax.Where is not null && HasPreservedOnFilter(boundFrom.Tree))
        {
            // evidence/r-q125-sql-clauses/outer-join-preserved-on-{accdb,mdb} (p15_par_where):
            // parenthesized outer-join preserved-side ON predicate combined with a WHERE clause fails ACE 3072.
            return SqlFailure.Ace(SqlPhase.Bind, 3072, "Invalid argument to function.");
        }

        var scope = new BoundSelect.SourceScope(
            boundFrom.SourceList,
            [],
            ParameterList,
            Source,
            bindSubquery: (node, enclosing, leftContract) => BindActionSubquery(database, node, enclosing, leftContract));

        var seen = new HashSet<(int Slot, int Ordinal)>();
        string? unknownUnqualifiedColumn = null;

        foreach (SetAssignment a in _syntax.Assignments)
        {
            SourceSlot? matchedSlot = null;
            ColumnDescriptor? col = null;
            if (a.Qualifier is { } qual)
            {
                int qualMatches = 0;
                foreach (SourceSlot s in boundFrom.SourceList)
                {
                    if (string.Equals(s.ScopeName, qual, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedSlot = s;
                        qualMatches++;
                    }
                }
                if (qualMatches == 0)
                {
                    return SqlFailure.Open(SqlPhase.Bind, "NotModelled.QualifiedSetTarget", $"SET target qualifier '{qual}' does not match any UPDATE source");
                }
                if (qualMatches > 1)
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3079, $"The specified field '{a.Column}' could refer to more than one table listed in the FROM clause of your SQL statement.");
                }
                if (matchedSlot!.Subquery is not null)
                {
                    if (!TryResolveDerivedUpdateColumn(matchedSlot, a.Column, out col, out SqlFailure? derivedTargetFail))
                    {
                        return derivedTargetFail;
                    }
                }
                else
                {
                    col = matchedSlot.Column(a.Column);
                    if (col is null)
                    {
                        return SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnknownUpdateColumn", $"UPDATE SET target column '{qual}.{a.Column}' is not a column of '{matchedSlot.TableName}'");
                    }
                }
            }
            else
            {
                int colMatches = 0;
                foreach (SourceSlot s in boundFrom.SourceList)
                {
                    if (s.Subquery is not null)
                    {
                        if (s.SubqueryColumn(a.Column) >= 0)
                        {
                            matchedSlot = s;
                            colMatches++;
                        }
                    }
                    else if (s.Column(a.Column) is { } candidate)
                    {
                        matchedSlot = s;
                        col = candidate;
                        colMatches++;
                    }
                }
                if (colMatches > 1)
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3079, $"The specified field '{a.Column}' could refer to more than one table listed in the FROM clause of your SQL statement.");
                }
                if (colMatches == 0)
                {
                    if (_syntax.Assignments.Count == 1)
                    {
                        unknownUnqualifiedColumn = a.Column;
                        if (BindExpression(a.Value, scope, out _) is { } unkRhsFailure)
                        {
                            return unkRhsFailure;
                        }
                        continue;
                    }
                    return SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnknownUpdateColumn", $"UPDATE SET target column '{a.Column}' is not a column of any source table");
                }
                if (matchedSlot!.Subquery is not null)
                {
                    if (!TryResolveDerivedUpdateColumn(matchedSlot, a.Column, out col, out SqlFailure? derivedTargetFail))
                    {
                        return derivedTargetFail;
                    }
                }
            }

            if (col!.CalculatedResultType is not null || (col.ExtendedFlags & 0xC0) != 0)
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3113, $"Cannot update '{col.Name}'; field not updateable.");
            }
            if (!seen.Add((matchedSlot!.Index, col.Ordinal)))
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3063, SqlMessages.DuplicateDestination(a.Column));
            }
            if (HasSubquerySyntax(a.Value.Syntax.Root!))
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3073, SqlMessages.NotUpdateable);
            }
            bool allowBareBinary = col.TypeCode is NativeTypes.Binary or NativeTypes.Ole;
            bool allowBareGuid = col.TypeCode == NativeTypes.Guid;
            if (BindExpression(a.Value, scope, out ExpressionProgram? rhs, allowBareBinary, allowBareGuid) is { } rf)
            {
                return rf;
            }
            _assignments.Add(new BoundAssignment(col, rhs!, a.Value, matchedSlot.Index));
        }

        if (_syntax.Where is { } where)
        {
            scope.InWhere = true;
            if (BindExpression(where, scope, out ExpressionProgram? boundWhere) is { } wf)
            {
                return wf;
            }
            Where = boundWhere;
        }
        if (unknownUnqualifiedColumn is not null)
        {
            if (ParameterList.Count == 0)
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3061, SqlMessages.TooFewParameters(1));
            }
            return SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnknownUpdateColumn", $"UPDATE SET target column '{unknownUnqualifiedColumn}' is not a column of any source table");
        }
        if (boundFrom.SourceList.Any(static s => s.Subquery is { } sub && IsNonUpdateableActionSubquery(sub)))
        {
            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 call 184),
            // evidence/r-q125-sql-clauses/action-joined-update-{accdb,mdb} (u08-join-der-agg, u09-join-qagg):
            // UPDATE involving a grouped/DISTINCT/UNION/crosstab derived or saved subquery fails ACE 3073.
            return SqlFailure.Ace(SqlPhase.Bind, 3073, SqlMessages.NotUpdateable);
        }
        if (boundFrom.ComplexExpansionList.Count > 0)
        {
            return SqlFailure.Open(SqlPhase.Bind, "NotModelled.MvfJoinAction", "joined UPDATE on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
        }

        SourceSlot targetSlot = boundFrom.SourceList[_assignments[0].SourceSlot];
        UpdateTargetSlot = targetSlot.Index;
        if (targetSlot.Subquery is { Sources: [SourceSlot subBase] })
        {
            TargetTable = subBase.Table;
            TargetName = subBase.TableName;
        }
        else
        {
            TargetTable = targetSlot.Table;
            TargetName = targetSlot.TableName;
        }
        return null;
    }

    private static bool IsNonUpdateableActionSubquery(BoundSelect sub) =>
        sub.Grouped
        || sub.IsUnion
        || sub.IsCrosstab
        || sub.Predicate == SelectPredicate.Distinct
        || sub.Sources.Any(static s => s.Subquery is { } inner && IsNonUpdateableActionSubquery(inner));

    private static bool HasPreservedOnFilter(SourceNode? node) => node switch
    {
        JoinNode j => j.PreservedOnFilter is not null || HasPreservedOnFilter(j.Left) || HasPreservedOnFilter(j.Right),
        CrossNode c => c.Items.Any(HasPreservedOnFilter),
        _ => false,
    };

    private static bool TryResolveDerivedUpdateColumn(
        SourceSlot slot,
        string columnName,
        out ColumnDescriptor? column,
        out SqlFailure? failure)
    {
        column = null;
        failure = null;
        BoundSelect sub = slot.Subquery!;
        int colIdx = slot.SubqueryColumn(columnName);
        if (colIdx < 0)
        {
            failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnknownUpdateColumn", $"UPDATE SET target column '{slot.ScopeName}.{columnName}' is not a column of '{slot.ScopeName}'");
            return false;
        }
        if (IsNonUpdateableActionSubquery(sub)
            || sub.Sources.Count != 1
            || sub.Sources[0].Subquery is not null)
        {
            failure = SqlFailure.Ace(SqlPhase.Bind, 3073, SqlMessages.NotUpdateable);
            return false;
        }
        ResultColumn rc = sub.Columns[colIdx];
        if (rc.Origin != ColumnOrigin.BaseColumn || rc.SourceColumn is null)
        {
            failure = SqlFailure.Ace(SqlPhase.Bind, 3073, SqlMessages.NotUpdateable);
            return false;
        }
        // evidence/r-q125-sql-clauses/action-joined-update-{accdb,mdb} (u06-target-der, u10-join-set-der):
        // UPDATE targeting a base column of an ungrouped single-table derived subquery writes through to that base table.
        column = rc.SourceColumn.Column;
        return true;
    }

    private static bool HasSubquerySyntax(SyntaxNode root)
    {
        foreach (SyntaxNode n in BoundSelect.Walk(root))
        {
            if (n.Kind is SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison)
            {
                return true;
            }
        }
        return false;
    }

    private SqlFailure? BindDelete(ISqlDatabase database)
    {
        if (_syntax.DeleteFrom is { } deleteFrom)
        {
            BoundSelect? boundFrom = BoundSelect.BindUpdateSources(deleteFrom, database, ParameterList, out SqlFailure? df, HostContext);
            if (boundFrom is null)
            {
                return df;
            }
            UpdateSelect = boundFrom;
            if (boundFrom.ParametersFailure is { } pf)
            {
                ParametersFailure ??= pf;
            }
            if (_syntax.Where is not null && HasPreservedOnFilter(boundFrom.Tree))
            {
                // evidence/r-q125-sql-clauses/outer-join-preserved-on-{accdb,mdb} (p15_par_where):
                // parenthesized outer-join preserved-side ON predicate combined with a WHERE clause fails ACE 3072.
                return SqlFailure.Ace(SqlPhase.Bind, 3072, "Invalid argument to function.");
            }
            if (boundFrom.ComplexExpansionList.Count > 0)
            {
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.MvfJoinAction", "joined DELETE on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            }
            string qual = _syntax.DeleteQualifier!;
            SourceSlot? matchedSlot = null;
            int qualMatches = 0;
            foreach (SourceSlot s in boundFrom.SourceList)
            {
                if (string.Equals(s.ScopeName, qual, StringComparison.OrdinalIgnoreCase))
                {
                    matchedSlot = s;
                    qualMatches++;
                }
            }
            if (qualMatches == 0)
            {
                // evidence/r-q125-sql-clauses/action-joined-delete-{accdb,mdb} (d07-del-badqual):
                // DELETE NoSuch.* FROM T INNER JOIN SPk ... fails ACE 3070 ("does not recognize 'NoSuch.*'").
                return SqlFailure.Ace(SqlPhase.Bind, 3070, $"The Microsoft Access database engine does not recognize '{qual}.*' as a valid field name or expression.");
            }
            if (qualMatches > 1)
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3079, $"The specified field '{qual}.*' could refer to more than one table listed in the FROM clause of your SQL statement.");
            }
            if (matchedSlot!.Subquery is not null)
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3086, SqlMessages.CouldNotDeleteFromTables);
            }
            if (boundFrom.SourceList.Any(static s => s.Subquery is { } sub && IsNonUpdateableActionSubquery(sub)))
            {
                // evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb (calls 129/138 ACCDB & 364/365 MDB),
                // evidence/r-q125-sql-clauses/action-joined-delete-{accdb,mdb} (d12..d15):
                // joined DELETE with a grouped/DISTINCT/UNION derived or saved subquery fails ACE 3086 without DISTINCTROW
                // and succeeds with DISTINCTROW; ungrouped derived subqueries succeed both with and without DISTINCTROW.
                if (!_syntax.DeleteDistinctRow)
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3086, SqlMessages.CouldNotDeleteFromTables);
                }
            }
            UpdateTargetSlot = matchedSlot.Index;
            TargetTable = matchedSlot.Table;
            TargetName = matchedSlot.TableName;
            if (TargetTable.Columns.Any(static c => c.TypeCode == NativeTypes.Complex))
            {
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.ComplexJoinedDelete", $"joined DELETE targeting complex table '{TargetName}' is not recorded");
            }
            if (_syntax.Where is { } joinedWhere)
            {
                var scope = new BoundSelect.SourceScope(
                    boundFrom.SourceList,
                    [],
                    ParameterList,
                    Source,
                    bindSubquery: (node, enclosing, leftContract) => BindActionSubquery(database, node, enclosing, leftContract))
                {
                    InWhere = true,
                };
                if (BindExpression(joinedWhere, scope, out ExpressionProgram? boundWhere) is { } wf)
                {
                    return wf;
                }
                Where = boundWhere;
            }
            return null;
        }
        if (_syntax.Where is { } where)
        {
            string scopeName = _syntax.TargetAlias ?? _syntax.TargetName;
            var slot = new SourceSlot(0, scopeName, _syntax.TargetName, TargetTable);
            var scope = new BoundSelect.SourceScope(
                [slot],
                [],
                ParameterList,
                Source,
                bindSubquery: (node, enclosing, leftContract) => BindActionSubquery(database, node, enclosing, leftContract))
            {
                InWhere = true,
            };
            if (BindExpression(where, scope, out ExpressionProgram? boundWhere) is { } wf)
            {
                return wf;
            }
            Where = boundWhere;
        }
        return null;
    }

    private SqlFailure? ResolveTargetColumns(IReadOnlyList<string> names)
    {
        var seen = new HashSet<int>();
        foreach (string colName in names)
        {
            ColumnDescriptor? found = null;
            foreach (ColumnDescriptor c in TargetTable.Columns)
            {
                if (string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase))
                {
                    found = c;
                    break;
                }
            }
            if (found is null)
            {
                // r-def-expr-sql/sql-insert-values-forms: unknown destination field -> 3127.
                return SqlFailure.Ace(SqlPhase.Bind, 3127, SqlMessages.UnknownInsertField(colName));
            }
            if (!seen.Add(found.Ordinal))
            {
                // r-def-expr-sql/sql-insert-values-forms: INSERT INTO U (ID, ID) -> 3063.
                return SqlFailure.Ace(SqlPhase.Bind, 3063, SqlMessages.DuplicateDestination(colName));
            }
            if (found.CalculatedResultType is not null || (found.ExtendedFlags & 0xC0) != 0)
            {
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.InsertCalculatedColumn", $"INSERT targeting calculated column '{found.Name}' is not recorded");
            }
            _insertColumns.Add(found);
        }
        return null;
    }

    private SqlFailure? BindExpression(Fragment fragment, BoundSelect.SourceScope scope, out ExpressionProgram? bound, bool allowBareBinary = false, bool allowBareGuid = false)
    {
        bound = ExpressionProgram.Bind(fragment.Syntax.Root!, scope, Context, HostContext, out ExpressionFailure? f, allowBareBinary: allowBareBinary, allowBareGuid: allowBareGuid);
        if (f is not null)
        {
            _ = bound?.ReleaseHostFunctions();
            bound = null;
            return SqlFailure.Of(f, SqlPhase.Bind, Source, fragment.Start, fragment.End);
        }
        _ownedExpressions.Add(bound!);
        return null;
    }

    private PortabilityRequirements ComputePortability()
    {
        PortabilityRequirements acc = SourceSelect?.Portability ?? UpdateSelect?.Portability ?? PortabilityRequirements.Portable;
        foreach (ExpressionProgram e in _ownedExpressions)
        {
            acc = acc.Union(e.Portability);
        }
        foreach (BoundSubquery sub in _subqueries)
        {
            acc = acc.Union(sub.Plan.Portability);
        }
        return acc;
    }

    public void Dispose()
    {
        Exception? firstEx = null;
        foreach (ExpressionProgram e in _ownedExpressions)
        {
            BoundSelect.ReleaseProgram(e, ref firstEx);
        }
        _ownedExpressions.Clear();
        foreach (BoundSubquery sub in _subqueries)
        {
            try { sub.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        }
        _subqueries.Clear();
        try { SourceSelect?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        SourceSelect = null;
        try { UpdateSelect?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        UpdateSelect = null;
        _syntax.Dispose();
        BoundSelect.ThrowIfAny(firstEx);
    }
}
