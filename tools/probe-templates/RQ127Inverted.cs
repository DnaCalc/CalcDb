namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Compare tied and mixed-direction
/// indexes, nullable components, and swapped or parameterized OT4 ranges.</summary>
public sealed class RQ127Inverted : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = "r-q127-inverted-" + format;
            string par = format == "accdb" ? "r-par-1-order" : "r-par-1-order-mdb";
            yield return Read("inverted-" + format, fixture,
                "Compare equal-distinct-count competitors with inverted index names in both creation orders. Then vary the pair's trailing direction.", p =>
                {
                    RQ127RepeatedPairs.Scan(p, "InvertPair");
                    RQ127RepeatedPairs.Scan(p, "InvertSingle");
                    RQ127RepeatedPairs.Scan(p, "MixAsc");
                });
            yield return Read("nullable-" + format, fixture,
                "Read a nonunique (A,B) index with each component Null independently and together.", p =>
                {
                    RQ127RepeatedPairs.Scan(p, "WithNulls");
                    const string sql = "SELECT ID FROM WithNulls WHERE ";
                    Rows(p, "nullA", sql + "A IS NULL");
                    Rows(p, "nullB", sql + "B IS NULL");
                    Rows(p, "knownA", sql + "A IS NOT NULL");
                    Rows(p, "knownB", sql + "B IS NOT NULL");
                    Rows(p, "prefixNull", sql + "A = 1 AND B IS NULL");
                });
            yield return Read("ot4-bounds-" + format, par,
                "Compare k >= 1, 1 <= k and both parameter equivalents over OT4 (k, ins DESC).", p =>
                {
                    const string sql = "SELECT pk FROM OT4 WHERE ";
                    Rows(p, "storage", sql + "k >= 1", Dao.OpenSnapshot);
                    Rows(p, "range", sql + "k >= 1");
                    Rows(p, "reverse", sql + "1 <= k");
                    foreach (string test in new[] { "k >= p", "p <= k" })
                    {
                        p.CallBind("qd", "db", "CreateQueryDef", A.Str(""), A.Str("PARAMETERS p Long; " + sql + test))
                            .GetBind("ps", "qd", "Parameters").Item("pm", "ps", A.Str("p"))
                            .Put("pm", "Value", A.I4(1)).Release("pm").Release("ps")
                            .CallBind("bound", "qd", "OpenRecordset", A.I4(Dao.OpenDynaset));
                        Fetch(p, "bound");
                        p.Release("qd");
                    }
                });
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q127-dynaset-compound", name, ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-DAO-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Rows(P p, string rs, string sql, int type = Dao.OpenDynaset)
    {
        p.OpenRs(rs, "db", sql, type);
        Fetch(p, rs);
    }

    private static void Fetch(P p, string rs) =>
        p.Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
}
