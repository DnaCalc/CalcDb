using System.Runtime.CompilerServices;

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
/// <c>r-def-expr-sql/expr-domain-*</c>, <c>r-fix-expr-sql/domain-per-row-no-nz</c>, <c>r-q2-expr-sql/domain-*</c>,
/// <c>evidence/r-access-udf-context/domain-functions-complex-and-types-accdb/b2-domain-complex-types.a1.json</c>).
/// </summary>
internal static unsafe class DomainEvaluator
{
    private const int MaxProgramCacheEntries = 256;

    private readonly record struct DomainProgramCacheKey(
        string NormalizedExpr,
        string NormalizedCriteria,
        string TableName,
        long SchemaGeneration,
        uint TableDefPage,
        int SchemaHash,
        string CollationKey,
        bool Ansi92Like,
        bool IsCountStar);

    private sealed class CachedDomainProgram
    {
        public ExpressionProgram? ExprProgram { get; init; }
        public ExpressionProgram? CriteriaProgram { get; init; }
        public int? ExprFieldType { get; init; }
        public bool ExprCoerceToText { get; init; }
        public byte? BareColumnNativeType { get; init; }
        public string? BareColumnName { get; init; }
        public bool ExprIsBareGuid { get; init; }
        public bool ExprIsDt2 { get; init; }
    }

    private sealed class CacheNode
    {
        public required DomainProgramCacheKey Key { get; init; }
        public required CachedDomainProgram Value { get; init; }
    }

    private sealed class DomainProgramCache
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<DomainProgramCacheKey, LinkedListNode<CacheNode>> _map = new(32);
        private readonly LinkedList<CacheNode> _lru = [];
        private long _hits;
        private long _misses;

        public long Hits
        {
            get { lock (_lock) return _hits; }
        }

        public long Misses
        {
            get { lock (_lock) return _misses; }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
                _lru.Clear();
                _hits = 0;
                _misses = 0;
            }
        }

        public bool TryGet(DomainProgramCacheKey key, out CachedDomainProgram? cached)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out LinkedListNode<CacheNode>? node))
                {
                    _hits++;
                    if (!ReferenceEquals(_lru.First, node))
                    {
                        _lru.Remove(node);
                        _lru.AddFirst(node);
                    }
                    cached = node.Value.Value;
                    return true;
                }
                _misses++;
                cached = null;
                return false;
            }
        }

        public void Admit(DomainProgramCacheKey key, CachedDomainProgram entry)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out LinkedListNode<CacheNode>? existing))
                {
                    if (!ReferenceEquals(_lru.First, existing))
                    {
                        _lru.Remove(existing);
                        _lru.AddFirst(existing);
                    }
                    return;
                }
                while (_map.Count >= MaxProgramCacheEntries && _lru.Last is { } oldest)
                {
                    _map.Remove(oldest.Value.Key);
                    _lru.RemoveLast();
                }
                var node = new LinkedListNode<CacheNode>(new CacheNode { Key = key, Value = entry });
                _lru.AddFirst(node);
                _map[key] = node;
            }
        }
    }

    // Gate 4 B-3: per-ISqlDatabase cache eliminates cross-database collisions and parallel test races!
    private static readonly ConditionalWeakTable<ISqlDatabase, DomainProgramCache> s_dbProgramCaches = new();

    private static DomainProgramCache CacheFor(ISqlDatabase database) =>
        s_dbProgramCaches.GetValue(database, static _ => new DomainProgramCache());

    internal static long GetProgramCacheHits(ISqlDatabase database) =>
        s_dbProgramCaches.TryGetValue(database, out DomainProgramCache? c) ? c.Hits : 0;

    internal static long GetProgramCacheMisses(ISqlDatabase database) =>
        s_dbProgramCaches.TryGetValue(database, out DomainProgramCache? c) ? c.Misses : 0;

    internal static void ClearProgramCache(ISqlDatabase database)
    {
        if (s_dbProgramCaches.TryGetValue(database, out DomainProgramCache? c))
        {
            c.Clear();
        }
    }

    private static int ComputeTableSchemaHash(TableDefinition table)
    {
        var hc = new HashCode();
        hc.Add(table.FirstPage);
        hc.Add(table.Columns.Count);
        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnDescriptor c = table.Columns[i];
            hc.Add(c.Name, StringComparer.OrdinalIgnoreCase);
            hc.Add(c.Ordinal);
            hc.Add(c.PhysicalNumber);
            hc.Add(c.TypeCode);
            hc.Add(c.FixedOffset);
            hc.Add(c.VariableIndex);
            hc.Add(c.ColumnId);
            hc.Add(c.TypeInfo);
            hc.Add(c.IsFixed);
            hc.Add(c.Length);
            hc.Add(c.NumericPrecision);
            hc.Add(c.NumericScale);
            hc.Add(c.Flags);
            hc.Add(c.ExtendedFlags);
            hc.Add(c.CalculatedResultType);
        }
        hc.Add(table.PhysicalIndexes.Count);
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            hc.Add(pi.Number);
            hc.Add(pi.Flags);
            hc.Add(pi.Columns.Count);
            for (int k = 0; k < pi.Columns.Count; k++)
            {
                hc.Add(pi.Columns[k].PhysicalNumber);
                hc.Add(pi.Columns[k].Ascending);
            }
        }
        return hc.ToHashCode();
    }

    private static DomainProgramCacheKey BuildProgramCacheKey(
        string exprText,
        string criteriaText,
        string domainName,
        TableDefinition table,
        ISqlDatabase database,
        ExpressionContext effectiveContext,
        bool effectiveAnsi92Like,
        bool isCountStar)
    {
        // Gate 4 B-3: preserve raw trimmed expression/criteria verbatim (NEVER call NormalizeQueryKey, which strips
        // trailing ';' and would bypass ACE 3075 on invalid criteria like "CustId = 3;")!
        string normExpr = isCountStar ? "*" : exprText.Trim();
        string normCrit = criteriaText.Length == 0 ? "" : criteriaText.Trim();
        string dbOrder = effectiveContext.DatabaseOrder?.Identity ?? "None";
        string textOrder = effectiveContext.TextOrder?.Identity ?? "None";
        string collationKey = $"L:{effectiveContext.Lcid}|DB:{dbOrder}|T:{textOrder}|C:{effectiveContext.Compare}|U:{effectiveContext.Use}";
        return new DomainProgramCacheKey(
            normExpr,
            normCrit,
            domainName.ToUpperInvariant(),
            database.SchemaGeneration,
            table.FirstPage,
            ComputeTableSchemaHash(table),
            collationKey,
            effectiveAnsi92Like,
            isCountStar);
    }

    [ThreadStatic]
    private static int t_domainDepth;

    public static bool Evaluate(
        ISqlDatabase database,
        DomainFunction function,
        ReadOnlySpan<NativeVariant> args,
        int site,
        out NativeVariant result,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext = null,
        bool ansi92Like = false) =>
        Evaluate(database, function, args, site, out result, out _, out failure, hostContext, ansi92Like);

    public static bool Evaluate(
        ISqlDatabase database,
        DomainFunction function,
        ReadOnlySpan<NativeVariant> args,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext = null,
        bool ansi92Like = false)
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
            return EvaluateCore(database, function, args, site, out result, out isExtendedDateTime, out failure, hostContext, ansi92Like);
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
        ExpressionHostContext? hostContext = null,
        bool ansi92Like = false)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        bool effectiveAnsi92Like = ansi92Like || database.Context.Ansi92Like;
        ExpressionContext effectiveContext = effectiveAnsi92Like ? database.Context.WithAnsi92Like(true) : database.Context;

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

        if (!TryToString(args[0], effectiveContext, site, out string exprText, out failure)
            || !TryToString(args[1], effectiveContext, site, out string rawDomain, out failure))
        {
            return false;
        }

        string criteriaText = "";
        if (args.Length == 3 && !TryToString(args[2], effectiveContext, site, out criteriaText, out failure))
        {
            return false;
        }

        string domainName = NormalizeDomainName(rawDomain);
        TableDefinition? table = database.Table(domainName);
        bool isQuerySource = false;
        if (table is null)
        {
            if (database.IsQuery(domainName))
            {
                // evidence/r-access-udf-context/domain-functions-complex-and-types-accdb (b2-domain-complex-types.a1.json
                // calls 234-240, 329-335): standalone DAO and ADO evaluate domain functions over saved SELECT queries (QDomainSrc).
                isQuerySource = true;
            }
            else if (database.TryResolveLinkedTableFailure(domainName) is { } linkedFailure)
            {
                failure = FromSqlFailure(linkedFailure, site);
                return false;
            }
            else
            {
                failure = Ace(3078, SqlMessages.NoInputTable(domainName), site);
                return false;
            }
        }
        else if (database.IsSystemTable(domainName, table))
        {
            // r-def-expr-sql/expr-domain-criteria-and-failures #287: DLookup('Name', 'MSysObjects') fails 3112.
            failure = Ace(3112, SqlMessages.NoReadPermission(domainName), site);
            return false;
        }

        // Fast path (Perf-7): look up compiled immutable ExpressionPrograms for standalone table-backed domain calls
        // before re-parsing ExpressionSyntax or re-binding via BoundSelect.BindDomainExpressions.
        bool canUseProgramCache = !isQuerySource
            && effectiveHostContext is null
            && !(criteriaText.Length > 0 && criteriaText.AsSpan().Trim().IsEmpty)
            && !exprText.AsSpan().Trim().IsEmpty;
        bool exprIsStar = exprText.AsSpan().Trim().SequenceEqual("*");
        if (exprIsStar && function != DomainFunction.DCount)
        {
            canUseProgramCache = false;
        }
        DomainProgramCacheKey programCacheKey = default;
        DomainProgramCache? dbCache = canUseProgramCache ? CacheFor(database) : null;
        if (canUseProgramCache && dbCache is not null)
        {
            programCacheKey = BuildProgramCacheKey(
                exprText,
                criteriaText,
                domainName,
                table!,
                database,
                effectiveContext,
                effectiveAnsi92Like,
                isCountStar: exprIsStar);
            if (dbCache.TryGet(programCacheKey, out CachedDomainProgram? cached) && cached is not null)
            {
                if (cached.BareColumnNativeType is byte bareType)
                {
                    if (!TryValidateDomainType(function, MapNativeTypeToDaoFieldType(bareType), exprText, cached.BareColumnName ?? exprText, site, out failure))
                    {
                        return false;
                    }
                }
                else if (cached.ExprFieldType is int staticType)
                {
                    if (!TryValidateDomainType(function, staticType, exprText, exprText, site, out failure))
                    {
                        return false;
                    }
                }

                RowReader? cachedReader = database.OpenRows(table!, out string? cachedStorageFail);
                if (cachedReader is null)
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", cachedStorageFail ?? "the table cannot be read");
                    return false;
                }
                cachedReader.QueryTextRoundTrip = true;
                using (cachedReader)
                {
                    return ScanTableAndAggregateCached(
                        database,
                        function,
                        exprIsStar,
                        cached,
                        cachedReader,
                        effectiveContext,
                        effectiveAnsi92Like,
                        site,
                        out result,
                        out isExtendedDateTime,
                        out failure);
                }
            }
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
                return EvaluateAggregateExpr(
                    database,
                    function,
                    exprText,
                    exprSyntax,
                    domainName,
                    criteriaText,
                    criteriaSyntax,
                    site,
                    out result,
                    out isExtendedDateTime,
                    out failure,
                    effectiveAnsi92Like,
                    effectiveHostContext);
            }

            if (isQuerySource)
            {
                return EvaluateQuerySource(
                    database,
                    function,
                    isCountStar,
                    exprText,
                    exprSyntax,
                    domainName,
                    criteriaText,
                    criteriaSyntax,
                    effectiveContext,
                    effectiveAnsi92Like,
                    site,
                    out result,
                    out isExtendedDateTime,
                    out failure,
                    effectiveHostContext);
            }

            if (!BoundSelect.BindDomainExpressions(
                table!,
                domainName,
                exprText,
                exprSyntax?.Root,
                criteriaText,
                criteriaSyntax?.Root,
                database,
                out BoundSelect.DomainPlan? plan,
                out SqlFailure? bindFail,
                effectiveHostContext,
                new BoundSelect.SqlBindContext(recursionDepth: t_domainDepth),
                effectiveAnsi92Like))
            {
                failure = FromSqlFailure(bindFail!, site);
                return false;
            }

            using (plan)
            {
                // Admit standalone subquery-free compiled ExpressionPrograms into per-database bounded cache (Perf-7, B-3).
                if (canUseProgramCache
                    && dbCache is not null
                    && plan!.Subqueries.Count == 0
                    && (plan.ExprProgram is null || (!plan.ExprProgram.UsesSubqueries && plan.ExprProgram.BoundHostFunctions.Count == 0))
                    && (plan.CriteriaProgram is null || (!plan.CriteriaProgram.UsesSubqueries && plan.CriteriaProgram.BoundHostFunctions.Count == 0)))
                {
                    ColumnDescriptor? bareColDesc = plan.ExprProgram?.BareField?.Column;
                    byte? bareNative = bareColDesc is not null ? BoundSelect.EffectiveType(bareColDesc) : null;
                    dbCache.Admit(
                        programCacheKey,
                        new CachedDomainProgram
                        {
                            ExprProgram = plan.ExprProgram,
                            CriteriaProgram = plan.CriteriaProgram,
                            ExprFieldType = plan.ExprFieldType,
                            ExprCoerceToText = plan.ExprCoerceToText,
                            BareColumnNativeType = bareNative,
                            BareColumnName = bareColDesc?.Name,
                            ExprIsBareGuid = bareNative == NativeTypes.Guid,
                            ExprIsDt2 = bareNative == NativeTypes.ExtendedDateTime || plan.ExprFieldType == 26,
                        });
                }

                // r-q52-ddl-make-domain/domain-null-empty-errors-dao-*, r-def-expr-sql/expr-domain-aggregate-values,
                // r-access-udf-context/domain-functions-complex-and-types-accdb (b2-domain-complex-types.a1.json):
                // Validate domain aggregate argument type ahead of scanning so 0-row domains fail consistently.
                if (plan!.ExprProgram?.BareField is { Column: { } bareCol })
                {
                    if (!TryValidateDomainType(function, MapNativeTypeToDaoFieldType(BoundSelect.EffectiveType(bareCol)), exprText, bareCol.Name, site, out failure))
                    {
                        return false;
                    }
                }
                else if (plan.ExprFieldType is int staticType)
                {
                    if (!TryValidateDomainType(function, staticType, exprText, exprText, site, out failure))
                    {
                        return false;
                    }
                }

                RowReader? reader = database.OpenRows(table!, out string? storageFail);
                if (reader is null)
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storageFail ?? "the table cannot be read");
                    return false;
                }
                reader.QueryTextRoundTrip = true;
                using (reader)
                {
                    return ScanTableAndAggregate(database, function, isCountStar, plan, reader, effectiveContext, effectiveAnsi92Like, site, out result, out isExtendedDateTime, out failure, effectiveHostContext);
                }
            }
        }
        finally
        {
            exprSyntax?.Dispose();
            criteriaSyntax?.Dispose();
        }
    }

    private static int MapNativeTypeToDaoFieldType(byte nativeType) =>
        nativeType switch
        {
            NativeTypes.Text => 10,
            NativeTypes.Guid => 15,
            NativeTypes.Currency => 5,
            NativeTypes.Numeric => 20,
            NativeTypes.Memo => 12,
            NativeTypes.Ole => 11,
            NativeTypes.ExtendedDateTime => 26,
            _ => 0,
        };

    private static bool TryValidateDomainType(
        DomainFunction function,
        int daoFieldType,
        string exprText,
        string label,
        int site,
        out ExpressionFailure? failure)
    {
        failure = null;
        if (daoFieldType == 10
            && function is DomainFunction.DSum or DomainFunction.DAvg)
        {
            failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
            return false;
        }
        if (daoFieldType == 15
            && function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
        {
            // evidence/r-q129-expr-funcs/domain-functions-core-{accdb,mdb} (ty_DStDev_CGuid..ty_DVarP_CGuid):
            // DStDev/DStDevP/DVar/DVarP over a GUID column fail ACE 3600 ("Aggregation expressions cannot use GUIDs.").
            failure = Ace(3600, "Aggregation expressions cannot use GUIDs.", site);
            return false;
        }
        if (daoFieldType == 15
            && function is DomainFunction.DSum or DomainFunction.DAvg)
        {
            // Arithmetic domain aggregates (DSum/DAvg) over GUID columns stay honestly refused.
            failure = ExpressionFailure.Open(
                ExpressionPhase.Evaluate,
                "NotModelled.DomainGuidAggregate",
                $"{function} over GUID '{label}' is not recorded");
            return false;
        }
        if (daoFieldType == 12
            && function is DomainFunction.DMin or DomainFunction.DMax
                or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
        {
            // evidence/r-access-udf-context/domain-functions-complex-and-types-accdb (calls 174, 178, 269, 273),
            // evidence/r-q129-expr-funcs/domain-functions-core-{accdb,mdb} (ty_DStDev_CMemo..ty_DVarP_CMemo):
            // DMin/DMax/DStDev/DStDevP/DVar/DVarP on a Memo field fail ACE 3115 in standalone DAO and ADO.
            failure = Ace(3115, $"Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument ({exprText.Trim()}).", site);
            return false;
        }
        if ((daoFieldType == 12 && function is DomainFunction.DSum or DomainFunction.DAvg)
            || (daoFieldType == 11 && function is DomainFunction.DSum or DomainFunction.DAvg or DomainFunction.DMin or DomainFunction.DMax
                or DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP))
        {
            // Unprobed Memo DSum/DAvg and OLE aggregates stay honestly refused.
            failure = ExpressionFailure.Open(
                ExpressionPhase.Evaluate,
                "NotModelled.DomainMemoAggregate",
                $"{function} over Memo/OLE '{label}' (ACE's domain-function error is not recorded)");
            return false;
        }
        if (daoFieldType == 26
            && function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
        {
            // evidence/r-q129-expr-funcs/domain-functions-core-accdb (ac_DStDev_CDt2..ac_DVarP_CDt2):
            // DStDev/DStDevP/DVar/DVarP over DATETIME2 fail ACE 3464 ("Data type mismatch in criteria expression.").
            failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
            return false;
        }
        if (daoFieldType == 26
            && function is DomainFunction.DSum or DomainFunction.DAvg)
        {
            // b2-domain-complex-types.a1.json seals DLookup/DMin/DMax/DCount/DFirst/DLast on DATETIME2;
            // DSum/DAvg remain unprobed and refuse honestly.
            failure = ExpressionFailure.Open(
                ExpressionPhase.Evaluate,
                "NotModelled.DomainExtendedDateTimeAggregate",
                $"{function} over DATETIME2 '{label}' is not recorded");
            return false;
        }
        return true;
    }

    private static bool EvaluateQuerySource(
        ISqlDatabase database,
        DomainFunction function,
        bool isCountStar,
        string exprText,
        ExpressionSyntax? exprSyntax,
        string domainName,
        string criteriaText,
        ExpressionSyntax? criteriaSyntax,
        ExpressionContext effectiveContext,
        bool effectiveAnsi92Like,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;

        using BoundSelect? plan = BoundSelect.BindDomainQuerySource(
            domainName,
            isCountStar,
            exprText,
            exprSyntax,
            criteriaText,
            criteriaSyntax,
            database,
            out SqlFailure? bindFail,
            ansi92Like: effectiveAnsi92Like,
            hostContext: hostContext,
            bindContext: new BoundSelect.SqlBindContext(recursionDepth: t_domainDepth));
        if (plan is null)
        {
            failure = FromSqlFailure(bindFail!, site);
            return false;
        }
        if (plan.Parameters.Count > 0)
        {
            failure = Ace(3061, SqlMessages.TooFewParameters(plan.Parameters.Count), site);
            return false;
        }

        bool staticTypeValid = plan.Columns.Count > 0
            && (plan.Columns[0].Origin != ColumnOrigin.Expression || plan.Columns[0].TypeRule == ColumnTypeRule.Bound);
        int colFieldType = !isCountStar && staticTypeValid ? (plan.Columns[0].FieldType ?? 0) : 0;
        if (!isCountStar && staticTypeValid && !TryValidateDomainType(function, colFieldType, exprText, exprText, site, out failure))
        {
            return false;
        }

        bool exprIsGuid = !isCountStar && colFieldType == 15;
        bool exprIsDt2 = !isCountStar && colFieldType == 26;

        using SelectCursor? cursor = SelectCursor.Open(plan, database, ResultKind.Snapshot, out SqlFailure? openFail);
        if (cursor is null)
        {
            failure = FromSqlFailure(openFail!, site);
            return false;
        }

        var acc = new DomainAccumulator(function, isCountStar, exprIsGuid, exprIsDt2, exprIsBareField: true, effectiveContext, site);
        try
        {
            while (!cursor.Eof)
            {
                if (isCountStar)
                {
                    if (!acc.AddCountStar(out failure))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!cursor.Read(0, out NativeVariant val, out SqlFailure? readFail))
                    {
                        failure = FromSqlFailure(readFail!, site);
                        return false;
                    }
                    if (!acc.AddValue(val, exprIsGuid, exprIsDt2, out bool done, out failure))
                    {
                        return false;
                    }
                    if (done)
                    {
                        return acc.FinalizeResult(out result, out isExtendedDateTime, out failure);
                    }
                }
                MoveOutcome mv = cursor.MoveNext();
                if (cursor.FetchFailure is { } fetchFail)
                {
                    failure = FromSqlFailure(fetchFail, site);
                    return false;
                }
                if (mv != MoveOutcome.Moved && !cursor.Eof)
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", $"saved-query domain scan stopped ({mv})");
                    return false;
                }
            }
            return acc.FinalizeResult(out result, out isExtendedDateTime, out failure);
        }
        finally
        {
            acc.Dispose();
        }
    }

    private static bool ScanTableAndAggregateCached(
        ISqlDatabase database,
        DomainFunction function,
        bool isCountStar,
        CachedDomainProgram cached,
        RowReader reader,
        ExpressionContext effectiveContext,
        bool effectiveAnsi92Like,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        var row = new DomainRow(reader, [], database, hostContext: null, effectiveAnsi92Like);

        using ExpressionEvaluator? critEval = cached.CriteriaProgram?.CreateEvaluator();
        using ExpressionEvaluator? exprEval = isCountStar ? null : cached.ExprProgram?.CreateEvaluator();

        bool cachedIsBareField = cached.ExprProgram?.BareField is not null;
        int? cachedTargetFieldType = !cachedIsBareField
            && function is DomainFunction.DMin or DomainFunction.DMax
            && (cached.ExprFieldType == 10 || cached.ExprCoerceToText)
                ? 10
                : null;
        var acc = new DomainAccumulator(function, isCountStar, cached.ExprIsBareGuid, cached.ExprIsDt2, cachedIsBareField, effectiveContext, site);
        try
        {
            for (RowId? rid = reader.Scan.Next(null); rid is { } r; rid = reader.Scan.Next(r))
            {
                reader.Position(r);
                if (critEval is not null)
                {
                    reader.QueryTextRoundTrip = false;
                    bool critOk;
                    try
                    {
                        critOk = critEval.Evaluate(row);
                    }
                    finally
                    {
                        reader.QueryTextRoundTrip = true;
                    }
                    if (!critOk)
                    {
                        failure = critEval.LastFailure! with { FromDomainFunction = true };
                        return false;
                    }
                    if (!TryIsTruthy(critEval.Value, effectiveContext, site, out bool match, out failure))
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
                    if (!acc.AddCountStar(out failure))
                    {
                        return false;
                    }
                    continue;
                }

                if (!exprEval!.Evaluate(row))
                {
                    failure = exprEval.LastFailure! with { FromDomainFunction = true };
                    return false;
                }
                bool valIsGuid = exprEval.ValueIsGuid || cached.ExprIsBareGuid;
                bool valIsDt2 = exprEval.ValueIsExtendedDateTime || cached.ExprIsDt2;
                NativeVariant coerced = default;
                NativeVariant evalVal = exprEval.Value;
                if (cachedTargetFieldType == 10
                    && evalVal.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty
                    && Execution.SelectProjectionCoercer.TryProjectValue(evalVal, 10, effectiveContext, SqlPhase.Read, out coerced, out _, valIsDt2))
                {
                    evalVal = coerced;
                }
                bool added;
                bool done;
                try
                {
                    added = acc.AddValue(evalVal, valIsGuid, valIsDt2, out done, out failure);
                }
                finally
                {
                    SelectValues.Clear(ref coerced);
                }
                if (!added)
                {
                    return false;
                }
                if (done)
                {
                    return acc.FinalizeResult(out result, out isExtendedDateTime, out failure);
                }
            }

            if (reader.Scan.LastFailure is { } storage)
            {
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storage.Predicate);
                return false;
            }

            return acc.FinalizeResult(out result, out isExtendedDateTime, out failure);
        }
        finally
        {
            acc.Dispose();
        }
    }

    private static bool ScanTableAndAggregate(
        ISqlDatabase database,
        DomainFunction function,
        bool isCountStar,
        BoundSelect.DomainPlan plan,
        RowReader reader,
        ExpressionContext effectiveContext,
        bool effectiveAnsi92Like,
        int site,
        out NativeVariant result,
        out bool isExtendedDateTime,
        out ExpressionFailure? failure,
        ExpressionHostContext? hostContext)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        var row = new DomainRow(reader, plan.Subqueries, database, hostContext, effectiveAnsi92Like);
        bool exprIsBareGuid = plan.ExprProgram?.BareField is { Column: { } guidCol }
            && BoundSelect.EffectiveType(guidCol) == NativeTypes.Guid;
        bool exprIsDt2 = (plan.ExprProgram?.BareField is { Column: { } dt2Col }
            && BoundSelect.EffectiveType(dt2Col) == NativeTypes.ExtendedDateTime)
            || plan.ExprFieldType == 26;

        bool exprIsBareField = plan.ExprProgram?.BareField is not null;
        int? exprTargetFieldType = !exprIsBareField
            && function is DomainFunction.DMin or DomainFunction.DMax
            && (plan.ExprFieldType == 10 || plan.ExprCoerceToText)
                ? 10
                : null;
        using ExpressionEvaluator? critEval = plan.CriteriaProgram?.CreateEvaluator();
        using ExpressionEvaluator? exprEval = isCountStar ? null : plan.ExprProgram?.CreateEvaluator();
        var acc = new DomainAccumulator(function, isCountStar, exprIsBareGuid, exprIsDt2, exprIsBareField, effectiveContext, site);
        try
        {
            for (RowId? rid = reader.Scan.Next(null); rid is { } r; rid = reader.Scan.Next(r))
            {
                reader.Position(r);
                if (critEval is not null)
                {
                    // r-q2-wire/feff-compare-copy #22: criteria reads raw stored Text without QueryTextRoundTrip,
                    // matching SelectCursor.TestWhereRaw so leading U+FEFF is not stripped during matching.
                    reader.QueryTextRoundTrip = false;
                    bool critOk;
                    try
                    {
                        critOk = critEval.Evaluate(row);
                    }
                    finally
                    {
                        reader.QueryTextRoundTrip = true;
                    }
                    if (!critOk)
                    {
                        failure = critEval.LastFailure! with { FromDomainFunction = true };
                        return false;
                    }
                    if (!TryIsTruthy(critEval.Value, effectiveContext, site, out bool match, out failure))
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
                    if (!acc.AddCountStar(out failure))
                    {
                        return false;
                    }
                    continue;
                }

                if (!exprEval!.Evaluate(row))
                {
                    failure = exprEval.LastFailure! with { FromDomainFunction = true };
                    return false;
                }
                bool valIsGuid = exprEval.ValueIsGuid || exprIsBareGuid;
                bool valIsDt2 = exprEval.ValueIsExtendedDateTime || exprIsDt2;
                NativeVariant coerced = default;
                NativeVariant evalVal = exprEval.Value;
                if (exprTargetFieldType == 10
                    && evalVal.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty
                    && Execution.SelectProjectionCoercer.TryProjectValue(evalVal, 10, effectiveContext, SqlPhase.Read, out coerced, out _, valIsDt2))
                {
                    evalVal = coerced;
                }
                bool added;
                bool done;
                try
                {
                    added = acc.AddValue(evalVal, valIsGuid, valIsDt2, out done, out failure);
                }
                finally
                {
                    SelectValues.Clear(ref coerced);
                }
                if (!added)
                {
                    return false;
                }
                if (done)
                {
                    return acc.FinalizeResult(out result, out isExtendedDateTime, out failure);
                }
            }

            if (reader.Scan.LastFailure is { } storage)
            {
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storage.Predicate);
                return false;
            }

            return acc.FinalizeResult(out result, out isExtendedDateTime, out failure);
        }
        finally
        {
            acc.Dispose();
        }
    }

    private struct DomainAccumulator(
        DomainFunction function,
        bool isCountStar,
        bool exprIsGuid,
        bool exprIsDt2,
        bool exprIsBareField,
        ExpressionContext context,
        int site) : IDisposable
    {
        private long _count;
        private double _sum;
        private double _sumSq;
        private bool _seen;
        private bool _bestIsGuid;
        private bool _bestIsDt2;
        private NativeVariant _best;

        public bool AddCountStar(out ExpressionFailure? failure)
        {
            _count++;
            failure = null;
            return true;
        }

        public bool AddValue(in NativeVariant val, bool valIsGuid, bool valIsDt2, out bool done, out ExpressionFailure? failure)
        {
            done = false;
            failure = null;
            bool isNull = val.Vt == (ushort)VarType.Null;

            switch (function)
            {
                case DomainFunction.DCount:
                    if (!isNull)
                    {
                        _count++;
                    }
                    return true;

                case DomainFunction.DLookup:
                case DomainFunction.DFirst:
                    // First matching row in scan/insertion order (even if expr evaluates to Null).
                    SelectValues.Clear(ref _best);
                    _best = SelectValues.Copy(val);
                    _bestIsGuid = valIsGuid;
                    _bestIsDt2 = valIsDt2;
                    _seen = true;
                    done = true;
                    return true;

                case DomainFunction.DLast:
                    SelectValues.Clear(ref _best);
                    _best = SelectValues.Copy(val);
                    _bestIsGuid = valIsGuid;
                    _bestIsDt2 = valIsDt2;
                    _seen = true;
                    return true;

                case DomainFunction.DSum:
                case DomainFunction.DAvg:
                case DomainFunction.DStDev:
                case DomainFunction.DStDevP:
                case DomainFunction.DVar:
                case DomainFunction.DVarP:
                    if (valIsDt2)
                    {
                        if (function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                        {
                            failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                            return false;
                        }
                        failure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.DomainExtendedDateTimeAggregate",
                            $"{function} over DATETIME2 values is not recorded");
                        return false;
                    }
                    if (isNull)
                    {
                        return true;
                    }
                    // evidence/r-q129-expr-funcs/domain-functions-core-{accdb,mdb} (ty_DStDevP_CCur, ty_DVarP_CCur, dec_DStDevP_*,
                    // dec_DVarP_*, ty_DStDev_CTxtNum..ty_DVarP_CTxtNum, ty_DStDev_CTxt..ty_DVarP_CTxt):
                    // DStDev/DStDevP/DVar/DVarP admit Currency, Decimal, BigInt, and numeric Text (via CDbl), failing 3464 on non-numeric Text.
                    bool allowNumericText = function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP;
                    if (!TryToDoubleForSum(val, allowNumericText, context, site, out double d))
                    {
                        failure = Ace(AceError.TypeMismatch, SqlMessages.DataTypeMismatch, site);
                        return false;
                    }
                    _sum += d;
                    if (function is DomainFunction.DStDev or DomainFunction.DStDevP or DomainFunction.DVar or DomainFunction.DVarP)
                    {
                        _sumSq += d * d;
                        if (double.IsInfinity(_sumSq))
                        {
                            failure = Ace(AceError.Overflow, SqlMessages.Overflow, site);
                            return false;
                        }
                    }
                    _count++;
                    if (double.IsInfinity(_sum))
                    {
                        failure = Ace(AceError.Overflow, SqlMessages.Overflow, site);
                        return false;
                    }
                    return true;

                case DomainFunction.DMin:
                case DomainFunction.DMax:
                    if (isNull)
                    {
                        return true;
                    }
                    if (exprIsBareField && !valIsGuid && !valIsDt2 && val.Vt == (ushort)VarType.Bstr && Bstrs.Chars(val.Pointer).IsEmpty)
                    {
                        // r-def-expr-sql/expr-domain-aggregate-values call 162: DMin('S', 'Dm') skips empty string "" and returns " pad ".
                        // b2-domain-complex-types.a1.json calls 159/254 C19-C20: DMin/DMax over all-"" rows return VT_NULL.
                        // Expression DMin (r-q126 m39: DMin("IIf(Id<=2, CLng, CTxt)", "TAll")) lets "" win and convert to VT_NULL at FinalizeResult.
                        return true;
                    }
                    if (!_seen)
                    {
                        _best = SelectValues.Copy(val);
                        _bestIsGuid = valIsGuid;
                        _bestIsDt2 = valIsDt2;
                        _seen = true;
                        return true;
                    }
                    int cmp = 0;
                    bool compared;
                    if (valIsDt2 || _bestIsDt2)
                    {
                        compared = valIsDt2 && _bestIsDt2 && RelationalOrder.TryCompareExtendedDateTime(val, _best, out cmp);
                    }
                    else if (valIsGuid || _bestIsGuid)
                    {
                        compared = valIsGuid && _bestIsGuid && RelationalOrder.TryCompareGuid(val, _best, out cmp);
                    }
                    else
                    {
                        compared = RelationalOrder.TryCompare(val, _best, context.DatabaseOrder, out cmp);
                    }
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
                        SelectValues.Clear(ref _best);
                        _best = SelectValues.Copy(val);
                        _bestIsGuid = valIsGuid;
                        _bestIsDt2 = valIsDt2;
                    }
                    return true;

                default:
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.DomainFunction", $"{function} is not modelled");
                    return false;
            }
        }

        public bool FinalizeResult(out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure)
        {
            result = default;
            isExtendedDateTime = false;
            failure = null;
            _ = isCountStar;
            _ = exprIsGuid;

            switch (function)
            {
                case DomainFunction.DCount:
                    return TryMakeDCountResult(_count, site, out result, out failure);

                case DomainFunction.DSum:
                    result = _count == 0 ? ScalarLiterals.Null : new NativeVariant { Vt = (ushort)VarType.R8, Double = _sum };
                    return true;

                case DomainFunction.DAvg:
                    result = _count == 0 ? ScalarLiterals.Null : new NativeVariant { Vt = (ushort)VarType.R8, Double = _sum / _count };
                    return true;

                case DomainFunction.DStDev:
                case DomainFunction.DStDevP:
                case DomainFunction.DVar:
                case DomainFunction.DVarP:
                    {
                        // r-def-expr-sql/expr-domain-aggregate-values calls 231..301;
                        // b2-domain-complex-types.a1.json calls 163/167/258/262 (Currency & Decimal DStDev/DVar):
                        // n == 0 -> Null; n == 1 -> Null for sample (DStDev/DVar), 0.0 for population (DStDevP/DVarP);
                        // single-pass Double recurrence matching SQL Var/VarP/StDev/StDevP.
                        if (_count == 0)
                        {
                            result = ScalarLiterals.Null;
                            return true;
                        }
                        bool sample = function is DomainFunction.DStDev or DomainFunction.DVar;
                        if (_count == 1)
                        {
                            result = sample ? ScalarLiterals.Null : new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 };
                            return true;
                        }
                        double n = _count;
                        double raw = (n * _sumSq) - (_sum * _sum);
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
                case DomainFunction.DLast:
                case DomainFunction.DMin:
                case DomainFunction.DMax:
                    if (!_seen)
                    {
                        result = ScalarLiterals.Null;
                        isExtendedDateTime = exprIsDt2;
                        return true;
                    }
                    if (!exprIsBareField
                        && function is DomainFunction.DMin or DomainFunction.DMax
                        && !_bestIsGuid
                        && !_bestIsDt2
                        && _best.Vt == (ushort)VarType.Bstr
                        && Bstrs.Chars(_best.Pointer).IsEmpty)
                    {
                        // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m39):
                        // DMin/DMax over a mixed Text expression whose winning extremum is "" returns VT_NULL.
                        SelectValues.Clear(ref _best);
                        result = ScalarLiterals.Null;
                        return true;
                    }
                    if (_bestIsGuid)
                    {
                        result = FormatDomainGuidResult(_best);
                        SelectValues.Clear(ref _best);
                    }
                    else
                    {
                        result = _best;
                        _best = default;
                    }
                    isExtendedDateTime = _bestIsDt2;
                    return true;

                default:
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.DomainFunction", $"{function} is not modelled");
                    return false;
            }
        }

        public void Dispose() => SelectValues.Clear(ref _best);
    }

    /// <summary>
    /// Formats a stored <c>"{guid {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}}"</c> BSTR as bare braced
    /// <c>"{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}"</c> for standalone DAO/ADO domain function output
    /// (<c>evidence/r-access-udf-context/domain-functions-complex-and-types-accdb</c> <c>b2-domain-complex-types.a1.json</c>
    /// calls 187, 191, 195, 203, 207, 282, 286, 290, 298, 302).
    /// </summary>
    private static NativeVariant FormatDomainGuidResult(in NativeVariant value)
    {
        if (value.Vt == (ushort)VarType.Bstr && value.Pointer != 0)
        {
            ReadOnlySpan<char> chars = Bstrs.Chars(value.Pointer);
            if (chars.Length >= 8
                && chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
                && chars[^1] == '}'
                && Guid.TryParse(chars[6..^1], out Guid g))
            {
                string bare = "{" + g.ToString("D").ToUpperInvariant() + "}";
                nint bstr = Bstrs.FromUnits(bare.Length, bare, static (dest, str) => str.AsSpan().CopyTo(dest));
                return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            }
        }
        return SelectValues.Copy(value);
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
        bool effectiveAnsi92Like,
        ExpressionHostContext? hostContext)
    {
        result = default;
        isExtendedDateTime = false;
        failure = null;
        if (function != DomainFunction.DLookup)
        {
            // evidence/r-q129-expr-funcs/domain-functions-core-{accdb,mdb} (agg_dfirst, agg_dlast, agg_dsum, agg_dcount, agg_dstdev):
            // aggregate expressions inside non-DLookup domain functions fail ACE 3095 ("Cannot have aggregate function in expression (<SqlAgg>(<expr>)).").
            string sqlAgg = function switch
            {
                DomainFunction.DCount => "Count",
                DomainFunction.DSum => "Sum",
                DomainFunction.DAvg => "Avg",
                DomainFunction.DMin => "Min",
                DomainFunction.DMax => "Max",
                DomainFunction.DFirst => "First",
                DomainFunction.DLast => "Last",
                DomainFunction.DStDev => "StDev",
                DomainFunction.DStDevP => "StDevP",
                DomainFunction.DVar => "Var",
                DomainFunction.DVarP => "VarP",
                _ => function.ToString(),
            };
            failure = Ace(3095, $"Cannot have aggregate function in expression ({sqlAgg}({exprText.Trim()})).", site);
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
            ansi92Like: effectiveAnsi92Like,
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
        bool colIsGuid = plan.Columns.Count > 0 && plan.Columns[0].FieldType == 15;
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
        result = colIsGuid ? FormatDomainGuidResult(v) : SelectValues.Copy(v);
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

    private static bool TryToDoubleForSum(in NativeVariant value, bool allowNumericText, ExpressionContext context, int site, out double result)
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
        if (allowNumericText && value.Vt == (ushort)VarType.Bstr)
        {
            ScalarOutcome conv = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CDbl, site, OperandContract.Expression), value, context);
            if (conv.Succeeded && conv.Value.Vt == (ushort)VarType.R8)
            {
                result = conv.Value.Double;
                return true;
            }
            conv.Clear();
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

    private sealed class DomainRow(
        RowReader reader,
        List<BoundSubquery> subqueries,
        ISqlDatabase database,
        ExpressionHostContext? hostContext,
        bool ansi92Like) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot) => ScalarLiterals.Null;

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
            CalcDb.Sql.Execution.SubqueryApplyOp.EvaluateSubquery(subqueries[subqueryId], this, [], database, leftOperand, out result, out failure);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out failure, hostContext, ansi92Like);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out isExtendedDateTime, out failure, hostContext, ansi92Like);
    }
}
