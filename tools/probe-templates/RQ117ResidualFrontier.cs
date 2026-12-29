namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Locate the change of visible count to the exact next
/// row. Vary the unobserved initial jump to move the prefetch boundary independently.</summary>
public sealed class RQ117ResidualFrontier : ICard
{
    public IEnumerable<Probe> Probes()
    {
        yield return new Probe("r-q117-dao-population", "residual-frontier-accdb",
            ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"],
            "Count on each side of the observed residual transitions. Vary how many matches remain after an initial jump.", p =>
            {
                p.Files("before").Create().Modules("after-create").OpenDb();
                foreach ((string rs, int bound, int target) in new[] { ("low", 3, 201), ("medium", 7, 701), ("high", 8, 801) })
                {
                    p.OpenRs(rs, "db", Sql(bound), Dao.OpenDynaset);
                    for (int i = 1; i < target - 1; i++)
                        p.Call(rs, "MoveNext");
                    p.Get(rs, "RecordCount");
                    for (int j = 0; j < 3; j++)
                        p.Call(rs, "MoveNext").Get(rs, "RecordCount");
                    p.Call(rs, "Close").Release(rs);
                }

                // The Holder 7 predicate has 752 matches. Stop just short of, on and just beyond
                // 100 remaining matches, then compare MoveNext with a direct jump.
                foreach (int remaining in new[] { 101, 100, 99 })
                {
                    string rs = "remaining" + remaining;
                    p.OpenRs(rs, "db", Sql(7), Dao.OpenDynaset)
                        .Call(rs, "Move", A.I4(751 - remaining)).Get(rs, "RecordCount")
                        .Call(rs, "MoveNext").Get(rs, "RecordCount")
                        .Call(rs, "MoveNext").Get(rs, "RecordCount")
                        .Call(rs, "MoveLast").Get(rs, "RecordCount")
                        .Call(rs, "Close").Release(rs);
                }
                p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
            }) { Fixtures = [("main", "r-q116-tbo-accdb")] };
    }

    private static string Sql(int bound) => $"SELECT Code FROM Shareholders WHERE Code < 'H2' AND [Name] < 'Holder {bound}'";
}
