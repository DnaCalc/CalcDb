namespace CalcDb.Probes.Cards;

/// <summary>R-SORT-3 PAR-ORDER, CUR-POP. The repeated-side Long ids,
/// physical rows, join-key order and lookup storage order all differ.
/// Lowercase key spellings on one side distinguish the projected source.</summary>
public sealed class RQ137TextJoinFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return new Probe("r-q137-text-join-fixtures", "create-text-" + format,
                ["R-SORT-3", "R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Single-page repeated and unique Text keys. Vary table sizes, padding width, whether the lookup key is primary and whether the repeated side has a separate primary key.",
                p => Create(p, format, ratios: false)) { CreatesFixture = true };
            yield return new Probe("r-q137-text-join-fixtures", "create-ratios-" + format,
                ["R-SORT-3", "R-CURSOR-1", "CUR-POP", "R-PAR-1", "PAR-ORDER", "R-DAO-1"],
                "Scramble the three-row lookup and vary each input size while retaining the same Text index definitions.",
                p => Create(p, format, ratios: true)) { CreatesFixture = true };
        }
    }

    internal static void Create(P p, string format, bool ratios, string? output = null,
        bool bracket = false, Action<string>? afterFiles = null)
    {
        string file = output ?? (ratios ? $"r-q137-ratios-{format}.{format}" : $"r-q137-text-{format}.{format}");
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("created", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("created", "Close").Release("created");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("opened");

        Many("M8");
        foreach ((int id, string key, int bucket) in new[]
        {
            (40, "K3", 1), (70, "k1", 2), (60, "K4", 1), (30, "K2", 2),
            (10, "k4", 2), (20, "K1", 1), (80, "K3", 2), (50, "k2", 1),
        })
            Execute("m" + id, $"INSERT INTO M8 VALUES ({id}, '{key}', {bucket})");

        Lookup("L8");
        foreach ((int id, string key) in new[]
        {
            (31, "K2"), (71, "K7"), (11, "K3"), (81, "K5"),
            (41, "K1"), (51, "K8"), (21, "K4"), (61, "K6"),
        })
            Execute("l" + id, $"INSERT INTO L8 VALUES ({id}, '{key}')");

        Many("M4");
        Execute("m4rows", "INSERT INTO M4 (id, k, bucket) SELECT id, k, bucket FROM M8 WHERE k IN ('K1','K3') ORDER BY id DESC");
        Many("M16", copy: true);
        Execute("m16more", "INSERT INTO M16 (id, k, bucket) SELECT id + 100, k, bucket FROM M8 ORDER BY id DESC");
        Lookup("L4");
        Execute("l4rows", "INSERT INTO L4 (id, k) SELECT id, k FROM L8 WHERE id <= 41 ORDER BY id DESC");
        Lookup("L3");
        Execute("l3rows", "INSERT INTO L3 (id, k) SELECT id, k FROM L8 WHERE id <= 41 AND id <> 21 ORDER BY id DESC");
        Many("M32Width", width: 32, copy: true);
        Lookup("L32Width", width: 32, copy: true);
        Many("MPrimary", primary: true, copy: true);
        Lookup("LUnique", primary: false, copy: true);
        if (ratios)
        {
            foreach (int size in new[] { 9, 10, 11, 12, 13, 14, 15 })
            {
                Many("M" + size, copy: true);
                Execute("more" + size, $"INSERT INTO M{size} (id, k, bucket) SELECT id + 100, k, bucket FROM M8 WHERE id > {(16 - size) * 10} ORDER BY id DESC");
            }
            foreach (int size in new[] { 3, 5, 6, 7 })
            {
                Lookup("R" + size);
                Execute("lookup" + size, $"INSERT INTO R{size} (id, k) SELECT id, k FROM L8 WHERE id <= {size * 10 + 1} ORDER BY id DESC");
            }
        }

        p.Call("db", "Close").Release("db").Release("eng");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void Many(string table, int width = 16, bool primary = false, bool copy = false)
        {
            string pk = primary ? $" CONSTRAINT PK_{table} PRIMARY KEY" : "";
            Execute(table, $"CREATE TABLE {table} (id LONG{pk}, k TEXT({width}), bucket LONG)");
            Execute(table + "index", $"CREATE INDEX IX_{table} ON {table} (k)");
            if (copy)
                Execute(table + "copy", $"INSERT INTO {table} (id, k, bucket) SELECT id, k, bucket FROM M8");
        }

        void Lookup(string table, int width = 16, bool primary = true, bool copy = false)
        {
            string key = primary ? $"PK_{table} PRIMARY KEY" : $"UQ_{table} UNIQUE";
            Execute(table, $"CREATE TABLE {table} (id LONG, k TEXT({width}) CONSTRAINT {key})");
            if (copy)
                Execute(table + "copy", $"INSERT INTO {table} (id, k) SELECT id, k FROM L8");
        }

        void Execute(string label, string sql)
        {
            p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
            Pages(label);
        }

        void Pages(string label)
        {
            if (bracket)
                Read();
            p.FilePages(label);
            afterFiles?.Invoke(label);
            Read();
        }

        void Read() =>
            p.NativeOpen("pages", "work:" + file, Win.GenericRead, Win.ShareAll)
                .NativeRead("pages", 0, ratios ? 1048576 : 524288, keep: true).NativeClose("pages");
    }
}
