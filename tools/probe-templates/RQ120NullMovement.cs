namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-PROV. Retain the same Field reference through EOF and back.</summary>
public sealed class RQ120NullMovement : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return new Probe("r-q120-dao-field-info", "null-move-" + format,
                ["R-CURSOR-1", "CUR-PROV", "R-DAO-1", "DAO-PROP", "DAO-META"],
                "Compare the same IIf Field at open, at EOF and after MoveFirst. Contrast the null-access target with a single field.", p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb(readOnly: false);
                    foreach (int type in new[] { Dao.OpenSnapshot, Dao.OpenDynaset })
                    {
                        Observe(p, type, "target", "ID, N + 1 AS A1, CInt(1) AS A5, ", 3);
                        Observe(p, type, "alone", "", 0);
                    }
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", fixture)] };
        }
    }

    private static void Observe(P p, int type, string name, string prefix, int ordinal)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", "SELECT " + prefix + "IIf(True, Null, Null) AS Unrec FROM T WHERE ID = 1", type)
            .GetBind("fields", rs, "Fields").Item("field", "fields", A.I4(ordinal));
        Read(p, rs);
        p.Call(rs, "MoveNext");
        Read(p, rs);
        p.Call(rs, "MoveFirst");
        Read(p, rs);
        p.Release("field").Release("fields").Call(rs, "Close").Release(rs);
    }

    private static void Read(P p, string rs) =>
        p.Get(rs, "EOF").Get("field", "Type").Get("field", "Size").Get("field", "Attributes");
}
