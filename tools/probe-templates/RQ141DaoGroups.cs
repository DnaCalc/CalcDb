namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Extend the Q118 walk to multiple and
/// computed grouping keys. Hold the grouping constant when varying HAVING.</summary>
public sealed class RQ141DaoGroups : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string small = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return Read("pairs-" + format, small,
                "Two keys, with or without a unique column. Vary their order in ORDER BY.",
                ("T", "N, ID"), ("T", "ID, N"), ("T", "N, S"));
            yield return Read("expression-" + format, small,
                "Compare a bare key, an offset, a text key and arithmetic over two columns.",
                ("T", "N"), ("T", "N + 1"), ("T", "S"), ("T", "ID + N"));
            yield return Read("having-" + format, small,
                "Compare HAVING on a key to the same comparison in WHERE and a predicate on Count or Sum.", Having);
            yield return Read("aggregates-" + format, small,
                "Vary the aggregate, hide the key and group without a projected aggregate.", Aggregates);
            yield return Read("controls-" + format, small,
                "Reproduce SelectPopulationTests grouping controls, changing a key criterion to a function and suppressing duplicate counts.",
                (p, type) =>
                {
                    RQ118DaoSummary.Observe(p, type, "key", "SELECT N, Count(*) AS C FROM T GROUP BY N HAVING N > 1 ORDER BY N");
                    RQ118DaoSummary.Observe(p, type, "absolute", "SELECT N, Count(*) AS C FROM T GROUP BY N HAVING Abs(N) > 1");
                    RQ118DaoSummary.Observe(p, type, "counts", "SELECT DISTINCT Count(*) AS C FROM T GROUP BY N ORDER BY Count(*)");
                });
            yield return Read("windows-" + format, "r-q116-tbo-" + format,
                "Move past 500 in arithmetic groups with a plain projection, TOP or HAVING.", Windows);
        }
    }

    private static Probe Read(string name, string fixture, string description, params (string Source, string Key)[] keys) =>
        Read(name, fixture, description, (p, type) =>
        {
            int i = 0;
            foreach (var (source, key) in keys)
            {
                string sql = $"SELECT {key}, Count(*) AS C FROM {source} GROUP BY {key}";
                foreach (string tail in new[] { "", $" ORDER BY {key}", $" ORDER BY {key} DESC", " HAVING Count(*) > 0" })
                    RQ118DaoSummary.Observe(p, type, $"keys{i++}_", sql + tail);
                RQ118DaoSummary.Observe(p, type, $"top{i++}_",
                    $"SELECT TOP 3 {key}, Count(*) AS C FROM {source} GROUP BY {key} ORDER BY {key}");
            }
            if (keys.Length > 1 && keys[0].Key == "N, ID")
                RQ118DaoSummary.Observe(p, type, "reversed", "SELECT N, ID, Count(*) AS C FROM T GROUP BY N, ID ORDER BY ID, N");
        });

    private static Probe Read(string name, string fixture, string description, Action<P, int> run) =>
        new("r-q141-dao-groups", name, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Having(P p, int type)
    {
        const string sql = "SELECT N, Count(*) AS C FROM T";
        int i = 0;
        foreach (string predicate in new[] { "N >= 0", "N IS NOT NULL", "Count(*) > 0", "Sum(ID) > 0" })
        foreach (string order in new[] { "", " ORDER BY N" })
        {
            RQ118DaoSummary.Observe(p, type, $"having{i}_", sql + " GROUP BY N HAVING " + predicate + order);
            if (predicate.StartsWith('N'))
                RQ118DaoSummary.Observe(p, type, $"where{i}_", sql + " WHERE " + predicate + " GROUP BY N" + order);
            i++;
        }
        RQ118DaoSummary.Observe(p, type, "empty", sql + " GROUP BY N HAVING N < -999", empty: true);
    }

    private static void Aggregates(P p, int type)
    {
        int i = 0;
        foreach (string projection in new[] { "N", "Count(*) AS C", "N, Count(S) AS C", "N, Sum(ID) AS Total",
            "N, Avg(ID) AS MeanID", "N, Min(ID) AS Lo, Max(ID) AS Hi", "N, Sum(ID + 1) AS Total" })
        foreach (string order in new[] { "", " ORDER BY N" })
            RQ118DaoSummary.Observe(p, type, $"agg{i++}_", "SELECT " + projection + " FROM T GROUP BY N" + order);
    }

    private static void Windows(P p, int type)
    {
        foreach ((string name, string start, string tail) in new[] { ("all", "", ""), ("limit", " TOP 1200", ""),
            ("having", "", " HAVING Count(*) > 0"), ("key", "", " HAVING X + 1 > 0") })
        {
            string sql = "SELECT" + start + " X + 1 AS Y, Count(*) AS C FROM Seq GROUP BY X + 1" + tail;
            RQ118DaoSummary.Observe(p, type, name, sql, large: true);
            RQ118DaoSummary.Observe(p, type, name + "Order", sql + " ORDER BY X + 1", large: true);
        }
    }
}
