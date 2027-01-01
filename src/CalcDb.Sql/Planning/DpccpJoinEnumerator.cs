using System.Collections.Immutable;
using System.Numerics;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Sql.Specialization;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>
/// Connected-subgraph <c>DPccp</c> join-order enumerator (Moerkotte &amp; Neumann 2006) with deterministic greedy
/// fallback above <see cref="MaxDpccpRelations"/> relations, pricing <c>GraceHashJoin</c>,
/// <c>IndexedNestedLoopJoin</c>, <c>MergeJoin</c>, and <c>NestedLoopJoin</c> via <see cref="SqlCostModel"/>
/// and <see cref="CatalogStatisticsProvider"/> (Book v1.3 II-11 §§3, 19, 33–34, Figure F-116 Rule 6, W-14 Phase 3).
/// <para>
/// Strictly respects outer-join syntactic barriers (<c>LEFT</c>/<c>RIGHT</c> unless reduced to <c>INNER</c>),
/// <c>SEMI</c>/<c>ANTI</c> / unnested subquery boundaries, <see cref="EffectClass"/> barriers, and
/// <see cref="OrderRequirement.HasOrderSensitiveAggregate"/> (<c>First</c>/<c>Last</c>/<c>Sum(Double)</c>, F-115).
/// </para>
/// </summary>
public sealed class DpccpJoinEnumerator
{
    /// <summary>Exact connected-subgraph DPccp cutoff (2^10 = 1024 subsets); &gt; 10 uses deterministic greedy minimum-cost.</summary>
    public const int MaxDpccpRelations = 10;

    private readonly AccessPathSelector _accessSelector;
    private readonly CatalogStatisticsProvider _stats;
    private readonly SqlCostModel _costModel;

    public DpccpJoinEnumerator(AccessPathSelector accessSelector)
    {
        ArgumentNullException.ThrowIfNull(accessSelector);
        _accessSelector = accessSelector;
        _stats = accessSelector.Statistics;
        _costModel = accessSelector.CostModel;
    }

    internal sealed record JoinLeaf(
        int LeafIndex,
        LogicalNode Logical,
        PhysicalPlanNode Physical,
        ImmutableHashSet<int> OutputSlots);

    internal readonly record struct EquiJoinKeyPair(
        int LeftSlot,
        int LeftColPhys,
        int LeftDerivedColIndex,
        int RightSlot,
        int RightColPhys,
        int RightDerivedColIndex);

    internal sealed record JoinHyperEdge(
        int EdgeIndex,
        LogicalPredicate Predicate,
        uint ReferencedLeafMask,
        bool IsSimpleEquiJoin,
        int LeftLeafIndex,
        int LeftSourceSlot,
        int LeftColumnPhysicalNumber,
        int RightLeafIndex,
        int RightSourceSlot,
        int RightColumnPhysicalNumber,
        int LeftDerivedColumnIndex = -1,
        int RightDerivedColumnIndex = -1);

    /// <summary>
    /// Lowers a <see cref="LogicalJoin"/> tree into an optimal <see cref="PhysicalPlanNode"/> tree using DPccp
    /// across maximal connected reorderable inner-join regions while respecting all semantic barriers.
    /// </summary>
    public PhysicalPlanNode LowerJoin(
        LogicalJoin join,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId,
        List<RewriteDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(join);
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(decisions);

        // 1. Check whether this join root begins a reorderable inner-join region!
        //    Hard barriers (Book v1.3 II-11 §34 Figure F-116 Rule 6):
        //    - Non-Inner/Cross joins (LEFT, RIGHT, SEMI, ANTI)
        //    - Unnested subquery joins (IsSubqueryJoin)
        //    - Order-sensitive aggregates (First, Last, Sum(Double) per F-115)
        //    - ExactStorageOrder / ExactIndexOrder cursor contracts
        //    - Any non-PureTotal join predicate (error/host ordering sensitivity)
        if (!CanReorderJoinNode(join))
        {
            return LowerSingleBarrierJoin(join, bound, unitCosts, ref nextOpId, decisions);
        }

        // Collect maximal contiguous reorderable inner/cross join hypergraph
        var logicalLeaves = new List<LogicalNode>(8);
        var rawPredicates = new List<LogicalPredicate>(8);
        CollectReorderableRegion(join, logicalLeaves, rawPredicates);

        // Symmetric 2-table INNER join orientation pricing (C-2): route N >= 2 reorderable joins through DPccp
        // ConsiderPair so BOTH (left, right) and (right, left) orientations are priced (smaller/indexed side wins!).
        if (logicalLeaves.Count < 2)
        {
            return LowerSingleBarrierJoin(join, bound, unitCosts, ref nextOpId, decisions);
        }

        // Lower each leaf sub-plan first (any nested outer join / derived scope is optimized independently below its barrier!)
        var leaves = new List<JoinLeaf>(logicalLeaves.Count);
        var slotToLeaf = new Dictionary<int, int>(logicalLeaves.Count);
        for (int i = 0; i < logicalLeaves.Count; i++)
        {
            LogicalNode ln = logicalLeaves[i];
            PhysicalPlanNode phys = _accessSelector.LowerSubtree(ln, bound, unitCosts, ref nextOpId, decisions);
            leaves.Add(new JoinLeaf(i, ln, phys, ln.OutputSlots));
            foreach (int slot in ln.OutputSlots)
            {
                slotToLeaf[slot] = i;
            }
        }

        // Classify join predicates into hyperedges over leaf bitmasks
        var edges = new List<JoinHyperEdge>(rawPredicates.Count);
        for (int i = 0; i < rawPredicates.Count; i++)
        {
            LogicalPredicate pred = rawPredicates[i];
            uint mask = ComputeLeafMask(pred.ReferencedSlots, slotToLeaf);
            // Gate 4 m-1: if an unpushed 0-leaf (constant) or 1-leaf predicate sits in rawPredicates,
            // fall back to barrier lowering so no predicate is ever dropped from connectingPreds.
            if (BitOperations.PopCount(mask) < 2)
            {
                return LowerSingleBarrierJoin(join, bound, unitCosts, ref nextOpId, decisions);
            }
            bool isEq = TryExtractEquiJoinColumns(
                pred.Syntax,
                bound.Sources,
                slotToLeaf,
                out int lLeaf, out int lSlot, out int lPhys, out int lDerived,
                out int rLeaf, out int rSlot, out int rPhys, out int rDerived);
            edges.Add(new JoinHyperEdge(
                EdgeIndex: i,
                Predicate: pred,
                ReferencedLeafMask: mask,
                IsSimpleEquiJoin: isEq && lLeaf != rLeaf,
                LeftLeafIndex: lLeaf,
                LeftSourceSlot: lSlot,
                LeftColumnPhysicalNumber: lPhys,
                RightLeafIndex: rLeaf,
                RightSourceSlot: rSlot,
                RightColumnPhysicalNumber: rPhys,
                LeftDerivedColumnIndex: lDerived,
                RightDerivedColumnIndex: rDerived));
        }

        PhysicalPlanNode bestRoot = leaves.Count <= MaxDpccpRelations
            ? RunDpccp(leaves, edges, join.Contract, bound, unitCosts, ref nextOpId)
            : RunGreedyJoinOrder(leaves, edges, join.Contract, bound, unitCosts, ref nextOpId);

        // Gate 4 M-4: emit HashOrPartitionWork decisions only for the final winning tree (never speculative candidates).
        RecordWinningHashJoinDecisions(bestRoot, decisions);

        decisions.Add(new RewriteDecision(
            RewriteRuleId.ReorderInnerJoins,
            bestRoot.OperatorId,
            Admitted: true,
            RewriteIneligibilityReason.None,
            leaves.Count <= MaxDpccpRelations
                ? $"DPccp enumerated optimal join order across {leaves.Count} connected inner-join relations (cost={bestRoot.Cost.TotalNetCost:F2})."
                : $"Greedy minimum-cost join ordering across {leaves.Count} inner-join relations (>{MaxDpccpRelations} DPccp cutoff, cost={bestRoot.Cost.TotalNetCost:F2})."));

        return bestRoot;
    }

    private static void RecordWinningHashJoinDecisions(PhysicalPlanNode node, List<RewriteDecision> decisions)
    {
        if (node.Kind == PhysicalOperatorKind.GraceHashJoin)
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.HashOrPartitionWork,
                node.OperatorId,
                Admitted: true,
                RewriteIneligibilityReason.None,
                $"Selected GraceHashJoin for {node.JoinKind} join ({node.Detail})."));
        }
        if (!node.Children.IsDefaultOrEmpty)
        {
            for (int i = 0; i < node.Children.Length; i++)
            {
                if (node.Children[i].Kind is PhysicalOperatorKind.GraceHashJoin
                    or PhysicalOperatorKind.IndexedNestedLoopJoin
                    or PhysicalOperatorKind.MergeJoin
                    or PhysicalOperatorKind.NestedLoopJoin)
                {
                    RecordWinningHashJoinDecisions(node.Children[i], decisions);
                }
            }
        }
    }

    private static bool CanReorderJoinNode(LogicalJoin join)
    {
        if (join.Kind is not (LogicalJoinKind.Inner or LogicalJoinKind.Cross))
        {
            return false;
        }
        if (join.IsSubqueryJoin)
        {
            return false;
        }
        // Gate 4 B-7: never reorder across a non-PureTotal subtree (MayError / Volatile / HostCallback).
        if (join.Contract.Effect != EffectClass.PureTotal)
        {
            return false;
        }
        if (!join.Contract.Order.AllowsOrderChangingRewrites)
        {
            return false;
        }
        if (!join.JoinPredicates.IsDefaultOrEmpty)
        {
            for (int i = 0; i < join.JoinPredicates.Length; i++)
            {
                if (join.JoinPredicates[i].Effect != EffectClass.PureTotal)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static void CollectReorderableRegion(
        LogicalNode node,
        List<LogicalNode> leaves,
        List<LogicalPredicate> predicates)
    {
        if (node is LogicalJoin join && CanReorderJoinNode(join))
        {
            CollectReorderableRegion(join.Left, leaves, predicates);
            CollectReorderableRegion(join.Right, leaves, predicates);
            if (!join.JoinPredicates.IsDefaultOrEmpty)
            {
                for (int i = 0; i < join.JoinPredicates.Length; i++)
                {
                    predicates.Add(join.JoinPredicates[i]);
                }
            }
            return;
        }
        leaves.Add(node);
    }

    /// <summary>
    /// Lowers a single binary join at a semantic barrier (LEFT, RIGHT, SEMI, ANTI, subquery join, order-sensitive
    /// inner join, or 2-table inner join), choosing the cheapest semantically valid physical algorithm
    /// (<c>GraceHashJoin</c>, <c>IndexedNestedLoopJoin</c>, <c>MergeJoin</c>, or <c>NestedLoopJoin</c>).
    /// </summary>
    private PhysicalPlanNode LowerSingleBarrierJoin(
        LogicalJoin join,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId,
        List<RewriteDecision> decisions)
    {
        if (join.Kind is LogicalJoinKind.Inner or LogicalJoinKind.Cross
            && !join.IsSubqueryJoin
            && (join.Contract.Order.HasOrderSensitiveAggregate
                || join.Contract.Order.Kind is OrderRequirementKind.ExactStorageOrder or OrderRequirementKind.ExactIndexOrder))
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.ReorderInnerJoins,
                join.NodeId,
                Admitted: false,
                RewriteIneligibilityReason.IncompatibleOrdering,
                $"Withheld inner-join reordering: {join.Contract.Order.Describe()} must be preserved (F-115 / cursor contract)."));
        }
        else if (join.Kind is LogicalJoinKind.Inner or LogicalJoinKind.Cross
            && !join.IsSubqueryJoin
            && join.Contract.Effect != EffectClass.PureTotal)
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.ReorderInnerJoins,
                join.NodeId,
                Admitted: false,
                RewriteIneligibilityReason.EffectfulDemand,
                $"Withheld inner-join reordering across {join.Contract.Effect} effect barrier."));
        }

        BoundSelect rightBound = join.IsSubqueryJoin && join.RightSubqueryBound is not null
            ? join.RightSubqueryBound
            : bound;

        PhysicalPlanNode left = _accessSelector.LowerSubtree(join.Left, bound, unitCosts, ref nextOpId, decisions);
        PhysicalPlanNode right = _accessSelector.LowerSubtree(join.Right, rightBound, unitCosts, ref nextOpId, decisions);

        // Extract equi-join key pairs connecting left and right
        var eqPairs = ExtractBinaryEquiJoinKeys(join, bound, rightBound);
        double estRows = EstimateJoinOutputRows(join.Kind, left.EstimatedRows, right.EstimatedRows, eqPairs, join.JoinPredicates.Length, bound, rightBound);

        int opId = nextOpId++;
        PhysicalPlanNode chosen = PriceBestPhysicalJoin(
            opId,
            join.Kind,
            left,
            right,
            join.Right,
            eqPairs,
            join.JoinPredicates,
            estRows,
            join.Contract,
            join.NullAwareAnti,
            bound,
            rightBound,
            unitCosts);

        if (chosen.Kind == PhysicalOperatorKind.GraceHashJoin)
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.HashOrPartitionWork,
                chosen.OperatorId,
                Admitted: true,
                RewriteIneligibilityReason.None,
                $"Selected GraceHashJoin for {chosen.JoinKind} join ({chosen.Detail})."));
        }

        return chosen;
    }

    /// <summary>
    /// Exact Moerkotte &amp; Neumann (2006) connected-subgraph <c>DPccp</c> join-order optimizer for <c>N &lt;= 10</c>
    /// inner-join relations. Enumerates only connected subgraph-complement pairs <c>(S1, S2)</c> and handles
    /// disconnected components cleanly by stitching them via minimal-cost cross products afterwards.
    /// </summary>
    private PhysicalPlanNode RunDpccp(
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        int n = leaves.Count;
        int tableSize = 1 << n;
        var dp = new PhysicalPlanNode?[tableSize];

        // Seed singleton subsets
        for (int i = 0; i < n; i++)
        {
            dp[1 << i] = leaves[i].Physical;
        }

        // Build adjacency bitmasks between leaves from all binary/hyper edges
        var adj = new uint[n];
        for (int e = 0; e < edges.Count; e++)
        {
            uint m = edges[e].ReferencedLeafMask;
            if (BitOperations.PopCount(m) < 2)
            {
                continue;
            }
            uint rem = m;
            while (rem != 0)
            {
                int u = BitOperations.TrailingZeroCount(rem);
                adj[u] |= m & ~(1u << u);
                rem &= rem - 1;
            }
        }

        // Enumerate connected subgraphs S1 in DPccp reverse-vertex order (n-1 down to 0)
        for (int v = n - 1; v >= 0; v--)
        {
            uint s1 = 1u << v;
            uint forbidden = s1 - 1; // all vertices < v are forbidden in S1
            EmitCsg(s1, adj, n, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
            EnumerateCsgRec(s1, forbidden | s1, adj, n, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
        }

        uint fullMask = (1u << n) - 1;
        if (dp[fullMask] is { } connectedBest)
        {
            return connectedBest;
        }

        // Graph has disconnected components (cross join between components): stitch maximal solved components greedily!
        var componentMasks = new List<uint>();
        uint remaining = fullMask;
        while (remaining != 0)
        {
            // Find largest solved subset inside remaining (preferring highest PopCount, deterministic lowest mask)
            uint bestComp = 0;
            int bestPop = 0;
            for (uint m = 1; m <= remaining; m++)
            {
                if ((m & remaining) == m && dp[m] is not null)
                {
                    int pop = BitOperations.PopCount(m);
                    if (pop > bestPop)
                    {
                        bestPop = pop;
                        bestComp = m;
                    }
                }
            }
            componentMasks.Add(bestComp);
            remaining &= ~bestComp;
        }

        // Sort components by estimated row count ascending so smallest cross products build first
        componentMasks.Sort((a, b) =>
        {
            int c = dp[a]!.EstimatedRows.CompareTo(dp[b]!.EstimatedRows);
            return c != 0 ? c : a.CompareTo(b);
        });

        PhysicalPlanNode acc = dp[componentMasks[0]]!;
        uint accMask = componentMasks[0];
        for (int i = 1; i < componentMasks.Count; i++)
        {
            uint nextMask = componentMasks[i];
            PhysicalPlanNode right = dp[nextMask]!;
            acc = EvaluateJoinPair(accMask, nextMask, acc, right, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
            accMask |= nextMask;
        }
        return acc;
    }

    private void EnumerateCsgRec(
        uint s1,
        uint x,
        uint[] adj,
        int n,
        PhysicalPlanNode?[] dp,
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        uint neighbors = Neighborhood(s1, adj) & ~x;
        if (neighbors == 0)
        {
            return;
        }
        // Enumerate all non-empty subsets of neighbors in ascending bitmask order
        var subsets = new List<uint>();
        for (uint cur = neighbors; cur != 0; cur = (cur - 1) & neighbors)
        {
            subsets.Add(cur);
        }
        subsets.Reverse(); // ascending order

        uint nextX = x | neighbors;
        for (int i = 0; i < subsets.Count; i++)
        {
            uint s1Next = s1 | subsets[i];
            if (dp[s1Next] is not null)
            {
                EmitCsg(s1Next, adj, n, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
            }
            EnumerateCsgRec(s1Next, nextX, adj, n, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
        }
    }

    private void EmitCsg(
        uint s1,
        uint[] adj,
        int n,
        PhysicalPlanNode?[] dp,
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        int minV = BitOperations.TrailingZeroCount(s1);
        uint x = s1 | ((1u << minV) - 1);
        uint neighbors = Neighborhood(s1, adj) & ~x;
        if (neighbors == 0)
        {
            return;
        }

        // Iterate vertices in neighbors from highest bit down to lowest (standard DPccp symmetry-breaking!)
        for (int v = n - 1; v >= 0; v--)
        {
            uint bit = 1u << v;
            if ((neighbors & bit) == 0)
            {
                continue;
            }
            uint s2 = bit;
            if (dp[s1] is { } p1 && dp[s2] is { } p2)
            {
                ConsiderPair(s1, s2, p1, p2, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
            }
            uint cmpX = x | (neighbors & ((1u << (v + 1)) - 1));
            EnumerateCmpRec(s1, s2, cmpX, adj, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
        }
    }

    private void EnumerateCmpRec(
        uint s1,
        uint s2,
        uint x,
        uint[] adj,
        PhysicalPlanNode?[] dp,
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        uint neighbors = Neighborhood(s2, adj) & ~x;
        if (neighbors == 0)
        {
            return;
        }
        var subsets = new List<uint>();
        for (uint cur = neighbors; cur != 0; cur = (cur - 1) & neighbors)
        {
            subsets.Add(cur);
        }
        subsets.Reverse();

        uint nextX = x | neighbors;
        for (int i = 0; i < subsets.Count; i++)
        {
            uint s2Next = s2 | subsets[i];
            if (dp[s1] is { } p1 && dp[s2Next] is { } p2)
            {
                ConsiderPair(s1, s2Next, p1, p2, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
            }
            EnumerateCmpRec(s1, s2Next, nextX, adj, dp, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
        }
    }

    private void ConsiderPair(
        uint s1,
        uint s2,
        PhysicalPlanNode p1,
        PhysicalPlanNode p2,
        PhysicalPlanNode?[] dp,
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        uint union = s1 | s2;
        // Evaluate BOTH orientations (s1 as left/probe, s2 as right/build) AND (s2 as left/probe, s1 as right/build)
        // because INLJ (index on right) and GraceHashJoin (build on smaller side) are asymmetric!
        PhysicalPlanNode candA = EvaluateJoinPair(s1, s2, p1, p2, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
        PhysicalPlanNode candB = EvaluateJoinPair(s2, s1, p2, p1, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
        PhysicalPlanNode winner = candB.Cost.TotalNetCost < candA.Cost.TotalNetCost ? candB : candA;

        if (dp[union] is not { } existing || winner.Cost.TotalNetCost < existing.Cost.TotalNetCost)
        {
            dp[union] = winner;
        }
    }

    /// <summary>Deterministic greedy minimum-cost join ordering fallback for &gt; 10 inner-join relations.</summary>
    private PhysicalPlanNode RunGreedyJoinOrder(
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        var active = new List<(ulong Mask, PhysicalPlanNode Plan, HashSet<int> Slots)>(leaves.Count);
        for (int i = 0; i < leaves.Count; i++)
        {
            ulong bit = i < 63 ? 1UL << i : 0UL;
            active.Add((bit, leaves[i].Physical, new HashSet<int>(leaves[i].OutputSlots)));
        }

        while (active.Count > 1)
        {
            int bestI = 0;
            int bestJ = 1;
            PhysicalPlanNode? bestPlan = null;
            bool foundConnected = false;

            for (int i = 0; i < active.Count; i++)
            {
                for (int j = i + 1; j < active.Count; j++)
                {
                    bool connected = HasEdgeBetweenSlots(active[i].Slots, active[j].Slots, edges);
                    if (foundConnected && !connected)
                    {
                        continue;
                    }
                    PhysicalPlanNode candA = EvaluateGreedyPair(active[i].Slots, active[j].Slots, active[i].Plan, active[j].Plan, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
                    PhysicalPlanNode candB = EvaluateGreedyPair(active[j].Slots, active[i].Slots, active[j].Plan, active[i].Plan, leaves, edges, rootContract, bound, unitCosts, ref nextOpId);
                    PhysicalPlanNode cand = candB.Cost.TotalNetCost < candA.Cost.TotalNetCost ? candB : candA;

                    if ((connected && !foundConnected)
                        || bestPlan is null
                        || cand.Cost.TotalNetCost < bestPlan.Cost.TotalNetCost)
                    {
                        foundConnected = connected;
                        bestI = i;
                        bestJ = j;
                        bestPlan = cand;
                    }
                }
            }

            var mergedSlots = new HashSet<int>(active[bestI].Slots);
            mergedSlots.UnionWith(active[bestJ].Slots);
            ulong mergedMask = active[bestI].Mask | active[bestJ].Mask;
            active.RemoveAt(bestJ);
            active[bestI] = (mergedMask, bestPlan!, mergedSlots);
        }

        return active[0].Plan;
    }

    private PhysicalPlanNode EvaluateJoinPair(
        uint leftMask,
        uint rightMask,
        PhysicalPlanNode left,
        PhysicalPlanNode right,
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        uint union = leftMask | rightMask;
        var connectingPreds = ImmutableArray.CreateBuilder<LogicalPredicate>();
        var eqPairs = new List<EquiJoinKeyPair>();

        for (int i = 0; i < edges.Count; i++)
        {
            JoinHyperEdge e = edges[i];
            if ((e.ReferencedLeafMask & union) == e.ReferencedLeafMask
                && (e.ReferencedLeafMask & leftMask) != 0
                && (e.ReferencedLeafMask & rightMask) != 0)
            {
                connectingPreds.Add(e.Predicate);
                if (e.IsSimpleEquiJoin)
                {
                    bool lInLeft = (leftMask & (1u << e.LeftLeafIndex)) != 0;
                    if (lInLeft)
                    {
                        eqPairs.Add(new EquiJoinKeyPair(e.LeftSourceSlot, e.LeftColumnPhysicalNumber, e.LeftDerivedColumnIndex, e.RightSourceSlot, e.RightColumnPhysicalNumber, e.RightDerivedColumnIndex));
                    }
                    else
                    {
                        eqPairs.Add(new EquiJoinKeyPair(e.RightSourceSlot, e.RightColumnPhysicalNumber, e.RightDerivedColumnIndex, e.LeftSourceSlot, e.LeftColumnPhysicalNumber, e.LeftDerivedColumnIndex));
                    }
                }
            }
        }

        LogicalNode? rightLogicalLeaf = BitOperations.PopCount(rightMask) == 1
            ? leaves[BitOperations.TrailingZeroCount(rightMask)].Logical
            : null;
        LogicalJoinKind kind = connectingPreds.Count == 0 ? LogicalJoinKind.Cross : LogicalJoinKind.Inner;
        double estRows = EstimateJoinOutputRows(kind, left.EstimatedRows, right.EstimatedRows, eqPairs, connectingPreds.Count, bound, bound);

        int opId = nextOpId++;
        return PriceBestPhysicalJoin(
            opId,
            kind,
            left,
            right,
            rightLogicalLeaf,
            eqPairs,
            connectingPreds.ToImmutable(),
            estRows,
            rootContract,
            nullAwareAnti: false,
            bound,
            bound,
            unitCosts);
    }

    private PhysicalPlanNode EvaluateGreedyPair(
        HashSet<int> leftSlots,
        HashSet<int> rightSlots,
        PhysicalPlanNode left,
        PhysicalPlanNode right,
        List<JoinLeaf> leaves,
        List<JoinHyperEdge> edges,
        SemanticContract rootContract,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId)
    {
        var connectingPreds = ImmutableArray.CreateBuilder<LogicalPredicate>();
        var eqPairs = new List<EquiJoinKeyPair>();

        for (int i = 0; i < edges.Count; i++)
        {
            JoinHyperEdge e = edges[i];
            if (e.IsSimpleEquiJoin)
            {
                bool lInLeft = leftSlots.Contains(e.LeftSourceSlot) && rightSlots.Contains(e.RightSourceSlot);
                bool rInLeft = leftSlots.Contains(e.RightSourceSlot) && rightSlots.Contains(e.LeftSourceSlot);
                if (lInLeft)
                {
                    connectingPreds.Add(e.Predicate);
                    eqPairs.Add(new EquiJoinKeyPair(e.LeftSourceSlot, e.LeftColumnPhysicalNumber, e.LeftDerivedColumnIndex, e.RightSourceSlot, e.RightColumnPhysicalNumber, e.RightDerivedColumnIndex));
                }
                else if (rInLeft)
                {
                    connectingPreds.Add(e.Predicate);
                    eqPairs.Add(new EquiJoinKeyPair(e.RightSourceSlot, e.RightColumnPhysicalNumber, e.RightDerivedColumnIndex, e.LeftSourceSlot, e.LeftColumnPhysicalNumber, e.LeftDerivedColumnIndex));
                }
            }
            else if (PredicateConnectsSlotSets(e.Predicate.ReferencedSlots, leftSlots, rightSlots))
            {
                connectingPreds.Add(e.Predicate);
            }
        }

        LogicalNode? rightLogicalLeaf = rightSlots.Count == 1
            ? leaves.FirstOrDefault(l => l.OutputSlots.SetEquals(rightSlots))?.Logical
            : null;
        LogicalJoinKind kind = connectingPreds.Count == 0 ? LogicalJoinKind.Cross : LogicalJoinKind.Inner;
        double estRows = EstimateJoinOutputRows(kind, left.EstimatedRows, right.EstimatedRows, eqPairs, connectingPreds.Count, bound, bound);

        int opId = nextOpId++;
        return PriceBestPhysicalJoin(
            opId,
            kind,
            left,
            right,
            rightLogicalLeaf,
            eqPairs,
            connectingPreds.ToImmutable(),
            estRows,
            rootContract,
            nullAwareAnti: false,
            bound,
            bound,
            unitCosts);
    }

    private PhysicalPlanNode PriceBestPhysicalJoin(
        int opId,
        LogicalJoinKind kind,
        PhysicalPlanNode left,
        PhysicalPlanNode right,
        LogicalNode? rightLogicalLeaf,
        List<EquiJoinKeyPair> eqPairs,
        ImmutableArray<LogicalPredicate> joinPredicates,
        double estRows,
        SemanticContract contract,
        bool nullAwareAnti,
        BoundSelect leftBound,
        BoundSelect rightBound,
        CalibratedUnitCosts unitCosts)
    {
        double lRows = Math.Max(1.0, left.EstimatedRows);
        double rRows = Math.Max(1.0, right.EstimatedRows);
        SqlCostBreakdown childrenCost = AccessPathSelector.AddCosts(left.Cost, right.Cost);
        bool hasEquiKey = eqPairs.Count > 0;
        DatabaseCollation? dbCollation = leftBound.Context.DatabaseOrder as DatabaseCollation;

        ImmutableArray<int> mergedOutputSlots = MergeOutputSlots(left.OutputSlots, right.OutputSlots);
        ImmutableArray<PhysicalEquiJoinKey> physicalEquiKeys = eqPairs.Count == 0
            ? ImmutableArray<PhysicalEquiJoinKey>.Empty
            : [.. eqPairs.Select(static p => new PhysicalEquiJoinKey(
                p.LeftSlot,
                p.LeftColPhys,
                p.LeftDerivedColIndex,
                p.RightSlot,
                p.RightColPhys,
                p.RightDerivedColIndex))];
        bool hasResidualJoinPreds = !joinPredicates.IsDefaultOrEmpty && joinPredicates.Length > eqPairs.Count;

        // 1. Baseline: NestedLoopJoin (always semantically valid for every join kind).
        //    Each (outer, inner) pair re-stands and evaluates the join predicate across ISAM readers, so
        //    charge realistic per-pair decode/visit cost (preventing NLJ from beating GraceHashJoin on
        //    estimated rRows=1 selective dimension joins where actual rRows is 2..10; Wave W225).
        var nlCounts = new EstimatedOperationCounts(
            NativePageReads: 0,
            BytesDecodedOrCopied: lRows * rRows * 96.0,
            ScalarVisits: lRows * rRows * Math.Max(2, joinPredicates.Length * 2),
            ComparisonOrHashProbes: lRows * rRows * 3.0,
            TempIoBytes: 0,
            AllocationRetentionBytes: rRows * 32.0,
            SynchronizationCrossings: 0,
            PlanConstructionUnits: 0.35);
        SqlCostBreakdown nlTotal = AccessPathSelector.AddCosts(childrenCost, _costModel.Estimate(nlCounts, unitCosts));
        PhysicalPlanNode best = new(
            OperatorId: opId,
            Kind: PhysicalOperatorKind.NestedLoopJoin,
            SegmentId: $"nlj:{opId}",
            SourceName: $"{left.SourceName} ⋈ {right.SourceName}",
            Detail: $"{kind} NLJ (preds={joinPredicates.Length})",
            Contract: contract,
            DeliveredOrder: PhysicalOrderProperty.Unordered,
            EstimatedRows: estRows,
            EstimatedCounts: nlCounts,
            Cost: nlTotal,
            Children: [left, right],
            JoinKind: kind,
            NullAwareAnti: nullAwareAnti,
            OutputSlots: mergedOutputSlots,
            EquiJoinKeys: physicalEquiKeys,
            BuildRight: true,
            HasResidualJoinPredicates: hasResidualJoinPreds);

        if (!hasEquiKey || kind == LogicalJoinKind.Cross)
        {
            return best;
        }

        // 2. GraceHashJoin (admissible for INNER, LEFT, RIGHT, SEMI, ANTI including 3VL NullAwareAnti!)
        //    For INNER, build on the smaller side; for LEFT/SEMI/ANTI build right; for RIGHT build left.
        bool hashBuildRight = kind switch
        {
            LogicalJoinKind.Inner => rRows <= lRows,
            LogicalJoinKind.Right => false,
            _ => true,
        };
        double buildRows = kind switch
        {
            LogicalJoinKind.Inner => Math.Min(lRows, rRows),
            LogicalJoinKind.Right => lRows,
            _ => rRows,
        };
        double probeRows = (lRows + rRows) - buildRows;
        double estBuildBytes = buildRows * (64.0 + eqPairs.Count * 24.0);
        // Spill penalty if estimated build state exceeds default 4 MiB resident threshold
        double spillIo = estBuildBytes > 4.0 * 1024.0 * 1024.0 ? (lRows + rRows) * 96.0 : 0.0;
        var hashCounts = new EstimatedOperationCounts(
            NativePageReads: 0,
            BytesDecodedOrCopied: (lRows + rRows) * (32.0 + eqPairs.Count * 16.0),
            ScalarVisits: (lRows + rRows) * eqPairs.Count,
            ComparisonOrHashProbes: buildRows * 1.5 + probeRows * 1.5 + estRows,
            TempIoBytes: spillIo,
            AllocationRetentionBytes: Math.Min(estBuildBytes, 4.0 * 1024.0 * 1024.0),
            SynchronizationCrossings: 0,
            PlanConstructionUnits: 0.55);
        SqlCostBreakdown hashTotal = AccessPathSelector.AddCosts(childrenCost, _costModel.Estimate(hashCounts, unitCosts));
        if (hashTotal.TotalNetCost < best.Cost.TotalNetCost)
        {
            best = new PhysicalPlanNode(
                OperatorId: opId,
                Kind: PhysicalOperatorKind.GraceHashJoin,
                SegmentId: $"grace-hj:{opId}",
                SourceName: $"{left.SourceName} ⋈ {right.SourceName}",
                Detail: $"{kind} GraceHashJoin (keys={eqPairs.Count}{(nullAwareAnti ? ", 3VL-NotIn" : "")}{(spillIo > 0 ? ", spill-ready" : "")})",
                Contract: contract,
                DeliveredOrder: PhysicalOrderProperty.Unordered,
                EstimatedRows: estRows,
                EstimatedCounts: hashCounts,
                Cost: hashTotal,
                Children: [left, right],
                JoinKind: kind,
                NullAwareAnti: nullAwareAnti,
                OutputSlots: mergedOutputSlots,
                EquiJoinKeys: physicalEquiKeys,
                BuildRight: hashBuildRight,
                HasResidualJoinPredicates: hasResidualJoinPreds);
        }

        // 3. IndexedNestedLoopJoin (INLJ): right leaf is a LogicalScan with a non-IgnoreNulls index leading on the right join key!
        //    Valid for INNER, LEFT, SEMI, ANTI (not RIGHT, which must preserve unmatched right rows).
        if (kind != LogicalJoinKind.Right
            && !(kind == LogicalJoinKind.Anti && nullAwareAnti)
            && rightLogicalLeaf is LogicalScan rightScan
            && TryFindJoinIndex(rightScan.Table, eqPairs, leftBound, rightBound, dbCollation, out PhysicalIndex? joinIdx, out double fallbackHeight))
        {
            TableStatistics rightStats = _stats.GetTableStatistics(rightScan.TableName, rightScan.Table);
            IndexStatistics? joinIdxStats = rightStats.Indexes.FirstOrDefault(ix => ix.PhysicalIndexNumber == joinIdx!.Number);
            double idxHeight = joinIdxStats?.EstimatedBTreeHeight ?? fallbackHeight;
            double idxLeafPages = joinIdxStats?.EstimatedLeafPages ?? Math.Max(1.0, rightStats.EstimatedDataPages * 0.25);

            double probes = lRows;
            // Distinct page reads are bounded by actual B-tree pages and table data pages (buffer pool reuse across probes).
            double indexPageReads = Math.Min(probes * idxHeight, idxHeight + idxLeafPages);
            double heapLookups = Math.Min(rightStats.EstimatedDataPages, Math.Min(rRows, estRows));
            var inljCounts = new EstimatedOperationCounts(
                NativePageReads: indexPageReads + heapLookups,
                BytesDecodedOrCopied: estRows * 64.0,
                ScalarVisits: probes + estRows,
                ComparisonOrHashProbes: probes * idxHeight * 8.0 + estRows,
                TempIoBytes: 0,
                AllocationRetentionBytes: 128,
                SynchronizationCrossings: 0,
                PlanConstructionUnits: 0.5);
            // Note: INLJ replaces the right child's full scan cost with left.Cost + per-probe index cost!
            SqlCostBreakdown inljTotal = AccessPathSelector.AddCosts(left.Cost, _costModel.Estimate(inljCounts, unitCosts));
            if (inljTotal.TotalNetCost < best.Cost.TotalNetCost)
            {
                best = new PhysicalPlanNode(
                    OperatorId: opId,
                    Kind: PhysicalOperatorKind.IndexedNestedLoopJoin,
                    SegmentId: $"inlj:{opId}",
                    SourceName: $"{left.SourceName} ⋈ {right.SourceName}",
                    Detail: $"{kind} INLJ (idx#{joinIdx!.Number}, keys={eqPairs.Count})",
                    Contract: contract,
                    DeliveredOrder: left.DeliveredOrder,
                    EstimatedRows: estRows,
                    EstimatedCounts: inljCounts,
                    Cost: inljTotal,
                    Children: [left, right],
                    PhysicalIndexNumber: joinIdx.Number,
                    JoinKind: kind,
                    NullAwareAnti: nullAwareAnti,
                    OutputSlots: mergedOutputSlots,
                    EquiJoinKeys: physicalEquiKeys,
                    BuildRight: true,
                    HasResidualJoinPredicates: hasResidualJoinPreds);
            }
        }

        // 4. MergeJoin: both inputs already deliver matching sort order covering ALL equi-join keys as a shared prefix!
        if (!(kind == LogicalJoinKind.Anti && nullAwareAnti)
            && TryAlignMergeJoinOrder(left.DeliveredOrder, right.DeliveredOrder, eqPairs, leftBound, rightBound, dbCollation, out ImmutableArray<PhysicalEquiJoinKey> mergeEquiKeys))
        {
            var mergeCounts = new EstimatedOperationCounts(
                NativePageReads: 0,
                BytesDecodedOrCopied: (lRows + rRows) * 24.0,
                ScalarVisits: lRows + rRows,
                ComparisonOrHashProbes: lRows + rRows + estRows,
                TempIoBytes: 0,
                AllocationRetentionBytes: 256,
                SynchronizationCrossings: 0,
                PlanConstructionUnits: 0.45);
            SqlCostBreakdown mergeTotal = AccessPathSelector.AddCosts(childrenCost, _costModel.Estimate(mergeCounts, unitCosts));
            if (mergeTotal.TotalNetCost < best.Cost.TotalNetCost)
            {
                best = new PhysicalPlanNode(
                    OperatorId: opId,
                    Kind: PhysicalOperatorKind.MergeJoin,
                    SegmentId: $"merge-join:{opId}",
                    SourceName: $"{left.SourceName} ⋈ {right.SourceName}",
                    Detail: $"{kind} MergeJoin (keys={eqPairs.Count})",
                    Contract: contract,
                    // Gate 4 B-8: RIGHT MergeJoin emits NULL-extended left keys interleaved at right key positions,
                    // so its delivered order is right.DeliveredOrder (never left.DeliveredOrder).
                    DeliveredOrder: kind == LogicalJoinKind.Right ? right.DeliveredOrder : left.DeliveredOrder,
                    EstimatedRows: estRows,
                    EstimatedCounts: mergeCounts,
                    Cost: mergeTotal,
                    Children: [left, right],
                    JoinKind: kind,
                    NullAwareAnti: nullAwareAnti,
                    OutputSlots: mergedOutputSlots,
                    EquiJoinKeys: mergeEquiKeys,
                    BuildRight: true,
                    HasResidualJoinPredicates: hasResidualJoinPreds);
            }
        }

        return best;
    }

    private static ImmutableArray<int> MergeOutputSlots(ImmutableArray<int> leftSlots, ImmutableArray<int> rightSlots)
    {
        if (leftSlots.IsDefaultOrEmpty) return rightSlots.IsDefault ? ImmutableArray<int>.Empty : rightSlots;
        if (rightSlots.IsDefaultOrEmpty) return leftSlots;
        var builder = ImmutableArray.CreateBuilder<int>(leftSlots.Length + rightSlots.Length);
        for (int i = 0; i < leftSlots.Length; i++) builder.Add(leftSlots[i]);
        for (int i = 0; i < rightSlots.Length; i++)
        {
            if (!builder.Contains(rightSlots[i])) builder.Add(rightSlots[i]);
        }
        return builder.ToImmutable();
    }

    private static uint Neighborhood(uint subset, uint[] adj)
    {
        uint nb = 0;
        uint rem = subset;
        while (rem != 0)
        {
            int v = BitOperations.TrailingZeroCount(rem);
            nb |= adj[v];
            rem &= rem - 1;
        }
        return nb & ~subset;
    }

    private static uint ComputeLeafMask(ImmutableHashSet<int> referencedSlots, Dictionary<int, int> slotToLeaf)
    {
        uint mask = 0;
        foreach (int s in referencedSlots)
        {
            if (slotToLeaf.TryGetValue(s, out int leafIdx) && leafIdx < 32)
            {
                mask |= 1u << leafIdx;
            }
        }
        return mask;
    }

    private static bool TryExtractEquiJoinColumns(
        SyntaxNode syntax,
        IReadOnlyList<SourceSlot> sources,
        Dictionary<int, int> slotToLeaf,
        out int leftLeaf, out int leftSlot, out int leftColPhys, out int leftDerivedIdx,
        out int rightLeaf, out int rightSlot, out int rightColPhys, out int rightDerivedIdx)
    {
        leftLeaf = leftSlot = leftColPhys = leftDerivedIdx = rightLeaf = rightSlot = rightColPhys = rightDerivedIdx = -1;
        if (syntax.Kind != SyntaxKind.Binary
            || syntax.Operation != ScalarOperation.Equal
            || syntax.Left is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } lt }
            || syntax.Right is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } rt })
        {
            return false;
        }
        if (!NullSafety.TryResolveColumn(lt, sources, out int ls, out ColumnDescriptor? lc, out int lDerived)
            || (lc is null && lDerived < 0))
        {
            return false;
        }
        if (!NullSafety.TryResolveColumn(rt, sources, out int rs, out ColumnDescriptor? rc, out int rDerived)
            || (rc is null && rDerived < 0))
        {
            return false;
        }
        if (!slotToLeaf.TryGetValue(ls, out int ll) || !slotToLeaf.TryGetValue(rs, out int rl) || ll == rl)
        {
            return false;
        }
        leftLeaf = ll;
        leftSlot = ls;
        leftColPhys = lc?.PhysicalNumber ?? -1;
        leftDerivedIdx = lDerived;
        rightLeaf = rl;
        rightSlot = rs;
        rightColPhys = rc?.PhysicalNumber ?? -1;
        rightDerivedIdx = rDerived;
        return true;
    }

    private static List<EquiJoinKeyPair> ExtractBinaryEquiJoinKeys(
        LogicalJoin join,
        BoundSelect leftBound,
        BoundSelect rightBound)
    {
        var pairs = new List<EquiJoinKeyPair>();
        if (join.JoinPredicates.IsDefaultOrEmpty)
        {
            return pairs;
        }
        for (int i = 0; i < join.JoinPredicates.Length; i++)
        {
            SyntaxNode syn = join.JoinPredicates[i].Syntax;
            if (syn.Kind != SyntaxKind.Binary
                || syn.Operation != ScalarOperation.Equal
                || syn.Left is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } lt }
                || syn.Right is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } rt })
            {
                continue;
            }
            if (join.IsSubqueryJoin)
            {
                bool lOuter = NullSafety.TryResolveColumn(lt, leftBound.Sources, out int loSlot, out ColumnDescriptor? loCol, out int loDerived)
                    && (loCol is not null || loDerived >= 0);
                bool rInner = NullSafety.TryResolveColumn(rt, rightBound.Sources, out int riSlot, out ColumnDescriptor? riCol, out int riDerived)
                    && (riCol is not null || riDerived >= 0);
                if (lOuter && rInner)
                {
                    pairs.Add(new EquiJoinKeyPair(loSlot, loCol?.PhysicalNumber ?? -1, loDerived, riSlot, riCol?.PhysicalNumber ?? -1, riDerived));
                    continue;
                }
                bool rOuter = NullSafety.TryResolveColumn(rt, leftBound.Sources, out int roSlot, out ColumnDescriptor? roCol, out int roDerived)
                    && (roCol is not null || roDerived >= 0);
                bool lInner = NullSafety.TryResolveColumn(lt, rightBound.Sources, out int liSlot, out ColumnDescriptor? liCol, out int liDerived)
                    && (liCol is not null || liDerived >= 0);
                if (rOuter && lInner)
                {
                    pairs.Add(new EquiJoinKeyPair(roSlot, roCol?.PhysicalNumber ?? -1, roDerived, liSlot, liCol?.PhysicalNumber ?? -1, liDerived));
                }
                continue;
            }

            if (NullSafety.TryResolveColumn(lt, leftBound.Sources, out int ls, out ColumnDescriptor? lc, out int lDerived)
                && (lc is not null || lDerived >= 0)
                && NullSafety.TryResolveColumn(rt, leftBound.Sources, out int rs, out ColumnDescriptor? rc, out int rDerived)
                && (rc is not null || rDerived >= 0))
            {
                int lPhys = lc?.PhysicalNumber ?? -1;
                int rPhys = rc?.PhysicalNumber ?? -1;
                bool lInLeft = join.Left.OutputSlots.Contains(ls) && join.Right.OutputSlots.Contains(rs);
                bool rInLeft = join.Left.OutputSlots.Contains(rs) && join.Right.OutputSlots.Contains(ls);
                if (lInLeft)
                {
                    pairs.Add(new EquiJoinKeyPair(ls, lPhys, lDerived, rs, rPhys, rDerived));
                }
                else if (rInLeft)
                {
                    pairs.Add(new EquiJoinKeyPair(rs, rPhys, rDerived, ls, lPhys, lDerived));
                }
            }
        }
        return pairs;
    }

    private static ColumnDescriptor? ResolveSlotColumn(BoundSelect bound, int slot, int physNum)
    {
        if (physNum < 0 || (uint)slot >= (uint)bound.Sources.Count || bound.Sources[slot].Subquery is not null)
        {
            return null;
        }
        return CatalogStatisticsProvider.FindColumnByPhysicalNumber(bound.Sources[slot].Table, physNum);
    }

    /// <summary>
    /// Resolves the native type code and index/merge-join eligibility for either a base table column
    /// (<paramref name="physNum"/> &gt;= 0) OR a derived/aggregate/projected column
    /// (<paramref name="derivedColIndex"/> &gt;= 0) from <see cref="SourceSlot.Subquery"/> (W-14 C-2).
    /// </summary>
    private static bool TryResolveJoinKeyType(
        BoundSelect bound,
        int slot,
        int physNum,
        int derivedColIndex,
        DatabaseCollation? dbCollation,
        out byte nativeTypeCode)
    {
        nativeTypeCode = 0;
        if ((uint)slot >= (uint)bound.Sources.Count)
        {
            return false;
        }

        SourceSlot src = bound.Sources[slot];
        if (src.Subquery is null)
        {
            ColumnDescriptor? col = ResolveSlotColumn(bound, slot, physNum);
            if (col is null || !IsColumnEligibleForIndexOrMergeJoin(col, dbCollation))
            {
                return false;
            }
            nativeTypeCode = col.TypeCode;
            return true;
        }

        // Derived table / aggregate / projected column (LogicalDerivedScope / LogicalAggregate / LogicalProject)
        BoundSelect derived = src.Subquery;
        if ((uint)derivedColIndex >= (uint)derived.ColumnList.Count)
        {
            return false;
        }

        ResultColumn rc = derived.ColumnList[derivedColIndex];

        // 1. If the derived column directly carries a resolved base ColumnDescriptor (BaseColumn or GroupKey),
        //    check its exact native type & TextSort collation.
        if (rc.SourceColumn is { Column: { } baseCol })
        {
            if (!IsColumnEligibleForIndexOrMergeJoin(baseCol, dbCollation))
            {
                return false;
            }
            nativeTypeCode = baseCol.TypeCode;
            return true;
        }

        if (rc.Program.BareField is { Column: { } bfCol })
        {
            if (!IsColumnEligibleForIndexOrMergeJoin(bfCol, dbCollation))
            {
                return false;
            }
            nativeTypeCode = bfCol.TypeCode;
            return true;
        }

        // 2. Fall back to ResultColumn.FieldType / NonNullType (e.g. aggregate MAX/MIN/COUNT, expression, or nested derived).
        int? daoType = rc.FieldType ?? rc.NonNullType;
        if (!TryMapDaoFieldTypeToNativeType(daoType, out byte mapped))
        {
            return false;
        }
        if (mapped is NativeTypes.Binary or NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Complex or NativeTypes.ExtendedDateTime)
        {
            return false;
        }
        if (IndexKeys.IsText(mapped))
        {
            if (dbCollation is null || SortDescriptors.For(dbCollation.Order, out _) is null)
            {
                return false;
            }
            if (rc.AggregateColumn is { TextSort: { } aggSort } && aggSort != dbCollation.Order)
            {
                return false;
            }
        }
        nativeTypeCode = mapped;
        return true;
    }

    private static bool TryMapDaoFieldTypeToNativeType(int? daoFieldType, out byte nativeType)
    {
        nativeType = daoFieldType switch
        {
            1 => NativeTypes.Boolean,
            2 => NativeTypes.Byte,
            3 => NativeTypes.Integer,
            4 => NativeTypes.Long,
            5 => NativeTypes.Currency,
            6 => NativeTypes.Single,
            7 => NativeTypes.Double,
            8 => NativeTypes.DateTime,
            9 or 11 => NativeTypes.Binary,
            10 => NativeTypes.Text,
            12 => NativeTypes.Memo,
            15 => NativeTypes.Guid,
            16 or 19 or 23 => NativeTypes.BigInt,
            20 => NativeTypes.Numeric,
            26 => NativeTypes.ExtendedDateTime,
            _ => 0,
        };
        return nativeType != 0;
    }

    private static bool IsColumnEligibleForIndexOrMergeJoin(ColumnDescriptor col, DatabaseCollation? dbCollation)
    {
        if (col.CalculatedResultType is not null || col.TypeCode == NativeTypes.Binary || col.TypeCode == NativeTypes.Memo)
        {
            return false;
        }
        if (IndexKeys.IsText(col.TypeCode))
        {
            if (!AccessPathSelector.IsSupportedTextSortForSeek(col))
            {
                return false;
            }
            if (dbCollation is not null && col.TextSort is { } colOrder && colOrder != dbCollation.Order)
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreTypeCodesCompatibleForIndexOrMerge(byte ta, byte tb)
    {
        if (ta == tb)
        {
            return true;
        }
        static bool IsSmallExactInt(byte tc) => tc is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long;
        bool aSmall = IsSmallExactInt(ta);
        bool bSmall = IsSmallExactInt(tb);
        if (aSmall && bSmall)
        {
            return true;
        }
        if (aSmall && tb is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double)
        {
            return true;
        }
        if (bSmall && ta is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double)
        {
            return true;
        }
        return false;
    }

    private static bool TryFindJoinIndex(
        TableDefinition table,
        List<EquiJoinKeyPair> eqPairs,
        BoundSelect leftBound,
        BoundSelect rightBound,
        DatabaseCollation? dbCollation,
        out PhysicalIndex? index,
        out double btreeHeight)
    {
        index = null;
        btreeHeight = 2.0;
        if (table.PhysicalIndexes.Count == 0 || eqPairs.Count == 0)
        {
            return false;
        }
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        var compatibleRightCols = new HashSet<int>();
        for (int i = 0; i < eqPairs.Count; i++)
        {
            EquiJoinKeyPair ep = eqPairs[i];
            // Right side must be a physical column on `table`; left side may be a base column OR a derived/aggregate/projected column (C-2)!
            if (ep.RightColPhys < 0 || (ep.LeftColPhys < 0 && ep.LeftDerivedColIndex < 0))
            {
                continue;
            }
            ColumnDescriptor? rc = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, ep.RightColPhys);
            if (rc is null
                || !IsColumnEligibleForIndexOrMergeJoin(rc, dbCollation)
                || !TryResolveJoinKeyType(leftBound, ep.LeftSlot, ep.LeftColPhys, ep.LeftDerivedColIndex, dbCollation, out byte leftTypeCode)
                || !AreTypeCodesCompatibleForIndexOrMerge(leftTypeCode, rc.TypeCode))
            {
                continue;
            }
            compatibleRightCols.Add(ep.RightColPhys);
        }
        if (compatibleRightCols.Count == 0)
        {
            return false;
        }
        int bestMatchCount = 0;
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            if (pi.Columns.Count == 0 || pi.IgnoreNulls(idxRules))
            {
                continue;
            }
            int matched = 0;
            for (int c = 0; c < pi.Columns.Count; c++)
            {
                if (compatibleRightCols.Contains(pi.Columns[c].PhysicalNumber))
                {
                    matched++;
                }
                else
                {
                    break;
                }
            }
            if (matched > bestMatchCount)
            {
                bestMatchCount = matched;
                index = pi;
                btreeHeight = table.RowCount > 10_000 ? 3.0 : 2.0;
            }
        }
        return index is not null;
    }

    private static bool OrderKeyMatchesJoinKey(
        OrderKeyRequirement ok,
        int slot,
        int colPhys,
        int derivedColIndex)
    {
        if (colPhys >= 0)
        {
            return ok.SourceSlot == slot && ok.ColumnPhysicalNumber == colPhys;
        }
        // Gate 4 M-1: derived DeliveredOrder is remapped into outer slot namespace at LogicalDerivedScope lowering
        // ONLY for provably identity-projected columns, so require exact outer SourceSlot + OutputColumnIndex!
        return derivedColIndex >= 0
            && ok.SourceSlot == slot
            && ok.ColumnPhysicalNumber < 0
            && ok.OutputColumnIndex == derivedColIndex;
    }

    private static bool TryAlignMergeJoinOrder(
        PhysicalOrderProperty leftOrder,
        PhysicalOrderProperty rightOrder,
        List<EquiJoinKeyPair> eqPairs,
        BoundSelect leftBound,
        BoundSelect rightBound,
        DatabaseCollation? dbCollation,
        out ImmutableArray<PhysicalEquiJoinKey> alignedKeys)
    {
        alignedKeys = ImmutableArray<PhysicalEquiJoinKey>.Empty;
        if (eqPairs.Count == 0
            || leftOrder.Kind is not (PhysicalOrderKind.IndexOrder or PhysicalOrderKind.ExplicitKeys)
            || rightOrder.Kind is not (PhysicalOrderKind.IndexOrder or PhysicalOrderKind.ExplicitKeys)
            || leftOrder.Keys.IsDefaultOrEmpty
            || rightOrder.Keys.IsDefaultOrEmpty
            || leftOrder.Keys.Length < eqPairs.Count
            || rightOrder.Keys.Length < eqPairs.Count)
        {
            return false;
        }

        // Gate 4 B-2: verify EVERY equi-join key aligns 1-to-1 with a shared prefix of left.DeliveredOrder and
        // right.DeliveredOrder (matching direction, non-MemoPrefix, matching IsGuid, compatible types), reordering
        // PhysicalEquiJoinKeys to match the shared DeliveredOrder prefix.
        Span<bool> used = eqPairs.Count <= 32 ? stackalloc bool[eqPairs.Count] : new bool[eqPairs.Count];
        var builder = ImmutableArray.CreateBuilder<PhysicalEquiJoinKey>(eqPairs.Count);
        for (int k = 0; k < eqPairs.Count; k++)
        {
            OrderKeyRequirement lk = leftOrder.Keys[k];
            OrderKeyRequirement rk = rightOrder.Keys[k];
            // Gate 4 M-3: reject MemoPrefix (255-char truncated) or mismatched IsGuid / mismatched Descending.
            if (lk.Descending != rk.Descending
                || lk.MemoPrefix || rk.MemoPrefix
                || lk.IsGuid != rk.IsGuid)
            {
                return false;
            }

            int matchedIndex = -1;
            for (int p = 0; p < eqPairs.Count; p++)
            {
                if (used[p])
                {
                    continue;
                }
                EquiJoinKeyPair pair = eqPairs[p];
                if ((pair.LeftColPhys < 0 && pair.LeftDerivedColIndex < 0)
                    || (pair.RightColPhys < 0 && pair.RightDerivedColIndex < 0))
                {
                    continue;
                }
                if (!OrderKeyMatchesJoinKey(lk, pair.LeftSlot, pair.LeftColPhys, pair.LeftDerivedColIndex)
                    || !OrderKeyMatchesJoinKey(rk, pair.RightSlot, pair.RightColPhys, pair.RightDerivedColIndex))
                {
                    continue;
                }
                if (!TryResolveJoinKeyType(leftBound, pair.LeftSlot, pair.LeftColPhys, pair.LeftDerivedColIndex, dbCollation, out byte leftType)
                    || !TryResolveJoinKeyType(rightBound, pair.RightSlot, pair.RightColPhys, pair.RightDerivedColIndex, dbCollation, out byte rightType)
                    || !AreTypeCodesCompatibleForIndexOrMerge(leftType, rightType))
                {
                    return false;
                }
                matchedIndex = p;
                break;
            }
            if (matchedIndex < 0)
            {
                return false;
            }
            used[matchedIndex] = true;
            EquiJoinKeyPair matched = eqPairs[matchedIndex];
            builder.Add(new PhysicalEquiJoinKey(
                matched.LeftSlot,
                matched.LeftColPhys,
                matched.LeftDerivedColIndex,
                matched.RightSlot,
                matched.RightColPhys,
                matched.RightDerivedColIndex));
        }

        alignedKeys = builder.MoveToImmutable();
        return true;
    }

    private double? TryEstimateJoinKeyNdv(BoundSelect bound, int slot, int colPhys, double currentRows)
    {
        if (colPhys < 0 || (uint)slot >= (uint)bound.Sources.Count || bound.Sources[slot].Subquery is not null)
        {
            return null;
        }
        SourceSlot src = bound.Sources[slot];
        TableStatistics ts = _stats.GetTableStatistics(src.TableName, src.Table);
        IndexStatistics? idx = ts.FindBestIndexForLeadingColumn(colPhys);
        if (idx is null || idx.EstimatedNdv <= 0)
        {
            return null;
        }
        return Math.Clamp(idx.EstimatedNdv, 1.0, Math.Max(1.0, currentRows));
    }

    private double EstimateJoinOutputRows(
        LogicalJoinKind kind,
        double leftRows,
        double rightRows,
        List<EquiJoinKeyPair> eqPairs,
        int totalPredicateCount,
        BoundSelect leftBound,
        BoundSelect rightBound)
    {
        if (kind == LogicalJoinKind.Cross || totalPredicateCount == 0)
        {
            return leftRows * rightRows;
        }
        double? leftKeyNdv = null;
        double? rightKeyNdv = null;
        if (eqPairs.Count > 0)
        {
            EquiJoinKeyPair lead = eqPairs[0];
            leftKeyNdv = TryEstimateJoinKeyNdv(leftBound, lead.LeftSlot, lead.LeftColPhys, leftRows);
            rightKeyNdv = TryEstimateJoinKeyNdv(rightBound, lead.RightSlot, lead.RightColPhys, rightRows);
        }
        double baseEst = _stats.EstimateJoinCardinality(kind, leftRows, rightRows, leftKeyNdv, rightKeyNdv, hasEquiKey: eqPairs.Count > 0);
        if (eqPairs.Count > 1)
        {
            // Additional compound equi-join keys reduce fanout further
            baseEst = Math.Max(1.0, baseEst * Math.Pow(0.25, eqPairs.Count - 1));
        }
        return baseEst;
    }

    private static bool HasEdgeBetweenSlots(HashSet<int> a, HashSet<int> b, List<JoinHyperEdge> edges)
    {
        for (int i = 0; i < edges.Count; i++)
        {
            if (PredicateConnectsSlotSets(edges[i].Predicate.ReferencedSlots, a, b))
            {
                return true;
            }
        }
        return false;
    }

    private static bool PredicateConnectsSlotSets(ImmutableHashSet<int> predSlots, HashSet<int> a, HashSet<int> b)
    {
        bool touchesA = false;
        bool touchesB = false;
        foreach (int s in predSlots)
        {
            if (a.Contains(s)) touchesA = true;
            else if (b.Contains(s)) touchesB = true;
            else return false;
        }
        return touchesA && touchesB;
    }
}
