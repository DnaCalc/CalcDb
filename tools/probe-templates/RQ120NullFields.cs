namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-PROV. Isolate projection order, getter order and
/// expression shape when IIf has two Null arms. The caller never reads Value.</summary>
public sealed class RQ120NullFields : ICard
{
    private const string NullIif = "IIf(True, Null, Null) AS Unrec";
    private const string Test = "ID, N + 1 AS A1, CInt(1) AS A5, " + NullIif;
    private const string From = " FROM T WHERE ID = 1";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return Read("null-position-" + format, fixture,
                "Start a fresh worker with the two-Null IIf alone. Move it after different fields and scalar expressions. Inspect its metadata first.", Position);
            yield return Read("null-access-" + format, fixture,
                "Start a fresh worker with the four-column projection. Vary Item order, getter order and preceding query on the same database.", Access);
            yield return Read("null-expression-" + format, fixture,
                "Compare Null literals, Null operators and field- or constant-conditioned IIf expressions in the same projection position.", Expression);
            yield return Read("null-constants-" + format, fixture,
                "Distinguish constant expressions from literals and row-dependent expressions preceding a two-Null IIf.", Constants);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P, int> run) =>
        new("r-q120-dao-field-info", name, ["R-CURSOR-1", "CUR-PROV", "R-DAO-1", "DAO-PROP", "DAO-META"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: false);
            run(p, Dao.OpenSnapshot);
            run(p, Dao.OpenDynaset);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Position(P p, int type)
    {
        Observe(p, type, "alone", NullIif, [0]);
        Observe(p, type, "first", NullIif + ", CInt(1) AS A5", [0, 1]);
        foreach ((string label, string prefix) in new[]
        {
            ("key", "ID"), ("text", "S"), ("date", "D"), ("flag", "Fl"),
            ("integer", "CInt(1) AS A5"), ("number", "N + 1 AS A1"), ("double", "CDbl(N) AS A2"),
            ("literal", "Null AS A"), ("string", "S & 'x' AS A3"),
        })
            Observe(p, type, label, prefix + ", " + NullIif, [1, 0]);
        Observe(p, type, "again", NullIif, [0]);
    }

    private static void Access(P p, int type)
    {
        Observe(p, type, "target", Test, [3, 2, 1, 0, 3]);
        Observe(p, type, "normal", Test, [0, 1, 2, 3]);
        Observe(p, type, "reverse", Test, [3, 0, 3, 2, 3], reverse: true);
        Observe(p, type, "afterNull", "Null AS A, IIf(True, Null, Null) AS B", [1, 0, 1], reverse: true);
        Observe(p, type, "swapped", "ID, CInt(1) AS A5, N + 1 AS A1, " + NullIif, [3, 1, 3, 2, 3]);
        Observe(p, type, "afterText", "S & 'x' AS Txt", [0]);
        Observe(p, type, "alone", NullIif, [0], reverse: true);
    }

    private static void Expression(P p, int type)
    {
        foreach ((string label, string expression) in new[]
        {
            ("literal", "Null"), ("op", "1 + Null"), ("fieldOp", "N + Null"),
            ("both", "IIf(True, Null, Null)"), ("negative", "IIf(False, Null, Null)"),
            ("condition", "IIf(ID = 1, Null, Null)"), ("left", "IIf(True, Null, N)"),
            ("right", "IIf(False, N, Null)"),
        })
            Observe(p, type, label, "CInt(1) AS A5, " + expression + " AS X", [0, 1]);
    }

    private static void Constants(P p, int type)
    {
        foreach ((string label, string expression) in new[]
        {
            ("literal", "7"), ("literalText", "'abc'"), ("literalDate", "#1/1/2020#"),
            ("integer", "CInt(N)"), ("double", "CDbl(1)"), ("currency", "CCur(1)"),
            ("long", "CLng(1)"), ("string", "CStr(1)"), ("sum", "1 + 2"),
        })
            Observe(p, type, label, expression + " AS A, " + NullIif, [0, 1]);
        Observe(p, type, "two", "CInt(1) AS A, CDbl(1) AS B, " + NullIif, [0, 1, 2]);
        Observe(p, type, "swapped", "CDbl(1) AS B, CInt(1) AS A, " + NullIif, [0, 1, 2]);
        Observe(p, type, "trailingKey", "CInt(1) AS A, " + NullIif + ", ID", [0, 1, 2]);
    }

    private static void Observe(P p, int type, string name, string projection, int[] ordinals, bool reverse = false)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", "SELECT " + projection + From, type)
            .GetBind("fields", rs, "Fields").Get("fields", "Count");
        foreach (int i in ordinals)
        {
            p.Item("field", "fields", A.I4(i));
            if (reverse)
                p.Get("field", "Attributes").Get("field", "Size").Get("field", "Type").Get("field", "Name");
            else
                p.Get("field", "Name").Get("field", "Type").Get("field", "Size").Get("field", "Attributes");
            p.Get("field", "DataUpdatable").Get("field", "Required")
                .Get("field", "SourceTable").Get("field", "SourceField").Release("field");
        }
        p.Release("fields").Call(rs, "Close").Release(rs);
    }
}
