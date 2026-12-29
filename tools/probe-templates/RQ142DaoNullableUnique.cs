namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POP and CUR-POS. Q138 permits duplicate
/// Null keys on a unique Text index. Compare how DISTINCT, DISTINCTROW
/// and grouping treat them, including each row returned by GetRows.</summary>
public sealed class RQ142DaoNullableUnique : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string nullable = "r-q142-nullable-" + format;
            yield return Read("distinct", format, nullable,
                "Vary projection and duplicate removal over the same nullable UNIQUE column.",
                "SELECT k FROM LUnique", "SELECT DISTINCT k FROM LUnique",
                "SELECT DISTINCTROW k FROM LUnique", "SELECT DISTINCT id, k FROM LUnique",
                "SELECT k, Count(*) AS C FROM LUnique GROUP BY k");
            yield return Read("filter", format, nullable,
                "Remove Null keys, one of the Null keys or the empty string. Compare ordering in both directions.",
                "SELECT DISTINCT k FROM LUnique WHERE k IS NOT NULL", "SELECT DISTINCT k FROM LUnique WHERE id <> 6",
                "SELECT DISTINCT k FROM LUnique WHERE id < 7", "SELECT DISTINCT k FROM LUnique WHERE id >= 2");
            yield return Read("setters", format, "r-q142-keys-" + format,
                "Repeat Q131 position changes on ordered DISTINCT over nullable unique Long and Text keys.", Setters);
            foreach (string table in new[] { "PlainKeys", "IndexedKeys", "UniqueKeys", "PrimaryKeys", "LongKeys" })
                yield return Read(table.ToLowerInvariant(), format, "r-q142-keys-" + format,
                    "Compare the same five non-Null keys and three Nulls. Test the effect of a redundant WHERE, a filter on id, and the direction of the sort.",
                    $"SELECT k FROM {table}", $"SELECT DISTINCT k FROM {table}",
                    $"SELECT DISTINCT k FROM {table} WHERE id > 0", $"SELECT DISTINCT k FROM {table} WHERE id < 8",
                    $"SELECT DISTINCT k FROM {table} WHERE k IS NOT NULL", $"SELECT DISTINCTROW k FROM {table}");
            foreach (string table in new[] { "NoNull", "OneNull", "ThreeNull", "MixedKeys" })
                yield return Read(table.ToLowerInvariant(), format, "r-q142-ties-" + format,
                    "Vary the number of Nulls and compare tied id order against storage order. MixedKeys also duplicates one non-Null key.",
                    $"SELECT id, k FROM {table}", $"SELECT DISTINCT k FROM {table}", $"SELECT DISTINCT id, k FROM {table}");
        }
    }

    private static void Setters(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            RQ131DaoPositionSetters.Walk(p, type, "number", "SELECT DISTINCT k FROM LongKeys ORDER BY k");
            RQ131DaoPositionSetters.Walk(p, type, "text", "SELECT DISTINCT k FROM UniqueKeys ORDER BY k");
        }
    }

    private static Probe Read(string name, string format, string fixture, string description, params string[] queries) =>
        Read(name, format, fixture, description, p =>
        {
            int n = 0;
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            foreach (string sql in queries)
            foreach (string order in new[] { "", " ORDER BY k", " ORDER BY k DESC" })
                RQ137DaoTextJoins.Walk(p, type, "q" + n++, sql + order);
        });

    private static Probe Read(string name, string format, string fixture, string description, Action<P> run) =>
        new("r-q142-dao-nullable-unique", name + "-" + format,
            ["R-CURSOR-1", "CUR-POP", "CUR-POS", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };
}
