using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

/// <summary>
/// Evaluates the 12 SQL domain aggregate functions (<c>DLookup</c>, <c>DCount</c>, <c>DSum</c>, <c>DMin</c>, <c>DMax</c>,
/// <c>DAvg</c>, <c>DFirst</c>, <c>DLast</c>, <c>DStDev</c>, <c>DStDevP</c>, <c>DVar</c>, <c>DVarP</c>) against an <see cref="ISqlDatabase"/> (II-10 §27; qualified.md
/// R-EXPR-1 DomainFunction; <c>evidence/r-q52-ddl-make-domain/domain-*</c>, <c>r-q-expr-sql/domain-*</c>,
/// <c>r-def-expr-sql/expr-domain-*</c>, <c>r-fix-expr-sql/domain-per-row-no-nz</c>, <c>r-q2-expr-sql/domain-*</c>).
/// </summary>
internal static unsafe class DomainEvaluator
{
    [ThreadStatic]
    private static int t_domainDepth;

    public static bool Evaluate(
        ISqlDatabase database,
        DomainFunction function,
        ReadOnlySpan<NativeVariant> args,
        int site,
        out NativeVariant result,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext = null) =>
        Evaluate(database, function, args, site, out result, out _, out failure, hostContext);

    public static bool Evaluate(
        ISqlDatabase database,
        DomainFunction function,
        ReadOnlySpan<NativeVariant> args,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext = null)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        if (t_domainDepth >= BoundSelect.SqlBindContext.MaxRecursionDepth)
        {
            failure = Ace(3360, "Query is too complex.", site);
            return false;
        }
        t_domainDepth++;
        try
        {
            return EvaluateCore(database, function, args, site, out result, out isExtendedDateTime, out failure, hostContext);
        }
        finally
        {
            t_domainDepth--;
        }
    }

    private static bool EvaluateCore(
        ISqlDatabase database,
        DomainFunction function,
        ReadOnlySpan<NativeVariant> args,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext = null)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;

        if (args.Length is < 2 or > 3)
        {
            failure = Ace(3075, ExpressionMessages.WrongArgumentCount, site);
            return false;
        }

        // r-q52-ddl-make-domain/domain-null-empty-errors-dao-*, domain-criteria-perrow-dao-*,
        // r-def-expr-sql/expr-domain-criteria-and-failures: any Null argument (expr, domain, or criteria) fails 3464.
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
            {
                failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                return false;
            }
        }

        if (!TryToString(args[0], database.Context, site, out string exprText, out failure)
            || !TryToString(args[1], database.Context, site, out string rawDomain, out failure))
        {
            return false;
        }

        string criteriaText = "";
        if (args.Length == 3 && !TryToString(args[2], database.Context, site, out criteriaText, out failure))
        {
            return false;
        }

        string domainName = NormalizeDomainName(rawDomain);
        TableDefinition? table = database.Table(domainName);
        if (table is null)
        {
            if (database.IsQuery(domainName))
            {
                failure = ExpressionFailure.Open(
                    ExpressionPhase.Evaluate,
                    "NotModelled.QuerySource",
                    $"{function} over saved query '{domainName}' (saved-query domain source is not recorded)");
                return false;
            }
            if (database.TryResolveLinkedTableFailure(domainName) is { } linkedFailure)
            {
                failure = FromSqlFailure(linkedFailure, site);
                return false;
            }
            failure = Ace(3078, SqlMessages.NoInputTable(domainName), site);
            return false;
        }
        if (database.IsSystemTable(domainName, table))
        {
            // r-def-expr-sql/expr-domain-criteria-and-failures #287: DLookup('Name', 'MSysObjects') fails 3112.
            failure = Ace(3112, SqlMessages.NoReadPermission(domainName), site);
            return false;
        }

        // Parse criteria (if present and non-empty). Empty '' is treated as no criteria; whitespace-only ' ' fails 3075.
        ExpressionSyntax? criteriaSyntax = null;
        if (criteriaText.Length > 0)
        {
            if (criteriaText.AsSpan().Trim().IsEmpty)
            {
                failure = Ace(3075, $"Syntax error (missing operator){SqlFailure.QueryExpression}{criteriaText}'.", site);
                return false;
            }
            criteriaSyntax = ExpressionSyntax.Parse(criteriaText, SqlParser.TryParseNestedSelect);
            if (criteriaSyntax.Failure is { } critErr)
            {
                criteriaSyntax.Dispose();
                failure = FormatSyntaxError(critErr, criteriaText, site);
                return false;
            }
        }

        bool isCountStar = false;
        ExpressionSyntax? exprSyntax = null;
        try
        {
            ReadOnlySpan<char> trimmedExpr = exprText.AsSpan().Trim();
            if (trimmedExpr.IsEmpty)
            {
                failure = Ace(3075, $"Syntax error (missing operator){SqlFailure.QueryExpression}{exprText}'.", site);
                return false;
            }
            if (trimmedExpr.SequenceEqual("*"))
            {
                if (function == DomainFunction.DCount)
                {
                    isCountStar = true;
                }
                else
                {
                    // r-def-expr-sql/expr-domain-criteria-and-failures #224: DLookup('*', 'Dm') fails 3075.
                    failure = Ace(3075, $"Syntax error (missing operator){SqlFailure.QueryExpression}{exprText}'.", site);
                    return false;
                }
            }
            else
            {
                exprSyntax = ExpressionSyntax.Parse(exprText, SqlParser.TryParseNestedSelect);
                if (exprSyntax.Failure is { } exprErr)
                {
                    // r-def-expr-sql/expr-domain-aggregate-values #84: DCount('DISTINCT G', 'Dm') quotes 'Count(DISTINCT G)';
                    // r-def-expr-sql/expr-domain-criteria-and-failures #231: DLookup('ID, N', 'Dm') quotes 'ID, N'.
                    string quote = function == DomainFunction.DCount ? $"Count({exprText})" : exprText;
                    int prefixLen = function == DomainFunction.DCount ? 6 : 0;
                    failure = FormatSyntaxError(exprErr, quote, site, prefixLen);
                    return false;
                }
            }

            // r-def-expr-sql/expr-domain-criteria-and-failures #98: DLookup('Count(*)', 'Dm') evaluates the SQL aggregate.
            if (!isCountStar && exprSyntax!.Root is { } er && HasSqlAggregate(er))
            {
                return EvaluateAggregateExpr(database, function, exprText, exprSyntax, domainName, criteriaText, criteriaSyntax, site, out result, out isExtendedDateTime, out failure, effectiveHostContext);
            }

            if (!BoundSelect.BindDomainExpressions(
                table,
                domainName,
                exprText,
                exprSyntax?.Root,
                criteriaText,
                criteriaSyntax?.Root,
                database,
                out BoundSelect.DomainPlan? plan,
                out SqlFailure? bindFail,
                effectiveHostContext,
                new BoundSelect.SqlBindContext(recursionDepth: t_domainDepth)))
            {
                failure = FromSqlFailure(bindFail!, site);
                return false;
            }

            using (plan)
            {
                // r-q52-ddl-make-domain/domain-null-empty-errors-dao-*, r-def-expr-sql/expr-domain-aggregate-values:
                // DSum/DAvg/DStDev/DStDevP/DVar/DVarP on a Text column or static Text expression fails 3464 regardless
                // of row count; Memo/OLE and Currency/Decimal stat expressions refuse consistently even on 0 matching rows.
                if (plan!.ExprProgram?.BareField is { Column: { } bareCol })
                {
                    byte bareType = BoundSelect.EffectiveType(bareCol);
                    if (function is DomainFunction.DSum or DomainFunction.DAvg
                        or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP
                        && bareType == NativeTypes.Text)
                    {
                        failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                        return false;
                    }
                    if (bareType == NativeTypes.Guid
                        && function is DomainFunction.DSum or DomainFunction.DAvg
                            or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        // Arithmetic/stat domain aggregates over GUID columns have no sealed ACE record; refuse honestly.
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainGuidAggregate",
                            $"{function} over GUID column '{bareCol.Name}' is not recorded");
                        return false;
                    }
                    if (bareType is NativeTypes.Currency or NativeTypes.Numeric
                        && function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        // r-def-expr-sql/expr-domain-aggregate-values covers Double/Long/Text; Currency/Decimal domain variance
                        // precision rules are unprobed and refuse honestly rather than drifting via IEEE Double.
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainStatCurrencyDecimal",
                            $"{function} over Currency/Decimal column '{bareCol.Name}' is not recorded");
                        return false;
                    }
                    if (bareType is NativeTypes.Memo or NativeTypes.Ole
                        && function is DomainFunction.DSum or DomainFunction.DAvg or DomainFunction.DMin or DomainFunction.DMax
                            or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        // No sealed ACE record covers DSum/DAvg/DMin/DMax/DStDev*/DVar* on Memo or OLE columns; refuse honestly.
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainMemoAggregate",
                            $"{function} over Memo/OLE column '{bareCol.Name}' (ACE's domain-function error is not recorded)");
                        return false;
                    }
                    if (bareType == NativeTypes.ExtendedDateTime
                        && function is DomainFunction.DSum or DomainFunction.DAvg or DomainFunction.DMin or DomainFunction.DMax
                            or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        // No sealed ACE record covers DSum/DAvg/DMin/DMax/DStDev*/DVar* on DATETIME2 columns; refuse honestly.
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainExtendedDateTimeAggregate",
                            $"{function} over DATETIME2 column '{bareCol.Name}' is not recorded");
                        return false;
                    }
                }
                else if (plan.ExprFieldType is int staticType)
                {
                    if (function is DomainFunction.DSum or DomainFunction.DAvg
                        or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP
                        && staticType == 10)
                    {
                        failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                        return false;
                    }
                    if (staticType is 5 or 20
                        && function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainStatCurrencyDecimal",
                            $"{function} over Currency/Decimal expression '{exprText}' is not recorded");
                        return false;
                    }
                    if (staticType is 12 or 11
                        && function is DomainFunction.DSum or DomainFunction.DAvg or DomainFunction.DMin or DomainFunction.DMax
                            or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainMemoAggregate",
                            $"{function} over Memo/OLE expression '{exprText}' (ACE's domain-function error is not recorded)");
                        return false;
                    }
                    if (staticType == 26
                        && function is DomainFunction.DSum or DomainFunction.DAvg or DomainFunction.DMin or DomainFunction.DMax
                            or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainExtendedDateTimeAggregate",
                            $"{function} over DATETIME2 expression '{exprText}' is not recorded");
                        return false;
                    }
                }

                RowReader? reader = database.OpenRows(table, out string? storageFail);
                if (reader is null)
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storageFail ?? "the table cannot be read");
                    return false;
                }
                reader.QueryTextRoundTrip = true;
                using (reader)
                {
                    return ScanAndAggregate(database, function, isCountStar, plan, reader, site, out result, out isExtendedDateTime, out failure, effectiveHostContext);
                }
            }
        }
        finally
        {
            exprSyntax?.Dispose();
            criteriaSyntax?.Dispose();
        }
    }

    private static bool ScanAndAggregate(
        ISqlDatabase database,
        DomainFunction function,
        bool isCountStar,
        BoundSelect.DomainPlan plan,
        RowReader reader,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        var row = new DomainRow(reader, plan.Subqueries, database, hostContext);
        long count = 0;
        double sum = 0;
        double sumSq = 0;
        bool seen = false;
        bool seenEmptyText = false;
        bool bestIsGuid = false;
        bool bestIsDt2 = false;
        bool exprIsBareGuid = plan.ExprProgram?.BareField is { Column: { } guidCol }
            && BoundSelect.EffectiveType(guidCol) == NativeTypes.Guid;
        bool exprIsDt2 = (plan.ExprProgram?.BareField is { Column: { } dt2Col }
            && BoundSelect.EffectiveType(dt2Col) == NativeTypes.ExtendedDateTime)
            || plan.ExprFieldType == 26;
        NativeVariant best = default;
        TextCollation? collation = database.Context.DatabaseOrder;

        try
        {
            for (RowId? rid = reader.Scan.Next(null); rid is { } r; rid = reader.Scan.Next(r))
            {
                reader.Position(r);
                if (plan.CriteriaProgram is { } crit)
                {
                    // r-q2-wire/feff-compare-copy #22: criteria reads raw stored Text without QueryTextRoundTrip,
                    // matching SelectCursor.TestWhereRaw so leading U+FEFF is not stripped during matching.
                    reader.QueryTextRoundTrip = false;
                    bool critOk;
                    try
                    {
                        critOk = crit.Evaluate(row);
                    }
                    finally
                    {
                        reader.QueryTextRoundTrip = true;
                    }
                    if (!critOk)
                    {
                        failure = crit.LastFailure! with { FromDomainFunction = true };
                        return false;
                    }
                    if (!TryIsTruthy(crit.Value, database.Context, site, out bool match, out failure))
                    {
                        return false;
                    }
                    if (!match)
                    {
                        continue;
                    }
                }

                if (isCountStar)
                {
                    count++;
                    continue;
                }

                BoundExpression expr = plan.ExprProgram!;
                if (!expr.Evaluate(row))
                {
                    failure = expr.LastFailure! with { FromDomainFunction = true };
                    return false;
                }
                NativeVariant val = expr.Value;
                bool isNull = val.Vt == (ushort)VarType.Null;
                bool valIsDt2 = expr.ValueIsExtendedDateTime || exprIsDt2;

                switch (function)
                {
                    case DomainFunction.DCount:
                        if (!isNull)
                        {
                            count++;
                        }
                        break;

                    case DomainFunction.DLookup:
                    case DomainFunction.DFirst:
                        // First matching row in scan/insertion order (even if expr evaluates to Null).
                        result = SelectValues.Copy(val);
                        isExtendedDateTime = valIsDt2;
                        return true;

                    case DomainFunction.DLast:
                        SelectValues.Clear(ref best);
                        best = SelectValues.Copy(val);
                        bestIsDt2 = valIsDt2;
                        seen = true;
                        break;

                    case DomainFunction.DSum:
                    case DomainFunction.DAvg:
                    case DomainFunction.DStDev:
                    case DomainFunction.DStDevP:
                    case DomainFunction.DVar:
                    case DomainFunction.DVarP:
                        if (valIsDt2)
                        {
                            failure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.DomainExtendedDateTimeAggregate",
                                $"{function} over DATETIME2 values is not recorded");
                            return false;
                        }
                        if (isNull)
                        {
                            break;
                        }
                        if (!TryToDoubleForSum(val, out double d))
                        {
                            failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                            return false;
                        }
                        sum += d;
                        if (function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                        {
                            if (val.Vt is (ushort)VarType.Currency or (ushort)VarType.Decimal)
                            {
                                failure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.DomainStatCurrencyDecimal",
                                    $"{function} over Currency/Decimal values is not recorded");
                                return false;
                            }
                            sumSq += d * d;
                            if (double.IsInfinity(sumSq))
                            {
                                failure = Ace(AceError.Overflow, SqlMessages.Overflow, site);
                                return false;
                            }
                        }
                        count++;
                        if (double.IsInfinity(sum))
                        {
                            failure = Ace(AceError.Overflow, SqlMessages.Overflow, site);
                            return false;
                        }
                        break;

                    case DomainFunction.DMin:
                    case DomainFunction.DMax:
                        if (valIsDt2)
                        {
                            failure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.DomainExtendedDateTimeAggregate",
                                $"{function} over DATETIME2 values is not recorded");
                            return false;
                        }
                        if (isNull)
                        {
                            break;
                        }
                        bool valIsGuid = expr.ValueIsGuid || exprIsBareGuid;
                        if (function == DomainFunction.DMin && !valIsGuid && val.Vt == (ushort)VarType.Bstr && Bstrs.Chars(val.Pointer).IsEmpty)
                        {
                            // r-def-expr-sql/expr-domain-aggregate-values call 162: DMin('S', 'Dm') skips empty string "" and returns " pad ".
                            seenEmptyText = true;
                            break;
                        }
                        if (!seen)
                        {
                            best = SelectValues.Copy(val);
                            bestIsGuid = valIsGuid;
                            seen = true;
                            break;
                        }
                        int cmp = 0;
                        bool compared = valIsGuid && bestIsGuid
                            ? RelationalOrder.TryCompareGuid(val, best, out cmp)
                            : !valIsGuid && !bestIsGuid && RelationalOrder.TryCompare(val, best, collation, out cmp);
                        if (!compared)
                        {
                            failure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.MixedOrderTypes",
                                $"{function} over values the relational order does not rank");
                            return false;
                        }
                        if (function == DomainFunction.DMin ? cmp < 0 : cmp > 0)
                        {
                            SelectValues.Clear(ref best);
                            best = SelectValues.Copy(val);
                            bestIsGuid = valIsGuid;
                        }
                        break;
                }
            }

            if (reader.Scan.LastFailure is { } storage)
            {
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storage.Predicate);
                return false;
            }

            switch (function)
            {
                case DomainFunction.DCount:
                    return TryMakeDCountResult(count, site, out result, out failure);
                case DomainFunction.DSum:
                    result = count == 0 ? ScalarLiterals.Null : new NativeVariant { Vt = (ushort)VarType.R8, Double = sum };
                    return true;
                case DomainFunction.DAvg:
                    result = count == 0 ? ScalarLiterals.Null : new NativeVariant { Vt = (ushort)VarType.R8, Double = sum / count };
                    return true;
                case DomainFunction.DStDev:
                case DomainFunction.DStDevP:
                case DomainFunction.DVar:
                case DomainFunction.DVarP:
                    {
                        // r-def-expr-sql/expr-domain-aggregate-values calls 231..301:
                        // n == 0 -> Null; n == 1 -> Null for sample (DStDev/DVar), 0.0 for population (DStDevP/DVarP);
                        // single-pass Double recurrence matching SQL Var/VarP/StDev/StDevP.
                        if (count == 0)
                        {
                            result = ScalarLiterals.Null;
                            return true;
                        }
                        bool sample = function is DomainFunction.DStDev or DomainFunction.DVar;
                        if (count == 1)
                        {
                            result = sample ? ScalarLiterals.Null : new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 };
                            return true;
                        }
                        double n = count;
                        double raw = (n * sumSq) - (sum * sum);
                        if (double.IsInfinity(raw) || double.IsNaN(raw))
                        {
                            failure = Ace(AceError.Overflow, SqlMessages.Overflow, site);
                            return false;
                        }
                        double num = Math.Abs(raw);
                        double variance = sample ? num / (n * (n - 1.0)) : num / (n * n);
                        if (double.IsInfinity(variance) || double.IsNaN(variance))
                        {
                            failure = Ace(AceError.Overflow, SqlMessages.Overflow, site);
                            return false;
                        }
                        double valOut = function is DomainFunction.DStDev or DomainFunction.DStDevP ? Math.Sqrt(variance) : variance;
                        result = new NativeVariant { Vt = (ushort)VarType.R8, Double = valOut };
                        return true;
                    }
                case DomainFunction.DLookup:
                case DomainFunction.DFirst:
                    result = ScalarLiterals.Null;
                    isExtendedDateTime = exprIsDt2;
                    return true;
                case DomainFunction.DLast:
                case DomainFunction.DMin:
                case DomainFunction.DMax:
                    if (function == DomainFunction.DMin && !seen && seenEmptyText)
                    {
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainMinAllEmptyString",
                            "DMin over a Text domain whose only non-Null values are empty strings is not recorded");
                        return false;
                    }
                    result = seen ? best : ScalarLiterals.Null;
                    isExtendedDateTime = function == DomainFunction.DLast && (seen ? bestIsDt2 : exprIsDt2);
                    best = default;
                    return true;
                default:
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.DomainFunction", $"{function} is not modelled");
                    return false;
            }
        }
        finally
        {
            SelectValues.Clear(ref best);
        }
    }

    private static bool EvaluateAggregateExpr(
        ISqlDatabase database,
        DomainFunction function,
        string exprText,
        ExpressionSyntax exprSyntax,
        string domainName,
        string criteriaText,
        ExpressionSyntax? criteriaSyntax,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        if (function != DomainFunction.DLookup)
        {
            failure = ExpressionFailure.Open(
                ExpressionPhase.Evaluate,
                "NotModelled.DomainFunction",
                $"{function} with an aggregate expression '{exprText}' is not recorded");
            return false;
        }
        using BoundSelect? plan = BoundSelect.BindDomainAggregate(
            domainName,
            exprText,
            exprSyntax,
            criteriaText,
            criteriaSyntax,
            database,
            out SqlFailure? prepFail,
            hostContext: hostContext,
            bindContext: new BoundSelect.SqlBindContext(recursionDepth: t_domainDepth));
        if (plan is null)
        {
            failure = FromSqlFailure(prepFail!, site);
            return false;
        }
        if (plan.Parameters.Count > 0)
        {
            failure = Ace(3061, SqlMessages.TooFewParameters(plan.Parameters.Count), site);
            return false;
        }
        bool colIsDt2 = plan.Columns.Count > 0 && plan.Columns[0].FieldType == 26;
        using SelectCursor? cursor = SelectCursor.Open(plan, database, ResultKind.Snapshot, out SqlFailure? openFail);
        if (cursor is null)
        {
            failure = FromSqlFailure(openFail!, site);
            return false;
        }
        if (cursor.Eof)
        {
            result = ScalarLiterals.Null;
            isExtendedDateTime = colIsDt2;
            return true;
        }
        if (!cursor.Read(0, out NativeVariant v, out SqlFailure? readFail))
        {
            failure = FromSqlFailure(readFail!, site);
            return false;
        }
        result = SelectValues.Copy(v);
        isExtendedDateTime = colIsDt2;
        return true;
    }

    private static bool HasSqlAggregate(SyntaxNode root)
    {
        foreach (SyntaxNode n in BoundSelect.Walk(root))
        {
            if (BoundSelect.AggregateOf(n) is not null)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Strips matching outer brackets (<c>[Dm]</c> -&gt; <c>Dm</c>) or an unmatched leading bracket
    /// (<c>[SELECT ID FROM Dm]. AS x</c> -&gt; <c>SELECT ID FROM Dm]. AS x</c>; r-def-expr-sql/expr-domain-criteria-and-failures #126).
    /// </summary>
    private static string NormalizeDomainName(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '[' && raw[^1] == ']' && raw.IndexOf(']', 1) == raw.Length - 1)
        {
            return raw[1..^1];
        }
        if (raw.Length >= 1 && raw[0] == '[')
        {
            return raw[1..];
        }
        return raw;
    }

    private static bool TryToString(in NativeVariant value, ExpressionContext context, int site, out string text, out ExpressionFailure? failure)
    {
        text = "";
        failure = null;
        if (value.Vt == (ushort)VarType.Bstr)
        {
            text = value.Pointer == 0 ? "" : Bstrs.Chars(value.Pointer).ToString();
            return true;
        }
        if (value.Vt == (ushort)VarType.Bool)
        {
            // r-def-expr-sql/expr-domain-criteria-and-failures #154: DLookup('ID', 'Dm', True) stringifies True as "-1".
            text = (short)value.Int64 != 0 ? "-1" : "0";
            return true;
        }
        ScalarOutcome conv = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CStr, site, OperandContract.Expression), value, context);
        if (!conv.Succeeded)
        {
            ScalarFailure f = conv.Failure;
            failure = f.Kind == ScalarFailureKind.NotModelled
                ? ExpressionFailure.Open(ExpressionPhase.Evaluate, $"NotModelled.{f.Case}", f.Describe()) with { Site = site, FromDomainFunction = true }
                : Ace(f.Number, AceError.Describe(f.Number), site);
            return false;
        }
        try
        {
            text = conv.Value.Pointer == 0 ? "" : Bstrs.Chars(conv.Value.Pointer).ToString();
            return true;
        }
        finally
        {
            conv.Clear();
        }
    }

    /// <summary>
    /// Materializes a <c>DCount</c> result as <c>VT_I4</c>, failing with ACE 6 (<c>Overflow</c>) rather than wrapping
    /// when <paramref name="count"/> falls outside <c>[0, Int32.MaxValue]</c>.
    /// </summary>
    internal static bool TryMakeDCountResult(long count, int site, out NativeVariant result, out ExpressionFailure? failure)
    {
        if ((ulong)count > int.MaxValue)
        {
            result = default;
            failure = Ace(AceError.Overflow, SqlMessages.Overflow, site);
            return false;
        }
        result = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)count };
        failure = null;
        return true;
    }

    /// <summary>
    /// Criteria truthiness inside a domain function (r-def-expr-sql/expr-domain-criteria-and-failures #147, #154):
    /// Null is false, any non-zero numeric value (e.g. <c>4</c> or <c>True</c>) is true, and text coerces via <c>CBool</c>.
    /// </summary>
    internal static bool TryIsTruthy(in NativeVariant value, ExpressionContext context, int site, out bool match, out ExpressionFailure? failure)
    {
        match = false;
        failure = null;
        switch ((VarType)value.Vt)
        {
            case VarType.Null or VarType.Empty:
                return true;
            case VarType.Bool or VarType.I2:
                match = (short)value.Int64 != 0;
                return true;
            case VarType.UI1:
                match = (byte)value.Int64 != 0;
                return true;
            case VarType.I4:
                match = (int)value.Int64 != 0;
                return true;
            case VarType.I8 or VarType.Currency:
                match = value.Int64 != 0;
                return true;
            case VarType.R4:
                match = BitConverter.Int32BitsToSingle((int)value.Int64) != 0f;
                return true;
            case VarType.R8 or VarType.Date:
                match = value.Double != 0.0;
                return true;
            case VarType.Decimal:
                if (!OwnedVariant.TryReadDecimal(value, out DecimalValue decTruthy, out _))
                {
                    failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                    return false;
                }
                match = decTruthy.ToDecimal() != 0m;
                return true;
            case VarType.Bstr:
                {
                    ScalarOutcome cb = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CBool, site, OperandContract.Expression), value, context);
                    if (!cb.Succeeded)
                    {
                        failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                        return false;
                    }
                    match = (short)cb.Value.Int64 != 0;
                    return true;
                }
            default:
                failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                return false;
        }
    }

    private static bool TryToDoubleForSum(in NativeVariant value, out double result)
    {
        if (RelationalOrder.Number(value, out result))
        {
            return true;
        }
        if (value.Vt == (ushort)VarType.Decimal)
        {
            if (!OwnedVariant.TryReadDecimal(value, out DecimalValue decSum, out _))
            {
                result = 0;
                return false;
            }
            result = (double)decSum.ToDecimal();
            return true;
        }
        result = 0;
        return false;
    }

    private static ExpressionFailure FormatSyntaxError(ExpressionFailure parseError, string quote, int site, int quotePrefixLength = 0)
    {
        if (parseError.IsNotModelled)
        {
            return parseError with { Site = site, FromDomainFunction = true };
        }
        const string InExpression = " in expression.";
        if (parseError.Number is 3077 or 3075 && parseError.Message.EndsWith(InExpression, StringComparison.Ordinal))
        {
            int sliceEnd = quotePrefixLength + parseError.Site;
            string effectiveQuote = parseError.Message == ExpressionMessages.DateSyntax
                && parseError.ExactExcerpt
                && parseError.Site > 0
                && sliceEnd <= quote.Length
                ? quote[..sliceEnd]
                : quote;
            return Ace(3075, $"{parseError.Message[..^InExpression.Length]}{SqlFailure.QueryExpression}{effectiveQuote}'.", site);
        }
        return Ace(parseError.Number, parseError.Message, site);
    }

    private static ExpressionFailure FromSqlFailure(SqlFailure sf, int site) =>
        sf.IsNotModelled
            ? ExpressionFailure.Open(ExpressionPhase.Evaluate, sf.NotModelled!, sf.Message) with { Site = site, FromDomainFunction = true }
            : Ace(sf.Number, sf.Message, site);

    private static ExpressionFailure Ace(int number, string message, int site) =>
        ExpressionFailure.Ace(ExpressionPhase.Evaluate, number, message) with { Site = site, FromDomainFunction = true };

    private sealed class DomainRow(RowReader reader, List<BoundSubquery> subqueries, ISqlDatabase database, ExpressionHostContext? hostContext) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot) => ScalarLiterals.Null;

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
            SelectCursor.EvaluateSubquery(subqueries[subqueryId], this, [], database, leftOperand, out result, out failure);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out failure, hostContext);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out isExtendedDateTime, out failure, hostContext);
    }
}
