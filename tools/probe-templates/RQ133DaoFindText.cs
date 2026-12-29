namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-FIND. Compare the complete sets of matching IDs
/// with and without a leading Text index, including the Q89 empty string
/// and the doubled delimiters in Wave21FindAndSortTests.</summary>
public sealed class RQ133DaoFindText : ICard
{
    private static readonly string[] Empty =
    [
        "S IS NULL", "S = ''", "'' = S", "S <> ''", "'' <> S", "S > ''", "S >= ''", "S < ''", "S <= ''",
        "S Like ''", "S Not Like ''", "S Like '*'", "S Not Like '*'", "S Like '?*'", "S = 'beta'",
    ];

    private static readonly string[] Quoted =
    [
        "S = \"O'Brien\"", "S = 'a\"b'", "S Like 'a[\"]b'", "S = 'O''Brien'", "S = \"a\"\"b\"", "S Like 'O''B*'",
        "S Like '*'", "S <> 'O''Brien'", "'O''Brien' = S", "S Not Like 'O''B*'", "S Not Like '*'",
        "S Like '*O''B*'", "S Like 'a''b'", "S Like '\u00e9*'",
    ];

    private static readonly string[] Bounds =
    [
        "S <> \"O'Brien\"", "'O''Brien' <> S", "S < 'O''Brien'", "S >= 'O''Brien'", "S = 'O''''Brien'",
        "S Like 'O''Brien'", "S Like \"O'Brien*\"", "S Like \"a\"\"*\"", "S Like \"a\"\"b\"", "S Like '[*]'",
    ];

    private static readonly string[] Accents =
    [
        "S Like 'E*'", "S Like '\u00c9*'", "S Like '\u00e9*'", "S Like '*\u00e9*'", "S Like '\u00e9clair'",
        "S Not Like '\u00e9*'", "S = '\u00c9clair'", "S Like '?clair'", "S Like '*clair'", "S Like '[Ee]*'",
    ];

    public IEnumerable<Probe> Probes()
    {
        yield return RQ133DaoFindArguments.Read("original-accdb", "r-cursor-1b-main",
            "Exercise the quoted Find criteria directly against the original indexed F.",
            p => Walk(p, "F", Dao.OpenDynaset, Quoted));
        yield return RQ133DaoFindArguments.Read("twins-accdb", "r-fix-cursor-dao-find",
            "Compare the recorded FI and FU over the same quoted criteria.",
            p =>
            {
                Walk(p, "FI", Dao.OpenDynaset, Quoted);
                Walk(p, "FU", Dao.OpenDynaset, Quoted);
            });

        foreach (string format in new[] { "accdb", "mdb" })
        {
            foreach (bool named in new[] { true, false })
            {
                string route = named ? "named" : "sql";
                yield return Pair("empty", "Tx", "Tu", Empty);
                yield return Pair("quoted", "QuotedI", "QuotedU", Quoted);
                yield return Pair("bounds", "QuotedI", "QuotedU", Bounds);
                yield return Pair("accents", "QuotedI", "QuotedU", Accents);

                Probe Pair(string name, string indexed, string plain, string[] tests) =>
                    RQ133DaoFindArguments.Read($"{name}-{route}-{format}", "r-q133-text-" + format,
                        $"Compare {name} Find predicates on {indexed} and {plain}. Read every matching ID in {route} dynasets and snapshots.",
                        p =>
                        {
                            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                            {
                                Walk(p, Source(indexed), type, tests);
                                Walk(p, Source(plain), type, tests);
                            }
                        });

                string Source(string table) => named ? table : $"SELECT ID, S FROM {table} ORDER BY ID";
            }
        }
    }

    private static void Walk(P p, string source, int type, string[] tests)
    {
        p.OpenRs("rs", "db", source, type);
        foreach (string test in tests)
        {
            p.Call("rs", "FindFirst", A.Str(test))
                .Until("rs", "NoMatch", 20, b => b.Get("rs", "Collect", A.I4(0)).Call("rs", "FindNext", A.Str(test)));
        }
        p.Call("rs", "Close").Release("rs");
    }
}
