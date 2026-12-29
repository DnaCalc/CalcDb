namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Separate DAO's visible RecordCount from how far a
/// residual predicate has been evaluated in the primary-key candidate range.</summary>
public sealed class RQ117ResidualWindow : ICard
{
    public IEnumerable<Probe> Probes()
    {
        yield return new Probe("r-q117-dao-population", "residual-window-accdb",
            ["R-CURSOR-1", "CUR-POP", "R-DAO-1", "R-SQL-1"],
            "Compare direct jumps with MoveNext through a primary-key range when a second, unindexed field excludes rows.", p =>
            {
                p.Files("before").Create().Modules("after-create").OpenDb();
                foreach (bool jump in new[] { true, false })
                {
                    // large-residual-accdb measured 752 matches for Holder 7 out of 1,112 candidate keys.
                    Walk(p, "medium", "[Name] < 'Holder 7'", jump, [2, 501, 502, 601, 751, 752, 753]);
                    Walk(p, "sparse", "[Name] IN ('Holder 0','Holder 3','Holder 4','Holder 5','Holder 28')",
                        jump, jump ? [4, 5, 6] : [2, 3, 4, 5, 6]);
                }
                Walk(p, "low", "[Name] < 'Holder 3'", true, [2, 101, 201]);
                Walk(p, "high", "[Name] < 'Holder 8'", true, [2, 501, 502, 751]);
                p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
            }) { Fixtures = [("main", "r-q116-tbo-accdb")] };
    }

    private static void Walk(P p, string label, string residual, bool jump, int[] positions)
    {
        string rs = label + (jump ? "Jump" : "Step");
        p.OpenRs(rs, "db", "SELECT Code FROM Shareholders WHERE Code < 'H2' AND " + residual, Dao.OpenDynaset)
            .Get(rs, "RecordCount");
        int last = 1;
        foreach (int position in positions)
        {
            if (jump && position - last > 1)
            {
                p.Call(rs, "Move", A.I4(position - last));
            }
            else
            {
                for (int i = last; i < position; i++)
                    p.Call(rs, "MoveNext");
            }
            p.Get(rs, "RecordCount").Get(rs, "EOF");
            last = position;
        }
        p.Call(rs, "MoveLast").Get(rs, "RecordCount").Call(rs, "Close").Release(rs);
    }
}
