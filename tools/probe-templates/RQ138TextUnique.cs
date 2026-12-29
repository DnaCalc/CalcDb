namespace CalcDb.Probes.Cards;

/// <summary>R-CAT-1 CAT-IDX, SQL-DDL. Isolate the Text UNIQUE from
/// Q137 LUnique. Each spelling starts from the same empty database.
/// The inserts are a separate run so the empty index remains observable.</summary>
public sealed class RQ138TextUnique : ICard
{
    private const string Exact = "id LONG, k TEXT(16) CONSTRAINT UQ_LUnique UNIQUE";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("inline", format, Exact);
            yield return Read("width", format, "id LONG, k TEXT(32) CONSTRAINT UQ_LUnique UNIQUE");
            yield return Read("first", format, "k TEXT(16) CONSTRAINT UQ_LUnique UNIQUE, id LONG");
            yield return Read("single", format, "k TEXT(16) CONSTRAINT UQ_LUnique UNIQUE");
            yield return Read("table", format, "id LONG, k TEXT(16), CONSTRAINT UQ_LUnique UNIQUE (k)");
            yield return Read("anonymous", format, "id LONG, k TEXT(16) UNIQUE");
            yield return Read("anonymous-table", format, "id LONG, k TEXT(16), UNIQUE (k)");
            yield return Read("insert", format, Exact, insert: true);
        }
    }

    private static Probe Read(string label, string format, string columns, bool insert = false) =>
        UniqueColumnProbe.Create("r-q138-text-unique", label, format, "LUnique", columns, "UQ_LUnique",
            insert ? ["'K2'", "'K1'", "'K2'", "'k1'", "Null", "Null", "''", "''"] : null,
            insert ? "Inspect the Q137 LUnique index. Compare exact and case-folded duplicates, repeated Nulls and an empty Text key."
                : "One CREATE TABLE with no primary key. Preserve all pages before and after the Text UNIQUE declaration and after closing the database.");
}

/// <summary>Q138 and Q143. Single-column UNIQUE on an otherwise unindexed
/// table. Retain each statement's pages, including failed duplicate inserts.</summary>
internal static class UniqueColumnProbe
{
    public static Probe Create(string card, string label, string format, string table, string columns,
        string index, string[]? keys, string description) =>
        new(card, label + "-" + format, ["R-CAT-1", "CAT-IDX", "R-DAO-1", "R-SQL-1", "SQL-DDL", "R-ERR-1"], description,
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                Pages("input");
                p.OpenDb(readOnly: false);
                Pages("opened");
                Execute("created", $"CREATE TABLE {table} ({columns})");
                if (keys is not null)
                {
                    ReadIndex(p, table, index);
                    int id = 0;
                    foreach (string key in keys)
                    {
                        id++;
                        Execute("row" + id, $"INSERT INTO {table} (id, k) VALUES ({id}, {key})");
                    }
                    p.OpenRs("rs", "db", $"SELECT id, k FROM {table} ORDER BY id", Dao.OpenSnapshot)
                        .Call("rs", "GetRows", A.I4(20)).Call("rs", "Close").Release("rs");
                }
                p.Call("db", "Close").Release("db").Release("eng");
                Pages("closed");
                p.Files("after", true).Modules("end");

                void Execute(string name, string sql)
                {
                    p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
                    Pages(name);
                    if (keys is not null)
                        p.Errors();
                }

                void Pages(string name) =>
                    p.FilePages(name).NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
                        .NativeRead("pages", 0, 524288, keep: true).NativeClose("pages");
            }) { Fixtures = [("main", $"r-cat-1-{format}-empty")] };

    internal static void ReadIndex(P p, string table, string index) =>
        p.GetBind("tables", "db", "TableDefs").Call("tables", "Refresh").Item("td", "tables", A.Str(table))
            .GetBind("indexes", "td", "Indexes").Get("indexes", "Count")
            .Item("ix", "indexes", A.Str(index)).Get("ix", "Name").Get("ix", "Primary")
            .Get("ix", "Unique").Get("ix", "Required").Get("ix", "IgnoreNulls")
            .GetBind("fields", "ix", "Fields").Get("fields", "Count").Item("f", "fields", A.I4(0))
            .Get("f", "Name").Get("f", "Attributes").Release("f").Release("fields").Release("ix")
            .Release("indexes").Release("td").Release("tables");
}
