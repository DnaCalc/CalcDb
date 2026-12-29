namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Wave 162, 200 and 201 boundary queries on fresh ACE
/// replays of the original R92 Groups setup and R109 ha0/hm0 setup. Each new fixture
/// has its own capture hash. The historical SQL and inserted rows are unchanged.</summary>
public sealed class RQ118SummaryControls : ICard
{
    private const string Card = "r-q118-dao-summary";

    public IEnumerable<Probe> Probes()
    {
        yield return DaoCountControl.Read(Card, "r92-groups-mdb", "r-q118-r92-groups-mdb",
            "Wave 162. Observe multi-column DISTINCT, grouped Count and TOP on the R92 twelve-row MDB Groups heap.",
            ("pair", "SELECT DISTINCT Code, [Group] FROM Groups"),
            ("grouped", "SELECT [Group], Count(*) AS C FROM Groups GROUP BY [Group] ORDER BY [Group]"),
            ("top", "SELECT TOP 2 Code FROM Groups ORDER BY Code"));

        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return DaoCountControl.Read(Card, "r109-summary-" + format, "r-q118-r109-matrix-" + format,
                "Waves 200 and 201. Vary TOP on R109's three Tag groups, then compare TOP on the underlying table.",
                ("all", "SELECT Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag"),
                ("percent", "SELECT TOP 50 PERCENT Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag"),
                ("limit", "SELECT TOP 3 Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag"),
                ("plain", "SELECT TOP 2 ID, V FROM T ORDER BY ID"));
        }
    }
}

/// <summary>Repeat the DAO open, MoveNext and MoveLast observations used in Wave 201,
/// then observe EOF and the return to the first row. All controls have at least two rows.</summary>
internal static class DaoCountControl
{
    internal static Probe Read(string card, string name, string fixture, string description, params (string Label, string Sql)[] queries) =>
        new(card, name, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            {
                foreach ((string label, string sql) in queries)
                {
                    string rs = label + type;
                    p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount")
                        .Call(rs, "MoveNext").Get(rs, "RecordCount")
                        .Call(rs, "MoveLast").Get(rs, "RecordCount")
                        .Call(rs, "MoveNext").Get(rs, "RecordCount").Get(rs, "EOF")
                        .Call(rs, "MoveFirst").Get(rs, "RecordCount")
                        .Call(rs, "Close").Release(rs);
                }
            }
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };
}
