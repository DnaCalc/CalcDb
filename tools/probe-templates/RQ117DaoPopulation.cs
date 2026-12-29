namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Read-only query population before and after discovery and reversal.
/// Keep the movement sequence identical across the frozen ACCDB and Jet 4 MDB twins.</summary>
public sealed class RQ117DaoPopulation : ICard
{
    private const string Card = "r-q117-dao-population";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursorFixture = "r-def-cursor-dao-" + (format == "accdb" ? "main" : "mdb");
            yield return Read("edges-" + format, cursorFixture,
                "Compare DISTINCT direction and filter column. Observe empty residual matches and intersections of two indexed ranges.", Edges);
            yield return Read("empty-first-" + format, cursorFixture,
                "Observe MoveFirst on an empty unordered dynaset and read RecordCount and boundary flags again.", EmptyFirst);
            yield return Read("plain-" + format, "r-txn-1b-main-" + format,
                "Plain SELECT RecordCount by position. Vary order, range, empty and singleton results, and cursor type.", Plain);
            yield return Read("projection-" + format, "r-def-cursor-dao-" + (format == "accdb" ? "main" : "mdb"),
                "RecordCount for indexed and unindexed DISTINCT and TOP queries. Vary projection, filter, sort and limit.", Projection);
            yield return Read("boundaries-" + format, "r-def-cursor-dao-" + (format == "accdb" ? "main" : "mdb"),
                "RecordCount at BOF before discovery, on returning to the first row, and after MoveLast. Vary index coverage and filters.", Boundaries);
            yield return Read("controls-" + format, "r-q116-tbo-" + format,
                "Separate physical order, index coverage, filtering and cursor type at rows 501 and 502. Test a compound index and its prefix.", Controls);
            yield return Read("residual-" + format, "r-def-cursor-dao-" + (format == "accdb" ? "main" : "mdb"),
                "Observe how a residual predicate changes unordered counts. Compare DISTINCT on primary, unique and nonunique keys.", Residual);
            yield return Read("jumps-" + format, "r-q116-tbo-" + format,
                "Measure a direct Move(502) before observing any count, and the last short chunk of an indexed range.", Jumps);
            yield return Read("large-" + format, "r-q116-tbo-" + format,
                "RecordCount after first discovery, a jump to rows 501 and 502, reversal and MoveLast on large query sources.", Large);
        }
        yield return Read("large-residual-accdb", "r-q116-tbo-accdb",
            "Observe a primary key range with and without an additional non-indexed filter through the first 500-row boundary.", LargeResidual);
        foreach (string fixture in new[] { "tbo-accdb", "bulk-accdb", "many-accdb", "repeat-accdb" })
        {
            yield return Read("keys-" + fixture, "r-q116-" + fixture,
                "Compare DISTINCT over a nonunique text index with repeated and distinct values at two table sizes.", DistinctKeys);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> query) =>
        new(Card, name, ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            query(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Plain(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenForwardOnly })
        {
            Walk(p, "all", "SELECT ID, V FROM T", type, 5);
            Walk(p, "range", "SELECT ID, V FROM T WHERE ID >= 3", type, 3);
            Walk(p, "one", "SELECT ID, V FROM T WHERE ID = 2", type, 1);
            Walk(p, "empty", "SELECT ID, V FROM T WHERE ID < 0", type, 0);
            Walk(p, "other", "SELECT ID, V FROM R", type, 8);
        }
        Walk(p, "ordered", "SELECT ID, V FROM T ORDER BY ID", Dao.OpenForwardOnly, 5);
        Walk(p, "filtered", "SELECT ID, V FROM T WHERE ID > 0 ORDER BY ID", Dao.OpenForwardOnly, 5);
        Walk(p, "desc", "SELECT V FROM T WHERE ID >= 2 ORDER BY V DESC", Dao.OpenForwardOnly, 4);
        Walk(p, "none", "SELECT ID, V FROM T WHERE ID < 0 ORDER BY ID", Dao.OpenForwardOnly, 0);
        Walk(p, "all", "SELECT ID, V FROM T", Dao.OpenSnapshot, 5);
    }

    private static void Projection(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Walk(p, "indexed", "SELECT DISTINCT N FROM T ORDER BY N", type, 7);
            Walk(p, "heap", "SELECT DISTINCT A FROM H ORDER BY A", type, 3);
            Walk(p, "pair", "SELECT DISTINCT N, ID FROM T ORDER BY N, ID", type, 8);
            Walk(p, "filtered", "SELECT DISTINCT N FROM T WHERE ID <= 5 ORDER BY N", type, 4);
            Walk(p, "top", "SELECT TOP 3 ID, N FROM T ORDER BY N DESC, ID", type, 3);
            Walk(p, "pk", "SELECT TOP 2 ID, V FROM PA ORDER BY ID", type, 2);
            Walk(p, "tied", "SELECT TOP 4 ID, N FROM T ORDER BY N", type, 5);
            Walk(p, "expr", "SELECT TOP 5 ID, Left(S, 10) AS Pfx FROM T ORDER BY S, ID", type, 5);
            Walk(p, "short", "SELECT TOP 5 ID FROM T WHERE ID >= 6 ORDER BY ID", type, 3);
            Walk(p, "text", "SELECT TOP 2 S FROM T ORDER BY S", type, 2);
        }
    }

    private static void Walk(P p, string name, string sql, int type, int rows)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
        if (rows != 0)
        {
            for (int i = 0; i < rows; i++)
            {
                MoveAndCount(p, rs, "MoveNext");
                if (i == 1 && rows > 2 && type != Dao.OpenForwardOnly)
                {
                    MoveAndCount(p, rs, "MovePrevious");
                    MoveAndCount(p, rs, "MoveNext");
                }
            }
            p.Get(rs, "EOF");
            if (type != Dao.OpenForwardOnly)
            {
                MoveAndCount(p, rs, "MovePrevious");
                MoveAndCount(p, rs, "MoveFirst");
                MoveAndCount(p, rs, "MovePrevious");
                p.Get(rs, "BOF");
                MoveAndCount(p, rs, "MoveLast");
            }
        }
        p.Call(rs, "Close").Release(rs);
    }

    private static void Large(P p)
    {
        foreach ((string name, string sql, int type) in new[]
        {
            ("heap", "SELECT X FROM Seq", Dao.OpenDynaset),
            ("pk", "SELECT Code FROM Shareholders", Dao.OpenDynaset),
            ("filtered", "SELECT X FROM Seq WHERE X < 2048", Dao.OpenDynaset),
            ("ordered", "SELECT Code FROM Shareholders ORDER BY Code", Dao.OpenDynaset),
            ("snapshot", "SELECT X FROM Seq", Dao.OpenSnapshot),
            ("distinct", "SELECT DISTINCT X FROM Seq ORDER BY X", Dao.OpenSnapshot),
            ("distinctD", "SELECT DISTINCT Code FROM Shareholders ORDER BY Code", Dao.OpenDynaset),
            ("top", "SELECT TOP 1200 X FROM Seq ORDER BY X", Dao.OpenSnapshot),
            ("topD", "SELECT TOP 1200 Code FROM Shareholders ORDER BY Code", Dao.OpenDynaset),
        })
        {
            p.OpenRs(name, "db", sql, type).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            MoveAndCount(p, name, "MoveNext");
            p.Call(name, "Move", A.I4(498)).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            MoveAndCount(p, name, "MoveFirst");
            MoveAndCount(p, name, "MoveLast");
            MoveAndCount(p, name, "MovePrevious");
            p.Call(name, "Close").Release(name);
        }
    }

    private static void Boundaries(P p)
    {
        foreach ((string name, string sql, int type) in new[]
        {
            ("unordered", "SELECT ID, N FROM T", Dao.OpenDynaset),
            ("indexed", "SELECT ID, N FROM T WHERE N >= 30", Dao.OpenDynaset),
            ("scan", "SELECT ID, N FROM T WHERE Fl = True", Dao.OpenDynaset),
            ("residual", "SELECT ID, N FROM T WHERE ID > 0 AND Fl = True", Dao.OpenDynaset),
        })
        {
            Reverse(p, name, sql, type);
        }

        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Reverse(p, "distinct", "SELECT DISTINCT N FROM T ORDER BY N", type);
            Reverse(p, "unique", "SELECT DISTINCT ID FROM T ORDER BY ID", type);
            Reverse(p, "range", "SELECT DISTINCT N FROM T WHERE N >= 30 ORDER BY N", type);
            Reverse(p, "unindexed", "SELECT DISTINCT D FROM T ORDER BY D", type);
            Reverse(p, "top", "SELECT TOP 3 ID, N FROM T ORDER BY N DESC, ID", type);
            Reverse(p, "topKey", "SELECT TOP 4 ID, N FROM T ORDER BY ID", type);
            Reverse(p, "topCalc", "SELECT TOP 4 ID, N FROM T ORDER BY ID + 1", type);
            Reverse(p, "topWhere", "SELECT TOP 4 ID, N FROM T WHERE Fl = True ORDER BY ID", type);
            Reverse(p, "topFilter", "SELECT TOP 4 ID, N FROM T WHERE ID >= 3 ORDER BY ID", type);
            Walk(p, "emptyDistinct", "SELECT DISTINCT N FROM T WHERE ID < 0 ORDER BY N", type, 0);
            Walk(p, "emptyTop", "SELECT TOP 3 ID, N FROM T WHERE ID < 0 ORDER BY ID", type, 0);
        }
        Walk(p, "basic", "SELECT ID, N FROM T", Dao.OpenForwardOnly, 8);
        Walk(p, "calc", "SELECT ID, 1 / (ID - 2) AS Q FROM T", Dao.OpenForwardOnly, 8);
    }

    private static void Reverse(P p, string name, string sql, int type)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount");
        MoveAndCount(p, rs, "MovePrevious");
        p.Get(rs, "BOF");
        MoveAndCount(p, rs, "MoveFirst");
        MoveAndCount(p, rs, "MoveNext");
        MoveAndCount(p, rs, "MoveNext");
        MoveAndCount(p, rs, "MoveFirst");
        MoveAndCount(p, rs, "MoveLast");
        MoveAndCount(p, rs, "MoveFirst");
        p.Call(rs, "Close").Release(rs);
    }

    private static void Controls(P p)
    {
        const string seq = "SELECT X FROM Seq";
        const string code = "SELECT Code FROM Shareholders";
        foreach ((string name, string sql, int type) in new[]
        {
            ("range", code + " WHERE Code >= 'H1'", Dao.OpenDynaset),
            ("scan", code + " WHERE CountryCode = 'ZA'", Dao.OpenDynaset),
            ("heapRange", seq + " WHERE X >= 0", Dao.OpenDynaset),
            ("distinctD", "SELECT DISTINCT X FROM Seq ORDER BY X", Dao.OpenDynaset),
            ("distinctS", "SELECT DISTINCT Code FROM Shareholders ORDER BY Code", Dao.OpenSnapshot),
            ("distinctIndex", "SELECT DISTINCT ShareholderCode FROM Holdings ORDER BY ShareholderCode", Dao.OpenDynaset),
            ("topD", "SELECT TOP 1200 X FROM Seq ORDER BY X", Dao.OpenDynaset),
            ("topS", "SELECT TOP 1200 Code FROM Shareholders ORDER BY Code", Dao.OpenSnapshot),
            ("topRange", "SELECT TOP 1200 X FROM Seq WHERE X >= 0 ORDER BY X", Dao.OpenSnapshot),
            ("forward", seq, Dao.OpenForwardOnly),
            ("forwardKey", code + " ORDER BY Code", Dao.OpenForwardOnly),
        })
        {
            p.OpenRs(name, "db", sql, type).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            p.Call(name, "Move", A.I4(499)).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            if (type != Dao.OpenForwardOnly)
            {
                MoveAndCount(p, name, "MoveLast");
            }
            p.Call(name, "Close").Release(name);
        }
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Reverse(p, "compound", "SELECT DISTINCT ShareCode, [Date] FROM Holdings ORDER BY ShareCode, [Date]", type);
            Reverse(p, "prefix", "SELECT DISTINCT ShareCode FROM Holdings ORDER BY ShareCode", type);
        }
    }

    private static void Residual(P p)
    {
        foreach ((string name, string predicate) in new[]
        {
            ("key", "ID >= 3"),
            ("flag", "Fl = True"),
            ("joint", "ID >= 3 AND Fl = True"),
            ("reverse", "Fl = True AND ID >= 3"),
            ("other", "ID >= 3 AND Fl = False"),
            ("secondaryRange", "N >= 30 AND Fl = True"),
            ("twoKeys", "ID >= 3 AND N < 50"),
            ("scan", "ID + 0 >= 3 AND Fl = True"),
        })
        {
            p.OpenRs(name, "db", "SELECT ID, N FROM T WHERE " + predicate, Dao.OpenDynaset).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            MoveAndCount(p, name, "MovePrevious");
            MoveAndCount(p, name, "MoveLast");
            p.Call(name, "Close").Release(name);
        }

        foreach ((string name, string field, string order) in new[]
        {
            ("primary", "ID", "ID"),
            ("unique", "Cd", "Cd"),
            ("nonunique", "S", "S"),
            ("descending", "S", "S DESC"),
            ("number", "N", "N"),
            ("reversed", "N", "N DESC"),
        })
        {
            p.OpenRs(name, "db", $"SELECT DISTINCT {field} FROM T ORDER BY {order}", Dao.OpenDynaset)
                .Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            MoveAndCount(p, name, "MoveLast");
            p.Call(name, "Close").Release(name);
        }
    }

    private static void DistinctKeys(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Reverse(p, "asc", "SELECT DISTINCT ShareholderCode FROM Holdings ORDER BY ShareholderCode", type);
            Reverse(p, "desc", "SELECT DISTINCT ShareholderCode FROM Holdings ORDER BY ShareholderCode DESC", type);
            Reverse(p, "pair", "SELECT DISTINCT ShareholderCode, ShareCode FROM Holdings ORDER BY ShareholderCode, ShareCode", type);
        }
    }

    private static void Jumps(P p)
    {
        foreach ((string name, string sql, int type) in new[]
        {
            ("heap", "SELECT X FROM Seq", Dao.OpenDynaset),
            ("indexed", "SELECT Code FROM Shareholders", Dao.OpenDynaset),
            ("ordered", "SELECT Code FROM Shareholders ORDER BY Code", Dao.OpenDynaset),
            ("snapshot", "SELECT X FROM Seq", Dao.OpenSnapshot),
            ("forward", "SELECT X FROM Seq", Dao.OpenForwardOnly),
        })
        {
            p.OpenRs(name, "db", sql, type);
            p.Call(name, "Move", A.I4(502)).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            p.Call(name, "Move", A.I4(9480)).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            p.Call(name, "Move", A.I4(15)).Get(name, "RecordCount");
            MoveAndCount(p, name, "MoveNext");
            p.Get(name, "EOF").Call(name, "Close").Release(name);
        }

        // H0, H1, H10..19, H100..199 and H1000..1999 lie below H2 on the General primary key.
        foreach (bool ordered in new[] { false, true })
        {
            string id = ordered ? "orderedEnd" : "rangeEnd";
            string sql = "SELECT Code FROM Shareholders WHERE Code < 'H2'" + (ordered ? " ORDER BY Code" : "");
            p.OpenRs(id, "db", sql, Dao.OpenDynaset).Get(id, "RecordCount");
            MoveAndCount(p, id, "MoveNext");
            for (int i = 0; i < 2; i++)
            {
                p.Call(id, "Move", A.I4(499)).Get(id, "RecordCount");
                MoveAndCount(p, id, "MoveNext");
            }
            MoveAndCount(p, id, "MoveLast");
            p.Call(id, "Close").Release(id);
        }
    }

    private static void Edges(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            foreach ((string name, string sql) in new[]
            {
                ("ascending", "SELECT DISTINCT ID FROM T ORDER BY ID"),
                ("descending", "SELECT DISTINCT ID FROM T ORDER BY ID DESC"),
                ("whereID", "SELECT DISTINCT ID FROM T WHERE ID >= 3 ORDER BY ID"),
                ("whereN", "SELECT DISTINCT ID FROM T WHERE N >= 30 ORDER BY ID"),
                ("numberID", "SELECT DISTINCT N FROM T WHERE ID >= 3 ORDER BY N"),
                ("numberN", "SELECT DISTINCT N FROM T WHERE N >= 30 ORDER BY N"),
            })
            {
                string rs = name + type;
                p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount");
                MoveAndCount(p, rs, "MoveNext");
                MoveAndCount(p, rs, "MoveLast");
                p.Call(rs, "Close").Release(rs);
            }
        }

        foreach ((string rs, string predicate) in new[]
        {
            ("oneRange", "ID >= 8 AND Fl = True"),
            ("twoRanges", "ID >= 6 AND N < 60 AND Fl = True"),
            ("twoMatch", "ID >= 3 AND N < 60 AND Fl = True"),
            ("twoIndexed", "ID >= 3 AND N < 60"),
        })
        {
            p.OpenRs(rs, "db", "SELECT ID, N FROM T WHERE " + predicate, Dao.OpenDynaset)
                .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
            if (rs is "twoMatch" or "twoIndexed")
            {
                MoveAndCount(p, rs, "MoveNext");
                MoveAndCount(p, rs, "MoveLast");
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void EmptyFirst(P p)
    {
        p.OpenRs("empty", "db", "SELECT ID, N FROM T WHERE ID < 0", Dao.OpenDynaset)
            .Get("empty", "RecordCount").Get("empty", "BOF").Get("empty", "EOF");
        MoveAndCount(p, "empty", "MoveFirst");
        p.Get("empty", "BOF").Get("empty", "EOF").Call("empty", "Close").Release("empty");
    }

    private static void LargeResidual(P p)
    {
        foreach ((string rs, string extra) in new[] { ("plain", ""), ("residual", " AND [Name] < 'Holder 7'") })
        {
            p.OpenRs(rs, "db", "SELECT Code FROM Shareholders WHERE Code < 'H2'" + extra, Dao.OpenDynaset)
                .Get(rs, "RecordCount");
            MoveAndCount(p, rs, "MoveNext");
            p.Call(rs, "Move", A.I4(499)).Get(rs, "RecordCount");
            MoveAndCount(p, rs, "MoveNext");
            MoveAndCount(p, rs, "MoveLast");
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void MoveAndCount(P p, string rs, string move) => p.Call(rs, move).Get(rs, "RecordCount");
}
