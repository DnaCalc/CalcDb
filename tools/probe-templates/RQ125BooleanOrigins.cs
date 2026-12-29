namespace CalcDb.Probes.Cards;

/// <summary>R-SQL-1. Compare a Boolean used as a filter with one
/// projected as a calculated column and one exported by UNION.</summary>
public sealed class RQ125BooleanOrigins : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return new Probe("r-q125-dao-subqueries", "bool-origin-" + format,
                ["R-SQL-1", "SQL-SUB-03", "SQL-SUB-04", "R-DAO-1"],
                "Read a projected Boolean expression over a derived table and compare stored Boolean filters from an inline source and UNION.",
                p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb();
                    foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                    {
                        const string inline = " FROM (SELECT ID, Fl FROM T) AS Q";
                        const string union = " FROM (SELECT ID, Fl AS b FROM T WHERE ID <= 4 UNION SELECT ID, Fl AS b FROM T WHERE ID > 4) AS Q";
                        Rows(p, type, "inline", "SELECT ID" + inline + " WHERE Fl = True");
                        Rows(p, type, "projection", "SELECT ID, (Fl = True) AS MatchesFlag" + inline);
                        Rows(p, type, "reverse", "SELECT ID, (False <> Fl) AS MatchesFlag" + inline);
                        Rows(p, type, "union", "SELECT ID, b" + union + " WHERE b = True");
                        Rows(p, type, "other", "SELECT ID, b" + union + " WHERE b <> True");
                    }
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", cursor)] };
        }
    }

    private static void Rows(P p, int type, string name, string sql)
    {
        foreach (bool ordered in new[] { false, true })
        {
            string rs = name + (ordered ? "Order" : "") + type;
            p.OpenRs(rs, "db", sql + (ordered ? " ORDER BY ID" : ""), type)
                .Call(rs, "GetRows", A.I4(20)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
        }
    }
}
