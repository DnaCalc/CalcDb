namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-PROV. Does opening a snapshot change the metadata
/// of fields already retrieved from its temporary QueryDef?</summary>
public sealed class RQ120QueryDefHeld : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return new Probe("r-q120-dao-field-info", "querydef-held-" + format,
                ["R-CURSOR-1", "CUR-PROV", "R-DAO-1", "DAO-PROP", "DAO-META"],
                "Keep each temporary QueryDef Field alive. Compare its metadata before OpenRecordset, during the snapshot and after Close.", p =>
                {
                    p.Files("before").Create().Modules("after-create").OpenDb(readOnly: false);
                    Observe(p, "scalar", "SELECT ID, ID + N AS SumTwo, N + 1 AS NextN, S & 'x' AS JoinedText FROM T", 4);
                    Observe(p, "distinct", "SELECT DISTINCT N, S FROM T", 2);
                    Observe(p, "grouped", "SELECT N, Count(*) AS C, Sum(ID) AS Total, Min(S) AS FirstText FROM T GROUP BY N", 4);
                    Observe(p, "union", "SELECT S FROM T UNION SELECT V FROM PA", 1);
                    Observe(p, "nested", "SELECT ID FROM (SELECT ID FROM T UNION ALL SELECT ID FROM PA) AS U", 1);
                    p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
                }) { Fixtures = [("main", fixture)] };
        }
    }

    private static void Observe(P p, string query, string sql, int width)
    {
        p.CallBind(query, "db", "CreateQueryDef", A.Str(""), A.Str(sql))
            .GetBind("fields", query, "Fields").Get("fields", "Count");
        for (int i = 0; i < width; i++)
            p.Item("field" + i, "fields", A.I4(i));
        Read(p, width);
        p.CallBind("rs", query, "OpenRecordset", A.I4(Dao.OpenSnapshot));
        Read(p, width);
        p.Call("rs", "Close").Release("rs");
        Read(p, width);
        for (int i = 0; i < width; i++)
            p.Release("field" + i);
        p.Release("fields").Call(query, "Close").Release(query);
    }

    private static void Read(P p, int width)
    {
        for (int i = 0; i < width; i++)
        {
            string field = "field" + i;
            p.Get(field, "Name").Get(field, "Type").Get(field, "Size").Get(field, "Attributes")
                .Get(field, "DataUpdatable").Get(field, "Required")
                .Get(field, "SourceTable").Get(field, "SourceField");
        }
    }
}
