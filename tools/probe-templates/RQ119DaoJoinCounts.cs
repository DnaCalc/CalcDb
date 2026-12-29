namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Isolate join cardinality from the order and values
/// of the joined rows. The same calls run against the ACCDB and Jet 4 MDB twins.</summary>
public sealed class RQ119DaoJoinCounts : ICard
{
    private const string Pair = " PA.ID AS PAID, CH.ID AS CHID";
    private const string Inner = " FROM PA INNER JOIN CH ON PA.ID = CH.PID";
    private const string Left = " FROM PA LEFT JOIN CH ON PA.ID = CH.PID";
    private const string Right = " FROM PA RIGHT JOIN CH ON PA.ID = CH.PID";
    private const string Reversed = " FROM CH RIGHT JOIN PA ON PA.ID = CH.PID";
    private const string ByChild = " ORDER BY CH.ID";
    private const string ByPair = " ORDER BY PA.ID, CH.ID";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string small = "r-def-cursor-dao-" + (format == "accdb" ? "main" : "mdb");
            yield return Read("pairs-" + format, small,
                "INNER, LEFT, RIGHT and comma joins with and without ORDER BY. Vary the indexed sort key and the preserved side.", Pairs);
            yield return Read("filters-" + format, small,
                "Vary WHERE on either side, including empty, singleton and null-extended results.", Filters);
            yield return Read("groups-" + format, small,
                "Group joined rows with and without WHERE, HAVING, TOP and ORDER BY. Compare counts without GROUP BY.", Groups);
            yield return Read("modifiers-" + format, small,
                "Compare DISTINCT, DISTINCTROW and TOP on the same joined rows, varying projection and ORDER BY.", Modifiers);
            yield return Read("windows-" + format, "r-q116-repeat-" + format,
                "Observe movement past row 501 on Text joins with and without a two-column filter and order.", Windows);
            yield return Read("window-groups-" + format, "r-q116-repeat-" + format,
                "Observe grouped, DISTINCT and TOP Text joins at row 501 and beyond.", WindowGroups);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P, int> run) =>
        new("r-q119-dao-join-counts", name, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Pairs(P p, int type)
    {
        foreach ((string name, string join) in new[]
        {
            ("inner", Inner), ("left", Left), ("right", Right), ("reversed", Reversed),
            ("cross", " FROM PA, CH"), ("comma", " FROM PA, CH WHERE PA.ID = CH.PID"),
        })
        {
            string sql = "SELECT" + Pair + join;
            Observe(p, type, name, sql);
            Observe(p, type, name + "Order", sql + ByPair);
        }
        Observe(p, type, "innerChild", "SELECT" + Pair + Inner + ByChild);
        Observe(p, type, "rightChild", "SELECT" + Pair + Right + ByChild);
        Observe(p, type, "innerParent", "SELECT" + Pair + Inner + " ORDER BY PA.ID");
        Observe(p, type, "leftParent", "SELECT" + Pair + Left + " ORDER BY PA.ID");
        Observe(p, type, "heap", "SELECT T.ID, H.A FROM T INNER JOIN H ON T.ID = H.A");
        Observe(p, type, "heapOrder", "SELECT T.ID, H.A FROM T INNER JOIN H ON T.ID = H.A ORDER BY T.ID");
    }

    private static void Filters(P p, int type)
    {
        foreach ((string name, string join) in new[] { ("inner", Inner), ("left", Left), ("right", Right), ("reversed", Reversed) })
        {
            string sql = "SELECT" + Pair + join;
            Observe(p, type, name + "Parent", sql + " WHERE PA.ID < 3");
            Observe(p, type, name + "ParentOrder", sql + " WHERE PA.ID < 3" + ByPair);
            Observe(p, type, name + "Child", sql + " WHERE CH.ID >= 1");
            Observe(p, type, name + "ChildOrder", sql + " WHERE CH.ID >= 1" + ByChild);
        }
        Observe(p, type, "text", "SELECT" + Pair + Inner + " WHERE CH.W <> 'c1'", rows: 2);
        Observe(p, type, "missing", "SELECT" + Pair + Left + " WHERE CH.ID IS NULL", rows: 1);
        Observe(p, type, "empty", "SELECT" + Pair + Inner + " WHERE PA.ID < 0", rows: 0);
        Observe(p, type, "emptyOrder", "SELECT" + Pair + Left + " WHERE PA.ID < 0" + ByPair, rows: 0);
        // T.N is 10 to 70 and H.A is 1 to 3, so no pair matches the join condition.
        Observe(p, type, "noMatch", "SELECT T.ID, H.A FROM T INNER JOIN H ON T.N = H.A", rows: 0);
        Observe(p, type, "noMatchLeft", "SELECT T.ID, H.A FROM T LEFT JOIN H ON T.N = H.A");
        Observe(p, type, "noMatchRight", "SELECT T.ID, H.A FROM T RIGHT JOIN H ON T.N = H.A");
    }

    private static void Groups(P p, int type)
    {
        foreach ((string name, string join) in new[] { ("inner", Inner), ("left", Left), ("right", Reversed) })
        {
            int rows = join == Inner ? 2 : 3;
            string grouped = " PA.ID, Count(CH.ID) AS C" + join + " GROUP BY PA.ID";
            const string order = " ORDER BY PA.ID";
            const string having = " HAVING Count(*) > 0";
            Observe(p, type, name, "SELECT" + grouped, rows);
            Observe(p, type, name + "Order", "SELECT" + grouped + order, rows);
            Observe(p, type, name + "Having", "SELECT" + grouped + having, rows);
            Observe(p, type, name + "HavingOrder", "SELECT" + grouped + having + order, rows);
            Observe(p, type, name + "Top", "SELECT TOP 3" + grouped + order, rows);
            Observe(p, type, name + "Count", "SELECT Count(*) AS C" + join, rows: 1);
        }
        Observe(p, type, "where", "SELECT CH.ID, Count(*) AS C" + Inner + " WHERE PA.ID < 3 GROUP BY CH.ID");
        Observe(p, type, "empty", "SELECT PA.ID, Count(*) AS C" + Inner + " WHERE PA.ID < 0 GROUP BY PA.ID", rows: 0);
        Observe(p, type, "emptyCount", "SELECT Count(*) AS C" + Inner + " WHERE PA.ID < 0", rows: 1);
    }

    private static void Modifiers(P p, int type)
    {
        foreach ((string name, string join) in new[] { ("inner", Inner), ("left", Left), ("right", Reversed) })
        {
            int rows = join == Inner ? 2 : 3;
            string parent = " PA.ID AS PAID" + join;
            Observe(p, type, name + "Distinct", "SELECT DISTINCT" + parent, rows);
            Observe(p, type, name + "DistinctOrder", "SELECT DISTINCT" + parent + " ORDER BY PA.ID", rows);
            Observe(p, type, name + "DistinctPair", "SELECT DISTINCT" + Pair + join + ByPair);
            Observe(p, type, name + "Top", "SELECT TOP 3" + Pair + join);
            Observe(p, type, name + "TopOrder", "SELECT TOP 3" + Pair + join + ByPair);
            Observe(p, type, name + "Percent", "SELECT TOP 75 PERCENT" + Pair + join + ByPair);
        }
        Observe(p, type, "row", "SELECT DISTINCTROW PA.ID AS PAID" + Inner, rows: 2);
        Observe(p, type, "rowOrder", "SELECT DISTINCTROW PA.ID AS PAID" + Inner + " ORDER BY PA.ID", rows: 2);
        Observe(p, type, "rowPair", "SELECT DISTINCTROW" + Pair + Inner);
        Observe(p, type, "rowPairOrder", "SELECT DISTINCTROW" + Pair + Inner + ByPair);
        Observe(p, type, "distinctTop", "SELECT DISTINCT TOP 3 PA.ID AS PAID" + Left + " ORDER BY PA.ID");
    }

    private const string TextJoin = " FROM Holdings INNER JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code";
    private const string Filter = " WHERE Holdings.ShareCode = 'ANG' AND Holdings.[Date] = #11/27/2026#";

    private static void Windows(P p, int type)
    {
        const string select = "SELECT Holdings.RandValue, Shareholders.Code";
        foreach ((string name, string join) in new[]
        {
            ("inner", TextJoin),
            ("left", " FROM Holdings LEFT JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code"),
            ("right", " FROM Shareholders RIGHT JOIN Holdings ON Holdings.ShareholderCode = Shareholders.Code"),
        })
        {
            const string order = " ORDER BY Holdings.NoOfShares DESC";
            Observe(p, type, name, select + join, large: true);
            Observe(p, type, name + "Order", select + join + order, large: true);
            Observe(p, type, name + "Where", select + join + Filter, large: true);
            Observe(p, type, name + "WhereOrder", select + join + Filter + order, large: true);
        }
        Observe(p, type, "indexed", select + TextJoin + " ORDER BY Shareholders.Code", large: true);
        Observe(p, type, "indexedWhere", select + TextJoin + Filter + " ORDER BY Shareholders.Code", large: true);
    }

    private static void WindowGroups(P p, int type)
    {
        const string key = " Holdings.RandValue";
        const string grouped = key + ", Count(*) AS C" + TextJoin + " GROUP BY" + key;
        foreach ((string name, string sql) in new[]
        {
            ("grouped", "SELECT" + grouped),
            ("having", "SELECT" + grouped + " HAVING Count(*) > 0"),
            ("distinct", "SELECT DISTINCT" + key + TextJoin),
            ("top", "SELECT TOP 600" + key + TextJoin),
            ("percent", "SELECT TOP 60 PERCENT" + key + TextJoin),
            ("groupTop", "SELECT TOP 600" + grouped),
        })
        {
            Observe(p, type, name, sql, large: true);
            Observe(p, type, name + "Order", sql + " ORDER BY" + key, large: true);
        }
    }

    // The small fixture has known empty, one- and two-row controls. Stop before
    // crossing EOF on those walks. No field reads depend on order within a tie.
    private static void Observe(P p, int type, string name, string sql, int rows = 3, bool large = false)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
        if (rows > 0)
        {
            void Step(string move) => p.Call(rs, move).Get(rs, "RecordCount");
            Step("MovePrevious");
            p.Get(rs, "BOF");
            Step("MoveFirst");
            for (int i = 1; i < rows; i++)
                Step("MoveNext");
            if (large)
            {
                p.Call(rs, "Move", A.I4(498)).Get(rs, "RecordCount");
                Step("MoveNext");
            }
            if (rows > 1)
                Step("MovePrevious");
            Step("MoveLast");
            Step("MoveNext");
            p.Get(rs, "EOF");
            Step("MoveFirst");
        }
        p.Call(rs, "Close").Release(rs);
    }
}
