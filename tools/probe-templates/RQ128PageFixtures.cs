namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER, R-SORT-3. Vary row counts, actual
/// Text length, index selectivity and uniqueness independently.</summary>
public sealed class RQ128PageFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return new Probe("r-q128-page-fixtures", "create-pages-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-SORT-3", "R-DAO-1"],
                "N and W have Text(200) with short and long actual contents. X adds a column and uses Text(100). Compare seven and eleven distinct k values with primary keys.",
                p => Create(p, format)) { CreatesFixture = true };
            yield return new Probe("r-q128-page-fixtures", "create-ratios-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-SORT-3", "R-DAO-1"],
                "Compare ratios near two to one and above, including different distinct counts and page counts.",
                p => Create(p, format, ratios: true)) { CreatesFixture = true };
        }
    }

    private static void Create(P p, string format, bool ratios = false)
    {
        string fixture = ratios ? "ratios" : "pages";
        string file = $"r-q128-{fixture}-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("created", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("created", "Close").Release("created");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("opened");
        Execute("seed", "CREATE TABLE Seed (id LONG)");
        Execute("one", "INSERT INTO Seed VALUES (1)");
        foreach (int delta in new[] { 1, 2, 4, 8, 16, 32 })
            Execute("add" + delta, $"INSERT INTO Seed (id) SELECT id + {delta} FROM Seed WHERE id <= {Math.Min(delta, 36 - delta)}");

        if (ratios)
        {
            foreach (int n in new[] { 12, 14, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 35, 36 })
                Table("N" + n, n, 1);
            Table("R14", 14, 1, keys: 11);
            Table("R30", 30, 1, keys: 11);
            Table("R33", 33, 1, keys: 11);
            Table("W14", 14, 180);
            Table("W30", 30, 85);
        }
        else
        {
            Table("N12", 12, 1);
            Table("N16", 16, 1);
            Table("N32", 32, 1);
            Table("N36", 36, 1);
            Table("W16", 16, 180);
            Table("W32", 32, 85);
            Table("W36", 36, 68);
            Table("R16", 16, 1, keys: 11);
            Table("R32", 32, 85, keys: 11);
            Table("X12", 12, 18, extra: true);
            Table("X32", 32, 79, extra: true);
            Table("P16", 16, 1, primary: true);
            Table("P32", 32, 85, primary: true);
        }
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void Table(string table, int count, int length, int keys = 7, bool extra = false, bool primary = false)
        {
            string key = primary ? $" CONSTRAINT PK_{table} PRIMARY KEY" : "";
            string tail = extra ? "b TEXT(100), v LONG" : "b TEXT(200)";
            Execute(table, $"CREATE TABLE {table} (id LONG, k LONG{key}, {tail})");
            if (!primary)
                Execute(table + "Index", $"CREATE INDEX IX_{table} ON {table} (k)");
            string value = primary ? "id" : $"1 + ((id * 5) Mod {keys})";
            string suffix = extra ? ", id + 100" : "";
            string columns = extra ? "id, k, b, v" : "id, k, b";
            string order = count is 16 or 36 ? "DESC" : "ASC";
            string pad = new('x', length);
            Execute(table + "Rows", $"INSERT INTO {table} ({columns}) SELECT id, {value}, '{pad}'{suffix} FROM Seed WHERE id <= {count} ORDER BY id {order}");
        }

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
