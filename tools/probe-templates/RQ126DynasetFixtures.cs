namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP, PAR-ORDER. Exact Xi table, index and insertion
/// order from DynasetOrderTests. Preserve all pages around each statement.</summary>
public sealed class RQ126DynasetFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q126-dynaset-fixtures", "create-xi-" + format,
                ["R-CURSOR-1", "CUR-POP", "PAR-ORDER", "R-DAO-1"],
                "Create Xi with a nonunique index on b, no primary key, and four distinct b values out of order.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q126-xi-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("beforeDdl");
        Execute("table", "CREATE TABLE Xi (a LONG, b LONG, c TEXT(6))");
        Execute("index", "CREATE INDEX IX_Xi_B ON Xi (b)");
        int a = 0;
        foreach (int b in new[] { 5, 2, 8, 4 })
        {
            a++;
            Execute("row" + a, $"INSERT INTO Xi (a, b, c) VALUES ({a}, {b}, 'r{a}')");
        }
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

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
