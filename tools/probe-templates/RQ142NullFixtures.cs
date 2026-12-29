namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP. Distribute three Nulls among the keys.
/// The heap, plain index, unique index and primary plus unique have
/// identical Text values. Compare a unique Long column as well.</summary>
public sealed class RQ142NullFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return new Probe("r-q142-null-fixtures", "create-null-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Five tables with the same eight rows and three Null keys. Compare Text with Long and vary the index declaration.",
                p => Create(p, format, variants: false)) { CreatesFixture = true };
            yield return new Probe("r-q142-null-fixtures", "create-ties-" + format,
                ["R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Vary the number of Nulls, order their ids differently from storage order and include a nonunique index with repeated non-Nulls.",
                p => Create(p, format, variants: true)) { CreatesFixture = true };
        }
    }

    private static void Create(P p, string format, bool variants)
    {
        string file = variants ? $"r-q142-ties-{format}.{format}" : $"r-q142-keys-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("created", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("created", "Close").Release("created");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("opened");
        Execute("plain", "CREATE TABLE PlainKeys (id LONG, k TEXT(32))");
        foreach ((int id, int? k) in new (int, int?)[] { (7, 3), (2, null), (1, 4), (6, 2), (3, null), (5, 1), (4, 5), (8, null) })
        {
            string literal = k is null ? "Null" : $"'{k}'";
            int keyId = variants && k is null ? 20 - id : id;
            Execute("row" + id, $"INSERT INTO PlainKeys (id, k) VALUES ({keyId}, {literal})");
        }
        if (variants)
        {
            foreach ((string table, string where) in new[] { ("NoNull", " WHERE k IS NOT NULL"),
                ("OneNull", " WHERE id <= 12"), ("ThreeNull", "") })
            {
                Execute(table, $"CREATE TABLE {table} (id LONG, k TEXT(16) CONSTRAINT UQ_{table} UNIQUE)");
                Execute("fill" + table, $"INSERT INTO {table} (id, k) SELECT id, k FROM PlainKeys{where}");
            }
            Execute("mixed", "CREATE TABLE MixedKeys (id LONG, k TEXT(16))");
            Execute("mixedIndex", "CREATE INDEX IX_Mixed ON MixedKeys (k)");
            Execute("fillMixed", "INSERT INTO MixedKeys (id, k) SELECT id, k FROM PlainKeys");
            Execute("more", "INSERT INTO MixedKeys (id, k) VALUES (10, '2')");
        }
        else
            IndexControls();
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void IndexControls()
        {
            Execute("indexed", "CREATE TABLE IndexedKeys (id LONG, k TEXT(32))");
            Execute("index", "CREATE INDEX IX_Keys ON IndexedKeys (k)");
            Execute("unique", "CREATE TABLE UniqueKeys (id LONG, k TEXT(32) CONSTRAINT UQ_Keys UNIQUE)");
            Execute("primary", "CREATE TABLE PrimaryKeys (id LONG CONSTRAINT PK_Keys PRIMARY KEY, k TEXT(32) CONSTRAINT UQ_Primary UNIQUE)");
            Execute("number", "CREATE TABLE LongKeys (id LONG, k LONG CONSTRAINT UQ_Long UNIQUE)");
            foreach (string table in new[] { "IndexedKeys", "UniqueKeys", "PrimaryKeys", "LongKeys" })
                Execute("fill" + table, $"INSERT INTO {table} (id, k) SELECT id, k FROM PlainKeys");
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
