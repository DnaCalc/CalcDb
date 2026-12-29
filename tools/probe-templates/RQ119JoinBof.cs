namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Wave 200's two-row INNER JOIN at BOF after
/// discovering the whole result. Use the same R109 setup as the outer join controls.</summary>
public sealed class RQ119JoinBof : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return new Probe("r-q119-dao-join-counts", "r109-bof-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"],
                "Read RecordCount after MoveLast, at BOF after MoveFirst and MovePrevious, and on returning to each joined row.", p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb();
                    foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                    {
                        string rs = "joined" + type;
                        p.OpenRs(rs, "db", "SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK", type)
                            .Call(rs, "MoveLast").Get(rs, "RecordCount")
                            .Call(rs, "MoveFirst").Call(rs, "MovePrevious").Get(rs, "BOF").Get(rs, "RecordCount")
                            .Call(rs, "MoveFirst").Get(rs, "BOF").Get(rs, "RecordCount")
                            .Call(rs, "MoveNext").Get(rs, "RecordCount")
                            .Call(rs, "MoveNext").Get(rs, "EOF").Get(rs, "RecordCount")
                            .Call(rs, "Close").Release(rs);
                    }
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", "r-q118-r109-matrix-" + format)] };
        }
    }
}
