namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS, CUR-POP. Repeat Q125's partial walk with
/// count and position observations at the same steps, including both edges.</summary>
public sealed class RQ125SubqueryPositions : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return Read("positions-predicate-" + format, "r-q53-data-" + format,
                "Compare partial positions in IN, EXISTS and scalar-threshold filters, with and without ordering.", Predicate);
            yield return Read("positions-scalar-" + format, "r-q53-data-" + format,
                "Compare partial positions in correlated counts, constant and missing lookups, with and without ordering.", Scalar);
            yield return Read("positions-derived-" + format, cursor,
                "Compare partial positions on plain, internally ordered, externally ordered and filtered derived tables.", Derived);
            yield return Read("positions-literal-" + format, "r-q118-r109-matrix-" + format,
                "Compare positions in a literal projection and an aggregate without a FROM clause.", Literal);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P, int> run) =>
        new("r-q125-dao-subqueries", name, ["R-CURSOR-1", "CUR-POS", "CUR-POP", "SQL-SUB-03", "SQL-SUB-04"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Predicate(P p, int type)
    {
        const string items = "SELECT ID FROM Items WHERE ";
        const string cats = "SELECT Cid FROM Cats WHERE ";
        const string exists = "EXISTS (SELECT 1 FROM Items WHERE Items.Cat = Cats.Cat)";
        foreach ((string label, string sql, string order, int steps) in new[]
        {
            ("inList", items + "Cat IN (SELECT Cat FROM Cats)", "ID", 2),
            ("exists", cats + exists, "Cid", 1),
            ("negated", cats + "NOT " + exists, "Cid", 1),
            ("threshold", items + "N > (SELECT Threshold FROM Cats WHERE Cat = 'B')", "ID", 1),
            ("related", items + "N > (SELECT Threshold FROM Cats WHERE Cats.Cat = Items.Cat)", "ID", 2),
        })
        {
            Walk(p, type, label, sql, steps);
            Walk(p, type, label + "Order", sql + " ORDER BY " + order, steps);
        }
        Walk(p, type, "empty", items + "Cat IN (SELECT Cat FROM EmptyTbl) ORDER BY ID", steps: -1);
    }

    private static void Scalar(P p, int type)
    {
        foreach ((string label, string sql) in new[]
        {
            ("count", "SELECT (SELECT COUNT(*) FROM Items WHERE Items.Cat = Cats.Cat) AS Cnt FROM Cats"),
            ("threshold", "SELECT (SELECT Threshold FROM Cats WHERE Cat = 'B') AS OneVal FROM Cats"),
            ("empty", "SELECT (SELECT Threshold FROM Cats WHERE Cat = 'ZZZ') AS ZeroVal FROM Cats"),
        })
        {
            Walk(p, type, label, sql);
            Walk(p, type, label + "Order", sql + " ORDER BY Cid");
        }
    }

    private static void Derived(P p, int type)
    {
        const string plain = "SELECT ID FROM (SELECT ID FROM T) AS S";
        Walk(p, type, "plain", plain);
        Walk(p, type, "ordered", plain + " ORDER BY ID");
        Walk(p, type, "inner", "SELECT ID FROM (SELECT ID FROM T ORDER BY ID) AS S");
        Walk(p, type, "flag", "SELECT ID FROM (SELECT ID, Fl FROM T) AS Q WHERE Fl = True");
        Walk(p, type, "empty", plain + " WHERE ID < 0", steps: -1);
    }

    private static void Literal(P p, int type)
    {
        Walk(p, type, "literal", "SELECT 1 AS X", steps: 0);
        Walk(p, type, "count", "SELECT Count(*) AS C", steps: 0);
        Walk(p, type, "sum", "SELECT Sum(1) AS Total", steps: 0);
    }

    private static void Walk(P p, int type, string label, string sql, int steps = 2)
    {
        string rs = label + type;
        void Position() => p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition")
            .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
        void Step(string move)
        {
            p.Call(rs, move);
            Position();
        }
        p.OpenRs(rs, "db", sql, type);
        Position();
        if (steps >= 0)
        {
            for (int i = 0; i < steps; i++)
                Step("MoveNext");
            Step("MoveFirst");
            Step("MovePrevious");
            Step("MoveFirst");
            Step("MoveLast");
            Step("MoveNext");
            Step("MoveFirst");
        }
        p.Call(rs, "Close").Release(rs);
    }
}
