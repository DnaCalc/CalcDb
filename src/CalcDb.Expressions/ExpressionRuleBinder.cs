using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>
/// Classification of a field-level <c>ValidationRule</c> text after <see cref="ExpressionRuleBinder.ExpandFieldRule"/>
/// resolves implied operands (qualified.md <c>R-EXPR-1 EXPR-MUTATION</c>, <c>r-q37</c>, <c>r-q42</c>).
/// </summary>
public enum FieldRuleForm : byte
{
    /// <summary>Parsed as a complete non-literal expression as written (e.g. <c>[V] &gt; 0</c>, <c>1/0</c>).</summary>
    Direct,

    /// <summary>Parsed as a bare literal and expanded to <c>[Field] = (literal)</c>.</summary>
    Literal,

    /// <summary>Parsed as a single implied-operand clause after prepending <c>[Field] </c> once (e.g. <c>&gt; 10</c>, <c>Like 'A*'</c>, <c>Between 1 And 10</c>).</summary>
    SingleImplied,

    /// <summary>
    /// Top-level <c>And</c>-joined clauses that each start with <c>&lt;&gt;</c>, expanded by prepending <c>[Field] </c>
    /// to each clause (<c>r-q37-valrule-put</c>; <c>r-q42-field-rule-and/rule-and2-ne-*</c>, <c>rule-and3-ne-*</c>).
    /// </summary>
    AndNotEqualImplied,

    /// <summary>
    /// A field-rule form with no ACE put/enforcement record (for example, bare negative numeric literals such as
    /// <c>-5</c>, <c>1 Or -5</c>, or <c>Not -5</c>, where leaving <c>-5</c> unrewritten would silently evaluate as truthy).
    /// </summary>
    UnrecordedMultiClause,

    /// <summary>Did not parse as a direct, literal, single implied, or multi-clause field rule.</summary>
    Unparsed,

    /// <summary>
    /// Recursive multi-clause, parenthesized, <c>Not</c>-prefixed, mixed explicit/implied, bare-literal-in-logical, or
    /// leading-<c>And</c> field rule expanded per <c>r-q42-field-rule-and</c> (qualified.md <c>R-EXPR-1 EXPR-MUTATION r-q42</c>).
    /// </summary>
    MultiClause,
}

/// <summary>
/// The default and validation adapters of II-10 §21 over the one expression service (<see cref="ExpressionProgram"/>), as
/// the ISAM's <see cref="IMutationRuleBinder"/> asks for them (W-05/edit-frames). Beside <see cref="FindCriteria"/>, the
/// Find adapter: it adds no evaluator. The DAO adapter compiles a table's <see cref="MutationSemantics"/> through it.
/// <list type="bullet">
/// <item>A default binds with no field in scope (II-10 §21 "restricted builtin environment") and is evaluated once per
/// AddNew.</item>
/// <item>A field rule is field-local (qualified.md R-EXPR-1 EXPR-MUTATION, Branch D, <c>r-q42</c>). <b>The implied
/// operand:</b> <see cref="ExpandFieldRule"/> is the single expansion used by both enforcement
/// (<see cref="BindFieldRule"/>) and DAO <c>Field.ValidationRule</c> put validation: inside <c>And</c>, <c>Or</c>,
/// <c>Xor</c>, <c>Eqv</c>, <c>Imp</c>, parentheses and <c>Not</c>, every clause starting with an operator
/// (<c>=</c>, <c>&lt;&gt;</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>Between</c>, <c>In</c>,
/// <c>Like</c>, <c>Is [Not] Null</c>, <c>Not Like/In/Between</c>) takes the field as its left operand, bare literals
/// read as <c>[Field] = (literal)</c> (<c>Not 'a'</c> is <c>Not [Field] = ('a')</c>; <c>r-q42-field-rule-and</c>),
/// explicit <c>[Field]</c> clauses mix with implied ones, and comparisons chain to the left (<c>&lt;&gt; 'a' = False</c>
/// is <c>([W] &lt;&gt; 'a') = False</c>). A rule that does not name its field alone is refused by name.</item>
/// <item>A rule's result: Null and True admit, False rejects (EXPR-MUTATION: a Null result admits the row, <c>([V] &gt; 0)
/// And Null</c> rejects only V &lt;= 0); an evaluation failure is 3802; any other value is not modelled.</item>
/// </list>
/// </summary>
public sealed class ExpressionRuleBinder(ExpressionContext query) : IMutationRuleBinder
{
    private readonly ExpressionContext _default = new(query.Lcid, query.Compare, query.DatabaseOrder, ExpressionUse.DefaultValue, query.TextOrder, query.Ansi92Like);
    private readonly ExpressionContext _rule = new(query.Lcid, query.Compare, query.DatabaseOrder, ExpressionUse.ValidationRule, query.TextOrder, query.Ansi92Like);

    /// <summary>
    /// Expands a field-level <c>ValidationRule</c> expression against <paramref name="columnName"/> and reports which
    /// syntactic form (<paramref name="form"/>) was matched. Both <see cref="BindFieldRule"/> and DAO
    /// <c>Field.ValidationRule</c> put validation share this helper so stored rules and enforcement never disagree on
    /// expansion.
    /// </summary>
    public static string ExpandFieldRule(string text, string columnName, out FieldRuleForm form)
    {
        string rule = text.TrimEnd('\0').Trim();
        if (rule.Length == 0)
        {
            form = FieldRuleForm.Unparsed;
            return rule;
        }

        string field = "[" + columnName + "]";
        return ExpressionSyntax.ExpandFieldRule(rule, field, out form);
    }

    public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
    {
        IFieldDefault? bound = BindDefault(table, column, text, out notAdmitted, out ExpressionFailure? bindFailure);
        notAdmitted ??= bindFailure?.ToString();
        return bound;
    }

    public IFieldDefault? BindDefault(
        TableDefinition table,
        ColumnDescriptor column,
        string text,
        out string? notAdmitted,
        out ExpressionFailure? bindFailure,
        ExpressionProgramCache? cache = null)
    {
        bindFailure = null;
        string trimmed = text.TrimEnd('\0');
        string compileSource = trimmed;
        bool isHostClock = false;
        using (ExpressionSyntax syntax = ExpressionSyntax.Parse(trimmed))
        {
            if (FindHostClockFunction(syntax.Root) is { } hostFn)
            {
                if (hostFn.Parenless)
                {
                    // evidence/r-q129-expr-funcs/func-availability-contexts-accdb and func-availability-contexts-mdb
                    // (clk_dt_bare_d, clk_dt_bare_n, clk_txt_bare_t, after_dt2_bare_date_def, tval_row2):
                    // bare unbracketed Now on DateTime evaluates as Now(); bare Date/Time are literal strings on Text/Memo ("Time")
                    // and fail ACE 13 ("Type mismatch") on non-text columns (DateTime, ExtendedDateTime, etc.);
                    // unprobed bare Now on non-DateTime and bare Timer stay refused by name.
                    if (syntax.Root is { Kind: SyntaxKind.Name, Bracketed: false, Text: { } bareName })
                    {
                        if (string.Equals(bareName, "Now", StringComparison.OrdinalIgnoreCase)
                            && column.TypeCode == NativeTypes.DateTime)
                        {
                            compileSource = "Now()";
                            isHostClock = true;
                        }
                        else if (string.Equals(bareName, "Date", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(bareName, "Time", StringComparison.OrdinalIgnoreCase))
                        {
                            if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo)
                            {
                                compileSource = "\"" + bareName + "\"";
                            }
                            else
                            {
                                bindFailure = ExpressionFailure.Ace(ExpressionPhase.Bind, 13, "Type mismatch");
                                notAdmitted = null;
                                return null;
                            }
                        }
                        else
                        {
                            notAdmitted = column.TypeCode == NativeTypes.ExtendedDateTime
                                ? $"NotModelled.ExtendedDateTimeClockDefault: paren-less host-clock function {hostFn.Name} in DefaultValue on DATETIME2 column '{column.Name}'"
                                : $"NotModelled.DefaultHostFunction: paren-less host-clock function {hostFn.Name} in DefaultValue on column '{column.Name}'";
                            return null;
                        }
                    }
                    else
                    {
                        notAdmitted = column.TypeCode == NativeTypes.ExtendedDateTime
                            ? $"NotModelled.ExtendedDateTimeClockDefault: paren-less host-clock function {hostFn.Name} in DefaultValue on DATETIME2 column '{column.Name}'"
                            : $"NotModelled.DefaultHostFunction: paren-less host-clock function {hostFn.Name} in DefaultValue on column '{column.Name}'";
                        return null;
                    }
                }
                else
                {
                    isHostClock = true;
                }

                if (isHostClock)
                {
                    if (column.TypeCode == NativeTypes.Guid)
                    {
                        // evidence/r-q129-expr-funcs/func-availability-contexts-accdb and func-availability-contexts-mdb (clk_guid_date):
                        // Date() on GUID fails ACE 13 ("Type mismatch"); other host-clock functions on GUID stay refused by name.
                        if (syntax.Root is { Kind: SyntaxKind.Call, Bracketed: false, Items.Count: 0, Text: { } callName }
                            && string.Equals(callName, "Date", StringComparison.OrdinalIgnoreCase))
                        {
                            bindFailure = ExpressionFailure.Ace(ExpressionPhase.Bind, 13, "Type mismatch");
                            notAdmitted = null;
                            return null;
                        }
                        notAdmitted = $"NotModelled.Function: host-clock function {hostFn.Name}() in DefaultValue on GUID column '{column.Name}'";
                        return null;
                    }
                    // evidence/r-q95-ready-gate, evidence/r-q99-ready-gate, &
                    // evidence/r-q129-expr-funcs/func-availability-contexts-accdb and func-availability-contexts-mdb
                    // (clk_bin_date, clk_bin_timer, clk_ole_now, after_dt2_now_def, tval_row2):
                    // paren-full Date()/Now()/Time()/Timer() (and bare Now on DateTime) are admitted on DateTime, ExtendedDateTime,
                    // Binary, Ole, Text, Memo, Long, Integer, Double, Currency, Byte, Boolean (YesNo), Single, Numeric, and BigInt;
                    // unrecorded column types (Complex) stay refused by name.
                    if (column.TypeCode is not (NativeTypes.DateTime or NativeTypes.ExtendedDateTime
                        or NativeTypes.Binary or NativeTypes.Ole or NativeTypes.Text or NativeTypes.Memo
                        or NativeTypes.Long or NativeTypes.Integer or NativeTypes.Double or NativeTypes.Currency
                        or NativeTypes.Byte or NativeTypes.Boolean or NativeTypes.Single or NativeTypes.Numeric or NativeTypes.BigInt))
                    {
                        notAdmitted = $"NotModelled.Function: host-clock function {hostFn.Name}() in DefaultValue on unrecorded column type 0x{column.TypeCode:X2} '{column.Name}'";
                        return null;
                    }
                }
            }
        }
        ExpressionFailure? failure = null;
        bool bypassCacheForRnd = compileSource.Contains("Rnd", StringComparison.OrdinalIgnoreCase);
        ExpressionProgram? program = cache is null || bypassCacheForRnd
            ? ExpressionProgram.Compile(compileSource, new NoFields(), _default, out failure)
            : cache.GetOrAdd(
                new ExpressionProgramCacheKey(
                    compileSource,
                    cache.CurrentSchemaGeneration,
                    "empty-default",
                    ExpressionProgramCache.BuildCollationKey(_default),
                    _default.Use,
                    HasHostContext: false),
                () => ExpressionProgram.Compile(compileSource, new NoFields(), _default, out failure));
        if (program is null)
        {
            if (failure is { IsNotModelled: false })
            {
                bindFailure = failure;
                notAdmitted = null;
            }
            else
            {
                notAdmitted = failure?.ToString();
            }
            return null;
        }
        notAdmitted = null;
        return new Default(program.CreateEvaluator(), column, _default.Lcid, isHostClock);
    }

    private static (string Name, bool Parenless)? FindHostClockFunction(SyntaxNode? node)
    {
        if (node is null)
        {
            return null;
        }
        (string Name, bool Parenless)? best = null;
        if ((node.Kind == SyntaxKind.Call || node.Kind == SyntaxKind.Name)
            && !node.Bracketed
            && node.Text is { } name
            && (string.Equals(name, "Date", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Now", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Time", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Timer", StringComparison.OrdinalIgnoreCase)))
        {
            best = (name, node.Kind == SyntaxKind.Name);
            if (best.Value.Parenless)
            {
                return best;
            }
        }
        if (FindHostClockFunction(node.Left) is { } left)
        {
            if (left.Parenless)
            {
                return left;
            }
            best ??= left;
        }
        if (FindHostClockFunction(node.Right) is { } right)
        {
            if (right.Parenless)
            {
                return right;
            }
            best ??= right;
        }
        foreach (SyntaxNode item in node.Items)
        {
            if (FindHostClockFunction(item) is { } found)
            {
                if (found.Parenless)
                {
                    return found;
                }
                best ??= found;
            }
        }
        return best;
    }

    public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
    {
        string source = ExpandFieldRule(text, column.Name, out FieldRuleForm form);
        if (form == FieldRuleForm.UnrecordedMultiClause)
        {
            notAdmitted = "NotModelled.FieldRuleMultiClause: enforcing an unrecorded multi-clause or parenthesized implied-operand field ValidationRule has no ACE enforcement record";
            return null;
        }
        bool bareTextLiteral = false;
        string bindSource = source;
        if (form == FieldRuleForm.Literal)
        {
            using ExpressionSyntax literalSyntax = ExpressionSyntax.Parse(text.TrimEnd('\0').Trim());
            bareTextLiteral = literalSyntax.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text };
            if (literalSyntax.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Boolean } boolLiteral
                && column.TypeCode == NativeTypes.Long)
            {
                // r-expr-1/mut-validation-rules (0c02b9534a.a1 #135..#165) and r-fix-expr-sql/validation-rule-literals
                // (e7c3545cec.a1 Vr6/Vr7): bare field rules "True"/"False" on a LONG column compare numerically against
                // -1/0 (admitting only -1/Null for True and 0/Null for False), not by SQL predicate truthiness.
                int numericTarget = (short)boolLiteral.Value.Int64 != 0 ? -1 : 0;
                bindSource = $"[{column.Name.Replace("]", "]]")}] = ({numericTarget})";
            }
        }
        ExpressionProgram? program = ExpressionProgram.Compile(bindSource, new ExpressionSchema(table), _rule, out ExpressionFailure? failure);
        if (program is null)
        {
            notAdmitted = failure?.ToString();
            return null;
        }
        // r-expr-1/mut-validation-rules (9d6f3c59df.a1 #175/#185/#205): a 0-field constant expression such as "1/0"
        // binds at field level so evaluation fails 3802; if a 0-field rule succeeds evaluation (e.g. "1 < 2"), Rule.Evaluate
        // still refuses NotModelled.FieldRuleForm per qualified.md EXPR-MUTATION Open. Multi-field or other-field rules stay
        // refused at bind time.
        if (program.Fields.Count > 1 || (program.Fields.Count == 1 && program.Fields[0].Column.Ordinal != column.Ordinal))
        {
            notAdmitted = "NotModelled.FieldRuleForm: a field rule that does not name its field alone, read as a complete expression";
            return null;
        }
        bool isTimerZeroFieldRule = false;
        if (program.Fields.Count == 0)
        {
            using ExpressionSyntax ruleSyntax = ExpressionSyntax.Parse(bindSource);
            isTimerZeroFieldRule = IsTimerZeroFieldComparison(ruleSyntax.Root);
        }
        notAdmitted = null;
        return new Rule(program.CreateEvaluator(), bareTextLiteral: bareTextLiteral, zeroFieldFieldRule: program.Fields.Count == 0, isTimerZeroFieldRule: isTimerZeroFieldRule);
    }

    public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) =>
        BindTableRule(table, text, out notAdmitted, out _);

    public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted, out string? missingField)
    {
        var schema = new TableRuleSchema(table);
        ExpressionProgram? program = ExpressionProgram.Compile(text.TrimEnd('\0'), schema, _rule, out ExpressionFailure? failure);
        notAdmitted = failure?.ToString();
        missingField = program is null && failure is { IsNotModelled: false, Number: 3070 }
            ? schema.FirstMissingField
            : null;
        return program is null ? null : new Rule(program.CreateEvaluator());
    }

    public ICalculatedExpression? BindCalculated(
        TableDefinition table,
        ColumnDescriptor column,
        string expressionText,
        bool admissionOnly,
        out CalculatedBindStatus status,
        out string? detail)
    {
        string source = expressionText.TrimEnd('\0').Trim();
        if (source.Length == 0)
        {
            status = admissionOnly ? CalculatedBindStatus.Disallowed : CalculatedBindStatus.InvalidExpression;
            detail = $"The expression {expressionText} cannot be used in a calculated column.";
            return null;
        }
        var schema = new CalculatedColumnSchema(table, column, admissionOnly);
        // r-q2-fmt-sort/calc-magnitudes-accdb (324[2].1[4].0): I4 * I4 widening (VT_I4 -> VT_R8) reaches the target
        // calculated-column conversion (CTCur [A] * 100000 -> VT_CY -214748364700000; CTLong still overflows 6 in
        // AssignmentConversion.ConvertCalculated).
        ExpressionProgram? program = ExpressionProgram.CompileCalculated(source, schema, _rule.Folding, out ExpressionFailure? failure);
        if (program is null)
        {
            if (failure is { IsNotModelled: true })
            {
                status = CalculatedBindStatus.NotModelled;
                detail = failure.ToString();
            }
            else if (failure is { Number: 3883 })
            {
                status = CalculatedBindStatus.InvalidExpression;
                detail = failure.Message;
            }
            else if (failure is { Number: 3950 })
            {
                status = CalculatedBindStatus.SyntaxError;
                detail = failure.Message;
            }
            else if (failure is { Number: 3859 } || admissionOnly)
            {
                status = CalculatedBindStatus.Disallowed;
                detail = failure?.Message ?? $"The expression {source} cannot be used in a calculated column.";
            }
            else
            {
                status = CalculatedBindStatus.InvalidExpression;
                detail = failure?.Message ?? "This calculated column contains an invalid expression.";
            }
            return null;
        }
        status = CalculatedBindStatus.Admitted;
        detail = null;
        return new CalculatedExpression(program);
    }

    /// <summary>
    /// Returns the first unqualified missing field name referenced by a broken calculated-column expression
    /// (<c>r-q61-ready-gate/calc-excl-and-eval-errors-accdb</c> calls 161, 166, 171, 176; <c>r-q59</c> #117), or null
    /// when the expression has no missing field.
    /// </summary>
    public string? FindMissingCalculatedField(TableDefinition table, ColumnDescriptor column, string expressionText)
    {
        string source = expressionText.TrimEnd('\0').Trim();
        if (source.Length == 0)
        {
            return null;
        }
        var schema = new CalculatedColumnSchema(table, column, admissionOnly: false);
        _ = ExpressionProgram.CompileCalculated(source, schema, _rule.Folding, out _);
        return schema.FirstMissingField;
    }

    /// <summary>A scope with no names: a default reads no field.</summary>
    private sealed class NoFields : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.DefaultName", $"a default naming '{name}'");
            return null;
        }
    }

    /// <summary>
    /// Table-rule scope capturing the first unresolved unqualified field name so stale TableDef validation rules
    /// surface ACE 3799 (<c>Could not find field '...'</c>) per <c>r-q65/e3b7830578.a1</c> calls 250, 254.
    /// </summary>
    private sealed class TableRuleSchema(TableDefinition table) : ExpressionSchema(table)
    {
        public string? FirstMissingField { get; private set; }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            ColumnBinding? resolved = base.Resolve(name, out failure);
            if (resolved is null && !name.Contains('.', StringComparison.Ordinal) && FirstMissingField is null)
            {
                FirstMissingField = name;
            }
            return resolved;
        }
    }

    /// <summary>
    /// Table-column scope for calculated columns (evidence/r-q59-ready-gate/calc-field-expression-accdb,
    /// evidence/r-q-fmt-sort/calc-dependency-accdb, evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb
    /// 0ed0144840.a1): admits ordinary columns and other calculated columns of the same table by unqualified name;
    /// refuses self-references, table-qualified names, and unresolved names with 3859 at admission time (mapped to
    /// 3866/3867 by attached-field DDL) or 3883 when loading an already-stored table. At admission time, forward
    /// references to a later-ordinal calculated column (only possible in draft <c>CreateTableDef</c>) are refused as
    /// <c>NotModelled.ForwardCalculatedColumnReference</c> so draft <c>TableDefs.Append</c> cannot admit a circular
    /// calculated-column graph without catalog-level cycle validation.
    /// </summary>
    private sealed class CalculatedColumnSchema(TableDefinition table, ColumnDescriptor target, bool admissionOnly)
        : ExpressionSchema(table)
    {
        public string? FirstMissingField { get; private set; }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            if (name.Contains('.', StringComparison.Ordinal) || Find(name) is not { } col)
            {
                if (!name.Contains('.', StringComparison.Ordinal) && FirstMissingField is null)
                {
                    FirstMissingField = name;
                }
                failure = admissionOnly
                    ? ExpressionFailure.Ace(ExpressionPhase.Bind, 3859, $"Column '{name}' cannot be referenced in a calculated column.")
                    : ExpressionFailure.Ace(ExpressionPhase.Bind, 3883, "This calculated column contains an invalid expression.");
                return null;
            }
            bool isTarget = col.Ordinal == target.Ordinal || string.Equals(col.Name, target.Name, StringComparison.OrdinalIgnoreCase);
            if (isTarget)
            {
                failure = admissionOnly
                    ? ExpressionFailure.Ace(ExpressionPhase.Bind, 3859, $"Calculated column '{col.Name}' cannot be referenced in a calculated column.")
                    : ExpressionFailure.Ace(ExpressionPhase.Bind, 3883, "This calculated column contains an invalid expression.");
                return null;
            }
            bool isCalculated = col.CalculatedResultType is not null
                || (col.ExtendedFlags & 0xC0) != 0;
            if (admissionOnly && isCalculated && col.Ordinal > target.Ordinal)
            {
                failure = ExpressionFailure.Open(
                    ExpressionPhase.Bind,
                    "NotModelled.ForwardCalculatedColumnReference",
                    $"forward reference from calculated column '{target.Name}' to later calculated column '{col.Name}' is not recorded");
                return null;
            }
            failure = null;
            return new ColumnBinding(0, col);
        }
    }

    private sealed class CalculatedExpression : ICalculatedExpression
    {
        private readonly ExpressionEvaluator _bound;
        private readonly CandidateSource _row = new();
        private readonly int[] _referencedColumnOrdinals;

        public CalculatedExpression(ExpressionProgram program)
        {
            _bound = program.CreateEvaluator();
            IReadOnlyList<ColumnBinding> fields = program.Fields;
            if (fields.Count == 0)
            {
                _referencedColumnOrdinals = [];
            }
            else
            {
                var ordinals = new List<int>(fields.Count);
                for (int i = 0; i < fields.Count; i++)
                {
                    int ord = fields[i].Column.Ordinal;
                    if (!ordinals.Contains(ord))
                    {
                        ordinals.Add(ord);
                    }
                }
                _referencedColumnOrdinals = [.. ordinals];
            }
        }

        public IReadOnlyList<int> ReferencedColumnOrdinals => _referencedColumnOrdinals;

        public bool TryEvaluate(IRecordCursor candidate, out NativeVariant value, out int? aceErrorNumber, out string? notModelled)
        {
            _row.Cursor = candidate;
            if (!_bound.Evaluate(_row))
            {
                value = default;
                if (_bound.LastFailure is { IsNotModelled: true } open)
                {
                    aceErrorNumber = null;
                    notModelled = open.ToString();
                }
                else if (_bound.LastFailure is { Number: { } number })
                {
                    aceErrorNumber = number;
                    notModelled = $"NotModelled.CalculatedEvaluationError: {_bound.LastFailure.Message} (ACE {number})";
                }
                else
                {
                    aceErrorNumber = null;
                    notModelled = "NotModelled.CalculatedEvaluationError: calculated expression evaluation failed";
                }
                return false;
            }
            value = _bound.Value;
            aceErrorNumber = null;
            notModelled = null;
            return true;
        }

        public void Dispose() => _bound.Dispose();
    }

    private static bool IsTimerZeroFieldComparison(SyntaxNode? node)
    {
        if (node is not { Kind: SyntaxKind.Binary, Operation: >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual })
        {
            return false;
        }
        return (IsZeroArgTimerCall(node.Left) && IsNumericLiteralExpr(node.Right))
            || (IsZeroArgTimerCall(node.Right) && IsNumericLiteralExpr(node.Left))
            || (IsZeroArgDateOrNowCall(node.Left) && IsDateLiteralExpr(node.Right))
            || (IsZeroArgDateOrNowCall(node.Right) && IsDateLiteralExpr(node.Left));
    }

    private static bool IsZeroArgTimerCall(SyntaxNode? node) =>
        node is { Kind: SyntaxKind.Call, Bracketed: false, Items.Count: 0 }
        && string.Equals(node.Text, "Timer", StringComparison.OrdinalIgnoreCase);

    private static bool IsZeroArgDateOrNowCall(SyntaxNode? node) =>
        node is { Kind: SyntaxKind.Call, Bracketed: false, Items.Count: 0 }
        && (string.Equals(node.Text, "Date", StringComparison.OrdinalIgnoreCase)
            || string.Equals(node.Text, "Now", StringComparison.OrdinalIgnoreCase));

    private static bool IsDateLiteralExpr(SyntaxNode? node) =>
        node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Date };

    private static bool IsNumericLiteralExpr(SyntaxNode? node) => node switch
    {
        { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } => true,
        { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate } => IsNumericLiteralExpr(node.Left),
        _ => false,
    };

    /// <summary>
    /// Validates ACE 16's recorded numeric bounds for host-clock <c>DefaultValue</c> expressions on <c>Byte</c>
    /// (<c>0..255</c> admitted, outside overflows ACE 6) and <c>YesNo</c> (<c>0..255</c> admitted, outside signed
    /// <c>Int16</c> <c>-32768..32767</c> overflows ACE 6, unprobed <c>[-32768, -1]</c> and <c>(255, 32767]</c> refused
    /// as <c>NotModelled.YesNoClockDefaultRange</c>) per
    /// <c>evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb</c> (<c>c68b9d07f5.a1</c> calls 66..77, 102..125,
    /// 138..149, 174..185, 198..209, 234..245, 294..305).
    /// </summary>
    public static bool CheckClockDefaultRange(ColumnDescriptor column, in NativeVariant evaluated, out int aceError, out string? message)
    {
        aceError = 0;
        message = null;
        if (evaluated.Vt == (ushort)VarType.Null || column.TypeCode is not (NativeTypes.Byte or NativeTypes.Boolean))
        {
            return true;
        }
        double? numeric = (VarType)evaluated.Vt switch
        {
            VarType.R4 => BitConverter.UInt32BitsToSingle((uint)evaluated.Int64),
            VarType.R8 or VarType.Date => evaluated.Double,
            VarType.UI1 => (byte)evaluated.Int64,
            VarType.I2 or VarType.Bool => (short)evaluated.Int64,
            VarType.I4 => (int)evaluated.Int64,
            VarType.I8 => evaluated.Int64,
            VarType.Currency => evaluated.Int64 / 10000.0,
            VarType.Decimal when OwnedVariant.TryReadDecimal(evaluated, out DecimalValue dv, out _) => (double)dv.ToDecimal(),
            _ => null,
        };
        if (numeric is not { } value)
        {
            return true;
        }
        double rounded = Math.Round(value, MidpointRounding.ToEven);
        if (column.TypeCode == NativeTypes.Byte)
        {
            if (double.IsNaN(rounded) || rounded < byte.MinValue || rounded > byte.MaxValue)
            {
                aceError = AceError.Overflow;
                message = "Overflow";
                return false;
            }
            return true;
        }
        if (double.IsNaN(rounded) || rounded < short.MinValue || rounded > short.MaxValue)
        {
            aceError = AceError.Overflow;
            message = "Overflow";
            return false;
        }
        if (rounded < 0 || rounded > byte.MaxValue)
        {
            // c68b9d07f5.a1 proves YesNo clock defaults in [0, 86.4] succeed and >= 40000 overflow 6;
            // the intermediate bands [-32768, -1] and (255, 32767] have no deciding record.
            aceError = 0;
            message = $"NotModelled.YesNoClockDefaultRange: YesNo clock default value {rounded} is in an unprobed range";
            return false;
        }
        return true;
    }

    private sealed class Default(ExpressionEvaluator bound, ColumnDescriptor column, uint lcid, bool isHostClock) : IFieldDefault
    {
        private OwnedVariant? _formattedBstr;

        public unsafe bool Sample(out NativeVariant value, out string? failure)
        {
            if (!bound.Evaluate(EmptyRow.Instance))
            {
                value = default;
                failure = bound.LastFailure?.ToString();
                return false;
            }
            NativeVariant evaluated = bound.Value;
            if (isHostClock && !CheckClockDefaultRange(column, evaluated, out int rangeErr, out string? rangeMsg))
            {
                value = default;
                failure = rangeErr != 0
                    ? ExpressionFailure.Ace(ExpressionPhase.Evaluate, rangeErr, rangeMsg!).ToString()
                    : rangeMsg;
                return false;
            }
            // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 18..53, 391..398, 441..448, 481..488, 531..538):
            // host-clock defaults (=Timer(), =Date(), =Now(), =Time()) on DECIMAL(p, s) round to the column's scale.
            if (isHostClock
                && column.TypeCode == NativeTypes.Numeric
                && column.NumericPrecision is > 0 and <= 28
                && column.NumericScale <= column.NumericPrecision
                && evaluated.Vt != (ushort)VarType.Null)
            {
                NativeVariant src = evaluated;
                if (OwnedVariant.TryChangeScalar(&src, VarType.Decimal, lcid, out NativeVariant decVar, out _)
                    && OwnedVariant.TryReadDecimal(decVar, out DecimalValue dv, out _))
                {
                    decimal rounded = Math.Round(dv.ToDecimal(), column.NumericScale, MidpointRounding.ToEven);
                    value = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(rounded));
                    failure = null;
                    return true;
                }
            }
            // Format non-string defaults (Date(), Now(), Time(), Timer(), Rnd(), booleans) using the session LCID into BSTR
            // when the column is Text or Memo (r-q65/percent-position-small-and-outer-rollback-accdb MDef).
            if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo
                && evaluated.Vt is not ((ushort)VarType.Null or (ushort)VarType.Bstr))
            {
                if (evaluated.Vt == (ushort)VarType.Bool)
                {
                    OwnedVariant boolText = OwnedVariant.FromText((short)evaluated.Int64 != 0 ? "-1" : "0");
                    _formattedBstr?.Dispose();
                    _formattedBstr = boolText;
                    value = *_formattedBstr.Pointer;
                    failure = null;
                    return true;
                }
                NativeVariant src = evaluated;
                OwnedVariant? owned = OwnedVariant.ChangeType(&src, VarType.Bstr, lcid, 0, out int hr);
                if (owned is null || hr != 0)
                {
                    owned?.Dispose();
                    value = default;
                    failure = $"Failed to format default value (vt 0x{evaluated.Vt:X}, hr 0x{hr:X8})";
                    return false;
                }
                _formattedBstr?.Dispose();
                _formattedBstr = owned;
                value = *_formattedBstr.Pointer;
                failure = null;
                return true;
            }
            // evidence/r-q129-expr-funcs/func-availability-contexts-accdb and func-availability-contexts-mdb (clk_bin_timer, clk_ole_now, tval_row2):
            // host-clock defaults on Binary / Ole store the raw little-endian IEEE 754 bytes of Timer() (VT_R4, 4 bytes)
            // or Date()/Now()/Time() (VT_DATE, 8 bytes) as VT_ARRAY|VT_UI1.
            if (isHostClock
                && column.TypeCode is NativeTypes.Binary or NativeTypes.Ole
                && evaluated.Vt is (ushort)VarType.R4 or (ushort)VarType.Date or (ushort)VarType.R8)
            {
                Span<byte> raw = stackalloc byte[8];
                int rawLen;
                if (evaluated.Vt == (ushort)VarType.R4)
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw, (uint)evaluated.Int64);
                    rawLen = 4;
                }
                else
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(raw, evaluated.Int64);
                    rawLen = 8;
                }
                nint psa = SafeArrays.Create(VarType.UI1, (0, rawLen));
                raw[..rawLen].CopyTo(new Span<byte>((void*)SafeArrays.ElementPointer(psa, 0), rawLen));
                OwnedVariant ownedBytes = OwnedVariant.TakeArray(psa, VarType.UI1);
                _formattedBstr?.Dispose();
                _formattedBstr = ownedBytes;
                value = *_formattedBstr.Pointer;
                failure = null;
                return true;
            }
            // r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 pgd1 p45):
            // Leave Numeric DefaultValue ("12.34") un-truncated so EditFrame.AddNew() detects DecimalScaleTruncation
            // and writes 17 zero bytes (NativeDecimal(false, 0, 0)) on Decimal(38, 0), matching pgd1 page 45.
            value = evaluated;
            failure = null;
            return true;
        }

        public void Dispose()
        {
            _formattedBstr?.Dispose();
            _formattedBstr = null;
            bound.Dispose();
        }
    }

    private sealed class Rule(ExpressionEvaluator bound, bool bareTextLiteral = false, bool zeroFieldFieldRule = false, bool isTimerZeroFieldRule = false) : IMutationRule
    {
        private readonly CandidateSource _row = new();

        public RuleResult Evaluate(IRecordCursor candidate)
        {
            _row.Cursor = candidate;
            if (!bound.Evaluate(_row))
            {
                if (bareTextLiteral && bound.LastFailure is { IsNotModelled: false, Number: 3464 })
                {
                    // r-expr-1/mut-validation-rules (9d6f3c59df.a1 #85/#105/#125) and r-fix-expr-sql/validation-rule-literals
                    // (e7c3545cec.a1 #432..#754): bare string literals ("''", "'1'", "'q'") on a LONG column expand to
                    // [V] = ('...') which raises 3464 (Data type mismatch) for non-Null numeric values; ACE rejects the row
                    // with 3316/3317 rather than 3802 (while Null evaluates to Null and admits).
                    return new RuleResult(RuleVerdict.Reject);
                }
                return bound.LastFailure is { IsNotModelled: true } open ? new RuleResult(RuleVerdict.NotModelled, open.ToString())
                    : bound.LastFailure is { Number: 3167 } deleted ? new RuleResult(RuleVerdict.NotModelled, $"NotModelled.RuleDeletedRecord: {deleted.Message}")
                    : new RuleResult(RuleVerdict.Failed);
            }
            NativeVariant v = bound.Value;
            if (zeroFieldFieldRule && !isTimerZeroFieldRule)
            {
                // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 140..152 TIifVr):
                // a 0-field field ValidationRule evaluating to VT_NULL (e.g. "IIf(False, 1)") admits the row.
                if (v.Vt == (ushort)VarType.Null)
                {
                    return new RuleResult(RuleVerdict.Admit);
                }
                // qualified.md R-EXPR-1 EXPR-MUTATION Open: a complete 0-field field rule that succeeds evaluation to a non-Null value
                // ("1 < 2", "Len('a') = 1") has no deciding record for whether it reads as a predicate or an equality against the field.
                return new RuleResult(RuleVerdict.NotModelled, "NotModelled.FieldRuleForm: a complete field rule that names no field and succeeds evaluation is not recorded");
            }
            // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 318..343, 571..583):
            // 0-field Timer() field ValidationRules ("Timer() >= 0" admits, "Timer() < 0" rejects with 3316).
            return (VarType)v.Vt switch
            {
                VarType.Null => new RuleResult(RuleVerdict.Admit),
                VarType.Bool or VarType.I2 when (short)v.Int64 == -1 => new RuleResult(RuleVerdict.Admit),
                VarType.Bool or VarType.I2 when (short)v.Int64 == 0 => new RuleResult(RuleVerdict.Reject),
                _ => new RuleResult(RuleVerdict.NotModelled, $"a rule result {(VarType)v.Vt} that is not a truth value"),
            };
        }

        public void Dispose() => bound.Dispose();
    }

    private sealed class CandidateSource : IExpressionRow
    {
        public IRecordCursor? Cursor { get; set; }

        public IRecordCursor? Source(int source) => Cursor;

        public NativeVariant Slot(int slot) => default;
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();

        public IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => default;
    }
}
