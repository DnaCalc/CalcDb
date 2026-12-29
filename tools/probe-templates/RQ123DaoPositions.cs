namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS, CUR-POP. Read both positions between two
/// RecordCount calls on the same SELECT. Isolate the no-current-row reads.</summary>
public sealed class RQ123DaoPositions : ICard
{
    private const string Indexed = "SELECT DISTINCT N FROM T ORDER BY N";
    private const string Heap = "SELECT DISTINCT A FROM H ORDER BY A";
    private const string Top = "SELECT TOP 3 ID, N FROM T ORDER BY N DESC, ID";
    private const string Group = "SELECT N, Count(*) AS C FROM T GROUP BY N";
    private const string Pair = "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA ";
    private const string Right = Pair + "RIGHT JOIN CH ON PA.ID = CH.PID ORDER BY CH.ID";
    private const string Arm = "SELECT ID, V FROM T";
    private const string UnionAll = Arm + " UNION ALL " + Arm;

    public IEnumerable<Probe> Probes()
    {
        foreach (bool flip in new[] { false, true })
        foreach (string format in new[] { "accdb", "mdb" })
        {
            Probe Read(string name, string fixture, string description, Action<P, int> run, bool readOnly = true)
            {
                if (!flip)
                    return Question(name, fixture, description, run, readOnly);
                string mode = readOnly ? "writable" : "readonly";
                return Question(mode + "-" + name, fixture, $"OpenDatabase {mode}. " + description, run, !readOnly);
            }

            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string matrix = "r-q118-r109-matrix-" + format;
            string large = "r-q116-tbo-" + format;
            string repeat = "r-q116-repeat-" + format;
            yield return Read("plain-" + format, "r-txn-1b-main-" + format,
                "Repeat the DaoSelectPopulationTests R walk and compare ordered, unordered and filtered plain SELECTs.", Plain, readOnly: false);
            yield return Read("selection-" + format, cursor,
                "Repeat DaoSelectPopulationTests DISTINCT and TOP partial moves. Compare unordered forms, index coverage and ties.", Selection, readOnly: false);
            yield return Read("groups-" + format, cursor,
                "Compare GROUP BY with and without HAVING, ORDER BY, TOP and a singleton aggregate.", Groups);
            yield return Read("joins-" + format, cursor,
                "Compare INNER, LEFT and RIGHT join, parent grouping and an explicit child order.", Joins);
            yield return Read("combined-" + format, matrix,
                "Compare duplicate arms under UNION and UNION ALL, grouped TOP, a two-row join and pivot.", Combined);
            yield return Read("edges-" + format, cursor,
                "Wave 21 RIGHT JOIN at open and EOF. Compare BOF, EOF, recovery and empty results on other query shapes.", Edges, readOnly: false);
            yield return Read("combined-edges-" + format, matrix,
                "Compare position reads off either end of a UNION ALL, grouped TOP and two-row join.", CombinedEdges);
            yield return Read("having-edges-" + format, cursor,
                "Complete the edges controls with an ordered nonempty HAVING and an unordered empty HAVING.", HavingEdges, readOnly: false);
            yield return Read("empty-edges-" + format, "r-sql-1-" + format + "-main",
                "Compare positions on empty E with a plain projection, TOP, DISTINCT, joins, UNION ALL and a fixed-heading pivot.", EmptyEdges);
            yield return Read("windows-" + format, large,
                "At ordinals 100, 500 and 501 compare ordinary, ordered, DISTINCT and TOP results before and after MoveLast.", Windows);
            yield return Read("residual-" + format, large,
                "Separate the number of index candidates from the populated matches by varying the initial Move and remaining rows.", Residual);
            yield return Read("combined-windows-" + format, repeat,
                "Observe the same ordinals in groups, joins, UNION and UNION ALL, including a move into the second arm.", CombinedWindows);
        }
    }

    private static Probe Question(string name, string fixture, string description, Action<P, int> run, bool readOnly) =>
        new("r-q123-dao-positions", name, ["R-CURSOR-1", "CUR-POS", "CUR-POP", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: readOnly);
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Plain(P p, int type)
    {
        Walk(p, type, "other", "SELECT ID, V FROM R");
        Walk(p, type, "plain", Arm);
        Walk(p, type, "order", Arm + " ORDER BY ID");
        Walk(p, type, "filter", Arm + " WHERE ID >= 3");
    }

    private static void Selection(P p, int type)
    {
        Walk(p, type, "indexed", Indexed);
        Walk(p, type, "heap", Heap);
        Walk(p, type, "top", Top);
        Walk(p, type, "unordered", "SELECT DISTINCT N FROM T");
        Walk(p, type, "limit", "SELECT TOP 3 ID, N FROM T");
        Walk(p, type, "tied", "SELECT TOP 4 ID, N FROM T ORDER BY N");
        Walk(p, type, "percent", "SELECT TOP 50 PERCENT ID, N FROM T ORDER BY ID");
        Walk(p, type, "both", "SELECT DISTINCT TOP 3 N FROM T");
        Walk(p, type, "row", "SELECT DISTINCTROW N FROM T");
        Walk(p, type, "residual", "SELECT ID, N FROM T WHERE ID >= 3 AND Fl = True");
    }

    private static void Groups(P p, int type)
    {
        const string top = "SELECT TOP 4 N, Count(*) AS C FROM T GROUP BY N";
        Walk(p, type, "group", Group);
        Walk(p, type, "order", Group + " ORDER BY N");
        Walk(p, type, "having", Group + " HAVING Count(*) > 0");
        Walk(p, type, "havingOrder", Group + " HAVING Count(*) > 0 ORDER BY N");
        Walk(p, type, "top", top);
        Walk(p, type, "topOrder", top + " ORDER BY N");
        Walk(p, type, "aggregate", "SELECT Count(*) AS C FROM T", steps: 0);
    }

    private static void Joins(P p, int type)
    {
        foreach (string kind in new[] { "INNER", "LEFT", "RIGHT" })
        {
            string sql = Pair + kind + " JOIN CH ON PA.ID = CH.PID";
            Walk(p, type, kind, sql);
            Walk(p, type, kind + "Order", sql + " ORDER BY PA.ID, CH.ID");
        }
        Walk(p, type, "rightChild", Right);
        Walk(p, type, "group", "SELECT PA.ID, Count(CH.ID) AS C FROM PA LEFT JOIN CH ON PA.ID = CH.PID GROUP BY PA.ID");
    }

    private const string Two = "SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK";
    private const string GroupTop = "SELECT TOP 3 Tag, Sum(V) AS Total FROM T GROUP BY Tag ORDER BY Tag";
    private const string Pivot = "TRANSFORM Sum(V) SELECT K FROM TX GROUP BY K PIVOT P";

    private static void Combined(P p, int type)
    {
        Walk(p, type, "two", Two, steps: 1);
        Walk(p, type, "top", GroupTop);
        Walk(p, type, "union", Arm + " UNION " + Arm);
        Walk(p, type, "all", UnionAll);
        Walk(p, type, "allOrder", UnionAll + " ORDER BY ID");
        Walk(p, type, "pivot", Pivot);
    }

    private static void Edges(P p, int type)
    {
        Boundary(p, type, "right", Right);
        Boundary(p, type, "plain", "SELECT ID, N FROM T");
        Boundary(p, type, "indexed", Indexed);
        Boundary(p, type, "top", Top);
        Boundary(p, type, "group", Group + " HAVING Count(*) > 0");
        Boundary(p, type, "aggregate", "SELECT Count(*) AS C FROM T");
        Boundary(p, type, "empty", "SELECT ID, N FROM T WHERE ID < 0", empty: true);
        Boundary(p, type, "none", Group + " HAVING Count(*) > 2 ORDER BY N", empty: true);
    }

    private static void CombinedEdges(P p, int type)
    {
        Boundary(p, type, "two", Two);
        Boundary(p, type, "top", GroupTop);
        Boundary(p, type, "all", UnionAll);
        Boundary(p, type, "pivot", Pivot);
    }

    private static void HavingEdges(P p, int type)
    {
        Boundary(p, type, "groupOrder", Group + " HAVING Count(*) > 0 ORDER BY N");
        Boundary(p, type, "nonePlain", Group + " HAVING Count(*) > 2", empty: true);
    }

    private static void EmptyEdges(P p, int type)
    {
        const string empty = "SELECT id, g FROM E";
        Boundary(p, type, "plain", empty, empty: true);
        Boundary(p, type, "top", "SELECT TOP 3 id, g FROM E ORDER BY g DESC, id", empty: true);
        Boundary(p, type, "distinct", "SELECT DISTINCT g FROM E ORDER BY g", empty: true);
        Boundary(p, type, "two", "SELECT E.id, L.name FROM E INNER JOIN L ON E.g = L.id", empty: true);
        Boundary(p, type, "right", "SELECT L.id AS LID, E.id AS EID FROM L RIGHT JOIN E ON L.id = E.g ORDER BY E.id", empty: true);
        Boundary(p, type, "all", empty + " UNION ALL " + empty, empty: true);
        Boundary(p, type, "pivot", "TRANSFORM Sum(id) SELECT g FROM E GROUP BY g PIVOT id IN (1,2)", empty: true);
    }

    private static void Windows(P p, int type)
    {
        Walk(p, type, "plain", "SELECT X FROM Seq", large: true);
        Walk(p, type, "order", "SELECT Code FROM Shareholders ORDER BY Code", large: true);
        Walk(p, type, "distinct", "SELECT DISTINCT X FROM Seq ORDER BY X", large: true);
        Walk(p, type, "top", "SELECT TOP 1200 Code FROM Shareholders ORDER BY Code", large: true);
        Walk(p, type, "residual", "SELECT Code FROM Shareholders WHERE Code < 'H2' AND [Name] < 'Holder 7'", large: true);
    }

    private static void CombinedWindows(P p, int type)
    {
        const string arm = "SELECT X FROM Seq WHERE X < 750";
        const string join = "SELECT Holdings.RandValue, Shareholders.Code FROM Holdings INNER JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code";
        Walk(p, type, "group", "SELECT X, Count(*) AS C FROM Seq GROUP BY X", large: true);
        Walk(p, type, "join", join, large: true);
        Walk(p, type, "order", join + " ORDER BY Holdings.NoOfShares DESC", large: true);
        Walk(p, type, "union", arm + " UNION " + arm, large: true);
        Walk(p, type, "all", arm + " UNION ALL " + arm, large: true, secondArm: true);
    }

    private static void Residual(P p, int type)
    {
        // Q117 residual-frontier-accdb. The range admits 1,112 candidates, of which 752 match.
        const string sql = "SELECT Code FROM Shareholders WHERE Code < 'H2' AND [Name] < 'Holder 7'";
        foreach (int offset in new[] { 1, 100, 151, 650, 651, 652 })
        {
            string rs = "jump" + offset + "t" + type;
            p.OpenRs(rs, "db", sql, type).Call(rs, "Move", A.I4(offset));
            Position(p, rs);
            Step(p, rs, "MoveNext");
            Step(p, rs, "MoveNext");
            Step(p, rs, "MovePrevious");
            Step(p, rs, "MoveLast");
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Walk(P p, int type, string name, string sql, int steps = 2, bool large = false, bool secondArm = false)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type);
        Position(p, rs);
        for (int i = 0; i < steps; i++)
            Step(p, rs, "MoveNext");
        if (large)
        {
            p.Call(rs, "Move", A.I4(100 - steps));
            Position(p, rs);
            p.Call(rs, "Move", A.I4(400));
            Position(p, rs);
            Step(p, rs, "MoveNext");
            if (secondArm)
            {
                p.Call(rs, "Move", A.I4(250));
                Position(p, rs);
            }
        }
        if (steps > 0)
            Step(p, rs, "MovePrevious");
        Step(p, rs, "MoveLast");
        if (steps > 0)
            Step(p, rs, "MovePrevious");
        Step(p, rs, "MoveFirst");
        if (steps > 0)
            Step(p, rs, "MoveNext");
        p.Call(rs, "Close").Release(rs);
    }

    private static void Boundary(P p, int type, string name, string sql, bool empty = false)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type);
        Position(p, rs);
        if (!empty)
        {
            Step(p, rs, "MoveLast");
            Step(p, rs, "MoveNext");
            Step(p, rs, "MovePrevious");
            Step(p, rs, "MoveFirst");
            Step(p, rs, "MovePrevious");
            Step(p, rs, "MoveNext");
        }
        p.Call(rs, "Close").Release(rs);
    }

    private static void Step(P p, string rs, string member)
    {
        p.Call(rs, member);
        Position(p, rs);
    }

    private static void Position(P p, string rs) =>
        p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition")
            .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
}
