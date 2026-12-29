namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP, PAR-ORDER. Compare full row identities on
/// unordered single-table dynasets. JRI and OT3 have descending identity in
/// storage, ascending primary key and a nonunique ascending index on k.</summary>
public sealed class RQ126DynasetRanges : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string par = format == "accdb" ? "r-par-1-order" : "r-par-1-order-mdb";
            string xi = "r-q126-xi-" + format;
            yield return Read("xi-" + format, xi,
                "DynasetOrderTests. An ascending secondary index and no primary key. Compare OR, IN and parameter bounds with literal controls.", Xi);
            yield return Read("ot3-" + format, par,
                "DynasetOrderTests. Reverse operands, negate, swap conjuncts and BETWEEN endpoints, and compute a literal bound.", Ot3);
            yield return Read("or-" + format, par,
                "JRI nonunique and primary keys. Swap, repeat and reverse equality terms, then compare IN and mixed columns.", Equalities);
            yield return Read("bounds-" + format, par,
                "JRI. Compare strict and inclusive bounds, conjunct order, direction, negation and primary key.", Bounds);
            yield return Read("parameters-" + format, par,
                "Bind Long parameters on JRI. Vary key, direction, range endpoints, OR and IN. Compare an unindexed column.", Parameters);
            yield return Read("text-" + format, par,
                "OGI Text secondary index with case and accent variants. Compare literals and parameters for OR and ranges.", Text);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q126-dynaset-ranges", name, ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-DAO-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Xi(P p)
    {
        const string sql = "SELECT a FROM Xi WHERE ";
        Rows(p, "storage", "SELECT a FROM Xi", Dao.OpenSnapshot);
        Rows(p, "index", "SELECT a FROM Xi");
        Rows(p, "either", sql + "b = 5 OR b = 2");
        Rows(p, "swapped", sql + "b = 2 OR b = 5");
        Rows(p, "repeat", sql + "b = 2 OR b = 5 OR b = 2");
        Rows(p, "list", sql + "b IN (2, 5)");
        Rows(p, "unindexed", sql + "a = 1 OR a = 3");
        Rows(p, "literal", sql + "b >= 3");
        Parameter(p, "range", "Long", sql + "b >= p", A.I4(3));
        Parameter(p, "single", "Long", sql + "b >= p", A.I4(8));
        Parameter(p, "unindexedRange", "Text", sql + "c >= p", A.Str("r1"));
    }

    private static void Ot3(P p)
    {
        const string sql = "SELECT pk FROM OT3 WHERE ";
        Rows(p, "storage", sql + "k >= 1", Dao.OpenSnapshot);
        Rows(p, "index", sql + "k >= 1");
        Rows(p, "reverse", sql + "1 <= k");
        Rows(p, "twice", sql + "NOT (NOT (k >= 1))");
        Rows(p, "negated", sql + "NOT (k <= 1)");
        Rows(p, "reverseBoth", sql + "100 >= k AND 1 <= k");
        Rows(p, "swap", sql + "k <= 100 AND k >= 1");
        Rows(p, "between", sql + "k BETWEEN 100 AND 1");
        Rows(p, "expression", sql + "k >= 1 + 0");
        Rows(p, "nonRange", sql + "k + 0 >= 1");
        Rows(p, "either", sql + "k = 5 OR k = 2");
        Parameter(p, "parameter", "Long", sql + "k >= p", A.I4(1));
    }

    private const string Jri = "SELECT rid FROM JRI WHERE ";

    private static void Equalities(P p)
    {
        Rows(p, "storage", Jri + "k = 1 OR k = 3", Dao.OpenSnapshot);
        Rows(p, "either", Jri + "k = 1 OR k = 3");
        Rows(p, "swap", Jri + "k = 3 OR k = 1");
        Rows(p, "reverse", Jri + "3 = k OR 1 = k");
        Rows(p, "repeat", Jri + "k = 3 OR k = 1 OR k = 3");
        Rows(p, "same", Jri + "k = 3 OR k = 3");
        Rows(p, "three", Jri + "k = 3 OR (k = 1 OR k = 2)");
        Rows(p, "list", Jri + "k IN (3, 1)");
        Rows(p, "listRepeat", Jri + "k IN (1, 3, 1)");
        Rows(p, "primary", Jri + "rid = 75 OR rid = 97");
        Rows(p, "primarySwap", Jri + "rid = 97 OR rid = 75");
        Rows(p, "primaryList", Jri + "rid IN (75, 97)");
        Rows(p, "different", Jri + "k = 1 OR rid = 97");
    }

    private static void Bounds(P p)
    {
        Rows(p, "primaryOrder", "SELECT rid FROM JRI");
        Rows(p, "inclusive", Jri + "k >= 1 AND k <= 2");
        Rows(p, "strict", Jri + "k > 0 AND k < 3");
        Rows(p, "strictLow", Jri + "k > 0 AND k <= 2");
        Rows(p, "strictHigh", Jri + "k >= 1 AND k < 3");
        Rows(p, "swapped", Jri + "k < 3 AND k > 0");
        Rows(p, "reverse", Jri + "0 < k AND 3 > k");
        Rows(p, "negated", Jri + "NOT (k <= 0) AND NOT (k >= 3)");
        Rows(p, "between", Jri + "k BETWEEN 2 AND 1");
        Rows(p, "upper", Jri + "2 >= k");
        Rows(p, "notLower", Jri + "NOT (k > 2)");
        Rows(p, "notUpper", Jri + "NOT (k >= 3)");
        Rows(p, "lower", Jri + "0 < k");
        Rows(p, "primary", Jri + "74 < rid AND 92 >= rid");
        Rows(p, "primaryBetween", Jri + "rid BETWEEN 92 AND 75");
        Rows(p, "residual", Jri + "k >= 1 AND ins > 0");
    }

    private static void Parameters(P p)
    {
        Parameter(p, "lower", "Long", Jri + "k >= p", A.I4(1));
        Parameter(p, "upper", "Long", Jri + "k < p", A.I4(3));
        Parameter(p, "reverse", "Long", Jri + "p <= k", A.I4(1));
        Parameter(p, "negated", "Long", Jri + "NOT (k <= p)", A.I4(0));
        Parameter(p, "mixed", "Long", Jri + "k >= p AND k < 3", A.I4(1));
        Parameter(p, "strict", "Long", Jri + "k > p AND k < q", A.I4(0), A.I4(3));
        Parameter(p, "between", "Long", Jri + "k BETWEEN p AND q", A.I4(1), A.I4(2));
        Parameter(p, "swapped", "Long", Jri + "k BETWEEN p AND q", A.I4(2), A.I4(1));
        Parameter(p, "either", "Long", Jri + "k = p OR k = q", A.I4(3), A.I4(1));
        Parameter(p, "list", "Long", Jri + "k IN (p, q)", A.I4(3), A.I4(1));
        Parameter(p, "primary", "Long", Jri + "rid >= p", A.I4(80));
        Parameter(p, "primaryBetween", "Long", Jri + "rid BETWEEN p AND q", A.I4(92), A.I4(75));
        Parameter(p, "unindexed", "Long", Jri + "ins > p", A.I4(9));
    }

    private static void Text(P p)
    {
        const string sql = "SELECT id FROM OGI WHERE ";
        Rows(p, "storage", sql + "t >= 'a'", Dao.OpenSnapshot);
        Rows(p, "index", sql + "t >= 'a'");
        Rows(p, "reverse", sql + "'a' <= t");
        Rows(p, "between", sql + "t BETWEEN 'c' AND 'a'");
        Rows(p, "upper", sql + "t < 'c' AND t >= 'a'");
        Rows(p, "either", sql + "t = 'a' OR t = 'b'");
        Rows(p, "swap", sql + "t = 'b' OR t = 'a'");
        Rows(p, "list", sql + "t IN ('b', 'a')");
        Parameter(p, "lower", "Text", sql + "t >= p", A.Str("a"));
        Parameter(p, "bounds", "Text", sql + "t BETWEEN p AND q", A.Str("c"), A.Str("a"));
        Parameter(p, "or", "Text", sql + "t = p OR t = q", A.Str("a"), A.Str("b"));
    }

    private static void Rows(P p, string rs, string sql, int type = Dao.OpenDynaset)
    {
        p.OpenRs(rs, "db", sql, type);
        Fetch(p, rs);
    }

    private static void Parameter(P p, string rs, string type, string sql, Arg first, Arg? second = null)
    {
        string declaration = second is null ? $"PARAMETERS p {type}; " : $"PARAMETERS p {type}, q {type}; ";
        p.CallBind("qd", "db", "CreateQueryDef", A.Str(""), A.Str(declaration + sql))
            .GetBind("ps", "qd", "Parameters").Item("pm", "ps", A.Str("p")).Put("pm", "Value", first).Release("pm");
        if (second is { } value)
            p.Item("pm", "ps", A.Str("q")).Put("pm", "Value", value).Release("pm");
        p.Release("ps").CallBind(rs, "qd", "OpenRecordset", A.I4(Dao.OpenDynaset));
        Fetch(p, rs);
        p.Release("qd");
    }

    private static void Fetch(P p, string rs) =>
        p.Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
}
