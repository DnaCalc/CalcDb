namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-BULK, R-SQL-3 SQL-TOP. Compare the late and final
/// joined identities as well as the initial rows recorded by RQ119JoinPrefixes.</summary>
public sealed class RQ119TextBoundaries : ICard
{
    private const string Join = " FROM Holdings INNER JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code";

    public IEnumerable<Probe> Probes()
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            yield return Read("text-full-" + type + "-bulk-accdb", "bulk-accdb",
                "Read all 10000 rows and both TOP prefixes for one and two projected fields on the repeated-key join.", p =>
                {
                    foreach (bool pair in new[] { false, true })
                    {
                        string suffix = pair ? "Pair" : "Value";
                        ReadAll(p, type, "all" + suffix, Select("", pair), 10000);
                        ReadAll(p, type, "top" + suffix, Select(" TOP 600", pair), 600);
                        ReadAll(p, type, "pct" + suffix, Select(" TOP 60 PERCENT", pair), 6000);
                    }
                });
        }
        foreach (string fixture in new[] { "tbo-accdb", "tbo-mdb", "bulk-accdb", "many-accdb", "repeat-accdb" })
        {
            int total = fixture is "many-accdb" or "repeat-accdb" ? 1000 : 10000;
            yield return Read("text-end-" + fixture, fixture,
                "Compare unordered rows at the TOP 600, TOP 60 PERCENT and whole-result boundaries. Vary short limits around 15 and 16.", p =>
                {
                    foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                        foreach (bool pair in new[] { false, true })
                            Boundaries(p, type, pair, total);
                });
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q119-dao-join-counts", name, ["R-CURSOR-1", "CUR-BULK", "R-DAO-1", "R-SQL-3", "SQL-TOP", "PAR-ORDER"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", "r-q116-" + fixture)] };

    private static string Select(string modifier, bool pair) =>
        "SELECT" + modifier + " Holdings.RandValue" + (pair ? ", Shareholders.Code" : "") + Join;

    private static void ReadAll(P p, int type, string name, string sql, int count)
    {
        p.OpenRs(name, "db", sql, type);
        for (int left = count; left > 0; left -= 1000)
            p.Call(name, "GetRows", A.I4(Math.Min(1000, left)));
        p.Get(name, "EOF").Call(name, "Close").Release(name);
    }

    private static void Boundaries(P p, int type, bool pair, int total)
    {
        int percent = total * 60 / 100;
        Window("plain", "", total);
        Window("plain600", "", 600);
        if (percent != 600)
        {
            Window("plainPct", "", percent);
            Window("plainOne", "", total / 100);
        }
        Window("top", " TOP 600", 600);
        Window("pct", " TOP 60 PERCENT", percent);
        Window("full", " TOP 100 PERCENT", total);
        Window("one", " TOP 1 PERCENT", total / 100);
        Window("fifteen", " TOP 15", 15);
        Window("sixteen", " TOP 16", 16);

        void Window(string label, string modifier, int end)
        {
            string rs = label + (pair ? "Pair" : "Value") + type;
            p.OpenRs(rs, "db", Select(modifier, pair), type);
            int count = Math.Min(end, 24);
            if (end > count)
                p.Call(rs, "Move", A.I4(end - count));
            // Keep the whole sample visible in calcdb-oracle show.
            if (pair && count > 12)
            {
                p.Call(rs, "GetRows", A.I4(12));
                count -= 12;
            }
            p.Call(rs, "GetRows", A.I4(count)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
        }
    }
}
