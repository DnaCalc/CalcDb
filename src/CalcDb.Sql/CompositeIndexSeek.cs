using System.Buffers;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Foundation;

namespace CalcDb.Sql;

/// <summary>
/// General composite B-tree index seek and prefix-equality / trailing-range planner for single-table <c>SELECT</c>s
/// (<c>evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb</c> <c>0e3ee585a8.a1</c>;
/// <c>evidence/r-par-1/err-where-evaluation-order</c>).
/// <para>
/// Shares the one <see cref="IndexKeys"/> key codec and <see cref="IndexNavigator"/> B-tree walker with ISAM/Catalog:
/// splits top-level <c>AND</c> conjuncts in any order, matches an equality prefix <c>c_0 = v_0 AND ... AND c_{k-1} = v_{k-1}</c>
/// plus an optional trailing lower/upper range on <c>c_k</c> against any non-<c>IgnoreNulls</c> physical index (both <c>ASC</c>
/// and <c>DESC</c> columns), and yields <see cref="RowId"/> candidates in <c>O(log N + K)</c> (or <c>O(log N + K log K)</c>
/// when sorted into storage <c>(Page, Row)</c> order to preserve ACE 16 cursor ordering).
/// </para>
/// </summary>
internal static unsafe class CompositeIndexSeek
{
    private const byte AscNonNullMarker = 0x7F;
    private const byte DescNonNullMarker = 0x80;

    /// <summary>
    /// Attempts to narrow a single-table <c>SELECT</c> using a physical B-tree index.
    /// Returns <see langword="false"/> (with <paramref name="failure"/> null) to fall back to the caller's scan path
    /// whenever no index bound applies or a comparison cannot be represented losslessly.
    /// </summary>
    internal static bool TryCollectCandidates(
        BoundSelect plan,
        ISqlDatabase database,
        NativeVariant[] parameters,
        PhysicalIndex? requiredIndex,
        bool preserveIndexOrderIfPurePk,
        out RowId[]? candidates,
        out bool inIndexOrder,
        out SqlFailure? failure)
    {
        candidates = null;
        inIndexOrder = false;
        failure = null;

        if (plan.Where is null
            || plan.Tree is not null
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.ComplexExpansionList.Count > 0)
        {
            return false;
        }
        if (plan.Syntax.Where?.Syntax.Root is not { } root)
        {
            return false;
        }

        SourceSlot source = plan.Sources[0];
        TableDefinition table = source.Table;
        if (table.PhysicalIndexes.Count == 0)
        {
            return false;
        }

        var conjuncts = new List<SyntaxNode>(4);
        FlattenAndConjuncts(root, conjuncts);
        if (conjuncts.Count == 0)
        {
            return false;
        }

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        // Single-conjunct `indexedCol <cmp> Null` (e.g., `WHERE ID = Null`, 0e3ee585a8.a1 aq04/mq04):
        // in SQL three-valued logic, comparing any of the 9 non-calculated indexed types against Null always
        // evaluates to Null (0 rows) and never throws.
        if (conjuncts.Count == 1
            && TryMatchNullComparison(table, source, plan, parameters, conjuncts[0], out ColumnDescriptor? nullCol))
        {
            bool hasNonIgnoreNullsIndex = requiredIndex is not null
                ? requiredIndex.Columns.Count > 0
                    && requiredIndex.Columns[0].PhysicalNumber == nullCol!.PhysicalNumber
                    && !requiredIndex.IgnoreNulls(idxRules)
                : table.PhysicalIndexes.Any(pi =>
                    pi.Columns.Count > 0
                    && pi.Columns[0].PhysicalNumber == nullCol!.PhysicalNumber
                    && !pi.IgnoreNulls(idxRules));
            if (hasNonIgnoreNullsIndex)
            {
                candidates = [];
                inIndexOrder = true;
                return true;
            }
        }

        // Identify the table's primary-key physical index number (if any).
        int pkPhysicalNumber = -1;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType
                && li.PhysicalNumber >= 0
                && li.PhysicalNumber < table.PhysicalIndexes.Count)
            {
                pkPhysicalNumber = li.PhysicalNumber;
                break;
            }
        }

        // Parse every conjunct that can contribute an exact, lossless column bound.
        var colBounds = new Dictionary<int, ColumnPredicates>();
        for (int ci = 0; ci < conjuncts.Count; ci++)
        {
            ExtractConjunctBounds(table, source, plan, parameters, database, conjuncts[ci], ci, colBounds);
        }
        if (colBounds.Count == 0)
        {
            return false;
        }

        SeekCandidate? best = null;
        if (requiredIndex is not null)
        {
            best = EvaluateIndex(table, requiredIndex, requiredIndex.Number == pkPhysicalNumber, idxRules, colBounds, conjuncts.Count, preserveIndexOrderIfPurePk);
        }
        else
        {
            foreach (PhysicalIndex pi in table.PhysicalIndexes)
            {
                bool isPk = pi.Number == pkPhysicalNumber;
                SeekCandidate? cand = EvaluateIndex(table, pi, isPk, idxRules, colBounds, conjuncts.Count, preserveIndexOrderIfPurePk);
                if (cand is not null && (best is null || IsBetterCandidate(cand, best, preserveIndexOrderIfPurePk)))
                {
                    best = cand;
                }
            }
        }

        if (best is null)
        {
            return false;
        }

        IndexNavigator? nav = database.OpenIndex(table, best.Index, out string? indexFailure);
        if (indexFailure is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
            return false;
        }
        if (nav is null)
        {
            return false;
        }

        KeyBound startBound = best.StartExclusive ? KeyBound.After(best.StartKey) : KeyBound.Low(best.StartKey);
        KeyBound stopBound = best.StopExclusive ? KeyBound.Low(best.StopKey) : KeyBound.After(best.StopKey);

        var matched = new List<RowId>();
        for (IndexPosition? p = nav.LowerBound(startBound); p is { } at; p = nav.Next(at))
        {
            if (nav.IsAtOrAfter(at, stopBound) || nav.LastFailure is not null)
            {
                break;
            }
            matched.Add(at.Row);
        }
        if (nav.LastFailure is { } navFailure)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
            return false;
        }

        // evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb (0e3ee585a8.a1) &
        // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1 calls 247..268 ACCDB, 665..686 MDB):
        // - Unordered Dynaset on pure PK seek/prefix/range (including ascending composite PK with reversed BETWEEN,
        //   leading-column range, and equality-prefix parameterized range) yields PK order.
        // - Unordered Dynaset single-column range (requiredIndex) yields that ascending index's order.
        // - Unrecorded unordered-Dynaset pure-PK shapes (single-column parameterized bounds, single-column or DESC-PK
        //   reversed BETWEEN, or leading-column range on a non-all-ascending compound PK) stay guarded by name when >= 2 rows qualify.
        // - Snapshot, ForwardOnly, ORDER BY/GROUP BY inputs, secondary-index predicates, and queries with residual
        //   non-indexed predicates yield storage (Page, Row) order.
        if (requiredIndex is null && preserveIndexOrderIfPurePk && best.IsPrimaryKey && !best.HasResidual && matched.Count >= 2)
        {
            bool isAllAscendingCompoundPk = best.Index.Columns.Count > 1 && best.Index.Columns.All(static c => c.Ascending);
            if (best.UsedParameter && !(isAllAscendingCompoundPk && best.EqualityCount >= 1 && best.RangeSides > 0 && !best.UsedReversedBetween))
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DynasetOrder.ParameterRange", "parameterized PK WHERE outside recorded ascending composite PK equality+range on unordered dynaset (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)");
                return false;
            }
            if (best.UsedReversedBetween && !(isAllAscendingCompoundPk && best.EqualityCount >= 1))
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DynasetOrder.RangeShape", "reversed BETWEEN bounds outside recorded ascending composite PK equality+BETWEEN on unordered dynaset (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)");
                return false;
            }
            if (best.Index.Columns.Count > 1 && best.EqualityCount == 0 && !isAllAscendingCompoundPk)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DynasetOrder.CompoundIndex", "range-only leading-column predicate on compound PK with descending column on unordered dynaset (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)");
                return false;
            }
        }

        bool keepIndexOrder = requiredIndex is not null
            || (preserveIndexOrderIfPurePk && best.IsPrimaryKey && !best.HasResidual);
        if (!keepIndexOrder && matched.Count > 1)
        {
            matched.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Row.CompareTo(b.Row));
        }

        candidates = matched.Count == 0 ? [] : [.. matched];
        inIndexOrder = keepIndexOrder;
        return true;
    }

    /// <summary>
    /// Attempts to narrow one base-table slot of a multi-table <c>SELECT</c> using a physical B-tree index over
    /// top-level <c>AND</c> conjuncts of <c>WHERE</c> that constrain <paramref name="slot"/>.
    /// Candidates are returned sorted in ascending physical <c>(Page, Row)</c> order, matching <c>ScanAll</c>.
    /// </summary>
    internal static bool TryCollectSlotCandidates(
        BoundSelect plan,
        int slot,
        ISqlDatabase database,
        NativeVariant[] parameters,
        out List<RowId>? candidates,
        out SqlFailure? failure)
    {
        candidates = null;
        failure = null;

        if (plan.Where is not { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false }
            || plan.ComplexExpansionList.Count > 0
            || plan.Syntax.Where?.Syntax.Root is not { } root
            || slot < 0
            || slot >= plan.Sources.Count)
        {
            return false;
        }

        SourceSlot source = plan.Sources[slot];
        if (source.Subquery is not null || source.Table is not { PhysicalIndexes.Count: > 0 } table)
        {
            return false;
        }

        var conjuncts = new List<SyntaxNode>(4);
        FlattenAndConjuncts(root, conjuncts);
        if (conjuncts.Count == 0)
        {
            return false;
        }

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        if (conjuncts.Count == 1
            && TryMatchNullComparison(table, source, plan, parameters, conjuncts[0], out ColumnDescriptor? nullCol))
        {
            bool hasNonIgnoreNullsIndex = table.PhysicalIndexes.Any(pi =>
                pi.Columns.Count > 0
                && pi.Columns[0].PhysicalNumber == nullCol!.PhysicalNumber
                && !pi.IgnoreNulls(idxRules));
            if (hasNonIgnoreNullsIndex)
            {
                candidates = [];
                return true;
            }
        }

        int pkPhysicalNumber = -1;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType
                && li.PhysicalNumber >= 0
                && li.PhysicalNumber < table.PhysicalIndexes.Count)
            {
                pkPhysicalNumber = li.PhysicalNumber;
                break;
            }
        }

        var colBounds = new Dictionary<int, ColumnPredicates>();
        for (int ci = 0; ci < conjuncts.Count; ci++)
        {
            ExtractConjunctBounds(table, source, plan, parameters, database, conjuncts[ci], ci, colBounds);
        }
        if (colBounds.Count == 0)
        {
            return false;
        }

        SeekCandidate? best = null;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            bool isPk = pi.Number == pkPhysicalNumber;
            SeekCandidate? cand = EvaluateIndex(table, pi, isPk, idxRules, colBounds, conjuncts.Count, preserveIndexOrderIfPurePk: false);
            if (cand is not null && (best is null || IsBetterCandidate(cand, best, preferPurePk: false)))
            {
                best = cand;
            }
        }
        if (best is null)
        {
            return false;
        }

        IndexNavigator? nav = database.OpenIndex(table, best.Index, out string? indexFailure);
        if (indexFailure is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
            return false;
        }
        if (nav is null)
        {
            return false;
        }

        KeyBound startBound = best.StartExclusive ? KeyBound.After(best.StartKey) : KeyBound.Low(best.StartKey);
        KeyBound stopBound = best.StopExclusive ? KeyBound.Low(best.StopKey) : KeyBound.After(best.StopKey);

        var matched = new List<RowId>();
        for (IndexPosition? p = nav.LowerBound(startBound); p is { } at; p = nav.Next(at))
        {
            if (nav.IsAtOrAfter(at, stopBound) || nav.LastFailure is not null)
            {
                break;
            }
            matched.Add(at.Row);
        }
        if (nav.LastFailure is { } navFailure)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
            return false;
        }

        if (matched.Count > 1)
        {
            matched.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Row.CompareTo(b.Row));
        }

        candidates = matched;
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="plan"/>'s single-table <c>WHERE</c> pins an exact
    /// equality prefix on all leading columns <c>0..^1</c> of compound index <paramref name="index"/>
    /// (used by <c>SelectCursor.Preparer.DynasetTieSign</c> for <c>evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb</c>
    /// <c>0e3ee585a8.a1</c> calls 260, 530).
    /// </summary>
    internal static bool MatchesCompoundPrefixForOrderColumn(
        BoundSelect plan,
        ISqlDatabase database,
        NativeVariant[] parameters,
        PhysicalIndex index)
    {
        if (plan.Where is null
            || plan.Tree is not null
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.ComplexExpansionList.Count > 0
            || index.Columns.Count < 2
            || plan.Syntax.Where?.Syntax.Root is not { } root)
        {
            return false;
        }

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (index.IgnoreNulls(idxRules))
        {
            return false;
        }

        SourceSlot source = plan.Sources[0];
        TableDefinition table = source.Table;
        var conjuncts = new List<SyntaxNode>(4);
        FlattenAndConjuncts(root, conjuncts);
        if (conjuncts.Count == 0)
        {
            return false;
        }

        var colBounds = new Dictionary<int, ColumnPredicates>();
        for (int ci = 0; ci < conjuncts.Count; ci++)
        {
            ExtractConjunctBounds(table, source, plan, parameters, database, conjuncts[ci], ci, colBounds);
        }
        if (colBounds.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < index.Columns.Count - 1; i++)
        {
            IndexColumn ic = index.Columns[i];
            if (!colBounds.TryGetValue(ic.PhysicalNumber, out ColumnPredicates? preds))
            {
                return false;
            }
            bool hasNonZeroEq = false;
            for (int e = 0; e < preds.Equalities.Count; e++)
            {
                if (!preds.Equalities[e].IsFloatZero)
                {
                    hasNonZeroEq = true;
                    break;
                }
            }
            if (!hasNonZeroEq)
            {
                return false;
            }
        }
        return true;
    }

    private sealed class SeekCandidate
    {
        public required PhysicalIndex Index { get; init; }
        public required bool IsPrimaryKey { get; init; }
        public required bool IsUnique { get; init; }
        public required int EqualityCount { get; init; }
        public required int RangeSides { get; init; }
        public required bool HasResidual { get; init; }
        public required bool UsedParameter { get; init; }
        public required bool UsedReversedBetween { get; init; }
        public required byte[] StartKey { get; init; }
        public required bool StartExclusive { get; init; }
        public required byte[] StopKey { get; init; }
        public required bool StopExclusive { get; init; }

        public bool IsExactUniquePoint => IsUnique && EqualityCount == Index.Columns.Count && RangeSides == 0;
    }

    private sealed class BoundAtom(KeyValue value, byte[] ascBytes, bool isFloatZero, bool isParameter, bool isReversedBetween, int conjunctIndex)
    {
        public KeyValue Value { get; } = value;
        public byte[] AscBytes { get; } = ascBytes;
        public bool IsFloatZero { get; } = isFloatZero;
        public bool IsParameter { get; } = isParameter;
        public bool IsReversedBetween { get; } = isReversedBetween;
        public int ConjunctIndex { get; } = conjunctIndex;
    }

    private sealed class ColumnPredicates
    {
        public required ColumnDescriptor Column { get; init; }
        public required FieldKeyCodec AscCodec { get; init; }
        public List<BoundAtom> Equalities { get; } = [];
        public List<(BoundAtom Bound, bool Exclusive)> Lowers { get; } = [];
        public List<(BoundAtom Bound, bool Exclusive)> Uppers { get; } = [];
    }

    private static bool IsBetterCandidate(SeekCandidate a, SeekCandidate b, bool preferPurePk)
    {
        // When unordered Dynaset seeks a pure PK predicate, PK always wins to preserve ACE's PK row order.
        if (preferPurePk)
        {
            bool aPurePk = a.IsPrimaryKey && !a.HasResidual;
            bool bPurePk = b.IsPrimaryKey && !b.HasResidual;
            if (aPurePk != bPurePk)
            {
                return aPurePk;
            }
        }
        if (a.IsExactUniquePoint != b.IsExactUniquePoint)
        {
            return a.IsExactUniquePoint;
        }
        if (a.EqualityCount != b.EqualityCount)
        {
            return a.EqualityCount > b.EqualityCount;
        }
        if (a.RangeSides != b.RangeSides)
        {
            return a.RangeSides > b.RangeSides;
        }
        if (a.IsPrimaryKey != b.IsPrimaryKey)
        {
            return a.IsPrimaryKey;
        }
        if (a.IsUnique != b.IsUnique)
        {
            return a.IsUnique;
        }
        if (a.HasResidual != b.HasResidual)
        {
            return !a.HasResidual;
        }
        return a.Index.Columns.Count < b.Index.Columns.Count;
    }

    private static SeekCandidate? EvaluateIndex(
        TableDefinition table,
        PhysicalIndex pi,
        bool isPk,
        IndexDescriptorRules idxRules,
        Dictionary<int, ColumnPredicates> colBounds,
        int totalConjuncts,
        bool preserveIndexOrderIfPurePk)
    {
        if (pi.Columns.Count == 0 || pi.IgnoreNulls(idxRules))
        {
            return null;
        }

        var prefixBytes = new List<byte>(32);
        bool[] covered = new bool[totalConjuncts];
        int eqCount = 0;
        int rangeSides = 0;
        bool usedParameter = false;
        bool usedReversedBetween = false;
        byte[]? startKey = null;
        bool startExcl = false;
        byte[]? stopKey = null;
        bool stopExcl = false;

        for (int i = 0; i < pi.Columns.Count; i++)
        {
            IndexColumn ic = pi.Columns[i];
            if (!colBounds.TryGetValue(ic.PhysicalNumber, out ColumnPredicates? preds))
            {
                break;
            }
            ColumnDescriptor col = preds.Column;
            if (IndexKeys.CodecFor(col, out _, ascending: ic.Ascending) is not { } codec)
            {
                break;
            }

            // Try to match an equality prefix on this column (excluding float 0.0, which maps to [-0.0 .. +0.0]).
            BoundAtom? eqAtom = null;
            for (int e = 0; e < preds.Equalities.Count; e++)
            {
                if (!preds.Equalities[e].IsFloatZero)
                {
                    eqAtom = preds.Equalities[e];
                    break;
                }
            }

            if (eqAtom is not null)
            {
                if (!TryEncodeField(codec, ic.Ascending, eqAtom.Value, out byte[] encoded))
                {
                    break;
                }
                if (prefixBytes.Count + encoded.Length > IndexKeys.RetainedPrefix)
                {
                    break;
                }
                prefixBytes.AddRange(encoded);
                eqCount++;
                for (int e = 0; e < preds.Equalities.Count; e++)
                {
                    if (!preds.Equalities[e].IsFloatZero
                        && preds.Equalities[e].AscBytes.AsSpan().SequenceEqual(eqAtom.AscBytes))
                    {
                        covered[preds.Equalities[e].ConjunctIndex] = true;
                        usedParameter |= preds.Equalities[e].IsParameter;
                    }
                }
                continue;
            }

            // Otherwise try a trailing range bound on this column (combining all lower/upper bounds + float 0.0 equalities).
            if (!TrySelectTightestRange(col, preds, out KeyValue? lowVal, out bool lowExcl, out KeyValue? highVal, out bool highExcl, covered, ref usedParameter, ref usedReversedBetween))
            {
                break;
            }

            rangeSides = (lowVal is not null ? 1 : 0) + (highVal is not null ? 1 : 0);
            if (ic.Ascending)
            {
                if (lowVal is { } lv)
                {
                    if (!TryEncodeField(codec, ascending: true, lv, out byte[] loBytes))
                    {
                        return null;
                    }
                    startKey = Concat(prefixBytes, loBytes);
                    startExcl = lowExcl;
                }
                else
                {
                    startKey = ConcatMarker(prefixBytes, AscNonNullMarker);
                    startExcl = false;
                }

                if (highVal is { } hv)
                {
                    if (!TryEncodeField(codec, ascending: true, hv, out byte[] hiBytes))
                    {
                        return null;
                    }
                    stopKey = Concat(prefixBytes, hiBytes);
                    stopExcl = highExcl;
                }
                else
                {
                    stopKey = ConcatMarker(prefixBytes, AscNonNullMarker);
                    stopExcl = false;
                }
            }
            else
            {
                // DESC column: logical high -> B-tree start, logical low -> B-tree stop;
                // non-null entries begin with 0x80 and NULL entries are 0xFF (strictly after 0x80).
                if (highVal is { } hv)
                {
                    if (!TryEncodeField(codec, ascending: false, hv, out byte[] hiBytes))
                    {
                        return null;
                    }
                    startKey = Concat(prefixBytes, hiBytes);
                    startExcl = highExcl;
                }
                else
                {
                    startKey = ConcatMarker(prefixBytes, DescNonNullMarker);
                    startExcl = false;
                }

                if (lowVal is { } lv)
                {
                    if (!TryEncodeField(codec, ascending: false, lv, out byte[] loBytes))
                    {
                        return null;
                    }
                    stopKey = Concat(prefixBytes, loBytes);
                    stopExcl = lowExcl;
                }
                else
                {
                    stopKey = ConcatMarker(prefixBytes, DescNonNullMarker);
                    stopExcl = false;
                }
            }
            break;
        }

        if (eqCount == 0 && rangeSides == 0)
        {
            return null;
        }

        if (rangeSides == 0)
        {
            byte[] prefixArr = [.. prefixBytes];
            startKey = prefixArr;
            startExcl = false;
            stopKey = prefixArr;
            stopExcl = false;
        }

        if (startKey!.Length > IndexKeys.RetainedPrefix || stopKey!.Length > IndexKeys.RetainedPrefix)
        {
            return null;
        }

        bool hasResidual = false;
        for (int c = 0; c < covered.Length; c++)
        {
            if (!covered[c])
            {
                hasResidual = true;
                break;
            }
        }

        // For unordered Dynaset pure-PK ordering, never claim pure PK if the index has DESC columns (unrecorded).
        if (preserveIndexOrderIfPurePk && isPk && !hasResidual && pi.Columns.Any(static c => !c.Ascending))
        {
            hasResidual = true;
        }

        return new SeekCandidate
        {
            Index = pi,
            IsPrimaryKey = isPk,
            IsUnique = pi.Unique(idxRules),
            EqualityCount = eqCount,
            RangeSides = rangeSides,
            HasResidual = hasResidual,
            UsedParameter = usedParameter,
            UsedReversedBetween = usedReversedBetween,
            StartKey = startKey,
            StartExclusive = startExcl,
            StopKey = stopKey,
            StopExclusive = stopExcl,
        };
    }

    private static bool TrySelectTightestRange(
        ColumnDescriptor col,
        ColumnPredicates preds,
        out KeyValue? lowVal,
        out bool lowExcl,
        out KeyValue? highVal,
        out bool highExcl,
        bool[] covered,
        ref bool usedParameter,
        ref bool usedReversedBetween)
    {
        lowVal = null;
        lowExcl = false;
        highVal = null;
        highExcl = false;

        byte[]? lowAsc = null;
        byte[]? highAsc = null;
        bool any = false;

        // Float 0.0 equalities widen safely to [-0.0 .. +0.0] so both IEEE-754 zeros are visited and Where filters.
        foreach (BoundAtom eq in preds.Equalities)
        {
            if (!eq.IsFloatZero)
            {
                continue;
            }
            any = true;
            covered[eq.ConjunctIndex] = true;
            usedParameter |= eq.IsParameter;
            usedReversedBetween |= eq.IsReversedBetween;
            KeyValue negZero = NegZeroKeyValue(col.TypeCode);
            KeyValue posZero = PosZeroKeyValue(col.TypeCode);
            if (!TryEncodeField(preds.AscCodec, ascending: true, negZero, out byte[] negAsc)
                || !TryEncodeField(preds.AscCodec, ascending: true, posZero, out byte[] posAsc))
            {
                return false;
            }
            TightenLower(ref lowVal, ref lowAsc, ref lowExcl, negZero, negAsc, exclusive: false);
            TightenUpper(ref highVal, ref highAsc, ref highExcl, posZero, posAsc, exclusive: false);
        }

        foreach ((BoundAtom b, bool excl) in preds.Lowers)
        {
            any = true;
            covered[b.ConjunctIndex] = true;
            usedParameter |= b.IsParameter;
            usedReversedBetween |= b.IsReversedBetween;
            KeyValue val = b.Value;
            byte[] asc = b.AscBytes;
            if (b.IsFloatZero)
            {
                val = excl ? PosZeroKeyValue(col.TypeCode) : NegZeroKeyValue(col.TypeCode);
                if (!TryEncodeField(preds.AscCodec, ascending: true, val, out asc))
                {
                    return false;
                }
            }
            TightenLower(ref lowVal, ref lowAsc, ref lowExcl, val, asc, excl);
        }

        foreach ((BoundAtom b, bool excl) in preds.Uppers)
        {
            any = true;
            covered[b.ConjunctIndex] = true;
            usedParameter |= b.IsParameter;
            usedReversedBetween |= b.IsReversedBetween;
            KeyValue val = b.Value;
            byte[] asc = b.AscBytes;
            if (b.IsFloatZero)
            {
                val = excl ? NegZeroKeyValue(col.TypeCode) : PosZeroKeyValue(col.TypeCode);
                if (!TryEncodeField(preds.AscCodec, ascending: true, val, out asc))
                {
                    return false;
                }
            }
            TightenUpper(ref highVal, ref highAsc, ref highExcl, val, asc, excl);
        }

        return any;
    }

    private static void TightenLower(ref KeyValue? current, ref byte[]? currentAsc, ref bool currentExcl, KeyValue candidate, byte[] candAsc, bool exclusive)
    {
        if (current is null)
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
            return;
        }
        int cmp = candAsc.AsSpan().SequenceCompareTo(currentAsc);
        if (cmp > 0 || (cmp == 0 && exclusive))
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
        }
    }

    private static void TightenUpper(ref KeyValue? current, ref byte[]? currentAsc, ref bool currentExcl, KeyValue candidate, byte[] candAsc, bool exclusive)
    {
        if (current is null)
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
            return;
        }
        int cmp = candAsc.AsSpan().SequenceCompareTo(currentAsc);
        if (cmp < 0 || (cmp == 0 && exclusive))
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
        }
    }

    private static KeyValue NegZeroKeyValue(byte typeCode) => typeCode == NativeTypes.Single
        ? new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((uint)BitConverter.SingleToInt32Bits(-0.0f)))
        : new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(-0.0)));

    private static KeyValue PosZeroKeyValue(byte typeCode) => typeCode == NativeTypes.Single
        ? new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((uint)BitConverter.SingleToInt32Bits(0.0f)))
        : new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(0.0)));

    private static byte[] Concat(List<byte> prefix, byte[] suffix)
    {
        byte[] result = new byte[prefix.Count + suffix.Length];
        prefix.CopyTo(result, 0);
        Buffer.BlockCopy(suffix, 0, result, prefix.Count, suffix.Length);
        return result;
    }

    private static byte[] ConcatMarker(List<byte> prefix, byte marker)
    {
        byte[] result = new byte[prefix.Count + 1];
        prefix.CopyTo(result, 0);
        result[prefix.Count] = marker;
        return result;
    }

    private static void FlattenAndConjuncts(SyntaxNode node, List<SyntaxNode> conjuncts)
    {
        if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And, Left: { } l, Right: { } r })
        {
            FlattenAndConjuncts(l, conjuncts);
            FlattenAndConjuncts(r, conjuncts);
        }
        else
        {
            conjuncts.Add(node);
        }
    }

    private static bool TryMatchNullComparison(
        TableDefinition table,
        SourceSlot source,
        BoundSelect plan,
        NativeVariant[] parameters,
        SyntaxNode node,
        out ColumnDescriptor? col)
    {
        col = null;
        if (node.Kind != SyntaxKind.Binary)
        {
            return false;
        }
        if (node.Operation is not (ScalarOperation.Equal or ScalarOperation.NotEqual
            or ScalarOperation.Less or ScalarOperation.LessOrEqual
            or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
        {
            return false;
        }
        if (TryMatchColumn(table, source, plan, node.Left!, out ColumnDescriptor? lc)
            && IsSupportedIndexColumn(lc!)
            && (lc!.TypeCode != NativeTypes.Guid || node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual)
            && IsNullValueNode(table, plan, parameters, node.Right!))
        {
            col = lc;
            return true;
        }
        if (TryMatchColumn(table, source, plan, node.Right!, out ColumnDescriptor? rc)
            && IsSupportedIndexColumn(rc!)
            && (rc!.TypeCode != NativeTypes.Guid || node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual)
            && IsNullValueNode(table, plan, parameters, node.Left!))
        {
            col = rc;
            return true;
        }
        return false;
    }

    private static bool IsNullValueNode(TableDefinition table, BoundSelect plan, NativeVariant[] parameters, SyntaxNode node)
    {
        if (node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
        {
            return true;
        }
        if (TryGetBoundParameterVariant(table, plan, parameters, node, out NativeVariant pv)
            && (VarType)pv.Vt == VarType.Null)
        {
            return true;
        }
        return false;
    }

    private static bool IsSupportedIndexColumn(ColumnDescriptor col) =>
        col.CalculatedResultType is null
        && col.TypeCode is NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
            or NativeTypes.DateTime or NativeTypes.Text
            or NativeTypes.Double or NativeTypes.Single
            or NativeTypes.Currency or NativeTypes.Guid;

    private static void ExtractConjunctBounds(
        TableDefinition table,
        SourceSlot source,
        BoundSelect plan,
        NativeVariant[] parameters,
        ISqlDatabase database,
        SyntaxNode node,
        int conjunctIndex,
        Dictionary<int, ColumnPredicates> colBounds)
    {
        if (node is { Kind: SyntaxKind.Between, Negated: false, Left: { } target, Items: [var lowNode, var highNode] })
        {
            if (!TryMatchColumn(table, source, plan, target, out ColumnDescriptor? col)
                || !IsSupportedIndexColumn(col!)
                || col!.TypeCode == NativeTypes.Guid)
            {
                return;
            }
            if (!TryGetColumnCodec(col, plan, database, out FieldKeyCodec ascCodec))
            {
                return;
            }
            if (!TryExtractBoundValue(table, plan, parameters, col, ascCodec, lowNode, conjunctIndex, out BoundAtom? a)
                || !TryExtractBoundValue(table, plan, parameters, col, ascCodec, highNode, conjunctIndex, out BoundAtom? b))
            {
                return;
            }
            // Access BETWEEN swaps bounds when low > high (BoundExpression.cs:1575; qualified.md R-EXPR-1 Branch D: Between).
            bool reversedBetween = a!.AscBytes.AsSpan().SequenceCompareTo(b!.AscBytes) > 0;
            BoundAtom lo = reversedBetween
                ? new BoundAtom(b.Value, b.AscBytes, b.IsFloatZero, b.IsParameter, isReversedBetween: true, conjunctIndex)
                : a;
            BoundAtom hi = reversedBetween
                ? new BoundAtom(a.Value, a.AscBytes, a.IsFloatZero, a.IsParameter, isReversedBetween: true, conjunctIndex)
                : b;
            ColumnPredicates preds = GetOrAddPredicates(colBounds, col, ascCodec);
            preds.Lowers.Add((lo, false));
            preds.Uppers.Add((hi, false));
            return;
        }

        if (node.Kind != SyntaxKind.Binary)
        {
            return;
        }
        ScalarOperation op = node.Operation;
        if (op is not (ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual
            or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
        {
            return;
        }

        ColumnDescriptor? matchedCol = null;
        SyntaxNode? valNode = null;
        if (TryMatchColumn(table, source, plan, node.Left!, out ColumnDescriptor? leftCol))
        {
            matchedCol = leftCol;
            valNode = node.Right!;
        }
        else if (TryMatchColumn(table, source, plan, node.Right!, out ColumnDescriptor? rightCol))
        {
            matchedCol = rightCol;
            valNode = node.Left!;
            op = op switch
            {
                ScalarOperation.Less => ScalarOperation.Greater,
                ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                ScalarOperation.Greater => ScalarOperation.Less,
                ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
                _ => op,
            };
        }

        if (matchedCol is null || valNode is null || !IsSupportedIndexColumn(matchedCol))
        {
            return;
        }
        if (matchedCol.TypeCode == NativeTypes.Guid && op != ScalarOperation.Equal)
        {
            return;
        }
        if (!TryGetColumnCodec(matchedCol, plan, database, out FieldKeyCodec codec))
        {
            return;
        }
        if (!TryExtractBoundValue(table, plan, parameters, matchedCol, codec, valNode, conjunctIndex, out BoundAtom? atom))
        {
            return;
        }

        ColumnPredicates colPreds = GetOrAddPredicates(colBounds, matchedCol, codec);
        switch (op)
        {
            case ScalarOperation.Equal:
                colPreds.Equalities.Add(atom!);
                break;
            case ScalarOperation.Greater:
                colPreds.Lowers.Add((atom!, true));
                break;
            case ScalarOperation.GreaterOrEqual:
                colPreds.Lowers.Add((atom!, false));
                break;
            case ScalarOperation.Less:
                colPreds.Uppers.Add((atom!, true));
                break;
            case ScalarOperation.LessOrEqual:
                colPreds.Uppers.Add((atom!, false));
                break;
        }
    }

    private static ColumnPredicates GetOrAddPredicates(Dictionary<int, ColumnPredicates> map, ColumnDescriptor col, FieldKeyCodec ascCodec)
    {
        if (!map.TryGetValue(col.PhysicalNumber, out ColumnPredicates? preds))
        {
            preds = new ColumnPredicates { Column = col, AscCodec = ascCodec };
            map[col.PhysicalNumber] = preds;
        }
        return preds;
    }

    private static bool TryGetColumnCodec(ColumnDescriptor col, BoundSelect plan, ISqlDatabase database, out FieldKeyCodec ascCodec)
    {
        ascCodec = default;
        if (col.TypeCode == NativeTypes.Text)
        {
            if (plan.Context.Compare != TextCompareMode.Database
                || database.Context.DatabaseOrder is not DatabaseCollation dbCol
                || dbCol.Sort is null
                || col.TextSort is not { } colSort
                || colSort != dbCol.Order)
            {
                return false;
            }
        }
        if (IndexKeys.CodecFor(col, out _, ascending: true) is not { } found)
        {
            return false;
        }
        ascCodec = found;
        return true;
    }

    private static bool TryMatchColumn(
        TableDefinition table,
        SourceSlot source,
        BoundSelect plan,
        SyntaxNode node,
        out ColumnDescriptor? col)
    {
        col = null;
        if (node.Kind != SyntaxKind.Name || node.Text is not { } name || name.Length == 0)
        {
            return false;
        }

        // Declared parameters shadow column names (including dotted names like [o.ID]) before qualifier splitting (SqlBinder.cs:2561).
        string unbracketedFull = StripBrackets(name);
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            if (plan.Parameters[i].Declared && plan.Parameters[i].Is(unbracketedFull))
            {
                return false;
            }
        }

        string colName;
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        if (dot >= 0)
        {
            if (name.IndexOf('.', dot + 1) >= 0)
            {
                return false;
            }
            // SqlBinder.Column (SqlBinder.cs:2747) resolves qualified names strictly against source.ScopeName
            // (which equals TableName when unaliased, and the alias when aliased).
            string qualifier = StripBrackets(name[..dot]);
            if (!string.Equals(qualifier, source.ScopeName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            colName = StripBrackets(name[(dot + 1)..]);
        }
        else
        {
            colName = unbracketedFull;
        }

        foreach (ColumnDescriptor c in table.Columns)
        {
            if (string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase))
            {
                if (dot < 0 && plan.Sources.Count > 1)
                {
                    for (int si = 0; si < plan.Sources.Count; si++)
                    {
                        SourceSlot other = plan.Sources[si];
                        if (ReferenceEquals(other, source))
                        {
                            continue;
                        }
                        if (other.Subquery is { } sub)
                        {
                            for (int oi = 0; oi < sub.Columns.Count; oi++)
                            {
                                if (string.Equals(sub.Columns[oi].Name, colName, StringComparison.OrdinalIgnoreCase))
                                {
                                    return false;
                                }
                            }
                        }
                        else if (other.Table is { } otherTable)
                        {
                            foreach (ColumnDescriptor oc in otherTable.Columns)
                            {
                                if (string.Equals(oc.Name, colName, StringComparison.OrdinalIgnoreCase))
                                {
                                    return false;
                                }
                            }
                        }
                    }
                }
                col = c;
                return true;
            }
        }
        return false;
    }

    private static string StripBrackets(string name) =>
        name.Length >= 2 && name[0] == '[' && name[^1] == ']' ? name[1..^1] : name;

    private static bool TryGetBoundParameterVariant(
        TableDefinition table,
        BoundSelect plan,
        NativeVariant[] parameters,
        SyntaxNode node,
        out NativeVariant value)
    {
        value = default;
        if (node.Kind != SyntaxKind.Name || node.Text is not { } rawName || rawName.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }
        string name = StripBrackets(rawName);
        if (name == "?")
        {
            return false;
        }

        int matchedIdx = -1;
        for (int i = 0; i < plan.Parameters.Count; i++)
        {
            QueryParameter qp = plan.Parameters[i];
            if (qp.Is(name))
            {
                if (matchedIdx >= 0)
                {
                    return false;
                }
                matchedIdx = i;
            }
        }
        if (matchedIdx < 0 || matchedIdx >= parameters.Length)
        {
            return false;
        }
        QueryParameter p = plan.Parameters[matchedIdx];
        if (p.DaoType is 1 or 15 or 19 or 20 or 26)
        {
            return false;
        }
        if (!p.Declared)
        {
            // Undeclared parameter must not shadow any source table column.
            for (int si = 0; si < plan.Sources.Count; si++)
            {
                SourceSlot s = plan.Sources[si];
                if (s.Subquery is { } sub)
                {
                    for (int oi = 0; oi < sub.Columns.Count; oi++)
                    {
                        if (string.Equals(sub.Columns[oi].Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                }
                else if (s.Table is { } st)
                {
                    foreach (ColumnDescriptor c in st.Columns)
                    {
                        if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                }
            }
        }
        value = parameters[matchedIdx];
        return true;
    }

    private static bool TryExtractBoundValue(
        TableDefinition table,
        BoundSelect plan,
        NativeVariant[] parameters,
        ColumnDescriptor col,
        FieldKeyCodec ascCodec,
        SyntaxNode node,
        int conjunctIndex,
        out BoundAtom? atom)
    {
        atom = null;

        bool neg = false;
        if (node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { } inner })
        {
            neg = true;
            node = inner;
        }

        bool isParam = false;
        NativeVariant variant;
        LiteralKind litKind = default;
        string? literalText = null;

        if (node.Kind == SyntaxKind.Literal)
        {
            litKind = node.Literal;
            variant = node.Value;
            literalText = node.Text;
            if (neg && litKind != LiteralKind.Number)
            {
                return false;
            }
        }
        else if (!neg && TryGetBoundParameterVariant(table, plan, parameters, node, out variant))
        {
            isParam = true;
        }
        else
        {
            return false;
        }

        KeyValue kv;
        bool isFloatZero = false;
        VarType vt = (VarType)variant.Vt;

        switch (col.TypeCode)
        {
            case NativeTypes.Byte:
            case NativeTypes.Integer:
            case NativeTypes.Long:
                {
                    if ((!isParam && litKind != LiteralKind.Number)
                        || vt is not (VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8))
                    {
                        return false;
                    }
                    long rawInt = ReadInteger(variant, vt);
                    if (neg && rawInt == long.MinValue)
                    {
                        return false;
                    }
                    long v = neg ? -rawInt : rawInt;
                    bool fits = col.TypeCode switch
                    {
                        NativeTypes.Byte => v is >= byte.MinValue and <= byte.MaxValue,
                        NativeTypes.Integer => v is >= short.MinValue and <= short.MaxValue,
                        NativeTypes.Long => v is >= int.MinValue and <= int.MaxValue,
                        _ => false,
                    };
                    if (!fits)
                    {
                        return false;
                    }
                    kv = new KeyValue(KeyValueKind.Integer, Integer: v);
                    break;
                }

            case NativeTypes.DateTime:
                {
                    if ((!isParam && litKind != LiteralKind.Date) || vt != VarType.Date)
                    {
                        return false;
                    }
                    double d = variant.Double;
                    if (double.IsNaN(d) || double.IsInfinity(d))
                    {
                        return false;
                    }
                    isFloatZero = d == 0.0;
                    kv = new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(isFloatZero ? 0.0 : d)));
                    break;
                }

            case NativeTypes.Double:
            case NativeTypes.Single:
                {
                    if (!isParam && litKind != LiteralKind.Number)
                    {
                        return false;
                    }
                    double d;
                    switch (vt)
                    {
                        case VarType.UI1:
                        case VarType.I2:
                        case VarType.I4:
                            d = ReadInteger(variant, vt);
                            break;
                        case VarType.I8:
                            d = variant.Int64;
                            if ((long)d != variant.Int64)
                            {
                                return false;
                            }
                            break;
                        case VarType.R4:
                            d = *(float*)&variant.Int64;
                            break;
                        case VarType.R8:
                            d = variant.Double;
                            break;
                        default:
                            return false;
                    }
                    if (double.IsNaN(d) || double.IsInfinity(d))
                    {
                        return false;
                    }
                    if (neg)
                    {
                        d = -d;
                    }
                    if (col.TypeCode == NativeTypes.Single)
                    {
                        float f = (float)d;
                        if (!float.IsFinite(f) || (double)f != d)
                        {
                            return false;
                        }
                        isFloatZero = f == 0.0f;
                        kv = new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((uint)BitConverter.SingleToInt32Bits(isFloatZero ? 0.0f : f)));
                    }
                    else
                    {
                        isFloatZero = d == 0.0;
                        kv = new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(isFloatZero ? 0.0 : d)));
                    }
                    break;
                }

            case NativeTypes.Currency:
                {
                    if (!isParam && litKind != LiteralKind.Number)
                    {
                        return false;
                    }
                    long scaled;
                    if (vt == VarType.Currency)
                    {
                        if (neg && variant.Int64 == long.MinValue)
                        {
                            return false;
                        }
                        scaled = neg ? -variant.Int64 : variant.Int64;
                    }
                    else if (vt is VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8)
                    {
                        const long MaxWhole = long.MaxValue / 10000L;
                        const long MinWhole = long.MinValue / 10000L;
                        long rawInt = ReadInteger(variant, vt);
                        if (neg && rawInt == long.MinValue)
                        {
                            return false;
                        }
                        long whole = neg ? -rawInt : rawInt;
                        if (whole < MinWhole || whole > MaxWhole)
                        {
                            return false;
                        }
                        scaled = whole * 10000L;
                    }
                    else
                    {
                        return false;
                    }
                    kv = new KeyValue(KeyValueKind.ScaledCurrency, Integer: scaled);
                    break;
                }

            case NativeTypes.Text:
                {
                    string text;
                    if (isParam)
                    {
                        if (vt != VarType.Bstr)
                        {
                            return false;
                        }
                        text = variant.Pointer == 0 ? string.Empty : Bstrs.Chars(variant.Pointer).ToString();
                    }
                    else
                    {
                        if (litKind != LiteralKind.Text || literalText is null)
                        {
                            return false;
                        }
                        text = literalText;
                    }
                    if (text.AsSpan().TrimEnd(' ').Length > 255)
                    {
                        return false;
                    }
                    kv = KeyValue.OfText(text.AsMemory());
                    break;
                }

            case NativeTypes.Guid:
                {
                    if (isParam || litKind != LiteralKind.Guid || literalText is null)
                    {
                        return false;
                    }
                    // LiteralKind.Guid text has the canonical form "{guid {xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}}".
                    if (!TryParseGuidLiteral(literalText, out Guid g))
                    {
                        return false;
                    }
                    kv = KeyValue.OfBytes(g.ToByteArray());
                    break;
                }

            default:
                return false;
        }

        if (!TryEncodeField(ascCodec, ascending: true, kv, out byte[] ascBytes))
        {
            return false;
        }
        atom = new BoundAtom(kv, ascBytes, isFloatZero, isParam, isReversedBetween: false, conjunctIndex);
        return true;
    }

    private static bool TryParseGuidLiteral(string text, out Guid guid)
    {
        guid = default;
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.Length < 8
            || span[0] != '{'
            || span[^1] != '}'
            || !span.Slice(1, 4).Equals("guid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        ReadOnlySpan<char> inner = span.Slice(5, span.Length - 6).Trim();
        return Guid.TryParseExact(inner, "B", out guid);
    }

    private static long ReadInteger(in NativeVariant variant, VarType vt)
    {
        NativeVariant copy = variant;
        return vt switch
        {
            VarType.UI1 => *(byte*)&copy.Int64,
            VarType.I2 => *(short*)&copy.Int64,
            VarType.I4 => *(int*)&copy.Int64,
            VarType.I8 => copy.Int64,
            _ => 0,
        };
    }

    private static bool TryEncodeField(FieldKeyCodec codec, bool ascending, KeyValue value, out byte[] encoded)
    {
        encoded = [];
        int cap = value.Kind == KeyValueKind.Text
            ? codec.MaxFieldBytesFor(value.Text.Length)
            : codec.MaxFieldBytes;
        if (cap <= 0 || cap > 4096)
        {
            return false;
        }
        byte[]? rented = cap > 512 ? ArrayPool<byte>.Shared.Rent(cap) : null;
        Span<byte> buf = rented is null ? stackalloc byte[cap] : rented.AsSpan(0, cap);
        try
        {
            if (!IndexKeys.TryWriteField(buf, codec, ascending, value, out int written, TextKeyExtent.WholeSeekArgument))
            {
                return false;
            }
            if (written > IndexKeys.RetainedPrefix)
            {
                return false;
            }
            encoded = buf[..written].ToArray();
            return true;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
