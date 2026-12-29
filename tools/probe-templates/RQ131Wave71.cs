namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS, ERR-BIND. Reproduce Wave71's
/// conversion and forward-only calls, then isolate negative Single
/// percentages over a known population of five records.</summary>
public sealed class RQ131Wave71 : ICard
{
    private const string Abs = "AbsolutePosition";
    private const string Pct = "PercentPosition";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("wave71-" + format, "r-q131-five-" + format,
                "Wave71ComSeriousBugsTests five-row T. Keep the same ordered dynaset, named dynaset and forward-only call order.", Wave71);
            yield return Read("negative-" + format, "r-q122-ado-fixtures-trc-" + format,
                "Five-row TRc. Compare negative Single percentages giving zero or a small negative ordinal and adjacent values at a signed 32-bit wrap.", Negative);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q131-dao-position-setters", name, ["R-CURSOR-1", "CUR-POS", "CUR-POP", "R-DAO-1", "R-ERR-1", "ERR-BIND"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: false);
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Wave71(P p)
    {
        foreach (string source in new[] { "SELECT ID, Name FROM T ORDER BY ID", "T" })
        {
            p.OpenRs("rs", "db", source, Dao.OpenDynaset);
            foreach (Arg bad in new[] { A.Null, A.Str("abc") })
                p.Put("rs", Abs, bad).Put("rs", Pct, bad);
            p.Put("rs", Abs, A.R8(1e20)).Call("rs", "MoveLast").Put("rs", Abs, A.Empty)
                .Get("rs", Abs).Call("rs", "Close").Release("rs");
        }
        p.OpenRs("fwd", "db", "SELECT ID FROM T", Dao.OpenForwardOnly)
            .Put("fwd", Pct, A.R8(0)).Call("fwd", "Close").Release("fwd")
            .CallBind("opt", "db", "OpenRecordset", A.Str("SELECT ID FROM T"), A.I4(Dao.OpenDynaset), A.I4(256))
            .Put("opt", Pct, A.R8(0)).Call("opt", "Close").Release("opt");
    }

    private static void Negative(P p)
    {
        const float wrap = -20f * 4294967296f;
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (string source in new[] { "SELECT ID, V FROM TRc ORDER BY ID", "TRc" })
        {
            p.OpenRs("rs", "db", source, type).Call("rs", "MoveLast").Get("rs", "RecordCount");
            foreach (float percent in new[]
            {
                -1f, -19f, -20f, -40f, wrap / 2, float.BitIncrement(wrap), wrap, float.BitDecrement(wrap), 2 * wrap, -1e20f,
            })
                p.Put("rs", Abs, A.I4(2)).Put("rs", Pct, A.R4(percent))
                    .Get("rs", "Collect", A.I4(0)).Get("rs", Abs).Get("rs", Pct);
            p.Call("rs", "Close").Release("rs");
        }
    }
}
