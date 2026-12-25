using System.Buffers.Binary;
using System.Text;
using CalcDb.Format;
using CalcDb.Isam;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
    private sealed record MvfHelperQueryPlan(
        string HelperName,
        IReadOnlyList<QueryRow> ParentRowsWithLink,
        IReadOnlyList<QueryRow> HelperRows);

    private sealed record ParsedMvfJoin(
        short JoinFlag,
        string MvfTable,
        string MvfColumn,
        string OtherTable,
        string OtherColumn,
        bool MvfOnLeft,
        ComplexColumnInfo Info,
        string FkColumnName);

    private enum MvfOutputKind
    {
        PlainColumn,
        MvfValue,
        Aggregate,
    }

    private sealed record ParsedMvfOutput(
        MvfOutputKind Kind,
        string Raw,
        string? Alias,
        string? Table,
        string? Column,
        string? MvfColumn,
        string? AggregateFunc,
        bool AggregateStar);

    private sealed record ParsedMvfExprItem(
        bool IsMvfValue,
        string Table,
        string Column,
        string? OrderDir);

    /// <summary>
    /// Detects whether a saved <c>SELECT</c> <see cref="CreateQueryDefRequest"/> references an ACCDB MVF column's
    /// <c>.Value</c> (joined or single-table) and, when it matches one of the shapes recorded in
    /// <c>evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb</c> (<c>be9be34e8c.a1</c>) or
    /// <c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c> (<c>3ecc609562.a1</c>),
    /// produces the parent <c>Attribute=0x0C</c> link row and companion hidden helper query
    /// (<c>Type = 5</c>, <c>Flags = 0x80020100</c>). Returns <see langword="false"/> with <paramref name="refusal"/>
    /// null for ordinary non-MVF queries, or sets <paramref name="refusal"/> for unrecorded MVF shapes.
    /// </summary>
    private bool TryBuildMvfHelperQuery(
        CreateQueryDefRequest request,
        out MvfHelperQueryPlan? plan,
        out SchemaRefusal? refusal)
    {
        plan = null;
        refusal = null;
        if (!_catalog.LocalTables(_d).Any(static e => string.Equals(e.Name, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        List<QueryRow> joinRows = [];
        List<QueryRow> sourceRows = [];
        List<QueryRow> outputRows = [];
        List<QueryRow> whereRows = [];
        List<QueryRow> groupByRows = [];
        List<QueryRow> orderRows = [];
        bool hasOtherClauses = false;
        foreach (QueryRow r in request.Rows)
        {
            switch (r.Attribute)
            {
                case QueryAttributes.Start:
                case QueryAttributes.End:
                    break;
                case QueryAttributes.Join:
                    joinRows.Add(r);
                    break;
                case QueryAttributes.Source:
                    sourceRows.Add(r);
                    break;
                case QueryAttributes.Output:
                    outputRows.Add(r);
                    break;
                case QueryAttributes.Where:
                    whereRows.Add(r);
                    break;
                case QueryAttributes.GroupBy:
                    groupByRows.Add(r);
                    break;
                case QueryAttributes.OrderBy:
                    orderRows.Add(r);
                    break;
                default:
                    hasOtherClauses = true;
                    break;
            }
        }

        // Map plain base-table sources to their MSysComplexColumns entries (if any).
        var complexByScope = new Dictionary<string, IReadOnlyList<ComplexColumnInfo>>(StringComparer.OrdinalIgnoreCase);
        var tableEntryByScope = new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (QueryRow s in sourceRows)
        {
            if (s.Name1 is null || s.Expression is not null)
            {
                continue;
            }
            string scope = s.Name2 ?? s.Name1;
            CatalogEntry? tableEntry = _catalog.LocalTables(_d)
                .FirstOrDefault(e => string.Equals(e.Name, s.Name1, StringComparison.OrdinalIgnoreCase));
            if (tableEntry is null)
            {
                continue;
            }
            tableEntryByScope[scope] = tableEntry;
            IReadOnlyList<ComplexColumnInfo>? cols = ComplexColumnsCatalog.ReadForTable(
                _cache, _d, _catalog, _pageCount, tableEntry.Id, out _, _overlay);
            if (cols is { Count: > 0 })
            {
                complexByScope[scope] = cols;
            }
        }

        if (complexByScope.Count == 0)
        {
            return false;
        }

        // Single-table MVF .Value SELECT (Template C: Q_MvfNull in 3ecc609562.a1).
        if (joinRows.Count == 0)
        {
            return TryBuildSingleTableMvfHelperQuery(
                request,
                sourceRows,
                outputRows,
                whereRows,
                groupByRows,
                orderRows,
                hasOtherClauses,
                complexByScope,
                tableEntryByScope,
                out plan,
                out refusal);
        }

        // Check whether any JOIN ON expression references a complex column on any source.
        bool anyComplexJoin = false;
        var parsedJoins = new List<ParsedMvfJoin>(joinRows.Count);
        foreach (QueryRow j in joinRows)
        {
            if (j.Expression is null)
            {
                continue;
            }
            if (!TryParseSimpleEquality(j.Expression, out string lhs, out string rhs))
            {
                if (MentionsComplexColumn(j.Expression, complexByScope))
                {
                    refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef with non-equality or compound MVF JOIN ON expression is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                    return false;
                }
                continue;
            }

            bool lhs3 = TrySplitThreePart(lhs, out string lTbl, out string lCol, out string lProp);
            bool rhs3 = TrySplitThreePart(rhs, out string rTbl, out string rCol, out string rProp);
            ComplexColumnInfo? lhsInfo = lhs3 ? FindComplexColumn(complexByScope, lTbl, lCol) : null;
            ComplexColumnInfo? rhsInfo = rhs3 ? FindComplexColumn(complexByScope, rTbl, rCol) : null;

            if (lhsInfo is null && rhsInfo is null)
            {
                if (MentionsComplexColumn(j.Expression, complexByScope))
                {
                    refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef referencing a complex column in JOIN ON without 3-part Table.Col.Value form is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                    return false;
                }
                continue;
            }

            anyComplexJoin = true;
            if (lhsInfo is not null && rhsInfo is not null)
            {
                refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef joining two MVF .Value columns is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                return false;
            }

            bool mvfOnLeft = lhsInfo is not null;
            ComplexColumnInfo info = mvfOnLeft ? lhsInfo! : rhsInfo!;
            string mvfTbl = mvfOnLeft ? lTbl : rTbl;
            string mvfProp = mvfOnLeft ? lProp : rProp;
            string otherExpr = mvfOnLeft ? rhs : lhs;

            if (!string.Equals(mvfProp, "Value", StringComparison.OrdinalIgnoreCase)
                || info.DaoComplexType is not (>= 102 and <= 109))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef joining on complex column '{mvfTbl}.{info.ColumnName}.{mvfProp}' (only MVF .Value is recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                return false;
            }

            if (!TrySplitTwoPart(otherExpr, out string otherTbl, out string otherCol))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef MVF JOIN ON '{j.Expression}' does not compare against a Table.Column (not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                return false;
            }

            TableDefinition? flatDef = ComplexColumnsCatalog.OpenFlatTable(_cache, _d, info.FlatTableId, out string? flatFail, _overlay);
            ColumnDescriptor? fkCol = flatDef?.Columns.FirstOrDefault(static c => (c.ExtendedFlags & 0x08) != 0);
            if (flatDef is null || fkCol is null || string.IsNullOrEmpty(info.FlatTableName))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: cannot open MVF flat table for '{mvfTbl}.{info.ColumnName}': {flatFail ?? "missing FK column"}");
                return false;
            }

            parsedJoins.Add(new ParsedMvfJoin(
                j.Flag ?? 0,
                tableEntryByScope[mvfTbl].Name,
                info.ColumnName,
                tableEntryByScope.TryGetValue(otherTbl, out CatalogEntry? otherEntry) ? otherEntry.Name : otherTbl,
                otherCol,
                mvfOnLeft,
                info,
                fkCol.Name));
        }

        if (!anyComplexJoin)
        {
            if (AnyRowMentionsComplex(outputRows, whereRows, groupByRows, orderRows, complexByScope))
            {
                refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef referencing an MVF column outside JOIN ON in a non-MVF joined query is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
            }
            return false;
        }

        if (request.IsAdoDdl || request.Family != QueryFamily.Select)
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: ADO CREATE VIEW/PROCEDURE or non-SELECT query joining on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            return false;
        }

        if (hasOtherClauses
            || parsedJoins.Count != joinRows.Count
            || whereRows.Count > 1
            || sourceRows.Any(static s => s.Name1 is null || s.Name2 is not null || s.Expression is not null)
            || outputRows.Count == 0
            || outputRows.Any(static o => o.Name2 is not null || (o.Flag ?? 0) != 0 || o.Expression is null)
            || groupByRows.Any(static g => g.Expression is null || g.Name1 is not null || g.Name2 is not null || (g.Flag ?? 0) != 0)
            || orderRows.Any(static o => o.Expression is null || (o.Name1 is not null && !string.Equals(o.Name1, "d", StringComparison.OrdinalIgnoreCase))))
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef combining MVF .Value JOIN with HAVING/PARAMETERS/Options/table aliases is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
            return false;
        }

        string mvfTable = parsedJoins[0].MvfTable;
        if (parsedJoins.Any(j => !string.Equals(j.MvfTable, mvfTable, StringComparison.OrdinalIgnoreCase)))
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef joining MVF columns across multiple MVF tables is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            return false;
        }

        var joinByMvfCol = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < parsedJoins.Count; i++)
        {
            joinByMvfCol[parsedJoins[i].MvfColumn] = i;
        }

        bool isGrouped = groupByRows.Count > 0;
        var parsedOutputs = new List<ParsedMvfOutput>(outputRows.Count);
        bool projectsMvfValue = false;
        foreach (QueryRow o in outputRows)
        {
            if (!TryParseMvfOutput(o, mvfTable, joinByMvfCol, allowAggregates: isGrouped, out ParsedMvfOutput? parsed))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef MVF JOIN output '{o.Expression}' (alias '{o.Name1 ?? ""}') is not a recorded expression shape in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                return false;
            }
            if (parsed!.Kind == MvfOutputKind.MvfValue)
            {
                projectsMvfValue = true;
            }
            parsedOutputs.Add(parsed);
        }

        var parsedGroupBys = new List<ParsedMvfExprItem>(groupByRows.Count);
        foreach (QueryRow g in groupByRows)
        {
            if (!TryParseMvfColumnOrValue(g.Expression!, mvfTable, joinByMvfCol, orderDir: null, out ParsedMvfExprItem? item))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef MVF JOIN GROUP BY '{g.Expression}' is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                return false;
            }
            parsedGroupBys.Add(item!);
        }

        var parsedOrders = new List<ParsedMvfExprItem>(orderRows.Count);
        foreach (QueryRow o in orderRows)
        {
            if (!TryParseMvfColumnOrValue(o.Expression!, mvfTable, joinByMvfCol, o.Name1, out ParsedMvfExprItem? item))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef MVF JOIN ORDER BY '{o.Expression}' is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                return false;
            }
            parsedOrders.Add(item!);
        }

        // Template A: single LEFT JOIN from leftmost MVF table (qBorrowLeft in be9be34e8c.a1; Q_MvfLeft in 3ecc609562.a1).
        if (parsedJoins.Count == 1
            && parsedJoins[0].JoinFlag == 2
            && sourceRows.Count == 2
            && whereRows.Count == 0
            && groupByRows.Count == 0
            && string.Equals(sourceRows[0].Name1, mvfTable, StringComparison.OrdinalIgnoreCase)
            && string.Equals(joinRows[0].Name1, mvfTable, StringComparison.OrdinalIgnoreCase))
        {
            ParsedMvfJoin j0 = parsedJoins[0];
            string helperName = $"{request.Name}_{NewUpperGuid()}";
            string flatAlias = $"{j0.MvfColumn}_{NewUpperGuid()}";

            List<QueryRow> parentRows = [.. request.Rows, new QueryRow(default, 0, QueryAttributes.MvfHelperLink, null, 1, null, helperName, null, QueryOrderBytes(1))];
            List<QueryRow> helperRows =
            [
                new QueryRow(default, 0, QueryAttributes.Start, null, 0, null, null, null, QueryOrderBytes(1)),
                new QueryRow(default, 0, QueryAttributes.End, null, null, null, null, null, QueryOrderBytes(1)),
                new QueryRow(default, 0, QueryAttributes.Options, null, 8, null, null, null, QueryOrderBytes(1)),
            ];
            for (int i = 0; i < parsedOrders.Count; i++)
            {
                string orderExpr = parsedOrders[i].IsMvfValue
                    ? $"[{flatAlias}].[Value]"
                    : $"[{parsedOrders[i].Table}].[{parsedOrders[i].Column}]";
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.OrderBy, orderExpr, null, null, parsedOrders[i].OrderDir, null, QueryOrderBytes(i + 1)));
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, j0.MvfTable, null, QueryOrderBytes(1)));
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, j0.Info.FlatTableName, flatAlias, QueryOrderBytes(2)));
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Join, $"[{j0.MvfTable}].[{j0.MvfColumn}]=[{flatAlias}].[{j0.FkColumnName}]", 2, null, j0.MvfTable, flatAlias, QueryOrderBytes(1)));
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, j0.OtherTable, null, QueryOrderBytes(3)));
            string secondJoinExpr = j0.MvfOnLeft
                ? $"[{flatAlias}].[Value]=[{j0.OtherTable}].[{j0.OtherColumn}]"
                : $"[{j0.OtherTable}].[{j0.OtherColumn}]=[{flatAlias}].[Value]";
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Join, secondJoinExpr, 2, null, flatAlias, j0.OtherTable, QueryOrderBytes(2)));

            int captionOrd = 0;
            for (int i = 0; i < parsedOutputs.Count; i++)
            {
                ParsedMvfOutput outItem = parsedOutputs[i];
                int ord = i + 1;
                if (outItem.Kind == MvfOutputKind.MvfValue)
                {
                    captionOrd++;
                    helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{flatAlias}].[Value]", 0, captionOrd, outItem.Alias, null, QueryOrderBytes(ord)));
                    helperRows.Add(new QueryRow(default, 0, QueryAttributes.OutputCaption, $"[{outItem.Alias}]", null, captionOrd, null, null, QueryOrderBytes(captionOrd)));
                }
                else
                {
                    helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{outItem.Table}].[{outItem.Column}]", 0, null, null, null, QueryOrderBytes(ord)));
                }
            }
            if (projectsMvfValue)
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{flatAlias}].[{j0.FkColumnName}]", 0, null, null, null, QueryOrderBytes(parsedOutputs.Count + 1)));
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.MvfParentLink, null, 1, null, request.Name, null, QueryOrderBytes(1)));

            plan = new MvfHelperQueryPlan(helperName, parentRows, helperRows);
            return true;
        }

        // Template B: 1+ INNER JOINs to right-side MVF table (qBorrowOne, qBorrowTwo in be9be34e8c.a1 — no WHERE/GROUP BY/.Value projection)
        // OR single INNER JOIN from left-side MVF table (Q_MvfInner: ungrouped without WHERE; Q_MvfWhereGrpOrd: grouped by MVF .Value with optional WHERE in 3ecc609562.a1).
        bool mvfRightInner = parsedJoins.All(static j => j.JoinFlag == 1)
            && sourceRows.Count == parsedJoins.Count + 1
            && joinRows.All(j => string.Equals(j.Name2, mvfTable, StringComparison.OrdinalIgnoreCase))
            && string.Equals(sourceRows[^1].Name1, mvfTable, StringComparison.OrdinalIgnoreCase)
            && parsedJoins.Select(static j => j.MvfColumn).Distinct(StringComparer.OrdinalIgnoreCase).Count() == parsedJoins.Count
            && parsedJoins.Select(static j => j.OtherTable).Distinct(StringComparer.OrdinalIgnoreCase).Count() == parsedJoins.Count
            && sourceRows.Take(sourceRows.Count - 1).All(s => parsedJoins.Any(j => string.Equals(j.OtherTable, s.Name1, StringComparison.OrdinalIgnoreCase)))
            && whereRows.Count == 0
            && groupByRows.Count == 0
            && !projectsMvfValue;
        bool mvfLeftInner = parsedJoins.Count == 1
            && parsedJoins[0].JoinFlag == 1
            && sourceRows.Count == 2
            && string.Equals(sourceRows[0].Name1, mvfTable, StringComparison.OrdinalIgnoreCase)
            && string.Equals(joinRows[0].Name1, mvfTable, StringComparison.OrdinalIgnoreCase)
            && string.Equals(sourceRows[1].Name1, parsedJoins[0].OtherTable, StringComparison.OrdinalIgnoreCase)
            && (isGrouped
                ? parsedGroupBys.Count == 1 && parsedGroupBys[0].IsMvfValue
                : whereRows.Count == 0);

        if (mvfRightInner || mvfLeftInner)
        {
            string helperName = $"{request.Name}_{NewUpperGuid()}";
            string subAlias = $"QESubquery_{NewUpperGuid()}";
            string[] flatAliases = new string[parsedJoins.Count];
            for (int i = 0; i < parsedJoins.Count; i++)
            {
                flatAliases[i] = $"{parsedJoins[i].MvfColumn}_{NewUpperGuid()}";
            }

            string? rewrittenWhere = null;
            if (whereRows.Count == 1)
            {
                if (whereRows[0].Expression is null
                    || !TryRewriteMvfWhereExpression(
                        whereRows[0].Expression!,
                        mvfTable,
                        parsedJoins[0].MvfColumn,
                        flatAliases[0],
                        subAlias,
                        out rewrittenWhere))
                {
                    refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef MVF JOIN WHERE '{whereRows[0].Expression}' is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                    return false;
                }
            }

            // Build the derived QESubquery SELECT list:
            // - For multi-MVF joins (qBorrowTwo in be9be34e8c.a1): alphabetical by [TableOrAlias].[Col].
            // - For single-MVF joins (qBorrowOne in be9be34e8c.a1; Q_MvfInner & Q_MvfWhereGrpOrd in 3ecc609562.a1):
            //   [flatAlias].[Value] first, then referenced [mvfTable].[col] in encounter order, then trailing [flatAlias].[fkCol] when ungrouped and .Value is projected.
            List<string> orderedSubCols;
            if (parsedJoins.Count > 1)
            {
                var subSelectCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < parsedJoins.Count; i++)
                {
                    subSelectCols.Add($"[{flatAliases[i]}].[Value]");
                }
                foreach (ParsedMvfOutput o in parsedOutputs)
                {
                    if (o.Table is not null && o.Column is not null && string.Equals(o.Table, mvfTable, StringComparison.OrdinalIgnoreCase))
                    {
                        subSelectCols.Add($"[{mvfTable}].[{o.Column}]");
                    }
                }
                foreach (ParsedMvfExprItem o in parsedOrders)
                {
                    if (!o.IsMvfValue && string.Equals(o.Table, mvfTable, StringComparison.OrdinalIgnoreCase))
                    {
                        subSelectCols.Add($"[{mvfTable}].[{o.Column}]");
                    }
                }
                orderedSubCols = [.. subSelectCols.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)];
            }
            else
            {
                orderedSubCols = [];
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddSubCol(string expr)
                {
                    if (seen.Add(expr))
                    {
                        orderedSubCols.Add(expr);
                    }
                }
                AddSubCol($"[{flatAliases[0]}].[Value]");
                foreach (ParsedMvfOutput o in parsedOutputs)
                {
                    if (o.Table is not null && o.Column is not null && string.Equals(o.Table, mvfTable, StringComparison.OrdinalIgnoreCase))
                    {
                        AddSubCol($"[{mvfTable}].[{o.Column}]");
                    }
                }
                foreach (ParsedMvfExprItem g in parsedGroupBys)
                {
                    if (!g.IsMvfValue && string.Equals(g.Table, mvfTable, StringComparison.OrdinalIgnoreCase))
                    {
                        AddSubCol($"[{mvfTable}].[{g.Column}]");
                    }
                }
                foreach (ParsedMvfExprItem o in parsedOrders)
                {
                    if (!o.IsMvfValue && string.Equals(o.Table, mvfTable, StringComparison.OrdinalIgnoreCase))
                    {
                        AddSubCol($"[{mvfTable}].[{o.Column}]");
                    }
                }
                if (!isGrouped && projectsMvfValue)
                {
                    AddSubCol($"[{flatAliases[0]}].[{parsedJoins[0].FkColumnName}]");
                }
            }

            string fromSql = mvfTable;
            for (int i = 0; i < parsedJoins.Count; i++)
            {
                ParsedMvfJoin j = parsedJoins[i];
                if (i > 0)
                {
                    fromSql = $"({fromSql})";
                }
                fromSql = $"{fromSql} LEFT JOIN {j.Info.FlatTableName} AS {flatAliases[i]} ON [{mvfTable}].[{j.MvfColumn}]=[{flatAliases[i]}].[{j.FkColumnName}]";
            }
            string subSql = $"SELECT {string.Join(", ", orderedSubCols)}\r\nFROM {fromSql}";

            List<QueryRow> parentRows = [.. request.Rows, new QueryRow(default, 0, QueryAttributes.MvfHelperLink, null, 1, null, helperName, null, QueryOrderBytes(1))];
            List<QueryRow> helperRows =
            [
                new QueryRow(default, 0, QueryAttributes.Start, null, 0, null, null, null, QueryOrderBytes(1)),
                new QueryRow(default, 0, QueryAttributes.End, null, null, null, null, null, QueryOrderBytes(1)),
                new QueryRow(default, 0, QueryAttributes.Options, null, 8, null, null, null, QueryOrderBytes(1)),
            ];

            string RewriteItemExpr(ParsedMvfExprItem item)
            {
                if (item.IsMvfValue)
                {
                    int ji = joinByMvfCol[item.Column];
                    return $"[{subAlias}].[{flatAliases[ji]}].[Value]";
                }
                return string.Equals(item.Table, mvfTable, StringComparison.OrdinalIgnoreCase)
                    ? $"[{subAlias}].[{mvfTable}].[{item.Column}]"
                    : $"[{item.Table}].[{item.Column}]";
            }

            for (int i = 0; i < parsedGroupBys.Count; i++)
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.GroupBy, RewriteItemExpr(parsedGroupBys[i]), 0, null, null, null, QueryOrderBytes(i + 1)));
            }
            for (int i = 0; i < parsedOrders.Count; i++)
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.OrderBy, RewriteItemExpr(parsedOrders[i]), null, null, parsedOrders[i].OrderDir, null, QueryOrderBytes(i + 1)));
            }

            int srcOrder = 1;
            foreach (QueryRow s in sourceRows)
            {
                if (!string.Equals(s.Name1, mvfTable, StringComparison.OrdinalIgnoreCase))
                {
                    helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, s.Name1, null, QueryOrderBytes(srcOrder++)));
                }
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, subSql, null, null, null, subAlias, QueryOrderBytes(srcOrder)));

            for (int i = 0; i < parsedJoins.Count; i++)
            {
                ParsedMvfJoin j = parsedJoins[i];
                string joinExpr = j.MvfOnLeft
                    ? $"[{subAlias}].[{flatAliases[i]}].[Value]=[{j.OtherTable}].[{j.OtherColumn}]"
                    : $"[{j.OtherTable}].[{j.OtherColumn}]=[{subAlias}].[{flatAliases[i]}].[Value]";
                string joinName1 = string.Equals(joinRows[i].Name1, mvfTable, StringComparison.OrdinalIgnoreCase) ? subAlias : j.OtherTable;
                string joinName2 = string.Equals(joinRows[i].Name2, mvfTable, StringComparison.OrdinalIgnoreCase) ? subAlias : j.OtherTable;
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Join, joinExpr, 1, null, joinName1, joinName2, QueryOrderBytes(i + 1)));
            }

            int captionOrd = 0;
            for (int i = 0; i < parsedOutputs.Count; i++)
            {
                ParsedMvfOutput outItem = parsedOutputs[i];
                int ord = i + 1;
                switch (outItem.Kind)
                {
                    case MvfOutputKind.PlainColumn:
                        {
                            captionOrd++;
                            string expr = string.Equals(outItem.Table, mvfTable, StringComparison.OrdinalIgnoreCase)
                                ? $"[{subAlias}].[{mvfTable}].[{outItem.Column}]"
                                : $"[{outItem.Table}].[{outItem.Column}]";
                            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, expr, 0, captionOrd, null, null, QueryOrderBytes(ord)));
                            helperRows.Add(new QueryRow(default, 0, QueryAttributes.OutputCaption, outItem.Raw, null, captionOrd, null, null, QueryOrderBytes(captionOrd)));
                            break;
                        }
                    case MvfOutputKind.MvfValue:
                        {
                            captionOrd++;
                            int ji = joinByMvfCol[outItem.MvfColumn!];
                            string expr = $"[{subAlias}].[{flatAliases[ji]}].[Value]";
                            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, expr, 0, captionOrd, outItem.Alias, null, QueryOrderBytes(ord)));
                            helperRows.Add(new QueryRow(default, 0, QueryAttributes.OutputCaption, $"[{outItem.Alias}]", null, captionOrd, null, null, QueryOrderBytes(captionOrd)));
                            break;
                        }
                    case MvfOutputKind.Aggregate:
                    {
                        string aggExpr = outItem.AggregateStar
                            ? $"{outItem.AggregateFunc}(*)"
                            : string.Equals(outItem.Table, mvfTable, StringComparison.OrdinalIgnoreCase)
                                ? $"{outItem.AggregateFunc}([{subAlias}].[{mvfTable}].[{outItem.Column}])"
                                : $"{outItem.AggregateFunc}([{outItem.Table}].[{outItem.Column}])";
                        helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, aggExpr, 0, null, outItem.Alias, null, QueryOrderBytes(ord)));
                        break;
                    }
                }
            }
            if (!isGrouped && projectsMvfValue)
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{subAlias}].[{flatAliases[0]}].[{parsedJoins[0].FkColumnName}]", 0, null, null, null, QueryOrderBytes(parsedOutputs.Count + 1)));
            }
            if (rewrittenWhere is not null)
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Where, rewrittenWhere, null, null, null, null, QueryOrderBytes(1)));
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.MvfParentLink, null, 1, null, request.Name, null, QueryOrderBytes(1)));

            plan = new MvfHelperQueryPlan(helperName, parentRows, helperRows);
            return true;
        }

        refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef with this MVF JOIN shape is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb or evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
        return false;
    }

    private bool TryBuildSingleTableMvfHelperQuery(
        CreateQueryDefRequest request,
        List<QueryRow> sourceRows,
        List<QueryRow> outputRows,
        List<QueryRow> whereRows,
        List<QueryRow> groupByRows,
        List<QueryRow> orderRows,
        bool hasOtherClauses,
        Dictionary<string, IReadOnlyList<ComplexColumnInfo>> complexByScope,
        Dictionary<string, CatalogEntry> tableEntryByScope,
        out MvfHelperQueryPlan? plan,
        out SchemaRefusal? refusal)
    {
        plan = null;
        refusal = null;
        if (!AnyRowMentionsComplex(outputRows, whereRows, groupByRows, orderRows, complexByScope))
        {
            return false;
        }

        if (request.IsAdoDdl || request.Family != QueryFamily.Select)
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: ADO CREATE VIEW/PROCEDURE or non-SELECT query referencing an MVF .Value column is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
            return false;
        }

        if (hasOtherClauses
            || groupByRows.Count > 0
            || whereRows.Count > 1
            || sourceRows.Count != 1
            || sourceRows[0].Name1 is null
            || sourceRows[0].Name2 is not null
            || sourceRows[0].Expression is not null
            || outputRows.Count == 0
            || outputRows.Any(static o => o.Name2 is not null || (o.Flag ?? 0) != 0 || o.Expression is null)
            || orderRows.Any(static o => o.Expression is null || (o.Name1 is not null && !string.Equals(o.Name1, "d", StringComparison.OrdinalIgnoreCase))))
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: single-table MVF .Value CreateQueryDef shape is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
            return false;
        }

        string mvfTable = tableEntryByScope.TryGetValue(sourceRows[0].Name1!, out CatalogEntry? tblEntry)
            ? tblEntry.Name
            : sourceRows[0].Name1!;
        if (!complexByScope.TryGetValue(mvfTable, out IReadOnlyList<ComplexColumnInfo>? tableComplexCols) || tableComplexCols.Count == 0)
        {
            return false;
        }

        // Identify the single 3-part MVF .Value column referenced across outputs/where/order.
        ComplexColumnInfo? targetInfo = null;
        foreach (QueryRow r in outputRows.Concat(whereRows).Concat(orderRows))
        {
            if (r.Expression is null)
            {
                continue;
            }
            foreach (ComplexColumnInfo col in tableComplexCols)
            {
                if (ContainsDottedIdentifier(r.Expression, [mvfTable, col.ColumnName, "Value"], allowTrailingMember: false))
                {
                    if (col.DaoComplexType is not (>= 102 and <= 109))
                    {
                        refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: single-table CreateQueryDef referencing non-MVF complex column '{mvfTable}.{col.ColumnName}' is not recorded");
                        return false;
                    }
                    if (targetInfo is not null && !string.Equals(targetInfo.ColumnName, col.ColumnName, StringComparison.OrdinalIgnoreCase))
                    {
                        refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: single-table CreateQueryDef referencing multiple MVF columns is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                        return false;
                    }
                    targetInfo = col;
                }
            }
        }

        if (targetInfo is null)
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: single-table CreateQueryDef referencing a complex column without 3-part Table.Col.Value form is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
            return false;
        }

        TableDefinition? flatDef = ComplexColumnsCatalog.OpenFlatTable(_cache, _d, targetInfo.FlatTableId, out string? flatFail, _overlay);
        ColumnDescriptor? fkCol = flatDef?.Columns.FirstOrDefault(static c => (c.ExtendedFlags & 0x08) != 0);
        if (flatDef is null || fkCol is null || string.IsNullOrEmpty(targetInfo.FlatTableName))
        {
            refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: cannot open MVF flat table for '{mvfTable}.{targetInfo.ColumnName}': {flatFail ?? "missing FK column"}");
            return false;
        }

        var colMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [targetInfo.ColumnName] = 0 };
        var parsedOutputs = new List<ParsedMvfOutput>(outputRows.Count);
        bool projectsMvfValue = false;
        foreach (QueryRow o in outputRows)
        {
            if (!TryParseMvfOutput(o, mvfTable, colMap, allowAggregates: false, out ParsedMvfOutput? parsed))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: single-table MVF output '{o.Expression}' is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                return false;
            }
            if (parsed!.Kind == MvfOutputKind.MvfValue)
            {
                projectsMvfValue = true;
            }
            parsedOutputs.Add(parsed);
        }

        var parsedOrders = new List<ParsedMvfExprItem>(orderRows.Count);
        foreach (QueryRow o in orderRows)
        {
            if (!TryParseMvfColumnOrValue(o.Expression!, mvfTable, colMap, o.Name1, out ParsedMvfExprItem? item))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: single-table MVF ORDER BY '{o.Expression}' is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                return false;
            }
            parsedOrders.Add(item!);
        }

        string helperName = $"{request.Name}_{NewUpperGuid()}";
        string flatAlias = $"{targetInfo.ColumnName}_{NewUpperGuid()}";
        string? rewrittenWhere = null;
        if (whereRows.Count == 1)
        {
            if (whereRows[0].Expression is null
                || !TryRewriteMvfWhereExpression(
                    whereRows[0].Expression!,
                    mvfTable,
                    targetInfo.ColumnName,
                    flatAlias,
                    subAlias: null,
                    out rewrittenWhere))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: single-table MVF WHERE '{whereRows[0].Expression}' is not recorded in evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb");
                return false;
            }
        }

        List<QueryRow> parentRows = [.. request.Rows, new QueryRow(default, 0, QueryAttributes.MvfHelperLink, null, 1, null, helperName, null, QueryOrderBytes(1))];
        List<QueryRow> helperRows =
        [
            new QueryRow(default, 0, QueryAttributes.Start, null, 0, null, null, null, QueryOrderBytes(1)),
            new QueryRow(default, 0, QueryAttributes.End, null, null, null, null, null, QueryOrderBytes(1)),
            new QueryRow(default, 0, QueryAttributes.Options, null, 8, null, null, null, QueryOrderBytes(1)),
        ];
        for (int i = 0; i < parsedOrders.Count; i++)
        {
            string orderExpr = parsedOrders[i].IsMvfValue
                ? $"[{flatAlias}].[Value]"
                : $"[{parsedOrders[i].Table}].[{parsedOrders[i].Column}]";
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.OrderBy, orderExpr, null, null, parsedOrders[i].OrderDir, null, QueryOrderBytes(i + 1)));
        }
        helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, mvfTable, null, QueryOrderBytes(1)));
        helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, targetInfo.FlatTableName, flatAlias, QueryOrderBytes(2)));
        helperRows.Add(new QueryRow(default, 0, QueryAttributes.Join, $"[{mvfTable}].[{targetInfo.ColumnName}]=[{flatAlias}].[{fkCol.Name}]", 2, null, mvfTable, flatAlias, QueryOrderBytes(1)));

        int captionOrd = 0;
        for (int i = 0; i < parsedOutputs.Count; i++)
        {
            ParsedMvfOutput outItem = parsedOutputs[i];
            int ord = i + 1;
            if (outItem.Kind == MvfOutputKind.MvfValue)
            {
                captionOrd++;
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{flatAlias}].[Value]", 0, captionOrd, outItem.Alias, null, QueryOrderBytes(ord)));
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.OutputCaption, $"[{outItem.Alias}]", null, captionOrd, null, null, QueryOrderBytes(captionOrd)));
            }
            else
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{outItem.Table}].[{outItem.Column}]", 0, null, null, null, QueryOrderBytes(ord)));
            }
        }
        if (projectsMvfValue)
        {
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{flatAlias}].[{fkCol.Name}]", 0, null, null, null, QueryOrderBytes(parsedOutputs.Count + 1)));
        }
        if (rewrittenWhere is not null)
        {
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Where, rewrittenWhere, null, null, null, null, QueryOrderBytes(1)));
        }
        helperRows.Add(new QueryRow(default, 0, QueryAttributes.MvfParentLink, null, 1, null, request.Name, null, QueryOrderBytes(1)));

        plan = new MvfHelperQueryPlan(helperName, parentRows, helperRows);
        return true;
    }

    private static bool TryParseMvfOutput(
        QueryRow o,
        string mvfTable,
        Dictionary<string, int> joinByMvfCol,
        bool allowAggregates,
        out ParsedMvfOutput? parsed)
    {
        parsed = null;
        string raw = o.Expression!.Trim();
        if (TrySplitThreePart(raw, out string t3, out string c3, out string p3)
            && string.Equals(t3, mvfTable, StringComparison.OrdinalIgnoreCase)
            && joinByMvfCol.ContainsKey(c3)
            && string.Equals(p3, "Value", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(o.Name1))
            {
                return false;
            }
            parsed = new ParsedMvfOutput(MvfOutputKind.MvfValue, raw, o.Name1, t3, null, c3, null, false);
            return true;
        }
        if (o.Name1 is null && TrySplitTwoPart(raw, out string t2, out string c2))
        {
            parsed = new ParsedMvfOutput(MvfOutputKind.PlainColumn, raw, null, t2, c2, null, null, false);
            return true;
        }
        if (allowAggregates && o.Name1 is not null && TryParseSimpleAggregate(raw, mvfTable, out string func, out bool isStar, out string? aggTbl, out string? aggCol))
        {
            parsed = new ParsedMvfOutput(MvfOutputKind.Aggregate, raw, o.Name1, aggTbl, aggCol, null, func, isStar);
            return true;
        }
        return false;
    }

    private static bool TryParseMvfColumnOrValue(
        string expr,
        string mvfTable,
        Dictionary<string, int> joinByMvfCol,
        string? orderDir,
        out ParsedMvfExprItem? item)
    {
        item = null;
        string raw = expr.Trim();
        if (TrySplitThreePart(raw, out string t3, out string c3, out string p3)
            && string.Equals(t3, mvfTable, StringComparison.OrdinalIgnoreCase)
            && joinByMvfCol.ContainsKey(c3)
            && string.Equals(p3, "Value", StringComparison.OrdinalIgnoreCase))
        {
            item = new ParsedMvfExprItem(true, t3, c3, orderDir);
            return true;
        }
        if (TrySplitTwoPart(raw, out string t2, out string c2))
        {
            item = new ParsedMvfExprItem(false, t2, c2, orderDir);
            return true;
        }
        return false;
    }

    private static bool TryParseSimpleAggregate(string expr, string mvfTable, out string func, out bool isStar, out string? table, out string? column)
    {
        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 Q_MvfWhereGrpOrd):
        // only COUNT(*) and SUM(otherTable.Col) are recorded in MVF grouped helper queries.
        func = "";
        isStar = false;
        table = null;
        column = null;
        int open = expr.IndexOf('(');
        if (open <= 0 || !expr.EndsWith(')'))
        {
            return false;
        }
        string fn = expr[..open].Trim();
        string arg = expr[(open + 1)..^1].Trim();
        if (arg == "*")
        {
            if (!fn.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            func = fn;
            isStar = true;
            return true;
        }
        if (fn.Equals("SUM", StringComparison.OrdinalIgnoreCase)
            && TrySplitTwoPart(arg, out string t, out string c)
            && !string.Equals(t, mvfTable, StringComparison.OrdinalIgnoreCase))
        {
            func = fn;
            table = t;
            column = c;
            return true;
        }
        return false;
    }

    private static bool TryRewriteMvfWhereExpression(
        string expr,
        string mvfTable,
        string mvfColumn,
        string flatAlias,
        string? subAlias,
        out string rewritten)
    {
        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 Q_MvfWhereGrpOrd, Q_MvfNull):
        // admits only predicates on mvfTable.mvfColumn.Value using '=', '<>', 'IS NULL', 'OR', and single-quoted string literals.
        rewritten = "";
        var sb = new StringBuilder(expr.Length + 32);
        int i = 0;
        int n = expr.Length;

        while (i < n)
        {
            if (char.IsWhiteSpace(expr[i]))
            {
                i++;
                continue;
            }

            // String literal '...'
            if (expr[i] == '\'')
            {
                int start = i++;
                while (i < n)
                {
                    if (expr[i] == '\'')
                    {
                        if (i + 1 < n && expr[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                if (i > n || expr[i - 1] != '\'')
                {
                    return false;
                }
                sb.Append(expr, start, i - start);
                continue;
            }

            // Recorded comparison operators only: '=' and '<>' (ACE helper WHERE omits surrounding spaces).
            if (expr[i] == '=')
            {
                sb.Append('=');
                i++;
                continue;
            }
            if (expr[i] == '<' && i + 1 < n && expr[i + 1] == '>')
            {
                sb.Append("<>");
                i += 2;
                continue;
            }

            // 3-part mvfTable.mvfColumn.Value or recorded keywords (IS, NULL, OR).
            if (expr[i] == '[' || char.IsLetter(expr[i]) || expr[i] == '_')
            {
                int start = i;
                while (i < n)
                {
                    if (expr[i] == '[')
                    {
                        int close = expr.IndexOf(']', i + 1);
                        if (close < 0)
                        {
                            return false;
                        }
                        i = close + 1;
                    }
                    else if (char.IsLetterOrDigit(expr[i]) || expr[i] == '_' || expr[i] == '.')
                    {
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }
                string token = expr[start..i];
                if (!token.Contains('.'))
                {
                    if (token.Equals("IS", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append(" Is ");
                        continue;
                    }
                    if (token.Equals("NULL", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append("Null");
                        continue;
                    }
                    if (token.Equals("OR", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append(" Or ");
                        continue;
                    }
                    return false;
                }

                if (TrySplitThreePart(token, out string t3, out string c3, out string p3)
                    && string.Equals(t3, mvfTable, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c3, mvfColumn, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p3, "Value", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(subAlias is not null
                        ? $"[{subAlias}].[{flatAlias}].[Value]"
                        : $"[{flatAlias}].[Value]");
                    continue;
                }
                return false;
            }

            return false;
        }

        rewritten = sb.ToString().Trim();
        return rewritten.Length > 0;
    }

    private static bool AnyRowMentionsComplex(
        List<QueryRow> outputRows,
        List<QueryRow> whereRows,
        List<QueryRow> groupByRows,
        List<QueryRow> orderRows,
        Dictionary<string, IReadOnlyList<ComplexColumnInfo>> complexByScope)
    {
        foreach (QueryRow r in outputRows.Concat(whereRows).Concat(groupByRows).Concat(orderRows))
        {
            if (r.Expression is not null && MentionsComplexColumn(r.Expression, complexByScope))
            {
                return true;
            }
        }
        return false;
    }

    private bool HasComplexJoinInRows(IReadOnlyList<QueryRow> rows)
    {
        if (!_catalog.LocalTables(_d).Any(static e => string.Equals(e.Name, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        var complexByScope = new Dictionary<string, IReadOnlyList<ComplexColumnInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (QueryRow r in rows)
        {
            if (r.Attribute == QueryAttributes.Source && r.Name1 is not null && r.Expression is null)
            {
                string scope = r.Name2 ?? r.Name1;
                CatalogEntry? tableEntry = _catalog.LocalTables(_d)
                    .FirstOrDefault(e => string.Equals(e.Name, r.Name1, StringComparison.OrdinalIgnoreCase));
                if (tableEntry is not null)
                {
                    IReadOnlyList<ComplexColumnInfo>? cols = ComplexColumnsCatalog.ReadForTable(
                        _cache, _d, _catalog, _pageCount, tableEntry.Id, out _, _overlay);
                    if (cols is { Count: > 0 })
                    {
                        complexByScope[scope] = cols;
                    }
                }
            }
        }
        if (complexByScope.Count == 0)
        {
            return false;
        }
        foreach (QueryRow r in rows)
        {
            if (r.Attribute is QueryAttributes.Join or QueryAttributes.Output or QueryAttributes.Where or QueryAttributes.GroupBy or QueryAttributes.OrderBy
                && r.Expression is not null
                && MentionsComplexColumn(r.Expression, complexByScope))
            {
                return true;
            }
        }
        return false;
    }

    private static string NewUpperGuid() => Guid.NewGuid().ToString("N").ToUpperInvariant();

    private static byte[] QueryOrderBytes(int ordinal)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, ordinal);
        return bytes;
    }

    private static bool TryParseSimpleEquality(string expr, out string lhs, out string rhs)
    {
        lhs = "";
        rhs = "";
        int eq = -1;
        bool inBracket = false;
        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '[' && !inBracket)
            {
                inBracket = true;
            }
            else if (c == ']' && inBracket)
            {
                inBracket = false;
            }
            else if (!inBracket && c == '=')
            {
                if (eq >= 0)
                {
                    return false;
                }
                eq = i;
            }
            else if (!inBracket && c is '<' or '>' or '(' or ')')
            {
                return false;
            }
        }
        if (eq <= 0 || eq >= expr.Length - 1)
        {
            return false;
        }
        lhs = expr[..eq].Trim();
        rhs = expr[(eq + 1)..].Trim();
        return lhs.Length > 0 && rhs.Length > 0;
    }

    private static bool TrySplitTwoPart(string expr, out string part1, out string part2)
    {
        part1 = "";
        part2 = "";
        List<string> parts = SplitIdentifierParts(expr);
        if (parts.Count != 2)
        {
            return false;
        }
        part1 = parts[0];
        part2 = parts[1];
        return true;
    }

    private static bool TrySplitThreePart(string expr, out string part1, out string part2, out string part3)
    {
        part1 = "";
        part2 = "";
        part3 = "";
        List<string> parts = SplitIdentifierParts(expr);
        if (parts.Count != 3)
        {
            return false;
        }
        part1 = parts[0];
        part2 = parts[1];
        part3 = parts[2];
        return true;
    }

    private static List<string> SplitIdentifierParts(string expr)
    {
        var result = new List<string>(3);
        string s = expr.Trim();
        if (s.Length == 0)
        {
            return result;
        }
        int start = 0;
        bool inBracket = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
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
                string part = Unbracket(s[start..i].Trim());
                if (part.Length == 0)
                {
                    return [];
                }
                result.Add(part);
                start = i + 1;
            }
            else if (!inBracket && char.IsWhiteSpace(c))
            {
                return [];
            }
        }
        if (inBracket)
        {
            return [];
        }
        string last = Unbracket(s[start..].Trim());
        if (last.Length == 0)
        {
            return [];
        }
        result.Add(last);
        return result;
    }

    private static string Unbracket(string s) =>
        s.Length >= 2 && s[0] == '[' && s[^1] == ']' ? s[1..^1] : s;

    private static ComplexColumnInfo? FindComplexColumn(
        Dictionary<string, IReadOnlyList<ComplexColumnInfo>> complexByScope,
        string tableName,
        string columnName)
    {
        if (!complexByScope.TryGetValue(tableName, out IReadOnlyList<ComplexColumnInfo>? cols))
        {
            return null;
        }
        return cols.FirstOrDefault(c => string.Equals(c.ColumnName, columnName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MentionsComplexColumn(string expr, Dictionary<string, IReadOnlyList<ComplexColumnInfo>> complexByScope)
    {
        foreach ((string scope, IReadOnlyList<ComplexColumnInfo> cols) in complexByScope)
        {
            foreach (ComplexColumnInfo col in cols)
            {
                if (ContainsDottedIdentifier(expr, [scope, col.ColumnName], allowTrailingMember: true)
                    || ContainsDottedIdentifier(expr, [col.ColumnName, "Value"], allowTrailingMember: false))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Boundary-aware scanner for dotted identifier chains (skipping single-quoted string literals) so a plain
    /// prefix-sharing column such as <c>T1.TagName</c> never matches complex column <c>T1.Tag</c>.
    /// </summary>
    private static bool ContainsDottedIdentifier(string expr, ReadOnlySpan<string> targetParts, bool allowTrailingMember)
    {
        int i = 0;
        int n = expr.Length;
        while (i < n)
        {
            if (expr[i] == '\'')
            {
                i++;
                while (i < n)
                {
                    if (expr[i] == '\'')
                    {
                        if (i + 1 < n && expr[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (expr[i] == '[' || char.IsLetter(expr[i]) || expr[i] == '_')
            {
                int start = i;
                while (i < n)
                {
                    if (expr[i] == '[')
                    {
                        int close = expr.IndexOf(']', i + 1);
                        if (close < 0)
                        {
                            i = n;
                            break;
                        }
                        i = close + 1;
                    }
                    else if (char.IsLetterOrDigit(expr[i]) || expr[i] == '_' || expr[i] == '.')
                    {
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }
                List<string> parts = SplitIdentifierParts(expr[start..i]);
                bool lengthMatches = allowTrailingMember
                    ? parts.Count >= targetParts.Length
                    : parts.Count == targetParts.Length;
                if (lengthMatches)
                {
                    bool matched = true;
                    for (int k = 0; k < targetParts.Length; k++)
                    {
                        if (!string.Equals(parts[k], targetParts[k], StringComparison.OrdinalIgnoreCase))
                        {
                            matched = false;
                            break;
                        }
                    }
                    if (matched)
                    {
                        return true;
                    }
                }
                continue;
            }
            i++;
        }
        return false;
    }
}
