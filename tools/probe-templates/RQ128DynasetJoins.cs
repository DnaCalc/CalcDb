namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP and CUR-POS, PAR-ORDER, R-SORT-3. Separate
/// physical order, join-key order and the order of pairs tied on both sides.
/// Keep the column order fixed when reversing the two tables.</summary>
public sealed class RQ128DynasetJoins : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("one-key", format,
                "DynasetOrderTests Ma and Mb. Compare comma joins and explicit joins of two pairs with just one key.", OneKey);
            yield return Read("primary", format,
                "DynasetOrderTests Mp self-join. Vary insertion order, key coverage and preserved side on three-page primary keys.", Primary);
            yield return Read("narrow", format,
                "Indexed duplicates on both sides. Join 30 rows to 23 in one page each.", (p, type) => Duplicates(p, type, "Nx", "Ny"));
            yield return Read("wide", format,
                "Same keys and row order as narrow. Both tables now have three data pages.", (p, type) => Duplicates(p, type, "Wx", "Wy"));
            yield return Read("mixed", format,
                "Keep each key multiplicity fixed, changing which side has three data pages.", Mixed);
            yield return Read("lookup", format,
                "One primary and one repeating index over three-page tables. Compare join order and unmatched rows.", Lookup);
        }
    }

    private static Probe Read(string name, string format, string description, Action<P, int> run) =>
        new("r-q128-dynaset-joins", name + "-" + format,
            ["R-CURSOR-1", "CUR-POP", "CUR-POS", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-SORT-3", "SQL-J"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", "r-q128-joins-" + format)] };

    private static void OneKey(P p, int type)
    {
        const string start = "SELECT t, u FROM ";
        Observe(p, type, "comma", start + "Ma, Mb WHERE Ma.k = Mb.k");
        Observe(p, type, "swap", start + "Mb, Ma WHERE Ma.k = Mb.k");
        Observe(p, type, "reverse", start + "Ma, Mb WHERE Mb.k = Ma.k");
        Observe(p, type, "inner", start + "Ma INNER JOIN Mb ON Ma.k = Mb.k");
        Observe(p, type, "innerSwap", start + "Mb INNER JOIN Ma ON Ma.k = Mb.k");
        Observe(p, type, "left", start + "Ma LEFT JOIN Mb ON Ma.k = Mb.k");
        Observe(p, type, "right", start + "Ma RIGHT JOIN Mb ON Ma.k = Mb.k");
    }

    private static void Primary(P p, int type)
    {
        const string start = "SELECT x.a, y.a FROM ";
        foreach (string table in new[] { "Mp", "Mr", "Ms" })
            Observe(p, type, table, start + $"{table} AS x INNER JOIN {table} AS y ON x.a = y.a", table == "Ms" ? 1 : 2);
        Observe(p, type, "inner", start + "Mr AS x INNER JOIN Ms AS y ON x.a = y.a", 1);
        Observe(p, type, "swap", start + "Ms AS y INNER JOIN Mr AS x ON x.a = y.a", 1);
        Observe(p, type, "comma", start + "Mr AS x, Ms AS y WHERE x.a = y.a", 1);
        Observe(p, type, "left", start + "Mr AS x LEFT JOIN Ms AS y ON x.a = y.a", 2);
        Observe(p, type, "right", start + "Mr AS x RIGHT JOIN Ms AS y ON x.a = y.a", 1);
    }

    private static void Duplicates(P p, int type, string a, string b)
    {
        const string start = "SELECT x.id, y.id FROM ";
        string x = a + " AS x", y = b + " AS y";
        Observe(p, type, "comma", start + $"{x}, {y} WHERE x.k = y.k", 5);
        Observe(p, type, "swap", start + $"{y}, {x} WHERE x.k = y.k", 5);
        Observe(p, type, "reverse", start + $"{x}, {y} WHERE y.k = x.k", 5);
        Observe(p, type, "inner", start + $"{x} INNER JOIN {y} ON x.k = y.k", 5);
        Observe(p, type, "innerSwap", start + $"{y} INNER JOIN {x} ON x.k = y.k", 5);
        Observe(p, type, "left", start + $"{x} LEFT JOIN {y} ON x.k = y.k", 5);
        Observe(p, type, "right", start + $"{x} RIGHT JOIN {y} ON x.k = y.k", 5);
    }

    private static void Mixed(P p, int type)
    {
        const string start = "SELECT x.id, y.id FROM ";
        foreach ((string label, string a, string b) in new[] { ("first", "Wx", "Ny"), ("second", "Nx", "Wy") })
        {
            Observe(p, type, label + "Comma", start + $"{a} AS x, {b} AS y WHERE x.k = y.k", 5);
            Observe(p, type, label + "Inner", start + $"{a} AS x INNER JOIN {b} AS y ON x.k = y.k", 5);
        }
    }

    private static void Lookup(P p, int type)
    {
        const string start = "SELECT x.id, y.a FROM ";
        Observe(p, type, "inner", start + "Wx AS x INNER JOIN Ms AS y ON x.k = y.a", 2);
        Observe(p, type, "swap", start + "Ms AS y INNER JOIN Wx AS x ON x.k = y.a", 2);
        Observe(p, type, "comma", start + "Wx AS x, Ms AS y WHERE x.k = y.a", 2);
        Observe(p, type, "left", start + "Wx AS x LEFT JOIN Ms AS y ON x.k = y.a", 2);
        Observe(p, type, "right", start + "Wx AS x RIGHT JOIN Ms AS y ON x.k = y.a", 3);
    }

    private static void Observe(P p, int type, string label, string sql, int blocks = 0)
    {
        string rs = label + type;
        p.OpenRs(rs, "db", sql, type);
        Position();
        foreach (string move in new[] { "MoveNext", "MoveLast", "MovePrevious", "MoveFirst" })
        {
            p.Call(rs, move);
            Position();
        }
        // Show prints 24 cells. Ask for 12 pairs at a time, then all remaining pairs.
        for (int i = 0; i < blocks; i++)
            p.Call(rs, "GetRows", A.I4(12));
        p.Call(rs, "GetRows", A.I4(100)).Get(rs, "EOF").Call(rs, "Close").Release(rs);

        void Position() => p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition");
    }
}
