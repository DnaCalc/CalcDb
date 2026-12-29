namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Read complete dynaset IDs when a
/// parameter is a LIKE pattern, one endpoint or part of an expression.</summary>
public sealed class RQ126ParameterBounds : ICard
{
    private const string Text = "SELECT id FROM OGI WHERE ";
    private const string Long = "SELECT rid FROM JRI WHERE ";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string par = format == "accdb" ? "r-par-1-order" : "r-par-1-order-mdb";
            yield return Read("like-" + format, par,
                "Compare LIKE parameters to literal patterns on OGI. Use wildcard and bracket patterns spanning multiple indexed values.", Like);
            yield return Read("prefix-" + format, "r-q116-repeat-" + format,
                "H7* matches H73 and H730 in interleaved physical rows. Contrast literal and parameter LIKE, snapshot order and an indexed range.", Prefix);
            yield return Read("suffix-" + format, "r-q116-repeat-" + format,
                "Compare the literal suffix and bracket patterns to prefix controls. Contrast wildcard-free parameter, literal LIKE and equality on H73.", Suffix);
            yield return Read("mixed-" + format, par,
                "Mix literals and parameter bounds on OGI and JRI. Reverse comparisons and BETWEEN endpoints. Compare computed Long bounds.", Mixed);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q126-dynaset-ranges", name, ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-DAO-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Like(P p)
    {
        const string prefix = Text + "t LIKE ";
        Rows(p, "storage", "SELECT id FROM OGI", Dao.OpenSnapshot);
        Rows(p, "index", Text + "t >= 'a'");
        foreach ((string label, string pattern) in new[]
        {
            ("prefix", "a*"), ("suffix", "*a"), ("exact", "a"),
            ("wild", "*"), ("set", "[ab]*"), ("range", "[a-c]"),
        })
        {
            Rows(p, label + "Literal", prefix + "'" + pattern + "'");
            Parameter(p, label, "Text", prefix + "p", A.Str(pattern));
        }
    }

    private static void Prefix(P p)
    {
        const string sql = "SELECT RandValue FROM Holdings WHERE ShareholderCode ";
        Rows(p, "storage", sql + "LIKE 'H7*'", Dao.OpenSnapshot);
        Rows(p, "index", sql + ">= 'H7' AND ShareholderCode < 'H8'");
        Rows(p, "literal", sql + "LIKE 'H7*'");
        Parameter(p, "prefix", "Text", sql + "LIKE p", A.Str("H7*"));
        Parameter(p, "suffix", "Text", sql + "LIKE p", A.Str("*6"));
        Parameter(p, "bracket", "Text", sql + "LIKE p", A.Str("[H]7*"));
    }

    private static void Suffix(P p)
    {
        const string sql = "SELECT RandValue FROM Holdings WHERE ShareholderCode ";
        Rows(p, "storage", sql + "LIKE '*6'", Dao.OpenSnapshot);
        Rows(p, "literal", sql + "LIKE '*6'");
        Rows(p, "bracket", sql + "LIKE '[H]7*'");
        Rows(p, "exact", sql + "LIKE 'H73'");
        Parameter(p, "bound", "Text", sql + "LIKE p", A.Str("H73"));
        Rows(p, "equal", sql + "= 'H73'");
    }

    private static void Mixed(P p)
    {
        void Number(string name, string test, int value) => Parameter(p, name, "Long", Long + test, A.I4(value));
        void Word(string name, string test, string value) => Parameter(p, name, "Text", Text + test, A.Str(value));
        Rows(p, "storage", Long + "k BETWEEN 1 AND 2", Dao.OpenSnapshot);
        Rows(p, "index", Long + "k BETWEEN 1 AND 2");
        Number("lower", "k >= p AND k <= 2", 1);
        Number("upper", "k >= 1 AND k <= p", 2);
        Number("flipped", "p >= k AND 1 <= k", 2);
        Number("between", "k BETWEEN p AND 2", 1);
        Number("swapped", "k BETWEEN 2 AND p", 1);
        Number("sum", "k >= p + 1", 0);
        Number("reverse", "p + 1 <= k", 0);
        Number("paired", "k >= p + 1 AND k < 3", 0);
        Number("computed", "k BETWEEN 1 AND p + 1", 1);
        Rows(p, "textStorage", Text + "t BETWEEN 'a' AND 'b'", Dao.OpenSnapshot);
        Rows(p, "textIndex", Text + "t BETWEEN 'a' AND 'b'");
        Word("textLower", "t >= p AND t <= 'b'", "a");
        Word("textUpper", "t >= 'a' AND t <= p", "b");
        Word("textFlipped", "p >= t AND 'a' <= t", "b");
        Word("textBetween", "t BETWEEN p AND 'b'", "a");
        Word("textSwapped", "t BETWEEN 'b' AND p", "a");
    }

    private static void Rows(P p, string rs, string sql, int type = Dao.OpenDynaset) =>
        p.OpenRs(rs, "db", sql, type).Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs);

    private static void Parameter(P p, string rs, string type, string sql, Arg value) =>
        p.CallBind("qd", "db", "CreateQueryDef", A.Str(""), A.Str($"PARAMETERS p {type}; " + sql))
            .GetBind("ps", "qd", "Parameters").Item("pm", "ps", A.Str("p")).Put("pm", "Value", value)
            .Release("pm").Release("ps").CallBind(rs, "qd", "OpenRecordset", A.I4(Dao.OpenDynaset))
            .Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs).Release("qd");
}
