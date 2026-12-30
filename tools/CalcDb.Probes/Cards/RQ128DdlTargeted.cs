namespace CalcDb.Probes.Cards;

/// <summary>
/// W-05 / W-07 / R-CAT-1 / R-FMT-2 / R-SQL-2 — Wave W223-Win live ACE 16 probe round 4
/// (<c>r-q128-ddl-targeted</c>) ready-gating <c>v1.4.1</c> <c>M4-targeted</c> (joint <c>DdlBinder</c> +
/// <c>SchemaWriter</c> support for 1–3 column <c>UNIQUE</c> and <c>FOREIGN KEY</c> constraints on common scalar
/// types <c>Long</c>/<c>Text</c>/<c>Date</c>/<c>Currency</c>/<c>Double</c>/<c>Guid</c>, plus uniform
/// <c>ALTER TABLE ... DROP CONSTRAINT</c> across <c>PK</c>/<c>UNIQUE</c>/<c>FK</c>/<c>CHECK</c> and
/// <c>DAO</c>/<c>SQL</c>/<c>ADO</c> route parity).
///
/// Builds compact identical ACCDB (<c>dbVersion120 = 128</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>) fixtures
/// (<c>r-q128-ddl-targeted-accdb</c>, <c>r-q128-ddl-targeted-mdb</c>) and captures 16 paired ACCDB + MDB live
/// ACE 16 probes with full database &amp; catalog page bytes (<c>nativeRead(keep: true)</c>) before and after
/// every DDL statement and after <c>Close</c>:
/// (1) <c>create-ddl-targeted-{accdb,mdb}</c>: builds <c>Parent</c>, <c>ParentAlt</c>, <c>ChildEmpty</c>,
///     <c>ChildPop</c>, <c>ChildDup</c>, <c>ChildOrphan</c>, <c>DropParent</c>, and <c>DropTarget</c> (with PK,
///     1/2/3-col named UNIQUE, unnamed UNIQUE, 1-col &amp; 2-col FKs, and ADO <c>CHK_Drop1</c>/<c>CHK_Drop2</c>);
/// (2) <c>unique-create-and-alter-dao-{accdb,mdb}</c>: DAO SQL <c>CREATE TABLE</c> (named &amp; unnamed 1–3 col
///     UNIQUE on Date/Currency/Double/Guid/Long/Text, after PK &amp; standalone), <c>ALTER TABLE ADD CONSTRAINT</c>
///     on empty &amp; populated tables, <c>CREATE UNIQUE INDEX</c>, and duplicate-violation refusals on
///     <c>ChildDup</c>;
/// (3) <c>unique-create-and-alter-ado-{accdb,mdb}</c>: identical UNIQUE DDL suite via ADO SQL (<c>cn.Execute</c>)
///     plus read-only DAO post-close inspection for exact byte parity;
/// (4) <c>fk-create-and-alter-dao-{accdb,mdb}</c>: DAO SQL <c>CREATE TABLE</c> &amp; <c>ALTER TABLE ADD CONSTRAINT</c>
///     1–3 col FKs referencing PK and non-PK UNIQUE (<c>Long</c>/<c>Text</c>/<c>Date</c>/<c>Currency</c>/<c>Double</c>/
///     <c>Guid</c>), self-referencing FK, populated valid &amp; orphan-row refusals, and DAO CASCADE syntax errors;
/// (5) <c>fk-create-and-alter-ado-{accdb,mdb}</c>: ADO SQL <c>CREATE TABLE</c> &amp; <c>ALTER TABLE ADD CONSTRAINT</c>
///     1–3 col FKs (PK &amp; non-PK UNIQUE), <c>ON UPDATE CASCADE</c> / <c>ON DELETE CASCADE</c> / both, self-ref FK,
///     populated valid &amp; orphan-row refusals, plus read-only DAO post-close inspection;
/// (6) <c>drop-constraint-dao-{accdb,mdb}</c>: DAO SQL negative controls (missing constraint, referenced PK/UNIQUE,
///     column in UNIQUE/FK) and uniform <c>ALTER TABLE ... DROP CONSTRAINT</c> across 1/2-col FK, 1/2/3-col named &amp;
///     unnamed UNIQUE, PK, and ADO-created CHECK constraints;
/// (7) <c>drop-constraint-ado-{accdb,mdb}</c>: identical negative controls &amp; uniform <c>DROP CONSTRAINT</c> suite
///     via ADO SQL (<c>cn.Execute</c>) plus read-only DAO post-close inspection;
/// (8) <c>drop-cross-route-dao-api-{accdb,mdb}</c>: bidirectional <c>DAO</c>/<c>SQL</c> cross-route parity via
///     <c>TableDef.Indexes.Delete</c>, <c>Database.Relations.Delete</c>, negative controls, and dropping DAO-created
///     indexes/relations via SQL <c>ALTER TABLE ... DROP CONSTRAINT</c>.
/// </summary>
public sealed class RQ128DdlTargeted : ICard
{
    private const string Card = "r-q128-ddl-targeted";
    private const string FixturePrefix = "r-q128-ddl-targeted";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    private const int FullReadBytes = 1_048_576;
    private static readonly string[] Refs = ["W-05", "W-07", "R-CAT-1", "R-FMT-2", "R-SQL-2"];

    // Populated from the frozen r-q128-ddl-targeted-{accdb,mdb} fixtures' DropTarget unnamed UNIQUE index name.
    private const string UnnamedUniqueAccdb = "Index_709A37E5_B299_4AB0";
    private const string UnnamedUniqueMdb = "Index_D6FE58F4_0B93_4903";

    private static readonly (string Label, string Sql)[] UniqueDdlStatements =
    [
        // CREATE TABLE: single-column named & unnamed UNIQUE on Date, Currency, Double, Guid (after inline PK)
        ("ct-uq-date", "CREATE TABLE TUqDate (Id LONG CONSTRAINT PK_TUqDate PRIMARY KEY, D DATETIME CONSTRAINT UQ_Date UNIQUE)"),
        ("ct-uq-date-anon", "CREATE TABLE TUqDateAnon (Id LONG CONSTRAINT PK_TUqDateAnon PRIMARY KEY, D DATETIME UNIQUE)"),
        ("ct-uq-cur", "CREATE TABLE TUqCur (Id LONG CONSTRAINT PK_TUqCur PRIMARY KEY, C CURRENCY CONSTRAINT UQ_Cur UNIQUE)"),
        ("ct-uq-cur-anon", "CREATE TABLE TUqCurAnon (Id LONG CONSTRAINT PK_TUqCurAnon PRIMARY KEY, C CURRENCY UNIQUE)"),
        ("ct-uq-dbl", "CREATE TABLE TUqDbl (Id LONG CONSTRAINT PK_TUqDbl PRIMARY KEY, X DOUBLE CONSTRAINT UQ_Dbl UNIQUE)"),
        ("ct-uq-guid", "CREATE TABLE TUqGuid (Id LONG CONSTRAINT PK_TUqGuid PRIMARY KEY, G GUID CONSTRAINT UQ_Guid UNIQUE)"),

        // CREATE TABLE: standalone UNIQUE (no PK) on Date, Currency, Double, Guid
        ("ct-uq-sa-date", "CREATE TABLE TUqSaDate (D DATETIME CONSTRAINT UQ_SaDate UNIQUE, Label TEXT(10))"),
        ("ct-uq-sa-cur-anon", "CREATE TABLE TUqSaCur (C CURRENCY UNIQUE, Label TEXT(10))"),
        ("ct-uq-sa-dbl", "CREATE TABLE TUqSaDbl (X DOUBLE CONSTRAINT UQ_SaDbl UNIQUE, Label TEXT(10))"),
        ("ct-uq-sa-guid", "CREATE TABLE TUqSaGuid (G GUID CONSTRAINT UQ_SaGuid UNIQUE, Label TEXT(10))"),

        // CREATE TABLE: 2-column & 3-column mixed UNIQUE (named & unnamed)
        ("ct-uq-2lt", "CREATE TABLE TUq2LT (Id LONG CONSTRAINT PK_TUq2LT PRIMARY KEY, A LONG, B TEXT(12), CONSTRAINT UQ_2LT UNIQUE (A, B))"),
        ("ct-uq-2dc", "CREATE TABLE TUq2DC (Id LONG CONSTRAINT PK_TUq2DC PRIMARY KEY, D DATETIME, C CURRENCY, CONSTRAINT UQ_2DC UNIQUE (D, C))"),
        ("ct-uq-2dc-anon", "CREATE TABLE TUq2DCAnon (Id LONG CONSTRAINT PK_TUq2DCAnon PRIMARY KEY, D DATETIME, C CURRENCY, UNIQUE (D, C))"),
        ("ct-uq-3ltd", "CREATE TABLE TUq3LTD (Id LONG CONSTRAINT PK_TUq3LTD PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, CONSTRAINT UQ_3LTD UNIQUE (A, B, D))"),
        ("ct-uq-3ltd-anon", "CREATE TABLE TUq3LTDAnon (Id LONG CONSTRAINT PK_TUq3LTDAnon PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, UNIQUE (A, B, D))"),

        // ALTER TABLE ADD CONSTRAINT UNIQUE on empty table ChildEmpty (1-col, 2-col, 3-col, named & unnamed)
        ("alt-ce-date", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_Date UNIQUE (PDate)"),
        ("alt-ce-cur", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_Cur UNIQUE (PCur)"),
        ("alt-ce-dbl-anon", "ALTER TABLE ChildEmpty ADD UNIQUE (PDbl)"),
        ("alt-ce-guid", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_Guid UNIQUE (PGuid)"),
        ("alt-ce-2lt", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_K1K2 UNIQUE (K1, K2)"),
        ("alt-ce-2dc", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_DC UNIQUE (PDate, PCur)"),
        ("alt-ce-3ltd", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_T123 UNIQUE (T1, T2, T3)"),

        // ALTER TABLE ADD CONSTRAINT UNIQUE on populated valid table ChildPop
        ("alt-cp-cur", "ALTER TABLE ChildPop ADD CONSTRAINT UQ_CP_Cur UNIQUE (PCur)"),
        ("alt-cp-2dc", "ALTER TABLE ChildPop ADD CONSTRAINT UQ_CP_DC UNIQUE (PDate, PCur)"),
        ("alt-cp-3ltd", "ALTER TABLE ChildPop ADD CONSTRAINT UQ_CP_T123 UNIQUE (T1, T2, T3)"),

        // CREATE UNIQUE INDEX on populated valid table ChildPop
        ("cix-cp-dbl", "CREATE UNIQUE INDEX UIX_CP_Dbl ON ChildPop (PDbl)"),
        ("cix-cp-guid", "CREATE UNIQUE INDEX UIX_CP_Guid ON ChildPop (PGuid)"),
        ("cix-cp-2lt", "CREATE UNIQUE INDEX UIX_CP_K1K2 ON ChildPop (K1, K2)"),
        ("cix-cp-3ltd", "CREATE UNIQUE INDEX UIX_CP_T123 ON ChildPop (T1, T2, T3)"),

        // Duplicate-violation refusals on ChildDup (verify exact error 3022 / 3284 and clean file state)
        ("err-cd-date", "ALTER TABLE ChildDup ADD CONSTRAINT UQ_CD_Date UNIQUE (PDate)"),
        ("err-cd-2dc", "ALTER TABLE ChildDup ADD CONSTRAINT UQ_CD_DC UNIQUE (PDate, PCur)"),
        ("err-cd-3ltd", "ALTER TABLE ChildDup ADD CONSTRAINT UQ_CD_T123 UNIQUE (T1, T2, T3)"),
        ("err-cd-cix-cur", "CREATE UNIQUE INDEX UIX_CD_Cur ON ChildDup (PCur)"),
    ];

    private static readonly string[] UniqueInspectTables =
    [
        "TUqDate", "TUqDateAnon", "TUqCur", "TUqCurAnon", "TUqDbl", "TUqGuid",
        "TUqSaDate", "TUqSaCur", "TUqSaDbl", "TUqSaGuid",
        "TUq2LT", "TUq2DC", "TUq2DCAnon", "TUq3LTD", "TUq3LTDAnon",
        "ChildEmpty", "ChildPop", "ChildDup",
    ];

    public IEnumerable<Probe> Probes()
    {
        foreach (var (format, version, unnamedUqName) in new[]
        {
            ("accdb", Dao.Version120, UnnamedUniqueAccdb),
            ("mdb", Dao.Version40, UnnamedUniqueMdb),
        })
        {
            yield return CreateFixture(format, version);
            yield return UniqueCreateAndAlterDao(format);
            yield return UniqueCreateAndAlterAdo(format);
            yield return FkCreateAndAlterDao(format);
            yield return FkCreateAndAlterAdo(format);
            yield return DropConstraintDao(format, unnamedUqName);
            yield return DropConstraintAdo(format, unnamedUqName);
            yield return DropCrossRouteDaoApi(format, unnamedUqName);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 1. Fixture creation (ACCDB dbVersion120 = 128 and Jet 4 MDB dbVersion40 = 64)

    private static Probe CreateFixture(string format, int version) =>
        new(Card, "create-ddl-targeted-" + format, Refs,
            $"Compact M4-targeted DDL fixture in {format.ToUpperInvariant()} (dbVersion={version}): " +
            "Parent & ParentAlt (3 rows each; PK Id + named UNIQUEs on Text/Long/Date/Currency/Double/Guid + " +
            "2-col (K1,K2) + 3-col (T1,T2,T3)), ChildEmpty (0 rows), ChildPop (2 valid rows), ChildDup (2 duplicate rows), " +
            "ChildOrphan (2 rows w/ orphan row 2), DropParent (2 rows), and DropTarget (1 row; PK, 1/2/3-col named UNIQUE, " +
            "unnamed UNIQUE, 1-col/non-PK/2-col FKs, and ADO CHK_Drop1 & CHK_Drop2).",
            p =>
            {
                string file = $"{FixturePrefix}-{format}.{format}";
                p.Modules("before-create").Create().Modules("after-create").Get("eng", "Version")
                    .CallBind("db", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
                    .Get("db", "Version");

                // Parent and ParentAlt: identical schemas & 3 rows each so CREATE TABLE and ALTER TABLE FK probes
                // stay well below ACE's 32-index / .rA..rZ single-table limits.
                foreach (string parentName in new[] { "Parent", "ParentAlt" })
                {
                    Exec(p,
                        $"CREATE TABLE {parentName} (" +
                        $"Id LONG CONSTRAINT PK_{parentName} PRIMARY KEY, " +
                        $"Code TEXT(16), AltKey LONG, AltDate DATETIME, AltCur CURRENCY, AltDbl DOUBLE, AltGuid GUID, " +
                        $"K1 LONG, K2 TEXT(12), T1 LONG, T2 TEXT(12), T3 DATETIME)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_Code UNIQUE (Code)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_AltKey UNIQUE (AltKey)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_Date UNIQUE (AltDate)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_Cur UNIQUE (AltCur)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_Dbl UNIQUE (AltDbl)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_Guid UNIQUE (AltGuid)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_K1K2 UNIQUE (K1, K2)");
                    Exec(p, $"ALTER TABLE {parentName} ADD CONSTRAINT UQ_{parentName}_T123 UNIQUE (T1, T2, T3)");
                    PopulateParentRows(p, parentName);
                }

                // Child tables for ALTER TABLE ADD CONSTRAINT UNIQUE & FOREIGN KEY tests
                foreach (string childName in new[] { "ChildEmpty", "ChildPop", "ChildDup", "ChildOrphan" })
                {
                    Exec(p,
                        $"CREATE TABLE {childName} (" +
                        $"Id LONG CONSTRAINT PK_{childName} PRIMARY KEY, " +
                        $"PId LONG, PCode TEXT(16), PAltKey LONG, PDate DATETIME, PCur CURRENCY, PDbl DOUBLE, PGuid GUID, " +
                        $"K1 LONG, K2 TEXT(12), T1 LONG, T2 TEXT(12), T3 DATETIME)");
                }

                // ChildPop: 2 valid distinct rows matching Parent/ParentAlt rows 1 and 2
                InsertChildRow(p, "ChildPop", 1, 1, "P1", 101, new DateTime(2026, 1, 1), 10.50m, 1.25, "{00000001-0000-0000-0000-000000000001}", 10, "AA", 100, "X1", new DateTime(2026, 1, 1));
                InsertChildRow(p, "ChildPop", 2, 2, "P2", 102, new DateTime(2026, 2, 2), 20.75m, 2.50, "{00000002-0000-0000-0000-000000000002}", 20, "BB", 200, "X2", new DateTime(2026, 2, 2));

                // ChildDup: 2 rows sharing identical values across PDate, PCur, PDbl, PGuid, (K1,K2), (T1,T2,T3)
                InsertChildRow(p, "ChildDup", 1, 1, "P1", 101, new DateTime(2026, 1, 1), 10.50m, 1.25, "{00000001-0000-0000-0000-000000000001}", 10, "AA", 100, "X1", new DateTime(2026, 1, 1));
                InsertChildRow(p, "ChildDup", 2, 1, "P1", 101, new DateTime(2026, 1, 1), 10.50m, 1.25, "{00000001-0000-0000-0000-000000000001}", 10, "AA", 100, "X1", new DateTime(2026, 1, 1));

                // ChildOrphan: row 1 matches Parent/ParentAlt; row 2 has orphan values not in Parent/ParentAlt
                InsertChildRow(p, "ChildOrphan", 1, 1, "P1", 101, new DateTime(2026, 1, 1), 10.50m, 1.25, "{00000001-0000-0000-0000-000000000001}", 10, "AA", 100, "X1", new DateTime(2026, 1, 1));
                InsertChildRow(p, "ChildOrphan", 2, 999, "NOPE", 999, new DateTime(2099, 1, 1), 999.99m, 999.5, "{00000999-0000-0000-0000-000000000999}", 99, "ZZ", 999, "Z9", new DateTime(2099, 1, 1));

                // DropParent & DropTarget for uniform DROP CONSTRAINT & cross-route DAO API tests
                Exec(p,
                    "CREATE TABLE DropParent (" +
                    "Id LONG CONSTRAINT PK_DropParent PRIMARY KEY, " +
                    "UqCode TEXT(16) CONSTRAINT UQ_DropParent_Code UNIQUE, " +
                    "K1 LONG, K2 TEXT(12), CONSTRAINT UQ_DropParent_K1K2 UNIQUE (K1, K2))");
                Exec(p, "INSERT INTO DropParent (Id, UqCode, K1, K2) VALUES (1, 'DP1', 10, 'AA')");
                Exec(p, "INSERT INTO DropParent (Id, UqCode, K1, K2) VALUES (2, 'DP2', 20, 'BB')");

                Exec(p,
                    "CREATE TABLE DropTarget (" +
                    "Id LONG CONSTRAINT PK_DropTarget PRIMARY KEY, " +
                    "U1 LONG CONSTRAINT UQ_Drop1 UNIQUE, " +
                    "U2A LONG, U2B TEXT(12), " +
                    "U3A LONG, U3B TEXT(12), U3C DATETIME, " +
                    "UAnon DATETIME UNIQUE, " +
                    "Fk1Id LONG, Fk2K1 LONG, Fk2K2 TEXT(12), FkCode TEXT(16), " +
                    "Val LONG, " +
                    "CONSTRAINT UQ_Drop2 UNIQUE (U2A, U2B), " +
                    "CONSTRAINT UQ_Drop3 UNIQUE (U3A, U3B, U3C))");
                Exec(p, "ALTER TABLE DropTarget ADD CONSTRAINT FK_Drop1 FOREIGN KEY (Fk1Id) REFERENCES DropParent (Id)");
                Exec(p, "ALTER TABLE DropTarget ADD CONSTRAINT FK_Drop2 FOREIGN KEY (Fk2K1, Fk2K2) REFERENCES DropParent (K1, K2)");
                Exec(p, "ALTER TABLE DropTarget ADD CONSTRAINT FK_DropCode FOREIGN KEY (FkCode) REFERENCES DropParent (UqCode)");

                // Insert 1 valid row into DropTarget via Recordset
                p.OpenRs("rdt", "db", "DropTarget", Dao.OpenTable)
                    .Call("rdt", "AddNew")
                    .Put("rdt", "Collect", A.I4(1), A.Str("Id"))
                    .Put("rdt", "Collect", A.I4(11), A.Str("U1"))
                    .Put("rdt", "Collect", A.I4(21), A.Str("U2A"))
                    .Put("rdt", "Collect", A.Str("u2"), A.Str("U2B"))
                    .Put("rdt", "Collect", A.I4(31), A.Str("U3A"))
                    .Put("rdt", "Collect", A.Str("u3"), A.Str("U3B"))
                    .Put("rdt", "Collect", A.Date(new DateTime(2026, 4, 1)), A.Str("U3C"))
                    .Put("rdt", "Collect", A.Date(new DateTime(2026, 5, 1)), A.Str("UAnon"))
                    .Put("rdt", "Collect", A.I4(1), A.Str("Fk1Id"))
                    .Put("rdt", "Collect", A.I4(10), A.Str("Fk2K1"))
                    .Put("rdt", "Collect", A.Str("AA"), A.Str("Fk2K2"))
                    .Put("rdt", "Collect", A.Str("DP1"), A.Str("FkCode"))
                    .Put("rdt", "Collect", A.I4(50), A.Str("Val"))
                    .Call("rdt", "Update")
                    .Call("rdt", "Close").Release("rdt");

                p.Errors();
                InspectTables(p, ["Parent", "DropParent", "DropTarget"]);
                InspectRelations(p);
                p.Call("db", "Close").Release("db");

                // Add table-level CHECK constraints CHK_Drop1 & CHK_Drop2 to DropTarget via ADO
                p.Create("ADODB.Connection", "cn")
                    .Put("cn", "Provider", A.Str(AceProvider))
                    .GetBind("cnp", "cn", "Properties").Item("cds", "cnp", A.Str("Data Source"))
                    .Put("cds", "Value", A.Out(file)).Release("cds").Release("cnp")
                    .Call("cn", "Open");
                p.Call("cn", "Execute", A.Str("ALTER TABLE DropTarget ADD CONSTRAINT CHK_Drop1 CHECK (Val > 0)"), A.Missing, A.I4(129));
                ReadAdoErrors(p);
                p.Call("cn", "Execute", A.Str("ALTER TABLE DropTarget ADD CONSTRAINT CHK_Drop2 CHECK (Val < 1000)"), A.Missing, A.I4(129));
                ReadAdoErrors(p);
                p.Call("cn", "Close").Release("cn").Release("eng");

                p.Files("after", keep: true).Modules("end");
            })
        { CreatesFixture = true };

    // -----------------------------------------------------------------------------------------------
    // 2. UNIQUE: CREATE TABLE + ALTER TABLE + CREATE UNIQUE INDEX + duplicate refusals (DAO SQL)

    private static Probe UniqueCreateAndAlterDao(string format) =>
        new(Card, "unique-create-and-alter-dao-" + format, Refs,
            "DAO SQL 1-3 col UNIQUE constraints on Date/Currency/Double/Guid/Long/Text via CREATE TABLE (named & unnamed, " +
            "after PK & standalone), ALTER TABLE ADD CONSTRAINT (empty & populated), CREATE UNIQUE INDEX, and duplicate-row " +
            "refusals on ChildDup. Retains full database & catalog page bytes before/after every statement and after Close.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                foreach ((string label, string sql) in UniqueDdlStatements)
                {
                    ExecDaoKeep(p, label, sql);
                }

                InspectTables(p, UniqueInspectTables);
                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 3. UNIQUE: identical suite via ADO SQL (cn.Execute) + post-close read-only DAO inspection

    private static Probe UniqueCreateAndAlterAdo(string format) =>
        new(Card, "unique-create-and-alter-ado-" + format, Refs,
            "ADO SQL (cn.Execute) 1-3 col UNIQUE constraints on Date/Currency/Double/Guid/Long/Text via CREATE TABLE, " +
            "ALTER TABLE ADD CONSTRAINT (empty & populated), CREATE UNIQUE INDEX, and duplicate-row refusals on ChildDup. " +
            "Retains full database & catalog page bytes before/after every statement and after Close, plus read-only DAO inspection.",
            p =>
            {
                p.Files("before");
                KeepPages(p, "input");
                OpenAdoConnection(p, "cn");
                p.Modules("after-create");
                KeepPages(p, "opened");

                foreach ((string label, string sql) in UniqueDdlStatements)
                {
                    ExecAdoKeep(p, label, sql);
                }

                p.Call("cn", "Close").Release("cn");
                KeepPages(p, "closed");

                // Read-only DAO inspection after ADO close (no file mutation)
                p.Create().OpenDb(readOnly: true);
                InspectTables(p, UniqueInspectTables);
                p.Call("db", "Close").Release("db").Release("eng");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 4. FOREIGN KEY: CREATE TABLE + ALTER TABLE (empty, populated, orphan) + self-ref + DAO cascade err (DAO SQL)

    private static Probe FkCreateAndAlterDao(string format) =>
        new(Card, "fk-create-and-alter-dao-" + format, Refs,
            "DAO SQL 1-3 col FOREIGN KEY constraints via CREATE TABLE and ALTER TABLE ADD CONSTRAINT referencing PK and " +
            "non-PK UNIQUE (Long/Text/Date/Currency/Double/Guid), 2-col & 3-col composite FKs, self-referencing FK, " +
            "empty & populated valid child tables, orphan-row refusals on ChildOrphan, and DAO ON DELETE/UPDATE CASCADE errors. " +
            "Retains full database & catalog page bytes before/after every statement and after Close.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                (string Label, string Sql)[] stmts =
                [
                    // CREATE TABLE FKs referencing Parent (PK + non-PK UNIQUE on 6 scalar types + 2-col + 3-col)
                    ("ct-fk-pk", "CREATE TABLE TFkPk (Id LONG CONSTRAINT PK_TFkPk PRIMARY KEY, PId LONG, CONSTRAINT FK_Pk FOREIGN KEY (PId) REFERENCES Parent (Id))"),
                    ("ct-fk-uqlong", "CREATE TABLE TFkUqLong (Id LONG CONSTRAINT PK_TFkUqLong PRIMARY KEY, A LONG, CONSTRAINT FK_UqLong FOREIGN KEY (A) REFERENCES Parent (AltKey))"),
                    ("ct-fk-uqtext", "CREATE TABLE TFkUqText (Id LONG CONSTRAINT PK_TFkUqText PRIMARY KEY, C TEXT(16), CONSTRAINT FK_UqText FOREIGN KEY (C) REFERENCES Parent (Code))"),
                    ("ct-fk-uqdate", "CREATE TABLE TFkUqDate (Id LONG CONSTRAINT PK_TFkUqDate PRIMARY KEY, D DATETIME, CONSTRAINT FK_UqDate FOREIGN KEY (D) REFERENCES Parent (AltDate))"),
                    ("ct-fk-uqcur", "CREATE TABLE TFkUqCur (Id LONG CONSTRAINT PK_TFkUqCur PRIMARY KEY, M CURRENCY, CONSTRAINT FK_UqCur FOREIGN KEY (M) REFERENCES Parent (AltCur))"),
                    ("ct-fk-uqdbl", "CREATE TABLE TFkUqDbl (Id LONG CONSTRAINT PK_TFkUqDbl PRIMARY KEY, X DOUBLE, CONSTRAINT FK_UqDbl FOREIGN KEY (X) REFERENCES Parent (AltDbl))"),
                    ("ct-fk-uqguid", "CREATE TABLE TFkUqGuid (Id LONG CONSTRAINT PK_TFkUqGuid PRIMARY KEY, G GUID, CONSTRAINT FK_UqGuid FOREIGN KEY (G) REFERENCES Parent (AltGuid))"),
                    ("ct-fk-2comp", "CREATE TABLE TFk2Comp (Id LONG CONSTRAINT PK_TFk2Comp PRIMARY KEY, K1 LONG, K2 TEXT(12), CONSTRAINT FK_2Comp FOREIGN KEY (K1, K2) REFERENCES Parent (K1, K2))"),
                    ("ct-fk-3comp", "CREATE TABLE TFk3Comp (Id LONG CONSTRAINT PK_TFk3Comp PRIMARY KEY, T1 LONG, T2 TEXT(12), T3 DATETIME, CONSTRAINT FK_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES Parent (T1, T2, T3))"),
                    ("ct-fk-self", "CREATE TABLE TFkSelf (Id LONG CONSTRAINT PK_TFkSelf PRIMARY KEY, ParentId LONG, CONSTRAINT FK_Self FOREIGN KEY (ParentId) REFERENCES TFkSelf (Id))"),

                    // Negative DAO SQL CASCADE errors (expected ACE 3289, zero file mutation)
                    ("err-dao-ct-delcasc", "CREATE TABLE TFkCascErr (Id LONG CONSTRAINT PK_TFkCascErr PRIMARY KEY, PId LONG, CONSTRAINT FK_CErr FOREIGN KEY (PId) REFERENCES Parent (Id) ON DELETE CASCADE)"),
                    ("err-dao-ct-updcasc", "CREATE TABLE TFkUpdErr (Id LONG CONSTRAINT PK_TFkUpdErr PRIMARY KEY, PId LONG, CONSTRAINT FK_UErr FOREIGN KEY (PId) REFERENCES Parent (Id) ON UPDATE CASCADE)"),

                    // ALTER TABLE ADD CONSTRAINT FK on empty ChildEmpty referencing ParentAlt
                    ("alt-ce-pk", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_Pk FOREIGN KEY (PId) REFERENCES ParentAlt (Id)"),
                    ("alt-ce-uqlong", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqLong FOREIGN KEY (PAltKey) REFERENCES ParentAlt (AltKey)"),
                    ("alt-ce-uqtext", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqText FOREIGN KEY (PCode) REFERENCES ParentAlt (Code)"),
                    ("alt-ce-uqdate", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqDate FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)"),
                    ("alt-ce-uqcur", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqCur FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur)"),
                    ("alt-ce-uqdbl", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqDbl FOREIGN KEY (PDbl) REFERENCES ParentAlt (AltDbl)"),
                    ("alt-ce-uqguid", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqGuid FOREIGN KEY (PGuid) REFERENCES ParentAlt (AltGuid)"),
                    ("alt-ce-2comp", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)"),
                    ("alt-ce-3comp", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)"),
                    ("err-dao-alt-casc", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_CascErr FOREIGN KEY (PId) REFERENCES ParentAlt (Id) ON DELETE CASCADE"),

                    // ALTER TABLE ADD CONSTRAINT FK on populated valid ChildPop referencing ParentAlt
                    ("alt-cp-date", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Date FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)"),
                    ("alt-cp-cur", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Cur FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur)"),
                    ("alt-cp-dbl", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Dbl FOREIGN KEY (PDbl) REFERENCES ParentAlt (AltDbl)"),
                    ("alt-cp-guid", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Guid FOREIGN KEY (PGuid) REFERENCES ParentAlt (AltGuid)"),
                    ("alt-cp-2comp", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)"),
                    ("alt-cp-3comp", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)"),

                    // Orphan-row refusals on ChildOrphan (observe exact ACE error 3201/3379/3398 & page delta)
                    ("err-co-pk", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_Pk FOREIGN KEY (PId) REFERENCES ParentAlt (Id)"),
                    ("err-co-date", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_Date FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)"),
                    ("err-co-2comp", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)"),
                    ("err-co-3comp", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)"),
                ];

                foreach ((string label, string sql) in stmts)
                {
                    ExecDaoKeep(p, label, sql);
                }

                InspectTables(p,
                [
                    "Parent", "ParentAlt",
                    "TFkPk", "TFkUqLong", "TFkUqText", "TFkUqDate", "TFkUqCur", "TFkUqDbl", "TFkUqGuid",
                    "TFk2Comp", "TFk3Comp", "TFkSelf",
                    "ChildEmpty", "ChildPop", "ChildOrphan",
                ]);
                InspectRelations(p);

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 5. FOREIGN KEY: ADO SQL (cn.Execute) + ON UPDATE/DELETE CASCADE + self-ref + populated/orphan

    private static Probe FkCreateAndAlterAdo(string format) =>
        new(Card, "fk-create-and-alter-ado-" + format, Refs,
            "ADO SQL (cn.Execute) 1-3 col FOREIGN KEY constraints via CREATE TABLE and ALTER TABLE ADD CONSTRAINT " +
            "referencing PK and non-PK UNIQUE (Long/Text/Date/Currency/Double/Guid), 2-col & 3-col composite FKs, " +
            "ON UPDATE CASCADE / ON DELETE CASCADE / both, self-referencing FK, empty & populated valid ChildPop, and " +
            "orphan-row refusals on ChildOrphan. Retains full database & catalog page bytes before/after every statement " +
            "and after Close, plus read-only DAO inspection.",
            p =>
            {
                p.Files("before");
                KeepPages(p, "input");
                OpenAdoConnection(p, "cn");
                p.Modules("after-create");
                KeepPages(p, "opened");

                (string Label, string Sql)[] stmts =
                [
                    // CREATE TABLE FKs referencing Parent (PK + non-PK UNIQUE + 2-col + 3-col + CASCADE variants)
                    ("ct-fk-pk", "CREATE TABLE TFkPk (Id LONG CONSTRAINT PK_TFkPk PRIMARY KEY, PId LONG, CONSTRAINT FK_Pk FOREIGN KEY (PId) REFERENCES Parent (Id))"),
                    ("ct-fk-uqlong", "CREATE TABLE TFkUqLong (Id LONG CONSTRAINT PK_TFkUqLong PRIMARY KEY, A LONG, CONSTRAINT FK_UqLong FOREIGN KEY (A) REFERENCES Parent (AltKey))"),
                    ("ct-fk-uqtext", "CREATE TABLE TFkUqText (Id LONG CONSTRAINT PK_TFkUqText PRIMARY KEY, C TEXT(16), CONSTRAINT FK_UqText FOREIGN KEY (C) REFERENCES Parent (Code))"),
                    ("ct-fk-uqdate", "CREATE TABLE TFkUqDate (Id LONG CONSTRAINT PK_TFkUqDate PRIMARY KEY, D DATETIME, CONSTRAINT FK_UqDate FOREIGN KEY (D) REFERENCES Parent (AltDate))"),
                    ("ct-fk-uqcur", "CREATE TABLE TFkUqCur (Id LONG CONSTRAINT PK_TFkUqCur PRIMARY KEY, M CURRENCY, CONSTRAINT FK_UqCur FOREIGN KEY (M) REFERENCES Parent (AltCur))"),
                    ("ct-fk-uqdbl", "CREATE TABLE TFkUqDbl (Id LONG CONSTRAINT PK_TFkUqDbl PRIMARY KEY, X DOUBLE, CONSTRAINT FK_UqDbl FOREIGN KEY (X) REFERENCES Parent (AltDbl))"),
                    ("ct-fk-uqguid", "CREATE TABLE TFkUqGuid (Id LONG CONSTRAINT PK_TFkUqGuid PRIMARY KEY, G GUID, CONSTRAINT FK_UqGuid FOREIGN KEY (G) REFERENCES Parent (AltGuid))"),
                    ("ct-fk-2comp", "CREATE TABLE TFk2Comp (Id LONG CONSTRAINT PK_TFk2Comp PRIMARY KEY, K1 LONG, K2 TEXT(12), CONSTRAINT FK_2Comp FOREIGN KEY (K1, K2) REFERENCES Parent (K1, K2))"),
                    ("ct-fk-3comp", "CREATE TABLE TFk3Comp (Id LONG CONSTRAINT PK_TFk3Comp PRIMARY KEY, T1 LONG, T2 TEXT(12), T3 DATETIME, CONSTRAINT FK_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES Parent (T1, T2, T3))"),
                    ("ct-fk-updcasc", "CREATE TABLE TFkUpdCasc (Id LONG CONSTRAINT PK_TFkUpdCasc PRIMARY KEY, PId LONG, CONSTRAINT FK_UpdCasc FOREIGN KEY (PId) REFERENCES Parent (Id) ON UPDATE CASCADE)"),
                    ("ct-fk-delcasc", "CREATE TABLE TFkDelCasc (Id LONG CONSTRAINT PK_TFkDelCasc PRIMARY KEY, D DATETIME, CONSTRAINT FK_DelCasc FOREIGN KEY (D) REFERENCES Parent (AltDate) ON DELETE CASCADE)"),
                    ("ct-fk-bothcasc-2", "CREATE TABLE TFkBothCasc2 (Id LONG CONSTRAINT PK_TFkBothCasc2 PRIMARY KEY, K1 LONG, K2 TEXT(12), CONSTRAINT FK_BothCasc2 FOREIGN KEY (K1, K2) REFERENCES Parent (K1, K2) ON UPDATE CASCADE ON DELETE CASCADE)"),
                    ("ct-fk-self", "CREATE TABLE TFkSelf (Id LONG CONSTRAINT PK_TFkSelf PRIMARY KEY, ParentId LONG, CONSTRAINT FK_Self FOREIGN KEY (ParentId) REFERENCES TFkSelf (Id))"),
                    ("ct-fk-self-del", "CREATE TABLE TFkSelfDel (Id LONG CONSTRAINT PK_TFkSelfDel PRIMARY KEY, ParentId LONG, CONSTRAINT FK_SelfDel FOREIGN KEY (ParentId) REFERENCES TFkSelfDel (Id) ON DELETE CASCADE)"),

                    // ALTER TABLE ADD CONSTRAINT FK on empty ChildEmpty referencing ParentAlt (plain + CASCADE)
                    ("alt-ce-pk", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_Pk FOREIGN KEY (PId) REFERENCES ParentAlt (Id)"),
                    ("alt-ce-uqdate-upd", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_DateUpd FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate) ON UPDATE CASCADE"),
                    ("alt-ce-uqcur-del", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_CurDel FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur) ON DELETE CASCADE"),
                    ("alt-ce-uqdbl", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_Dbl FOREIGN KEY (PDbl) REFERENCES ParentAlt (AltDbl)"),
                    ("alt-ce-uqguid-both", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_GuidBoth FOREIGN KEY (PGuid) REFERENCES ParentAlt (AltGuid) ON UPDATE CASCADE ON DELETE CASCADE"),
                    ("alt-ce-2comp-both", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_2CompBoth FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2) ON UPDATE CASCADE ON DELETE CASCADE"),
                    ("alt-ce-3comp", "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)"),

                    // ALTER TABLE ADD CONSTRAINT FK on populated valid ChildPop referencing ParentAlt
                    ("alt-cp-pk-upd", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_PkUpd FOREIGN KEY (PId) REFERENCES ParentAlt (Id) ON UPDATE CASCADE"),
                    ("alt-cp-date", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Date FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)"),
                    ("alt-cp-cur-del", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_CurDel FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur) ON DELETE CASCADE"),
                    ("alt-cp-2comp", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)"),
                    ("alt-cp-3comp", "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)"),

                    // Orphan-row refusals on ChildOrphan via ADO
                    ("err-co-pk", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_Pk FOREIGN KEY (PId) REFERENCES ParentAlt (Id)"),
                    ("err-co-date", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_Date FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)"),
                    ("err-co-2comp", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)"),
                    ("err-co-3comp", "ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)"),
                ];

                foreach ((string label, string sql) in stmts)
                {
                    ExecAdoKeep(p, label, sql);
                }

                p.Call("cn", "Close").Release("cn");
                KeepPages(p, "closed");

                // Read-only DAO inspection after ADO close
                p.Create().OpenDb(readOnly: true);
                InspectTables(p,
                [
                    "Parent", "ParentAlt",
                    "TFkPk", "TFkUqLong", "TFkUqText", "TFkUqDate", "TFkUqCur", "TFkUqDbl", "TFkUqGuid",
                    "TFk2Comp", "TFk3Comp", "TFkUpdCasc", "TFkDelCasc", "TFkBothCasc2", "TFkSelf", "TFkSelfDel",
                    "ChildEmpty", "ChildPop", "ChildOrphan",
                ]);
                InspectRelations(p);
                p.Call("db", "Close").Release("db").Release("eng");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 6. Uniform ALTER TABLE ... DROP CONSTRAINT + negative controls (DAO SQL)

    private static Probe DropConstraintDao(string format, string unnamedUqName) =>
        new(Card, "drop-constraint-dao-" + format, Refs,
            "DAO SQL negative controls (missing constraint, dropping PK/UNIQUE while referenced by FK, dropping column " +
            "belonging to UNIQUE or FK) followed by uniform ALTER TABLE ... DROP CONSTRAINT across 1-col FK, non-PK-ref FK, " +
            "2-col composite FK, 1/2/3-col named & unnamed UNIQUE, PK, and ADO-created CHECK constraints (CHK_Drop1, CHK_Drop2). " +
            "Retains full database & catalog page bytes before/after every statement and after Close.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                foreach ((string label, string sql) in DropStatements(unnamedUqName))
                {
                    ExecDaoKeep(p, label, sql);
                }

                InspectTables(p, ["DropParent", "DropTarget"]);
                InspectRelations(p);
                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 7. Uniform ALTER TABLE ... DROP CONSTRAINT + negative controls (ADO SQL)

    private static Probe DropConstraintAdo(string format, string unnamedUqName) =>
        new(Card, "drop-constraint-ado-" + format, Refs,
            "ADO SQL (cn.Execute) negative controls (missing constraint, dropping PK/UNIQUE while referenced by FK, " +
            "dropping column belonging to UNIQUE or FK) followed by uniform ALTER TABLE ... DROP CONSTRAINT across " +
            "1-col FK, non-PK-ref FK, 2-col composite FK, 1/2/3-col named & unnamed UNIQUE, PK, and CHECK constraints. " +
            "Retains full database & catalog page bytes before/after every statement and after Close, plus read-only DAO inspection.",
            p =>
            {
                p.Files("before");
                KeepPages(p, "input");
                OpenAdoConnection(p, "cn");
                p.Modules("after-create");
                KeepPages(p, "opened");

                foreach ((string label, string sql) in DropStatements(unnamedUqName))
                {
                    ExecAdoKeep(p, label, sql);
                }

                p.Call("cn", "Close").Release("cn");
                KeepPages(p, "closed");

                p.Create().OpenDb(readOnly: true);
                InspectTables(p, ["DropParent", "DropTarget"]);
                InspectRelations(p);
                p.Call("db", "Close").Release("db").Release("eng");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 8. Cross-route DAO API (TableDef.Indexes.Delete / Database.Relations.Delete) <-> SQL DROP CONSTRAINT

    private static Probe DropCrossRouteDaoApi(string format, string unnamedUqName) =>
        new(Card, "drop-cross-route-dao-api-" + format, Refs,
            "Cross-route DAO API <-> SQL parity: negative controls (Indexes.Delete on referenced PK/UNIQUE and on " +
            "backing FK index), deleting SQL-created FKs via db.Relations.Delete, deleting SQL-created 1/2/3-col/unnamed " +
            "UNIQUE & PK via TableDef.Indexes.Delete, plus creating a DAO Relation & DAO UNIQUE Index on ChildEmpty and " +
            "dropping both via SQL ALTER TABLE ... DROP CONSTRAINT. Retains full database & catalog page bytes at every step.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                p.GetBind("tdfs", "db", "TableDefs")
                    .Item("tdp", "tdfs", A.Str("DropParent"))
                    .GetBind("ixp", "tdp", "Indexes")
                    .Item("tdt", "tdfs", A.Str("DropTarget"))
                    .GetBind("ixt", "tdt", "Indexes")
                    .GetBind("rels", "db", "Relations");

                // Negative controls via DAO API
                DaoDeleteKeep(p, "err-dao-del-ref-pk", "ixp", "PK_DropParent");
                DaoDeleteKeep(p, "err-dao-del-ref-uq", "ixp", "UQ_DropParent_Code");
                DaoDeleteKeep(p, "err-dao-del-fk-as-idx", "ixt", "FK_Drop1");
                DaoDeleteKeep(p, "err-dao-del-missing-rel", "rels", "NoSuchRelation");
                DaoDeleteKeep(p, "err-dao-del-missing-idx", "ixt", "NoSuchIndex");

                // Delete SQL-created FKs via DAO Database.Relations.Delete
                DaoDeleteKeep(p, "dao-del-fk1", "rels", "FK_Drop1");
                DaoDeleteKeep(p, "dao-del-fkcode", "rels", "FK_DropCode");
                DaoDeleteKeep(p, "dao-del-fk2", "rels", "FK_Drop2");

                // Delete SQL-created 1/2/3-col named UNIQUE, unnamed UNIQUE, and PK via DAO TableDef.Indexes.Delete
                DaoDeleteKeep(p, "dao-del-uq1", "ixt", "UQ_Drop1");
                DaoDeleteKeep(p, "dao-del-uq2", "ixt", "UQ_Drop2");
                DaoDeleteKeep(p, "dao-del-uq3", "ixt", "UQ_Drop3");
                DaoDeleteKeep(p, "dao-del-uqanon", "ixt", unnamedUqName);
                DaoDeleteKeep(p, "dao-del-pk", "ixt", "PK_DropTarget");

                // Now unreferenced DropParent UNIQUE & PK delete cleanly via DAO Indexes.Delete
                DaoDeleteKeep(p, "dao-del-parent-uq", "ixp", "UQ_DropParent_Code");
                DaoDeleteKeep(p, "dao-del-parent-pk", "ixp", "PK_DropParent");

                p.Release("rels").Release("ixt").Release("tdt").Release("ixp").Release("tdp").Release("tdfs");

                // Reverse direction: create a DAO UNIQUE Index (DateTime) and DAO Relation (DateTime -> Parent.AltDate)
                // on ChildEmpty via DAO API, then drop both via SQL ALTER TABLE ... DROP CONSTRAINT!
                p.GetBind("tdfs2", "db", "TableDefs")
                    .Item("tdc", "tdfs2", A.Str("ChildEmpty"))
                    .CallBind("newix", "tdc", "CreateIndex", A.Str("UQ_DaoCreated_Date"))
                    .Put("newix", "Unique", A.Bool(true))
                    .CallBind("ixf", "newix", "CreateField", A.Str("PDate"))
                    .GetBind("ixfs", "newix", "Fields").Call("ixfs", "Append", A.Obj("ixf"))
                    .GetBind("ixc", "tdc", "Indexes").Call("ixc", "Append", A.Obj("newix"))
                    .Release("ixc").Release("ixfs").Release("ixf").Release("newix").Release("tdc").Release("tdfs2");
                KeepPages(p, "dao-create-uq-date");
                p.Errors();

                p.AddRelation("FK_DaoCreated_Date", "Parent", "ChildEmpty", "AltDate", "PDate", attributes: 0);
                KeepPages(p, "dao-create-fk-date");
                p.Errors();

                ExecDaoKeep(p, "sql-drop-dao-fk", "ALTER TABLE ChildEmpty DROP CONSTRAINT FK_DaoCreated_Date");
                ExecDaoKeep(p, "sql-drop-dao-uq", "ALTER TABLE ChildEmpty DROP CONSTRAINT UQ_DaoCreated_Date");

                InspectTables(p, ["DropParent", "DropTarget", "ChildEmpty"]);
                InspectRelations(p);
                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static (string Label, string Sql)[] DropStatements(string unnamedUqName) =>
    [
        // Negative controls BEFORE dropping FKs (observe exact error codes & zero page mutation)
        ("err-drop-missing", "ALTER TABLE DropTarget DROP CONSTRAINT NoSuchConstraint"),
        ("err-drop-ref-pk", "ALTER TABLE DropParent DROP CONSTRAINT PK_DropParent"),
        ("err-drop-ref-uq1", "ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_Code"),
        ("err-drop-ref-uq2", "ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_K1K2"),
        ("err-dropcol-uq1", "ALTER TABLE DropTarget DROP COLUMN U1"),
        ("err-dropcol-uq2", "ALTER TABLE DropTarget DROP COLUMN U2A"),
        ("err-dropcol-fk1", "ALTER TABLE DropTarget DROP COLUMN Fk1Id"),
        ("err-dropcol-fk2", "ALTER TABLE DropTarget DROP COLUMN Fk2K1"),

        // Uniform DROP CONSTRAINT across FK (1-col, non-PK, 2-col composite), UNIQUE (1/2/3-col, unnamed), PK, CHECK
        ("drop-fk1", "ALTER TABLE DropTarget DROP CONSTRAINT FK_Drop1"),
        ("drop-fkcode", "ALTER TABLE DropTarget DROP CONSTRAINT FK_DropCode"),
        ("drop-fk2", "ALTER TABLE DropTarget DROP CONSTRAINT FK_Drop2"),
        ("drop-uq1", "ALTER TABLE DropTarget DROP CONSTRAINT UQ_Drop1"),
        ("drop-uq2", "ALTER TABLE DropTarget DROP CONSTRAINT UQ_Drop2"),
        ("drop-uq3", "ALTER TABLE DropTarget DROP CONSTRAINT UQ_Drop3"),
        ("drop-uqanon", $"ALTER TABLE DropTarget DROP CONSTRAINT [{unnamedUqName}]"),
        ("drop-pk", "ALTER TABLE DropTarget DROP CONSTRAINT PK_DropTarget"),
        ("drop-chk1", "ALTER TABLE DropTarget DROP CONSTRAINT CHK_Drop1"),
        ("drop-chk2", "ALTER TABLE DropTarget DROP CONSTRAINT CHK_Drop2"),

        // Dropping DropParent's UNIQUE & PK now succeeds once FKs are removed
        ("drop-parent-uqcode", "ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_Code"),
        ("drop-parent-uqk1k2", "ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_K1K2"),
        ("drop-parent-pk", "ALTER TABLE DropParent DROP CONSTRAINT PK_DropParent"),
    ];

    private static void PopulateParentRows(P p, string table)
    {
        p.OpenRs("rp", "db", table, Dao.OpenTable);
        (int Id, string Code, int AltKey, DateTime AltDate, decimal AltCur, double AltDbl, string AltGuid, int K1, string K2, int T1, string T2, DateTime T3)[] rows =
        [
            (1, "P1", 101, new DateTime(2026, 1, 1), 10.50m, 1.25, "{00000001-0000-0000-0000-000000000001}", 10, "AA", 100, "X1", new DateTime(2026, 1, 1)),
            (2, "P2", 102, new DateTime(2026, 2, 2), 20.75m, 2.50, "{00000002-0000-0000-0000-000000000002}", 20, "BB", 200, "X2", new DateTime(2026, 2, 2)),
            (3, "P3", 103, new DateTime(2026, 3, 3), 30.25m, 3.75, "{00000003-0000-0000-0000-000000000003}", 30, "CC", 300, "X3", new DateTime(2026, 3, 3)),
        ];
        foreach (var r in rows)
        {
            p.Call("rp", "AddNew")
                .Put("rp", "Collect", A.I4(r.Id), A.Str("Id"))
                .Put("rp", "Collect", A.Str(r.Code), A.Str("Code"))
                .Put("rp", "Collect", A.I4(r.AltKey), A.Str("AltKey"))
                .Put("rp", "Collect", A.Date(r.AltDate), A.Str("AltDate"))
                .Put("rp", "Collect", A.Cy(r.AltCur), A.Str("AltCur"))
                .Put("rp", "Collect", A.R8(r.AltDbl), A.Str("AltDbl"))
                .Put("rp", "Collect", A.Str(r.AltGuid), A.Str("AltGuid"))
                .Put("rp", "Collect", A.I4(r.K1), A.Str("K1"))
                .Put("rp", "Collect", A.Str(r.K2), A.Str("K2"))
                .Put("rp", "Collect", A.I4(r.T1), A.Str("T1"))
                .Put("rp", "Collect", A.Str(r.T2), A.Str("T2"))
                .Put("rp", "Collect", A.Date(r.T3), A.Str("T3"))
                .Call("rp", "Update");
        }
        p.Call("rp", "Close").Release("rp");
    }

    private static void InsertChildRow(
        P p, string table, int id, int pId, string pCode, int pAltKey, DateTime pDate,
        decimal pCur, double pDbl, string pGuid, int k1, string k2, int t1, string t2, DateTime t3)
    {
        p.OpenRs("rc", "db", table, Dao.OpenTable)
            .Call("rc", "AddNew")
            .Put("rc", "Collect", A.I4(id), A.Str("Id"))
            .Put("rc", "Collect", A.I4(pId), A.Str("PId"))
            .Put("rc", "Collect", A.Str(pCode), A.Str("PCode"))
            .Put("rc", "Collect", A.I4(pAltKey), A.Str("PAltKey"))
            .Put("rc", "Collect", A.Date(pDate), A.Str("PDate"))
            .Put("rc", "Collect", A.Cy(pCur), A.Str("PCur"))
            .Put("rc", "Collect", A.R8(pDbl), A.Str("PDbl"))
            .Put("rc", "Collect", A.Str(pGuid), A.Str("PGuid"))
            .Put("rc", "Collect", A.I4(k1), A.Str("K1"))
            .Put("rc", "Collect", A.Str(k2), A.Str("K2"))
            .Put("rc", "Collect", A.I4(t1), A.Str("T1"))
            .Put("rc", "Collect", A.Str(t2), A.Str("T2"))
            .Put("rc", "Collect", A.Date(t3), A.Str("T3"))
            .Call("rc", "Update")
            .Call("rc", "Close").Release("rc");
    }

    private static void Exec(P p, string sql) =>
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));

    private static void ExecDaoKeep(P p, string label, string sql)
    {
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
        KeepPages(p, label);
        p.Errors();
    }

    private static void ExecAdoKeep(P p, string label, string sql)
    {
        p.Call("cn", "Execute", A.Str(sql), A.Missing, A.I4(129));
        KeepPages(p, label);
        ReadAdoErrors(p);
    }

    private static void DaoDeleteKeep(P p, string label, string collection, string name)
    {
        p.Call(collection, "Delete", A.Str(name));
        KeepPages(p, label);
        p.Errors();
    }

    private static void KeepPages(P p, string label) =>
        p.FilePages(label)
            .NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, FullReadBytes, keep: true)
            .NativeClose("pages");

    private static void OpenAdoConnection(P p, string cn) =>
        p.Create("ADODB.Connection", cn)
            .Put(cn, "Provider", A.Str(AceProvider))
            .GetBind(cn + "_p", cn, "Properties")
            .Item(cn + "_ds", cn + "_p", A.Str("Data Source"))
            .Put(cn + "_ds", "Value", A.In("main"))
            .Release(cn + "_ds").Release(cn + "_p")
            .Call(cn, "Open");

    private static void ReadAdoErrors(P p, string cn = "cn") =>
        p.GetBind("cerrs", cn, "Errors")
            .Get("cerrs", "Count")
            .Each("cerrs", "ce", 16, b => b
                .Get("ce", "Number")
                .Get("ce", "Description")
                .Get("ce", "Source")
                .Get("ce", "NativeError")
                .Get("ce", "SQLState"))
            .Release("cerrs");

    private static void InspectTables(P p, string[] tableNames)
    {
        p.GetBind("tables", "db", "TableDefs").Call("tables", "Refresh");
        foreach (string table in tableNames)
        {
            p.Item("td", "tables", A.Str(table))
                .GetBind("flds", "td", "Fields")
                .Each("flds", "f", 24, b => b.Get("f", "Name").Get("f", "Type").Get("f", "Size")
                    .Get("f", "Attributes").Get("f", "Required").Get("f", "AllowZeroLength"))
                .Release("flds")
                .GetBind("idxs", "td", "Indexes")
                .Get("idxs", "Count")
                .Each("idxs", "ix", 32, b => b.Get("ix", "Name").Get("ix", "Primary")
                    .Get("ix", "Unique").Get("ix", "Required").Get("ix", "IgnoreNulls")
                    .Get("ix", "Clustered").Get("ix", "Foreign")
                    .GetBind("ixf", "ix", "Fields")
                    .Each("ixf", "ifld", 8, c => c.Get("ifld", "Name").Get("ifld", "Attributes"))
                    .Release("ixf"))
                .Release("idxs")
                .Release("td");
        }
        p.Release("tables");
    }

    private static void InspectRelations(P p) =>
        p.GetBind("rels", "db", "Relations").Call("rels", "Refresh")
            .Get("rels", "Count")
            .Each("rels", "rel", 32, b => b
                .Get("rel", "Name")
                .Get("rel", "Table")
                .Get("rel", "ForeignTable")
                .Get("rel", "Attributes")
                .GetBind("rfs", "rel", "Fields")
                .Each("rfs", "rf", 8, c => c.Get("rf", "Name").Get("rf", "ForeignName"))
                .Release("rfs"))
            .Release("rels");
}
