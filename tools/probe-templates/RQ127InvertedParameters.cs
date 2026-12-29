namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Compare equivalent Long ranges with
/// one bound, two strict bounds, BETWEEN and a QueryDef parameter.</summary>
public sealed class RQ127InvertedParameters : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        foreach (bool tail in new[] { false, true })
            yield return new Probe("r-q127-dynaset-compound", (tail ? "inverted-tail-" : "inverted-parameters-") + format,
                ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                tail ? "Compare an OR of two prefix values with a prefix fixed before a literal or parameter tail range."
                    : "Compare Long range spellings on competing mixed indexes, on competitors with tied distinct counts and on a nullable compound key.", p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb();
                    foreach (string table in new[] { "MixAsc", "InvertPair", "WithNulls" })
                    {
                        string sql = $"SELECT ID FROM {table} WHERE ";
                        if (tail)
                        {
                            Literal("Either", "A = 1 OR A = 2");
                            Literal("Tail", "A = 1 AND B >= 10");
                            Bound("ParamTail", "A = 1 AND B >= p", 10);
                            continue;
                        }
                        Literal("Literal", "A >= 1");
                        Literal("Between", "A BETWEEN 1 AND 3");
                        Literal("Strict", "A > 0 AND A < 4");
                        Bound("Parameter", "A >= p");
                        Bound("Range", "A BETWEEN p AND 3");
                        Bound("Both", "A >= p AND A < 4");

                        void Literal(string label, string test)
                        {
                            p.OpenRs(table + label, "db", sql + test, Dao.OpenDynaset);
                            Fetch(table + label);
                        }

                        void Bound(string label, string test, int value = 1)
                        {
                            p.CallBind("qd", "db", "CreateQueryDef", A.Str(""), A.Str("PARAMETERS p Long; " + sql + test))
                                .GetBind("ps", "qd", "Parameters").Item("pm", "ps", A.Str("p"))
                                .Put("pm", "Value", A.I4(value)).Release("pm").Release("ps")
                                .CallBind(table + label, "qd", "OpenRecordset", A.I4(Dao.OpenDynaset));
                            Fetch(table + label);
                            p.Release("qd");
                        }
                    }
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");

                    void Fetch(string rs) =>
                        p.Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
                }) { Fixtures = [("main", "r-q127-inverted-" + format)] };
    }
}
