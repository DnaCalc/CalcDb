using System.Collections.Immutable;
using System.Text;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>
/// Lossless lowering from <see cref="BoundSelect"/> to the immutable <see cref="LogicalPlan"/> IR with
/// per-node <see cref="SemanticContract"/> annotations (Book v1.3 I-11, II-11 §§3, 32–34, W-14 Phase 1).
/// </summary>
public static class LogicalPlanBuilder
{
    public static LogicalPlan Build(
        BoundSelect bound,
        ISqlDatabase? database = null,
        ResultKind cursorKind = ResultKind.Snapshot)
    {
        ArgumentNullException.ThrowIfNull(bound);
        int nextId = 1;
        LogicalNode root = LowerSelect(bound, database, cursorKind, ref nextId);
        return new LogicalPlan(root, bound, cursorKind, nextId);
    }

    internal static LogicalNode LowerSelect(
        BoundSelect bound,
        ISqlDatabase? database,
        ResultKind cursorKind,
        ref int nextId)
    {
        SemanticContract rootContract = SemanticContractClassifier.ClassifySelect(bound, cursorKind);

        // 1. UNION / UNION ALL
        if (bound.IsUnion && bound.Arms is { Count: > 0 } arms)
        {
            var armNodes = ImmutableArray.CreateBuilder<LogicalNode>(arms.Count);
            for (int i = 0; i < arms.Count; i++)
            {
                armNodes.Add(LowerSelect(arms[i], database, ResultKind.Snapshot, ref nextId));
            }
            ImmutableArray<bool> armAll = [.. bound.ArmAll];
            ImmutableArray<BoundSelect> armBounds = [.. arms];
            LogicalNode node = new LogicalSetOp(
                NodeId: nextId++,
                Contract: rootContract with { Order = OrderRequirement.Any, Provenance = ProvenanceRequirement.None },
                Arms: armNodes.ToImmutable(),
                ArmIsUnionAll: armAll,
                ArmBoundSelects: armBounds);

            if (bound.Order.Count > 0)
            {
                node = WrapSort(node, bound, rootContract, ref nextId);
            }
            if (bound.Top is { } top)
            {
                node = WrapTop(node, bound, top, rootContract, ref nextId);
            }
            return node;
        }

        // 2. FROM clause (base scan, derived table, join tree, cross product, or no-FROM Values)
        // Propagate order-sensitive aggregate requirement down into the join tree so CanReorderJoins is false!
        LogicalNode current = LowerFromClause(bound, database, rootContract, ref nextId);

        // 3. Embedded subqueries attached to WHERE / SELECT / HAVING
        if (bound.Subqueries.Count > 0)
        {
            Dictionary<SelectSyntax, (bool IsTopLevelWhereConjunct, bool IsNegated, EffectClass OuterLhsEffect)> whereSubqueryInfo =
                AnalyzeTopLevelWhereSubqueries(bound);

            for (int i = 0; i < bound.Subqueries.Count; i++)
            {
                BoundSubquery sub = bound.Subqueries[i];
                LogicalNode subPlan = LowerSelect(sub.Plan, database, ResultKind.Snapshot, ref nextId);
                var outerSlots = ImmutableHashSet.CreateBuilder<int>();
                for (int o = 0; o < sub.OuterBindings.Count; o++)
                {
                    foreach (ColumnBinding cb in sub.OuterBindings[o].Expression.Fields)
                    {
                        outerSlots.Add(cb.Source);
                    }
                }

                bool isTopWhereConjunct = false;
                bool isNegated = sub.Kind == SubqueryKind.NotIn;
                EffectClass outerLhsEffect = EffectClass.PureTotal;
                if (whereSubqueryInfo.TryGetValue(sub.Plan.Syntax, out var info))
                {
                    isTopWhereConjunct = info.IsTopLevelWhereConjunct;
                    isNegated = info.IsNegated;
                    outerLhsEffect = info.OuterLhsEffect;
                }

                EffectClass applyEffect = SemanticContract.Combine(
                    SemanticContract.Combine(current.Contract.Effect, subPlan.Contract.Effect),
                    outerLhsEffect);
                current = new LogicalSubqueryApply(
                    NodeId: nextId++,
                    Contract: new SemanticContract(
                        Order: current.Contract.Order,
                        Effect: applyEffect,
                        Provenance: rootContract.Provenance,
                        NullRejectedSlots: ImmutableHashSet<int>.Empty),
                    Child: current,
                    SubqueryPlan: subPlan,
                    SubqueryBoundSelect: sub.Plan,
                    SubqueryIndex: i,
                    SubqueryKindName: sub.Kind.ToString(),
                    IsCorrelated: sub.OuterBindings.Count > 0,
                    CorrelatedOuterSlots: outerSlots.ToImmutable(),
                    IsTopLevelWhereConjunct: isTopWhereConjunct,
                    IsNegated: isNegated,
                    OuterLhsEffect: outerLhsEffect);
            }
        }

        // 4. WHERE filter (CNF-split conjuncts)
        if (bound.Where is not null)
        {
            ImmutableArray<LogicalPredicate> wherePreds = ExtractPredicates(bound.Where, bound.Syntax.Where?.Syntax.Root, bound.Sources, bound.Parameters);
            EffectClass whereEffect = CombinePredicateEffects(wherePreds, SemanticContractClassifier.ClassifyExpression(bound.Where, bound.Syntax.Where?.Syntax.Root, bound.Sources, parameters: bound.Parameters));
            current = new LogicalFilter(
                NodeId: nextId++,
                Contract: new SemanticContract(
                    Order: current.Contract.Order,
                    Effect: SemanticContract.Combine(current.Contract.Effect, whereEffect),
                    Provenance: rootContract.Provenance,
                    NullRejectedSlots: rootContract.NullRejectedSlots),
                Child: current,
                Predicates: wherePreds,
                IsHaving: false);
        }

        // 4b. Pre-aggregation HAVING filter (HAVING without GROUP BY field conjuncts)
        if (bound.HavingPreFilter is not null)
        {
            ImmutableArray<LogicalPredicate> havingPrePreds = ExtractPredicates(bound.HavingPreFilter, bound.HavingPreFilterSyntax, bound.Sources, bound.Parameters);
            EffectClass havingPreEffect = CombinePredicateEffects(havingPrePreds, SemanticContractClassifier.ClassifyExpression(bound.HavingPreFilter, bound.HavingPreFilterSyntax, bound.Sources, parameters: bound.Parameters));
            current = new LogicalFilter(
                NodeId: nextId++,
                Contract: new SemanticContract(
                    Order: current.Contract.Order,
                    Effect: SemanticContract.Combine(current.Contract.Effect, havingPreEffect),
                    Provenance: rootContract.Provenance,
                    NullRejectedSlots: rootContract.NullRejectedSlots),
                Child: current,
                Predicates: havingPrePreds,
                IsHaving: false,
                IsHavingPreFilter: true);
        }

        // 5. GROUP BY / Aggregates + HAVING
        if (bound.Grouped)
        {
            var groupKeys = ImmutableArray.CreateBuilder<string>(bound.Keys.Count);
            EffectClass aggEffect = current.Contract.Effect;
            for (int i = 0; i < bound.Keys.Count; i++)
            {
                string keyText = i < bound.Syntax.GroupBy.Count
                    ? bound.Syntax.Source[bound.Syntax.GroupBy[i].Start..bound.Syntax.GroupBy[i].End].Trim()
                    : $"key#{i}";
                groupKeys.Add(keyText);
                SyntaxNode? keyRoot = i < bound.Syntax.GroupBy.Count ? bound.Syntax.GroupBy[i].Syntax.Root : null;
                aggEffect = SemanticContract.Combine(aggEffect, SemanticContractClassifier.ClassifyExpression(bound.Keys[i], keyRoot, bound.Sources, parameters: bound.Parameters));
            }

            var aggItems = ImmutableArray.CreateBuilder<LogicalAggregateItem>(bound.Aggregates.Count);
            bool anyOrderSensitive = false;
            for (int i = 0; i < bound.Aggregates.Count; i++)
            {
                AggregateSpec agg = bound.Aggregates[i];
                bool orderSens = SemanticContractClassifier.IsOrderSensitiveAggregate(agg);
                anyOrderSensitive |= orderSens;
                EffectClass itemEff = agg.Argument is not null
                    ? SemanticContractClassifier.ClassifyExpression(agg.Argument, agg.Node, bound.Sources, parameters: bound.Parameters)
                    : EffectClass.PureTotal;
                aggEffect = SemanticContract.Combine(aggEffect, itemEff);
                ImmutableHashSet<LogicalColumnRef> cols = agg.Argument is not null
                    ? CollectBoundColumns(agg.Argument, bound.Sources)
                    : ImmutableHashSet<LogicalColumnRef>.Empty;
                int srcSlot = agg.Argument?.BareField is { } bf ? bf.Source : -1;
                int srcPhys = agg.SourceColumn?.PhysicalNumber ?? (agg.Argument?.BareField is { } bf2 ? bf2.Column.PhysicalNumber : -1);
                string argText = agg.Kind == AggregateKind.CountRows
                    ? "*"
                    : FormatSyntaxBrief(agg.Node);
                aggItems.Add(new LogicalAggregateItem(i, agg.Kind.ToString(), argText, orderSens, itemEff, cols, srcSlot, srcPhys));
            }

            OrderRequirement aggOrder = anyOrderSensitive
                ? new OrderRequirement(OrderRequirementKind.ExactStorageOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty, HasOrderSensitiveAggregate: true)
                : OrderRequirement.Any;

            current = new LogicalAggregate(
                NodeId: nextId++,
                Contract: new SemanticContract(
                    Order: aggOrder,
                    Effect: aggEffect,
                    Provenance: ProvenanceRequirement.None,
                    NullRejectedSlots: ImmutableHashSet<int>.Empty,
                    TieOrder: rootContract.TieOrder,
                    RepresentativeSpelling: rootContract.RepresentativeSpelling),
                Child: current,
                GroupKeyTexts: groupKeys.ToImmutable(),
                Aggregates: aggItems.ToImmutable(),
                HasExplicitGroupBy: bound.HasGroupBy);

            if (bound.Having is not null)
            {
                ImmutableArray<LogicalPredicate> havingPreds = ExtractPredicates(bound.Having, bound.Syntax.Having?.Syntax.Root, bound.Sources, bound.Parameters);
                EffectClass havingEff = CombinePredicateEffects(havingPreds, SemanticContractClassifier.ClassifyExpression(bound.Having, bound.Syntax.Having?.Syntax.Root, bound.Sources, parameters: bound.Parameters));
                current = new LogicalFilter(
                    NodeId: nextId++,
                    Contract: new SemanticContract(
                        Order: current.Contract.Order,
                        Effect: SemanticContract.Combine(current.Contract.Effect, havingEff),
                        Provenance: ProvenanceRequirement.None,
                        NullRejectedSlots: ImmutableHashSet<int>.Empty,
                        TieOrder: rootContract.TieOrder,
                        RepresentativeSpelling: rootContract.RepresentativeSpelling),
                    Child: current,
                    Predicates: havingPreds,
                    IsHaving: true);
            }
        }

        // 6. TRANSFORM ... PIVOT Crosstab
        if (bound.IsCrosstab && bound.Crosstab is { } xt)
        {
            current = new LogicalCrosstab(
                NodeId: nextId++,
                Contract: new SemanticContract(
                    Order: OrderRequirement.Any,
                    Effect: SemanticContract.Combine(current.Contract.Effect, rootContract.Effect),
                    Provenance: ProvenanceRequirement.None,
                    NullRejectedSlots: ImmutableHashSet<int>.Empty,
                    TieOrder: rootContract.TieOrder,
                    RepresentativeSpelling: rootContract.RepresentativeSpelling),
                Child: current,
                RowHeadingCount: xt.RowHeadingCount,
                PivotInCount: xt.PivotIn?.Count ?? 0,
                IsFixedHeadings: xt.PivotIn is not null);
        }

        // 7. SELECT Projections
        var projections = ImmutableArray.CreateBuilder<LogicalProjection>(bound.ColumnList.Count);
        EffectClass projEffect = current.Contract.Effect;
        for (int i = 0; i < bound.ColumnList.Count; i++)
        {
            ResultColumn rc = bound.ColumnList[i];
            EffectClass colEff = SemanticContractClassifier.ClassifyExpression(rc.Program, rc.Root, bound.Sources, parameters: bound.Parameters);
            projEffect = SemanticContract.Combine(projEffect, colEff);
            ImmutableHashSet<LogicalColumnRef> cols = CollectBoundColumns(rc.Program, bound.Sources);
            if (rc.ConditionalPlan is { } cp)
            {
                if (cp.Condition is not null) cols = cols.Union(CollectBoundColumns(cp.Condition, bound.Sources));
                if (cp.IsNullTarget is not null) cols = cols.Union(CollectBoundColumns(cp.IsNullTarget, bound.Sources));
                if (cp.TrueBranch is not null) cols = cols.Union(CollectBoundColumns(cp.TrueBranch, bound.Sources));
                if (cp.FalseBranch is not null) cols = cols.Union(CollectBoundColumns(cp.FalseBranch, bound.Sources));
            }
            if (rc.SourceColumn is { } sc)
            {
                cols = cols.Add(new LogicalColumnRef(sc.SourceIndex, sc.Column.Ordinal, sc.Column.PhysicalNumber, sc.Column.Name, sc.Column.TypeCode));
            }
            projections.Add(new LogicalProjection(i, rc.Name, rc, colEff, cols));
        }

        current = new LogicalProject(
            NodeId: nextId++,
            Contract: new SemanticContract(
                Order: current.Contract.Order,
                Effect: projEffect,
                Provenance: rootContract.Provenance,
                NullRejectedSlots: ImmutableHashSet<int>.Empty,
                TieOrder: rootContract.TieOrder,
                RepresentativeSpelling: rootContract.RepresentativeSpelling),
            Child: current,
            Projections: projections.ToImmutable());

        // 8. DISTINCT / DISTINCTROW
        if (bound.Predicate is SelectPredicate.Distinct or SelectPredicate.DistinctRow)
        {
            bool isDistinctRow = bound.Predicate == SelectPredicate.DistinctRow;
            current = new LogicalDistinct(
                NodeId: nextId++,
                Contract: new SemanticContract(
                    Order: OrderRequirement.Any,
                    Effect: current.Contract.Effect,
                    Provenance: isDistinctRow ? rootContract.Provenance : ProvenanceRequirement.None,
                    NullRejectedSlots: ImmutableHashSet<int>.Empty,
                    TieOrder: rootContract.TieOrder,
                    RepresentativeSpelling: rootContract.RepresentativeSpelling),
                Child: current,
                IsDistinctRow: isDistinctRow);
        }

        // 9. ORDER BY
        if (bound.Order.Count > 0)
        {
            current = WrapSort(current, bound, rootContract, ref nextId);
        }

        // 10. TOP n [PERCENT] (Access always preserves WITH TIES on ORDER BY)
        if (bound.Top is { } topClause)
        {
            current = WrapTop(current, bound, topClause, rootContract, ref nextId);
        }

        return current;
    }

    private static LogicalNode LowerFromClause(
        BoundSelect bound,
        ISqlDatabase? database,
        SemanticContract rootContract,
        ref int nextId)
    {
        if (bound.Sources.Count == 0)
        {
            return new LogicalValues(
                NodeId: nextId++,
                Contract: new SemanticContract(OrderRequirement.Any, EffectClass.PureTotal, ProvenanceRequirement.None, ImmutableHashSet<int>.Empty),
                RowCount: 1);
        }

        if (bound.Tree is not null)
        {
            return LowerSourceNode(bound.Tree, bound, database, rootContract, ref nextId);
        }

        return LowerSourceSlot(0, bound, database, rootContract, ref nextId);
    }

    private static LogicalNode LowerSourceNode(
        SourceNode sourceNode,
        BoundSelect bound,
        ISqlDatabase? database,
        SemanticContract rootContract,
        ref int nextId)
    {
        OrderRequirement joinOrder = rootContract.Order.HasOrderSensitiveAggregate
            ? new OrderRequirement(OrderRequirementKind.ExactStorageOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty, HasOrderSensitiveAggregate: true)
            : OrderRequirement.Any;

        switch (sourceNode)
        {
            case TableNode t:
                return LowerSourceSlot(t.Slots[0], bound, database, rootContract, ref nextId);

            case JoinNode j:
            {
                LogicalNode left = LowerSourceNode(j.Left, bound, database, rootContract, ref nextId);
                LogicalNode right = LowerSourceNode(j.Right, bound, database, rootContract, ref nextId);
                LogicalJoinKind kind = j.Kind switch
                {
                    JoinKind.Inner => LogicalJoinKind.Inner,
                    JoinKind.Left => LogicalJoinKind.Left,
                    JoinKind.Right => LogicalJoinKind.Right,
                    _ => LogicalJoinKind.Inner,
                };
                ImmutableArray<LogicalPredicate> onPreds = j.On is not null
                    ? ExtractPredicates(j.On, j.OnSyntax.Syntax.Root, bound.Sources, bound.Parameters)
                    : ImmutableArray<LogicalPredicate>.Empty;
                EffectClass onEff = j.On is not null
                    ? CombinePredicateEffects(onPreds, SemanticContractClassifier.ClassifyExpression(j.On, j.OnSyntax.Syntax.Root, bound.Sources, parameters: bound.Parameters))
                    : EffectClass.PureTotal;
                EffectClass combinedEff = SemanticContract.Combine(
                    SemanticContract.Combine(left.Contract.Effect, right.Contract.Effect),
                    onEff);
                return new LogicalJoin(
                    NodeId: nextId++,
                    Contract: new SemanticContract(
                        Order: joinOrder,
                        Effect: combinedEff,
                        Provenance: rootContract.Provenance,
                        NullRejectedSlots: ImmutableHashSet<int>.Empty),
                    Kind: kind,
                    Left: left,
                    Right: right,
                    JoinPredicates: onPreds);
            }

            case CrossNode c:
            {
                LogicalNode acc = LowerSourceNode(c.Items[0], bound, database, rootContract, ref nextId);
                for (int i = 1; i < c.Items.Count; i++)
                {
                    LogicalNode next = LowerSourceNode(c.Items[i], bound, database, rootContract, ref nextId);
                    acc = new LogicalJoin(
                        NodeId: nextId++,
                        Contract: new SemanticContract(
                            Order: joinOrder,
                            Effect: SemanticContract.Combine(acc.Contract.Effect, next.Contract.Effect),
                            Provenance: rootContract.Provenance,
                            NullRejectedSlots: ImmutableHashSet<int>.Empty),
                        Kind: LogicalJoinKind.Cross,
                        Left: acc,
                        Right: next,
                        JoinPredicates: ImmutableArray<LogicalPredicate>.Empty);
                }
                return acc;
            }

            default:
                return LowerSourceSlot(sourceNode.Slots[0], bound, database, rootContract, ref nextId);
        }
    }

    private static LogicalNode LowerSourceSlot(
        int slotIndex,
        BoundSelect bound,
        ISqlDatabase? database,
        SemanticContract rootContract,
        ref int nextId)
    {
        SourceSlot slot = bound.Sources[slotIndex];
        if (slot.Subquery is { } derivedSelect)
        {
            LogicalNode inner = LowerSelect(derivedSelect, database, ResultKind.Snapshot, ref nextId);
            return new LogicalDerivedScope(
                NodeId: nextId++,
                Contract: new SemanticContract(
                    Order: OrderRequirement.Any,
                    Effect: inner.Contract.Effect,
                    Provenance: ProvenanceRequirement.None,
                    NullRejectedSlots: ImmutableHashSet<int>.Empty),
                SourceSlot: slotIndex,
                ScopeName: slot.ScopeName,
                SavedQueryName: slot.SavedQueryName,
                Child: inner,
                InnerBoundSelect: derivedSelect);
        }

        bool isSys = database is not null && database.IsSystemTable(slot.TableName, slot.Table);
        var reqCols = ImmutableHashSet.CreateBuilder<int>();
        for (int i = 0; i < slot.Table.Columns.Count; i++)
        {
            if (bound.ReferencesSourceColumn(slotIndex, slot.Table.Columns[i]))
            {
                reqCols.Add(slot.Table.Columns[i].Ordinal);
            }
        }

        OrderRequirement scanOrder = bound.Sources.Count == 1
            ? rootContract.Order
            : rootContract.Order.HasOrderSensitiveAggregate
                ? new OrderRequirement(OrderRequirementKind.ExactStorageOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty, HasOrderSensitiveAggregate: true)
                : OrderRequirement.Any;

        return new LogicalScan(
            NodeId: nextId++,
            Contract: new SemanticContract(
                Order: scanOrder,
                Effect: EffectClass.PureTotal,
                Provenance: rootContract.Provenance.RequiresSlot(slotIndex)
                    ? ProvenanceRequirement.BaseRowIds([slotIndex])
                    : ProvenanceRequirement.None,
                NullRejectedSlots: ImmutableHashSet<int>.Empty),
            SourceSlot: slotIndex,
            ScopeName: slot.ScopeName,
            TableName: slot.TableName,
            Table: slot.Table,
            RequiredColumnOrdinals: reqCols.ToImmutable(),
            PushedPredicates: ImmutableArray<LogicalPredicate>.Empty,
            IsSystemTable: isSys);
    }

    private static LogicalSort WrapSort(
        LogicalNode child,
        BoundSelect bound,
        SemanticContract rootContract,
        ref int nextId)
    {
        ImmutableArray<OrderKeyRequirement> keys = rootContract.Order.Kind == OrderRequirementKind.ExplicitOrderBy
            ? rootContract.Order.OrderKeys
            : SemanticContractClassifier.ClassifyOrder(bound, ResultKind.Snapshot).OrderKeys;

        EffectClass sortEffect = child.Contract.Effect;
        for (int i = 0; i < bound.Order.Count; i++)
        {
            SyntaxNode? ordRoot = i < bound.Syntax.OrderBy.Count ? bound.Syntax.OrderBy[i].Expression.Syntax.Root : null;
            sortEffect = SemanticContract.Combine(sortEffect, SemanticContractClassifier.ClassifyExpression(bound.Order[i].Program, ordRoot, bound.Sources, parameters: bound.Parameters));
        }

        return new LogicalSort(
            NodeId: nextId++,
            Contract: new SemanticContract(
                Order: OrderRequirement.Explicit(
                    keys,
                    topWithTies: bound.Top is not null,
                    hasOrderSensitiveAggregate: rootContract.Order.HasOrderSensitiveAggregate),
                Effect: sortEffect,
                Provenance: rootContract.Provenance,
                NullRejectedSlots: ImmutableHashSet<int>.Empty,
                TieOrder: rootContract.TieOrder,
                RepresentativeSpelling: rootContract.RepresentativeSpelling),
            Child: child,
            Keys: keys);
    }

    private static LogicalTop WrapTop(
        LogicalNode child,
        BoundSelect bound,
        TopClause top,
        SemanticContract rootContract,
        ref int nextId)
    {
        ImmutableArray<OrderKeyRequirement> keys = rootContract.Order.Kind == OrderRequirementKind.ExplicitOrderBy
            ? rootContract.Order.OrderKeys
            : ImmutableArray<OrderKeyRequirement>.Empty;
        // Access TOP N ... ORDER BY ALWAYS preserves WITH TIES semantics (Book v1.3 II-11 §12, T-SQL-35).
        bool withTies = bound.Order.Count > 0;
        return new LogicalTop(
            NodeId: nextId++,
            Contract: new SemanticContract(
                Order: rootContract.Order with { TopWithTies = withTies },
                Effect: child.Contract.Effect,
                Provenance: rootContract.Provenance,
                NullRejectedSlots: ImmutableHashSet<int>.Empty,
                TieOrder: rootContract.TieOrder,
                RepresentativeSpelling: rootContract.RepresentativeSpelling),
            Child: child,
            Count: top.Count,
            Percent: top.Percent,
            WithTies: withTies,
            OrderKeys: keys);
    }

    /// <summary>
    /// Analyzes top-level <c>AND</c> conjuncts of <c>WHERE</c> to determine exact placement, negation polarity,
    /// and outer-LHS <see cref="EffectClass"/> for each subquery by its parsed <see cref="SelectSyntax"/> reference.
    /// Disjunctions (<c>OR</c>), non-<c>WHERE</c> subqueries, and complex expressions are NOT marked as top-level conjuncts!
    /// </summary>
    private static Dictionary<SelectSyntax, (bool IsTopLevelWhereConjunct, bool IsNegated, EffectClass OuterLhsEffect)> AnalyzeTopLevelWhereSubqueries(BoundSelect bound)
    {
        var map = new Dictionary<SelectSyntax, (bool, bool, EffectClass)>(ReferenceEqualityComparer.Instance);
        if (bound.Syntax.Where?.Syntax.Root is not { } root)
        {
            return map;
        }
        var conjuncts = new List<SyntaxNode>(4);
        FlattenAnd(root, conjuncts);

        for (int i = 0; i < conjuncts.Count; i++)
        {
            SyntaxNode c = conjuncts[i];
            bool negated = false;
            while (c.Kind == SyntaxKind.Unary && c.Operation == ScalarOperation.Not && c.Left is not null)
            {
                negated = !negated;
                c = c.Left;
            }

            if (c.Kind == SyntaxKind.Exists && c.Subquery is SelectSyntax existsSyn)
            {
                map[existsSyn] = (true, negated, EffectClass.PureTotal);
            }
            else if (c.Kind == SyntaxKind.InSubquery && c.Subquery is SelectSyntax inSyn)
            {
                bool effectiveNegated = c.Negated ^ negated;
                EffectClass lhsEff = c.Left is not null
                    ? SemanticContractClassifier.ClassifySyntax(c.Left, bound.Sources)
                    : EffectClass.PureTotal;
                map[inSyn] = (true, effectiveNegated, lhsEff);
            }
        }
        return map;
    }

    internal static ImmutableArray<LogicalPredicate> ExtractPredicates(
        ExpressionProgram boundExpr,
        SyntaxNode? root,
        IReadOnlyList<SourceSlot> sources,
        IReadOnlyList<QueryParameter>? parameters = null)
    {
        if (root is null)
        {
            return ImmutableArray<LogicalPredicate>.Empty;
        }
        var conjuncts = new List<SyntaxNode>(4);
        FlattenAnd(root, conjuncts);

        EffectClass boundBaseEffect = EffectClass.PureTotal;
        if (boundExpr.Portability.IsNonPortable || boundExpr.BoundHostFunctions.Count > 0 || boundExpr.UsesDomainFunctions)
        {
            boundBaseEffect = EffectClass.HostCallback;
        }
        else if (boundExpr.HasVolatileOrHostCall)
        {
            boundBaseEffect = EffectClass.Volatile;
        }

        var result = ImmutableArray.CreateBuilder<LogicalPredicate>(conjuncts.Count);
        for (int i = 0; i < conjuncts.Count; i++)
        {
            SyntaxNode c = conjuncts[i];
            var slots = ImmutableHashSet.CreateBuilder<int>();
            var cols = ImmutableHashSet.CreateBuilder<LogicalColumnRef>();
            CollectSyntaxReferences(c, sources, slots, cols);

            EffectClass syntaxEff = SemanticContractClassifier.ClassifySyntax(c, sources, parameters: parameters);
            EffectClass eff = conjuncts.Count == 1
                ? SemanticContract.Combine(boundBaseEffect, syntaxEff)
                : SyntaxContainsCallOrSubquery(c)
                    ? SemanticContract.Combine(boundBaseEffect, syntaxEff)
                    : syntaxEff;

            result.Add(new LogicalPredicate(
                Syntax: c,
                ExpressionText: FormatSyntaxBrief(c),
                ReferencedSlots: slots.ToImmutable(),
                ReferencedColumns: cols.ToImmutable(),
                Effect: eff));
        }
        return result.ToImmutable();
    }

    internal static void FlattenAnd(SyntaxNode node, List<SyntaxNode> output)
    {
        if (node.Kind == SyntaxKind.Binary
            && node.Operation == ScalarOperation.And
            && node.Left is not null
            && node.Right is not null)
        {
            FlattenAnd(node.Left, output);
            FlattenAnd(node.Right, output);
            return;
        }
        output.Add(node);
    }

    internal static void CollectSyntaxReferences(
        SyntaxNode node,
        IReadOnlyList<SourceSlot> sources,
        ImmutableHashSet<int>.Builder slots,
        ImmutableHashSet<LogicalColumnRef>.Builder cols)
    {
        if (node.Kind == SyntaxKind.Name && !node.IsParameterMarker && !string.IsNullOrEmpty(node.Text))
        {
            if (NullSafety.TryResolveColumn(node.Text, sources, out int slotIndex, out ColumnDescriptor? baseCol, out int derivedIdx))
            {
                slots.Add(slotIndex);
                if (baseCol is not null)
                {
                    cols.Add(new LogicalColumnRef(slotIndex, baseCol.Ordinal, baseCol.PhysicalNumber, baseCol.Name, baseCol.TypeCode));
                }
                else if (derivedIdx >= 0 && sources[slotIndex].Subquery is { } sub && derivedIdx < sub.Columns.Count)
                {
                    cols.Add(new LogicalColumnRef(slotIndex, derivedIdx, derivedIdx, sub.Columns[derivedIdx].Name, 0));
                }
            }
            return;
        }

        if (node.Left is not null)
        {
            CollectSyntaxReferences(node.Left, sources, slots, cols);
        }
        if (node.Right is not null)
        {
            CollectSyntaxReferences(node.Right, sources, slots, cols);
        }
        for (int i = 0; i < node.Items.Count; i++)
        {
            CollectSyntaxReferences(node.Items[i], sources, slots, cols);
        }
    }

    private static ImmutableHashSet<LogicalColumnRef> CollectBoundColumns(ExpressionProgram expr, IReadOnlyList<SourceSlot> sources)
    {
        if (expr.Fields.Count == 0)
        {
            return ImmutableHashSet<LogicalColumnRef>.Empty;
        }
        var builder = ImmutableHashSet.CreateBuilder<LogicalColumnRef>();
        for (int i = 0; i < expr.Fields.Count; i++)
        {
            ColumnBinding cb = expr.Fields[i];
            builder.Add(new LogicalColumnRef(cb.Source, cb.Column.Ordinal, cb.Column.PhysicalNumber, cb.Column.Name, cb.Column.TypeCode));
        }
        return builder.ToImmutable();
    }

    private static bool SyntaxContainsCallOrSubquery(SyntaxNode node)
    {
        if (node.Kind is SyntaxKind.Call or SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison)
        {
            return true;
        }
        if (node.Left is not null && SyntaxContainsCallOrSubquery(node.Left))
        {
            return true;
        }
        if (node.Right is not null && SyntaxContainsCallOrSubquery(node.Right))
        {
            return true;
        }
        for (int i = 0; i < node.Items.Count; i++)
        {
            if (SyntaxContainsCallOrSubquery(node.Items[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static EffectClass CombinePredicateEffects(ImmutableArray<LogicalPredicate> preds, EffectClass fallback)
    {
        EffectClass eff = fallback;
        for (int i = 0; i < preds.Length; i++)
        {
            eff = SemanticContract.Combine(eff, preds[i].Effect);
        }
        return eff;
    }

    internal static string FormatSyntaxBrief(SyntaxNode node)
    {
        var sb = new StringBuilder(64);
        AppendSyntax(node, sb);
        return sb.ToString();
    }

    private static void AppendSyntax(SyntaxNode node, StringBuilder sb)
    {
        switch (node.Kind)
        {
            case SyntaxKind.Literal:
                switch (node.Literal)
                {
                    case LiteralKind.Null:
                        sb.Append("NULL");
                        break;
                    case LiteralKind.Text:
                        sb.Append('\'').Append(node.Text ?? "").Append('\'');
                        break;
                    case LiteralKind.Boolean:
                        sb.Append(node.Value.Int64 != 0 ? "True" : "False");
                        break;
                    case LiteralKind.Date:
                        sb.Append('#').Append(node.Text ?? "").Append('#');
                        break;
                    default:
                        sb.Append(node.Text ?? node.Value.Int64.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        break;
                }
                break;

            case SyntaxKind.Name:
                sb.Append(node.Text ?? "?");
                break;

            case SyntaxKind.Star:
                sb.Append('*');
                break;

            case SyntaxKind.Unary:
                sb.Append(node.Operation == ScalarOperation.Not ? "NOT (" : "-(");
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(')');
                break;

            case SyntaxKind.Binary:
                sb.Append('(');
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(' ').Append(FormatOp(node.Operation)).Append(' ');
                if (node.Right is not null) AppendSyntax(node.Right, sb);
                sb.Append(')');
                break;

            case SyntaxKind.IsNull:
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(node.Negated ? " IS NOT NULL" : " IS NULL");
                break;

            case SyntaxKind.Like:
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(node.Negated ? " NOT LIKE " : " LIKE ");
                if (node.Right is not null) AppendSyntax(node.Right, sb);
                break;

            case SyntaxKind.Between:
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(node.Negated ? " NOT BETWEEN " : " BETWEEN ");
                if (node.Items.Count >= 2)
                {
                    AppendSyntax(node.Items[0], sb);
                    sb.Append(" AND ");
                    AppendSyntax(node.Items[1], sb);
                }
                break;

            case SyntaxKind.In:
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(node.Negated ? " NOT IN (" : " IN (");
                for (int i = 0; i < node.Items.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    AppendSyntax(node.Items[i], sb);
                }
                sb.Append(')');
                break;

            case SyntaxKind.Call:
                sb.Append(node.Text ?? "Call").Append('(');
                for (int i = 0; i < node.Items.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    AppendSyntax(node.Items[i], sb);
                }
                sb.Append(')');
                break;

            case SyntaxKind.Exists:
                sb.Append("EXISTS(subquery)");
                break;

            case SyntaxKind.InSubquery:
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(node.Negated ? " NOT IN (subquery)" : " IN (subquery)");
                break;

            case SyntaxKind.QuantifiedComparison:
                if (node.Left is not null) AppendSyntax(node.Left, sb);
                sb.Append(' ').Append(FormatOp(node.Operation)).Append(node.QuantifierAll ? " ALL (subquery)" : " ANY (subquery)");
                break;

            case SyntaxKind.Subquery:
                sb.Append("(scalar subquery)");
                break;

            default:
                sb.Append(node.Kind);
                break;
        }
    }

    private static string FormatOp(ScalarOperation op) => op switch
    {
        ScalarOperation.Equal => "=",
        ScalarOperation.NotEqual => "<>",
        ScalarOperation.Less => "<",
        ScalarOperation.LessOrEqual => "<=",
        ScalarOperation.Greater => ">",
        ScalarOperation.GreaterOrEqual => ">=",
        ScalarOperation.And => "AND",
        ScalarOperation.Or => "OR",
        ScalarOperation.Xor => "XOR",
        ScalarOperation.Eqv => "EQV",
        ScalarOperation.Imp => "IMP",
        ScalarOperation.Add => "+",
        ScalarOperation.Subtract => "-",
        ScalarOperation.Multiply => "*",
        ScalarOperation.Divide => "/",
        ScalarOperation.IntegerDivide => "\\",
        ScalarOperation.Modulo => "MOD",
        ScalarOperation.Power => "^",
        ScalarOperation.Concatenate => "&",
        _ => op.ToString(),
    };
}
