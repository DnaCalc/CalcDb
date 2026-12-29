namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS. In a partially populated predicate
/// subquery, test each setter on its own cursor after the second row.</summary>
public sealed class RQ125PredicateSetters : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("setters-" + format, format,
                "Repeat predicate IN through the second row. Set AbsolutePosition to 4 or PercentPosition to 50 and check the current ID, population and next step.",
                (p, type) => Pair(p, type, "inList", "SELECT ID FROM Items WHERE Cat IN (SELECT Cat FROM Cats)"));
            yield return Read("setters-related-" + format, format,
                "Repeat the IN position assignments on EXISTS, NOT EXISTS and scalar threshold predicates with two or three matches.",
                Related);
            yield return Read("setters-frontier-" + format, format,
                "Repeat IN on a fresh second row for each position. Compare zero, current, populated frontier and percentage assignments.", Frontier);
        }
    }

    private static Probe Read(string name, string format, string description, Action<P, int> run) =>
        new("r-q125-dao-subqueries", name, ["R-CURSOR-1", "CUR-POS", "CUR-POP", "SQL-SUB-04", "R-ERR-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", "r-q53-data-" + format)] };

    private static void Related(P p, int type)
    {
        const string cats = "SELECT Cid FROM Cats WHERE ";
        const string exists = "EXISTS (SELECT 1 FROM Items WHERE Items.Cat = Cats.Cat)";
        const string items = "SELECT ID FROM Items WHERE N > (SELECT Threshold FROM Cats WHERE ";
        Pair(p, type, "exists", cats + exists);
        Pair(p, type, "negated", cats + "NOT " + exists);
        Pair(p, type, "threshold", items + "Cat = 'B')");
        Pair(p, type, "related", items + "Cats.Cat = Items.Cat)");
    }

    private static void Frontier(P p, int type)
    {
        const string sql = "SELECT ID FROM Items WHERE Cat IN (SELECT Cat FROM Cats)";
        foreach (bool absolute in new[] { true, false })
        foreach (int target in absolute ? new[] { 0, 1, 2 } : new[] { 0, 25, 75, 100 })
        {
            string rs = (absolute ? "abs" : "pct") + target + "t" + type;
            void Position() => p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition")
                .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF").Get(rs, "Collect", A.I4(0));
            p.OpenRs(rs, "db", sql, type).Call(rs, "MoveNext");
            Position();
            p.Put(rs, absolute ? "AbsolutePosition" : "PercentPosition", A.I4(target));
            Position();
            p.Call(rs, "MoveNext");
            Position();
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Pair(P p, int type, string name, string sql)
    {
        foreach (bool absolute in new[] { true, false })
        {
            string rs = name + (absolute ? "Abs" : "Pct") + type;
            void Position() => p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition")
                .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");

            p.OpenRs(rs, "db", sql, type);
            Position();
            p.Call(rs, "MoveNext");
            Position();
            p.Get(rs, "Collect", A.I4(0));
            if (absolute)
                p.Put(rs, "AbsolutePosition", A.I4(4));
            else
                p.Put(rs, "PercentPosition", A.I4(50));
            p.Errors();
            Position();
            p.Get(rs, "Collect", A.I4(0)).Call(rs, "MoveNext");
            Position();
            p.Call(rs, "MoveLast");
            Position();
            p.Call(rs, "Close").Release(rs);
        }
    }
}
