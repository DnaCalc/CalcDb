namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Vary the last operation on plain Long
/// UNION arms. Retain each full array as well as the BOF and EOF counts.</summary>
public sealed class RQ139DaoUnionTables : ICard
{
    private const string Card = "r-q139-dao-union-tables";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string matrix = "r-q118-r109-matrix-" + format;
            yield return Read("controls", cursor,
                "SelectPopulationTests. Compare ordinal and descending final sorts and five copies of the same source.", Controls);
            yield return Read("single", cursor,
                "Compare filtered overlapping keys, a disjoint range and repeated heap values with one projected Long.", Single);
            yield return Read("mixed", cursor,
                "Alternate duplicate removal and concatenation over three to five arms. Vary the last operator and final ordering.", Mixed);
            yield return Read("pairs", matrix,
                "Use two projected Longs. Compare matching and disjoint pairs, including Wave 200 and 201's three-arm control.", Pairs);
            yield return Read("chains", matrix,
                "Contrast three to five two-column arms ending with duplicate removal, concatenation or an explicit sort.", Chains);
            yield return Read("ties", matrix,
                "Vary the final sort direction when the two tables have the same four IDs but different values.", Ties);
            yield return Read("reverse", matrix,
                "Reverse the arms so the smaller second value now arrives first in each tied ID pair.", Reverse);
            yield return Read("empty", "r-q122-ado-fixtures-trc-" + format,
                "Use an empty table first or last, or a filter eliminating every row in the other table.", Empty);

            Probe Read(string label, string fixture, string description, Action<P, int> run) =>
                new(Card, label + "-" + format, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1", "R-SQL-3"], description, p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb();
                    run(p, Dao.OpenDynaset);
                    run(p, Dao.OpenSnapshot);
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", fixture)] };
        }
    }

    private static void Controls(P p, int type)
    {
        const string arm = "SELECT ID FROM T";
        Observe(p, type, "ordinal", arm + " UNION ALL " + arm + " ORDER BY 1");
        Observe(p, type, "desc", string.Join(" UNION ", Enumerable.Repeat(arm, 3)) + " ORDER BY ID DESC");
        Observe(p, type, "five", string.Join(" UNION ", Enumerable.Repeat(arm, 5)));
        Observe(p, type, "fiveAll", string.Join(" UNION ALL ", Enumerable.Repeat(arm, 5)));
    }

    private static void Single(P p, int type)
    {
        const string a = "SELECT ID FROM T WHERE ID >= 2";
        const string b = "SELECT ID FROM PA";
        foreach ((string label, string op) in Operators)
        {
            string sql = a + op + b;
            Observe(p, type, label, sql);
            Observe(p, type, label + "Asc", sql + " ORDER BY ID ASC");
            Observe(p, type, label + "Desc", sql + " ORDER BY ID DESC");
            Observe(p, type, label + "Apart", "SELECT ID FROM T WHERE ID > 3" + op + b);
            Observe(p, type, label + "Heap", "SELECT A FROM H" + op + "SELECT PID FROM CH");
        }
    }

    private static void Mixed(P p, int type)
    {
        const string a = "SELECT ID FROM T WHERE ID >= 3";
        const string b = "SELECT ID FROM PA WHERE ID <= 2";
        const string c = "SELECT PID FROM CH";
        const string d = "SELECT A FROM H WHERE A < 3";
        const string e = "SELECT ID FROM T WHERE ID = 1";
        const string three = a + " UNION " + b + " UNION ALL " + c;
        const string other = a + " UNION ALL " + b + " UNION " + c;
        const string four = three + " UNION " + d;
        const string five = four + " UNION ALL " + e;
        Observe(p, type, "threeAll", three);
        Observe(p, type, "three", other);
        Observe(p, type, "four", four);
        Observe(p, type, "fourAll", other + " UNION ALL " + d);
        Observe(p, type, "fiveAll", five);
        Observe(p, type, "five", four + " UNION " + e);
        Observe(p, type, "fiveAsc", five + " ORDER BY ID ASC");
        Observe(p, type, "fiveDesc", five + " ORDER BY ID DESC");
        Observe(p, type, "all", string.Join(" UNION ALL ", a, b, c, d, e));
        Observe(p, type, "distinct", string.Join(" UNION ", a, b, c, d, e));
    }

    private static void Pairs(P p, int type)
    {
        const string a = "SELECT ID, V FROM T";
        const string b = "SELECT ID, FK FROM T2";
        const string overlap = "SELECT FK, ID FROM T2";
        Observe(p, type, "wave", a + " WHERE ID = 1 UNION " + a + " WHERE ID = 2 UNION " + a + " WHERE ID = 3");
        foreach ((string label, string op) in Operators)
        {
            string sql = b + " WHERE ID < 30" + op + a + " WHERE ID > 1";
            Observe(p, type, label, b + op + a);
            Observe(p, type, label + "Overlap", a + op + overlap);
            Observe(p, type, label + "Filter", sql);
            Observe(p, type, label + "Asc", sql + " ORDER BY ID ASC");
            Observe(p, type, label + "Desc", sql + " ORDER BY ID DESC");
        }
    }

    private static void Chains(P p, int type)
    {
        const string a = "SELECT ID, V FROM T WHERE ID <= 2";
        const string b = "SELECT FK, ID FROM T2";
        const string c = "SELECT ID, V FROM TX WHERE ID > 2";
        const string d = "SELECT ID, FK FROM T2 WHERE ID >= 20";
        const string e = "SELECT ID, V FROM T WHERE ID = 1";
        const string three = a + " UNION " + b + " UNION ALL " + c;
        const string four = three + " UNION " + d;
        const string five = four + " UNION ALL " + e;
        Observe(p, type, "three", a + " UNION ALL " + b + " UNION " + c);
        Observe(p, type, "threeAll", three);
        Observe(p, type, "four", four);
        Observe(p, type, "fourAll", three + " UNION ALL " + d);
        Observe(p, type, "five", four + " UNION " + e);
        Observe(p, type, "fiveAll", five);
        Observe(p, type, "fiveAsc", five + " ORDER BY ID ASC");
        Observe(p, type, "fiveDesc", five + " ORDER BY ID DESC");
    }

    private static void Ties(P p, int type)
        => SortPairs(p, type, "SELECT ID, V FROM T", "SELECT ID, V FROM TX");

    private static void Reverse(P p, int type)
        => SortPairs(p, type, "SELECT ID, V FROM TX", "SELECT ID, V FROM T");

    private static void SortPairs(P p, int type, string first, string second)
    {
        foreach ((string label, string op) in Operators)
        {
            string sql = first + op + second;
            Observe(p, type, label, sql);
            Observe(p, type, label + "Asc", sql + " ORDER BY ID ASC");
            Observe(p, type, label + "Desc", sql + " ORDER BY ID DESC");
        }
    }

    private static void Empty(P p, int type)
    {
        const string empty = "SELECT ID, V FROM TRcEmpty";
        const string full = "SELECT ID, V FROM TRc";
        foreach ((string label, string op) in Operators)
        {
            Observe(p, type, label + "First", empty + op + full);
            Observe(p, type, label + "Last", full + op + empty);
            Observe(p, type, label + "Empty", empty + op + full + " WHERE ID < 0", empty: true);
        }
    }

    private static readonly (string Label, string Op)[] Operators = [("distinct", " UNION "), ("all", " UNION ALL ")];

    private static void Observe(P p, int type, string label, string sql, bool empty = false)
    {
        string rs = label + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount");
        if (empty)
        {
            p.Get(rs, "BOF").Get(rs, "EOF");
        }
        else
        {
            void Step(string move) => p.Call(rs, move).Get(rs, "RecordCount");
            Step("MoveNext");
            Step("MoveNext");
            Step("MoveFirst");
            Step("MovePrevious");
            p.Get(rs, "BOF");
            Step("MoveFirst");
            Step("MoveLast");
            Step("MoveNext");
            p.Get(rs, "EOF");
            Step("MoveFirst");
            p.Call(rs, "GetRows", A.I4(64)).Get(rs, "EOF").Get(rs, "RecordCount");
        }
        p.Call(rs, "Close").Release(rs);
    }
}
