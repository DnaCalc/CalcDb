using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Open-time validation, BigInt parameter admissibility, unsupported collation classification, and covering-scan
/// eligibility checks extracted from <see cref="SelectCursor"/> (Wave R8).
/// </summary>
internal static class SelectOpenValidator
{
    internal static bool CheckOwnerAccessAndParametersFailure(BoundSelect plan, out SqlFailure? failure)
    {
        if (plan.WithOwnerAccess && !plan.IsCrosstab)
        {
            // evidence/r-q-expr-sql/act-owneraccess-routes (#13..#63 ACCDB, #153..#203 MDB), r-sql-2-3/act-owneraccess,
            // and evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1 calls 116-117, 122-123):
            // plain single-table (or FROM-less) SELECT ... [ORDER BY ...] WITH OWNERACCESS OPTION is recorded.
            bool plainOwnerAccess = !plan.IsUnion
                && plan.Sources.Count <= 1
                && plan.Sources.All(static s => s.Subquery is null)
                && plan.Predicate == SelectPredicate.All
                && plan.Top is null
                && plan.Parameters.Count == 0
                && plan.Where is null
                && plan.Keys.Count == 0
                && plan.Aggregates.Count == 0
                && plan.Having is null;
            if (!plainOwnerAccess)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.WithOwnerAccessOption", "WITH OWNERACCESS OPTION on a query with clauses beyond plain single-table SELECT [ORDER BY]");
                return false;
            }
        }
        if (plan.ParametersFailure is not null)
        {
            if (plan.ParametersFailure.Number == 3060)
            {
                // r-sql-1/b-parameters call 51: opening a query that declares one parameter with two types fails 3060.
                failure = plan.ParametersFailure with { Phase = SqlPhase.Open };
                return false;
            }
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.ParameterDeclarations", $"an open of a statement with deferred parameter failure {plan.ParametersFailure.Number}");
            return false;
        }
        failure = null;
        return true;
    }

    internal static bool CheckBigIntParameters(BoundSelect plan, out SqlFailure? failure)
    {
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (plan.Parameters[i].DaoType == 19)
            {
                // evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb, bi-params-ado-cmd-accdb:
                // ACE 16.0.20625.20044 evaluates non-Null BigInt parameters as 0 during query execution; refuse unrecorded shapes explicitly.
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.BigIntParameterExecution", $"executing a SELECT with bound BigInt parameter '{plan.Parameters[i].Name}' (ACE 16.0.20625.20044 evaluates non-Null BigInt parameters as 0)");
                return false;
            }
        }
        failure = null;
        return true;
    }

    /// <summary>
    /// Admits the three sealed ACE 16 saved-DAO snapshot SELECT shapes with declared <c>BigInt</c> (<c>DaoType == 19</c>)
    /// parameters and refuses every unrecorded neighbouring route, cursor type, predicate, projection, or parameter value
    /// by name (<c>NotModelled.BigIntParameterExecution</c>):
    /// <list type="bullet">
    ///   <item>Projection-only single BigInt param (<c>QBiProj</c>, <c>evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback</c> <c>121853796c.a1</c> #62): non-Null <c>VT_I8</c> evaluates as <c>VT_I8 0</c>.</item>
    ///   <item>Single-table <c>WHERE &lt;BigIntCol&gt; = p</c> (<c>QBi</c> <c>121853796c.a1</c> #45/#51, <c>QBiSel</c> <c>evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c> <c>20a9cbf2ff.a2</c> #49..#137): non-Null <c>VT_I8</c> evaluates as <c>VT_I8 0</c> (preserving <c>VarType(p) = 20</c>, <c>TypeName(p) = "LongLong"</c>), <c>VT_NULL</c> stays <c>VT_NULL</c> (0 rows).</item>
    ///   <item>Single-table <c>WHERE &lt;BigIntCol&gt; BETWEEN pLo AND pHi</c> (<c>QBiRange</c> <c>20a9cbf2ff.a2</c> #169): recorded bounds <c>(2147483647, 9223372036854775807)</c> open empty (<c>EOF = -1</c>) with bound column metadata.</item>
    /// </list>
    /// </summary>
    internal static bool TryBindRecordedBigIntParameters(
        BoundSelect plan,
        ResultKind kind,
        bool derived,
        bool isDerivedTable,
        bool allowRecordedDaoBigIntParameters,
        IReadOnlyList<NativeVariant?>? parameters,
        out NativeVariant[]? overriddenValues,
        out bool forceEmptyRows,
        out SqlFailure? failure)
    {
        overriddenValues = null;
        forceEmptyRows = false;
        failure = null;
        int firstBigInt = -1;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (plan.Parameters[i].DaoType == 19)
            {
                firstBigInt = i;
                break;
            }
        }
        if (firstBigInt < 0)
        {
            return true;
        }
        SqlFailure Refuse(string detail) =>
            SqlFailure.Open(SqlPhase.Open, "NotModelled.BigIntParameterExecution", $"executing a SELECT with bound BigInt parameter '{plan.Parameters[firstBigInt].Name}': {detail}");

        if (!allowRecordedDaoBigIntParameters || kind != ResultKind.Snapshot || derived || isDerivedTable)
        {
            failure = Refuse("only saved ACCDB DAO QueryDef.OpenRecordset(dbOpenSnapshot, 0) is recorded (r-q79-ready-gate/querydef-bigint-dt2-sql-readback, r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb)");
            return false;
        }
        if (plan.IsUnion
            || plan.IsCrosstab
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.Sources[0].Table is null
            || plan.Predicate != SelectPredicate.All
            || plan.Top is not null
            || plan.Grouped
            || plan.Keys.Count > 0
            || plan.Aggregates.Count > 0
            || plan.Having is not null
            || plan.Subqueries.Count > 0
            || plan.ComplexExpansions.Count > 0
            || plan.WithOwnerAccess)
        {
            failure = Refuse("only plain single-table SELECT is recorded");
            return false;
        }
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (!plan.Parameters[i].Declared || plan.Parameters[i].DaoType != 19)
            {
                failure = Refuse("mixed BigInt and non-BigInt or undeclared parameters on SELECT are not recorded");
                return false;
            }
        }
        int paramEnd = BoundSelect.ParameterSlot0 + plan.Parameters.Count;
        for (int i = 0; i < plan.Order.Count; i++)
        {
            if (plan.Order[i].Program.UsesSlotInRange(BoundSelect.ParameterSlot0, paramEnd))
            {
                failure = Refuse("ORDER BY referencing a BigInt parameter is not recorded");
                return false;
            }
        }

        SourceSlot source = plan.Sources[0];
        if (plan.Parameters.Count == 1)
        {
            QueryParameter p0 = plan.Parameters[0];
            NativeVariant raw0 = parameters![0]!.Value;
            if (plan.Where is null)
            {
                // QBiProj (121853796c.a1 #62): non-Null VT_I8, base columns + bare parameter projection.
                if (raw0.Vt != (ushort)VarType.I8)
                {
                    failure = Refuse($"WHERE-less BigInt parameter with variant type {(VarType)raw0.Vt} is not recorded");
                    return false;
                }
                bool projectsParam = false;
                for (int i = 0; i < plan.Columns.Count; i++)
                {
                    ResultColumn col = plan.Columns[i];
                    if (col.Origin == ColumnOrigin.Parameter && col.Program.BareSlot == BoundSelect.ParameterSlot0)
                    {
                        projectsParam = true;
                        continue;
                    }
                    if (col.Origin != ColumnOrigin.BaseColumn)
                    {
                        failure = Refuse($"projection column '{col.Name}' on WHERE-less BigInt SELECT is not recorded");
                        return false;
                    }
                }
                if (!projectsParam)
                {
                    failure = Refuse("WHERE-less BigInt SELECT that does not project the BigInt parameter is not recorded");
                    return false;
                }
                overriddenValues = [new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 }];
                return true;
            }

            // QBi (121853796c.a1 #45/#51) & QBiSel (20a9cbf2ff.a2 #49..#137):
            // WHERE <BigIntCol> = p; base columns + bare p + VarType(p) + TypeName(p); VT_I8 -> 0, VT_NULL -> Null.
            if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { } eqLeft, Right: { } eqRight }
                || !IsBigIntSourceColumn(source, eqLeft)
                || !IsParameterName(eqRight, p0))
            {
                failure = Refuse("only simple single-predicate WHERE <BigIntCol> = <param> is recorded for a single BigInt parameter");
                return false;
            }
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                ResultColumn col = plan.Columns[i];
                bool ok = col.Origin == ColumnOrigin.BaseColumn
                    || (col.Origin == ColumnOrigin.Parameter && col.Program.BareSlot == BoundSelect.ParameterSlot0)
                    || (col.Origin == ColumnOrigin.Expression && IsVarTypeOrTypeNameOfParam(col.Root, p0));
                if (!ok)
                {
                    failure = Refuse($"projection column '{col.Name}' on BigInt equality SELECT is not recorded");
                    return false;
                }
            }
            if (raw0.Vt == (ushort)VarType.I8)
            {
                overriddenValues = [new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 }];
                return true;
            }
            if (raw0.Vt == (ushort)VarType.Null)
            {
                overriddenValues = [ScalarLiterals.Null];
                return true;
            }
            failure = Refuse($"BigInt parameter with variant type {(VarType)raw0.Vt} is not recorded");
            return false;
        }

        if (plan.Parameters.Count == 2 && plan.Where is not null)
        {
            // QBiRange (20a9cbf2ff.a2 #169): WHERE <BigIntCol> BETWEEN pLo AND pHi with 0 < pLo <= pHi -> empty snapshot.
            QueryParameter pLo = plan.Parameters[0];
            QueryParameter pHi = plan.Parameters[1];
            if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Between, Negated: false, Left: { } bwLeft, Items.Count: 2 } bw
                || !IsBigIntSourceColumn(source, bwLeft)
                || !IsParameterName(bw.Items[0], pLo)
                || !IsParameterName(bw.Items[1], pHi))
            {
                failure = Refuse("only WHERE <BigIntCol> BETWEEN <pLo> AND <pHi> is recorded for two BigInt parameters");
                return false;
            }
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                if (plan.Columns[i].Origin != ColumnOrigin.BaseColumn)
                {
                    failure = Refuse($"non-base projection column '{plan.Columns[i].Name}' on BigInt BETWEEN SELECT is not recorded");
                    return false;
                }
            }
            NativeVariant rawLo = parameters![0]!.Value;
            NativeVariant rawHi = parameters![1]!.Value;
            if (rawLo.Vt != (ushort)VarType.I8 || rawHi.Vt != (ushort)VarType.I8 || rawLo.Int64 != int.MaxValue || rawHi.Int64 != long.MaxValue)
            {
                failure = Refuse($"BigInt BETWEEN parameter bounds ({(VarType)rawLo.Vt}:{rawLo.Int64}, {(VarType)rawHi.Vt}:{rawHi.Int64}) outside recorded (2147483647, 9223372036854775807) are not recorded");
                return false;
            }
            overriddenValues =
            [
                new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 },
                new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 },
            ];
            forceEmptyRows = true;
            return true;
        }

        failure = Refuse($"SELECT with {plan.Parameters.Count} BigInt parameters is not recorded");
        return false;
    }

    internal static bool IsBigIntSourceColumn(SourceSlot source, SyntaxNode node)
    {
        if (node.Kind != SyntaxKind.Name || node.Text is not { Length: > 0 } text)
        {
            return false;
        }
        string colName = text;
        int dot = text.LastIndexOf('.');
        if (dot >= 0)
        {
            string qualifier = text[..dot];
            if (!string.Equals(qualifier, source.TableName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(qualifier, source.ScopeName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            colName = text[(dot + 1)..];
        }
        return source.Column(colName) is { TypeCode: NativeTypes.BigInt };
    }

    internal static bool IsParameterName(SyntaxNode node, QueryParameter parameter) =>
        node.Kind == SyntaxKind.Name && node.Text is { Length: > 0 } text && parameter.Is(text);

    internal static bool IsVarTypeOrTypeNameOfParam(SyntaxNode? root, QueryParameter parameter) =>
        root is { Kind: SyntaxKind.Call, Bracketed: false, RawText: null, Text: { Length: > 0 } fn, Items.Count: 1 }
        && (fn.Equals("VarType", StringComparison.OrdinalIgnoreCase) || fn.Equals("TypeName", StringComparison.OrdinalIgnoreCase))
        && IsParameterName(root.Items[0], parameter);

    internal static bool TryClassifyUnsupportedLang9999OrderBy(BoundSelect plan, out bool allAscendingBare)
    {
        bool found = false;
        allAscendingBare = true;
        for (int i = 0; i < plan.Order.Count; i++)
        {
            OrderKey ord = plan.Order[i];
            if (ord.Program.BareField?.Column is { TypeCode: NativeTypes.Text, TextSort: { Identifier: LocaleTextKeys.UnsupportedLang9999Id, Reserved: 0, Version: 0 } })
            {
                found = true;
                if (ord.Descending)
                {
                    allAscendingBare = false;
                }
            }
        }
        return found;
    }

    internal static PhysicalPlanNode? FindLeafNode(PhysicalPlanNode node)
    {
        PhysicalPlanNode current = node;
        while (!current.Children.IsDefaultOrEmpty)
        {
            if (current.Children.Length != 1)
            {
                return null;
            }
            current = current.Children[0];
        }
        return current;
    }

    internal static bool CanExecuteLiveCoveringScan(BoundSelect plan, PhysicalPlanNode root, ISqlDatabase database)
    {
        if (plan.HavingPreFilter is not null || !PhysicalPlanBuilder.IsFamily1PlanTree(root))
        {
            return false;
        }
        PhysicalPlanNode? leaf = FindLeafNode(root);
        if (leaf is not { Kind: PhysicalOperatorKind.CoveringIndexScan, PhysicalIndexNumber: int idxNum }
            || leaf.Contract.Provenance.RequiresBaseRowIds)
        {
            return false;
        }
        TableDefinition table = plan.Sources[0].Table;
        if (idxNum < 0 || idxNum >= table.PhysicalIndexes.Count)
        {
            return false;
        }
        PhysicalIndex pi = table.PhysicalIndexes[idxNum];
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (pi.IgnoreNulls(idxRules) || !CatalogStatisticsProvider.IsLosslessCoveringIndex(table, pi))
        {
            return false;
        }

        // If ORDER BY is present, require sort elimination AND guarantee zero tie-order ambiguity
        // (either unique index, or every projected column is part of the ORDER BY key prefix).
        if (plan.Order.Count > 0)
        {
            if (!root.SortEliminated && !leaf.SortEliminated)
            {
                return false;
            }
            if (!pi.Unique(idxRules))
            {
                var orderPhys = new HashSet<int>();
                for (int i = 0; i < plan.Order.Count; i++)
                {
                    if (plan.Order[i].Program.BareField is { Source: 0, Column: var oc })
                    {
                        orderPhys.Add(oc.PhysicalNumber);
                    }
                }
                for (int i = 0; i < plan.ColumnList.Count; i++)
                {
                    ResultColumn rc = plan.ColumnList[i];
                    if (rc.Program.IsConstant)
                    {
                        continue;
                    }
                    if (rc.Origin != ColumnOrigin.BaseColumn
                        || rc.SourceColumn is not { Column: var col }
                        || !orderPhys.Contains(col.PhysicalNumber))
                    {
                        return false;
                    }
                }
            }
        }

        // Every projected column must be either a pure constant or a bare lossless column present in `pi`.
        var indexCols = new HashSet<int>(pi.Columns.Count);
        for (int i = 0; i < pi.Columns.Count; i++)
        {
            indexCols.Add(pi.Columns[i].PhysicalNumber);
        }
        for (int i = 0; i < plan.ColumnList.Count; i++)
        {
            ResultColumn rc = plan.ColumnList[i];
            if (rc.ConditionalPlan is not null || rc.Program.UsesSubqueries || rc.Program.UsesDomainFunctions || rc.Program.HasVolatileOrHostCall)
            {
                return false;
            }
            if (rc.Program.IsConstant)
            {
                // Gate 4 M-1: only admit statically PureTotal constants into covering scans so fallible constant
                // expressions (e.g. `SELECT OrderId, 1 / 0 FROM Orders`) preserve ACE EXPR-STAGE read-time errors!
                if (rc.Root is not null
                    && (rc.Root.Kind == SyntaxKind.Literal
                        || SemanticContractClassifier.ClassifySyntax(rc.Root, plan.Sources, parameters: plan.Parameters) == EffectClass.PureTotal))
                {
                    continue;
                }
                return false;
            }
            if (rc.Origin != ColumnOrigin.BaseColumn
                || rc.SourceColumn is not { Column: var col }
                || !indexCols.Contains(col.PhysicalNumber)
                || !CatalogStatisticsProvider.IsLosslessCoveringColumn(col))
            {
                return false;
            }
        }

        // If WHERE is present, every conjunct must be completely satisfied by `leaf.SeekBounds` with no residual!
        if (plan.Where is not null)
        {
            if (leaf.SeekBounds.IsDefaultOrEmpty
                || leaf.Contract.Effect != EffectClass.PureTotal
                || plan.Syntax.Where?.Syntax.Root is not { } whereRoot)
            {
                return false;
            }
            var conjuncts = new List<SyntaxNode>(4);
            LogicalPlanBuilder.FlattenAnd(whereRoot, conjuncts);
            if (conjuncts.Count == 0)
            {
                return false;
            }
            int expectedBounds = 0;
            for (int i = 0; i < conjuncts.Count; i++)
            {
                SyntaxNode c = conjuncts[i];
                if (c.Kind == SyntaxKind.Between && !c.Negated)
                {
                    expectedBounds += 2;
                }
                else if (c.Kind == SyntaxKind.Binary
                    && c.Operation is ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
                {
                    expectedBounds += 1;
                }
                else
                {
                    return false;
                }
            }
            if (leaf.SeekBounds.Length != expectedBounds)
            {
                return false;
            }
            // Exclude float columns in covering WHERE (float -0.0/+0.0 & NaN require exact residual check).
            for (int i = 0; i < leaf.SeekBounds.Length; i++)
            {
                ColumnDescriptor? bCol = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, leaf.SeekBounds[i].ColumnPhysicalNumber);
                if (bCol is null || bCol.TypeCode is NativeTypes.Single or NativeTypes.Double or NativeTypes.Text or NativeTypes.Guid)
                {
                    return false;
                }
            }
        }

        _ = database;
        return true;
    }
}
