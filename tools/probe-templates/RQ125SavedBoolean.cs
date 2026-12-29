namespace CalcDb.Probes.Cards;

/// <summary>R-SQL-1. Compare a saved Boolean projection with the same
/// inline source on the private copy of the Q125 cursor fixture.</summary>
public sealed class RQ125SavedBoolean : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return new Probe("r-q125-saved-boolean", "saved-" + format,
                ["R-SQL-1", "SQL-SUB-03", "SQL-SUB-04", "R-DAO-1", "R-CAT-1"],
                "Create one saved source returning ID and Fl. Reopen read-only and compare exact IDs with the inline form. Keep catalog and data pages around QueryDef creation.",
                Saved) { Fixtures = [("main", cursor)] };
        }
    }

    private static void Saved(P p)
    {
        const string sql = "SELECT ID, Fl FROM T";
        p.Files("before").Create().Modules("after-create");
        Pages("input");
        p.OpenDb(readOnly: false);
        Pages("opened");
        p.CallBind("query", "db", "CreateQueryDef", A.Str("QFlags"), A.Str(sql));
        Pages("created");
        p.Call("query", "Close").Release("query").Call("db", "Close").Release("db");
        Pages("closed");
        p.OpenDb(readOnly: true);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (bool ordered in new[] { false, true })
        foreach (bool saved in new[] { false, true })
        {
            string rs = (saved ? "saved" : "inline") + (ordered ? "Order" : "") + type;
            string source = saved ? "QFlags" : "(" + sql + ") AS Q";
            string filter = $"SELECT ID FROM {source} WHERE Fl = True" + (ordered ? " ORDER BY ID" : "");
            p.OpenRs(rs, "db", filter, type).Call(rs, "GetRows", A.I4(20))
                .Get(rs, "EOF").Call(rs, "Close").Release(rs);
        }
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("final");
        p.Files("after", true).Modules("end");

        void Pages(string label) =>
            p.FilePages(label).NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
                .NativeRead("pages", 0, 1048576, keep: true).NativeClose("pages");
    }
}
