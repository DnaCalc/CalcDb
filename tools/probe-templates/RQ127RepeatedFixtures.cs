namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Keep repeated key pairs and physical
/// identities fixed while varying competition from the leading column.</summary>
public sealed class RQ127RepeatedFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q127-repeated-fixtures", "create-repeated-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Repeated (A,B) keys with and without a competing A index. Contrast a constant B per A with varying B. Use descending A to identify index choice.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q127-repeated-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("opened");
        Table("Repeats");
        int id = 0;
        foreach ((int a, int b) in new[] { (2, 30), (1, 20), (1, 10), (3, 5), (2, 10), (1, 20), (2, 30), (1, 10), (3, 5) })
        {
            id++;
            Execute("row" + id, $"INSERT INTO Repeats VALUES ({id}, {a}, {b})");
        }
        Table("PairDup", "ASC");
        Table("SingleDup", "ASC", singleFirst: true);
        Table("ReverseDup", "DESC");
        Table("EqualPair", "DESC", constant: true);
        Table("EqualSingle", "DESC", singleFirst: true, constant: true);
        Table("EqualAsc", "ASC", constant: true);
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void Table(string table, string? direction = null, bool singleFirst = false, bool constant = false)
        {
            Execute(table, $"CREATE TABLE {table} (ID LONG, A LONG, B LONG)");
            void Single() => Execute(table + "single", $"CREATE INDEX IX_A ON {table} (A {direction})");
            if (singleFirst)
                Single();
            Execute(table + "pair", $"CREATE INDEX IX_AB ON {table} (A, B)");
            if (direction is null)
                return;
            if (!singleFirst)
                Single();
            string tail = constant ? "A * 10" : "B";
            Execute(table + "data", $"INSERT INTO {table} (ID, A, B) SELECT ID, A, {tail} FROM Repeats ORDER BY ID");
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
