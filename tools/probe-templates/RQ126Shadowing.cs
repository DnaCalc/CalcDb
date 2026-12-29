namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Distinguish a declared parameter
/// from the same-named indexed field by row membership and order.</summary>
public sealed class RQ126Shadowing : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = format == "accdb" ? "r-par-1-order" : "r-par-1-order-mdb";
            yield return new Probe("r-q126-dynaset-ranges", "shadow-" + format,
                ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Declare k and t matching indexed field names. Compare parameter-only conditions with qualified fields, reversed operands and explicit ranges.", p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb();
                    Sample(p, "OT3", "pk", "k", "Long", "1", A.I4(1), A.I4(0), A.I4(2));
                    Sample(p, "OGI", "id", "t", "Text", "'a'", A.Str("a"), A.Str("0"), A.Str("b"));
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", fixture)] };
        }
    }

    private static void Sample(P p, string table, string id, string field, string type, string literal,
        Arg yes, Arg no, Arg interior)
    {
        string source = $"SELECT {id} FROM {table}";
        string column = $"{table}.{field}";
        p.OpenRs("storage", "db", source, Dao.OpenSnapshot);
        Finish("storage");
        p.OpenRs("plain", "db", source, Dao.OpenDynaset);
        Finish("plain");
        p.OpenRs("range", "db", $"{source} WHERE {literal} <= {column}", Dao.OpenDynaset);
        Finish("range");

        Bound("trueParam", $"{literal} <= {field}", yes);
        Bound("falseParam", $"{literal} <= {field}", no);
        Bound("reverse", $"{field} >= {literal}", yes);
        Bound("qualified", $"{literal} <= {column}", no);
        Bound("right", $"{column} >= {field}", yes);
        Bound("left", $"{field} <= {column}", yes);
        Bound("inside", $"{column} >= {field}", interior);
        Bound("swapped", $"{field} <= {column}", interior);
        Bound("both", $"{literal} <= {column} AND {column} <= {field}", interior);

        void Bound(string rs, string test, Arg value)
        {
            p.CallBind("qd", "db", "CreateQueryDef", A.Str(""), A.Str($"PARAMETERS {field} {type}; {source} WHERE {test}"))
                .GetBind("ps", "qd", "Parameters").Item("pm", "ps", A.Str(field)).Put("pm", "Value", value)
                .Release("pm").Release("ps").CallBind(rs, "qd", "OpenRecordset", A.I4(Dao.OpenDynaset));
            Finish(rs);
            p.Release("qd");
        }

        void Finish(string rs) => p.Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
    }
}
