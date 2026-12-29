namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-FIND. Separate delimiter kind from delimiter
/// position. QuotedI/U hold both a'b and a"b, plus O'Brien and O'Brien Jr.</summary>
public sealed class RQ133FindPrefixes : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return RQ133DaoFindArguments.Read("fresh-" + format, "r-q133-text-" + format,
                "Start each test on a fresh rowset. Is a missed wildcard or quoted string dependent on a previous search?",
                Fresh);
            yield return RQ133DaoFindArguments.Read("literal-" + format, "r-q133-text-" + format,
                "Move a mismatched character through a literal LIKE pattern. Compare an exact value, a shorter prefix and a trailing star.",
                p => Scan(p, false,
                [
                    "S Like 'Alpha'", "S Like 'AlphX'", "S Like 'AlpXX'", "S Like 'Zlpha'", "S Like 'AlphaX'",
                    "S Like 'AX'", "S Like 'Al'", "S Like 'Alp'", "S Like 'Alpha*'", "S Like 'AlphX*'",
                    "S Like 'O''BrieZ'", "S Like 'O''BriZZ'", "S Like 'O''Brien JX'", "S Like 'O''Brien Jr'",
                ]));
            yield return RQ133DaoFindArguments.Read("negative-" + format, "r-q133-text-" + format,
                "Compare NOT LIKE with the differing last character, an exact match, a one-character pattern and a doubled delimiter.",
                p => Scan(p, false,
                [
                    "S Not Like 'AlphX'", "S Not Like 'Alpha'", "S Not Like 'Z'", "S Not Like 'O''BrieZ'",
                    "S Not Like 'AlphX*'", "S Like 'xO''*'", "S Like 'xO''B*'",
                ]));
            yield return RQ133DaoFindArguments.Read("prefix-" + format, "r-q133-text-" + format,
                "Align doubled apostrophe and quotation mark with the final star or an interior letter. Compare literal-only LIKE with prefix LIKE.",
                p => Scan(p, false,
                [
                    "S Like 'a*'", "S Like 'a''*'", "S Like \"a\"\"*\"", "S Like 'a''b*'", "S Like \"a\"\"b*\"",
                    "S Like 'a''b'", "S Like \"a\"\"b\"", "S Like 'O''*'", "S Like 'O''B*'", "S Like 'O''Brien*'",
                    "S Like 'O''Brien'", "S Like \"O'Brien\"", "S Like 'O'", "S Like 'O*'",
                ]));
            yield return RQ133DaoFindArguments.Read("backward-" + format, "r-q133-text-" + format,
                "Walk the same indexed and unindexed rows backward including equality, empty string, wildcard and accent controls.",
                p => Scan(p, true,
                [
                    "S = 'O''Brien'", "'O''Brien' = S", "S <> 'O''Brien'", "S Like 'O''B*'", "S Like 'O''Brien'",
                    "S Like '*O''B*'", "S Like '\u00e9*'", "S = ''", "'' = S", "S Like ''", "S Like '*'",
                ]));
        }
    }

    private static void Fresh(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (string source in new[] { "QuotedI", "QuotedU" })
        foreach (string test in new[] { "S Like '*'", "S Like 'O''B*'", "S = 'O''Brien'", "S Like 'O'", "S Like 'O''Brien'", "S Like 'Z'", "S Like ''" })
        {
            p.OpenRs("rs", "db", source, type).Call("rs", "FindFirst", A.Str(test))
                .Until("rs", "NoMatch", 20, b => b.Get("rs", "Collect", A.I4(0)).Call("rs", "FindNext", A.Str(test)))
                .Call("rs", "Close").Release("rs");
        }
    }

    private static void Scan(P p, bool backward, string[] criteria)
    {
        string first = backward ? "FindLast" : "FindFirst";
        string next = backward ? "FindPrevious" : "FindNext";
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            foreach (string source in new[] { "QuotedI", "QuotedU" })
            {
                p.OpenRs("rs", "db", source, type);
                foreach (string test in criteria)
                {
                    p.Call("rs", first, A.Str(test))
                        .Until("rs", "NoMatch", 20, b => b.Get("rs", "Collect", A.I4(0)).Call("rs", next, A.Str(test)));
                }
                p.Call("rs", "Close").Release("rs");
            }
        }
    }
}
