namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Wave 201 and 208 ordered outer joins. The fixtures
/// come from fresh ACE executions of the R109 and R115 ha0/hm0 setup statements.</summary>
public sealed class RQ119JoinControls : ICard
{
    private const string Card = "r-q119-dao-join-counts";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return DaoCountControl.Read(Card, "r109-outer-" + format, "r-q118-r109-matrix-" + format,
                "Wave 201. Compare ordered LEFT and RIGHT joins on the R109 tables without a WHERE clause.",
                ("left", "SELECT T.ID, T2.W FROM T LEFT JOIN T2 ON T.ID = T2.FK ORDER BY T.ID"),
                ("right", "SELECT T.ID, T2.W FROM T RIGHT JOIN T2 ON T.ID = T2.FK ORDER BY T2.ID"));

            yield return DaoCountControl.Read(Card, "r115-outer-" + format, "r-q119-r115-tbo-" + format,
                "Wave 208. Observe counts on ordered outer joins of Holdings and Shareholders independently of tie order.",
                ("right", "SELECT Shareholders.Name, Holdings.NoOfShares FROM Holdings RIGHT JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code ORDER BY Holdings.NoOfShares DESC"),
                ("left", "SELECT Holdings.ShareCode, Shareholders.Name FROM Holdings LEFT JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code ORDER BY Holdings.NoOfShares DESC"));
        }
    }
}
