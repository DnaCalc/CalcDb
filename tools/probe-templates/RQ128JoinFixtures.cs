namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER, R-SORT-3. Preserve the exact Ma, Mb and Mp
/// statements from DynasetOrderTests. Vary storage order independently of keys
/// and repeat the same duplicate keys in narrow and wide rows.</summary>
public sealed class RQ128JoinFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q128-join-fixtures", "create-joins-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-SORT-3", "R-DAO-1"],
                "Two duplicate-only tables, ascending, reversed and shuffled primary keys, then narrow and wide duplicate tables in opposite storage orders.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q128-joins-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("beforeDdl");
        Execute("Ma", "CREATE TABLE Ma (k LONG, t TEXT(4))");
        Execute("MaIndex", "CREATE INDEX IX_Ma ON Ma (k)");
        Execute("Mb", "CREATE TABLE Mb (k LONG, u TEXT(4))");
        Execute("MbIndex", "CREATE INDEX IX_Mb ON Mb (k)");
        Execute("Ma1", "INSERT INTO Ma (k, t) VALUES (1, 'a1')");
        Execute("Ma2", "INSERT INTO Ma (k, t) VALUES (1, 'a2')");
        Execute("Mb1", "INSERT INTO Mb (k, u) VALUES (1, 'b1')");
        Execute("Mb2", "INSERT INTO Mb (k, u) VALUES (1, 'b2')");
        Execute("Mp", "CREATE TABLE Mp (a LONG CONSTRAINT PK_Mp PRIMARY KEY, b TEXT(200))");
        string pad = new('x', 190);
        for (int i = 1; i <= 30; i++)
            Execute("Mp" + i, $"INSERT INTO Mp (a, b) VALUES ({i}, '{pad}')");

        Execute("Mr", "CREATE TABLE Mr (a LONG CONSTRAINT PK_Mr PRIMARY KEY, b TEXT(200))");
        Execute("MrRows", "INSERT INTO Mr (a, b) SELECT a, b FROM Mp ORDER BY a DESC");
        Execute("Ms", "CREATE TABLE Ms (a LONG CONSTRAINT PK_Ms PRIMARY KEY, b TEXT(200))");
        Execute("MsRows", "INSERT INTO Ms (a, b) SELECT a, b FROM Mp WHERE a <= 23 ORDER BY (a * 7) Mod 23");
        foreach (string table in new[] { "Nx", "Ny", "Wx", "Wy" })
        {
            bool wide = table[0] == 'W';
            bool reverse = table[1] == 'y';
            string extra = wide ? ", b TEXT(200)" : "";
            Execute(table, $"CREATE TABLE {table} (id LONG, k LONG{extra})");
            Execute(table + "Index", $"CREATE INDEX IX_{table} ON {table} (k)");
            string columns = wide ? ", b" : "";
            string order = reverse ? "WHERE a <= 23 ORDER BY a DESC" : "ORDER BY a";
            Execute(table + "Rows", $"INSERT INTO {table} (id, k{columns}) SELECT a, 1 + ((a * 7) Mod 11){columns} FROM Mp {order}");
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
                .NativeRead("pages", 0, 1048576, keep: true).NativeClose("pages");
    }
}
