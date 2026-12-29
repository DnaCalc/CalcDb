namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-FIND. Vary a Find's start, direction and
/// predicate independently on the same stationary five rows. Capture the
/// error collection before a position or row read can change it.</summary>
public sealed class RQ132DaoFindState : ICard
{
    private const string Absent = "ID = 99";
    private const string Unknown = "NoSuch = 1";
    private const string Syntax = "V = (40";
    private const string Divide = @"100 \ (ID - 3) > 1000";
    private static readonly string[] Methods = ["FindFirst", "FindLast", "FindNext", "FindPrevious"];
    private enum Start { First, Middle, Last, Bof, Eof, Empty, PriorMiss }

    public IEnumerable<Probe> Probes()
    {
        yield return Read("gaps-accdb", "accdb",
            "On M the surviving primary keys are 101–199 and 321–449. Compare absent lower, interior and upper keys with nearby hits.",
            p => Keys(p, "M", [0, 101, 102, 199, 250, 321, 449, 500]), "r-cursor-1-pages");
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("keys-" + format, format,
                "Compare fresh primary key searches before, inside and after the key range. Include the first, second and last keys.",
                p => Keys(p, "TRc", [0, 1, 2, 5, 6]));
            yield return Read("swapped-" + format, format,
                "Put the same primary key on the right of the equality. Include a value above the signed Integer range.",
                p => Keys(p, "TRc", [0, 1, 2, 5, 6, 40000], swapped: true));
            foreach (bool named in new[] { true, false })
            {
                string suffix = (named ? "-named-" : "-sql-") + format;
                yield return Read("miss" + suffix, format,
                    "No matching ID. Compare first, interior and last starts in each direction, then recover with a successful Find.",
                    p => Matrix(p, named, Absent, [Start.First, Start.Middle, Start.Last], recover: true));
                yield return Read("name" + suffix, format,
                    "Unknown field. Compare first, interior and last positions and a previous miss.",
                    p => Matrix(p, named, Unknown, [Start.First, Start.Middle, Start.Last, Start.PriorMiss]));
                yield return Read("syntax" + suffix, format,
                    "Unclosed parenthesis. Compare an interior start and a previous miss.",
                    p => Matrix(p, named, Syntax, [Start.Middle, Start.PriorMiss]));
                yield return Read("evaluate" + suffix, format,
                    "Row-dependent integer division by zero on ID 3. Compare a search that passes that row with one that cannot reach it.",
                    p => Matrix(p, named, Divide, [Start.First, Start.Middle, Start.Last, Start.PriorMiss]));
                yield return Read("edges" + suffix, format,
                    "Search from BOF and EOF for a present and an absent key. Compare the resulting position and NoMatch.",
                    p =>
                    {
                        Matrix(p, named, "ID = 3", [Start.Bof, Start.Eof]);
                        Matrix(p, named, Absent, [Start.Bof, Start.Eof]);
                    });
                yield return Read("edge-errors" + suffix, format,
                    "Compare a binding and evaluation failure at BOF and EOF. Contrast absolute and relative searches.",
                    p =>
                    {
                        Matrix(p, named, Unknown, [Start.Bof, Start.Eof]);
                        Matrix(p, named, Divide, [Start.Bof, Start.Eof]);
                    });
                yield return Read("empty" + suffix, format,
                    "On an empty result compare valid, unknown, malformed and row-dependent criteria in all directions.",
                    p =>
                    {
                        foreach (string filter in new[] { Absent, Unknown, Syntax, Divide })
                            Matrix(p, named, filter, [Start.Empty]);
                    });
                yield return Read("matched" + suffix, format,
                    "Successful forward and backward searches from an interior row. Compare a match before and after an evaluation error.",
                    p => Matched(p, named));
                yield return Read("scan" + suffix, format,
                    "Fresh rowsets. Compare absent unindexed values and constant false with an absent primary key and a match at the first row.",
                    p => Scan(p, named));
                yield return Read("recovery" + suffix, format,
                    "After an absolute Find from BOF or EOF, compare position flags and the visible row before and after an inward move.",
                    p => Recovery(p, named));
            }
            yield return Read("refusal-" + format, format,
                "Compare valid and invalid criteria on a table-type or forward-only recordset. Check which error is reported first.", Refusal);
        }
    }

    private static Probe Read(string name, string format, string description, Action<P> run, string? fixture = null) =>
        new("r-q132-dao-find-state", name, ["R-CURSOR-1", "CUR-FIND", "CUR-POP", "R-DAO-1", "R-ERR-1", "R-EXPR-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture ?? "r-q122-ado-fixtures-trc-" + format)] };

    private static void Keys(P p, string table, int[] keys, bool swapped = false)
    {
        foreach (string source in new[] { table, $"SELECT ID, V FROM {table} ORDER BY ID" })
        foreach (string method in new[] { "FindFirst", "FindNext" })
        foreach (int key in keys)
        {
            string criterion = swapped ? $"{key} = ID" : $"ID = {key}";
            p.OpenRs("rs", "db", source, Dao.OpenDynaset).Call("rs", method, A.Str(criterion));
            State(p, "rs");
            p.Call("rs", "Close").Release("rs");
        }
    }

    private static string Source(bool named, bool empty)
    {
        string table = empty ? "TRcEmpty" : "TRc";
        return named ? table : $"SELECT ID, V FROM {table} ORDER BY ID";
    }

    private static void Matrix(P p, bool named, string filter, Start[] starts, bool recover = false)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (Start start in starts)
        foreach (string method in Methods)
        {
            string rs = method + start + type;
            p.OpenRs(rs, "db", Source(named, start == Start.Empty), type);
            switch (start)
            {
                case Start.Middle:
                case Start.PriorMiss:
                    p.Call(rs, "MoveNext");
                    if (start == Start.PriorMiss)
                        p.Call(rs, "FindNext", A.Str(Absent));
                    break;
                case Start.Last:
                    p.Call(rs, "MoveLast");
                    break;
                case Start.Bof:
                    p.Call(rs, "MoveFirst").Call(rs, "MovePrevious");
                    break;
                case Start.Eof:
                    p.Call(rs, "MoveLast").Call(rs, "MoveNext");
                    break;
            }
            State(p, rs, row: start is not (Start.Bof or Start.Eof or Start.Empty));
            p.Call(rs, method, A.Str(filter));
            if (filter is Unknown or Syntax or Divide)
                p.Errors();
            State(p, rs);
            if (recover)
            {
                p.Call(rs, "FindFirst", A.Str("ID = 3"));
                State(p, rs);
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Matched(P p, bool named)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (string method in Methods)
        {
            string rs = method + type;
            p.OpenRs(rs, "db", Source(named, false), type).Call(rs, "Move", A.I4(2));
            State(p, rs);
            p.Call(rs, method, A.Str("V = 20 OR V = 40"));
            State(p, rs);
            p.Call(rs, method, A.Str(Divide)).Errors();
            State(p, rs);
            p.Call(rs, method, A.Str("V > 0"));
            State(p, rs);
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Scan(P p, bool named)
    {
        foreach (string filter in new[] { "V = 990", "1 = 0", "ID = 1", "V = 10" })
            Matrix(p, named, filter, [Start.First]);
    }

    private static void Recovery(P p, bool named)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (bool before in new[] { true, false })
        foreach (bool first in new[] { true, false })
        foreach (string filter in new[] { Absent, Unknown })
        {
            string method = first ? "FindFirst" : "FindLast";
            string rs = method + (before ? "Bof" : "Eof") + type;
            p.OpenRs(rs, "db", Source(named, false), type)
                .Call(rs, before ? "MoveFirst" : "MoveLast").Call(rs, before ? "MovePrevious" : "MoveNext")
                .Call(rs, method, A.Str(filter));
            State(p, rs);
            p.Get(rs, "PercentPosition").Get(rs, "BOF").Get(rs, "EOF")
                .Call(rs, before ? "MoveNext" : "MovePrevious");
            State(p, rs);
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Refusal(P p)
    {
        foreach (int type in new[] { Dao.OpenTable, 8 })
        {
            string rs = "refused" + type;
            p.OpenRs(rs, "db", "TRc", type);
            foreach (string method in Methods)
            foreach (string filter in new[] { "ID = 3", Unknown, Syntax })
                p.Call(rs, method, A.Str(filter)).Errors().Get(rs, "Collect", A.I4(0)).Get(rs, "RecordCount");
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void State(P p, string rs, bool row = true)
    {
        p.Get(rs, "NoMatch").Get(rs, "BOF").Get(rs, "EOF").Get(rs, "AbsolutePosition").Get(rs, "RecordCount");
        if (row)
            p.Get(rs, "Collect", A.I4(0));
    }
}
