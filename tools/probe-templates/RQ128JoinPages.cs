namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Compare full pairs, including
/// reversals of FROM alone. Read positions on row three and after
/// moving back one row before populating the complete cursor.</summary>
public sealed class RQ128JoinPages : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string pages = "r-q128-pages-" + format;
            yield return Read("writable", format, "r-q128-joins-" + format,
                "Original Ma/Mb, Mp and Wx/Wy controls with a writable Database. Compare comma and INNER JOIN and add a projected key.",
                Writable, readOnly: false);
            yield return Read("counts", format, pages,
                "Vary counts with seven distinct keys and one page per side, then two pages per side.",
                (p, t) => Compare(p, t, ("N12", "N16"), ("N16", "N32"), ("N32", "N36"), ("W16", "W32"), ("W32", "W36")));
            yield return Read("padding", format, pages,
                "Hold the declared Text width, number of rows and key counts constant and increase padding from one to two pages. Then vary row counts.",
                (p, t) => Compare(p, t, ("N16", "W16"), ("N32", "W32"), ("N36", "W36"), ("N16", "W32"), ("W16", "N32")));
            yield return Read("column", format, pages,
                "Change the declared Text width and add a Long. Compare equal row counts and equal page counts, then unequal row counts and mixed pages.",
                (p, t) => Compare(p, t, ("N12", "X12"), ("W32", "X32"), ("N32", "X32"), ("W16", "X32"), ("X12", "X32")));
            yield return Read("keys", format, pages,
                "Change one duplicate index from seven to eleven distinct keys. Vary number of pages and rows independently.",
                (p, t) => Compare(p, t, ("N16", "R16"), ("W32", "R32"), ("N32", "R16"), ("W16", "R32"), ("N32", "R32")));
            yield return Read("unique", format, pages,
                "Compare a primary key and a repeating key on the same or different numbers of pages. Include two primary keys.",
                (p, t) => Compare(p, t, ("N16", "P16"), ("W32", "P32"), ("W16", "P16"), ("N32", "P32"), ("P16", "P32")));
            yield return Read("extra-key", format, pages,
                "Hold projected keys fixed across comma and INNER joins, matching and mixed pages, equal and unequal key counts.", ExtraKey);
            string ratios = "r-q128-ratios-" + format;
            yield return Read("interval-twelve", format, ratios,
                "Move the larger table from double the smaller one to three times as large. Compare 12 to 24 through 28, 30, 32, 35 and 36.",
                (p, t) => Compare(p, t, ("N12", "N24"), ("N12", "N25"), ("N12", "N26"), ("N12", "N27"),
                    ("N12", "N28"), ("N12", "N30"), ("N12", "N32"), ("N12", "N35"), ("N12", "N36")));
            yield return Read("interval-fourteen", format, ratios,
                "Compare 14 rows against 28 to 33 and 35 to 36. Test the transition at a second cardinality.",
                (p, t) => Compare(p, t, ("N14", "N28"), ("N14", "N29"), ("N14", "N30"), ("N14", "N31"),
                    ("N14", "N32"), ("N14", "N33"), ("N14", "N35"), ("N14", "N36")));
            yield return Read("interval-layout", format, ratios,
                "Compare the same size ratios varying distinct counts, and increasing storage on the smaller or larger input.",
                (p, t) => Compare(p, t, ("N12", "R30"), ("N12", "W30"), ("R14", "N30"), ("N14", "R33"),
                    ("R14", "N33"), ("R14", "R33"), ("W14", "N33"), ("W14", "N36")));
            yield return Read("ratio-keys", format, pages,
                "Change the high-ratio join to eleven distinct keys on the smaller or larger side.",
                (p, t) => Compare(p, t, ("R16", "N36"), ("R16", "W36"), ("N12", "R32"), ("X12", "R32")));
            yield return Read("ratio", format, pages,
                "Increase the size ratio, keeping both schemas identical and seven distinct values per side. Compare one and two pages on the larger side.",
                (p, t) => Compare(p, t, ("N12", "N32"), ("N12", "W32"), ("N12", "N36"), ("N12", "W36")));
            yield return Read("ratio-sixteen", format, pages,
                "Vary page counts on each side independently while comparing sixteen rows to thirty-six.",
                (p, t) => Compare(p, t, ("N16", "N36"), ("N16", "W36"), ("W16", "N36"), ("W16", "W36")));
            yield return Read("ratio-column", format, pages,
                "Change the smaller or larger table to a four-column layout at 12 to 32 and 12 to 36 rows.",
                (p, t) => Compare(p, t, ("X12", "N32"), ("X12", "W32"), ("N12", "X32"), ("X12", "N36"), ("X12", "W36")));
            yield return Read("pk-sixteen", format, pages,
                "Compare duplicate-key tables against the sixteen-row single-page primary key, changing the duplicate side only.",
                (p, t) => Compare(p, t, ("N12", "P16"), ("N32", "P16"), ("W32", "P16"), ("N36", "P16"), ("W36", "P16")));
            yield return Read("pk-thirty-two", format, pages,
                "Compare duplicate-key tables against the thirty-two-row two-page primary key, changing the duplicate side only.",
                (p, t) => Compare(p, t, ("N12", "P32"), ("N16", "P32"), ("W16", "P32"), ("N36", "P32"), ("W36", "P32")));
        }
    }

    private static Probe Read(string name, string format, string fixture, string description, Action<P, int> run, bool readOnly = true) =>
        new("r-q128-dynaset-joins", name + "-" + format,
            ["R-CURSOR-1", "CUR-POP", "CUR-POS", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-SORT-3", "SQL-J"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: readOnly);
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Writable(P p, int type)
    {
        foreach (bool comma in new[] { true, false })
        {
            string label = comma ? "Comma" : "Inner";
            string op = comma ? ", " : " INNER JOIN ";
            string test = comma ? " WHERE " : " ON ";
            Observe(p, "MaMb" + label + type, type, $"SELECT t, u FROM Ma{op}Mb{test}Ma.k = Mb.k");
            Observe(p, "Mp" + label + type, type, $"SELECT x.a, y.a FROM Mp AS x{op}Mp AS y{test}x.a = y.a");
            Pair(p, type, "Wx", "Wy", comma, key: false);
            Pair(p, type, "Wx", "Wy", comma, key: true);
        }
    }

    private static void ExtraKey(P p, int type)
    {
        foreach (bool comma in new[] { true, false })
        {
            Pair(p, type, "N12", "N16", comma, key: true);
            Pair(p, type, "N16", "W16", comma, key: true);
            Pair(p, type, "W32", "R32", comma, key: true);
        }
    }

    private static void Compare(P p, int type, params (string X, string Y)[] pairs)
    {
        foreach ((string x, string y) in pairs)
            Pair(p, type, x, y, comma: false, key: false);
    }

    private static void Pair(P p, int type, string a, string b, bool comma, bool key)
    {
        string fields = key ? "x.id, y.id, x.k" : "x.id, y.id";
        string label = a + b + (key ? "Key" : "") + (comma ? "Comma" : "Inner");
        foreach (bool swap in new[] { false, true })
        {
            string x = a + " AS x", y = b + " AS y";
            string first = swap ? y : x, second = swap ? x : y;
            string from = comma ? $"{first}, {second} WHERE" : $"{first} INNER JOIN {second} ON";
            Observe(p, label + (swap ? "Swap" : "Direct") + type, type, $"SELECT {fields} FROM {from} x.k = y.k");
        }
    }

    private static void Observe(P p, string rs, int type, string sql)
    {
        p.OpenRs(rs, "db", sql, type);
        Position();
        foreach (string move in new[] { "MoveNext", "MoveNext", "MovePrevious", "MoveLast", "MovePrevious", "MoveFirst" })
        {
            p.Call(rs, move);
            Position();
        }
        p.Call(rs, "GetRows", A.I4(300)).Get(rs, "EOF").Call(rs, "Close").Release(rs);

        void Position() => p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition");
    }
}
