namespace CalcDb.Probes.Cards;

/// <summary>
/// R-CAT-1 (CAT-IDX) / R-SQL-1 (SQL-DDL) / R-DAO-1 / R-ADO-1 / R-ERR-1 — Wave 217 Cluster 3 ready-gate probes.
/// Principled ACCDB and Jet 4 MDB twins starting from frozen empty databases (<c>r-cat-1-{accdb,mdb}-empty</c>)
/// and retaining full database/catalog page bytes via <c>nativeRead(keep: true)</c> before and after every DDL/DML
/// statement and after Close:
/// (1) Standalone Text <c>UNIQUE</c> without <c>PRIMARY KEY</c> (inline named/unnamed, table-level named/unnamed,
///     first-column, inline/table-level <c>NOT NULL UNIQUE</c>) across DAO SQL and ADO SQL;
/// (2) Inserts, duplicates (exact, case-folded, empty string), repeated <c>Null</c>s, <c>DISTINCT</c>/<c>GROUP BY</c>/
///     <c>DISTINCTROW</c> queries, <c>NOT NULL UNIQUE</c> enforcement, and <c>DROP CONSTRAINT</c> / <c>DROP INDEX</c>
///     on standalone Text <c>UNIQUE</c>;
/// (3) Standalone Long <c>UNIQUE</c> without <c>PRIMARY KEY</c> (inline named/unnamed, table-level named/unnamed,
///     2-column composite <c>(k1, k2)</c> named/unnamed, inline/table-level <c>NOT NULL UNIQUE</c>) across DAO SQL
///     and ADO SQL;
/// (4) Inserts, signed negative/zero/positive duplicates, repeated <c>Null</c>s (single-col and composite partial/all-Null),
///     <c>DISTINCT</c>/<c>GROUP BY</c>, <c>NOT NULL UNIQUE</c> enforcement, and <c>DROP CONSTRAINT</c> / <c>DROP INDEX</c>
///     on standalone Long <c>UNIQUE</c>.
/// </summary>
public sealed class RQ122StandaloneUniqueDdl : ICard
{
    private const string Card = "r-q122-standalone-unique-ddl";
    private const string Ace = "Microsoft.ACE.OLEDB.12.0";
    private static readonly string[] Refs = ["R-CAT-1", "CAT-IDX", "R-DAO-1", "R-ADO-1", "R-SQL-1", "SQL-DDL", "R-ERR-1"];

    private static readonly (string Name, string Sql)[] TextUniqueTables =
    [
        ("T1", "CREATE TABLE T1 (id LONG, k TEXT(16) CONSTRAINT UQ_T1 UNIQUE)"),
        ("T2", "CREATE TABLE T2 (id LONG, k TEXT(16) UNIQUE)"),
        ("T3", "CREATE TABLE T3 (id LONG, k TEXT(16), CONSTRAINT UQ_T3 UNIQUE (k))"),
        ("T4", "CREATE TABLE T4 (id LONG, k TEXT(16), UNIQUE (k))"),
        ("T5", "CREATE TABLE T5 (k TEXT(16) CONSTRAINT UQ_T5 UNIQUE, id LONG)"),
        ("T6", "CREATE TABLE T6 (id LONG, k TEXT(16) NOT NULL CONSTRAINT UQ_T6 UNIQUE)"),
        ("T7", "CREATE TABLE T7 (id LONG, k TEXT(16) NOT NULL UNIQUE)"),
        ("T8", "CREATE TABLE T8 (id LONG, k TEXT(16) NOT NULL, CONSTRAINT UQ_T8 UNIQUE (k))"),
    ];

    private static readonly (string Name, string Sql)[] LongUniqueTables =
    [
        ("L1", "CREATE TABLE L1 (id LONG, k LONG CONSTRAINT UQ_L1 UNIQUE)"),
        ("L2", "CREATE TABLE L2 (id LONG, k LONG UNIQUE)"),
        ("L3", "CREATE TABLE L3 (id LONG, k LONG, CONSTRAINT UQ_L3 UNIQUE (k))"),
        ("L4", "CREATE TABLE L4 (id LONG, k LONG, UNIQUE (k))"),
        ("L5", "CREATE TABLE L5 (k1 LONG, k2 LONG, CONSTRAINT UQ_L5 UNIQUE (k1, k2))"),
        ("L6", "CREATE TABLE L6 (k1 LONG, k2 LONG, UNIQUE (k1, k2))"),
        ("L7", "CREATE TABLE L7 (id LONG, k LONG NOT NULL CONSTRAINT UQ_L7 UNIQUE)"),
        ("L8", "CREATE TABLE L8 (id LONG, k LONG NOT NULL UNIQUE)"),
        ("L9", "CREATE TABLE L9 (id LONG, k LONG NOT NULL, CONSTRAINT UQ_L9 UNIQUE (k))"),
    ];

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return DdlDao("text-unique-ddl-dao-" + format, format, TextUniqueTables,
                "DAO SQL CREATE TABLE with standalone Text UNIQUE (no PK): inline named/unnamed, table-level named/unnamed, first-column, and inline/table-level NOT NULL UNIQUE. Retains all page bytes around every statement and inspects TableDef fields & indexes.");

            yield return DdlAdo("text-unique-ddl-ado-" + format, format, TextUniqueTables,
                "ADO SQL CREATE TABLE with standalone Text UNIQUE (no PK): inline named/unnamed, table-level named/unnamed, first-column, and inline/table-level NOT NULL UNIQUE. Retains all page bytes around every statement and inspects TableDef fields & indexes read-only after ADO close.");

            yield return TextDmlAndDrop(format);

            yield return DdlDao("long-unique-ddl-dao-" + format, format, LongUniqueTables,
                "DAO SQL CREATE TABLE with standalone Long UNIQUE (no PK): inline named/unnamed, table-level named/unnamed, 2-column composite (k1,k2) named/unnamed, and inline/table-level NOT NULL UNIQUE. Retains all page bytes around every statement and inspects TableDef fields & indexes.");

            yield return DdlAdo("long-unique-ddl-ado-" + format, format, LongUniqueTables,
                "ADO SQL CREATE TABLE with standalone Long UNIQUE (no PK): inline named/unnamed, table-level named/unnamed, 2-column composite (k1,k2) named/unnamed, and inline/table-level NOT NULL UNIQUE. Retains all page bytes around every statement and inspects TableDef fields & indexes read-only after ADO close.");

            yield return LongDmlAndDrop(format);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 1. DAO SQL DDL sweep (Text / Long standalone UNIQUE variants)

    private static Probe DdlDao(string name, string format, (string Table, string Sql)[] tables, string description) =>
        new(Card, name, Refs, description, p =>
        {
            p.Files("before").Create().Modules("after-create");
            KeepPages(p, "input");
            p.OpenDb(readOnly: false);
            KeepPages(p, "opened");

            foreach ((string table, string sql) in tables)
            {
                p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
                KeepPages(p, "create-" + table.ToLowerInvariant());
                p.Errors();
            }

            InspectTables(p, tables.Select(t => t.Table).ToArray());

            p.Call("db", "Close").Release("db").Release("eng");
            KeepPages(p, "closed");
            p.Files("after", true).Modules("end");
        }) { Fixtures = [("main", $"r-cat-1-{format}-empty")] };

    // -----------------------------------------------------------------------------------------------
    // 2. ADO SQL DDL sweep (Text / Long standalone UNIQUE variants) + post-close read-only DAO inspection

    private static Probe DdlAdo(string name, string format, (string Table, string Sql)[] tables, string description) =>
        new(Card, name, Refs, description, p =>
        {
            p.Files("before").Create("ADODB.Connection", "cn").Modules("after-create");
            KeepPages(p, "input");
            p.Put("cn", "Provider", A.Str(Ace))
                .GetBind("props", "cn", "Properties").Item("ds", "props", A.Str("Data Source"))
                .Put("ds", "Value", A.In()).Release("ds").Release("props")
                .Call("cn", "Open");
            KeepPages(p, "opened");

            foreach ((string table, string sql) in tables)
            {
                p.Call("cn", "Execute", A.Str(sql), A.Missing, A.I4(129));
                KeepPages(p, "create-" + table.ToLowerInvariant());
                AdoErrors(p, "cn");
            }

            p.Call("cn", "Close").Release("cn");
            KeepPages(p, "closed");

            // Inspect resulting TableDefs/Indexes read-only via DAO without mutating the file
            p.Create().OpenDb(readOnly: true);
            InspectTables(p, tables.Select(t => t.Table).ToArray());
            p.Call("db", "Close").Release("db").Release("eng");
            p.Files("after", true).Modules("end");
        }) { Fixtures = [("main", $"r-cat-1-{format}-empty")] };

    // -----------------------------------------------------------------------------------------------
    // 3. Standalone Text UNIQUE: inserts, duplicates, Nulls, queries, NOT NULL UNIQUE, DROP CONSTRAINT/INDEX

    private static Probe TextDmlAndDrop(string format) =>
        new(Card, "text-unique-dml-and-drop-" + format, Refs,
            "Standalone Text UNIQUE (no PK) DML & DROP: exact duplicate ('K2'), case-folded duplicate ('k1'), repeated Nulls, empty string '' duplicate, DISTINCT/GROUP BY/DISTINCTROW queries, NOT NULL UNIQUE Null/dup checks, ALTER TABLE DROP CONSTRAINT, and DROP INDEX. Retains all page bytes around every statement.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                ExecKeep(p, "created", "CREATE TABLE TUq (id LONG, k TEXT(16) CONSTRAINT UQ_T UNIQUE)");
                InspectTables(p, ["TUq"]);

                string[] keys = ["'K2'", "'K1'", "'K2'", "'k1'", "Null", "Null", "''", "''"];
                for (int i = 0; i < keys.Length; i++)
                {
                    ExecKeep(p, $"row{i + 1}", $"INSERT INTO TUq (id, k) VALUES ({i + 1}, {keys[i]})");
                }

                // Queries over nullable unique rows (Snapshot & Dynaset)
                foreach (int rsType in new[] { Dao.OpenSnapshot, Dao.OpenDynaset })
                {
                    QueryGetRows(p, $"all_{rsType}", "SELECT id, k FROM TUq ORDER BY id", rsType);
                    QueryGetRows(p, $"distAsc_{rsType}", "SELECT DISTINCT k FROM TUq ORDER BY k", rsType);
                    QueryGetRows(p, $"distDesc_{rsType}", "SELECT DISTINCT k FROM TUq ORDER BY k DESC", rsType);
                    QueryGetRows(p, $"grp_{rsType}", "SELECT k, Count(*) AS C FROM TUq GROUP BY k ORDER BY k", rsType);
                    QueryGetRows(p, $"drow_{rsType}", "SELECT DISTINCTROW k FROM TUq ORDER BY k", rsType);
                }

                // Drop constraint, verify duplicate now succeeds
                ExecKeep(p, "drop-constraint", "ALTER TABLE TUq DROP CONSTRAINT UQ_T");
                InspectTables(p, ["TUq"]);
                ExecKeep(p, "row9-after-drop", "INSERT INTO TUq (id, k) VALUES (9, 'K2')");

                // Second table: DROP INDEX syntax
                ExecKeep(p, "created-drop-ix", "CREATE TABLE TUqDrop (id LONG, k TEXT(16) CONSTRAINT UQ_TD UNIQUE)");
                ExecKeep(p, "drop-index", "DROP INDEX UQ_TD ON TUqDrop");
                InspectTables(p, ["TUqDrop"]);

                // NOT NULL UNIQUE runtime enforcement (Null -> 3314, dup -> 3022)
                ExecKeep(p, "created-nn", "CREATE TABLE TUqNn (id LONG, k TEXT(16) NOT NULL CONSTRAINT UQ_TNN UNIQUE)");
                ExecKeep(p, "nn-row1", "INSERT INTO TUqNn (id, k) VALUES (1, 'A')");
                ExecKeep(p, "nn-null", "INSERT INTO TUqNn (id, k) VALUES (2, Null)");
                ExecKeep(p, "nn-dup", "INSERT INTO TUqNn (id, k) VALUES (3, 'a')");
                InspectTables(p, ["TUqNn"]);

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", true).Modules("end");
            }) { Fixtures = [("main", $"r-cat-1-{format}-empty")] };

    // -----------------------------------------------------------------------------------------------
    // 4. Standalone Long UNIQUE: single-col & 2-col composite DML, Nulls, queries, NOT NULL, DROP

    private static Probe LongDmlAndDrop(string format) =>
        new(Card, "long-unique-dml-and-drop-" + format, Refs,
            "Standalone Long UNIQUE (no PK) single-column & 2-column composite DML & DROP: signed negative/zero/positive duplicates, repeated Nulls (single-col and composite partial/all-Null), DISTINCT/GROUP BY queries, NOT NULL UNIQUE Null/dup checks, ALTER TABLE DROP CONSTRAINT, and DROP INDEX. Retains all page bytes around every statement.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                // Single-column nullable Long UNIQUE
                ExecKeep(p, "created-l1", "CREATE TABLE LUq (id LONG, k LONG CONSTRAINT UQ_L UNIQUE)");
                InspectTables(p, ["LUq"]);

                string[] keys = ["-10", "0", "10", "-10", "10", "Null", "Null", "0"];
                for (int i = 0; i < keys.Length; i++)
                {
                    ExecKeep(p, $"row{i + 1}", $"INSERT INTO LUq (id, k) VALUES ({i + 1}, {keys[i]})");
                }

                foreach (int rsType in new[] { Dao.OpenSnapshot, Dao.OpenDynaset })
                {
                    QueryGetRows(p, $"l1All_{rsType}", "SELECT id, k FROM LUq ORDER BY id", rsType);
                    QueryGetRows(p, $"l1Dist_{rsType}", "SELECT DISTINCT k FROM LUq ORDER BY k", rsType);
                    QueryGetRows(p, $"l1Grp_{rsType}", "SELECT k, Count(*) AS C FROM LUq GROUP BY k ORDER BY k", rsType);
                }

                ExecKeep(p, "drop-l1", "ALTER TABLE LUq DROP CONSTRAINT UQ_L");
                InspectTables(p, ["LUq"]);
                ExecKeep(p, "row9-after-drop", "INSERT INTO LUq (id, k) VALUES (9, -10)");

                // 2-column composite nullable Long UNIQUE (k1, k2): partial-Null and all-Null duplicate tests
                ExecKeep(p, "created-l2", "CREATE TABLE LUq2 (id LONG, k1 LONG, k2 LONG, CONSTRAINT UQ_L2 UNIQUE (k1, k2))");
                InspectTables(p, ["LUq2"]);

                (string K1, string K2)[] pairs =
                [
                    ("1", "10"),
                    ("1", "Null"),
                    ("1", "Null"),
                    ("Null", "10"),
                    ("Null", "10"),
                    ("Null", "Null"),
                    ("Null", "Null"),
                    ("1", "10"),
                ];
                for (int i = 0; i < pairs.Length; i++)
                {
                    ExecKeep(p, $"c{i + 1}", $"INSERT INTO LUq2 (id, k1, k2) VALUES ({i + 1}, {pairs[i].K1}, {pairs[i].K2})");
                }

                QueryGetRows(p, "l2All", "SELECT id, k1, k2 FROM LUq2 ORDER BY id", Dao.OpenSnapshot);
                QueryGetRows(p, "l2Dist", "SELECT DISTINCT k1, k2 FROM LUq2 ORDER BY k1, k2", Dao.OpenSnapshot);

                ExecKeep(p, "drop-l2", "DROP INDEX UQ_L2 ON LUq2");
                InspectTables(p, ["LUq2"]);

                // NOT NULL UNIQUE runtime enforcement (Null -> 3314, dup -> 3022)
                ExecKeep(p, "created-lnn", "CREATE TABLE LUqNn (id LONG, k LONG NOT NULL CONSTRAINT UQ_LNN UNIQUE)");
                ExecKeep(p, "lnn-row1", "INSERT INTO LUqNn (id, k) VALUES (1, -5)");
                ExecKeep(p, "lnn-null", "INSERT INTO LUqNn (id, k) VALUES (2, Null)");
                ExecKeep(p, "lnn-dup", "INSERT INTO LUqNn (id, k) VALUES (3, -5)");
                InspectTables(p, ["LUqNn"]);

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", true).Modules("end");
            }) { Fixtures = [("main", $"r-cat-1-{format}-empty")] };

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void ExecKeep(P p, string label, string sql)
    {
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
        KeepPages(p, label);
        p.Errors();
    }

    private static void KeepPages(P p, string label) =>
        p.FilePages(label)
            .NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, 524288, keep: true)
            .NativeClose("pages");

    private static void QueryGetRows(P p, string rs, string sql, int rsType) =>
        p.OpenRs(rs, "db", sql, rsType)
            .Call(rs, "GetRows", A.I4(32))
            .Call(rs, "Close").Release(rs);

    private static void InspectTables(P p, string[] tableNames)
    {
        p.GetBind("tables", "db", "TableDefs").Call("tables", "Refresh");
        foreach (string table in tableNames)
        {
            p.Item("td", "tables", A.Str(table))
                .GetBind("flds", "td", "Fields")
                .Each("flds", "f", 16, b => b.Get("f", "Name").Get("f", "Type").Get("f", "Size")
                    .Get("f", "Attributes").Get("f", "Required").Get("f", "AllowZeroLength"))
                .Release("flds")
                .GetBind("idxs", "td", "Indexes")
                .Get("idxs", "Count")
                .Each("idxs", "ix", 16, b => b.Get("ix", "Name").Get("ix", "Primary")
                    .Get("ix", "Unique").Get("ix", "Required").Get("ix", "IgnoreNulls").Get("ix", "Clustered")
                    .GetBind("ixf", "ix", "Fields")
                    .Each("ixf", "ifld", 8, c => c.Get("ifld", "Name").Get("ifld", "Attributes"))
                    .Release("ixf"))
                .Release("idxs")
                .Release("td");
        }
        p.Release("tables");
    }

    private static void AdoErrors(P p, string cn) =>
        p.GetBind("errs", cn, "Errors")
            .Each("errs", "e", 16, b => b.Get("e", "Number").Get("e", "Description").Get("e", "Source").Get("e", "NativeError"))
            .Release("errs");
}
