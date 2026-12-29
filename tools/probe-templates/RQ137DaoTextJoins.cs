namespace CalcDb.Probes.Cards;

/// <summary>R-SORT-3 PAR-ORDER, R-CURSOR-1 CUR-POP. Change only
/// source order, projected key, side preserved or order expression.
/// Keep complete arrays and read all positions on the Q128 walk.</summary>
public sealed class RQ137DaoTextJoins : ICard
{
    private const string Id = "m.id";
    private const string Own = "m.id, m.k";
    private const string Other = "m.id, l.k";
    private const string Both = "m.id, l.id";
    private const string Joined = "M8 AS m INNER JOIN L8 AS l ON m.k = l.k";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("inputs", format,
                "Read the physical snapshot order of each table. Compare the keys, casing and ids with the unfiltered dynaset.",
                Inputs);
            yield return Read("equal", format,
                "Eight rows on both sides. Keep the selected columns fixed while reversing FROM. Compare omitting a key, returning either spelling and returning both ids.",
                (p, type) => Project(p, type, "M8", "L8"));
            yield return Read("smaller", format,
                "Four repeated rows against eight lookup rows. Compare FROM order and projection.",
                (p, type) => Project(p, type, "M4", "L8"));
            yield return Read("larger", format,
                "Eight repeated rows against four lookup rows. Compare FROM order and projection.",
                (p, type) => Project(p, type, "M8", "L4"));
            yield return Read("index", format,
                "Change one key width, both widths, the lookup index from primary to unique or add a separate primary key on m.id.",
                Index);
            yield return Read("preserved", format,
                "On the repeated side, preserve matched and missing keys. On the lookup side, preserve unused lookup rows. Contrast equivalent RIGHT JOINs.",
                Preserved);
            yield return Read("ordered", format,
                "Compare ASC, DESC and tied ordering by either Text key, the Long bucket or lookup id. Add a unique ordering term as a control.", Ordered);
            yield return Read("left-order", format,
                "Order the left join by a key with and without Null extensions, a tied Long bucket, or both bucket and unique id.", LeftOrder);
            yield return Read("sizes", format,
                "Compare equal, 2:1 and 4:1 input lengths for unordered inner joins. Contrast tied ORDER BY on 8 and 16 result rows.", Sizes);
            yield return Read("syntax", format,
                "Reverse equality operands, compare comma and INNER syntax and retain both key spellings in the same output.",
                Syntax);
            yield return Read("ratios", format,
                "Increase the repeated side one row at a time against four lookup rows. Compare projecting either or both sides.",
                (p, type) =>
                {
                    for (int size = 8; size <= 16; size++)
                        Ratio(p, type, "M" + size, "L4");
                }, ratios: true);
            yield return Read("lookup-sizes", format,
                "Keep 16 repeated rows. Reduce lookup size from eight to four. Scramble a three-row lookup and omit a matching key.",
                (p, type) =>
                {
                    foreach (string lookup in new[] { "L8", "R7", "R6", "R5", "L4" })
                        Ratio(p, type, "M16", lookup);
                    Ratio(p, type, "M8", "R3");
                    Ratio(p, type, "M8", "L3");
                }, ratios: true);
        }
    }

    private static void Ratio(P p, int type, string many, string lookup)
    {
        string label = many + lookup;
        Observe(p, type, label, Id, Inner(many, lookup));
        Observe(p, type, label + "Both", Both, Inner(many, lookup));
        Observe(p, type, label + "Swap", Both, Inner(many, lookup, swap: true));
    }

    private static Probe Read(string name, string format, string description, Action<P, int> run, bool ratios = false) =>
        new("r-q137-dao-text-joins", name + "-" + format,
            ["R-SORT-3", "R-CURSOR-1", "CUR-POP", "CUR-POS", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "SQL-J"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", (ratios ? "r-q137-ratios-" : "r-q137-text-") + format)] };

    private static void Inputs(P p, int type)
    {
        foreach (string table in new[] { "M4", "M8", "M16", "M32Width", "MPrimary", "L3", "L4", "L8", "L32Width", "LUnique" })
        {
            string columns = table == "M16" ? "id" : table[0] == 'M' ? "id, k, bucket" : "id, k";
            Observe(p, type, table, columns, table);
        }
    }

    private static void Project(P p, int type, string many, string lookup)
    {
        foreach ((string label, string fields) in new[] { ("id", Id), ("own", Own), ("other", Other), ("both", Both) })
        {
            Observe(p, type, label, fields, Inner(many, lookup));
            Observe(p, type, label + "Swap", fields, Inner(many, lookup, swap: true));
        }
    }

    private static string Inner(string many, string lookup, bool swap = false) => swap
        ? $"{lookup} AS l INNER JOIN {many} AS m ON m.k = l.k"
        : $"{many} AS m INNER JOIN {lookup} AS l ON m.k = l.k";

    private static void Index(P p, int type)
    {
        foreach ((string label, string many, string lookup) in new[]
        {
            ("manyWidth", "M32Width", "L8"), ("lookupWidth", "M8", "L32Width"), ("bothWidths", "M32Width", "L32Width"),
            ("primary", "MPrimary", "L8"), ("secondary", "M8", "LUnique"),
        })
        {
            Observe(p, type, label, Other, Inner(many, lookup));
            Observe(p, type, label + "Swap", Other, Inner(many, lookup, swap: true));
        }
    }

    private static void Preserved(P p, int type)
    {
        foreach (string lookup in new[] { "L3", "L4", "L8" })
        {
            string source = $"M8 AS m LEFT JOIN {lookup} AS l ON m.k = l.k";
            Observe(p, type, lookup + "Inner", Other, Inner("M8", lookup));
            Observe(p, type, lookup + "Own", Own, source);
            Observe(p, type, lookup + "Other", Other, source);
            Observe(p, type, lookup + "Right", Other, $"{lookup} AS l RIGHT JOIN M8 AS m ON m.k = l.k");
        }
        Observe(p, type, "lookupLeft", Both, "L8 AS l LEFT JOIN M8 AS m ON m.k = l.k");
        Observe(p, type, "lookupRight", Both, "M8 AS m RIGHT JOIN L8 AS l ON m.k = l.k");
    }

    private static void Ordered(P p, int type)
    {
        foreach ((string label, string order) in new[]
        {
            ("many", "m.k"), ("lookup", "l.k"), ("descending", "m.k DESC"),
            ("rank", "m.bucket"), ("codeId", "l.id"), ("unique", "m.bucket, m.id"),
        })
        {
            Observe(p, type, label, Other, Joined, order);
            Observe(p, type, label + "Swap", Other, Inner("M8", "L8", swap: true), order);
        }
    }

    private static void LeftOrder(P p, int type)
    {
        foreach (string lookup in new[] { "L3", "L8" })
        {
            string source = $"M8 AS m LEFT JOIN {lookup} AS l ON m.k = l.k";
            Observe(p, type, lookup + "Many", Other, source, "m.k");
            Observe(p, type, lookup + "Lookup", Other, source, "l.k");
            Observe(p, type, lookup + "Rank", Other, source, "m.bucket");
            Observe(p, type, lookup + "Unique", Other, source, "m.bucket, m.id");
        }
    }

    private static void Sizes(P p, int type)
    {
        foreach ((string many, string lookup) in new[] { ("M4", "L4"), ("M8", "L8"), ("M16", "L8"), ("M16", "L4") })
        {
            string label = many + lookup;
            Observe(p, type, label, Id, Inner(many, lookup));
            Observe(p, type, label + "Swap", Id, Inner(many, lookup, swap: true));
            Observe(p, type, label + "Rank", Id, Inner(many, lookup), "m.bucket");
            Observe(p, type, label + "Key", Id, Inner(many, lookup), "l.k");
        }
    }

    private static void Syntax(P p, int type)
    {
        const string fields = "m.id, m.k, l.k";
        Observe(p, type, "plain", fields, Joined);
        Observe(p, type, "reverse", fields, "M8 AS m INNER JOIN L8 AS l ON l.k = m.k");
        Observe(p, type, "comma", fields, "M8 AS m, L8 AS l WHERE m.k = l.k");
        Observe(p, type, "swap", fields, "L8 AS l, M8 AS m WHERE m.k = l.k");
    }

    private static void Observe(P p, int type, string label, string fields, string from, string? order = null)
    {
        string rs = label + type;
        string sql = $"SELECT {fields} FROM {from}" + (order is null ? "" : " ORDER BY " + order);
        Walk(p, type, rs, sql);
    }

    internal static void Walk(P p, int type, string rs, string sql)
    {
        p.OpenRs(rs, "db", sql, type);
        Position();
        foreach (string move in new[] { "MoveNext", "MoveNext", "MovePrevious", "MoveLast", "MovePrevious", "MoveFirst" })
        {
            p.Call(rs, move);
            Position();
        }
        p.Call(rs, "GetRows", A.I4(24)).Get(rs, "EOF").Call(rs, "Close").Release(rs);

        void Position() => p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition");
    }
}
