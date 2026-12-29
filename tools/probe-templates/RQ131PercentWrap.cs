namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS. A 10,000-row result lets the low
/// bits of a large percentage target land at distinct valid positions.</summary>
public sealed class RQ131PercentWrap : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q131-dao-position-setters", "wrap-" + format,
                ["R-CURSOR-1", "CUR-POS", "CUR-POP", "R-DAO-1", "R-ERR-1"],
                "Compare adjacent Single percentages whose computed row ordinals are near 2^32. Vary the sign and cross the result size.",
                p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb();
                    foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                    {
                        Walk(p, type, "named", "Seq");
                        Walk(p, type, "ordered", "SELECT X FROM Seq ORDER BY X");
                    }
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", "r-q116-repeat-" + format)] };
    }

    private static void Walk(P p, int type, string label, string sql)
    {
        string rs = label + type;
        p.OpenRs(rs, "db", sql, type).Call(rs, "MoveLast").Get(rs, "RecordCount");
        foreach (int percent in new[] { 42949668, 42949672, 42949676, 42949680, 42949684, 42949696, 42949768, 42949772, 42949776, -42949668 })
            p.Put(rs, "PercentPosition", A.R4(percent)).Get(rs, "AbsolutePosition")
                .Get(rs, "PercentPosition").Get(rs, "Collect", A.I4(0));
        p.Call(rs, "Close").Release(rs);
    }
}
