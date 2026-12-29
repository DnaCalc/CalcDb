namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP, PAR-ORDER. Ask whether a restriction uses
/// a compound index, a competing single-column index, or storage order.</summary>
public sealed class RQ127DynasetCompound : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string par = format == "accdb" ? "r-par-1-order" : "r-par-1-order-mdb";
            string pairs = "r-q127-pairs-" + format;
            yield return Read("ot4-" + format, par,
                "DynasetOrderTests. OT4 has a primary key and a secondary index (k, ins DESC). Compare identity and covered projections.", Ot4);
            yield return Read("tcpk-" + format, "r-q118-r109-matrix-" + format,
                "Q109 ascending primary key. Compare pure leading ranges with a prefix equality, an uncovered suffix and a residual test.",
                p => Scan(p, "TCPK", "V"));
            yield return Read("secondary-" + format, pairs,
                "Compare the same seven pairs with a single secondary index. Reverse the first or second component.",
                p => ScanTables(p, "SecAsc", "SecMix", "SecDesc"));
            yield return Read("competition-" + format, pairs,
                "Add an index on A competing with (A,B) and reverse index creation order.",
                p => ScanTables(p, "PairFirst", "SingleFirst"));
            yield return Read("primary-" + format, pairs,
                "Primary keys (A,B DESC) alone and (A,B) alongside a nonunique index on A.",
                p => ScanTables(p, "PkMix", "PkBoth"));
            yield return Read("parameters-" + format, pairs,
                "Repeat the leading range and the prefix with a trailing range through a temporary QueryDef with one declared Long parameter.", Parameters);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q127-dynaset-compound", name, ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-DAO-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Ot4(P p)
    {
        const string sql = "SELECT pk FROM OT4";
        const string where = sql + " WHERE ";
        Rows(p, "storage", where + "k >= 1", Dao.OpenSnapshot);
        Rows(p, "plain", sql);
        Rows(p, "range", where + "k >= 1");
        Rows(p, "upper", where + "k < 3");
        Rows(p, "between", where + "k BETWEEN 2 AND 4");
        Rows(p, "covered", "SELECT ins FROM OT4 WHERE k >= 1");
        Rows(p, "prefix", where + "k = 2");
        Rows(p, "tail", where + "k = 2 AND ins >= 130");
        Rows(p, "suffix", where + "ins >= 240");
        Rows(p, "residual", where + "k >= 1 AND pk > 950");
        Rows(p, "or", where + "k = 1 OR k = 2");
    }

    private static void ScanTables(P p, params string[] tables)
    {
        foreach (string table in tables)
            Scan(p, table, "ID");
    }

    private static void Scan(P p, string table, string identity)
    {
        string all = $"SELECT {identity} FROM {table}";
        string covered = $"SELECT A, B FROM {table}";
        string where = all + " WHERE ";
        Rows(p, table + "Storage", all, Dao.OpenSnapshot);
        Rows(p, table + "Plain", all);
        Rows(p, table + "Covered", covered);
        Rows(p, table + "Lower", where + "A >= 1");
        Rows(p, table + "Upper", where + "A < 3");
        Rows(p, table + "Between", where + "A BETWEEN 2 AND 1");
        Rows(p, table + "Strict", where + "A > 0 AND A < 3");
        Rows(p, table + "CoveredRange", covered + " WHERE A < 3");
        Rows(p, table + "Prefix", where + "A = 1");
        Rows(p, table + "Tail", where + "A = 1 AND B >= 10");
        Rows(p, table + "TailUpper", where + "B < 25 AND A = 1");
        Rows(p, table + "Equal", where + "A = 1 AND B = 15");
        Rows(p, table + "Suffix", where + "B >= 10");
        Rows(p, table + "Or", where + "A = 1 OR A = 2");
        Rows(p, table + "Residual", where + "A < 3 AND " + (identity == "V" ? "V <> 'r3'" : "ID <> 3"));
    }

    private static void Parameters(P p)
    {
        foreach (string table in new[] { "SecAsc", "SecMix", "PairFirst", "PkMix", "PkBoth" })
        {
            Query(p, table + "Lead", $"SELECT ID FROM {table} WHERE A >= p", 1);
            Query(p, table + "Tail", $"SELECT ID FROM {table} WHERE A = 1 AND B >= p", 10);
        }
    }

    private static void Query(P p, string rs, string sql, int value)
    {
        p.CallBind("qd", "db", "CreateQueryDef", A.Str(""), A.Str("PARAMETERS p Long; " + sql))
            .GetBind("ps", "qd", "Parameters").Item("pm", "ps", A.Str("p"))
            .Put("pm", "Value", A.I4(value)).Release("pm").Release("ps")
            .CallBind(rs, "qd", "OpenRecordset", A.I4(Dao.OpenDynaset));
        Fetch(p, rs);
        p.Release("qd");
    }

    private static void Rows(P p, string rs, string sql, int type = Dao.OpenDynaset)
    {
        p.OpenRs(rs, "db", sql, type);
        Fetch(p, rs);
    }

    private static void Fetch(P p, string rs) =>
        p.Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs);
}
