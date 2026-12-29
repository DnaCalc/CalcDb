namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Invert name order in the tied
/// competition, then vary a tail direction and Null placement.</summary>
public sealed class RQ127InvertedFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q127-inverted-fixtures", "create-inverted-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Repeat Q127 EqualPair and EqualSingle with the pair named first alphabetically. Compare a competing mixed key and a single compound index containing Nulls.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q127-inverted-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("opened");
        Table("WithNulls");
        int id = 0;
        foreach (string row in new[] { "2,30", "1,20", "1,10", "3,5", "2,10", "1,20", "2,30", "1,10", "3,5" })
        {
            id++;
            Execute("row" + id, $"INSERT INTO WithNulls VALUES ({id}, {row})");
        }
        Table("InvertPair", "DESC");
        Table("InvertSingle", "DESC", singleFirst: true);
        Table("MixAsc", "ASC", mixed: true);
        Execute("nullTail", "INSERT INTO WithNulls VALUES (10, 1, NULL)");
        Execute("nullLead", "INSERT INTO WithNulls VALUES (11, NULL, 1)");
        Execute("nullBoth", "INSERT INTO WithNulls VALUES (12, NULL, NULL)");
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void Table(string table, string? direction = null, bool singleFirst = false, bool mixed = false)
        {
            Execute(table, $"CREATE TABLE {table} (ID LONG, A LONG, B LONG)");
            void Single() => Execute(table + "single", $"CREATE INDEX ZZ_Single ON {table} (A {direction})");
            if (singleFirst)
                Single();
            string columns = mixed ? "A, B DESC" : "A, B";
            Execute(table + "pair", $"CREATE INDEX AA_Pair ON {table} ({columns})");
            if (direction is null)
                return;
            if (!singleFirst)
                Single();
            string tail = mixed ? "B" : "A * 10";
            Execute(table + "data", $"INSERT INTO {table} (ID, A, B) SELECT ID, A, {tail} FROM WithNulls ORDER BY ID");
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
