namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Move the same ordering, range or modifier
/// between a derived table and its outer SELECT. Compare with scalar and
/// predicate subqueries, which have a base table as the outer source.</summary>
public sealed class RQ125DaoSubqueries : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string matrix = "r-q118-r109-matrix-" + format;
            string predicates = "r-q53-data-" + format;
            string big = "r-q116-tbo-" + format;
            yield return Read("orders-" + format, cursor,
                "SelectPopulationTests derived ID source. Compare outer and inner ORDER BY with a key, a nonunique index, and expressions.", Orders);
            yield return Read("filters-" + format, cursor,
                "Move an indexed range or unindexed Boolean test between inner and outer queries. Include empty and singleton results.", Filters);
            yield return Read("bool-" + format, cursor,
                "Repeat the outer Fl predicate from filters. Read all matching IDs and compare equality and inequality in both directions with and without ORDER BY.",
                (p, type) => BooleanRows(p, type, "SELECT ID, Fl FROM T", "Fl", idOnly: true));
            yield return Read("bool-alias-" + format, cursor,
                "Read ID and the renamed stored flag under each Boolean comparison.",
                (p, type) => BooleanRows(p, type, "SELECT ID, Fl AS b FROM T", "b"));
            yield return Read("bool-computed-" + format, cursor,
                "Read ID and a flag computed by the derived table. Repeat the same Boolean comparisons as for the stored flag.",
                (p, type) => BooleanRows(p, type, "SELECT ID, (ID = 1) AS b FROM T", "b"));
            yield return Read("bool-union-" + format, cursor,
                "Read the renamed flag through UNION ALL over two disjoint ID ranges. Repeat the stored flag comparisons.",
                (p, type) => BooleanRows(p, type, "SELECT ID, Fl AS b FROM T WHERE ID <= 4 UNION ALL SELECT ID, Fl AS b FROM T WHERE ID > 4", "b"));
            yield return Read("limits-" + format, cursor,
                "Move TOP between levels. Vary explicit order, direction, ties, and TOP PERCENT.", Limits);
            yield return Read("summaries-" + format, cursor,
                "Move DISTINCT and GROUP BY between levels. Compare duplicate and unique values and an ungrouped aggregate.", Summaries);
            yield return Read("sources-" + format, matrix,
                "R109 plain derived table compared with nested, join and union sources.", Sources);
            yield return Read("predicate-" + format, predicates,
                "Q53 predicate subqueries with and without ORDER BY. Compare IN, EXISTS and a correlated scalar threshold.", Predicate);
            yield return Read("scalar-" + format, predicates,
                "Q53 scalar subqueries in the SELECT list. Compare a one-row subquery, a zero-row subquery and a correlated count.", Scalar);
            yield return Read("no-from-" + format, matrix,
                "Compare a literal and a computed projection without a FROM clause, including a return from BOF and EOF.", NoFrom);
            yield return Read("aggregate-no-from-" + format, matrix,
                "Compare Count(*) with Sum(1) on a FROM-less projection.", AggregateNoFrom);
            yield return Read("windows-" + format, big,
                "Plain and ordered derived tables over a heap and a primary key. Cross ordinals 500 and 1,000 before MoveLast.", Windows);
            yield return Read("limit-windows-" + format, big,
                "Cross two 500-row boundaries under ranges, limits, duplicate removal and grouped derived tables.", LimitWindows);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P, int> run) =>
        new("r-q125-dao-subqueries", name, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1", "SQL-SUB-03", "SQL-SUB-04"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Orders(P p, int type)
    {
        const string plain = "SELECT ID FROM (SELECT ID FROM T) AS S";
        Observe(p, type, "base", "SELECT ID FROM T ORDER BY ID");
        Observe(p, type, "plain", plain);
        Observe(p, type, "ordered", plain + " ORDER BY ID");
        Observe(p, type, "reverse", plain + " ORDER BY ID DESC");
        Observe(p, type, "inner", "SELECT ID FROM (SELECT ID FROM T ORDER BY ID) AS S");
        Observe(p, type, "both", "SELECT ID FROM (SELECT ID FROM T ORDER BY ID DESC) AS S ORDER BY ID");
        Observe(p, type, "alias", "SELECT D.K FROM (SELECT ID AS K FROM T) AS D ORDER BY D.K");
        Observe(p, type, "project", "SELECT ID + 1 AS X FROM (SELECT ID FROM T) AS S ORDER BY ID");
        Observe(p, type, "expression", plain + " ORDER BY ID + 0");
        Observe(p, type, "indexed", "SELECT N FROM (SELECT N FROM T) AS Q ORDER BY N");
        Observe(p, type, "pair", "SELECT ID, N FROM (SELECT ID, N FROM T) AS Q ORDER BY N, ID");
        Observe(p, type, "heap", "SELECT A FROM (SELECT A FROM H) AS Q ORDER BY A");
    }

    private static void Filters(P p, int type)
    {
        const string start = "SELECT ID FROM (SELECT ID, Fl FROM T";
        const string end = ") AS Q";
        foreach ((string label, string where) in new[] { ("key", " WHERE ID >= 3"), ("flag", " WHERE Fl = True") })
        {
            string inner = start + where + end;
            string outer = start + end + where;
            Observe(p, type, label + "In", inner);
            Observe(p, type, label + "Out", outer);
            Observe(p, type, label + "InOrder", inner + " ORDER BY ID");
            Observe(p, type, label + "OutOrder", outer + " ORDER BY ID");
        }
        Observe(p, type, "both", start + " WHERE ID >= 3" + end + " WHERE ID < 7");
        Observe(p, type, "emptyIn", start + " WHERE ID < 0" + end, rows: 0);
        Observe(p, type, "emptyOut", start + end + " WHERE ID < 0", rows: 0);
        Observe(p, type, "one", start + end + " WHERE ID = 1", rows: 1);
    }

    private static void Limits(P p, int type)
    {
        const string from = " ID, N FROM T";
        const string order = " ORDER BY ID";
        foreach ((string name, string top) in new[] { ("top", " TOP 4"), ("percent", " TOP 50 PERCENT") })
        {
            string outer = "SELECT" + top + " ID, N FROM (SELECT" + from + ") AS Q";
            string inner = "SELECT ID, N FROM (SELECT" + top + from;
            Observe(p, type, name + "Out", outer);
            Observe(p, type, name + "OutOrder", outer + order);
            Observe(p, type, name + "OutTied", outer + " ORDER BY N");
            Observe(p, type, name + "In", inner + ") AS Q");
            Observe(p, type, name + "InOrder", inner + order + ") AS Q");
            Observe(p, type, name + "Reverse", inner + order + ") AS Q" + order + " DESC");
        }
    }

    private static void BooleanRows(P p, int type, string source, string flag, bool idOnly = false)
    {
        string projection = idOnly ? "ID" : "ID, " + flag;
        string sql = $"SELECT {projection} FROM ({source}) AS Q WHERE ";
        foreach (string value in new[] { "True", "False" })
        foreach (string op in new[] { " = ", " <> " })
        foreach (bool reverse in new[] { false, true })
        foreach (bool ordered in new[] { false, true })
        {
            string rs = (reverse ? "reverse" : "direct") + (op == " = " ? "Eq" : "Ne")
                + value + (ordered ? "Order" : "") + type;
            string test = reverse ? value + op + flag : flag + op + value;
            p.OpenRs(rs, "db", sql + test + (ordered ? " ORDER BY ID" : ""), type)
                .Call(rs, "GetRows", A.I4(20)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
        }
    }

    private static void Summaries(P p, int type)
    {
        const string plain = " FROM (SELECT N FROM T) AS Q";
        foreach ((string name, string sql) in new[]
        {
            ("distinctIn", "SELECT N FROM (SELECT DISTINCT N FROM T) AS Q"),
            ("distinctOut", "SELECT DISTINCT N" + plain),
            ("groupIn", "SELECT N, C FROM (SELECT N, Count(*) AS C FROM T GROUP BY N) AS Q"),
            ("groupOut", "SELECT N, Count(*) AS C" + plain + " GROUP BY N"),
        })
        {
            Observe(p, type, name, sql);
            Observe(p, type, name + "Order", sql + " ORDER BY N");
        }
        Observe(p, type, "unique", "SELECT DISTINCT ID FROM (SELECT ID FROM T) AS Q ORDER BY ID");
        Observe(p, type, "countOut", "SELECT Count(*) AS C" + plain, rows: 1);
        Observe(p, type, "countIn", "SELECT C FROM (SELECT Count(*) AS C FROM T) AS Q", rows: 1);
    }

    private static void Sources(P p, int type)
    {
        const string arm = "SELECT ID FROM T";
        const string join = " INNER JOIN T2 ON D.ID = T2.FK";
        Observe(p, type, "star", "SELECT * FROM (SELECT ID, V FROM T) AS D");
        Observe(p, type, "nested", "SELECT ID FROM (SELECT ID FROM (SELECT ID FROM T) AS Q) AS D");
        Observe(p, type, "nestedOrder", "SELECT ID FROM (SELECT ID FROM (SELECT ID FROM T) AS Q) AS D ORDER BY ID");
        Observe(p, type, "joinOut", "SELECT D.ID, T2.W FROM (SELECT ID FROM T) AS D" + join, rows: 2);
        Observe(p, type, "joinOrder", "SELECT D.ID, T2.W FROM (SELECT ID FROM T) AS D" + join + " ORDER BY D.ID", rows: 2);
        Observe(p, type, "joinIn", "SELECT ID, W FROM (SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK) AS D", rows: 2);
        foreach ((string label, string op) in new[] { ("union", " UNION "), ("all", " UNION ALL ") })
        {
            string sql = "SELECT ID FROM (" + arm + op + arm + ") AS D";
            Observe(p, type, label, sql);
            Observe(p, type, label + "Order", sql + " ORDER BY ID");
        }
    }

    private static void Predicate(P p, int type)
    {
        const string items = "SELECT ID FROM Items WHERE ";
        const string cats = "SELECT Cid FROM Cats WHERE ";
        const string exists = "EXISTS (SELECT 1 FROM Items WHERE Items.Cat = Cats.Cat)";
        foreach ((string label, string sql, string order, int rows) in new[]
        {
            ("inList", items + "Cat IN (SELECT Cat FROM Cats)", "ID", 6),
            ("exists", cats + exists, "Cid", 2),
            ("negated", cats + "NOT " + exists, "Cid", 2),
            ("threshold", items + "N > (SELECT Threshold FROM Cats WHERE Cat = 'B')", "ID", 2),
            ("related", items + "N > (SELECT Threshold FROM Cats WHERE Cats.Cat = Items.Cat)", "ID", 3),
        })
        {
            Observe(p, type, label, sql, rows);
            Observe(p, type, label + "Order", sql + " ORDER BY " + order, rows);
        }
        Observe(p, type, "empty", items + "Cat IN (SELECT Cat FROM EmptyTbl) ORDER BY ID", rows: 0);
    }

    private static void Scalar(P p, int type)
    {
        const string correlated = "SELECT (SELECT COUNT(*) FROM Items WHERE Items.Cat = Cats.Cat) AS Cnt FROM Cats";
        Observe(p, type, "base", "SELECT Cid FROM Cats");
        Observe(p, type, "count", correlated);
        Observe(p, type, "countOrder", correlated + " ORDER BY Cid");
        Observe(p, type, "threshold", "SELECT (SELECT Threshold FROM Cats WHERE Cat = 'B') AS OneVal FROM Cats");
        Observe(p, type, "empty", "SELECT (SELECT Threshold FROM Cats WHERE Cat = 'ZZZ') AS ZeroVal FROM Cats");
        Observe(p, type, "both", "SELECT (SELECT Threshold FROM Cats WHERE Cat = 'B') AS OneVal, (SELECT Threshold FROM Cats WHERE Cat = 'ZZZ') AS ZeroVal FROM Cats WHERE Cid = 1", rows: 1);
    }

    private static void NoFrom(P p, int type)
    {
        Observe(p, type, "literal", "SELECT 1 AS X", rows: 1);
        Observe(p, type, "scalar", "SELECT 1 + 2 AS X, 'abc' AS Y", rows: 1);
    }

    private static void AggregateNoFrom(P p, int type)
    {
        Observe(p, type, "count", "SELECT Count(*) AS C", rows: 1);
        Observe(p, type, "sum", "SELECT Sum(1) AS Total", rows: 1);
    }

    private static void Windows(P p, int type)
    {
        foreach ((string name, string column, string table) in new[] { ("heap", "X", "Seq"), ("key", "Code", "Shareholders") })
        {
            string start = $"SELECT {column} FROM (SELECT {column} FROM {table}";
            string order = " ORDER BY " + column;
            Observe(p, type, name, start + ") AS D", large: true);
            Observe(p, type, name + "In", start + order + ") AS D", large: true);
            Observe(p, type, name + "Out", start + ") AS D" + order, large: true);
        }
    }

    private static void LimitWindows(P p, int type)
    {
        const string plain = " FROM (SELECT X FROM Seq) AS D";
        const string keyed = " FROM (SELECT Code FROM Shareholders) AS D";
        Observe(p, type, "outer", "SELECT X" + plain + " WHERE X < 1200", large: true);
        Observe(p, type, "inner", "SELECT X FROM (SELECT X FROM Seq WHERE X < 1200) AS D", large: true);
        Observe(p, type, "key", "SELECT Code" + keyed + " WHERE Code < 'H2'", large: true);
        Observe(p, type, "limited", "SELECT TOP 1200 X" + plain, large: true);
        Observe(p, type, "ordered", "SELECT TOP 1200 Code" + keyed + " ORDER BY Code", large: true);
        Observe(p, type, "innerTop", "SELECT Code FROM (SELECT TOP 1200 Code FROM Shareholders ORDER BY Code) AS D", large: true);
        Observe(p, type, "distinct", "SELECT DISTINCT X" + plain + " ORDER BY X", large: true);
        Observe(p, type, "group", "SELECT X, C FROM (SELECT X, Count(*) AS C FROM Seq GROUP BY X) AS D", large: true);
    }

    private static void Observe(P p, int type, string label, string sql, int rows = 3, bool large = false)
    {
        string rs = label + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount");
        if (rows == 0)
        {
            p.Get(rs, "BOF").Get(rs, "EOF");
        }
        else
        {
            void Step(string move) => p.Call(rs, move).Get(rs, "RecordCount");
            if (rows >= 2)
                Step("MoveNext");
            if (rows >= 3)
                Step("MoveNext");
            if (large)
            {
                p.Call(rs, "Move", A.I4(498)).Get(rs, "RecordCount");
                Step("MoveNext");
                p.Call(rs, "Move", A.I4(499)).Get(rs, "RecordCount");
                Step("MoveNext");
            }
            Step("MoveFirst");
            Step("MovePrevious");
            p.Get(rs, "BOF");
            Step("MoveFirst");
            Step("MoveLast");
            Step("MoveNext");
            p.Get(rs, "EOF");
            Step("MoveFirst");
        }
        p.Call(rs, "Close").Release(rs);
    }
}
