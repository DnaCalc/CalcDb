using System.Collections.Immutable;
using System.Globalization;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.Specialization;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>Result of running the bounded fixpoint <see cref="LogicalOptimizer"/> over a <see cref="LogicalPlan"/>.</summary>
public sealed record OptimizedLogicalPlan(
    LogicalPlan Plan,
    IReadOnlyList<RewriteDecision> RewriteDecisions,
    int IterationsRun,
    bool Converged);

/// <summary>Options controlling <see cref="LogicalOptimizer"/> passes.</summary>
public sealed record LogicalOptimizerOptions(
    int MaxIterations = 8,
    bool EnableConstantFolding = true,
    bool EnableEquivalenceClasses = true,
    bool EnableOuterJoinReduction = true,
    bool EnableFilterPushdown = true,
    bool EnableProjectionPruning = true,
    bool EnableSubqueryUnnesting = false);

/// <summary>
/// Bounded fixpoint logical optimizer over <see cref="LogicalPlan"/>, strictly gated by each node's
/// <see cref="SemanticContract"/> and recording every admitted/withheld <see cref="RewriteDecision"/>
/// for <c>K-PLAN</c> (Book v1.3 I-11, II-11 §34 Figure F-116, W-14 Phase 1).
/// </summary>
public static class LogicalOptimizer
{
    public static OptimizedLogicalPlan Optimize(
        LogicalPlan input,
        LogicalOptimizerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= new LogicalOptimizerOptions();

        var decisions = new List<RewriteDecision>(16);
        var recordedDecisionKeys = new HashSet<string>(StringComparer.Ordinal);
        int nextId = input.NextNodeId;
        LogicalNode current = input.Root;
        string prevSignature = current.FormatPlan();
        int iterations = 0;
        bool converged = false;

        int maxIter = Math.Max(1, options.MaxIterations);
        for (int iter = 0; iter < maxIter; iter++)
        {
            iterations = iter + 1;
            LogicalNode next = current;

            if (options.EnableConstantFolding)
            {
                next = FoldPureTotalConstants(next, input.BoundSelect.Sources, decisions, recordedDecisionKeys);
            }
            if (options.EnableEquivalenceClasses)
            {
                next = ApplyEquivalenceClasses(next, input.BoundSelect.Sources, decisions, recordedDecisionKeys);
            }
            if (options.EnableOuterJoinReduction || options.EnableFilterPushdown)
            {
                next = PushFiltersAndReduceOuterJoins(
                    next,
                    input.BoundSelect.Sources,
                    options.EnableOuterJoinReduction,
                    options.EnableFilterPushdown,
                    ref nextId,
                    decisions,
                    recordedDecisionKeys);
            }
            if (options.EnableSubqueryUnnesting)
            {
                next = UnnestSubqueries(next, input.BoundSelect, ref nextId, decisions, recordedDecisionKeys);
            }
            else
            {
                RecordGatedSubqueryUnnestingDecisions(next, decisions, recordedDecisionKeys);
            }
            if (options.EnableProjectionPruning)
            {
                next = PruneProjectionsAndScanColumns(next, input.BoundSelect, decisions, recordedDecisionKeys);
            }

            string nextSignature = next.FormatPlan();
            current = next;
            if (string.Equals(nextSignature, prevSignature, StringComparison.Ordinal))
            {
                converged = true;
                break;
            }
            prevSignature = nextSignature;
        }

        var optimizedPlan = input with { Root = current, NextNodeId = nextId };
        return new OptimizedLogicalPlan(optimizedPlan, decisions, iterations, converged);
    }

    // -------------------------------------------------------------------------
    // Pass 1: CNF splitting & PureTotal constant folding
    // -------------------------------------------------------------------------
    private static LogicalNode FoldPureTotalConstants(
        LogicalNode node,
        IReadOnlyList<SourceSlot> sources,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        switch (node)
        {
            case LogicalFilter filter:
            {
                LogicalNode child = FoldPureTotalConstants(filter.Child, sources, decisions, seenKeys);
                ImmutableArray<LogicalPredicate> folded = FoldPredicateList(filter.Predicates, filter.NodeId, decisions, seenKeys);
                if (folded.Length == 0 && !filter.IsHaving)
                {
                    return child;
                }
                return filter with { Child = child, Predicates = folded };
            }

            case LogicalJoin join:
            {
                LogicalNode left = FoldPureTotalConstants(join.Left, sources, decisions, seenKeys);
                IReadOnlyList<SourceSlot> rightSources = join.IsSubqueryJoin && join.RightSubqueryBound is not null
                    ? join.RightSubqueryBound.Sources
                    : sources;
                LogicalNode right = FoldPureTotalConstants(join.Right, rightSources, decisions, seenKeys);
                ImmutableArray<LogicalPredicate> foldedOn = FoldPredicateList(join.JoinPredicates, join.NodeId, decisions, seenKeys);
                return join with { Left = left, Right = right, JoinPredicates = foldedOn };
            }

            case LogicalScan scan:
            {
                ImmutableArray<LogicalPredicate> folded = FoldPredicateList(scan.PushedPredicates, scan.NodeId, decisions, seenKeys);
                return scan with { PushedPredicates = folded };
            }

            case LogicalDerivedScope derived:
                return derived with { Child = FoldPureTotalConstants(derived.Child, derived.InnerBoundSelect.Sources, decisions, seenKeys) };

            case LogicalProject proj:
                return proj with { Child = FoldPureTotalConstants(proj.Child, sources, decisions, seenKeys) };

            case LogicalAggregate agg:
                return agg with { Child = FoldPureTotalConstants(agg.Child, sources, decisions, seenKeys) };

            case LogicalDistinct dist:
                return dist with { Child = FoldPureTotalConstants(dist.Child, sources, decisions, seenKeys) };

            case LogicalSort sort:
                return sort with { Child = FoldPureTotalConstants(sort.Child, sources, decisions, seenKeys) };

            case LogicalTop top:
                return top with { Child = FoldPureTotalConstants(top.Child, sources, decisions, seenKeys) };

            case LogicalCrosstab xt:
                return xt with { Child = FoldPureTotalConstants(xt.Child, sources, decisions, seenKeys) };

            case LogicalSubqueryApply apply:
                return apply with
                {
                    Child = FoldPureTotalConstants(apply.Child, sources, decisions, seenKeys),
                    SubqueryPlan = FoldPureTotalConstants(apply.SubqueryPlan, apply.SubqueryBoundSelect.Sources, decisions, seenKeys),
                };

            case LogicalSetOp setOp:
            {
                var arms = ImmutableArray.CreateBuilder<LogicalNode>(setOp.Arms.Length);
                for (int i = 0; i < setOp.Arms.Length; i++)
                {
                    IReadOnlyList<SourceSlot> armSources = i < setOp.ArmBoundSelects.Length
                        ? setOp.ArmBoundSelects[i].Sources
                        : sources;
                    arms.Add(FoldPureTotalConstants(setOp.Arms[i], armSources, decisions, seenKeys));
                }
                return setOp with { Arms = arms.ToImmutable() };
            }

            default:
                return node;
        }
    }

    private static ImmutableArray<LogicalPredicate> FoldPredicateList(
        ImmutableArray<LogicalPredicate> predicates,
        int nodeId,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        if (predicates.IsDefaultOrEmpty)
        {
            return predicates;
        }

        var output = ImmutableArray.CreateBuilder<LogicalPredicate>(predicates.Length);
        bool sawFalse = false;
        bool sawNonPure = false;

        for (int i = 0; i < predicates.Length; i++)
        {
            LogicalPredicate p = predicates[i];
            if (!p.IsPureTotal)
            {
                // NEVER fold PureFallible (e.g. 1/0 = 1), Volatile, or HostCallback constants!
                sawNonPure = true;
                output.Add(p);
                continue;
            }

            if (p.ConstantTruthValue is bool existing)
            {
                if (existing)
                {
                    continue;
                }
                sawFalse = true;
                output.Add(p);
                continue;
            }

            if (TryEvaluatePureTotalConstantPredicate(p.Syntax, out bool truth))
            {
                if (truth)
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"fold-true:{nodeId}:{p.ExpressionText}",
                        new RewriteDecision(
                            RewriteRuleId.PruneDisplayedExpression,
                            nodeId,
                            Admitted: true,
                            RewriteIneligibilityReason.None,
                            $"Folded PureTotal tautology '{p.ExpressionText}' -> True."));
                    continue;
                }
                sawFalse = true;
                RecordDecisionOnce(
                    decisions,
                    seenKeys,
                    $"fold-false:{nodeId}:{p.ExpressionText}",
                    new RewriteDecision(
                        RewriteRuleId.PruneDisplayedExpression,
                        nodeId,
                        Admitted: true,
                        RewriteIneligibilityReason.None,
                        $"Folded PureTotal contradiction '{p.ExpressionText}' -> False."));
                output.Add(p with { ConstantTruthValue = false });
                continue;
            }

            output.Add(p);
        }

        // Only collapse to a single contradiction when NO non-PureTotal predicates exist (otherwise an earlier
        // fallible/volatile predicate like `1 / 0 = 1 AND 1 = 0` must remain first!).
        if (sawFalse && !sawNonPure && output.Count > 1)
        {
            for (int i = 0; i < output.Count; i++)
            {
                if (output[i].IsAlwaysFalse)
                {
                    return [output[i]];
                }
            }
        }

        return output.ToImmutable();
    }

    internal static bool TryEvaluatePureTotalConstantPredicate(SyntaxNode node, out bool result)
    {
        result = false;
        switch (node.Kind)
        {
            case SyntaxKind.Literal:
                if (node.Literal == LiteralKind.Boolean)
                {
                    result = node.Value.Int64 != 0;
                    return true;
                }
                if (node.Literal == LiteralKind.Null)
                {
                    result = false;
                    return true;
                }
                return false;

            case SyntaxKind.Unary when node.Operation == ScalarOperation.Not && node.Left is not null:
                if (node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Boolean })
                {
                    result = node.Left.Value.Int64 == 0;
                    return true;
                }
                if (node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                {
                    result = false;
                    return true;
                }
                return false;

            case SyntaxKind.IsNull when node.Left is { Kind: SyntaxKind.Literal } lit:
                result = lit.Literal == LiteralKind.Null ? !node.Negated : node.Negated;
                return true;

            case SyntaxKind.Binary when node.Left is { Kind: SyntaxKind.Literal } l && node.Right is { Kind: SyntaxKind.Literal } r:
            {
                if (node.Operation is not (ScalarOperation.Equal or ScalarOperation.NotEqual or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
                {
                    return false;
                }
                if (l.Literal == LiteralKind.Null || r.Literal == LiteralKind.Null)
                {
                    result = false;
                    return true;
                }
                if (l.Literal == LiteralKind.Number && r.Literal == LiteralKind.Number
                    && TryReadDoubleLiteral(l, out double dl) && TryReadDoubleLiteral(r, out double dr))
                {
                    result = CompareValues(node.Operation, dl.CompareTo(dr));
                    return true;
                }
                if (l.Literal == LiteralKind.Boolean && r.Literal == LiteralKind.Boolean)
                {
                    int cmp = (l.Value.Int64 != 0 ? -1 : 0).CompareTo(r.Value.Int64 != 0 ? -1 : 0);
                    result = CompareValues(node.Operation, cmp);
                    return true;
                }
                return false;
            }

            default:
                return false;
        }
    }

    private static bool TryReadDoubleLiteral(SyntaxNode lit, out double value)
    {
        if (lit.Value.Vt == (ushort)VarType.I4) { value = (int)lit.Value.Int64; return true; }
        if (lit.Value.Vt == (ushort)VarType.I2) { value = (short)lit.Value.Int64; return true; }
        if (lit.Value.Vt == (ushort)VarType.UI1) { value = (byte)lit.Value.Int64; return true; }
        if (lit.Value.Vt == (ushort)VarType.R8) { value = BitConverter.Int64BitsToDouble(lit.Value.Int64); return true; }
        if (lit.Text is not null && double.TryParse(lit.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool CompareValues(ScalarOperation op, int cmp) => op switch
    {
        ScalarOperation.Equal => cmp == 0,
        ScalarOperation.NotEqual => cmp != 0,
        ScalarOperation.Less => cmp < 0,
        ScalarOperation.LessOrEqual => cmp <= 0,
        ScalarOperation.Greater => cmp > 0,
        ScalarOperation.GreaterOrEqual => cmp >= 0,
        _ => false,
    };

    // -------------------------------------------------------------------------
    // Pass 2: Equivalence classes & transitive predicate generation
    // -------------------------------------------------------------------------
    private static LogicalNode ApplyEquivalenceClasses(
        LogicalNode node,
        IReadOnlyList<SourceSlot> sources,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        if (node is LogicalFilter filter && !filter.IsHaving && !filter.IsHavingPreFilter && filter.Child is LogicalJoin join && !join.IsSubqueryJoin)
        {
            // Only derive transitive predicates from PureTotal conjuncts BEFORE any non-PureTotal conjunct!
            var allPurePreds = new List<LogicalPredicate>();
            CollectLeadingPureTotalPredicates(filter.Predicates, allPurePreds);
            CollectInnerJoinPredicates(join, allPurePreds);

            List<LogicalPredicate> derived = DeriveTransitivePredicates(allPurePreds, sources, filter.NodeId, decisions, seenKeys);
            if (derived.Count > 0)
            {
                var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectCanonicalPredicateKeys(filter.Predicates, sources, existingKeys);
                CollectAllScanCanonicalPredicateKeys(join, sources, existingKeys);

                var added = new List<LogicalPredicate>();
                foreach (LogicalPredicate d in derived)
                {
                    if (existingKeys.Add(CanonicalPredicateKey(d, sources)))
                    {
                        added.Add(d);
                    }
                }
                if (added.Count > 0)
                {
                    // Insert synthesized PureTotal predicates BEFORE any trailing non-PureTotal (PureFallible/Volatile/HostCallback)
                    // predicates so downstream pushdown can push them without crossing the fallible barrier,
                    // preserving r-par-1/err-where-evaluation-order (C-2).
                    int firstNonPure = -1;
                    for (int i = 0; i < filter.Predicates.Length; i++)
                    {
                        if (!filter.Predicates[i].IsPureTotal)
                        {
                            firstNonPure = i;
                            break;
                        }
                    }
                    filter = firstNonPure >= 0
                        ? filter with { Predicates = filter.Predicates.InsertRange(firstNonPure, added) }
                        : filter with { Predicates = filter.Predicates.AddRange(added) };
                }
            }
            return filter with { Child = ApplyEquivalenceClasses(filter.Child, sources, decisions, seenKeys) };
        }

        switch (node)
        {
            case LogicalFilter f:
                return f with { Child = ApplyEquivalenceClasses(f.Child, sources, decisions, seenKeys) };
            case LogicalJoin j:
            {
                IReadOnlyList<SourceSlot> rightSources = j.IsSubqueryJoin && j.RightSubqueryBound is not null
                    ? j.RightSubqueryBound.Sources
                    : sources;
                return j with
                {
                    Left = ApplyEquivalenceClasses(j.Left, sources, decisions, seenKeys),
                    Right = ApplyEquivalenceClasses(j.Right, rightSources, decisions, seenKeys),
                };
            }
            case LogicalDerivedScope d:
                return d with { Child = ApplyEquivalenceClasses(d.Child, d.InnerBoundSelect.Sources, decisions, seenKeys) };
            case LogicalProject p:
                return p with { Child = ApplyEquivalenceClasses(p.Child, sources, decisions, seenKeys) };
            case LogicalAggregate a:
                return a with { Child = ApplyEquivalenceClasses(a.Child, sources, decisions, seenKeys) };
            case LogicalDistinct dist:
                return dist with { Child = ApplyEquivalenceClasses(dist.Child, sources, decisions, seenKeys) };
            case LogicalSort s:
                return s with { Child = ApplyEquivalenceClasses(s.Child, sources, decisions, seenKeys) };
            case LogicalTop t:
                return t with { Child = ApplyEquivalenceClasses(t.Child, sources, decisions, seenKeys) };
            case LogicalCrosstab x:
                return x with { Child = ApplyEquivalenceClasses(x.Child, sources, decisions, seenKeys) };
            case LogicalSubqueryApply sub:
                return sub with
                {
                    Child = ApplyEquivalenceClasses(sub.Child, sources, decisions, seenKeys),
                    SubqueryPlan = ApplyEquivalenceClasses(sub.SubqueryPlan, sub.SubqueryBoundSelect.Sources, decisions, seenKeys),
                };
            case LogicalSetOp setOp:
            {
                var arms = ImmutableArray.CreateBuilder<LogicalNode>(setOp.Arms.Length);
                for (int i = 0; i < setOp.Arms.Length; i++)
                {
                    IReadOnlyList<SourceSlot> armSources = i < setOp.ArmBoundSelects.Length
                        ? setOp.ArmBoundSelects[i].Sources
                        : sources;
                    arms.Add(ApplyEquivalenceClasses(setOp.Arms[i], armSources, decisions, seenKeys));
                }
                return setOp with { Arms = arms.ToImmutable() };
            }
            default:
                return node;
        }
    }

    private static void CollectLeadingPureTotalPredicates(ImmutableArray<LogicalPredicate> preds, List<LogicalPredicate> target)
    {
        for (int i = 0; i < preds.Length; i++)
        {
            if (!preds[i].IsPureTotal)
            {
                break; // Preserve r-par-1/err-where-evaluation-order: do not hoist predicates past an earlier fallible/effectful conjunct!
            }
            target.Add(preds[i]);
        }
    }

    private static void CollectInnerJoinPredicates(LogicalNode node, List<LogicalPredicate> target)
    {
        if (node is LogicalJoin j && !j.IsSubqueryJoin && j.Kind is LogicalJoinKind.Inner or LogicalJoinKind.Cross)
        {
            CollectLeadingPureTotalPredicates(j.JoinPredicates, target);
            CollectInnerJoinPredicates(j.Left, target);
            CollectInnerJoinPredicates(j.Right, target);
        }
        else if (node is LogicalScan scan)
        {
            CollectLeadingPureTotalPredicates(scan.PushedPredicates, target);
        }
        else if (node is LogicalFilter f && !f.IsHaving && !f.IsHavingPreFilter)
        {
            CollectLeadingPureTotalPredicates(f.Predicates, target);
            CollectInnerJoinPredicates(f.Child, target);
        }
    }

    private static string CanonicalPredicateKey(LogicalPredicate pred, IReadOnlyList<SourceSlot> sources)
    {
        if (pred.Syntax.Kind == SyntaxKind.Binary && pred.Syntax.Left is not null && pred.Syntax.Right is not null)
        {
            if (TryResolveColumnRef(pred.Syntax.Left, sources, out LogicalColumnRef lc) && pred.Syntax.Right.Kind == SyntaxKind.Literal)
            {
                return $"{lc.SourceSlot}.{lc.ColumnOrdinal}:{pred.Syntax.Operation}:{LogicalPlanBuilder.FormatSyntaxBrief(pred.Syntax.Right)}";
            }
            if (TryResolveColumnRef(pred.Syntax.Right, sources, out LogicalColumnRef rc) && pred.Syntax.Left.Kind == SyntaxKind.Literal)
            {
                return $"{rc.SourceSlot}.{rc.ColumnOrdinal}:{FlipComparison(pred.Syntax.Operation)}:{LogicalPlanBuilder.FormatSyntaxBrief(pred.Syntax.Left)}";
            }
        }
        return pred.ExpressionText;
    }

    private static void CollectCanonicalPredicateKeys(ImmutableArray<LogicalPredicate> preds, IReadOnlyList<SourceSlot> sources, HashSet<string> keys)
    {
        for (int i = 0; i < preds.Length; i++)
        {
            keys.Add(CanonicalPredicateKey(preds[i], sources));
        }
    }

    private static void CollectAllScanCanonicalPredicateKeys(LogicalNode node, IReadOnlyList<SourceSlot> sources, HashSet<string> keys)
    {
        if (node is LogicalScan scan)
        {
            CollectCanonicalPredicateKeys(scan.PushedPredicates, sources, keys);
            return;
        }
        if (node is LogicalFilter f)
        {
            CollectCanonicalPredicateKeys(f.Predicates, sources, keys);
        }
        if (node is LogicalJoin j && j.IsSubqueryJoin)
        {
            CollectAllScanCanonicalPredicateKeys(j.Left, sources, keys);
            return;
        }
        IReadOnlyList<LogicalNode> kids = node.Children;
        for (int i = 0; i < kids.Count; i++)
        {
            CollectAllScanCanonicalPredicateKeys(kids[i], sources, keys);
        }
    }

    private static List<LogicalPredicate> DeriveTransitivePredicates(
        List<LogicalPredicate> predicates,
        IReadOnlyList<SourceSlot> sources,
        int nodeId,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        var parent = new Dictionary<LogicalColumnRef, LogicalColumnRef>();
        LogicalColumnRef Find(LogicalColumnRef x)
        {
            if (!parent.TryGetValue(x, out LogicalColumnRef p))
            {
                parent[x] = x;
                return x;
            }
            if (p.Equals(x)) return x;
            LogicalColumnRef root = Find(p);
            parent[x] = root;
            return root;
        }
        void Union(LogicalColumnRef a, LogicalColumnRef b)
        {
            LogicalColumnRef ra = Find(a);
            LogicalColumnRef rb = Find(b);
            if (!ra.Equals(rb))
            {
                parent[rb] = ra;
            }
        }

        var constPreds = new List<(LogicalColumnRef Col, ScalarOperation Op, SyntaxNode Literal)>();

        for (int i = 0; i < predicates.Count; i++)
        {
            LogicalPredicate pred = predicates[i];
            if (!pred.IsPureTotal || pred.Syntax.Kind != SyntaxKind.Binary || pred.Syntax.Left is null || pred.Syntax.Right is null)
            {
                continue;
            }

            SyntaxNode left = pred.Syntax.Left;
            SyntaxNode right = pred.Syntax.Right;
            ScalarOperation op = pred.Syntax.Operation;

            bool leftIsCol = TryResolveColumnRef(left, sources, out LogicalColumnRef leftCol);
            bool rightIsCol = TryResolveColumnRef(right, sources, out LogicalColumnRef rightCol);

            if (op == ScalarOperation.Equal && leftIsCol && rightIsCol && !leftCol.Equals(rightCol))
            {
                if (AreEquivalentAccessDomain(leftCol, rightCol, sources))
                {
                    Union(leftCol, rightCol);
                }
                else
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"eq-domain-mismatch:{nodeId}:{leftCol}:{rightCol}",
                        new RewriteDecision(
                            RewriteRuleId.PushFilterBelowInnerJoin,
                            nodeId,
                            Admitted: false,
                            RewriteIneligibilityReason.UncertainEqualityHashRelation,
                            $"Equivalence closure withheld for {leftCol} = {rightCol}: incompatible or non-transitive Access comparison domains."));
                }
            }
            else if (op is ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
            {
                if (leftIsCol && right.Kind == SyntaxKind.Literal && right.Literal != LiteralKind.Null)
                {
                    constPreds.Add((leftCol, op, right));
                }
                else if (rightIsCol && left.Kind == SyntaxKind.Literal && left.Literal != LiteralKind.Null)
                {
                    constPreds.Add((rightCol, FlipComparison(op), left));
                }
            }
        }

        if (parent.Count == 0 || constPreds.Count == 0)
        {
            return [];
        }

        var classes = new Dictionary<LogicalColumnRef, List<LogicalColumnRef>>();
        foreach (LogicalColumnRef member in parent.Keys.ToArray())
        {
            LogicalColumnRef root = Find(member);
            if (!classes.TryGetValue(root, out List<LogicalColumnRef>? list))
            {
                list = [];
                classes[root] = list;
            }
            list.Add(member);
        }

        var synthesized = new List<LogicalPredicate>();
        foreach ((LogicalColumnRef srcCol, ScalarOperation op, SyntaxNode lit) in constPreds)
        {
            if (!parent.ContainsKey(srcCol))
            {
                continue;
            }
            LogicalColumnRef root = Find(srcCol);
            List<LogicalColumnRef> members = classes[root];
            for (int m = 0; m < members.Count; m++)
            {
                LogicalColumnRef targetCol = members[m];
                if (targetCol.Equals(srcCol))
                {
                    continue;
                }
                string qualifiedName = FormatQualifiedColumnName(targetCol, sources);
                var nameNode = new SyntaxNode { Kind = SyntaxKind.Name, Text = qualifiedName };
                var binNode = new SyntaxNode
                {
                    Kind = SyntaxKind.Binary,
                    Operation = op,
                    Left = nameNode,
                    Right = lit,
                };
                string exprText = LogicalPlanBuilder.FormatSyntaxBrief(binNode);
                var synth = new LogicalPredicate(
                    Syntax: binNode,
                    ExpressionText: exprText,
                    ReferencedSlots: ImmutableHashSet.Create(targetCol.SourceSlot),
                    ReferencedColumns: ImmutableHashSet.Create(targetCol),
                    Effect: EffectClass.PureTotal,
                    IsSynthesized: true);
                synthesized.Add(synth);

                RecordDecisionOnce(
                    decisions,
                    seenKeys,
                    $"eq-transitive:{nodeId}:{exprText}",
                    new RewriteDecision(
                        RewriteRuleId.PushFilterBelowInnerJoin,
                        nodeId,
                        Admitted: true,
                        RewriteIneligibilityReason.None,
                        $"Derived transitive predicate {exprText} via equivalence class with {srcCol}."));
            }
        }

        return synthesized;
    }

    /// <summary>
    /// Strict transitivity guard for equivalence closure: identical native types or lossless exact integer widening
    /// (<c>Byte</c>/<c>Integer</c>/<c>Long</c>). Never merges floating-point (<c>Single</c>/<c>Double</c>) with
    /// wide exact types (<c>BigInt</c>/<c>Numeric</c>/<c>Currency</c>) where <c>2^53+1 = 2^53</c> breaks transitivity!
    /// </summary>
    private static bool AreEquivalentAccessDomain(LogicalColumnRef a, LogicalColumnRef b, IReadOnlyList<SourceSlot> sources)
    {
        if (a.NativeTypeCode == 0 || b.NativeTypeCode == 0)
        {
            return false;
        }
        bool exactIntPair = IsExactSmallInt(a.NativeTypeCode) && IsExactSmallInt(b.NativeTypeCode);
        if (a.NativeTypeCode != b.NativeTypeCode && !exactIntPair)
        {
            return false;
        }
        // For Text/Memo columns, require exact identical TextSortOrder (never treat null != non-null as compatible).
        if (a.NativeTypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            if (a.SourceSlot >= sources.Count || b.SourceSlot >= sources.Count
                || sources[a.SourceSlot].Table is not { } ta || sources[b.SourceSlot].Table is not { } tb
                || a.ColumnOrdinal >= ta.Columns.Count || b.ColumnOrdinal >= tb.Columns.Count)
            {
                return false;
            }
            TextSortOrder? sa = ta.Columns[a.ColumnOrdinal].TextSort;
            TextSortOrder? sb = tb.Columns[b.ColumnOrdinal].TextSort;
            return sa == sb;
        }
        return true;
    }

    private static bool IsExactSmallInt(byte nativeType) =>
        nativeType is NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long;

    // -------------------------------------------------------------------------
    // Pass 3: Outer-to-Inner Join Reduction & PureTotal Filter Pushdown
    // -------------------------------------------------------------------------
    private static LogicalNode PushFiltersAndReduceOuterJoins(
        LogicalNode node,
        IReadOnlyList<SourceSlot> sources,
        bool enableOuterReduction,
        bool enablePushdown,
        ref int nextId,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        if (node is LogicalFilter filter && !filter.IsHaving && !filter.IsHavingPreFilter)
        {
            LogicalNode child = PushFiltersAndReduceOuterJoins(
                filter.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys);

            // Case A: Filter above Join
            if (child is LogicalJoin join)
            {
                LogicalJoin effectiveJoin = join;

                // 3a. Outer-to-Inner Join Reduction (Rule 4) — ONLY on non-subquery outer joins!
                if (enableOuterReduction && !effectiveJoin.IsSubqueryJoin && effectiveJoin.Kind is LogicalJoinKind.Left or LogicalJoinKind.Right)
                {
                    ImmutableHashSet<int> nullableSlots = effectiveJoin.Kind == LogicalJoinKind.Left
                        ? effectiveJoin.Right.OutputSlots
                        : effectiveJoin.Left.OutputSlots;

                    bool reduced = false;
                    bool hadEffectfulCandidate = false;
                    bool seenNonPureBeforeNullRej = false;
                    string? proofExpr = null;

                    for (int i = 0; i < filter.Predicates.Length; i++)
                    {
                        LogicalPredicate pred = filter.Predicates[i];
                        bool rejectsNull = NullSafety.IsNullRejecting(pred.Syntax, nullableSlots, sources);
                        if (!pred.IsPureTotal)
                        {
                            if (rejectsNull)
                            {
                                hadEffectfulCandidate = true;
                            }
                            seenNonPureBeforeNullRej = true;
                            continue;
                        }
                        if (!rejectsNull)
                        {
                            continue;
                        }
                        if (seenNonPureBeforeNullRej)
                        {
                            hadEffectfulCandidate = true;
                            continue;
                        }
                        reduced = true;
                        proofExpr = pred.ExpressionText;
                        break;
                    }

                    if (reduced)
                    {
                        effectiveJoin = effectiveJoin with { Kind = LogicalJoinKind.Inner, ReducedFromOuter = true };
                        RecordDecisionOnce(
                            decisions,
                            seenKeys,
                            $"outer-to-inner:{effectiveJoin.NodeId}",
                            new RewriteDecision(
                                RewriteRuleId.PushFilterBelowOuterJoinOrReduce,
                                effectiveJoin.NodeId,
                                Admitted: true,
                                RewriteIneligibilityReason.None,
                                $"Reduced {join.Kind} JOIN to INNER JOIN via PureTotal null-rejecting WHERE predicate.",
                                ProofEvidence: $"IsNullRejecting({proofExpr}) == true"));
                    }
                    else if (filter.Predicates.Any(p => p.ReferencedSlots.Overlaps(nullableSlots)))
                    {
                        RecordDecisionOnce(
                            decisions,
                            seenKeys,
                            $"outer-to-inner-refused:{effectiveJoin.NodeId}",
                            new RewriteDecision(
                                RewriteRuleId.PushFilterBelowOuterJoinOrReduce,
                                effectiveJoin.NodeId,
                                Admitted: false,
                                IneligibilityReason: hadEffectfulCandidate
                                    ? RewriteIneligibilityReason.EffectfulDemand
                                    : RewriteIneligibilityReason.UnprovedNullOrRowCoverage,
                                PremiseSummary: hadEffectfulCandidate
                                    ? $"Withheld {join.Kind} -> INNER reduction: effectful/fallible predicate precedes or is the null-rejecting predicate."
                                    : $"Withheld {join.Kind} -> INNER reduction: predicate on nullable side is not proved null-rejecting (T-SQL-22)."));
                    }
                }

                // 3b. Push PureTotal predicates below join (Rule 3) and absorb comma-join WHERE join predicates
                //     into InnerJoin while strictly preserving r-par-1/err-where-evaluation-order!
                if (enablePushdown)
                {
                    var pushLeft = new List<LogicalPredicate>();
                    var pushRight = new List<LogicalPredicate>();
                    var absorbIntoJoin = new List<LogicalPredicate>();
                    var keepAbove = new List<LogicalPredicate>();
                    bool blockedByEarlierEffect = false;

                    for (int i = 0; i < filter.Predicates.Length; i++)
                    {
                        LogicalPredicate pred = filter.Predicates[i];
                        if (blockedByEarlierEffect || !pred.IsPureTotal)
                        {
                            blockedByEarlierEffect = true;
                            keepAbove.Add(pred);
                            if (!pred.IsPureTotal)
                            {
                                RecordDecisionOnce(
                                    decisions,
                                    seenKeys,
                                    $"push-join-effect:{effectiveJoin.NodeId}:{pred.ExpressionText}",
                                    new RewriteDecision(
                                        RewriteRuleId.PushFilterBelowInnerJoin,
                                        effectiveJoin.NodeId,
                                        Admitted: false,
                                        RewriteIneligibilityReason.EffectfulDemand,
                                        $"Pinned {pred.Effect} predicate '{pred.ExpressionText}' (and trailing conjuncts) above join to preserve ACE error/effect order."));
                            }
                            continue;
                        }

                        bool inLeft = pred.ReferencedSlots.Count > 0 && pred.ReferencedSlots.IsSubsetOf(effectiveJoin.Left.OutputSlots);
                        bool inRight = !effectiveJoin.IsSubqueryJoin
                            && pred.ReferencedSlots.Count > 0
                            && pred.ReferencedSlots.IsSubsetOf(effectiveJoin.Right.OutputSlots);
                        bool spansJoinSides = !effectiveJoin.IsSubqueryJoin
                            && effectiveJoin.Kind is LogicalJoinKind.Cross or LogicalJoinKind.Inner
                            && pred.ReferencedSlots.Count >= 2
                            && pred.ReferencedSlots.IsSubsetOf(effectiveJoin.OutputSlots)
                            && pred.ReferencedSlots.Overlaps(effectiveJoin.Left.OutputSlots)
                            && pred.ReferencedSlots.Overlaps(effectiveJoin.Right.OutputSlots);

                        if (inLeft && effectiveJoin.Kind is LogicalJoinKind.Inner or LogicalJoinKind.Cross or LogicalJoinKind.Left or LogicalJoinKind.Semi or LogicalJoinKind.Anti)
                        {
                            pushLeft.Add(pred);
                            RecordDecisionOnce(
                                decisions,
                                seenKeys,
                                $"push-left:{effectiveJoin.NodeId}:{pred.ExpressionText}",
                                new RewriteDecision(
                                    RewriteRuleId.PushFilterBelowInnerJoin,
                                    effectiveJoin.NodeId,
                                    Admitted: true,
                                    RewriteIneligibilityReason.None,
                                    $"Pushed PureTotal predicate '{pred.ExpressionText}' to left child of {effectiveJoin.Kind} join."));
                        }
                        else if (inRight && effectiveJoin.Kind is LogicalJoinKind.Inner or LogicalJoinKind.Cross or LogicalJoinKind.Right)
                        {
                            pushRight.Add(pred);
                            RecordDecisionOnce(
                                decisions,
                                seenKeys,
                                $"push-right:{effectiveJoin.NodeId}:{pred.ExpressionText}",
                                new RewriteDecision(
                                    RewriteRuleId.PushFilterBelowInnerJoin,
                                    effectiveJoin.NodeId,
                                    Admitted: true,
                                    RewriteIneligibilityReason.None,
                                    $"Pushed PureTotal predicate '{pred.ExpressionText}' to right child of {effectiveJoin.Kind} join."));
                        }
                        else if (spansJoinSides)
                        {
                            // Comma-join WHERE absorption (C-2): CrossJoin(A, B) + PureTotal join predicate -> InnerJoin(A, B, ON ...).
                            absorbIntoJoin.Add(pred);
                            RecordDecisionOnce(
                                decisions,
                                seenKeys,
                                $"absorb-join-pred:{effectiveJoin.NodeId}:{pred.ExpressionText}",
                                new RewriteDecision(
                                    RewriteRuleId.PushFilterBelowInnerJoin,
                                    effectiveJoin.NodeId,
                                    Admitted: true,
                                    RewriteIneligibilityReason.None,
                                    effectiveJoin.Kind == LogicalJoinKind.Cross
                                        ? $"Absorbed PureTotal WHERE join predicate '{pred.ExpressionText}' into CrossJoin -> InnerJoin."
                                        : $"Absorbed PureTotal WHERE join predicate '{pred.ExpressionText}' into InnerJoin ON predicates."));
                        }
                        else
                        {
                            keepAbove.Add(pred);
                        }
                    }

                    LogicalNode newLeft = pushLeft.Count > 0
                        ? PushIntoChild(effectiveJoin.Left, pushLeft, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys)
                        : effectiveJoin.Left;
                    LogicalNode newRight = pushRight.Count > 0
                        ? PushIntoChild(effectiveJoin.Right, pushRight, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys)
                        : effectiveJoin.Right;
                    effectiveJoin = effectiveJoin with { Left = newLeft, Right = newRight };

                    if (absorbIntoJoin.Count > 0)
                    {
                        var existingOn = new HashSet<string>(
                            effectiveJoin.JoinPredicates.Select(static p => p.ExpressionText),
                            StringComparer.OrdinalIgnoreCase);
                        var newOnPreds = new List<LogicalPredicate>(absorbIntoJoin.Count);
                        for (int a = 0; a < absorbIntoJoin.Count; a++)
                        {
                            if (existingOn.Add(absorbIntoJoin[a].ExpressionText))
                            {
                                newOnPreds.Add(absorbIntoJoin[a]);
                            }
                        }
                        effectiveJoin = effectiveJoin with
                        {
                            Kind = LogicalJoinKind.Inner,
                            JoinPredicates = newOnPreds.Count > 0
                                ? effectiveJoin.JoinPredicates.AddRange(newOnPreds)
                                : effectiveJoin.JoinPredicates,
                        };
                    }

                    if (keepAbove.Count == 0)
                    {
                        return effectiveJoin;
                    }
                    return filter with { Child = effectiveJoin, Predicates = [.. keepAbove] };
                }

                return filter with { Child = effectiveJoin };
            }

            // Case B: Filter directly above LogicalScan -> absorb leading PureTotal single-table predicates ONLY
            if (enablePushdown && child is LogicalScan scan)
            {
                var pushToScan = new List<LogicalPredicate>();
                var keepAbove = new List<LogicalPredicate>();
                var existing = new HashSet<string>(scan.PushedPredicates.Select(static p => p.ExpressionText), StringComparer.OrdinalIgnoreCase);
                bool blockedByEarlierEffect = false;

                for (int i = 0; i < filter.Predicates.Length; i++)
                {
                    LogicalPredicate pred = filter.Predicates[i];
                    if (!blockedByEarlierEffect && pred.IsPureTotal && pred.ReferencedSlots.IsSubsetOf(scan.OutputSlots))
                    {
                        if (existing.Add(pred.ExpressionText))
                        {
                            pushToScan.Add(pred);
                        }
                    }
                    else
                    {
                        if (!pred.IsPureTotal)
                        {
                            blockedByEarlierEffect = true;
                        }
                        keepAbove.Add(pred);
                    }
                }

                LogicalScan updatedScan = pushToScan.Count > 0
                    ? scan with { PushedPredicates = scan.PushedPredicates.AddRange(pushToScan) }
                    : scan;

                if (keepAbove.Count == 0)
                {
                    return updatedScan;
                }
                return filter with { Child = updatedScan, Predicates = [.. keepAbove] };
            }

            // Case C: Filter directly above DerivedScope (derived table / saved view)
            if (enablePushdown && child is LogicalDerivedScope derived)
            {
                if (CanPushFilterIntoDerived(derived))
                {
                    var pushedInner = new List<LogicalPredicate>();
                    var keepAbove = new List<LogicalPredicate>();
                    bool blockedByEarlierEffect = false;

                    for (int i = 0; i < filter.Predicates.Length; i++)
                    {
                        LogicalPredicate pred = filter.Predicates[i];
                        if (!blockedByEarlierEffect
                            && pred.IsPureTotal
                            && pred.ReferencedSlots.Count == 1
                            && pred.ReferencedSlots.Contains(derived.SourceSlot)
                            && TryRewritePredicateForDerived(pred, derived, out LogicalPredicate? rewritten))
                        {
                            pushedInner.Add(rewritten!);
                            RecordDecisionOnce(
                                decisions,
                                seenKeys,
                                $"push-derived:{derived.NodeId}:{pred.ExpressionText}",
                                new RewriteDecision(
                                    RewriteRuleId.PushFilterBelowInnerJoin,
                                    derived.NodeId,
                                    Admitted: true,
                                    RewriteIneligibilityReason.None,
                                    $"Pushed PureTotal predicate '{pred.ExpressionText}' into derived scope '{derived.ScopeName}'."));
                        }
                        else
                        {
                            if (!pred.IsPureTotal)
                            {
                                blockedByEarlierEffect = true;
                            }
                            keepAbove.Add(pred);
                        }
                    }

                    if (pushedInner.Count > 0)
                    {
                        LogicalNode newInner = InsertFilterAboveScanOrProject(derived.Child, pushedInner, ref nextId);
                        newInner = PushFiltersAndReduceOuterJoins(
                            newInner, derived.InnerBoundSelect.Sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys);
                        LogicalDerivedScope updatedDerived = derived with { Child = newInner };
                        if (keepAbove.Count == 0)
                        {
                            return updatedDerived;
                        }
                        return filter with { Child = updatedDerived, Predicates = [.. keepAbove] };
                    }
                }
            }

            // Case D: Filter directly above SetOp (UNION / UNION ALL) — remap per arm using each arm's BoundSelect!
            if (enablePushdown && child is LogicalSetOp setOp && setOp.ArmBoundSelects.Length == setOp.Arms.Length && setOp.Arms.Length > 0)
            {
                var perArmPushed = new List<LogicalPredicate>[setOp.Arms.Length];
                for (int a = 0; a < setOp.Arms.Length; a++) perArmPushed[a] = [];
                var keepAbove = new List<LogicalPredicate>();
                bool blockedByEarlierEffect = false;
                int pushedCount = 0;

                for (int i = 0; i < filter.Predicates.Length; i++)
                {
                    LogicalPredicate pred = filter.Predicates[i];
                    if (!blockedByEarlierEffect
                        && pred.IsPureTotal
                        && TryRemapPredicateForAllSetOpArms(pred, setOp.ArmBoundSelects, out LogicalPredicate[]? armPreds))
                    {
                        for (int a = 0; a < setOp.Arms.Length; a++)
                        {
                            perArmPushed[a].Add(armPreds![a]);
                        }
                        pushedCount++;
                    }
                    else
                    {
                        if (!pred.IsPureTotal)
                        {
                            blockedByEarlierEffect = true;
                        }
                        keepAbove.Add(pred);
                    }
                }

                if (pushedCount > 0)
                {
                    var newArms = ImmutableArray.CreateBuilder<LogicalNode>(setOp.Arms.Length);
                    for (int a = 0; a < setOp.Arms.Length; a++)
                    {
                        LogicalNode wrapped = InsertFilterAboveScanOrProject(setOp.Arms[a], perArmPushed[a], ref nextId);
                        wrapped = PushFiltersAndReduceOuterJoins(
                            wrapped, setOp.ArmBoundSelects[a].Sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys);
                        newArms.Add(wrapped);
                    }
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"push-union:{setOp.NodeId}",
                        new RewriteDecision(
                            RewriteRuleId.PushFilterBelowInnerJoin,
                            setOp.NodeId,
                            Admitted: true,
                            RewriteIneligibilityReason.None,
                            $"Remapped and pushed {pushedCount} PureTotal predicate(s) into {setOp.Arms.Length} UNION arms."));

                    LogicalSetOp updatedSetOp = setOp with { Arms = newArms.ToImmutable() };
                    if (keepAbove.Count == 0)
                    {
                        return updatedSetOp;
                    }
                    return filter with { Child = updatedSetOp, Predicates = [.. keepAbove] };
                }
            }

            return filter with { Child = child };
        }

        // Recurse into non-filter nodes using each nested scope's OWN SourceSlot list!
        switch (node)
        {
            case LogicalFilter having:
                return having with
                {
                    Child = PushFiltersAndReduceOuterJoins(having.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalJoin j:
            {
                IReadOnlyList<SourceSlot> rightSources = j.IsSubqueryJoin && j.RightSubqueryBound is not null
                    ? j.RightSubqueryBound.Sources
                    : sources;
                return j with
                {
                    Left = PushFiltersAndReduceOuterJoins(j.Left, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                    Right = PushFiltersAndReduceOuterJoins(j.Right, rightSources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            }
            case LogicalDerivedScope d:
                return d with
                {
                    Child = PushFiltersAndReduceOuterJoins(d.Child, d.InnerBoundSelect.Sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalProject p:
                return p with
                {
                    Child = PushFiltersAndReduceOuterJoins(p.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalAggregate a:
                return a with
                {
                    Child = PushFiltersAndReduceOuterJoins(a.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalDistinct dist:
                return dist with
                {
                    Child = PushFiltersAndReduceOuterJoins(dist.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalSort s:
                return s with
                {
                    Child = PushFiltersAndReduceOuterJoins(s.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalTop t:
                return t with
                {
                    Child = PushFiltersAndReduceOuterJoins(t.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalCrosstab x:
                return x with
                {
                    Child = PushFiltersAndReduceOuterJoins(x.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalSubqueryApply sub:
                return sub with
                {
                    Child = PushFiltersAndReduceOuterJoins(sub.Child, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                    SubqueryPlan = PushFiltersAndReduceOuterJoins(sub.SubqueryPlan, sub.SubqueryBoundSelect.Sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys),
                };
            case LogicalSetOp setOp:
                return PushFiltersSetOpArms(setOp, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys);
            default:
                return node;
        }
    }

    private static LogicalSetOp PushFiltersSetOpArms(
        LogicalSetOp setOp,
        IReadOnlyList<SourceSlot> sources,
        bool enableOuterReduction,
        bool enablePushdown,
        ref int nextId,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        var arms = ImmutableArray.CreateBuilder<LogicalNode>(setOp.Arms.Length);
        for (int i = 0; i < setOp.Arms.Length; i++)
        {
            IReadOnlyList<SourceSlot> armSources = i < setOp.ArmBoundSelects.Length
                ? setOp.ArmBoundSelects[i].Sources
                : sources;
            arms.Add(PushFiltersAndReduceOuterJoins(setOp.Arms[i], armSources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys));
        }
        return setOp with { Arms = arms.ToImmutable() };
    }

    private static bool TryRemapPredicateForAllSetOpArms(
        LogicalPredicate pred,
        ImmutableArray<BoundSelect> armBounds,
        out LogicalPredicate[]? remapped)
    {
        remapped = null;
        if (armBounds.IsDefaultOrEmpty)
        {
            return false;
        }
        if (pred.Syntax.Kind != SyntaxKind.Binary
            || pred.Syntax.Left is not { Kind: SyntaxKind.Name, Text: { Length: > 0 } colName }
            || pred.Syntax.Right is not { Kind: SyntaxKind.Literal } lit)
        {
            return false;
        }

        // Resolve output column ordinal from arm 0 (UNION output column names come from the first arm).
        BoundSelect arm0 = armBounds[0];
        int dot = colName.LastIndexOf('.');
        string leaf = NullSafety.StripBrackets(dot >= 0 ? colName[(dot + 1)..] : colName);
        int outputIndex = -1;
        for (int c = 0; c < arm0.Columns.Count; c++)
        {
            if (string.Equals(arm0.Columns[c].Name, leaf, StringComparison.OrdinalIgnoreCase))
            {
                outputIndex = c;
                break;
            }
        }
        if (outputIndex < 0)
        {
            return false;
        }

        var result = new LogicalPredicate[armBounds.Length];
        for (int a = 0; a < armBounds.Length; a++)
        {
            BoundSelect arm = armBounds[a];
            if (arm.Sources.Count != 1 || arm.Sources[0].Subquery is not null || arm.Grouped || arm.Top is not null || outputIndex >= arm.Columns.Count)
            {
                return false;
            }
            ResultColumn rc = arm.Columns[outputIndex];
            if (rc.Origin != ColumnOrigin.BaseColumn || rc.SourceColumn is not { SourceIndex: 0 } sc)
            {
                return false;
            }
            var newLeft = new SyntaxNode { Kind = SyntaxKind.Name, Text = sc.Column.Name };
            var newBin = new SyntaxNode
            {
                Kind = SyntaxKind.Binary,
                Operation = pred.Syntax.Operation,
                Left = newLeft,
                Right = lit,
            };
            var colRef = new LogicalColumnRef(0, sc.Column.Ordinal, sc.Column.PhysicalNumber, sc.Column.Name, sc.Column.TypeCode);
            result[a] = new LogicalPredicate(
                Syntax: newBin,
                ExpressionText: LogicalPlanBuilder.FormatSyntaxBrief(newBin),
                ReferencedSlots: ImmutableHashSet.Create(0),
                ReferencedColumns: ImmutableHashSet.Create(colRef),
                Effect: EffectClass.PureTotal,
                IsSynthesized: true);
        }

        remapped = result;
        return true;
    }

    private static LogicalNode PushIntoChild(
        LogicalNode child,
        List<LogicalPredicate> preds,
        IReadOnlyList<SourceSlot> sources,
        bool enableOuterReduction,
        bool enablePushdown,
        ref int nextId,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        var wrapper = new LogicalFilter(
            NodeId: nextId++,
            Contract: child.Contract,
            Child: child,
            Predicates: [.. preds],
            IsHaving: false);
        return PushFiltersAndReduceOuterJoins(wrapper, sources, enableOuterReduction, enablePushdown, ref nextId, decisions, seenKeys);
    }

    private static bool CanPushFilterIntoDerived(LogicalDerivedScope derived)
    {
        BoundSelect inner = derived.InnerBoundSelect;
        if (inner.Top is not null
            || inner.Grouped
            || inner.IsUnion
            || inner.IsCrosstab
            || inner.Predicate != SelectPredicate.All
            || derived.Contract.Effect != EffectClass.PureTotal)
        {
            return false;
        }
        return true;
    }

    private static bool TryRewritePredicateForDerived(
        LogicalPredicate pred,
        LogicalDerivedScope derived,
        out LogicalPredicate? rewritten)
    {
        rewritten = null;
        BoundSelect inner = derived.InnerBoundSelect;
        if (inner.Sources.Count != 1 || inner.Sources[0].Subquery is not null)
        {
            return false;
        }
        if (pred.Syntax.Kind == SyntaxKind.Binary
            && pred.Syntax.Left is { Kind: SyntaxKind.Name, Text: { Length: > 0 } colName }
            && pred.Syntax.Right is { Kind: SyntaxKind.Literal } lit)
        {
            if (TryMapDerivedColumnToBase(colName, inner, out ColumnDescriptor? baseCol))
            {
                var newLeft = new SyntaxNode { Kind = SyntaxKind.Name, Text = baseCol!.Name };
                var newBin = new SyntaxNode
                {
                    Kind = SyntaxKind.Binary,
                    Operation = pred.Syntax.Operation,
                    Left = newLeft,
                    Right = lit,
                };
                var colRef = new LogicalColumnRef(0, baseCol.Ordinal, baseCol.PhysicalNumber, baseCol.Name, baseCol.TypeCode);
                rewritten = new LogicalPredicate(
                    Syntax: newBin,
                    ExpressionText: LogicalPlanBuilder.FormatSyntaxBrief(newBin),
                    ReferencedSlots: ImmutableHashSet.Create(0),
                    ReferencedColumns: ImmutableHashSet.Create(colRef),
                    Effect: EffectClass.PureTotal,
                    IsSynthesized: true);
                return true;
            }
        }
        else if (pred.Syntax.Kind == SyntaxKind.IsNull
            && pred.Syntax.Left is { Kind: SyntaxKind.Name, Text: { Length: > 0 } nullColName })
        {
            if (TryMapDerivedColumnToBase(nullColName, inner, out ColumnDescriptor? baseCol))
            {
                var newLeft = new SyntaxNode { Kind = SyntaxKind.Name, Text = baseCol!.Name };
                var newIsNull = new SyntaxNode
                {
                    Kind = SyntaxKind.IsNull,
                    Negated = pred.Syntax.Negated,
                    Left = newLeft,
                };
                var colRef = new LogicalColumnRef(0, baseCol.Ordinal, baseCol.PhysicalNumber, baseCol.Name, baseCol.TypeCode);
                rewritten = new LogicalPredicate(
                    Syntax: newIsNull,
                    ExpressionText: LogicalPlanBuilder.FormatSyntaxBrief(newIsNull),
                    ReferencedSlots: ImmutableHashSet.Create(0),
                    ReferencedColumns: ImmutableHashSet.Create(colRef),
                    Effect: EffectClass.PureTotal,
                    IsSynthesized: true);
                return true;
            }
        }
        return false;
    }

    private static bool TryMapDerivedColumnToBase(string rawName, BoundSelect inner, out ColumnDescriptor? baseCol)
    {
        baseCol = null;
        int sep = Math.Max(rawName.LastIndexOf('.'), rawName.LastIndexOf('!'));
        string leaf = NullSafety.StripBrackets(sep >= 0 ? rawName[(sep + 1)..] : rawName);
        for (int i = 0; i < inner.Columns.Count; i++)
        {
            ResultColumn rc = inner.Columns[i];
            if (string.Equals(rc.Name, leaf, StringComparison.OrdinalIgnoreCase)
                && rc.Origin == ColumnOrigin.BaseColumn
                && rc.SourceColumn is { SourceIndex: 0 } sc)
            {
                baseCol = sc.Column;
                return true;
            }
        }
        return false;
    }

    private static LogicalNode InsertFilterAboveScanOrProject(LogicalNode innerRoot, List<LogicalPredicate> preds, ref int nextId)
    {
        if (innerRoot is LogicalProject proj)
        {
            var filter = new LogicalFilter(
                NodeId: nextId++,
                Contract: proj.Child.Contract,
                Child: proj.Child,
                Predicates: [.. preds],
                IsHaving: false);
            return proj with { Child = filter };
        }
        return new LogicalFilter(
            NodeId: nextId++,
            Contract: innerRoot.Contract,
            Child: innerRoot,
            Predicates: [.. preds],
            IsHaving: false);
    }

    // -------------------------------------------------------------------------
    // Pass 4: Column / Projection Pruning (strictly per-scope requiredBySlot!)
    // -------------------------------------------------------------------------
    private static LogicalNode PruneProjectionsAndScanColumns(
        LogicalNode root,
        BoundSelect bound,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        var requiredBySlot = new Dictionary<int, HashSet<int>>();
        void MarkRequired(LogicalColumnRef col)
        {
            if (!requiredBySlot.TryGetValue(col.SourceSlot, out HashSet<int>? set))
            {
                set = [];
                requiredBySlot[col.SourceSlot] = set;
            }
            set.Add(col.ColumnOrdinal);
        }

        GatherRequiredColumnsInCurrentScope(root, bound, MarkRequired);
        return ApplyScanColumnPruning(root, bound, requiredBySlot, decisions, seenKeys);
    }

    private static void GatherRequiredColumnsInCurrentScope(
        LogicalNode node,
        BoundSelect bound,
        Action<LogicalColumnRef> markRequired)
    {
        switch (node)
        {
            case LogicalProject proj:
                for (int i = 0; i < proj.Projections.Length; i++)
                {
                    LogicalProjection lp = proj.Projections[i];
                    if (lp.IsPruned && lp.Effect == EffectClass.PureTotal)
                    {
                        continue;
                    }
                    foreach (LogicalColumnRef c in lp.ReferencedColumns)
                    {
                        markRequired(c);
                    }
                }
                break;

            case LogicalFilter f:
                for (int i = 0; i < f.Predicates.Length; i++)
                {
                    foreach (LogicalColumnRef c in f.Predicates[i].ReferencedColumns)
                    {
                        markRequired(c);
                    }
                }
                break;

            case LogicalScan scan:
                for (int i = 0; i < scan.PushedPredicates.Length; i++)
                {
                    foreach (LogicalColumnRef c in scan.PushedPredicates[i].ReferencedColumns)
                    {
                        markRequired(c);
                    }
                }
                break;

            case LogicalJoin j:
                for (int i = 0; i < j.JoinPredicates.Length; i++)
                {
                    foreach (LogicalColumnRef c in j.JoinPredicates[i].ReferencedColumns)
                    {
                        markRequired(c);
                    }
                }
                break;

            case LogicalAggregate agg:
                for (int i = 0; i < agg.Aggregates.Length; i++)
                {
                    foreach (LogicalColumnRef c in agg.Aggregates[i].ReferencedColumns)
                    {
                        markRequired(c);
                    }
                }
                for (int i = 0; i < bound.Keys.Count; i++)
                {
                    foreach (ColumnBinding cb in bound.Keys[i].Fields)
                    {
                        markRequired(new LogicalColumnRef(cb.Source, cb.Column.Ordinal, cb.Column.PhysicalNumber, cb.Column.Name, cb.Column.TypeCode));
                    }
                }
                break;

            case LogicalSort:
                for (int i = 0; i < bound.Order.Count; i++)
                {
                    foreach (ColumnBinding cb in bound.Order[i].Program.Fields)
                    {
                        markRequired(new LogicalColumnRef(cb.Source, cb.Column.Ordinal, cb.Column.PhysicalNumber, cb.Column.Name, cb.Column.TypeCode));
                    }
                }
                break;
        }

        // Correlated outer bindings belong to this outer scope.
        for (int i = 0; i < bound.Subqueries.Count; i++)
        {
            foreach (OuterBinding ob in bound.Subqueries[i].OuterBindings)
            {
                foreach (ColumnBinding cb in ob.Expression.Fields)
                {
                    markRequired(new LogicalColumnRef(cb.Source, cb.Column.Ordinal, cb.Column.PhysicalNumber, cb.Column.Name, cb.Column.TypeCode));
                }
            }
        }

        // NEVER cross nested scope boundaries into the same requiredBySlot dictionary!
        if (node is LogicalDerivedScope or LogicalSetOp)
        {
            return;
        }
        if (node is LogicalSubqueryApply sub)
        {
            GatherRequiredColumnsInCurrentScope(sub.Child, bound, markRequired);
            return;
        }
        if (node is LogicalJoin sqJoin && sqJoin.IsSubqueryJoin)
        {
            GatherRequiredColumnsInCurrentScope(sqJoin.Left, bound, markRequired);
            return;
        }

        IReadOnlyList<LogicalNode> kids = node.Children;
        for (int i = 0; i < kids.Count; i++)
        {
            GatherRequiredColumnsInCurrentScope(kids[i], bound, markRequired);
        }
    }

    private static LogicalNode ApplyScanColumnPruning(
        LogicalNode node,
        BoundSelect bound,
        Dictionary<int, HashSet<int>> requiredBySlot,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        if (node is LogicalScan scan)
        {
            if (scan.Contract.Provenance.RequiresBaseRowIds)
            {
                if (requiredBySlot.TryGetValue(scan.SourceSlot, out HashSet<int>? req) && req.Count < scan.Table.Columns.Count)
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"prune-prov:{scan.NodeId}",
                        new RewriteDecision(
                            RewriteRuleId.PruneDisplayedExpression,
                            scan.NodeId,
                            Admitted: false,
                            RewriteIneligibilityReason.UpdateProvenanceRequired,
                            $"Retained base-row provenance on scan s{scan.SourceSlot}:{scan.TableName} ({scan.Contract.Provenance.Describe()})."));
                }
                return scan;
            }

            if (requiredBySlot.TryGetValue(scan.SourceSlot, out HashSet<int>? needed))
            {
                ImmutableHashSet<int> prunedSet = [.. needed.Where(ord => ord >= 0 && ord < scan.Table.Columns.Count)];
                if (prunedSet.Count < scan.Table.Columns.Count)
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"prune-cols:{scan.NodeId}:{prunedSet.Count}",
                        new RewriteDecision(
                            RewriteRuleId.PruneDisplayedExpression,
                            scan.NodeId,
                            Admitted: true,
                            RewriteIneligibilityReason.None,
                            $"Pruned scan s{scan.SourceSlot}:{scan.TableName} columns to {prunedSet.Count}/{scan.Table.Columns.Count} required columns."));
                }
                return scan with { RequiredColumnOrdinals = prunedSet };
            }
            return scan;
        }

        if (node is LogicalProject proj)
        {
            for (int i = 0; i < proj.Projections.Length; i++)
            {
                LogicalProjection lp = proj.Projections[i];
                if (lp.IsPruned && lp.Effect != EffectClass.PureTotal)
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"prune-effect:{proj.NodeId}:{lp.OutputIndex}",
                        new RewriteDecision(
                            RewriteRuleId.PruneDisplayedExpression,
                            proj.NodeId,
                            Admitted: false,
                            RewriteIneligibilityReason.EffectfulDemand,
                            $"Preserved projection '{lp.Name}' due to {lp.Effect} effect class."));
                }
            }
            return proj with { Child = ApplyScanColumnPruning(proj.Child, bound, requiredBySlot, decisions, seenKeys) };
        }

        switch (node)
        {
            case LogicalFilter f:
                return f with { Child = ApplyScanColumnPruning(f.Child, bound, requiredBySlot, decisions, seenKeys) };
            case LogicalJoin j:
            {
                LogicalNode newLeft = ApplyScanColumnPruning(j.Left, bound, requiredBySlot, decisions, seenKeys);
                LogicalNode newRight = j.IsSubqueryJoin && j.RightSubqueryBound is not null
                    ? PruneProjectionsAndScanColumns(j.Right, j.RightSubqueryBound, decisions, seenKeys)
                    : ApplyScanColumnPruning(j.Right, bound, requiredBySlot, decisions, seenKeys);
                return j with { Left = newLeft, Right = newRight };
            }
            case LogicalDerivedScope d:
            {
                LogicalNode innerChild = d.Child;
                if (d.SourceSlot >= 0
                    && d.SourceSlot < bound.Sources.Count
                    && bound.Sources[d.SourceSlot].ReferencedColumns is { } refCols
                    && innerChild is LogicalProject innerProj)
                {
                    var updated = ImmutableArray.CreateBuilder<LogicalProjection>(innerProj.Projections.Length);
                    bool changed = false;
                    for (int i = 0; i < innerProj.Projections.Length; i++)
                    {
                        LogicalProjection lp = innerProj.Projections[i];
                        bool isReferenced = i < refCols.Length ? refCols[i] : true;
                        if (!isReferenced && !lp.IsPruned)
                        {
                            if (lp.Effect != EffectClass.PureTotal)
                            {
                                RecordDecisionOnce(
                                    decisions,
                                    seenKeys,
                                    $"prune-derived-effect:{innerProj.NodeId}:{lp.OutputIndex}",
                                    new RewriteDecision(
                                        RewriteRuleId.PruneDisplayedExpression,
                                        innerProj.NodeId,
                                        Admitted: false,
                                        RewriteIneligibilityReason.EffectfulDemand,
                                        $"Preserved unreferenced derived projection '{lp.Name}' due to {lp.Effect} effect class."));
                                updated.Add(lp);
                            }
                            else
                            {
                                RecordDecisionOnce(
                                    decisions,
                                    seenKeys,
                                    $"prune-derived-pure:{innerProj.NodeId}:{lp.OutputIndex}",
                                    new RewriteDecision(
                                        RewriteRuleId.PruneDisplayedExpression,
                                        innerProj.NodeId,
                                        Admitted: true,
                                        RewriteIneligibilityReason.None,
                                        $"Pruned unreferenced pure derived projection '{lp.Name}'."));
                                updated.Add(lp with { IsPruned = true });
                                changed = true;
                            }
                        }
                        else
                        {
                            updated.Add(lp);
                        }
                    }
                    if (changed)
                    {
                        innerChild = innerProj with { Projections = updated.ToImmutable() };
                    }
                }
                return d with { Child = PruneProjectionsAndScanColumns(innerChild, d.InnerBoundSelect, decisions, seenKeys) };
            }
            case LogicalAggregate a:
                return a with { Child = ApplyScanColumnPruning(a.Child, bound, requiredBySlot, decisions, seenKeys) };
            case LogicalDistinct dist:
                return dist with { Child = ApplyScanColumnPruning(dist.Child, bound, requiredBySlot, decisions, seenKeys) };
            case LogicalSort s:
                return s with { Child = ApplyScanColumnPruning(s.Child, bound, requiredBySlot, decisions, seenKeys) };
            case LogicalTop t:
                return t with { Child = ApplyScanColumnPruning(t.Child, bound, requiredBySlot, decisions, seenKeys) };
            case LogicalCrosstab x:
                return x with { Child = ApplyScanColumnPruning(x.Child, bound, requiredBySlot, decisions, seenKeys) };
            case LogicalSubqueryApply sub:
                return sub with
                {
                    Child = ApplyScanColumnPruning(sub.Child, bound, requiredBySlot, decisions, seenKeys),
                    SubqueryPlan = PruneProjectionsAndScanColumns(sub.SubqueryPlan, sub.SubqueryBoundSelect, decisions, seenKeys),
                };
            case LogicalSetOp setOp:
            {
                var arms = ImmutableArray.CreateBuilder<LogicalNode>(setOp.Arms.Length);
                for (int i = 0; i < setOp.Arms.Length; i++)
                {
                    BoundSelect armBound = i < setOp.ArmBoundSelects.Length ? setOp.ArmBoundSelects[i] : bound;
                    arms.Add(PruneProjectionsAndScanColumns(setOp.Arms[i], armBound, decisions, seenKeys));
                }
                return setOp with { Arms = arms.ToImmutable() };
            }
            default:
                return node;
        }
    }

    // -------------------------------------------------------------------------
    // Pass 5: Subquery Unnesting / Decorrelation (EXISTS, NOT EXISTS, IN, NOT IN, Scalar Agg)
    // -------------------------------------------------------------------------
    private static void RecordGatedSubqueryUnnestingDecisions(
        LogicalNode node,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        if (node is LogicalSubqueryApply apply)
        {
            RecordDecisionOnce(
                decisions,
                seenKeys,
                $"unnest-gated-default:{apply.NodeId}",
                new RewriteDecision(
                    RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                    apply.NodeId,
                    Admitted: false,
                    RewriteIneligibilityReason.UnprovedCorrelationOrCardinality,
                    $"Withheld unnesting of {apply.SubqueryKindName} subquery #{apply.SubqueryIndex}: subquery unnesting is gated off by default (C-1) until full M1 predicate extraction and Op.Subquery substitution lands."));
        }
        IReadOnlyList<LogicalNode> kids = node.Children;
        for (int i = 0; i < kids.Count; i++)
        {
            RecordGatedSubqueryUnnestingDecisions(kids[i], decisions, seenKeys);
        }
    }

    private static LogicalNode UnnestSubqueries(
        LogicalNode node,
        BoundSelect bound,
        ref int nextId,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        if (node is LogicalSubqueryApply apply)
        {
            LogicalNode child = UnnestSubqueries(apply.Child, bound, ref nextId, decisions, seenKeys);
            LogicalNode innerOpt = UnnestSubqueries(apply.SubqueryPlan, apply.SubqueryBoundSelect, ref nextId, decisions, seenKeys);
            if (apply.SubqueryIndex < 0 || apply.SubqueryIndex >= bound.Subqueries.Count)
            {
                return apply with { Child = child, SubqueryPlan = innerOpt };
            }

            BoundSubquery sub = bound.Subqueries[apply.SubqueryIndex];
            BoundSelect inner = sub.Plan;

            // Strict safety gates (Book v1.3 II-11 §34, T-SQL-28, T-SQL-30):
            // 1. EffectClass must be PureTotal on inner query, outer bindings, AND outer LHS expression!
            EffectClass innerEff = SemanticContractClassifier.ClassifySelectEffect(inner, bound.Sources);
            bool outerBindingsPure = sub.OuterBindings.All(ob =>
                SemanticContractClassifier.ClassifyExpression(ob.Expression, null, bound.Sources) == EffectClass.PureTotal);

            if (innerEff != EffectClass.PureTotal || !outerBindingsPure || apply.OuterLhsEffect != EffectClass.PureTotal)
            {
                RecordDecisionOnce(
                    decisions,
                    seenKeys,
                    $"unnest-effect:{apply.NodeId}",
                    new RewriteDecision(
                        RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                        apply.NodeId,
                        Admitted: false,
                        RewriteIneligibilityReason.EffectfulDemand,
                        $"Withheld unnesting of {sub.Kind} subquery #{apply.SubqueryIndex}: inner/outer EffectClass is not PureTotal."));
                return apply with { Child = child, SubqueryPlan = innerOpt };
            }

            // 2. Disallow unnesting when inner query has TOP (unless DecorrelatedTop), UNION, CROSSTAB, or nested subqueries.
            if (inner.IsUnion || inner.IsCrosstab || inner.Subqueries.Count > 0 || (inner.Top is not null && sub.DecorrelatedTop is null))
            {
                RecordDecisionOnce(
                    decisions,
                    seenKeys,
                    $"unnest-shape:{apply.NodeId}",
                    new RewriteDecision(
                        RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                        apply.NodeId,
                        Admitted: false,
                        RewriteIneligibilityReason.UnprovedCorrelationOrCardinality,
                        $"Withheld unnesting of {sub.Kind} subquery #{apply.SubqueryIndex}: inner shape (TOP/UNION/CROSSTAB/nested subquery) requires Apply."));
                return apply with { Child = child, SubqueryPlan = innerOpt };
            }

            // 3. Unnest EXISTS / NOT EXISTS -> Semi / Anti join ONLY when top-level WHERE conjunct!
            if (sub.Kind == SubqueryKind.Exists && !inner.Grouped)
            {
                if (!apply.IsTopLevelWhereConjunct)
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"unnest-disjunction:{apply.NodeId}",
                        new RewriteDecision(
                            RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                            apply.NodeId,
                            Admitted: false,
                            RewriteIneligibilityReason.UnprovedCorrelationOrCardinality,
                            $"Withheld EXISTS unnesting for subquery #{apply.SubqueryIndex}: not a top-level WHERE conjunct (e.g. inside OR or SELECT)."));
                    return apply with { Child = child, SubqueryPlan = innerOpt };
                }

                LogicalJoinKind joinKind = apply.IsNegated ? LogicalJoinKind.Anti : LogicalJoinKind.Semi;
                RecordDecisionOnce(
                    decisions,
                    seenKeys,
                    $"unnest-exists:{apply.NodeId}",
                    new RewriteDecision(
                        RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                        apply.NodeId,
                        Admitted: true,
                        RewriteIneligibilityReason.None,
                        $"Unnested {(apply.IsNegated ? "NOT EXISTS" : "EXISTS")} subquery #{apply.SubqueryIndex} to {joinKind} join."));
                return new LogicalJoin(
                    NodeId: nextId++,
                    Contract: apply.Contract,
                    Kind: joinKind,
                    Left: child,
                    Right: innerOpt,
                    JoinPredicates: ImmutableArray<LogicalPredicate>.Empty,
                    NullAwareAnti: false,
                    IsSubqueryJoin: true,
                    RightSubqueryBound: inner);
            }

            // 4. Unnest IN / NOT (x IN ...) / NOT IN -> Semi or 3VL Null-Aware Anti join ONLY when top-level WHERE conjunct!
            if (sub.Kind is SubqueryKind.In or SubqueryKind.NotIn && !inner.Grouped && inner.Columns.Count == 1)
            {
                if (!apply.IsTopLevelWhereConjunct)
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"unnest-in-nonconjunct:{apply.NodeId}",
                        new RewriteDecision(
                            RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                            apply.NodeId,
                            Admitted: false,
                            RewriteIneligibilityReason.UnprovedCorrelationOrCardinality,
                            $"Withheld {sub.Kind} unnesting for subquery #{apply.SubqueryIndex}: not a top-level WHERE conjunct."));
                    return apply with { Child = child, SubqueryPlan = innerOpt };
                }

                bool effectiveNotIn = sub.Kind == SubqueryKind.NotIn || apply.IsNegated;
                if (!effectiveNotIn)
                {
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"unnest-in:{apply.NodeId}",
                        new RewriteDecision(
                            RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                            apply.NodeId,
                            Admitted: true,
                            RewriteIneligibilityReason.None,
                            $"Unnested IN subquery #{apply.SubqueryIndex} to Semi join."));
                    return new LogicalJoin(
                        NodeId: nextId++,
                        Contract: apply.Contract,
                        Kind: LogicalJoinKind.Semi,
                        Left: child,
                        Right: innerOpt,
                        JoinPredicates: ImmutableArray<LogicalPredicate>.Empty,
                        NullAwareAnti: false,
                        IsSubqueryJoin: true,
                        RightSubqueryBound: inner);
                }
                else
                {
                    bool innerNotNull = IsSingleProjectedColumnProvablyNotNull(inner);
                    RecordDecisionOnce(
                        decisions,
                        seenKeys,
                        $"unnest-notin:{apply.NodeId}",
                        new RewriteDecision(
                            RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                            apply.NodeId,
                            Admitted: true,
                            RewriteIneligibilityReason.None,
                            $"Unnested NOT IN subquery #{apply.SubqueryIndex} to 3VL Null-Aware Anti join (innerNotNull={innerNotNull}, T-SQL-28).",
                            ProofEvidence: innerNotNull ? "InnerKeyProvablyNotNull=true" : "NullAwareAnti=true (3VL NULL check required)"));
                    return new LogicalJoin(
                        NodeId: nextId++,
                        Contract: apply.Contract,
                        Kind: LogicalJoinKind.Anti,
                        Left: child,
                        Right: innerOpt,
                        JoinPredicates: ImmutableArray<LogicalPredicate>.Empty,
                        NullAwareAnti: true,
                        InnerKeyProvablyNotNull: innerNotNull,
                        IsSubqueryJoin: true,
                        RightSubqueryBound: inner);
                }
            }

            // 5. Unnest correlated grouped scalar aggregate subquery -> Left join with inner Aggregate
            // Require explicit WHERE equality correlation (inner.col = outer.col) and preserve Count(*) -> 0 semantics!
            if (sub.Kind == SubqueryKind.Scalar
                && inner.Grouped
                && !inner.HasGroupBy
                && inner.Having is null
                && inner.Columns.Count == 1
                && inner.Aggregates.Count == 1
                && !SemanticContractClassifier.IsOrderSensitiveAggregate(inner.Aggregates[0])
                && sub.OuterBindings.Count == 1
                && HasWhereEqualityCorrelationOnly(inner, bound.Sources))
            {
                bool coalesceCount = inner.Aggregates[0].Kind is AggregateKind.Count or AggregateKind.CountRows;
                RecordDecisionOnce(
                    decisions,
                    seenKeys,
                    $"unnest-scalar-agg:{apply.NodeId}",
                    new RewriteDecision(
                        RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                        apply.NodeId,
                        Admitted: true,
                        RewriteIneligibilityReason.None,
                        $"Unnested correlated scalar aggregate ({inner.Aggregates[0].Kind}) subquery #{apply.SubqueryIndex} to Left grouped join{(coalesceCount ? " with Coalesce(0)" : "")}."));
                return new LogicalJoin(
                    NodeId: nextId++,
                    Contract: apply.Contract,
                    Kind: LogicalJoinKind.Left,
                    Left: child,
                    Right: innerOpt,
                    JoinPredicates: ImmutableArray<LogicalPredicate>.Empty,
                    IsSubqueryJoin: true,
                    CoalesceCountToZero: coalesceCount,
                    RightSubqueryBound: inner);
            }

            RecordDecisionOnce(
                decisions,
                seenKeys,
                $"unnest-withheld:{apply.NodeId}",
                new RewriteDecision(
                    RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                    apply.NodeId,
                    Admitted: false,
                    RewriteIneligibilityReason.UnprovedCorrelationOrCardinality,
                    $"Retained SubqueryApply for {sub.Kind} subquery #{apply.SubqueryIndex}: general cardinality/correlation proof not met."));
            return apply with { Child = child, SubqueryPlan = innerOpt };
        }

        switch (node)
        {
            case LogicalFilter f:
                return f with { Child = UnnestSubqueries(f.Child, bound, ref nextId, decisions, seenKeys) };
            case LogicalJoin j:
            {
                LogicalNode left = UnnestSubqueries(j.Left, bound, ref nextId, decisions, seenKeys);
                LogicalNode right = j.IsSubqueryJoin && j.RightSubqueryBound is not null
                    ? UnnestSubqueries(j.Right, j.RightSubqueryBound, ref nextId, decisions, seenKeys)
                    : UnnestSubqueries(j.Right, bound, ref nextId, decisions, seenKeys);
                return j with { Left = left, Right = right };
            }
            case LogicalDerivedScope d:
                return d with { Child = UnnestSubqueries(d.Child, d.InnerBoundSelect, ref nextId, decisions, seenKeys) };
            case LogicalProject p:
                return p with { Child = UnnestSubqueries(p.Child, bound, ref nextId, decisions, seenKeys) };
            case LogicalAggregate a:
                return a with { Child = UnnestSubqueries(a.Child, bound, ref nextId, decisions, seenKeys) };
            case LogicalDistinct dist:
                return dist with { Child = UnnestSubqueries(dist.Child, bound, ref nextId, decisions, seenKeys) };
            case LogicalSort s:
                return s with { Child = UnnestSubqueries(s.Child, bound, ref nextId, decisions, seenKeys) };
            case LogicalTop t:
                return t with { Child = UnnestSubqueries(t.Child, bound, ref nextId, decisions, seenKeys) };
            case LogicalCrosstab x:
                return x with { Child = UnnestSubqueries(x.Child, bound, ref nextId, decisions, seenKeys) };
            case LogicalSetOp setOp:
                return UnnestSetOpArms(setOp, bound, ref nextId, decisions, seenKeys);
            default:
                return node;
        }
    }

    private static LogicalSetOp UnnestSetOpArms(
        LogicalSetOp setOp,
        BoundSelect bound,
        ref int nextId,
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys)
    {
        var arms = ImmutableArray.CreateBuilder<LogicalNode>(setOp.Arms.Length);
        for (int i = 0; i < setOp.Arms.Length; i++)
        {
            BoundSelect armBound = i < setOp.ArmBoundSelects.Length ? setOp.ArmBoundSelects[i] : bound;
            arms.Add(UnnestSubqueries(setOp.Arms[i], armBound, ref nextId, decisions, seenKeys));
        }
        return setOp with { Arms = arms.ToImmutable() };
    }

    private static bool HasWhereEqualityCorrelationOnly(BoundSelect inner, IReadOnlyList<SourceSlot> outerSources)
    {
        // Outer slot must not be used in SELECT projection or aggregate argument (e.g. `Sum(Amount) + Outer.Tier`).
        if (inner.Columns[0].Program.UsesSlotInRange(BoundSelect.OuterSlot0, BoundSelect.DerivedSlot0))
        {
            return false;
        }
        if (inner.Aggregates[0].Argument is { } aggArg && aggArg.UsesSlotInRange(BoundSelect.OuterSlot0, BoundSelect.DerivedSlot0))
        {
            return false;
        }
        if (inner.Where is null || inner.Syntax.Where?.Syntax.Root is not { } whereRoot)
        {
            return false;
        }
        var conjuncts = new List<SyntaxNode>(4);
        LogicalPlanBuilder.FlattenAnd(whereRoot, conjuncts);
        bool foundEquiCorr = false;
        for (int i = 0; i < conjuncts.Count; i++)
        {
            SyntaxNode c = conjuncts[i];
            if (c.Kind == SyntaxKind.Binary && c.Operation == ScalarOperation.Equal && c.Left is { Kind: SyntaxKind.Name, Text: { } lt } && c.Right is { Kind: SyntaxKind.Name, Text: { } rt })
            {
                bool leftInner = NullSafety.TryResolveSlotIndex(lt, inner.Sources, out _);
                bool rightInner = NullSafety.TryResolveSlotIndex(rt, inner.Sources, out _);
                bool leftOuter = !leftInner && NullSafety.TryResolveSlotIndex(lt, outerSources, out _);
                bool rightOuter = !rightInner && NullSafety.TryResolveSlotIndex(rt, outerSources, out _);
                if ((leftInner && rightOuter) || (rightInner && leftOuter))
                {
                    foundEquiCorr = true;
                }
            }
        }
        return foundEquiCorr;
    }

    private static bool IsSingleProjectedColumnProvablyNotNull(BoundSelect inner)
    {
        if (inner.Columns.Count != 1 || inner.Sources.Count != 1 || inner.Sources[0].Subquery is not null)
        {
            return false;
        }
        ResultColumn rc = inner.Columns[0];
        if (rc.SourceColumn is not { SourceIndex: 0 } sc)
        {
            return false;
        }
        TableDefinition table = sc.Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        // A primary key column (non-IgnoreNulls, Required) guarantees NOT NULL in Jet/ACE.
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType)
            {
                PhysicalIndex? pk = SemanticContractClassifier.FindPhysicalIndexByNumber(table, li.PhysicalNumber);
                if (pk is not null
                    && !pk.IgnoreNulls(idxRules)
                    && pk.Required(idxRules)
                    && pk.Columns.Any(c => c.PhysicalNumber == sc.Column.PhysicalNumber))
                {
                    return true;
                }
            }
        }
        // Check all top-level WHERE CNF conjuncts for `<thisCol> IS NOT NULL` (handling qualified and unqualified names).
        if (inner.Syntax.Where?.Syntax.Root is { } whereRoot)
        {
            var conjuncts = new List<SyntaxNode>(4);
            LogicalPlanBuilder.FlattenAnd(whereRoot, conjuncts);
            for (int i = 0; i < conjuncts.Count; i++)
            {
                SyntaxNode c = conjuncts[i];
                if (c.Kind == SyntaxKind.IsNull
                    && c.Negated
                    && c.Left is { Kind: SyntaxKind.Name, Text: { Length: > 0 } name }
                    && NullSafety.TryResolveColumn(name, inner.Sources, out int slotIdx, out ColumnDescriptor? col, out _)
                    && slotIdx == 0
                    && col is not null
                    && col.PhysicalNumber == sc.Column.PhysicalNumber)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryResolveColumnRef(SyntaxNode node, IReadOnlyList<SourceSlot> sources, out LogicalColumnRef colRef)
    {
        colRef = default;
        if (node.Kind != SyntaxKind.Name || node.IsParameterMarker || string.IsNullOrEmpty(node.Text))
        {
            return false;
        }
        if (NullSafety.TryResolveColumn(node.Text, sources, out int slotIndex, out ColumnDescriptor? baseCol, out _)
            && baseCol is not null)
        {
            colRef = new LogicalColumnRef(slotIndex, baseCol.Ordinal, baseCol.PhysicalNumber, baseCol.Name, baseCol.TypeCode);
            return true;
        }
        return false;
    }

    private static string FormatQualifiedColumnName(LogicalColumnRef col, IReadOnlyList<SourceSlot> sources)
    {
        if (col.SourceSlot >= 0 && col.SourceSlot < sources.Count && !string.IsNullOrEmpty(sources[col.SourceSlot].ScopeName))
        {
            return $"{sources[col.SourceSlot].ScopeName}.{col.ColumnName}";
        }
        return col.ColumnName;
    }

    private static ScalarOperation FlipComparison(ScalarOperation op) => op switch
    {
        ScalarOperation.Less => ScalarOperation.Greater,
        ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
        ScalarOperation.Greater => ScalarOperation.Less,
        ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
        _ => op,
    };

    private static void RecordDecisionOnce(
        List<RewriteDecision> decisions,
        HashSet<string> seenKeys,
        string dedupKey,
        RewriteDecision decision)
    {
        if (seenKeys.Add(dedupKey))
        {
            decisions.Add(decision);
        }
    }
}
