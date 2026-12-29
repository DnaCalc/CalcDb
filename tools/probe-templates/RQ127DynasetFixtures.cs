namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Reuse the seven Q109 TCPK key pairs, with
/// numeric ID marking insertion order. Vary index definitions only.</summary>
public sealed class RQ127DynasetFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q127-dynaset-fixtures", "create-pairs-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Identical Long pairs inserted out of index order. Vary direction, primary key, competition with a single-column index and index creation order.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q127-pairs-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("beforeDdl");
        Table("SecAsc", "CREATE INDEX IX_AB ON SecAsc (A, B)");
        Table("SecMix", "CREATE INDEX IX_AB ON SecMix (A, B DESC)");
        Table("SecDesc", "CREATE INDEX IX_AB ON SecDesc (A DESC, B)");
        Table("PairFirst", "CREATE INDEX IX_AB ON PairFirst (A, B)", "CREATE INDEX IX_A ON PairFirst (A)");
        Table("SingleFirst", "CREATE INDEX IX_A ON SingleFirst (A)", "CREATE INDEX IX_AB ON SingleFirst (A, B)");
        Table("PkMix", "CREATE INDEX PK_AB ON PkMix (A, B DESC) WITH PRIMARY");
        Table("PkBoth", "CREATE INDEX PK_AB ON PkBoth (A, B) WITH PRIMARY", "CREATE INDEX IX_A ON PkBoth (A)");
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void Table(string table, params string[] indexes)
        {
            Execute(table, $"CREATE TABLE {table} (ID LONG, A LONG, B LONG)");
            for (int i = 0; i < indexes.Length; i++)
                Execute(table + "index" + i, indexes[i]);
            if (table == "SecAsc")
            {
                int id = 0;
                foreach ((int a, int b) in new[] { (2, 30), (1, 20), (1, 10), (1, 15), (3, 5), (2, 10), (1, 25) })
                {
                    id++;
                    Execute("row" + id, $"INSERT INTO SecAsc VALUES ({id}, {a}, {b})");
                }
            }
            else
            {
                Execute(table + "rows", $"INSERT INTO {table} (ID, A, B) SELECT ID, A, B FROM SecAsc ORDER BY ID");
            }
        }

        void Execute(string label, string sql)
        {
            p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
            Pages(label);
        }

        void Pages(string label) =>
            p.FilePages(label).NativeOpen("pages", "work:" + file, Win.GenericRead, Win.ShareAll)
                .NativeRead("pages", 0, 524288, keep: true).NativeClose("pages");
    }
}
