namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-FIND. Reproduce Q89 Tx and supply rows
/// matching every ambiguous quoted or non-ASCII literal in the follow-up.</summary>
public sealed class RQ133FindFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q133-find-fixtures", "create-text-" + format,
                ["R-CURSOR-1", "CUR-FIND", "R-DAO-1", "R-EXPR-1"],
                "Q89 Tx (Null and empty), plus quoted, accented and wildcard values in QuotedI. For each retain a twin without the secondary Text index.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q133-text-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("opened");
        Pair("Tx", "Tu", ["Alpha", "beta", "Beta", "Gamma", null, ""]);
        Pair("QuotedI", "QuotedU", ["Alpha", "O'Brien", "a\"b", "a'b", "O''Brien", "O'Brien Jr", "\u00e9clair", "Ecole", "\u00c9toile", "xO'Brien", "*", null, ""]);
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void Pair(string indexed, string plain, string?[] values)
        {
            Execute(indexed, $"CREATE TABLE {indexed} (ID LONG CONSTRAINT PK_{indexed} PRIMARY KEY, S TEXT(50))");
            Execute(indexed + "index", $"CREATE INDEX IX_S ON {indexed} (S)");
            int id = 0;
            foreach (string? value in values)
            {
                id++;
                string literal = value is null ? "NULL" : "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
                Execute(indexed + "row" + id, $"INSERT INTO {indexed} (ID, S) VALUES ({id}, {literal})");
            }
            Execute(plain, $"CREATE TABLE {plain} (ID LONG CONSTRAINT PK_{plain} PRIMARY KEY, S TEXT(50))");
            Execute(plain + "rows", $"INSERT INTO {plain} (ID, S) SELECT ID, S FROM {indexed} ORDER BY ID");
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
