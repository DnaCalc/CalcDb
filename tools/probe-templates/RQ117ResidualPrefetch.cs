namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. The separate residual-window-accdb observations establish
/// the three filtered sizes. Compare many MoveNext calls and a single jump to the same position.</summary>
public sealed class RQ117ResidualPrefetch : ICard
{
    public IEnumerable<Probe> Probes()
    {
        yield return new Probe("r-q117-dao-population", "residual-prefetch-accdb",
            ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"],
            "Sample RecordCount during sequential movement and after a direct jump to the penultimate row of each residual selection.", p =>
            {
                p.Files("before").Create().Modules("after-create").OpenDb();
                foreach ((string name, int bound, int rows, int stride, int tail) in new[]
                {
                    ("low", 3, 222, 5, 21),
                    ("medium", 7, 752, 10, 45),
                    ("high", 8, 872, 10, 45),
                })
                {
                    string sql = $"SELECT Code FROM Shareholders WHERE Code < 'H2' AND [Name] < 'Holder {bound}'";
                    string step = name + "Step";
                    p.OpenRs(step, "db", sql, Dao.OpenDynaset).Get(step, "RecordCount");
                    for (int position = 2; position <= rows; position++)
                    {
                        p.Call(step, "MoveNext");
                        if (position == 2 || position % stride == 0 || position > rows - tail)
                            p.Get(step, "RecordCount");
                    }
                    Finish(p, step);

                    string jump = name + "Jump";
                    p.OpenRs(jump, "db", sql, Dao.OpenDynaset).Get(jump, "RecordCount")
                        .Call(jump, "Move", A.I4(rows - 2)).Get(jump, "RecordCount")
                        .Call(jump, "MoveNext").Get(jump, "RecordCount");
                    Finish(p, jump);
                }
                p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
            }) { Fixtures = [("main", "r-q116-tbo-accdb")] };
    }

    private static void Finish(P p, string rs) =>
        p.Get(rs, "EOF").Call(rs, "MoveNext").Get(rs, "RecordCount").Get(rs, "EOF")
            .Call(rs, "MoveLast").Get(rs, "RecordCount").Call(rs, "Close").Release(rs);
}
