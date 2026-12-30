using System.Globalization;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

public sealed partial class BoundSelect
{
    private sealed partial class Binder
    {
        /// <summary>
        /// The FROM list (II-11 §2: each occurrence its own slot, in textual order): one table, a join tree, or a comma
        /// list of tables. A comma list with a JOIN in it and more than 32 sources (r-fix-expr-sql/join-limit-comma-tables:
        /// 33 fail 3360) are named.
        /// </summary>
        private SqlFailure? Sources(bool allowMixedFrom)
        {
            if (syntax.From.Count > 1 && syntax.From.Any(static s => s is JoinSource))
            {
                // evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb (356242f726.a1):
                // SELECT only, with a single flat 2-table JoinSource plus comma-separated NamedSource(s):
                // calls 26, 30, 37 admit INNER JOIN; calls 34, 35, 36 refuse LEFT JOIN with DAO 3296 ("JOIN expression not supported.").
                if (!allowMixedFrom)
                {
                    return Open("NotModelled.MixedFrom", "a comma list with a JOIN in UPDATE/DELETE (only SELECT is recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                }
                JoinSource? singleFlatJoin = null;
                foreach (SourceSyntax item in syntax.From)
                {
                    if (item is JoinSource j)
                    {
                        if (singleFlatJoin is not null || j.Left is not NamedSource || j.Right is not NamedSource)
                        {
                            return Open("NotModelled.MixedFrom", "nested or multiple JOINs in a comma list (only a single flat 2-table JOIN mixed with comma tables is recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                        }
                        singleFlatJoin = j;
                    }
                    else if (item is not NamedSource)
                    {
                        return Open("NotModelled.MixedFrom", "a comma list combining a JOIN with a non-table source (only named tables are recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                    }
                }
                if (singleFlatJoin!.Kind == JoinKind.Left)
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3296, "JOIN expression not supported.");
                }
                if (singleFlatJoin.Kind == JoinKind.Right)
                {
                    return Open("NotModelled.MixedFrom", "a comma list with a RIGHT JOIN in it (only INNER JOIN and LEFT JOIN mixed with comma cross-join are recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                }
            }
            var items = new List<SourceNode>();
            foreach (SourceSyntax s in syntax.From)
            {
                if (Tree(s, out SourceNode? node) is { } f)
                {
                    return f;
                }
                items.Add(node!);
            }
            // evidence/r-q75-lab-ready-gate/maketable-computed-join-aggs-and-derived-join-accdb (f3a72f48de.a1 calls 61-66),
            // evidence/r-q106-ready-gate/sql-derived-tables-and-action-subqueries-accdb-mdb (a3cf534d2f.a1 calls 28-68, 133-152):
            // admit explicit JOIN trees and aliased comma-FROM lists containing derived subqueries; unaliased derived
            // tables in multi-source comma FROM stay refused by name.
            if (bound.SourceList.Count > 1
                && syntax.From.Count > 1
                && bound.SourceList.Any(static s => s.Subquery is not null && s.ScopeName.Length == 0))
            {
                return Open("NotModelled.Subquery", "an unaliased derived table combined with another FROM source");
            }
            if (bound.SourceList.Count > 32)
            {
                // r-fix-expr-sql/join-limit-comma-tables calls 18 (33), 29 (34), 40 (50): > 32 comma-joined tables fail 3360.
                if (items.Count > 1 && items.All(static i => i is TableNode))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3360, "Query is too complex.");
                }
                return Open("NotModelled.SourceCount", $"{bound.SourceList.Count} sources (32 comma-joined tables open, >32 comma-joined fail 3360)");
            }
            if (items is [JoinNode rootJoin]
                && bound.SourceList.Count == 32
                && bound.SourceList.All(static s => s.Subquery is null)
                && IsLeftDeepInnerJoinChain(rootJoin))
            {
                // r-fix-expr-sql/join-limit-nest-32 call 7: 32 left-nested base-table INNER JOINs (31 joins, 30 parens) fail 3072 "Invalid argument to function."
                return SqlFailure.Ace(SqlPhase.Bind, 3072, "Invalid argument to function.");
            }
            foreach (IGrouping<string, SourceSlot> same in bound.SourceList.Where(s => s.ScopeName.Length > 0).GroupBy(s => s.ScopeName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                // r-sql-13b/join-cross-forms: FROM CX, CX is 3074;
                // r-def-expr-sql/sql-join-syntax-forms (0de19f645c.a1 call 210): duplicate alias in a JOIN fails 3135;
                // unaliased repeated tables in a JOIN stay NotModelled.RepeatedSource.
                return items.Count > 1 && items.All(i => i is TableNode)
                    ? SqlFailure.Ace(SqlPhase.Bind, 3074, $"Cannot repeat table name '{same.First().ScopeName}' in FROM clause.")
                    : items is [JoinNode] && same.Any(static s => s.HasAlias)
                        ? SqlFailure.Ace(SqlPhase.Bind, 3135, "Syntax error in JOIN operation.")
                        : Open("NotModelled.RepeatedSource", $"'{same.Key}' twice in a join");
            }
            if (bound.SourceList.Count > 1)
            {
                bound.SetTree(items is [SourceNode only] ? only : new CrossNode(items));
            }
            return null;
        }

        private static bool IsLeftDeepInnerJoinChain(SourceNode node) => node switch
        {
            JoinNode j => j.Kind == JoinKind.Inner
                && j.Right is TableNode
                && (j.Left is TableNode || (j.Left is JoinNode leftJoin && IsLeftDeepInnerJoinChain(leftJoin))),
            _ => false,
        };

        private SqlFailure? Tree(SourceSyntax source, out SourceNode? node)
        {
            node = null;
            switch (source)
            {
                case NamedSource named:
                    if (named.ExternalConnect is { } externalConnect)
                    {
                        if (externalConnect.StartsWith("ODBC;", StringComparison.OrdinalIgnoreCase))
                        {
                            // r-dao-1-err-1/err-dao-order, r-q66-ready-gate/create-props-rich-and-parameter-values-accdb call 124:
                            // SELECT * FROM [ODBC;DSN=...;].T fails 3146 ("ODBC--call failed.").
                            return SqlFailure.Ace(SqlPhase.Bind, 3146, "ODBC--call failed.");
                        }
                        return Open("NotModelled.ExternalSource", $"FROM [{externalConnect}].{named.Name}");
                    }
                    if (database.Table(named.Name) is not { } table)
                    {
                        if (database.IsQuery(named.Name))
                        {
                            if (_bindContext.AllowViewExpansion && database.SavedSelectSql(named.Name) is { } viewSql)
                            {
                                // r-cat-1/nested-querydef, r-cat-1b/rename-query-dependent-query: allow multi-hop saved query
                                // expansion with cycle protection and propagate parse/bind errors (e.g. 3078 / 3061) instead of
                                // collapsing them into NotModelled.QuerySource.
                                HashSet<string> activeViews = _bindContext.ExpandingViews ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                if (!activeViews.Add(named.Name))
                                {
                                    return Open("NotModelled.QuerySource", $"recursive saved query cycle through '{named.Name}'");
                                }
                                try
                                {
                                    SelectSyntax? viewSyntax = SqlParser.Parse(viewSql, out SqlFailure? viewParseFailure);
                                    if (viewSyntax is null)
                                    {
                                        return viewParseFailure!;
                                    }
                                    if (!viewSyntax.WithOwnerAccess)
                                    {
                                        BoundSelect? viewInner = Bind(viewSyntax, database, ownsSyntax: true, parameters: [], out SqlFailure? viewBindFail, ansi92Like: _context.Ansi92Like, hostContext: _hostContext, bindContext: _bindContext.Nested(allowViewExpansion: true, expandingViews: activeViews));
                                        if (viewBindFail is null && viewInner is not null && viewInner.ParameterList.Count == 0)
                                        {
                                            int viewIndex = bound.SourceList.Count;
                                            bound.SourceList.Add(new SourceSlot(viewIndex, named.ScopeName, viewInner) { SavedQueryName = named.Name, HasAlias = named.Alias is not null });
                                            node = new TableNode(viewIndex);
                                            return null;
                                        }
                                        viewInner?.Dispose();
                                        if (viewInner is null)
                                        {
                                            viewSyntax.Dispose();
                                        }
                                        if (viewBindFail is not null)
                                        {
                                            return viewBindFail;
                                        }
                                    }
                                    else
                                    {
                                        viewSyntax.Dispose();
                                    }
                                }
                                finally
                                {
                                    activeViews.Remove(named.Name);
                                }
                            }
                            return Open("NotModelled.QuerySource", $"saved query {named.Name} as a source (W-07/saved-definition reads it)");
                        }
                        if (database.TryResolveLinkedTableFailure(named.Name) is { } linkedFailure)
                        {
                            return linkedFailure;
                        }
                        return SqlFailure.Ace(SqlPhase.Bind, 3078, SqlMessages.NoInputTable(named.Name));
                    }
                    if (database.IsSystemTable(named.Name, table))
                    {
                        // qualified.md R-CAT-1, r-cat-1/catalog-accdb, r-cat-1/catalog-mdb, r-cat-1b/rel-msys-rows, r-cat-1/order-variants #60-#63:
                        // SELECT on a system table fails 3112 under default Admin, deferred until WHERE subqueries bind so subquery 3112 wins.
                        _deferredSystemTableFailure ??= SqlFailure.Ace(SqlPhase.Bind, 3112, SqlMessages.NoReadPermission(named.Name));
                    }
                    int index = bound.SourceList.Count;
                    bound.SourceList.Add(new SourceSlot(index, named.ScopeName, named.Name, table) { HasAlias = named.Alias is not null });
                    node = new TableNode(index);
                    return null;
                case SubquerySource sub:
                    // r-sql-13b/params-positions (calls 245..265): propagate the outer query's parameter list into
                    // derived tables so declared (and implicit) outer parameters resolve inside FROM (...).
                    BoundSelect? inner = Bind(sub.Query, database, ownsSyntax: false, parameters: bound.ParameterList, out SqlFailure? subFailure, ansi92Like: _context.Ansi92Like, hostContext: _hostContext, bindContext: _bindContext.Nested());
                    if (subFailure is not null)
                    {
                        return subFailure;
                    }
                    if (inner!.ParametersFailure is { } subParamFailure)
                    {
                        bound.ParametersFailure ??= subParamFailure;
                    }
                    int subIndex = bound.SourceList.Count;
                    bound.SourceList.Add(new SourceSlot(subIndex, sub.ScopeName, inner));
                    node = new TableNode(subIndex);
                    return null;
                case JoinSource join:
                    if (Tree(join.Left, out SourceNode? left) is { } lf)
                    {
                        return lf;
                    }
                    if (Tree(join.Right, out SourceNode? right) is { } rf)
                    {
                        return rf;
                    }
                    node = new JoinNode(join.Kind, left!, right!, join.On);
                    return null;
                default:
                    return Open("NotModelled.Source", source.GetType().Name);
            }
        }

        /// <summary>
        /// The joins' admission (qualified.md R-SQL-1 SQL-J and SQL-B, rules with their records at each check), then their
        /// ON programs. Left and right joins in one tree, an inner join deeper than a direct operand of an outer join, and
        /// an inner join over a nested outer join that is not its direct operand are not recorded and named.
        /// </summary>
        private SqlFailure? JoinChecks(SourceNode node)
        {
            switch (node)
            {
                case CrossNode cross:
                    foreach (SourceNode item in cross.Items)
                    {
                        if (JoinChecks(item) is { } f)
                        {
                            return f;
                        }
                    }
                    return null;
                case JoinNode join:
                    if (JoinChecks(join.Left) is { } lf)
                    {
                        return lf;
                    }
                    if (JoinChecks(join.Right) is { } rf)
                    {
                        return rf;
                    }
                    return Join(join);
                default:
                    return null;
            }
        }

        /// <summary>
        /// Classify a two-table join for ACE's row-order rules (qualified.md R-SQL-1 SQL-J, PAR-ORDER): a comma cross join
        /// with no join predicate in WHERE, an equality join (INNER JOIN ... ON a = b or comma list with WHERE a = b), or an
        /// outer equality join (LEFT / RIGHT JOIN ... ON a = b). Three or more tables, non-equality ON, and other forms stay
        /// unclassified (null).
        /// </summary>
        private void ClassifyTwoTable()
        {
            if (bound.SourceList.Count == 3
                && bound.ComplexExpansionList.Count == 0
                && bound.Tree is CrossNode { Items: [TableNode { Slots: [0] }, TableNode { Slots: [1] }, TableNode { Slots: [2] }] }
                && bound.SourceList[0].Subquery is null
                && bound.SourceList[1].Subquery is null
                && bound.SourceList[2].Subquery is null
                && bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                && bound.SourceList[0].Table.FirstPage == bound.SourceList[2].Table.FirstPage
                && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(bound.SourceList[0].TableName, bound.SourceList[2].TableName, StringComparison.OrdinalIgnoreCase))
            {
                // evidence/r-txn-1/create-a-accdb (5e9fb1e569.a1 call 44; frozen r-txn-1-a-accdb.accdb) and
                // evidence/r-txn-1/create-a-mdb (3cf7c395f4.a1 call 44; frozen r-txn-1-a-mdb.mdb):
                // WHERE-less 3-way self-comma-join INSERT ... SELECT over a single-page (<= 10 rows) base table with a
                // single ascending non-IgnoreNulls Long PK iterates right-to-left (slot 2 outer, slot 1 middle, slot 0 inner).
                if ((syntax.Where is null && IsRecordedThreeWaySelfCrossPkTable(bound.SourceList[0].Table))
                    || (syntax.Where is { Syntax.Root: { } threeWayWhere } && IsRecordedThreeWaySelfCrossWhere(threeWayWhere)))
                {
                    bound.SetThreeWaySelfCrossWhere();
                    return;
                }
            }
            if (bound.SourceList.Count != 2
                || bound.Tree is null
                || bound.ComplexExpansionList.Count > 0
                || bound.SourceList[0].Subquery is not null
                || bound.SourceList[1].Subquery is not null)
            {
                return;
            }
            if (bound.Tree is JoinNode { Left: TableNode { Slots: [0] }, Right: TableNode { Slots: [1] } } join)
            {
                if (!TryTwoTableEquality(join.OnSyntax.Syntax.Root!, out ColumnDescriptor? leftKey, out ColumnDescriptor? rightKey))
                {
                    if (join.Kind == JoinKind.Inner
                        && syntax.Where is { Syntax.Root: { } selfWhere }
                        && bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                        && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase)
                        && IsRecordedSelfJoinPkPlusOneWhere(selfWhere, bound.SourceList[0].Table))
                    {
                        bound.SetSelfJoinPkPlusOneWhere();
                    }
                    return;
                }
                TwoTableJoinForm form = join.Kind switch
                {
                    JoinKind.Left => TwoTableJoinForm.LeftEquality,
                    JoinKind.Right => TwoTableJoinForm.RightEquality,
                    _ => TwoTableJoinForm.InnerEquality,
                };
                FindLeadingIndex(bound.SourceList[0].Table, leftKey!, out PhysicalIndex? leftIndex, out bool ambiguousLeft);
                FindLeadingIndex(bound.SourceList[1].Table, rightKey!, out PhysicalIndex? rightIndex, out bool ambiguousRight);
                AnalyzeWhere(syntax.Where, out bool touchesBoth, out bool touchesIndexed);
                bound.SetTwoTable(new TwoTableJoin(form, leftKey, rightKey, leftIndex, rightIndex, ambiguousLeft, ambiguousRight, touchesBoth || touchesIndexed, HasExtraWhere: syntax.Where is not null, IsCommaJoin: false));
                return;
            }
            if (bound.Tree is CrossNode { Items: [TableNode { Slots: [0] }, TableNode { Slots: [1] }] })
            {
                if (syntax.Where is { } where && TryTwoTableEquality(where.Syntax.Root!, out ColumnDescriptor? leftKey, out ColumnDescriptor? rightKey))
                {
                    FindLeadingIndex(bound.SourceList[0].Table, leftKey!, out PhysicalIndex? leftIndex, out bool ambiguousLeft);
                    FindLeadingIndex(bound.SourceList[1].Table, rightKey!, out PhysicalIndex? rightIndex, out bool ambiguousRight);
                    bound.SetTwoTable(new TwoTableJoin(TwoTableJoinForm.InnerEquality, leftKey, rightKey, leftIndex, rightIndex, ambiguousLeft, ambiguousRight, WhereTouchesBothOrIndexed: false, HasExtraWhere: false, IsCommaJoin: true));
                    return;
                }
                AnalyzeWhere(syntax.Where, out bool touchesBoth, out bool touchesIndexed);
                if (touchesBoth)
                {
                    if (syntax.Where is { } twoWayWhere
                        && bound.SourceList[0].Subquery is null
                        && bound.SourceList[1].Subquery is null
                        && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsRecordedMemoSelfJoinWhere(twoWayWhere.Syntax.Root!))
                        {
                            bound.SetMemoSelfJoinWhere();
                        }
                        else if (bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                            && IsRecordedTwoWaySelfCrossWhere(twoWayWhere.Syntax.Root!))
                        {
                            bound.SetTwoWaySelfCrossWhere();
                        }
                    }
                    return;
                }
                if (syntax.Where is { Syntax.Root: { } slot0RangeWhere }
                    && bound.SourceList[0].Subquery is null
                    && bound.SourceList[1].Subquery is null
                    && bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                    && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase)
                    && IsRecordedTwoWaySelfCrossSlot0PkRangeWhere(slot0RangeWhere))
                {
                    bound.SetTwoWaySelfCrossSlot0PkRangeWhere();
                }
                bound.SetTwoTable(new TwoTableJoin(TwoTableJoinForm.Cross, null, null, null, null, false, false, touchesIndexed, HasExtraWhere: syntax.Where is not null, IsCommaJoin: true));
            }
        }

        /// <summary>
        /// Recognizes <c>WHERE A.&lt;pk&gt; + 1 = B.&lt;pk&gt;</c> over a self-joined table with a single ascending
        /// non-IgnoreNulls Long PRIMARY KEY (<c>evidence/r-q2-fmt-sort/collide-expansion-ae-ligature</c>,
        /// <c>collide-expansion-decomposed-e</c>, <c>collide-expansion-ffi-ligature</c>,
        /// <c>collide-expansion-sharp-s</c>, <c>collide-expansion-sharp-s-mdb</c>).
        /// </summary>
        private bool IsRecordedSelfJoinPkPlusOneWhere(SyntaxNode root, TableDefinition table)
        {
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            LogicalIndex? pkLogical = null;
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.IndexType == idxRules.PrimaryKeyType)
                {
                    pkLogical = li;
                    break;
                }
            }
            if (pkLogical is null
                || table.PhysicalOf(pkLogical) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules)
                || table.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber) is not { TypeCode: NativeTypes.Long, CalculatedResultType: null } pkDesc)
            {
                return false;
            }
            if (root is not
                {
                    Kind: SyntaxKind.Binary,
                    Operation: ScalarOperation.Equal,
                    Left:
                    {
                        Kind: SyntaxKind.Binary,
                        Operation: ScalarOperation.Add,
                        Left: { Kind: SyntaxKind.Name, Text: { } leftName },
                        Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Text: "1" },
                    },
                    Right: { Kind: SyntaxKind.Name, Text: { } rightName },
                })
            {
                return false;
            }
            return _scope.Resolve(leftName, out _) is { Source: 0 } lb
                && _scope.Resolve(rightName, out _) is { Source: 1 } rb
                && lb.Column.PhysicalNumber == pkDesc.PhysicalNumber
                && rb.Column.PhysicalNumber == pkDesc.PhysicalNumber;
        }

        private bool IsRecordedMemoSelfJoinWhere(SyntaxNode root)
        {
            var conjuncts = new List<SyntaxNode>();
            CollectAndConjuncts(root, conjuncts);
            bool hasCrossMemo = false;
            foreach (SyntaxNode c in conjuncts)
            {
                if (c is not { Kind: SyntaxKind.Binary, Left: { Kind: SyntaxKind.Name, Text: { } lt }, Right: { Kind: SyntaxKind.Name, Text: { } rt } })
                {
                    return false;
                }
                if (_scope.Resolve(lt, out _) is not { } lb || _scope.Resolve(rt, out _) is not { } rb || lb.Source == rb.Source)
                {
                    return false;
                }
                bool bothMemo = EffectiveType(lb.Column) == NativeTypes.Memo && EffectiveType(rb.Column) == NativeTypes.Memo;
                if (bothMemo && c.Operation is ScalarOperation.Equal or ScalarOperation.Less)
                {
                    hasCrossMemo = true;
                }
                else if (!bothMemo && c.Operation == ScalarOperation.Less)
                {
                    // Matches a.id < b.id in r-sql-13b/memo-compare-scope (#15/#25); no cross-alias equality on indexed columns.
                }
                else
                {
                    return false;
                }
            }
            return hasCrossMemo;
        }

        private bool IsRecordedTwoWaySelfCrossWhere(SyntaxNode root)
        {
            // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 108, 111;
            // p1b-after-insert-allocnew pages 49, 53..57): admits a single `<` comparison against a numeric literal where the
            // left side is a +, * arithmetic expression over the single ascending non-IgnoreNulls Long PK column referencing
            // both slots 0 and 1 (`(a.N * 10 + b.N) < 20` / `< 30`). Other shapes stay refused as NotModelled.RowOrder.
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less, Left: { } left, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } })
            {
                return false;
            }
            TableDefinition selfTable = bound.SourceList[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (selfTable.PhysicalIndexes.Count != 1
                || selfTable.LogicalIndexes.Count != 1
                || selfTable.LogicalIndexes[0].IndexType != idxRules.PrimaryKeyType
                || selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules))
            {
                return false;
            }
            int slotMask = 0;
            bool WalkArith(SyntaxNode node)
            {
                switch (node.Kind)
                {
                    case SyntaxKind.Literal:
                        return node.Literal == LiteralKind.Number;
                    case SyntaxKind.Name when node.Text is { } name:
                        if (_scope.Resolve(name, out _) is not { Column: { } col } binding
                            || binding.Source is < 0 or > 1
                            || col.PhysicalNumber != pkCol.PhysicalNumber
                            || EffectiveType(col) != NativeTypes.Long)
                        {
                            return false;
                        }
                        slotMask |= 1 << binding.Source;
                        return true;
                    case SyntaxKind.Binary when node.Operation is ScalarOperation.Add or ScalarOperation.Multiply
                        && node.Left is { } l
                        && node.Right is { } r:
                        return WalkArith(l) && WalkArith(r);
                    default:
                        return false;
                }
            }
            return WalkArith(left) && slotMask == 0b11;
        }

        private bool IsRecordedTwoWaySelfCrossSlot0PkRangeWhere(SyntaxNode root)
        {
            // evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb (7874121c9e.a1 calls 179-182 ACCDB,
            // 240-243 MDB; accdb-frag-before-compact pages 56/77/98/119/140 & mdb-frag-before-compact pages 33/54):
            // admits a single `<` or `>=` comparison of slot 0's single ascending non-IgnoreNulls Long PK column against
            // a numeric literal (`WHERE s1.N < 5` / `WHERE s1.N >= 5`). Other shapes stay refused as NotModelled.RowOrder.
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less or ScalarOperation.GreaterOrEqual, Left: { Kind: SyntaxKind.Name, Text: { } colName }, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } })
            {
                return false;
            }
            TableDefinition selfTable = bound.SourceList[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (selfTable.TableType != 0x4E
                || selfTable.PhysicalIndexes.Count != 1
                || selfTable.LogicalIndexes.Count != 1
                || selfTable.LogicalIndexes[0].IndexType != idxRules.PrimaryKeyType
                || selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules))
            {
                return false;
            }
            return _scope.Resolve(colName, out _) is { Source: 0, Column: { CalculatedResultType: null } col }
                && col.PhysicalNumber == pkCol.PhysicalNumber
                && EffectiveType(col) == NativeTypes.Long;
        }

        private bool IsRecordedThreeWaySelfCrossWhere(SyntaxNode root)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 calls 17, 41, 66, 90),
            // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 18, 27, 36, 45),
            // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 18, 20):
            // admits a single `<` comparison against a numeric literal where the left side is either a bare Long column on
            // slot 0 (`a.N < 3`) or a +, * arithmetic expression over Long columns referencing all three slots 0, 1, 2
            // (`(a.N * 100 + b.N * 10 + c.N) < 300`). Cross-alias equalities and other shapes stay refused as NotModelled.RowOrder.
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less, Left: { } left, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } })
            {
                return false;
            }
            if (!TryRecordedThreeWaySelfCrossPkColumn(bound.SourceList[0].Table, out ColumnDescriptor? pkColumn))
            {
                return false;
            }
            if (left is { Kind: SyntaxKind.Name, Text: { } singleName })
            {
                return _scope.Resolve(singleName, out _) is { Source: 0, Column: { } singleCol }
                    && singleCol.PhysicalNumber == pkColumn!.PhysicalNumber;
            }
            int slotMask = 0;
            bool WalkArith(SyntaxNode node)
            {
                switch (node.Kind)
                {
                    case SyntaxKind.Literal:
                        return node.Literal == LiteralKind.Number;
                    case SyntaxKind.Name when node.Text is { } name:
                        if (_scope.Resolve(name, out _) is not { Column: { } col } binding
                            || binding.Source is < 0 or > 2
                            || col.PhysicalNumber != pkColumn!.PhysicalNumber)
                        {
                            return false;
                        }
                        slotMask |= 1 << binding.Source;
                        return true;
                    case SyntaxKind.Binary when node.Operation is ScalarOperation.Add or ScalarOperation.Multiply
                        && node.Left is { } l
                        && node.Right is { } r:
                        return WalkArith(l) && WalkArith(r);
                    default:
                        return false;
                }
            }
            return WalkArith(left) && slotMask == 0b111;
        }

        private bool IsRecordedThreeWaySelfCrossPkTable(TableDefinition selfTable) =>
            TryRecordedThreeWaySelfCrossPkColumn(selfTable, out _);

        private bool TryRecordedThreeWaySelfCrossPkColumn(TableDefinition selfTable, out ColumnDescriptor? pkColumn)
        {
            pkColumn = null;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (selfTable.TableType != 0x4E
                || selfTable.PhysicalIndexes.Count != 1
                || selfTable.LogicalIndexes.Count != 1
                || selfTable.LogicalIndexes[0].IndexType != idxRules.PrimaryKeyType
                || selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules))
            {
                return false;
            }
            ColumnDescriptor? col = selfTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber);
            if (col is null || EffectiveType(col) != NativeTypes.Long)
            {
                return false;
            }
            pkColumn = col;
            return true;
        }

        private static void CollectAndConjuncts(SyntaxNode node, List<SyntaxNode> conjuncts)
        {
            if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And, Left: { } l, Right: { } r })
            {
                CollectAndConjuncts(l, conjuncts);
                CollectAndConjuncts(r, conjuncts);
                return;
            }
            conjuncts.Add(node);
        }

        /// <summary>
        /// Classify a single base table's WHERE predicate for ACE's unordered dynaset row order
        /// (qualified.md R-CURSOR-1 CUR-POP, R-SQL-1 SQL-J, PAR-ORDER; evidence/r-q14-dynaset-order/*):
        /// no WHERE -> index selection; recorded single-column range shapes (bare column on left with a literal bound
        /// &lt;/&lt;=/&gt;/&gt;=, BETWEEN with ascending literal bounds, col &gt;= a AND col &lt;= b in that order,
        /// NOT (col &lt; a), or Text LIKE with a non-wildcard literal prefix) -> ascending index on that column;
        /// parameter range, unrecorded range shapes, leading-wildcard LIKE, non-Text LIKE, and OR-of-equalities stay
        /// named as Open when the column has an index; everything else -> storage order.
        /// </summary>
        private void ClassifySingleTableWhere()
        {
            if (bound.SourceList.Count != 1 || bound.SourceList[0].Subquery is not null)
            {
                return;
            }
            if (syntax.Where is null)
            {
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.None, null));
                return;
            }
            SyntaxNode root = syntax.Where.Syntax.Root!;
            if (TryRangeBound(root, out ColumnDescriptor? col, out ScalarOperation op, out int notCount, out bool colOnLeft, out bool isLit, out bool hasParam))
            {
                SingleTableWhereKind kind = hasParam
                    ? SingleTableWhereKind.ParameterRange
                    : colOnLeft && isLit && (notCount == 0 || (notCount == 1 && op == ScalarOperation.Less))
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.UnrecordedRangeShape;
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, col));
                return;
            }
            if (root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And }
                && TryRangeBound(root.Left!, out ColumnDescriptor? c1, out ScalarOperation op1, out int n1, out bool l1, out bool lit1, out bool p1)
                && TryRangeBound(root.Right!, out ColumnDescriptor? c2, out ScalarOperation op2, out int n2, out bool l2, out bool lit2, out bool p2)
                && c1!.PhysicalNumber == c2!.PhysicalNumber
                && EffectiveIsLower(op1, n1, l1) != EffectiveIsLower(op2, n2, l2))
            {
                SingleTableWhereKind kind = p1 || p2
                    ? SingleTableWhereKind.ParameterRange
                    : n1 == 0 && l1 && lit1 && op1 == ScalarOperation.GreaterOrEqual
                        && n2 == 0 && l2 && lit2 && op2 == ScalarOperation.LessOrEqual
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.UnrecordedRangeShape;
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, c1));
                return;
            }
            if (root is { Kind: SyntaxKind.Between, Negated: false, Items.Count: 2 }
                && Field(root.Left!) is { } betweenCol
                && ContainsNoColumn(root.Items[0], out bool bp0)
                && ContainsNoColumn(root.Items[1], out bool bp1))
            {
                SingleTableWhereKind kind = bp0 || bp1
                    ? SingleTableWhereKind.ParameterRange
                    : IsLiteralBound(root.Items[0]) && IsLiteralBound(root.Items[1]) && AreAscendingLiterals(root.Items[0], root.Items[1])
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.UnrecordedRangeShape;
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, betweenCol));
                return;
            }
            if (root is { Kind: SyntaxKind.Like, Negated: false }
                && Field(root.Left!) is { } likeCol
                && ContainsNoColumn(root.Right!, out bool lp))
            {
                if (EffectiveType(likeCol) != NativeTypes.Text)
                {
                    bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.NonTextLike, likeCol));
                    return;
                }
                if (root.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } pat })
                {
                    char c0 = pat[0];
                    bool leadingWildcard = (_context.Ansi92Like || root.Alike)
                        ? c0 is '%' or '_' or '[' or '!'
                        : c0 is '*' or '?' or '#' or '[' or '!';
                    SingleTableWhereKind kind = !leadingWildcard
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.LeadingWildcardLike;
                    bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, likeCol));
                    return;
                }
                if (lp)
                {
                    bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.ParameterRange, likeCol));
                    return;
                }
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.UnrecordedRangeShape, likeCol));
                return;
            }
            if (TryOrEqualitiesOnOneColumn(root, out ColumnDescriptor? orCol))
            {
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.OrEqualities, orCol));
                return;
            }
            bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.Other, null));
        }

        private bool TryRangeBound(
            SyntaxNode node,
            out ColumnDescriptor? col,
            out ScalarOperation op,
            out int notCount,
            out bool colOnLeft,
            out bool isLiteral,
            out bool hasParam)
        {
            col = null;
            op = default;
            notCount = 0;
            colOnLeft = false;
            isLiteral = false;
            hasParam = false;
            while (node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Not })
            {
                notCount++;
                node = node.Left!;
            }
            if (node.Kind != SyntaxKind.Binary)
            {
                return false;
            }
            op = node.Operation;
            if (op is not (ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
            {
                return false;
            }
            if (Field(node.Left!) is { } leftCol && ContainsNoColumn(node.Right!, out bool rp))
            {
                col = leftCol;
                colOnLeft = true;
                isLiteral = IsLiteralBound(node.Right!);
                hasParam = rp;
                return true;
            }
            if (Field(node.Right!) is { } rightCol && ContainsNoColumn(node.Left!, out bool lp))
            {
                col = rightCol;
                colOnLeft = false;
                isLiteral = IsLiteralBound(node.Left!);
                hasParam = lp;
                return true;
            }
            return false;
        }

        private static bool EffectiveIsLower(ScalarOperation op, int notCount, bool colOnLeft)
        {
            if (!colOnLeft)
            {
                op = op switch
                {
                    ScalarOperation.Less => ScalarOperation.Greater,
                    ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                    ScalarOperation.Greater => ScalarOperation.Less,
                    _ => ScalarOperation.LessOrEqual,
                };
            }
            if ((notCount & 1) != 0)
            {
                op = op switch
                {
                    ScalarOperation.Less => ScalarOperation.GreaterOrEqual,
                    ScalarOperation.LessOrEqual => ScalarOperation.Greater,
                    ScalarOperation.Greater => ScalarOperation.LessOrEqual,
                    _ => ScalarOperation.Less,
                };
            }
            return op is ScalarOperation.Greater or ScalarOperation.GreaterOrEqual;
        }

        private static bool IsLiteralBound(SyntaxNode node) =>
            node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number or LiteralKind.Text or LiteralKind.Date or LiteralKind.Boolean }
            || node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } };

        private static bool TryGetNumericLiteral(SyntaxNode node, out double value)
        {
            bool neg = false;
            if (node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { } inner })
            {
                neg = true;
                node = inner;
            }
            if (node is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number })
            {
                value = 0;
                return false;
            }
            var v = node.Value;
            value = (VarType)v.Vt switch
            {
                VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 => v.Int64,
                VarType.R4 or VarType.R8 => v.Double,
                VarType.Currency => v.Int64 / 10000.0,
                VarType.Decimal when node.Text is { } text
                    && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) => parsed,
                _ => double.NaN,
            };
            if (double.IsNaN(value))
            {
                return false;
            }
            if (neg)
            {
                value = -value;
            }
            return true;
        }

        private bool AreAscendingLiterals(SyntaxNode low, SyntaxNode high)
        {
            if (TryGetNumericLiteral(low, out double lo) && TryGetNumericLiteral(high, out double hi))
            {
                return lo <= hi;
            }
            if (low is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Date }
                && high is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Date })
            {
                return low.Value.Double <= high.Value.Double;
            }
            if (low is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } lt }
                && high is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } ht })
            {
                return _context.DatabaseOrder is { } order
                    ? order.TryCompare(lt, ht, out int cmp) && cmp <= 0
                    : string.Compare(lt, ht, StringComparison.OrdinalIgnoreCase) <= 0;
            }
            if (low is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Boolean }
                && high is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Boolean })
            {
                return (short)low.Value.Int64 <= (short)high.Value.Int64;
            }
            return false;
        }

        private bool TryOrEqualitiesOnOneColumn(SyntaxNode root, out ColumnDescriptor? col)
        {
            col = null;
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Or })
            {
                return false;
            }
            var branches = new List<SyntaxNode>();
            CollectOr(root, branches);
            if (branches.Count < 2)
            {
                return false;
            }
            foreach (SyntaxNode b in branches)
            {
                if (b is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal })
                {
                    return false;
                }
                ColumnDescriptor? c = Field(b.Left!) is { } lc && ContainsNoColumn(b.Right!, out _) ? lc
                    : Field(b.Right!) is { } rc && ContainsNoColumn(b.Left!, out _) ? rc
                    : null;
                if (c is null)
                {
                    return false;
                }
                if (col is null)
                {
                    col = c;
                }
                else if (col.PhysicalNumber != c.PhysicalNumber)
                {
                    return false;
                }
            }
            return col is not null;
        }

        private static void CollectOr(SyntaxNode node, List<SyntaxNode> into)
        {
            if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Or })
            {
                CollectOr(node.Left!, into);
                CollectOr(node.Right!, into);
                return;
            }
            into.Add(node);
        }

        private bool ContainsNoColumn(SyntaxNode node, out bool hasParam)
        {
            hasParam = false;
            foreach (SyntaxNode n in Walk(node))
            {
                if (n.Kind is SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison)
                {
                    return false;
                }
                if (n.Kind == SyntaxKind.Call && n.Text is { } fn && IsDomainFunctionName(fn))
                {
                    return false;
                }
                if (n.Kind == SyntaxKind.Name && n.Text is { } name)
                {
                    if (_scope.Slot(name) is not null)
                    {
                        return false;
                    }
                    if (bound.ParameterList.Any(p => p.Is(name)))
                    {
                        hasParam = true;
                    }
                }
            }
            return true;
        }

        private bool TryTwoTableEquality(SyntaxNode root, out ColumnDescriptor? leftKey, out ColumnDescriptor? rightKey)
        {
            leftKey = null;
            rightKey = null;
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { Kind: SyntaxKind.Name, Text: { } lt }, Right: { Kind: SyntaxKind.Name, Text: { } rt } })
            {
                return false;
            }
            if (_scope.Resolve(lt, out _) is not { } lb || _scope.Resolve(rt, out _) is not { } rb || lb.Source == rb.Source)
            {
                return false;
            }
            leftKey = lb.Source == 0 ? lb.Column : rb.Column;
            rightKey = lb.Source == 0 ? rb.Column : lb.Column;
            return true;
        }

        private void AnalyzeWhere(Fragment? where, out bool touchesBoth, out bool touchesIndexed)
        {
            touchesBoth = false;
            touchesIndexed = false;
            if (where is null)
            {
                return;
            }
            int mask = 0;
            foreach (SyntaxNode node in Walk(where.Syntax.Root!))
            {
                if (node.Kind == SyntaxKind.Name && node.Text is { } name && _scope.Resolve(name, out _) is { } binding)
                {
                    mask |= 1 << binding.Source;
                    if (bound.SourceList[binding.Source].IndexLeaders.Contains(binding.Column.PhysicalNumber))
                    {
                        touchesIndexed = true;
                    }
                }
            }
            touchesBoth = mask == 3;
        }

        private static void FindLeadingIndex(TableDefinition table, ColumnDescriptor column, out PhysicalIndex? index, out bool ambiguous)
        {
            index = null;
            ambiguous = false;
            int matches = 0;
            foreach (PhysicalIndex pi in table.PhysicalIndexes)
            {
                if (pi.Columns.Count > 0 && pi.Columns[0].PhysicalNumber == column.PhysicalNumber)
                {
                    index ??= pi;
                    matches++;
                }
            }
            ambiguous = matches > 1;
        }

        private static bool Has(SourceNode node, Func<JoinNode, bool> test) =>
            node is JoinNode j && (test(j) || Has(j.Left, test) || Has(j.Right, test));

        /// <summary>The slots an outer join of <paramref name="node"/> (a direct join operand) can Null-extend.</summary>
        private static List<int> NullSide(SourceNode node) => node switch
        {
            JoinNode { Kind: JoinKind.Left } j => j.Right.Slots,
            JoinNode { Kind: JoinKind.Right } j => j.Left.Slots,
            _ => [],
        };

        private bool IsLaterBareAliasedSelectItem(Fragment f, int aliasItemIndex, string alias)
        {
            for (int j = aliasItemIndex + 1; j < syntax.Items.Count; j++)
            {
                SelectItem other = syntax.Items[j];
                if (ReferenceEquals(other.Expression, f))
                {
                    return other.Alias is not null
                        && other.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } bare }
                        && string.Equals(bare, alias, StringComparison.OrdinalIgnoreCase);
                }
            }
            return false;
        }

        private SqlFailure? Join(JoinNode join)
        {
            SqlFailure unsupported = SqlFailure.Ace(SqlPhase.Bind, 3296, "JOIN expression not supported.");
            if (Walk(join.OnSyntax.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Between))
            {
                // r-sql-13b/join-on-predicate-forms (#125: JA.a BETWEEN JB.b AND 4 -> 'JA.a BETWEEN JB.'),
                // r-def-expr-sql/sql-join-syntax-forms (#147: Dm.ID BETWEEN One.ID AND 3 -> 'Dm.ID BETWEEN One.I'):
                // an ON splits at AND, producing "Between operator without And" (3075) quoting the left conjunct minus 1 char.
                if (join.OnSyntax.Syntax.Root is { Kind: SyntaxKind.Between, Negated: false, Items.Count: 2 } between
                    && TryFormatOnBetweenExcerpt(join.OnSyntax, between, out string exactExcerpt))
                {
                    return new SqlFailure(SqlPhase.Bind, 3075, $"Between operator without And{SqlFailure.QueryExpression}{exactExcerpt}'.") { ExcerptExact = true };
                }
                return new SqlFailure(SqlPhase.Bind, 3075, $"Between operator without And{SqlFailure.QueryExpression}{join.OnSyntax.Text(syntax.Source)}'.") { ExcerptExact = false };
            }
            BoundExpression? program;
            SqlFailure? bindFailure;
            _bindingJoinOn = true;
            _mvfJoinBindRefusal = null;
            try
            {
                bindFailure = Program(join.OnSyntax, _scope, out program);
            }
            finally
            {
                _bindingJoinOn = false;
            }
            if (_mvfJoinBindRefusal is { } mvfRefusal)
            {
                program?.Dispose();
                return mvfRefusal;
            }
            if (bindFailure is not null)
            {
                return bindFailure;
            }
            join.On = program;
            bool left = Has(join, j => j.Kind == JoinKind.Left), right = Has(join, j => j.Kind == JoinKind.Right);
            if (left && right)
            {
                return Open("NotModelled.JoinNesting", "left and right joins in one tree (ACE's answer not recorded)");
            }
            SourceNode outerSide = join.Kind switch { JoinKind.Left => join.Right, JoinKind.Right => join.Left, _ => join.Left };
            if (join.Kind != JoinKind.Inner)
            {
                // r-sql-1/b-join-nesting, r-sql-13b/join-nesting-four-tables: an inner join as the Null-extended operand of a
                // left join is 3296; as its preserved operand it opens (r-def-expr-sql/sql-join-syntax-forms).
                if (outerSide is JoinNode { Kind: JoinKind.Inner })
                {
                    return join.Kind == JoinKind.Left ? unsupported : Open("NotModelled.JoinNesting", "an inner join as the Null-extended operand of a right join");
                }
                if (Has(outerSide, j => j.Kind == JoinKind.Inner))
                {
                    return Open("NotModelled.JoinNesting", "an inner join nested deeper in the Null-extended side of an outer join");
                }
            }
            if (join.Kind == JoinKind.Inner && (Has(join.Left, j => j.Kind != JoinKind.Inner && !ReferenceEquals(j, join.Left))
                || Has(join.Right, j => j.Kind != JoinKind.Inner && !ReferenceEquals(j, join.Right))))
            {
                return Open("NotModelled.JoinNesting", "an inner join over an outer join that is not its direct operand");
            }
            SyntaxNode on = join.OnSyntax.Syntax.Root!;
            List<ComplexValueExpansion> mvfRefs = [];
            foreach (SyntaxNode n in Walk(on))
            {
                if (n.Kind == SyntaxKind.Name && n.Text is { } name && TryFindBoundComplexExpansion(name) is { } exp)
                {
                    mvfRefs.Add(exp);
                }
            }
            if (mvfRefs.Count > 0)
            {
                if (join.Kind == JoinKind.Right)
                {
                    return Open("NotModelled.MvfRightJoin", "RIGHT JOIN on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (mvfRefs.Count > 1)
                {
                    return Open("NotModelled.MvfToMvfJoin", "JOIN comparing multiple MVF .Value columns in one ON clause is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (on is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal })
                {
                    return Open("NotModelled.MvfJoinPredicate", "non-equality or compound JOIN ON predicate on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (join.Kind == JoinKind.Left && !join.Left.Slots.Contains(mvfRefs[0].SourceIndex))
                {
                    return Open("NotModelled.MvfLeftJoinRightSide", "LEFT JOIN with an MVF .Value column on the Null-extended right side is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (join.Kind == JoinKind.Inner)
                {
                    bound.HasMvfInnerJoin = true;
                }
            }
            bool outerParenthesized = IsOuterParenthesized(join.OnSyntax.Text(syntax.Source).Trim());
            var conjuncts = new List<SyntaxNode>();
            Conjuncts(on, conjuncts);
            if (!outerParenthesized)
            {
                foreach (SyntaxNode c in conjuncts)
                {
                    if (Sides(c, join, out bool inLeft, out bool inRight, out int fields, out bool nullSide) is { } sideFailure)
                    {
                        return sideFailure;
                    }
                    if (join.Kind == JoinKind.Inner && nullSide)
                    {
                        // r-sql-1/b-join-nesting: (L LEFT JOIN R) INNER JOIN RX ON R.lid = RX.lid is 3296; on the preserved
                        // side it opens (r-def-expr-sql/sql-join-syntax-forms, r-sql-13b/join-nesting-four-tables).
                        return unsupported;
                    }
                    if (!(inLeft && inRight))
                    {
                        // r-sql-1/j-on-variants, r-sql-13b/join-on-predicate-forms, r-def-expr-sql/sql-join-syntax-forms: a
                        // conjunct without a field of each side is 3296 (ON a = 1, ON 1 = 1, ON a In (1, 2), … AND R.qty < 0).
                        if (fields > 1)
                        {
                            return Open("NotModelled.OnOneSide", "an ON conjunct comparing fields of one side only (ACE's answer not recorded)");
                        }
                        return unsupported;
                    }
                }
                if (conjuncts.Count > 1 && join.Kind != JoinKind.Inner)
                {
                    return Open("NotModelled.OnConjuncts", "an unparenthesized outer join ON of several conjuncts, each over both sides (ACE's answer not recorded)");
                }
            }
            else
            {
                if (Sides(on, join, out bool wholeLeft, out bool wholeRight, out int wholeFields, out bool wholeNullSide) is { } wholeFailure)
                {
                    return wholeFailure;
                }
                if (join.Kind == JoinKind.Inner && wholeNullSide)
                {
                    return unsupported;
                }
                if (!(wholeLeft && wholeRight))
                {
                    if (wholeFields > 1)
                    {
                        return Open("NotModelled.OnOneSide", "a parenthesized ON expression comparing fields of one side only (ACE's answer not recorded)");
                    }
                    return unsupported;
                }
                if (join.Kind != JoinKind.Inner)
                {
                    var preservedOnlyNodes = new List<SyntaxNode>();
                    var crossSideNodes = new List<SyntaxNode>();
                    bool hasNonPreservedOnly = false;
                    foreach (SyntaxNode c in conjuncts)
                    {
                        if (Sides(c, join, out bool cLeft, out bool cRight, out _, out _) is { } cFailure)
                        {
                            return cFailure;
                        }
                        if (!cLeft && !cRight)
                        {
                            return Open("NotModelled.OnConjuncts", "an outer join ON conjunct referencing neither side (ACE's answer not recorded)");
                        }
                        if (cLeft && cRight)
                        {
                            crossSideNodes.Add(c);
                            continue;
                        }
                        bool preservedOnly = join.Kind == JoinKind.Left ? (cLeft && !cRight) : (cRight && !cLeft);
                        if (preservedOnly)
                        {
                            preservedOnlyNodes.Add(c);
                        }
                        else
                        {
                            hasNonPreservedOnly = true;
                        }
                    }
                    if (preservedOnlyNodes.Count > 0)
                    {
                        // evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts (60c3603df0.a1 calls 47-48):
                        // parenthesized two-table base-table LEFT JOIN ... ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY ...
                        // drops preserved-side rows failing the preserved-side conjunct (Bob, City='Lyon') and emits matched rows for rows passing it;
                        // SelectCursor refuses at runtime if a row passing PreservedOnFilter has zero inner matches (pre-filter vs inner-join demotion undecided).
                        bool canBindPreservedFilter = join.Kind == JoinKind.Left
                            && ReferenceEquals(join, bound.Tree)
                            && join.Left is TableNode { Slots: [int leftSlot] }
                            && join.Right is TableNode { Slots: [int rightSlot] }
                            && bound.SourceList[leftSlot].Subquery is null
                            && bound.SourceList[rightSlot].Subquery is null
                            && crossSideNodes.Count > 0
                            && !hasNonPreservedOnly
                            && bound.ComplexExpansionList.Count == 0
                            && syntax.Items.Count > 0
                            && !isActionSelect
                            && !allowDuplicateOutputNames
                            && !allowRepeatedSingleSourceColumn
                            && syntax.Predicate == SelectPredicate.All
                            && syntax.Top is null
                            && syntax.Where is null
                            && !syntax.IsCrosstab
                            && syntax.GroupBy.Count == 0
                            && syntax.Having is null
                            && syntax.IntoTarget is null
                            && syntax.OrderBy.Count > 0
                            && !isUnionArm
                            && outerChain is null
                            && _bindContext.RecursionDepth == 0
                            && !join.On!.UsesSubqueries
                            && !Expressions().Any(f => Walk(f.Syntax.Root!).Any(n => AggregateOf(n) is not null))
                            && !conjuncts.Any(p => Walk(p).Any(n => n.Kind is SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison));
                        if (!canBindPreservedFilter)
                        {
                            return Open("NotModelled.OuterJoinPreservedSideOnPredicate", "an outer join ON predicate restricted to the preserved side outside the recorded ordered two-table base LEFT JOIN shape (ACE's answer not recorded)");
                        }
                        SyntaxNode preservedRoot = Conjoin(preservedOnlyNodes);
#pragma warning disable CS0618 // TEMPORARY_W14B_SHIM: migrated to ExpressionProgram in Wave R5
                        BoundExpression? preservedProgram = BoundExpression.Bind(preservedRoot, _scope, bound.Context, bound.HostContext, out ExpressionFailure? pf);
                        if (preservedProgram is null)
                        {
                            return SqlFailure.Of(pf!, SqlPhase.Bind, syntax.Source, join.OnSyntax.Start, join.OnSyntax.End);
                        }
                        SyntaxNode crossSideRoot = Conjoin(crossSideNodes);
                        BoundExpression? crossSideProgram = BoundExpression.Bind(crossSideRoot, _scope, bound.Context, bound.HostContext, out ExpressionFailure? cf);
#pragma warning restore CS0618
                        if (crossSideProgram is null)
                        {
                            preservedProgram.Dispose();
                            return SqlFailure.Of(cf!, SqlPhase.Bind, syntax.Source, join.OnSyntax.Start, join.OnSyntax.End);
                        }
                        join.PreservedOnFilter = preservedProgram;
                        join.CrossSideOn = crossSideProgram;
                    }
                }
            }
            return OnTypes(on);
        }

        private static bool IsOuterParenthesized(string trimmed)
        {
            if (trimmed.Length < 2 || trimmed[0] != '(' || trimmed[^1] != ')')
            {
                return false;
            }
            int depth = 0;
            char quote = '\0';
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (quote != '\0')
                {
                    if (ch == quote)
                    {
                        if (quote is '\'' or '"' && i + 1 < trimmed.Length && trimmed[i + 1] == quote)
                        {
                            i++;
                        }
                        else
                        {
                            quote = '\0';
                        }
                    }
                    continue;
                }
                if (ch is '\'' or '"' or '#' or '`')
                {
                    quote = ch;
                    continue;
                }
                if (ch == '[')
                {
                    quote = ']';
                    continue;
                }
                if (ch == '(')
                {
                    depth++;
                }
                else if (ch == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i == trimmed.Length - 1;
                    }
                }
            }
            return false;
        }

        private static SyntaxNode Conjoin(List<SyntaxNode> nodes)
        {
            SyntaxNode root = nodes[0];
            for (int i = 1; i < nodes.Count; i++)
            {
                root = new SyntaxNode
                {
                    Kind = SyntaxKind.Binary,
                    Operation = ScalarOperation.And,
                    Left = root,
                    Right = nodes[i],
                };
            }
            return root;
        }

        private static void Conjuncts(SyntaxNode node, List<SyntaxNode> into)
        {
            if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And })
            {
                Conjuncts(node.Left!, into);
                Conjuncts(node.Right!, into);
                return;
            }
            into.Add(node);
        }

        /// <summary>Which sides of <paramref name="join"/> a conjunct reads, and whether it reads a slot a nested outer join Null-extends.</summary>
        private SqlFailure? Sides(SyntaxNode conjunct, JoinNode join, out bool inLeft, out bool inRight, out int fields, out bool nullSide)
        {
            inLeft = inRight = nullSide = false;
            fields = 0;
            List<int> nullable = [.. NullSide(join.Left), .. NullSide(join.Right)];
            foreach (SyntaxNode n in Walk(conjunct))
            {
                if (n.Kind != SyntaxKind.Name || n.Text is not { } name)
                {
                    continue;
                }
                if (bound.ParameterList.Any(p => p.Declared && p.Is(name)))
                {
                    // qualified.md SQL-META parameters: a parameter in an ON clause is 3296 (r-sql-13b/params-positions).
                    return SqlFailure.Ace(SqlPhase.Bind, 3296, "JOIN expression not supported.");
                }
                int? slot = _scope.Slot(name);
                if (slot is null && TryFindBoundComplexExpansion(name) is { } complexExp)
                {
                    slot = complexExp.SourceIndex;
                }
                if (slot is null)
                {
                    return Open("NotModelled.OnName", $"'{name}' in an ON clause is no field of the sources (ACE's answer not recorded)");
                }
                fields++;
                inLeft |= join.Left.Slots.Contains(slot.Value);
                inRight |= join.Right.Slots.Contains(slot.Value);
                nullSide |= nullable.Contains(slot.Value);
                if (!join.Slots.Contains(slot.Value))
                {
                    return Open("NotModelled.OnScope", $"'{name}' in an ON clause is outside the join's operands");
                }
            }
            return null;
        }

        /// <summary>
        /// The ON comparison's operand types (qualified.md R-SQL-1 SQL-B; r-sql-1/b-join-bound-types): two Memo fields
        /// compared fail 3118, a Long field equal to a Text field 3615; numeric fields join each other (Single = Double,
        /// Currency = Double open). Other pairs of fields of different families are not recorded and named.
        /// </summary>
        private bool TryFormatOnBetweenExcerpt(Fragment onSyntax, SyntaxNode between, out string excerpt)
        {
            excerpt = "";
            // r-sql-13b/join-on-predicate-forms (#125: JA.a BETWEEN JB.b AND 4 -> 'JA.a BETWEEN JB.'),
            // r-def-expr-sql/sql-join-syntax-forms (#147: Dm.ID BETWEEN One.ID AND 3 -> 'Dm.ID BETWEEN One.I'):
            // only mark ExcerptExact=true for unparenthesized ON with a qualified Table.Col lower bound.
            string rawOn = onSyntax.Text(syntax.Source).TrimStart();
            if (rawOn.StartsWith('(')
                || between.Items[0] is not { Kind: SyntaxKind.Name, Text: { Length: >= 3 } lowText }
                || !lowText.Contains('.'))
            {
                return false;
            }
            string src = syntax.Source;
            int lowPos = between.Offset;
            int highPos = between.Items[1].Offset;
            if (lowPos < onSyntax.Start || highPos <= lowPos || highPos > onSyntax.End)
            {
                return false;
            }
            string mid = src[lowPos..highPos];
            int andRel = mid.LastIndexOf("AND", StringComparison.OrdinalIgnoreCase);
            if (andRel < 0)
            {
                return false;
            }
            string leftConjunct = src[onSyntax.Start..(lowPos + andRel)].Trim();
            if (leftConjunct.Length <= 1)
            {
                return false;
            }
            excerpt = leftConjunct[..^1];
            return true;
        }

        private SqlFailure? OnTypes(SyntaxNode on)
        {
            foreach (SyntaxNode n in Walk(on))
            {
                if (n.Kind != SyntaxKind.Binary || n.Operation is not (ScalarOperation.Equal or ScalarOperation.NotEqual or ScalarOperation.Less
                    or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
                {
                    continue;
                }
                ColumnDescriptor? a = Field(n.Left!), b = Field(n.Right!);
                bool longA = a is not null && EffectiveType(a) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary;
                bool longB = b is not null && EffectiveType(b) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary;
                if (longA || longB)
                {
                    if (n.Operation == ScalarOperation.Equal && a is not null && EffectiveType(a) == NativeTypes.Memo && b is not null && EffectiveType(b) == NativeTypes.Memo)
                    {
                        // r-sql-13b/memo-compare-scope (#5/#6), r-sql-1/b-join-bound-types (#6/#7):
                        // "Cannot join on Memo, OLE, or Hyperlink Object (a.m=b.m)." for top-level unbracketed ON a.m = b.m.
                        string quote = $"{n.Left!.Text}={n.Right!.Text}";
                        bool exact = ReferenceEquals(n, on)
                            && n.Left is { Kind: SyntaxKind.Name, Offset: >= 0 } ln
                            && n.Right is { Kind: SyntaxKind.Name, Offset: >= 0 } rn
                            && ln.Offset < syntax.Source.Length && syntax.Source[ln.Offset] != '['
                            && rn.Offset < syntax.Source.Length && syntax.Source[rn.Offset] != '['
                            && !syntax.Source[ln.Offset..Math.Min(syntax.Source.Length, rn.Offset + (rn.Text?.Length ?? 0))].Contains('[');
                        return new SqlFailure(SqlPhase.Bind, 3118, $"Cannot join on Memo, OLE, or Hyperlink Object ({quote}).") { ExcerptExact = exact, Quote = "Hyperlink Object (" };
                    }
                    return Open("NotModelled.LongValueJoin", "an ON comparison over a Memo, OLE or Binary field other than Memo = Memo");
                }
                if (a is null || b is null || Family(a) == Family(b))
                {
                    continue;
                }
                if (n.Operation == ScalarOperation.Equal
                    && a.CalculatedResultType is null
                    && b.CalculatedResultType is null
                    && ((EffectiveType(a) == NativeTypes.Currency && EffectiveType(b) == NativeTypes.Numeric && b.NumericPrecision <= 28)
                        || (EffectiveType(a) == NativeTypes.Numeric && a.NumericPrecision <= 28 && EffectiveType(b) == NativeTypes.Currency)))
                {
                    // r-fix-expr-sql/eq-decimal-bigint-groups call 29: INNER JOIN ON Currency = DECIMAL(p<=28,s) opens.
                    continue;
                }
                if (n.Operation == ScalarOperation.Equal && Family(a) + Family(b) == 1)
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3615, "Type mismatch in expression.");
                }
                return Open("NotModelled.JoinTypes", $"an ON comparison of a native type {EffectiveType(a)} and a type {EffectiveType(b)} field (ACE's answer not recorded)");
            }
            return null;
        }

        private ColumnDescriptor? Field(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return null;
            }
            if (_scope.Slot(name) is int slot && slot >= 0)
            {
                return bound.SourceList[slot].Column(name[(name.LastIndexOf('.') + 1)..]);
            }
            if (TryFindBoundComplexExpansion(name) is { } exp)
            {
                return exp.ValueColumn;
            }
            return null;
        }

        private ComplexValueExpansion? TryFindBoundComplexExpansion(string name)
        {
            if (bound.ComplexExpansionList.Count == 0 || !TrySplitThreePartName(name, out string qualifier, out string colName, out string propName))
            {
                return null;
            }
            foreach (ComplexValueExpansion exp in bound.ComplexExpansionList)
            {
                if (string.Equals(bound.SourceList[exp.SourceIndex].ScopeName, qualifier, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(exp.ComplexColumn.Name, colName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(exp.ValueColumn.Name, propName, StringComparison.OrdinalIgnoreCase))
                {
                    return exp;
                }
            }
            return null;
        }

        private static bool TrySplitThreePartName(string name, out string part1, out string part2, out string part3)
        {
            part1 = part2 = part3 = "";
            int firstDot = -1;
            int secondDot = -1;
            bool inBracket = false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '[' && !inBracket)
                {
                    inBracket = true;
                }
                else if (c == ']' && inBracket)
                {
                    inBracket = false;
                }
                else if (c == '.' && !inBracket)
                {
                    if (firstDot < 0)
                    {
                        firstDot = i;
                    }
                    else if (secondDot < 0)
                    {
                        secondDot = i;
                    }
                    else
                    {
                        return false;
                    }
                }
            }
            if (inBracket || firstDot <= 0 || secondDot <= firstDot + 1 || secondDot >= name.Length - 1)
            {
                return false;
            }
            part1 = UnbracketIdent(name[..firstDot]);
            part2 = UnbracketIdent(name[(firstDot + 1)..secondDot]);
            part3 = UnbracketIdent(name[(secondDot + 1)..]);
            return part1.Length > 0 && part2.Length > 0 && part3.Length > 0;
        }

        private static string UnbracketIdent(string text)
        {
            string trimmed = text.Trim();
            return trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']' ? trimmed[1..^1] : trimmed;
        }

        /// <summary>0 numeric, 1 text, other families by type code.</summary>
        private static int Family(ColumnDescriptor c) => EffectiveType(c) switch
        {
            NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double => 0,
            NativeTypes.Text => 1,
            var t => 100 + t,
        };

        private SqlFailure? ValidateMvfJoinTree(SourceNode tree)
        {
            if (bound.ComplexExpansionList.Count == 0)
            {
                return null;
            }
            if (Has(tree, static j => j.Kind == JoinKind.Right))
            {
                return Open("NotModelled.MvfRightJoin", "RIGHT JOIN combined with an MVF .Value JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            }
            if (bound.HasMvfInnerJoin && Has(tree, static j => j.Kind == JoinKind.Left))
            {
                return Open("NotModelled.MvfMixedJoinKind", "mixing LEFT JOIN with an MVF .Value INNER JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            }
            return null;
        }
    }
}
