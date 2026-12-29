namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-BULK. Remove intervening position and
/// cell reads. ID 2 is deliberately filtered out before ID 3 fails.</summary>
public sealed class RQ136DirectRetry : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q136-dao-fetch-errors", "direct-" + format,
                ["R-CURSOR-1", "CUR-BULK", "CUR-POS", "R-DAO-1", "R-ERR-1", "R-EXPR-1", "EXPR-STAGE", "R-PAR-1", "PAR-ERROR"],
                "Start with a fresh error collection. Compare a failing projected cell, clean continuation and direct retries after a filtered-out row precedes a WHERE error.", p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb();
                    p.OpenRs("project", "db", "SELECT id, 1 / zf AS x FROM ER", Dao.OpenSnapshot).Errors()
                        .Call("project", "GetRows", A.I4(5)).Errors()
                        .Call("project", "GetRows", A.I4(1)).Errors()
                        .Call("project", "MoveNext").Call("project", "GetRows", A.I4(2)).Errors()
                        .Call("project", "Close").Release("project");
                    foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
                    {
                        foreach (string mode in new[] { "clean", "step", "bulk", "resume" })
                            Read(p, type, mode);
                    }
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", format == "accdb" ? "r-par-1-error" : "r-par-1-error-mdb")] };
    }

    private static void Read(P p, int type, string mode)
    {
        string rs = mode + type;
        const string sql = "SELECT id, zf FROM ER WHERE id <> 2";
        p.OpenRs(rs, "db", mode == "clean" ? sql : sql + " AND 1 / zf > 0", type);
        if (mode == "step")
            p.Call(rs, "MoveNext");
        else
            p.Call(rs, "GetRows", A.I4(1));
        if (mode == "resume")
            p.Call(rs, "MoveNext");
        p.Call(rs, "GetRows", A.I4(2)).Errors()
            .Get(rs, "BOF").Get(rs, "EOF").Get(rs, "RecordCount").Get(rs, "Collect", A.I4(0))
            .Call(rs, "Close").Release(rs);
    }
}
