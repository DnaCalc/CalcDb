namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Distinguish UNION, UNION ALL, arm modifiers
/// and TRANSFORM heading choices through the same DAO movement sequence.</summary>
public sealed class RQ121DaoUnionPivot : ICard
{
    private const string Card = "r-q121-dao-union-pivot";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string matrix = "r-q118-r109-matrix-" + format;
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return Read("union-" + format, matrix,
                "Waves 200 and 201. Compare UNION and UNION ALL on duplicate and disjoint arms, with and without ORDER BY.", Union);
            yield return Read("arity-" + format, cursor,
                "Compare three and four arms, mixed operators and sorted results against two arms.", Arity);
            yield return Read("combined-" + format, cursor,
                "Vary a single arm's DISTINCT, grouping, TOP or join and compare UNION with UNION ALL.", Combined);
            yield return Read("windows-" + format, "r-q116-repeat-" + format,
                "Observe counts at rows 501 and 502 and into the second arm of a UNION ALL, with and without ordering.", Windows);
            yield return Read("pivot-" + format, matrix,
                "Vary DISTINCT, DISTINCTROW, ordering, filters and one or several fixed TRANSFORM headings.", Pivot);
            yield return Read("pivot-filter-" + format, matrix,
                "Compare inferred and fixed TRANSFORM headings with nonempty Long ranges on the primary key and the aggregate input.", PivotFilter);
            yield return Read("pivot-windows-" + format, "r-q116-repeat-" + format,
                "Cross row 501 on a TRANSFORM with one thousand Currency row keys. Vary order and duplicate removal.", PivotWindows);
            yield return Read("pivot-rows-" + format, matrix,
                "Compare the visible crosstab rows and fixed heading cells under ALL, DISTINCT and DISTINCTROW.", PivotRows);
        }
        yield return Read("groups-mdb", "r-q118-r92-groups-mdb",
            "Wave 162. Compare the filtered UNION of two groups with the same arms under UNION ALL.",
            (p, type) => Groups(p, type, "SELECT Code FROM Groups WHERE [Group]='Banks'", "SELECT Code FROM Groups WHERE [Group]='Gold'"));
        yield return Read("groups-accdb", "r-q52-domain-accdb",
            "ACCDB control for Wave 162. Select five distinct Text names by two Text categories, three in A and two in B.",
            (p, type) => Groups(p, type, "SELECT [Name] FROM Items WHERE Cat='A'", "SELECT [Name] FROM Items WHERE Cat='B'"));
    }

    private static Probe Read(string name, string fixture, string description, Action<P, int> run) =>
        new(Card, name, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1", "R-SQL-3"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Union(P p, int type)
    {
        const string arm = "SELECT ID, V FROM T";
        foreach ((string label, string op) in new[] { ("distinct", " UNION "), ("all", " UNION ALL ") })
        {
            string twice = arm + op + arm;
            Observe(p, type, label, twice);
            Observe(p, type, label + "Order", twice + " ORDER BY ID");
            Observe(p, type, label + "Desc", twice + " ORDER BY ID DESC");
            Observe(p, type, label + "Separate", arm + " WHERE ID = 1" + op + arm + " WHERE ID = 2", steps: 1);
            Observe(p, type, label + "Overlap", arm + " WHERE ID <= 3" + op + arm + " WHERE ID >= 2");
            Observe(p, type, label + "FirstEmpty", arm + " WHERE ID < 0" + op + arm);
            Observe(p, type, label + "Empty", arm + " WHERE ID < 0" + op + arm + " WHERE ID < 0", steps: 0);
        }
    }

    private static void Arity(P p, int type)
    {
        const string arm = "SELECT ID FROM T WHERE ID <= 2";
        const string order = " ORDER BY ID";
        foreach ((string name, string op) in new[] { ("distinct", " UNION "), ("all", " UNION ALL ") })
        {
            string three = arm + op + "SELECT ID + 10 FROM T WHERE ID = 3" + op + "SELECT ID + 20 FROM T WHERE ID > 6";
            string four = string.Join(op, Enumerable.Range(1, 4).Select(i => $"SELECT ID FROM T WHERE ID = {i}"));
            Observe(p, type, name + "Two", arm + op + arm + order, steps: name == "all" ? 2 : 1);
            Observe(p, type, name + "Three", three);
            Observe(p, type, name + "ThreeOrder", three + order);
            Observe(p, type, name + "Four", four);
            Observe(p, type, name + "FourOrder", four + order);
        }
        const string source = "SELECT ID FROM T";
        const string lastAll = source + " UNION " + source + " UNION ALL " + source;
        const string lastDistinct = source + " UNION ALL " + source + " UNION " + source;
        Observe(p, type, "lastAll", lastAll);
        Observe(p, type, "lastAllOrder", lastAll + order);
        Observe(p, type, "lastDistinct", lastDistinct);
        Observe(p, type, "lastDistinctOrder", lastDistinct + order);
    }

    private static void Combined(P p, int type)
    {
        const string plain = "SELECT ID FROM T";
        const string distinct = "SELECT DISTINCT ID FROM T";
        const string grouped = "SELECT ID FROM T GROUP BY ID";
        const string top = "SELECT TOP 3 ID FROM T";
        const string join = "SELECT CH.ID FROM PA INNER JOIN CH ON PA.ID = CH.PID";
        foreach ((string label, string op) in new[] { ("distinct", " UNION "), ("all", " UNION ALL ") })
        {
            Observe(p, type, label + "First", distinct + op + plain);
            Observe(p, type, label + "Last", plain + op + distinct);
            Observe(p, type, label + "Grouped", grouped + op + plain);
            Observe(p, type, label + "Top", top + op + plain);
            Observe(p, type, label + "Join", join + op + plain);
        }
    }

    private static void Windows(P p, int type)
    {
        const string arm = "SELECT X FROM Seq WHERE X < 750";
        foreach ((string label, string op) in new[] { ("distinct", " UNION "), ("all", " UNION ALL ") })
        {
            string sql = arm + op + arm;
            Observe(p, type, label, sql, large: true, secondArm: label == "all");
            Observe(p, type, label + "Order", sql + " ORDER BY X", large: true, secondArm: label == "all");
        }
        Observe(p, type, "three", arm + " UNION ALL " + arm + " UNION ALL " + arm, large: true, secondArm: true);
        Observe(p, type, "firstDistinct", "SELECT DISTINCT X FROM Seq WHERE X < 750 UNION ALL " + arm, large: true, secondArm: true);
    }

    private static void Pivot(P p, int type)
    {
        const string start = "TRANSFORM Sum(V) SELECT ";
        const string heading = " PIVOT P";
        const string group = "K FROM TX GROUP BY K";
        foreach ((string name, string modifier) in new[] { ("plain", ""), ("distinct", "DISTINCT "), ("row", "DISTINCTROW ") })
        {
            string sql = start + modifier + group;
            Observe(p, type, name, sql + heading);
            Observe(p, type, name + "Order", sql + " ORDER BY K DESC" + heading);
            Observe(p, type, name + "One", sql + heading + " IN ('p1')");
            Observe(p, type, name + "Two", sql + heading + " IN ('p1','p2')");
        }
        Observe(p, type, "where", start + "K FROM TX WHERE P = 'p1' GROUP BY K" + heading, steps: 1);
        Observe(p, type, "multiple", start + "K, ID FROM TX GROUP BY K, ID" + heading);
        Observe(p, type, "none", start + "K FROM TX WHERE ID < 0 GROUP BY K" + heading + " IN ('p1','p2')", steps: 0);
    }

    private static void Groups(P p, int type, string first, string second)
    {
        Observe(p, type, "distinct", first + " UNION " + second);
        Observe(p, type, "all", first + " UNION ALL " + second);
    }

    private static void PivotFilter(P p, int type)
    {
        // ID < 4 and V < 8 admit the same three TX rows. V < 6 leaves both
        // row groups but only p1. The wider bounds also admit the third group.
        foreach ((string label, string filter, int steps) in new[]
        {
            ("key", "ID < 4", 1), ("value", "V < 8", 1), ("single", "V < 6", 1),
            ("keyAll", "ID < 5", 2), ("valueAll", "V < 10", 2),
        })
        {
            string sql = "TRANSFORM Sum(V) SELECT K FROM TX WHERE " + filter + " GROUP BY K PIVOT P";
            Observe(p, type, label, sql, steps);
            Observe(p, type, label + "Fixed", sql + " IN ('p1','p2')", steps);
        }
    }

    private static void PivotWindows(P p, int type)
    {
        foreach ((string name, string modifier) in new[] { ("plain", ""), ("distinct", "DISTINCT "), ("row", "DISTINCTROW ") })
        {
            string sql = "TRANSFORM Count(NoOfShares) SELECT " + modifier + "RandValue FROM Holdings GROUP BY RandValue";
            Observe(p, type, name, sql + " PIVOT ShareCode", large: true);
            Observe(p, type, name + "Order", sql + " ORDER BY RandValue DESC PIVOT ShareCode", large: true);
        }
    }

    private static void PivotRows(P p, int type)
    {
        foreach ((string name, string modifier) in new[] { ("plain", ""), ("distinct", "DISTINCT "), ("row", "DISTINCTROW ") })
        {
            string sql = "TRANSFORM Sum(V) SELECT " + modifier + "K FROM TX GROUP BY K";
            Read(name, sql + " PIVOT P");
            Read(name + "Order", sql + " ORDER BY K DESC PIVOT P");
            Read(name + "One", sql + " PIVOT P IN ('p1')");
            Read(name + "Two", sql + " PIVOT P IN ('p1','p2')");
        }

        void Read(string label, string sql)
        {
            string rs = label + type;
            p.OpenRs(rs, "db", sql, type).Call(rs, "GetRows", A.I4(4)).Get(rs, "EOF")
                .Call(rs, "Close").Release(rs);
        }
    }

    private static void Observe(P p, int type, string label, string sql, int steps = 2, bool large = false, bool secondArm = false)
    {
        string rs = label + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount");
        if (steps == 0)
        {
            p.Get(rs, "BOF").Get(rs, "EOF");
        }
        else
        {
            void Step(string move) => p.Call(rs, move).Get(rs, "RecordCount");
            for (int i = 0; i < steps; i++)
                Step("MoveNext");
            if (large)
            {
                p.Call(rs, "Move", A.I4(498)).Get(rs, "RecordCount");
                Step("MoveNext");
                if (secondArm)
                {
                    p.Call(rs, "Move", A.I4(248)).Get(rs, "RecordCount");
                    Step("MoveNext");
                }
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
