using CalcDb.Com.Com;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Dao;

/// <summary>
/// Validates the expression text of a DAO <c>Field.ValidationRule</c> put before any catalog write
/// (W-08, tasks 9dvt and nk97; qualified.md <c>r-q37</c>, <c>evidence/r-q37-valrule-put/errors-valrule-put-accdb</c>,
/// <c>evidence/r-q37-valrule-put/errors-only-nochange-accdb</c>,
/// <c>evidence/r-q42-field-rule-and/put-refusals-accdb</c>, <c>evidence/r-q42-field-rule-and/put-refusals-mdb</c>,
/// <c>evidence/r-q42-field-rule-and/edge-forms-accdb</c>, <c>evidence/r-q42-field-rule-and/edge-forms-mdb</c>):
/// <list type="bullet">
/// <item>Empty text (<c>""</c>) clears the rule.</item>
/// <item>Source expansion is delegated to <see cref="ExpressionRuleBinder.ExpandFieldRule"/> so put validation and
/// enforcement share one expansion; unrecorded multi-clause or parenthesized implied-operand forms refuse by name.</item>
/// <item>Multi-column rules (such as <c>[V] &lt; [W]</c>, <c>&lt;&gt; 'a' And [V] &gt; 0</c>, and <c>&gt; Sum([V])</c>
/// on column <c>W</c>) fail DAO 3783 (<c>0x800A0EC7</c>, no help file, <c>HelpContext = -1</c>, no <c>IErrorInfo</c>);
/// a rule naming a single other column is refused by name.</item>
/// <item>Missing-operator syntax errors (such as <c>&gt;</c>, <c>[B] &gt;</c>, <c>&gt; &lt; 5</c>) fail DAO 3320
/// (<c>0x800A0CF8</c>, <c>jeterr40.chm</c>, <c>5003320</c>, no <c>IErrorInfo</c>); an unclosed leading parenthesis on
/// an implied-operand rule (<c>(&lt;&gt; 'a'</c>, <c>put-refusals-accdb</c> / <c>put-refusals-mdb</c> row 58) fails
/// DAO 3320 with <c>"Missing ), ], or Item in table-level validation expression."</c>; explicit-column unclosed-paren
/// forms (such as <c>[V] &gt; (10</c>) and other unrecorded parse failures are refused by name.</item>
/// <item>Subquery expressions (<c>In (SELECT W FROM T)</c>, <c>put-refusals-accdb</c> / <c>put-refusals-mdb</c> row 72)
/// fail DAO 3420 (<c>0x800A0D5C</c>, <c>jeterr40.chm</c>, <c>5003420</c>, no <c>IErrorInfo</c>) while leaving the
/// <c>Field</c> live.</item>
/// <item>Standalone-unknown functions (such as <c>CVErr(5)</c>, <c>r-expr-1/mut-validation-rules</c> call 236) fail DAO
/// 3388 (<c>0x800A0D3C</c>, <c>jeterr40.chm</c>, <c>5003388</c>, no <c>IErrorInfo</c>).</item>
/// <item>Constant expressions that bind cleanly (such as <c>1/0</c>, <c>r-expr-1/mut-validation-rules</c> call 211) are
/// admitted; unmodelled syntax, un-inventoried functions, and other unrecorded bind errors are refused by name.</item>
/// </list>
/// </summary>
internal static class FieldValidationRuleValidator
{
    public const string MultipleColumnsDescription =
        "Invalid SQL syntax - cannot use multiple columns in a column-level CHECK constraint.";

    public const string SyntaxErrorDescription =
        "Syntax error (missing operator) in table-level validation expression.";

    public const string MissingParenthesisDescription =
        "Missing ), ], or Item in table-level validation expression.";

    private static ExpressionProgram? CompileCached(
        ExpressionProgramCache? cache,
        string source,
        string scopeKey,
        ExpressionContext context,
        Func<ExpressionProgram?> compile)
    {
        if (cache is null)
        {
            return compile();
        }
        var key = new ExpressionProgramCacheKey(
            source,
            cache.CurrentSchemaGeneration,
            scopeKey,
            ExpressionProgramCache.BuildCollationKey(context),
            context.Use,
            HasHostContext: false);
        return cache.GetOrAdd(key, compile);
    }

    public static Failure? Validate(string tableName, TableDefinition table, ColumnDescriptor column, string text, ExpressionContext context, ExpressionProgramCache? cache = null)
    {
        if (text.Length == 0)
        {
            return null;
        }
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return Failure.NotImplemented("Field.ValidationRule put of whitespace-only text (not recorded in r-q37-valrule-put)");
        }

        string source = ExpressionRuleBinder.ExpandFieldRule(trimmed, column.Name, out FieldRuleForm form);
        if (form == FieldRuleForm.UnrecordedMultiClause)
        {
            return Failure.NotImplemented(
                "Field.ValidationRule put of an unrecorded multi-clause or parenthesized implied-operand form (only single implied clauses and top-level And-joined '<>' clauses are recorded in r-q37-valrule-put)");
        }

        // Only the implied-operand `(<> ...` leading-paren shape is recorded for MissingParenthesis 3320
        // (evidence/r-q42-field-rule-and/put-refusals-accdb row 58, evidence/r-q42-field-rule-and/put-refusals-mdb row 58);
        // explicit-column forms such as `[V] > (10` and other leading-paren shapes stay refused by name.
        bool isRecordedUnclosedImpliedParen = trimmed.StartsWith('(')
            && trimmed[1..].TrimStart().StartsWith("<>", StringComparison.Ordinal)
            && !string.Equals(source, trimmed, StringComparison.Ordinal);

        using ExpressionSyntax syntax = ExpressionSyntax.Parse(source);
        if (syntax.Root is null)
        {
            if (syntax.Failure is { IsNotModelled: true } open)
            {
                // evidence/r-q42-field-rule-and/put-refusals-accdb row 72, put-refusals-mdb row 72:
                // `In (SELECT W FROM T)` fails DAO 3420 from DAO.Field without an IErrorInfo while leaving Field live.
                if (open.NotModelled == "NotModelled.Subquery"
                    && (trimmed.StartsWith("In ", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("In(", StringComparison.OrdinalIgnoreCase))
                    && open.Message.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    return Failure.Dao(3420, "DAO.Field", DaoErrors.ObjectInvalid);
                }
                return Failure.NotModelled(open.NotModelled ?? "NotModelled.ValidationRuleSyntax", open.Message);
            }
            if (syntax.Failure is { Message: ExpressionMessages.MissingOperator })
            {
                return Failure.Dao(3320, "DAO.Field", SyntaxErrorDescription);
            }
            if (syntax.Failure is { Message: ExpressionMessages.MissingParenthesis } && isRecordedUnclosedImpliedParen)
            {
                return Failure.Dao(3320, "DAO.Field", MissingParenthesisDescription);
            }
            return Failure.NotImplemented($"Field.ValidationRule put with unrecorded syntax error ({syntax.Failure?.Message}; qualified.md r-q37 Open)");
        }

        ExpressionFailure? bindFailure = null;
        ExpressionProgram? bound = CompileCached(
            cache,
            source,
            $"table:{table.FirstPage}:{tableName}",
            context,
            () => ExpressionProgram.Compile(source, new ExpressionSchema(table), context, out bindFailure));
        if (bound is null)
        {
            if (bindFailure is { IsNotModelled: true })
            {
                // evidence/r-q42-field-rule-and/put-refusals-accdb row 73, put-refusals-mdb row 73:
                // `> Sum([V])` on column W fails DAO 3783 (multiple columns in a column-level CHECK constraint)
                // before checking aggregate functions. Other uninventoried functions stay NotModelled.Function.
                if (bindFailure.NotModelled == "NotModelled.Function"
                    && ContainsCall(syntax.Root, "Sum")
                    && HasMultipleTableColumns(syntax.Root, tableName, table, context))
                {
                    return MultipleColumnsFailure();
                }
                return Failure.NotModelled(bindFailure.NotModelled ?? "NotModelled.ValidationRuleBind", bindFailure.Message);
            }
            if (bindFailure is { Phase: ExpressionPhase.Parse })
            {
                return bindFailure.Message switch
                {
                    ExpressionMessages.MissingOperator => Failure.Dao(3320, "DAO.Field", SyntaxErrorDescription),
                    ExpressionMessages.MissingParenthesis when isRecordedUnclosedImpliedParen => Failure.Dao(3320, "DAO.Field", MissingParenthesisDescription),
                    _ => Failure.NotImplemented($"Field.ValidationRule put with unrecorded syntax error ({bindFailure.Message}; qualified.md r-q37 Open)"),
                };
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3388 })
            {
                // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb
                // (vr_colhist, vr_coalesce, vr_upper, vr_dfirst, vr_nz, vr_unknown, vr_brk_abs) &
                // r-expr-1/mut-validation-rules call 236 (CVErr): unknown/domain/bracketed functions fail DAO 3388.
                string unknownFn = bindFailure.Subject ?? FindFirstUnknownFunction(syntax.Root) ?? "";
                return Failure.Dao(
                    3388,
                    "DAO.Field",
                    unknownFn.Length > 0
                        ? $"Unknown function '{unknownFn}' in validation expression or default value on '{tableName}.{column.Name}'."
                        : bindFailure.Message);
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3313 })
            {
                // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (vr_genguid):
                // GenGUID() in Field.ValidationRule fails DAO 3313 ("Cannot place this validation expression on this field.").
                return Failure.Dao(3313, "DAO.Field", bindFailure.Message);
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3072, Message: ExpressionMessages.FunctionNotAvailable })
            {
                return Failure.Dao(3072, "DAO.Field", bindFailure.Message);
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3072, Message: ExpressionMessages.UnknownFunction }
                && FindFirstUnknownFunction(syntax.Root) is { } unknownFunction)
            {
                return Failure.Dao(
                    3388,
                    "DAO.Field",
                    $"Unknown function '{unknownFunction}' in validation expression or default value on '{tableName}.{column.Name}'.");
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3320 })
            {
                // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1
                // calls 193 ACCDB & 737 MDB): `CDec([X]) > 0` fails DAO 3320 (0x800A0CF8, DAO.Field).
                return Failure.Dao(3320, "DAO.Field", bindFailure.Message);
            }
            return Failure.NotImplemented($"Field.ValidationRule put that fails binding ({bindFailure?.Number}: {bindFailure?.Message}; not recorded in r-q37-valrule-put)");
        }

        HashSet<int>? distinctOrdinals = null;
        string? otherColumnName = null;
        foreach (ColumnBinding field in bound.Fields)
        {
            distinctOrdinals ??= [];
            distinctOrdinals.Add(field.Column.Ordinal);
            if (field.Column.Ordinal != column.Ordinal && otherColumnName is null)
            {
                otherColumnName = field.Column.Name;
            }
        }
        if (distinctOrdinals is { Count: > 1 })
        {
            return MultipleColumnsFailure();
        }
        if (otherColumnName is not null)
        {
            return Failure.NotImplemented($"Field.ValidationRule put referencing only another column '{otherColumnName}' (not recorded in r-q37-valrule-put)");
        }

        return null;
    }

    /// <summary>
    /// Validates the expression text of a DAO <c>Field.DefaultValue</c> put before any catalog write
    /// (<c>evidence/r-cat-1/field-rules</c> calls 26–35, <c>evidence/r-cat-1b/field-defaultvalue-inputs-text</c>,
    /// <c>evidence/r-q56-dao-ddl-props/field-default-required-put-accdb</c>).
    /// </summary>
    public static Failure? ValidateDefaultValue(
        string tableName,
        ColumnDescriptor column,
        string text,
        ExpressionContext context,
        bool isAccdb = true,
        ExpressionProgramCache? cache = null,
        TableDefinition? table = null)
    {
        if (text.Length == 0)
        {
            return null;
        }
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            // evidence/r-cat-1b/field-defaultvalue-inputs-text call 41 (" "): 3320 from DAO.Field, no IErrorInfo.
            return Failure.Dao(3320, "DAO.Field", SyntaxErrorDescription);
        }

        bool hasLeadingEquals = trimmed[0] == '=';
        string source = hasLeadingEquals ? trimmed[1..].TrimStart() : trimmed;
        if (source.Length == 0)
        {
            return Failure.Dao(3320, "DAO.Field", SyntaxErrorDescription);
        }

        using ExpressionSyntax syntax = ExpressionSyntax.Parse(source);
        if (syntax.Root is null)
        {
            if (syntax.Failure is { IsNotModelled: true } open)
            {
                return Failure.NotModelled(open.NotModelled ?? "NotModelled.DefaultValueSyntax", open.Message);
            }
            if (syntax.Failure is { Message: ExpressionMessages.MissingOperator })
            {
                return Failure.Dao(3320, "DAO.Field", SyntaxErrorDescription);
            }
            return Failure.NotImplemented($"Field.DefaultValue put with unrecorded syntax error ({syntax.Failure?.Message}; qualified.md r-cat-1/r-cat-1b)");
        }

        bool isBareClockName = syntax.Root is { Kind: SyntaxKind.Name, Bracketed: false, Text: { } bareClockText }
            && (string.Equals(bareClockText, "Date", StringComparison.OrdinalIgnoreCase)
                || string.Equals(bareClockText, "Now", StringComparison.OrdinalIgnoreCase)
                || string.Equals(bareClockText, "Time", StringComparison.OrdinalIgnoreCase)
                || string.Equals(bareClockText, "Timer", StringComparison.OrdinalIgnoreCase));
        if (isBareClockName && hasLeadingEquals)
        {
            string bareEqName = syntax.Root.Text!;
            return column.TypeCode == NativeTypes.ExtendedDateTime
                ? Failure.NotModelled(
                    "NotModelled.ExtendedDateTimeClockDefault",
                    $"leading-'=' paren-less host-clock name '{bareEqName}' in DefaultValue on DATETIME2 column '{tableName}.{column.Name}'")
                : Failure.NotModelled(
                    "NotModelled.DefaultHostFunction",
                    $"leading-'=' paren-less host-clock name '{bareEqName}' in DefaultValue on column '{tableName}.{column.Name}'");
        }

        bool isBareNow = !hasLeadingEquals
            && syntax.Root is { Kind: SyntaxKind.Name, Bracketed: false, Text: { } bareNowText }
            && string.Equals(bareNowText, "Now", StringComparison.OrdinalIgnoreCase);
        bool isBareDateOrTime = !hasLeadingEquals
            && syntax.Root is { Kind: SyntaxKind.Name, Bracketed: false, Text: { } bareDtText }
            && (string.Equals(bareDtText, "Date", StringComparison.OrdinalIgnoreCase)
                || string.Equals(bareDtText, "Time", StringComparison.OrdinalIgnoreCase));

        // Unrecorded bare Now on non-DateTime columns stays refused by name before bare-Text handling
        // so ValidateDefaultValue and ExpressionRuleBinder never diverge on bare "Now" on Text.
        if (isBareNow && column.TypeCode != NativeTypes.DateTime)
        {
            return column.TypeCode == NativeTypes.ExtendedDateTime
                ? Failure.NotModelled(
                    "NotModelled.ExtendedDateTimeClockDefault",
                    $"paren-less host-clock function Now in DefaultValue on DATETIME2 column '{tableName}.{column.Name}'")
                : Failure.NotModelled(
                    "NotModelled.DefaultHostFunction",
                    $"paren-less host-clock function Now in DefaultValue on column '{tableName}.{column.Name}' (native type 0x{column.TypeCode:X2})");
        }

        // Unquoted bare names on a Text column (e.g. "abc", 255x'd', bare "Time") are stored as text defaults in ACE
        // (evidence/r-cat-1b/field-defaultvalue-inputs-text calls 11, 61; r-q56-dao-ddl-props/field-default-required-put-accdb;
        // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb clk_txt_bare_t).
        if (column.TypeCode == NativeTypes.Text && syntax.Root.Kind == SyntaxKind.Name)
        {
            return null;
        }

        // Date(), Now(), Time(), and Timer() (plus bare Now on DateTime) evaluate at DefaultValue runtime on recorded types:
        // evidence/r-cat-1b/field-defaultvalue-inputs-text #46;
        // evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb c7b9842800.a1 calls 251..255;
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb b4ce3ced09.a1 calls 184..195, 225..231;
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb bf094a5daa.a1 calls 153..277;
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb c68b9d07f5.a1 calls 28..313;
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb 1e75b79cd3.a1 calls 336 ACCDB, 880 MDB;
        // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (clk_bin_date, clk_bin_timer,
        // clk_ole_now, clk_guid_date, clk_dt_bare_d, clk_dt_bare_n, clk_txt_bare_t, after_dt2_now_def, after_dt2_bare_date_def):
        // Binary admits exact Date()/Timer(), Ole (LongBinary) admits exact Now(), ACCDB ExtendedDateTime (DateTime2) admits exact Now(),
        // Guid + exact Date() and non-text bare Date/Time fall through to ExpressionRuleBinder.BindDefault for ACE 13 (Type mismatch).
        string? hostClockFn = isBareNow ? "Now" : FindHostClockFunction(syntax.Root);
        if (hostClockFn is not null && !isBareDateOrTime)
        {
            bool hasTimer = ContainsCall(syntax.Root, "Timer");

            if (column.TypeCode == NativeTypes.Guid)
            {
                // r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (clk_guid_date):
                // only exact Date() on GUID is recorded to fail ACE 13 ("Type mismatch"); other host-clock calls stay NotModelled.Function.
                if (!IsExactZeroArgCall(syntax.Root, "Date"))
                {
                    return Failure.NotModelled(
                        "NotModelled.Function",
                        $"host-clock function {hostClockFn}() in DefaultValue on {(isAccdb ? "ACCDB" : "MDB")} GUID column '{tableName}.{column.Name}'");
                }
            }
            else if (column.TypeCode == NativeTypes.ExtendedDateTime)
            {
                // r-q129-expr-funcs/func-availability-contexts-accdb (after_dt2_now_def): ACCDB DATETIME2 admits exact Now();
                // Date(), Time(), Timer(), and compound clock expressions on DATETIME2 stay refused by name.
                if (!(isAccdb && IsExactZeroArgCall(syntax.Root, "Now")))
                {
                    string refusedDt2Fn = hasTimer ? "Timer"
                        : ContainsCall(syntax.Root, "Date") ? "Date"
                        : ContainsCall(syntax.Root, "Time") ? "Time"
                        : hostClockFn;
                    return Failure.NotModelled(
                        "NotModelled.ExtendedDateTimeClockDefault",
                        $"host-clock function {refusedDt2Fn}() in DefaultValue on DATETIME2 column '{tableName}.{column.Name}'");
                }
            }
            else if (column.TypeCode == NativeTypes.Binary)
            {
                // r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (clk_bin_date, clk_bin_timer):
                // Binary admits exact Date() and exact Timer() on both ACCDB and MDB; Now()/Time() and compound clock expressions stay refused by name.
                if (!IsExactZeroArgCall(syntax.Root, "Date") && !IsExactZeroArgCall(syntax.Root, "Timer"))
                {
                    string refusedBinFn = ContainsCall(syntax.Root, "Now") ? "Now"
                        : ContainsCall(syntax.Root, "Time") ? "Time"
                        : hostClockFn;
                    return Failure.NotModelled(
                        "NotModelled.Function",
                        $"host-clock function {refusedBinFn}() in DefaultValue on {(isAccdb ? "ACCDB" : "MDB")} column '{tableName}.{column.Name}' (native type 0x{column.TypeCode:X2}, p={column.NumericPrecision}, s={column.NumericScale})");
                }
            }
            else if (column.TypeCode == NativeTypes.Ole)
            {
                // r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (clk_ole_now):
                // LongBinary (Ole) admits exact Now() on both ACCDB and MDB; Date()/Time()/Timer() and compound clock expressions stay refused by name.
                if (!IsExactZeroArgCall(syntax.Root, "Now"))
                {
                    string refusedOleFn = hasTimer ? "Timer"
                        : ContainsCall(syntax.Root, "Date") ? "Date"
                        : ContainsCall(syntax.Root, "Time") ? "Time"
                        : hostClockFn;
                    return Failure.NotModelled(
                        "NotModelled.Function",
                        $"host-clock function {refusedOleFn}() in DefaultValue on {(isAccdb ? "ACCDB" : "MDB")} column '{tableName}.{column.Name}' (native type 0x{column.TypeCode:X2}, p={column.NumericPrecision}, s={column.NumericScale})");
                }
            }
            else
            {
                bool isNewlyRecordedAccdbType = column.TypeCode is NativeTypes.Byte or NativeTypes.Boolean or NativeTypes.Single
                    or NativeTypes.Numeric or NativeTypes.BigInt;
                bool isRecordedBaseType = column.TypeCode is NativeTypes.DateTime or NativeTypes.Text or NativeTypes.Memo
                    or NativeTypes.Long or NativeTypes.Integer or NativeTypes.Double or NativeTypes.Currency;
                bool isRecordedDecimalShape = column.TypeCode == NativeTypes.Numeric
                    && column.NumericPrecision == 18
                    && column.NumericScale == 4;
                bool admitted = isAccdb
                    ? (isRecordedBaseType || (isNewlyRecordedAccdbType && (column.TypeCode != NativeTypes.Numeric || isRecordedDecimalShape)))
                    : (hasTimer ? column.TypeCode == NativeTypes.Double : isRecordedBaseType);
                if (!admitted)
                {
                    string refusedFn = !isAccdb && hasTimer && column.TypeCode != NativeTypes.Double ? "Timer" : hostClockFn;
                    return Failure.NotModelled(
                        "NotModelled.Function",
                        $"host-clock function {refusedFn}() in DefaultValue on {(isAccdb ? "ACCDB" : "MDB")} column '{tableName}.{column.Name}' (native type 0x{column.TypeCode:X2}, p={column.NumericPrecision}, s={column.NumericScale})");
                }
            }
        }

        // Evaluate using an isolated ExpressionContext copy so Rnd() default validation never mutates session RNG state.
        var evalContext = new ExpressionContext(
            context.Lcid,
            context.Compare,
            context.DatabaseOrder,
            context.Use,
            context.TextOrder,
            context.Ansi92Like);

        TableDefinition effectiveTable = table ?? new TableDefinition
        {
            FirstPage = 0,
            Segments = [],
            TableType = 0x4E,
            RowCount = 0,
            AutoNumber = 0,
            ComplexAutoNumber = 0,
            MaxColumns = 1,
            ColumnCount = 1,
            VariableColumns = 0,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = [column],
        };

        var ruleBinder = new ExpressionRuleBinder(evalContext);
        using IFieldDefault? boundDefault = ruleBinder.BindDefault(effectiveTable, column, source, out string? notAdmitted, out ExpressionFailure? bindFailure, cache);
        if (boundDefault is null)
        {
            if (bindFailure is { IsNotModelled: true })
            {
                return Failure.NotModelled(bindFailure.NotModelled ?? "NotModelled.DefaultValueBind", bindFailure.Message);
            }
            if (bindFailure is { Phase: ExpressionPhase.Parse })
            {
                return bindFailure.Message == ExpressionMessages.MissingOperator
                    ? Failure.Dao(3320, "DAO.Field", SyntaxErrorDescription)
                    : Failure.NotImplemented($"Field.DefaultValue put with unrecorded syntax error ({bindFailure.Message}; qualified.md r-cat-1/r-cat-1b)");
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3388 })
            {
                // evidence/r-cat-1/field-rules calls 31-35 & evidence/r-q129-expr-funcs/func-availability-contexts-accdb,
                // func-availability-contexts-mdb (dv_colhist, dv_coalesce, dv_upper, dv_dfirst, dv_nz, dv_unknown, dv_brk_abs):
                // 3388 from DAO.Field, no IErrorInfo.
                string unknownFn = bindFailure.Subject ?? FindFirstUnknownFunction(syntax.Root) ?? "";
                return Failure.Dao(
                    3388,
                    "DAO.Field",
                    unknownFn.Length > 0
                        ? $"Unknown function '{unknownFn}' in validation expression or default value on '{tableName}.{column.Name}'."
                        : bindFailure.Message);
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3072, Message: ExpressionMessages.FunctionNotAvailable })
            {
                // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (dv_input):
                // Input(1, 1) in Field.DefaultValue fails DAO 3072 ("Function is not available in expressions").
                return Failure.Dao(3072, "DAO.Field", bindFailure.Message);
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 3072, Message: ExpressionMessages.UnknownFunction }
                && FindFirstUnknownFunction(syntax.Root) is { } unknownFunction)
            {
                return Failure.Dao(
                    3388,
                    "DAO.Field",
                    $"Unknown function '{unknownFunction}' in validation expression or default value on '{tableName}.{column.Name}'.");
            }
            if (bindFailure is { Phase: ExpressionPhase.Bind, Number: 13 })
            {
                // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb
                // (clk_guid_date, clk_dt_bare_d, after_dt2_bare_date_def): DAO 13 ("Type mismatch", no help file, HelpContext -1, no IErrorInfo).
                return Failure.Dao(13, "DAO.Field", bindFailure.Message);
            }
            if (notAdmitted is not null)
            {
                if (TrySplitNotModelled(notAdmitted, out string nmCode, out string nmDetail))
                {
                    return Failure.NotModelled(nmCode, nmDetail);
                }
                return Failure.NotImplemented($"Field.DefaultValue put not admitted ({notAdmitted})");
            }
            return Failure.NotImplemented($"Field.DefaultValue put that fails binding ({bindFailure?.Number}: {bindFailure?.Message}; not recorded)");
        }

        if (!boundDefault.Sample(out NativeVariant evaluated, out string? sampleFail))
        {
            if (sampleFail is not null)
            {
                if (TrySplitNotModelled(sampleFail, out string nmCode, out string nmDetail))
                {
                    return Failure.NotModelled(nmCode, nmDetail);
                }
                if (TryParseAceErrorPrefix(sampleFail, out int aceNum, out string aceMsg))
                {
                    // evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb c7b9842800.a1 call 262 ("1/0"): DAO 11;
                    // evidence/r-q95-ready-gate / r-q99-ready-gate: Byte/YesNo clock default overflow: DAO 6;
                    // runtime Type mismatch: DAO 13.
                    if (aceNum is AceError.DivisionByZero or AceError.Overflow or 13)
                    {
                        return Failure.Dao(aceNum, "DAO.Field", aceMsg);
                    }
                }
                if (sampleFail.Contains("hr 0x80020005", StringComparison.OrdinalIgnoreCase))
                {
                    return Failure.Dao(13, "DAO.Field", "Type mismatch");
                }
            }
            return Failure.NotImplemented($"Field.DefaultValue put evaluation failure ({sampleFail}; not recorded)");
        }

        if (evaluated.Vt == (ushort)VarType.Null)
        {
            return null;
        }

        if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            if (evaluated.Vt is (ushort)VarType.Bstr or (ushort)VarType.Bool)
            {
                return null;
            }
            unsafe
            {
                NativeVariant sourceVar = evaluated;
                using OwnedVariant? converted = OwnedVariant.ChangeType(&sourceVar, VarType.Bstr, evalContext.Lcid, 0, out int hr);
                if (converted is not null && hr == 0)
                {
                    return null;
                }
                if (hr == unchecked((int)0x80020005))
                {
                    return Failure.Dao(13, "DAO.Field", "Type mismatch");
                }
                return Failure.NotImplemented($"Field.DefaultValue put conversion to text failed (0x{hr:X8}; not recorded)");
            }
        }

        NativeVariant candidate = evaluated;
        // BUG-CRB-059 (evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb 69b549cbae.a1 calls 59-61,
        // matching EditFrame.cs): only draft DECIMAL(38, 0) is recorded as accepting fractional non-clock DefaultValue
        // strings; ACCDB host-clock defaults (=Timer()/=Date()/=Now()/=Time()) on DECIMAL(18, 4) are rounded by
        // ExpressionRuleBinder.Default.Sample to 4 digits (evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb
        // c68b9d07f5.a1 calls 28, 35, 42, 49); other over-scale defaults on DECIMAL(p, s) stay refused via AssignmentConversion.
        bool allowDecimalScaleTruncation = column.TypeCode == NativeTypes.Numeric
            && evaluated.Vt != (ushort)VarType.Null
            && column.NumericPrecision == 38
            && column.NumericScale == 0;
        if (allowDecimalScaleTruncation)
        {
            unsafe
            {
                NativeVariant decSrc = evaluated;
                if (OwnedVariant.TryChangeScalar(&decSrc, VarType.Decimal, evalContext.Lcid, out NativeVariant decVar, out _))
                {
                    DecimalValue dv = OwnedVariant.ReadDecimal(decVar);
                    UInt128 magnitude = ((UInt128)dv.High32 << 64) | dv.Low64;
                    byte scale = dv.Scale;
                    while (scale > column.NumericScale)
                    {
                        magnitude /= 10;
                        scale--;
                    }
                    candidate = OwnedVariant.DecimalCell(new DecimalValue(scale, dv.Negative, (uint)(magnitude >> 64), (ulong)magnitude));
                }
            }
        }

        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 163, 176) and
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 72, 120, 144, 180, 204, 240):
        // Integer (Int16) Date/clock defaults outside range fail DAO 6 (0x800A0006, "Overflow", DAO.Field, HelpFile=null,
        // HelpContext=-1, no IErrorInfo); Byte/YesNo clock defaults are validated by ExpressionRuleBinder.CheckClockDefaultRange.
        if (column.TypeCode == NativeTypes.Integer && (candidate.Type == VarType.Date || hostClockFn is not null))
        {
            if (TryExtractNumericDouble(in candidate, evalContext.Lcid, out double numericValue))
            {
                double rounded = Math.Round(numericValue, MidpointRounding.ToEven);
                if (double.IsNaN(rounded) || rounded < short.MinValue || rounded > short.MaxValue)
                {
                    return Failure.Dao(6, "DAO.Field", "Overflow");
                }
            }
        }

        ConversionResult conv = AssignmentConversion.Convert(in candidate, column, evalContext.Lcid, allowDaoConversions: true);
        if (conv.Succeeded)
        {
            return null;
        }
        // evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb c7b9842800.a1 call 261 ("\"abc\"" on LONG):
        // type conversion failure maps to VBA runtime error 13 (0x800A000D, "Type mismatch") from DAO.Field with no IErrorInfo.
        if (conv.Error is { Number: MutationError.Conversion })
        {
            return Failure.Dao(13, "DAO.Field", "Type mismatch");
        }
        if (conv.Error is { } mutErr)
        {
            return Failure.NotImplemented($"Field.DefaultValue put conversion error {mutErr.Number} ({mutErr.Describe()}; not recorded)");
        }
        return Failure.NotImplemented($"Field.DefaultValue put conversion not recorded ({conv.Open})");
    }

    private sealed class EmptySchema : ExpressionSchema
    {
        public static readonly EmptySchema Instance = new();
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();

        public IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => default;
    }

    /// <summary>
    /// Validates a DAO <c>TableDef.ValidationRule</c> put before any catalog write:
    /// <list type="bullet">
    /// <item>Empty or whitespace-only text stays refused by name (clearing is not recorded in
    /// <c>evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb</c>).</item>
    /// <item>Implied-subject forms (<c>"&lt;&gt; 'a' And &lt;&gt; 'b'"</c>, <c>"&lt;&gt; 'a'"</c>) fail DAO 3320 from
    /// <c>DAO.TableDef</c> without <c>IErrorInfo</c> (<c>evidence/r-q42-field-rule-and/edge-forms-accdb</c> and
    /// <c>edge-forms-mdb</c> rows 7–8); other syntax errors stay refused by name.</item>
    /// <item>Expressions that parse and bind cleanly against <paramref name="table"/> proceed to
    /// <see cref="CalcDb.Catalog.SchemaWriter.SetTableValidationProperty"/>.</item>
    /// </list>
    /// </summary>
    public static Failure? ValidateTableRule(TableDefinition table, string text, ExpressionContext context, ExpressionProgramCache? cache = null)
    {
        if (text.Length == 0)
        {
            return null;
        }
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return Failure.NotImplemented("TableDef.ValidationRule put of whitespace-only text (clearing of non-empty whitespace is not recorded in evidence/r-q59-ready-gate/valrule-clear-and-field-edges-accdb)");
        }

        using ExpressionSyntax syntax = ExpressionSyntax.Parse(trimmed);
        if (syntax.Root is null)
        {
            if (syntax.Failure is { Message: ExpressionMessages.MissingOperator })
            {
                // evidence/r-q42-field-rule-and/edge-forms-accdb & edge-forms-mdb rows 7-8 (implied subject) and
                // evidence/r-q59-ready-gate/valrule-clear-and-field-edges-accdb & valrule-mdb-table-and-field call 20 (`[B] >`):
                // missing-operator syntax errors on TableDef.ValidationRule fail DAO 3320 from DAO.TableDef without IErrorInfo.
                return Failure.Dao(3320, "DAO.TableDef", SyntaxErrorDescription);
            }
            return Failure.NotImplemented($"TableDef.ValidationRule put with unrecorded syntax error ({syntax.Failure?.Message}; only missing-operator 3320 is recorded in evidence/r-q42-field-rule-and/edge-forms-accdb, edge-forms-mdb, evidence/r-q59-ready-gate/valrule-clear-and-field-edges-accdb, and valrule-mdb-table-and-field)");
        }

        ExpressionFailure? bindFailure = null;
        ExpressionProgram? bound = CompileCached(
            cache,
            trimmed,
            $"table:{table.FirstPage}",
            context,
            () => ExpressionProgram.Compile(trimmed, new ExpressionSchema(table), context, out bindFailure));
        if (bound is null)
        {
            if (bindFailure is { IsNotModelled: true })
            {
                return Failure.NotModelled(bindFailure.NotModelled ?? "NotModelled.ValidationRuleBind", bindFailure.Message);
            }
            return Failure.NotImplemented($"TableDef.ValidationRule put that fails binding ({bindFailure?.Number}: {bindFailure?.Message}; not recorded)");
        }
        if (bound.Fields.Count == 0 && !string.Equals(trimmed, "Null", StringComparison.OrdinalIgnoreCase))
        {
            return Failure.NotImplemented("TableDef.ValidationRule put of constant expression without column references (only column expressions and 'Null' are recorded)");
        }

        return null;
    }

    private static Failure MultipleColumnsFailure() => new(
        FailureKind.Dao,
        unchecked((int)0x800A0000) | 3783,
        "DAO.Field",
        MultipleColumnsDescription,
        HelpFile: null,
        HelpContext: -1);

    private static bool ContainsCall(SyntaxNode? node, string functionName)
    {
        if (node is null)
        {
            return false;
        }
        if (node.Kind == SyntaxKind.Call && string.Equals(node.Text, functionName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (ContainsCall(node.Left, functionName) || ContainsCall(node.Right, functionName))
        {
            return true;
        }
        foreach (SyntaxNode item in node.Items)
        {
            if (ContainsCall(item, functionName))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasMultipleTableColumns(SyntaxNode root, string tableName, TableDefinition table, ExpressionContext context)
    {
        HashSet<int> ordinals = [];
        TextSortOrder? sortOrder = (context.DatabaseOrder as DatabaseCollation)?.Order;
        CollectTableColumns(root, tableName, table, sortOrder, ordinals);
        return ordinals.Count > 1;
    }

    private static void CollectTableColumns(SyntaxNode? node, string tableName, TableDefinition table, TextSortOrder? sortOrder, HashSet<int> ordinals)
    {
        if (node is null || ordinals.Count > 1)
        {
            return;
        }
        if (node.Kind == SyntaxKind.Name && node.Text is { Length: > 0 } name)
        {
            if (TryFindTableColumn(table, name, sortOrder) is { } direct)
            {
                ordinals.Add(direct.Ordinal);
                return;
            }
            // BUG-CRB-059: ExpressionSyntax.LexName parses table-qualified `[T].[V]` / `T.V` as a single
            // SyntaxKind.Name token (`T.V`). Resolve qualifier against tableName and suffix against table.Columns.
            for (int dot = name.IndexOf('.'); dot > 0 && dot < name.Length - 1; dot = name.IndexOf('.', dot + 1))
            {
                string qualifier = name[..dot];
                if (!MatchesIdentifier(tableName, qualifier, sortOrder))
                {
                    continue;
                }
                string colCandidate = name[(dot + 1)..];
                if (TryFindTableColumn(table, colCandidate, sortOrder) is { } qualified)
                {
                    ordinals.Add(qualified.Ordinal);
                    return;
                }
            }
            return;
        }
        CollectTableColumns(node.Left, tableName, table, sortOrder, ordinals);
        CollectTableColumns(node.Right, tableName, table, sortOrder, ordinals);
        foreach (SyntaxNode item in node.Items)
        {
            CollectTableColumns(item, tableName, table, sortOrder, ordinals);
        }
    }

    private static string? FindHostClockFunction(SyntaxNode? node)
    {
        if (node is null)
        {
            return null;
        }
        if (node.Kind == SyntaxKind.Call
            && node.Text is { } name
            && (string.Equals(name, "Date", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Now", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Time", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Timer", StringComparison.OrdinalIgnoreCase)))
        {
            return name;
        }
        if (FindHostClockFunction(node.Left) is { } left)
        {
            return left;
        }
        if (FindHostClockFunction(node.Right) is { } right)
        {
            return right;
        }
        foreach (SyntaxNode item in node.Items)
        {
            if (FindHostClockFunction(item) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    private static string? FindFirstUnknownFunction(SyntaxNode? node)
    {
        if (node is null)
        {
            return null;
        }
        if (node.Kind == SyntaxKind.Call)
        {
            if (node.Text is not null && FunctionInventory.Resolve(node.Text) is { Availability: FunctionAvailability.Unknown })
            {
                return node.Text;
            }
            foreach (SyntaxNode item in node.Items)
            {
                if (FindFirstUnknownFunction(item) is { } found)
                {
                    return found;
                }
            }
            return null;
        }
        if (FindFirstUnknownFunction(node.Left) is { } left)
        {
            return left;
        }
        if (FindFirstUnknownFunction(node.Right) is { } right)
        {
            return right;
        }
        foreach (SyntaxNode item in node.Items)
        {
            if (FindFirstUnknownFunction(item) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    private static ColumnDescriptor? TryFindTableColumn(TableDefinition table, string candidate, TextSortOrder? sortOrder)
    {
        foreach (ColumnDescriptor col in table.Columns)
        {
            if (MatchesIdentifier(col.Name, candidate, sortOrder))
            {
                return col;
            }
        }
        return null;
    }

    private static bool MatchesIdentifier(string existing, string candidate, TextSortOrder? sortOrder) =>
        sortOrder is not null
            ? FieldNameComparison.FieldNameLookupClashOf(existing, candidate, sortOrder, out _) == FieldNameClash.Duplicate
            : string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase);

    private static bool TryExtractNumericDouble(in NativeVariant value, uint lcid, out double result)
    {
        switch (value.Type)
        {
            case VarType.Date or VarType.R8:
                result = value.Double;
                return true;
            case VarType.R4:
                result = BitConverter.UInt32BitsToSingle(unchecked((uint)value.Int64));
                return true;
            case VarType.UI1:
                result = (byte)value.Int64;
                return true;
            case VarType.I2:
                result = (short)value.Int64;
                return true;
            case VarType.I4:
                result = (int)value.Int64;
                return true;
            case VarType.I8:
                result = value.Int64;
                return true;
            case VarType.Currency:
                result = value.Int64 / 10000.0;
                return true;
            case VarType.Decimal:
                unsafe
                {
                    NativeVariant src = value;
                    if (OwnedVariant.TryChangeScalar(&src, VarType.R8, lcid, out NativeVariant r8, out _))
                    {
                        result = r8.Double;
                        return true;
                    }
                }
                result = 0;
                return false;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TrySplitNotModelled(string text, out string code, out string detail)
    {
        if (text.StartsWith("NotModelled.", StringComparison.Ordinal))
        {
            int colon = text.IndexOf(':');
            if (colon > 0)
            {
                code = text[..colon].Trim();
                detail = text[(colon + 1)..].Trim();
                return true;
            }
            code = text.Trim();
            detail = text.Trim();
            return true;
        }
        code = string.Empty;
        detail = string.Empty;
        return false;
    }

    private static bool TryParseAceErrorPrefix(string text, out int number, out string message)
    {
        int colon = text.IndexOf(':');
        if (colon > 0 && int.TryParse(text.AsSpan(0, colon).Trim(), out number))
        {
            message = text[(colon + 1)..].Trim();
            return true;
        }
        number = 0;
        message = string.Empty;
        return false;
    }

    private static bool IsExactZeroArgCall(SyntaxNode? node, string functionName) =>
        node is { Kind: SyntaxKind.Call, Bracketed: false, Items.Count: 0, Text: { } text }
        && string.Equals(text, functionName, StringComparison.OrdinalIgnoreCase);
}
