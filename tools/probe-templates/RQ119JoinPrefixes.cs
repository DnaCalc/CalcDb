namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-BULK, R-SQL-3 SQL-TOP. Compare complete unordered
/// results with the identities kept by TOP and TOP PERCENT, independently of counts.</summary>
public sealed class RQ119JoinPrefixes : ICard
{
    private const string TextJoin = " FROM Holdings INNER JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code";
    private const string Value = " Holdings.RandValue";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string small = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return Read("top-pairs-" + format, small,
                "Record both row identities across unordered inner and outer joins. Compare whole results with TOP and TOP PERCENT, including grouped counts.", Pairs);
            yield return Read("text-input-" + format, "r-q116-repeat-" + format,
                "Compare the complete unordered two-column join to the two input scans. Vary the preserved side.", Input);
            yield return Read("top-text-" + format, "r-q116-repeat-" + format,
                "Compare all joined Currency identities with the TOP 600 and TOP 60 PERCENT prefixes without ordering. Repeat TOP 600 after grouping.", Prefixes);
            yield return Read("top-projection-" + format, "r-q116-repeat-" + format,
                "Compare TOP prefixes with the two-column text-input INNER JOIN. Vary which side projects the matching code.", Projection);
        }
        foreach (string fixture in new[] { "many-accdb", "bulk-accdb", "tbo-accdb", "tbo-mdb" })
        {
            yield return Read("top-size-" + fixture, "r-q116-" + fixture,
                "Sample 24 identities per input and unordered INNER JOIN. Compare prefixes across table sizes, key repetition, projection and TOP.", Sample);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q119-dao-join-counts", name, ["R-CURSOR-1", "CUR-BULK", "R-DAO-1", "R-SQL-3", "SQL-TOP", "PAR-ORDER"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Pairs(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            foreach ((string name, string join) in new[]
            {
                ("inner", " FROM PA INNER JOIN CH ON PA.ID = CH.PID"),
                ("left", " FROM PA LEFT JOIN CH ON PA.ID = CH.PID"),
                ("right", " FROM PA RIGHT JOIN CH ON PA.ID = CH.PID"),
                ("reversed", " FROM CH RIGHT JOIN PA ON PA.ID = CH.PID"),
            })
            {
                string pair = " PA.ID AS PAID, CH.ID AS CHID" + join;
                Rows(p, type, name, "SELECT" + pair, 4, 2);
                Rows(p, type, name + "Two", "SELECT TOP 2" + pair, 4, 2);
                Rows(p, type, name + "Three", "SELECT TOP 3" + pair, 4, 2);
                Rows(p, type, name + "Pct", "SELECT TOP 75 PERCENT" + pair, 4, 2);
                string grouped = " PA.ID, Count(CH.ID) AS C" + join + " GROUP BY PA.ID";
                Rows(p, type, name + "Groups", "SELECT" + grouped, 3, 2);
                Rows(p, type, name + "GroupTop", "SELECT TOP 1" + grouped, 3, 2);
                Rows(p, type, name + "GroupPct", "SELECT TOP 50 PERCENT" + grouped, 3, 2);
            }
        }
    }

    private static void Input(P p)
    {
        Rows(p, Dao.OpenSnapshot, "holdings", "SELECT RandValue, ShareholderCode FROM Holdings", 1000, 2);
        Rows(p, Dao.OpenSnapshot, "holders", "SELECT Code FROM Shareholders", 1000, 1);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            const string pair = Value + ", Shareholders.Code";
            Rows(p, type, "inner", "SELECT" + pair + TextJoin, 1000, 2);
            Rows(p, type, "left", "SELECT" + pair + " FROM Holdings LEFT JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code", 1000, 2);
            Rows(p, type, "right", "SELECT" + pair + " FROM Shareholders RIGHT JOIN Holdings ON Holdings.ShareholderCode = Shareholders.Code", 1000, 2);
        }
    }

    private static void Prefixes(P p)
    {
        const string grouped = Value + ", Count(*) AS C" + TextJoin + " GROUP BY" + Value;
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Rows(p, type, "all", "SELECT" + Value + TextJoin, 1000, 1);
            Rows(p, type, "top", "SELECT TOP 600" + Value + TextJoin, 600, 1);
            Rows(p, type, "percent", "SELECT TOP 60 PERCENT" + Value + TextJoin, 600, 1);
            Rows(p, type, "groups", "SELECT" + grouped, 1000, 2);
            Rows(p, type, "groupTop", "SELECT TOP 600" + grouped, 600, 2);
        }
    }

    private static void Projection(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            const string pair = Value + ", Shareholders.Code" + TextJoin;
            Rows(p, type, "topPair", "SELECT TOP 600" + pair, 600, 2);
            Rows(p, type, "percentPair", "SELECT TOP 60 PERCENT" + pair, 600, 2);
            Rows(p, type, "leftCode", "SELECT" + Value + ", Holdings.ShareholderCode" + TextJoin, 1000, 2);
        }
    }

    private static void Sample(P p)
    {
        Rows(p, Dao.OpenSnapshot, "holdings", "SELECT RandValue, ShareholderCode FROM Holdings", 24, 2);
        Rows(p, Dao.OpenSnapshot, "holders", "SELECT Code FROM Shareholders", 24, 1);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            foreach ((string name, string modifier) in new[] { ("plain", ""), ("top", " TOP 600"), ("percent", " TOP 60 PERCENT") })
            {
                string select = "SELECT" + modifier + Value;
                Rows(p, type, name, select + TextJoin, 24, 1);
                Rows(p, type, name + "Pair", select + ", Shareholders.Code" + TextJoin, 24, 2);
            }
            Rows(p, type, "leftCode", "SELECT" + Value + ", Holdings.ShareholderCode" + TextJoin, 24, 2);
        }
    }

    // Keep each SAFEARRAY within the 24 elements displayed by calcdb-oracle show.
    private static void Rows(P p, int type, string name, string sql, int rows, int columns)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type);
        int block = 24 / columns;
        for (int left = rows; left > 0; left -= block)
            p.Call(rs, "GetRows", A.I4(Math.Min(left, block)));
        p.Get(rs, "EOF").Call(rs, "Close").Release(rs);
    }
}
