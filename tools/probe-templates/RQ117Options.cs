namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP, CUR-BULK. Test dbForwardOnly as an option, filtered
/// snapshots, and the population frontier just after a bulk read.</summary>
public sealed class RQ117Options : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("options-" + format, "r-def-cursor-dao-" + (format == "accdb" ? "main" : "mdb"),
                "Compare dbForwardOnly on three cursor types and ordinary unordered snapshots with indexed and residual filters.", Options);
            yield return Read("bulk-" + format, "r-q116-tbo-" + format,
                "Observe RecordCount before and after GetRows(501), a further MoveNext, return to first and MoveLast.", Bulk);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q117-dao-population", name, ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Options(P p)
    {
        const string source = "SELECT ID, N FROM T";
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
        {
            string rs = "forward" + type;
            p.OpenRs(rs, "db", source, type, A.I4(Dao.ForwardOnlyOpt))
                .Get(rs, "Type").Get(rs, "Bookmarkable").Get(rs, "RecordCount");
            for (int i = 0; i < 8; i++)
                p.Call(rs, "MoveNext").Get(rs, "RecordCount");
            p.Get(rs, "EOF").Call(rs, "Close").Release(rs);
        }

        foreach ((string rs, string condition) in new[]
        {
            ("key", "ID >= 3"),
            ("flag", "Fl = True"),
            ("joint", "ID >= 3 AND Fl = True"),
        })
        {
            p.OpenRs(rs, "db", source + " WHERE " + condition, Dao.OpenSnapshot)
                .Get(rs, "RecordCount")
                .Call(rs, "MoveNext").Get(rs, "RecordCount")
                .Call(rs, "MoveNext").Get(rs, "RecordCount")
                .Call(rs, "MovePrevious").Get(rs, "RecordCount")
                .Call(rs, "MoveLast").Get(rs, "RecordCount")
                .Call(rs, "Close").Release(rs);
        }
    }

    private static void Bulk(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            string rs = "bulk" + type;
            p.OpenRs(rs, "db", "SELECT X FROM Seq", type)
                .Get(rs, "RecordCount")
                .Call(rs, "GetRows", A.I4(501)).Get(rs, "RecordCount")
                .Call(rs, "MoveNext").Get(rs, "RecordCount")
                .Call(rs, "MoveFirst").Get(rs, "RecordCount")
                .Call(rs, "MoveLast").Get(rs, "RecordCount")
                .Call(rs, "Close").Release(rs);
        }
    }
}
