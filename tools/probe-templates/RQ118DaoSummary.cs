namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Separate aggregate cardinality, grouping, row limits and
/// duplicate removal. Compare DAO dynaset and snapshot on the same read-only inputs.</summary>
public sealed class RQ118DaoSummary : ICard
{
    private const string Card = "r-q118-dao-summary";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string small = "r-def-cursor-dao-" + (format == "accdb" ? "main" : "mdb");
            yield return Read("aggregate-" + format, small,
                "Aggregate queries on empty and nonempty input, with and without grouping or HAVING.", Aggregate);
            yield return Read("groups-" + format, small,
                "Vary ordering, key uniqueness, filtering and HAVING on single-table groups.", Groups);
            yield return Read("group-limit-" + format, small,
                "Compare grouped TOP, TOP PERCENT and DISTINCT against unrestricted groups.", GroupLimit);
            yield return Read("limits-" + format, small,
                "Vary plain TOP, TOP PERCENT, filters and order on a heap and an indexed table.", Limits);
            yield return Read("predicates-" + format, small,
                "Compare DISTINCT, DISTINCTROW and DISTINCT TOP on single-table projections with and without ORDER BY.", Predicates);
            yield return Read("group-windows-" + format, "r-q116-tbo-" + format,
                "Compare grouped queries crossing row 501 on heap and primary key sources.", GroupWindows);
            yield return Read("selection-windows-" + format, "r-q116-tbo-" + format,
                "Compare single-table selection queries crossing row 501 on heap and primary key sources.", SelectionWindows);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P, int> run) =>
        new(Card, name, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Aggregate(P p, int type)
    {
        foreach ((string name, string expression) in new[]
        {
            ("count", "Count(*)"), ("nonNull", "Count(S)"), ("sum", "Sum(N)"),
            ("avg", "Avg(N)"), ("min", "Min(N)"), ("max", "Max(N)"),
        })
        {
            string sql = $"SELECT {expression} AS C FROM T";
            Observe(p, type, name, sql, singleton: true);
            Observe(p, type, name + "Empty", sql + " WHERE ID < 0", singleton: true);
        }
        Observe(p, type, "multiple", "SELECT Count(*) AS C, Sum(N) AS Total FROM T", singleton: true);
        Observe(p, type, "where", "SELECT Count(*) AS C FROM T WHERE ID >= 3", singleton: true);
        Observe(p, type, "pass", "SELECT Count(*) AS C FROM T HAVING Count(*) > 0", singleton: true);
        Observe(p, type, "fail", "SELECT Count(*) AS C FROM T HAVING Count(*) > 8", empty: true);
        Observe(p, type, "groupNone", "SELECT N, Count(*) AS C FROM T WHERE ID < 0 GROUP BY N", empty: true);
        Observe(p, type, "groupOne", "SELECT N, Count(*) AS C FROM T WHERE ID = 1 GROUP BY N", singleton: true);
    }

    private static void Groups(P p, int type)
    {
        const string count = "SELECT N, Count(*) AS C FROM T";
        const string group = " GROUP BY N";
        const string order = " ORDER BY N";
        const string having = " HAVING Count(*) > 0";
        Observe(p, type, "plain", count + group);
        Observe(p, type, "ordered", count + group + order);
        Observe(p, type, "descending", count + group + order + " DESC");
        Observe(p, type, "restricted", count + " WHERE ID >= 3" + group);
        Observe(p, type, "restrictedOrder", count + " WHERE ID >= 3" + group + order);
        Observe(p, type, "having", count + group + having);
        Observe(p, type, "havingOrder", count + group + having + order);
        Observe(p, type, "one", count + group + " HAVING Count(*) > 1" + order, singleton: true);
        Observe(p, type, "none", count + group + " HAVING Count(*) > 2" + order, empty: true);
        Observe(p, type, "both", count + " WHERE ID >= 3" + group + having + order);
        Observe(p, type, "sum", "SELECT N, Sum(ID) AS Total FROM T GROUP BY N ORDER BY N");
        Observe(p, type, "sumHaving", "SELECT N, Sum(ID) AS Total FROM T GROUP BY N HAVING Sum(ID) > 2 ORDER BY N");
        Observe(p, type, "unique", "SELECT ID, Count(*) AS C FROM T GROUP BY ID");
        Observe(p, type, "uniqueOrder", "SELECT ID, Count(*) AS C FROM T GROUP BY ID ORDER BY ID");
        Observe(p, type, "heap", "SELECT A, Count(*) AS C FROM H GROUP BY A");
        Observe(p, type, "heapOrder", "SELECT A, Count(*) AS C FROM H GROUP BY A ORDER BY A");
        Observe(p, type, "text", "SELECT S, Sum(N) AS Total FROM T GROUP BY S ORDER BY S");
    }

    private static void GroupLimit(P p, int type)
    {
        const string grouped = " N, Count(*) AS C FROM T GROUP BY N";
        const string order = " ORDER BY N";
        foreach ((string name, string modifier) in new[]
        {
            ("all", ""), ("top", " TOP 4"), ("percent", " TOP 50 PERCENT"), ("distinct", " DISTINCT"),
        })
        {
            string sql = "SELECT" + modifier + grouped;
            Observe(p, type, name, sql);
            Observe(p, type, name + "Order", sql + order);
        }
        Observe(p, type, "sum", "SELECT TOP 3 S, Sum(N) AS Total FROM T GROUP BY S ORDER BY S");
        Observe(p, type, "sumPercent", "SELECT TOP 50 PERCENT S, Sum(N) AS Total FROM T GROUP BY S ORDER BY S");
        Observe(p, type, "having", "SELECT TOP 4" + grouped + " HAVING Count(*) > 0" + order);
        Observe(p, type, "where", "SELECT TOP 4 N, Count(*) AS C FROM T WHERE ID >= 3 GROUP BY N ORDER BY N");
        Observe(p, type, "heap", "SELECT TOP 3 A, Count(*) AS C FROM H GROUP BY A ORDER BY A");
        Observe(p, type, "single", "SELECT TOP 1" + grouped + order, singleton: true);
        Observe(p, type, "empty", "SELECT TOP 4 N, Count(*) AS C FROM T WHERE ID < 0 GROUP BY N ORDER BY N", empty: true);
    }

    private static void Limits(P p, int type)
    {
        foreach ((string name, string modifier) in new[]
        {
            ("top", "TOP 3"), ("pct", "TOP 50 PERCENT"), ("allPct", "TOP 100 PERCENT"),
        })
        {
            string sql = $"SELECT {modifier} ID, N FROM T";
            Observe(p, type, name, sql);
            Observe(p, type, name + "Key", sql + " ORDER BY ID");
            Observe(p, type, name + "Where", sql + " WHERE ID >= 3 ORDER BY ID");
            Observe(p, type, name + "Ties", sql + " ORDER BY N");
        }
        Observe(p, type, "empty", "SELECT TOP 3 ID, N FROM T WHERE ID < 0", empty: true);
        Observe(p, type, "emptyPct", "SELECT TOP 50 PERCENT ID FROM T WHERE ID < 0 ORDER BY ID", empty: true);
        Observe(p, type, "heap", "SELECT TOP 3 A FROM H");
        Observe(p, type, "heapPct", "SELECT TOP 75 PERCENT A FROM H ORDER BY A");
    }

    private static void Predicates(P p, int type)
    {
        foreach ((string name, string modifier) in new[]
        {
            ("distinct", "DISTINCT"), ("distinctRow", "DISTINCTROW"), ("distinctTop", "DISTINCT TOP 3"),
        })
        {
            string sql = $"SELECT {modifier} N FROM T";
            Observe(p, type, name, sql);
            Observe(p, type, name + "Order", sql + " ORDER BY N");
            Observe(p, type, name + "Where", sql + " WHERE ID >= 3");
            Observe(p, type, name + "WhereOrder", sql + " WHERE ID >= 3 ORDER BY N");
            Observe(p, type, name + "Primary", $"SELECT {modifier} ID FROM T");
            Observe(p, type, name + "Pair", $"SELECT {modifier} ID, N FROM T");
            Observe(p, type, name + "Heap", $"SELECT {modifier} A FROM H");
            Observe(p, type, name + "Empty", sql + " WHERE ID < 0", empty: true);
        }
    }

    private static void GroupWindows(P p, int type)
    {
        foreach ((string name, string start, string end) in new[]
        {
            ("all", "", ""), ("having", "", " HAVING Count(*) > 0"),
            ("top", " TOP 1200", ""), ("percent", " TOP 12 PERCENT", ""),
        })
        {
            string sql = "SELECT" + start + " X, Count(*) AS C FROM Seq GROUP BY X" + end;
            Observe(p, type, name, sql, large: true);
            Observe(p, type, name + "Order", sql + " ORDER BY X", large: true);
            Observe(p, type, name + "Primary", "SELECT" + start +
                " Code, Count(*) AS C FROM Shareholders GROUP BY Code" + end + " ORDER BY Code", large: true);
        }
    }

    private static void SelectionWindows(P p, int type)
    {
        foreach ((string name, string modifier) in new[]
        {
            ("distinct", "DISTINCT"), ("distinctRow", "DISTINCTROW"), ("top", "TOP 1200"),
            ("percent", "TOP 12 PERCENT"), ("distinctTop", "DISTINCT TOP 1200"),
        })
        {
            string heap = $"SELECT {modifier} X FROM Seq";
            string primary = $"SELECT {modifier} Code FROM Shareholders";
            Observe(p, type, name + "Heap", heap, large: true);
            Observe(p, type, name + "Order", heap + " ORDER BY X", large: true);
            Observe(p, type, name + "Primary", primary, large: true);
            Observe(p, type, name + "PrimaryOrder", primary + " ORDER BY Code", large: true);
        }
    }

    // Select movements from fixture cardinality so a normal walk never steps past EOF a second time.
    internal static void Observe(P p, int type, string name, string sql, bool empty = false, bool singleton = false, bool large = false)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
        if (!empty)
        {
            void Step(string move) => p.Call(rs, move).Get(rs, "RecordCount");
            Step("MovePrevious");
            p.Get(rs, "BOF");
            Step("MoveFirst");
            if (!singleton)
            {
                Step("MoveNext");
                Step("MoveNext");
                if (large)
                {
                    p.Call(rs, "Move", A.I4(498)).Get(rs, "RecordCount");
                    Step("MoveNext");
                }
                Step("MovePrevious");
            }
            Step("MoveLast");
            Step("MoveNext");
            p.Get(rs, "EOF");
            Step("MoveFirst");
        }
        p.Call(rs, "Close").Release(rs);
    }
}
