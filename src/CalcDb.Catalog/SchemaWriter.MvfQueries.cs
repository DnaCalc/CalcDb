using System.Buffers.Binary;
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

    /// <summary>
    /// Detects whether a saved <c>SELECT</c> <see cref="CreateQueryDefRequest"/> joins on an ACCDB MVF column's
    /// <c>.Value</c> and, when it matches one of the shapes recorded in
    /// <c>evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb</c> (<c>be9be34e8c.a1</c>),
    /// produces the parent <c>Attribute=0x0C</c> link row and companion hidden helper query
    /// (<c>Type = 5</c>, <c>Flags = 0x80020100</c>). Returns <see langword="false"/> with <paramref name="refusal"/>
    /// null for ordinary non-MVF queries, or sets <paramref name="refusal"/> for unrecorded MVF join shapes.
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
                case QueryAttributes.OrderBy:
                    orderRows.Add(r);
                    break;
                default:
                    hasOtherClauses = true;
                    break;
            }
        }

        if (joinRows.Count == 0)
        {
            return false;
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
            return false;
        }

        if (request.IsAdoDdl || request.Family != QueryFamily.Select)
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: ADO CREATE VIEW/PROCEDURE or non-SELECT query joining on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            return false;
        }

        if (hasOtherClauses
            || parsedJoins.Count != joinRows.Count
            || sourceRows.Any(static s => s.Name1 is null || s.Name2 is not null || s.Expression is not null)
            || outputRows.Count == 0
            || outputRows.Any(static o => o.Name1 is not null || o.Name2 is not null || (o.Flag ?? 0) != 0 || o.Expression is null)
            || orderRows.Any(static o => o.Name1 is not null || o.Expression is null))
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef combining MVF .Value JOIN with WHERE/GROUP BY/HAVING/PARAMETERS/Options/aliases/DESC is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            return false;
        }

        var parsedOutputs = new List<(string Table, string Column, string Raw)>(outputRows.Count);
        foreach (QueryRow o in outputRows)
        {
            if (!TrySplitTwoPart(o.Expression!, out string ot, out string oc))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef MVF JOIN output '{o.Expression}' is not a Table.Column expression (not recorded)");
                return false;
            }
            parsedOutputs.Add((ot, oc, o.Expression!));
        }

        var parsedOrders = new List<(string Table, string Column)>(orderRows.Count);
        foreach (QueryRow o in orderRows)
        {
            if (!TrySplitTwoPart(o.Expression!, out string ot, out string oc))
            {
                refusal = new SchemaRefusal(null, $"NotModelled.QueryDefMvfJoin: CreateQueryDef MVF JOIN ORDER BY '{o.Expression}' is not a Table.Column expression (not recorded)");
                return false;
            }
            parsedOrders.Add((ot, oc));
        }

        string mvfTable = parsedJoins[0].MvfTable;
        if (parsedJoins.Any(j => !string.Equals(j.MvfTable, mvfTable, StringComparison.OrdinalIgnoreCase)))
        {
            refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef joining MVF columns across multiple MVF tables is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            return false;
        }

        // Template A: single LEFT JOIN from leftmost MVF table (qBorrowLeft in be9be34e8c.a1).
        if (parsedJoins.Count == 1
            && parsedJoins[0].JoinFlag == 2
            && sourceRows.Count == 2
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
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.OrderBy, $"[{parsedOrders[i].Table}].[{parsedOrders[i].Column}]", null, null, null, null, QueryOrderBytes(i + 1)));
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, j0.MvfTable, null, QueryOrderBytes(1)));
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, j0.Info.FlatTableName, flatAlias, QueryOrderBytes(2)));
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Join, $"[{j0.MvfTable}].[{j0.MvfColumn}]=[{flatAlias}].[{j0.FkColumnName}]", 2, null, j0.MvfTable, flatAlias, QueryOrderBytes(1)));
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, j0.OtherTable, null, QueryOrderBytes(3)));
            string secondJoinExpr = j0.MvfOnLeft
                ? $"[{flatAlias}].[Value]=[{j0.OtherTable}].[{j0.OtherColumn}]"
                : $"[{j0.OtherTable}].[{j0.OtherColumn}]=[{flatAlias}].[Value]";
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Join, secondJoinExpr, 2, null, flatAlias, j0.OtherTable, QueryOrderBytes(2)));
            for (int i = 0; i < parsedOutputs.Count; i++)
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, $"[{parsedOutputs[i].Table}].[{parsedOutputs[i].Column}]", 0, null, null, null, QueryOrderBytes(i + 1)));
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.MvfParentLink, null, 1, null, request.Name, null, QueryOrderBytes(1)));

            plan = new MvfHelperQueryPlan(helperName, parentRows, helperRows);
            return true;
        }

        // Template B: 1+ INNER JOINs to right-side MVF table (qBorrowOne, qBorrowTwo in be9be34e8c.a1).
        if (parsedJoins.All(static j => j.JoinFlag == 1)
            && sourceRows.Count == parsedJoins.Count + 1
            && joinRows.All(j => string.Equals(j.Name2, mvfTable, StringComparison.OrdinalIgnoreCase))
            && string.Equals(sourceRows[^1].Name1, mvfTable, StringComparison.OrdinalIgnoreCase)
            && parsedJoins.Select(static j => j.MvfColumn).Distinct(StringComparer.OrdinalIgnoreCase).Count() == parsedJoins.Count
            && parsedJoins.Select(static j => j.OtherTable).Distinct(StringComparer.OrdinalIgnoreCase).Count() == parsedJoins.Count
            && sourceRows.Take(sourceRows.Count - 1).All(s => parsedJoins.Any(j => string.Equals(j.OtherTable, s.Name1, StringComparison.OrdinalIgnoreCase))))
        {
            string helperName = $"{request.Name}_{NewUpperGuid()}";
            string subAlias = $"QESubquery_{NewUpperGuid()}";
            string[] flatAliases = new string[parsedJoins.Count];
            for (int i = 0; i < parsedJoins.Count; i++)
            {
                flatAliases[i] = $"{parsedJoins[i].MvfColumn}_{NewUpperGuid()}";
            }

            // Build the derived QESubquery SELECT list (alphabetical by [TableOrAlias].[Col], matching qBorrowOne & qBorrowTwo in be9be34e8c.a1).
            var subSelectCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < parsedJoins.Count; i++)
            {
                subSelectCols.Add($"[{flatAliases[i]}].[Value]");
            }
            foreach ((string tbl, string col, _) in parsedOutputs)
            {
                if (string.Equals(tbl, mvfTable, StringComparison.OrdinalIgnoreCase))
                {
                    subSelectCols.Add($"[{mvfTable}].[{col}]");
                }
            }
            foreach ((string tbl, string col) in parsedOrders)
            {
                if (string.Equals(tbl, mvfTable, StringComparison.OrdinalIgnoreCase))
                {
                    subSelectCols.Add($"[{mvfTable}].[{col}]");
                }
            }
            List<string> orderedSubCols = [.. subSelectCols.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)];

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
            for (int i = 0; i < parsedOrders.Count; i++)
            {
                string expr = string.Equals(parsedOrders[i].Table, mvfTable, StringComparison.OrdinalIgnoreCase)
                    ? $"[{subAlias}].[{mvfTable}].[{parsedOrders[i].Column}]"
                    : $"[{parsedOrders[i].Table}].[{parsedOrders[i].Column}]";
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.OrderBy, expr, null, null, null, null, QueryOrderBytes(i + 1)));
            }
            int srcOrder = 1;
            for (int i = 0; i < sourceRows.Count - 1; i++)
            {
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, null, null, null, sourceRows[i].Name1, null, QueryOrderBytes(srcOrder++)));
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.Source, subSql, null, null, null, subAlias, QueryOrderBytes(srcOrder)));

            for (int i = 0; i < parsedJoins.Count; i++)
            {
                ParsedMvfJoin j = parsedJoins[i];
                string joinExpr = j.MvfOnLeft
                    ? $"[{subAlias}].[{flatAliases[i]}].[Value]=[{j.OtherTable}].[{j.OtherColumn}]"
                    : $"[{j.OtherTable}].[{j.OtherColumn}]=[{subAlias}].[{flatAliases[i]}].[Value]";
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Join, joinExpr, 1, null, j.OtherTable, subAlias, QueryOrderBytes(i + 1)));
            }
            for (int i = 0; i < parsedOutputs.Count; i++)
            {
                int ord = i + 1;
                string expr = string.Equals(parsedOutputs[i].Table, mvfTable, StringComparison.OrdinalIgnoreCase)
                    ? $"[{subAlias}].[{mvfTable}].[{parsedOutputs[i].Column}]"
                    : $"[{parsedOutputs[i].Table}].[{parsedOutputs[i].Column}]";
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.Output, expr, 0, ord, null, null, QueryOrderBytes(ord)));
                helperRows.Add(new QueryRow(default, 0, QueryAttributes.OutputCaption, parsedOutputs[i].Raw, null, ord, null, null, QueryOrderBytes(ord)));
            }
            helperRows.Add(new QueryRow(default, 0, QueryAttributes.MvfParentLink, null, 1, null, request.Name, null, QueryOrderBytes(1)));

            plan = new MvfHelperQueryPlan(helperName, parentRows, helperRows);
            return true;
        }

        refusal = new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: CreateQueryDef with this MVF JOIN shape is not recorded (only INNER JOIN to right-side MVF .Value and LEFT JOIN from left-side MVF .Value are recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
        return false;
    }

    private bool HasComplexJoinInRows(IReadOnlyList<QueryRow> rows)
    {
        if (!_catalog.LocalTables(_d).Any(static e => string.Equals(e.Name, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        var complexByScope = new Dictionary<string, IReadOnlyList<ComplexColumnInfo>>(StringComparer.OrdinalIgnoreCase);
        bool anyJoin = false;
        foreach (QueryRow r in rows)
        {
            if (r.Attribute == QueryAttributes.Join)
            {
                anyJoin = true;
            }
            else if (r.Attribute == QueryAttributes.Source && r.Name1 is not null && r.Expression is null)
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
        if (!anyJoin || complexByScope.Count == 0)
        {
            return false;
        }
        foreach (QueryRow r in rows)
        {
            if (r.Attribute == QueryAttributes.Join && r.Expression is not null && MentionsComplexColumn(r.Expression, complexByScope))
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
                if (expr.Contains($"{scope}.{col.ColumnName}", StringComparison.OrdinalIgnoreCase)
                    || expr.Contains($"[{scope}].[{col.ColumnName}]", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
