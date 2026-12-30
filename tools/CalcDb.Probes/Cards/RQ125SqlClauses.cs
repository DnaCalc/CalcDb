namespace CalcDb.Probes.Cards;

/// <summary>
/// W-06 / W-07 / R-SQL-1 / R-SQL-2 / R-SQL-3 — Wave W223-Win live ACE 16 probe round 1 (<c>r-q125-sql-clauses</c>)
/// ready-gating <c>v1.4.1</c> <c>M1</c> (general join-tree, outer-join preserved-side ON, GROUP BY expression / HAVING /
/// positional ORDER BY, and Action subquery / joined-action binding &amp; execution).
/// Builds compact identical ACCDB (<c>dbVersion120 = 128</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>) fixtures
/// (<c>r-q125-sql-clauses-accdb</c>, <c>r-q125-sql-clauses-mdb</c>) and captures paired ACCDB + MDB live ACE 16 probes:
/// (1) <c>join-nesting-{accdb,mdb}</c>: 3- and 4-table mixed <c>LEFT</c>/<c>RIGHT</c>/<c>INNER</c> join nesting,
///     inner join as null-extended vs preserved operand of <c>LEFT</c>/<c>RIGHT</c>, inner join over deep outer join,
///     bushy mixed outer joins, and ambiguous outer join (<c>3258</c>) vs join expression (<c>3296</c>) boundaries;
/// (2) <c>outer-join-preserved-on-{accdb,mdb}</c>: unparenthesized vs parenthesized preserved-side <c>ON</c> predicates
///     (<c>Tag = 'X'</c>, <c>Val &gt; 10</c>, <c>Val IS NOT NULL</c>, <c>Val = Val2</c>) on <c>LEFT</c> and symmetric
///     <c>RIGHT</c> joins including an unmatched preserved-side row (<c>A(2, 'X')</c>, <c>B(60, 'Y')</c>) across
///     Snapshot, Dynaset, and ForwardOnly cursors, with <c>WHERE</c>, <c>GROUP BY</c>, 3-table nesting, and <c>OR</c>;
/// (3) <c>groupby-having-orderby-{accdb,mdb}</c>: <c>GROUP BY</c> scalar/subquery/derived-Boolean-Binary-GUID/mixed-type/Null
///     expressions with field metadata, <c>HAVING</c> without <c>GROUP BY</c> (aggregate, bare field, <c>WHERE</c>+bare field,
///     mixed bare field+aggregate), <c>HAVING</c> on non-selected/ungrouped fields, and positional <c>ORDER BY</c>
///     (<c>1</c>, <c>2 DESC, 1 ASC</c>, <c>0</c>, <c>99</c>, <c>-1</c>, <c>1 + 1</c>, <c>1.5</c>, <c>GROUP BY</c>,
///     <c>DISTINCT</c>, <c>UNION</c>, <c>SELECT *</c>, Binary/GUID <c>IIf</c>, and unaliased derived-table comma join);
/// (4) <c>action-subqueries-{accdb,mdb}</c>, <c>action-joined-update-{accdb,mdb}</c>, and
///     <c>action-joined-delete-{accdb,mdb}</c>: subqueries in <c>INSERT VALUES</c>/<c>SELECT</c>, <c>UPDATE SET</c>/<c>WHERE</c>,
///     <c>DELETE WHERE</c> (<c>IN</c>/<c>NOT IN</c>/<c>EXISTS</c>/<c>NOT EXISTS</c>/correlated scalar), joined &amp; derived
///     <c>UPDATE</c>/<c>DELETE</c> (PK, non-PK, 1-to-many, <c>LEFT JOIN</c>, <c>DISTINCTROW</c>, <c>options = 0</c>,
///     <c>DELETE *</c> vs <c>DELETE T.*</c> vs <c>DELETE T.Id</c>, comma delete, unknown qualifier), retaining full database
///     page bytes (<c>nativeRead(keep: true)</c>) before and after every mutating statement and after <c>Close</c>.
/// </summary>
public sealed class RQ125SqlClauses : ICard
{
    private const string Card = "r-q125-sql-clauses";
    private const string FixturePrefix = "r-q125-sql-clauses";
    private static readonly string[] Refs = ["W-06", "W-07", "R-SQL-1", "R-SQL-2", "R-SQL-3"];
    private const int FullReadBytes = 1_048_576;

    public IEnumerable<Probe> Probes()
    {
        foreach (var (format, version) in new[] { ("accdb", Dao.Version120), ("mdb", Dao.Version40) })
        {
            yield return CreateFixture(format, version);
            yield return JoinNesting(format);
            yield return OuterJoinPreservedOn(format);
            yield return GroupByHavingOrderBy(format);
            yield return ActionSubqueries(format);
            yield return ActionJoinedUpdate(format);
            yield return ActionJoinedDelete(format);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 1. Fixture creation (ACCDB dbVersion120 = 128 and Jet 4 MDB dbVersion40 = 64)

    private static Probe CreateFixture(string format, int version) =>
        new(Card, "create-sql-clauses-" + format, Refs,
            $"Compact M1 SQL-clauses fixture in {format.ToUpperInvariant()} (dbVersion={version}): " +
            "join tables A(5), B(6), C(6), D(4); grouping/order tables G(6), G2(2), GBin(3 with Yes/No, Binary(4), GUID); " +
            "action tables T(5), S(5 with non-unique RefId), SPk(5 with PK RefId), SNoPk(3 without PK); and saved query Q_SAgg.",
            p =>
            {
                p.Modules("before-create").Create().Modules("after-create").Get("eng", "Version")
                    .CallBind("db", "eng", "CreateDatabase", A.Out($"{FixturePrefix}-{format}.{format}"), A.Str(Dao.LangGeneral), A.I4(version))
                    .Get("db", "Version");
                PopulateFixture(p);
                p.Call("db", "Close").Release("db").Release("eng").Modules("after-close").Files("after-close", keep: true);
            })
        { CreatesFixture = true };

    private static void PopulateFixture(P p)
    {
        // Join tables A, B, C, D
        Exec(p, "CREATE TABLE A (Id LONG CONSTRAINT PK_A PRIMARY KEY, Tag TEXT(8), Val LONG, Val2 LONG)");
        Exec(p, "INSERT INTO A (Id, Tag, Val, Val2) VALUES (1, 'X', 15, 15)");
        Exec(p, "INSERT INTO A (Id, Tag, Val, Val2) VALUES (2, 'X', 5, 20)");
        Exec(p, "INSERT INTO A (Id, Tag, Val, Val2) VALUES (3, 'Y', 25, 25)");
        Exec(p, "INSERT INTO A (Id, Tag, Val, Val2) VALUES (4, Null, Null, 10)");
        Exec(p, "INSERT INTO A (Id, Tag, Val, Val2) VALUES (5, 'X', 30, 30)");

        Exec(p, "CREATE TABLE B (Id LONG CONSTRAINT PK_B PRIMARY KEY, AId LONG, Tag TEXT(8), Val LONG)");
        Exec(p, "INSERT INTO B (Id, AId, Tag, Val) VALUES (10, 1, 'Y', 100)");
        Exec(p, "INSERT INTO B (Id, AId, Tag, Val) VALUES (20, 3, 'Y', 200)");
        Exec(p, "INSERT INTO B (Id, AId, Tag, Val) VALUES (30, 3, 'Z', 300)");
        Exec(p, "INSERT INTO B (Id, AId, Tag, Val) VALUES (40, 4, 'Y', 400)");
        Exec(p, "INSERT INTO B (Id, AId, Tag, Val) VALUES (50, 5, 'Z', 500)");
        Exec(p, "INSERT INTO B (Id, AId, Tag, Val) VALUES (60, 99, 'Y', 600)");

        Exec(p, "CREATE TABLE C (Id LONG CONSTRAINT PK_C PRIMARY KEY, BId LONG, AId LONG, Label TEXT(8))");
        Exec(p, "INSERT INTO C (Id, BId, AId, Label) VALUES (100, 10, 1, 'c1')");
        Exec(p, "INSERT INTO C (Id, BId, AId, Label) VALUES (200, 20, 3, 'c2')");
        Exec(p, "INSERT INTO C (Id, BId, AId, Label) VALUES (400, 40, 4, 'c4')");
        Exec(p, "INSERT INTO C (Id, BId, AId, Label) VALUES (600, 60, 99, 'c6')");
        Exec(p, "INSERT INTO C (Id, BId, AId, Label) VALUES (700, 777, 2, 'c7')");
        Exec(p, "INSERT INTO C (Id, BId, AId, Label) VALUES (800, 888, 888, 'c8')");

        Exec(p, "CREATE TABLE D (Id LONG CONSTRAINT PK_D PRIMARY KEY, CId LONG, AId LONG, Code TEXT(8))");
        Exec(p, "INSERT INTO D (Id, CId, AId, Code) VALUES (1000, 100, 1, 'd1')");
        Exec(p, "INSERT INTO D (Id, CId, AId, Code) VALUES (2000, 200, 3, 'd2')");
        Exec(p, "INSERT INTO D (Id, CId, AId, Code) VALUES (7000, 700, 2, 'd7')");
        Exec(p, "INSERT INTO D (Id, CId, AId, Code) VALUES (9000, 999, 999, 'd9')");

        // Grouping / HAVING / Positional ORDER BY tables
        Exec(p, "CREATE TABLE G (Id LONG CONSTRAINT PK_G PRIMARY KEY, Grp LONG, Name TEXT(16), Val LONG, Opt TEXT(8))");
        Exec(p, "INSERT INTO G (Id, Grp, Name, Val, Opt) VALUES (1, 1, 'Alpha', 10, 'p')");
        Exec(p, "INSERT INTO G (Id, Grp, Name, Val, Opt) VALUES (2, 1, 'Apricot', -10, 'p')");
        Exec(p, "INSERT INTO G (Id, Grp, Name, Val, Opt) VALUES (3, 2, 'Beta', 20, 'q')");
        Exec(p, "INSERT INTO G (Id, Grp, Name, Val, Opt) VALUES (4, 2, 'Berry', 5, 'q')");
        Exec(p, "INSERT INTO G (Id, Grp, Name, Val, Opt) VALUES (5, 3, 'Gamma', Null, Null)");
        Exec(p, "INSERT INTO G (Id, Grp, Name, Val, Opt) VALUES (6, 3, 'Grape', 15, 'r')");

        Exec(p, "CREATE TABLE G2 (Id LONG CONSTRAINT PK_G2 PRIMARY KEY, Grp LONG, Name TEXT(16), Val LONG)");
        Exec(p, "INSERT INTO G2 (Id, Grp, Name, Val) VALUES (10, 1, 'Delta', 30)");
        Exec(p, "INSERT INTO G2 (Id, Grp, Name, Val) VALUES (11, 2, 'Echo', 2)");

        Exec(p, "CREATE TABLE GBin (Id LONG CONSTRAINT PK_GBin PRIMARY KEY, Flag YESNO, B1 BINARY(4), B2 BINARY(4), U1 GUID, U2 GUID)");
        p.OpenRs("rsBin", "db", "GBin", Dao.OpenTable)
            .GetBind("bf", "rsBin", "Fields")
            .Item("bfId", "bf", A.Str("Id"))
            .Item("bfFl", "bf", A.Str("Flag"))
            .Item("bfB1", "bf", A.Str("B1"))
            .Item("bfB2", "bf", A.Str("B2"))
            .Item("bfU1", "bf", A.Str("U1"))
            .Item("bfU2", "bf", A.Str("U2"));
        AddGBinRow(p, "rsBin", 1, true,  [0x01, 0x02, 0x03, 0x04], [0x09, 0x08, 0x07, 0x06],
            "{00000001-0000-0000-0000-000000000001}", "{00000009-0000-0000-0000-000000000009}");
        AddGBinRow(p, "rsBin", 2, false, [0x05, 0x06, 0x07, 0x08], [0x02, 0x03, 0x04, 0x05],
            "{00000005-0000-0000-0000-000000000005}", "{00000002-0000-0000-0000-000000000002}");
        AddGBinRow(p, "rsBin", 3, true,  [0x01, 0x02, 0x03, 0x04], [0x0A, 0x0B, 0x0C, 0x0D],
            "{00000001-0000-0000-0000-000000000001}", "{0000000A-0000-0000-0000-00000000000A}");
        p.Release("bfU2").Release("bfU1").Release("bfB2").Release("bfB1").Release("bfFl").Release("bfId").Release("bf")
            .Call("rsBin", "Close").Release("rsBin");

        // Action tables T(7), S(6), SPk(7), SNoPk(3) + saved grouped query Q_SAgg
        Exec(p, "CREATE TABLE T (Id LONG CONSTRAINT PK_T PRIMARY KEY, Val LONG, Tag TEXT(8))");
        Exec(p, "INSERT INTO T (Id, Val, Tag) VALUES (1, 10, 'a')");
        Exec(p, "INSERT INTO T (Id, Val, Tag) VALUES (2, 20, 'b')");
        Exec(p, "INSERT INTO T (Id, Val, Tag) VALUES (3, 30, 'c')");
        Exec(p, "INSERT INTO T (Id, Val, Tag) VALUES (4, 40, 'd')");
        Exec(p, "INSERT INTO T (Id, Val, Tag) VALUES (5, 50, 'e')");
        Exec(p, "INSERT INTO T (Id, Val, Tag) VALUES (6, 60, 'f')");
        Exec(p, "INSERT INTO T (Id, Val, Tag) VALUES (7, 70, 'g')");

        Exec(p, "CREATE TABLE S (Id LONG CONSTRAINT PK_S PRIMARY KEY, RefId LONG, Amt LONG, Flag LONG)");
        Exec(p, "INSERT INTO S (Id, RefId, Amt, Flag) VALUES (101, 1, 111, 1)");
        Exec(p, "INSERT INTO S (Id, RefId, Amt, Flag) VALUES (102, 2, 222, 1)");
        Exec(p, "INSERT INTO S (Id, RefId, Amt, Flag) VALUES (103, 2, 250, 0)");
        Exec(p, "INSERT INTO S (Id, RefId, Amt, Flag) VALUES (104, 3, 333, 0)");
        Exec(p, "INSERT INTO S (Id, RefId, Amt, Flag) VALUES (105, 9, 999, 1)");
        Exec(p, "INSERT INTO S (Id, RefId, Amt, Flag) VALUES (106, 6, 666, 1)");

        Exec(p, "CREATE TABLE SPk (RefId LONG CONSTRAINT PK_SPk PRIMARY KEY, Amt LONG, Flag LONG)");
        Exec(p, "INSERT INTO SPk (RefId, Amt, Flag) VALUES (1, 110, 1)");
        Exec(p, "INSERT INTO SPk (RefId, Amt, Flag) VALUES (2, 220, 1)");
        Exec(p, "INSERT INTO SPk (RefId, Amt, Flag) VALUES (3, 330, 0)");
        Exec(p, "INSERT INTO SPk (RefId, Amt, Flag) VALUES (4, 440, 1)");
        Exec(p, "INSERT INTO SPk (RefId, Amt, Flag) VALUES (6, 660, 1)");
        Exec(p, "INSERT INTO SPk (RefId, Amt, Flag) VALUES (7, 770, 1)");
        Exec(p, "INSERT INTO SPk (RefId, Amt, Flag) VALUES (9, 990, 1)");

        Exec(p, "CREATE TABLE SNoPk (RefId LONG, Amt LONG, Flag LONG)");
        Exec(p, "INSERT INTO SNoPk (RefId, Amt, Flag) VALUES (1, 101, 1)");
        Exec(p, "INSERT INTO SNoPk (RefId, Amt, Flag) VALUES (2, 202, 1)");
        Exec(p, "INSERT INTO SNoPk (RefId, Amt, Flag) VALUES (3, 303, 0)");

        p.CallBind("qAgg", "db", "CreateQueryDef", A.Str("Q_SAgg"),
            A.Str("SELECT RefId, Max(Amt) AS MaxAmt FROM S GROUP BY RefId")).Release("qAgg");
    }

    private static void AddGBinRow(P p, string rs, int id, bool flag, byte[] b1, byte[] b2, string u1, string u2)
    {
        p.Call(rs, "AddNew")
            .Put("bfId", "Value", A.I4(id))
            .Put("bfFl", "Value", A.Bool(flag))
            .Put("bfB1", "Value", A.Bytes(b1))
            .Put("bfB2", "Value", A.Bytes(b2))
            .Put("bfU1", "Value", A.Str(u1))
            .Put("bfU2", "Value", A.Str(u2))
            .Call(rs, "Update");
    }

    // -----------------------------------------------------------------------------------------------
    // 2. Mixed LEFT / RIGHT / INNER join nesting (JoinNesting — 22 queries)

    private static Probe JoinNesting(string format) =>
        new(Card, "join-nesting-" + format, Refs,
            $"Mixed LEFT/RIGHT/INNER join nesting on {format.ToUpperInvariant()} (22 queries): " +
            "3-table (A LEFT B) INNER C on preserved vs null-extended side, A INNER (B LEFT C), " +
            "INNER as null-extended vs preserved operand of LEFT and RIGHT, mixed LEFT+RIGHT trees in all parenthesizations, " +
            "and 4-table deep/bushy trees discriminating valid nesting vs ACE 3258 (ambiguous outer joins) and 3296.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                (string Name, string Sql)[] queries =
                [
                    // 3-table mixed INNER + LEFT / RIGHT
                    ("j01_l_in_pres",   "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j02_l_in_null",   "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON B.Id = C.BId ORDER BY A.Id, B.Id, C.Id"),
                    ("j03_in_l_pres",   "SELECT A.Id, B.Id, C.Id FROM A INNER JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j04_in_l_null",   "SELECT A.Id, B.Id, C.Id FROM A INNER JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j05_l_of_in",     "SELECT A.Id, B.Id, C.Id FROM A LEFT JOIN (B INNER JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j06_in_r_null",   "SELECT A.Id, B.Id, C.Id FROM (A INNER JOIN B ON A.Id = B.AId) RIGHT JOIN C ON B.Id = C.BId ORDER BY A.Id, B.Id, C.Id"),
                    ("j07_r_of_in",     "SELECT A.Id, B.Id, C.Id FROM A RIGHT JOIN (B INNER JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id"),

                    // 3-table mixed LEFT + RIGHT in one tree
                    ("j08_l_r_on_b",    "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) RIGHT JOIN C ON B.Id = C.BId ORDER BY A.Id, B.Id, C.Id"),
                    ("j09_l_r_on_a",    "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON A.Id = B.AId) RIGHT JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j10_r_l_on_b",    "SELECT A.Id, B.Id, C.Id FROM (A RIGHT JOIN B ON A.Id = B.AId) LEFT JOIN C ON B.Id = C.BId ORDER BY A.Id, B.Id, C.Id"),
                    ("j11_r_l_on_a",    "SELECT A.Id, B.Id, C.Id FROM (A RIGHT JOIN B ON A.Id = B.AId) LEFT JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j12_l_of_r_c",    "SELECT A.Id, B.Id, C.Id FROM A LEFT JOIN (B RIGHT JOIN C ON B.Id = C.BId) ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j13_l_of_r_b",    "SELECT A.Id, B.Id, C.Id FROM A LEFT JOIN (B RIGHT JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j14_r_of_l_b",    "SELECT A.Id, B.Id, C.Id FROM A RIGHT JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id"),
                    ("j15_r_of_l_c",    "SELECT A.Id, B.Id, C.Id FROM A RIGHT JOIN (B LEFT JOIN C ON B.Id = C.BId) ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id"),

                    // 4-table deep and bushy trees
                    ("j16_l_deep_in",   "SELECT A.Id, B.Id, C.Id, D.Id FROM A LEFT JOIN ((B INNER JOIN C ON B.Id = C.BId) LEFT JOIN D ON C.Id = D.CId) ON A.Id = B.AId ORDER BY A.Id, B.Id, C.Id, D.Id"),
                    ("j17_ll_in_pres",  "SELECT A.Id, B.Id, C.Id, D.Id FROM ((A LEFT JOIN B ON A.Id = B.AId) LEFT JOIN C ON A.Id = C.AId) INNER JOIN D ON A.Id = D.AId ORDER BY A.Id, B.Id, C.Id, D.Id"),
                    ("j18_li_in_c",     "SELECT A.Id, B.Id, C.Id, D.Id FROM ((A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.AId) INNER JOIN D ON C.Id = D.CId ORDER BY A.Id, B.Id, C.Id, D.Id"),
                    ("j19_ll_in_null",  "SELECT A.Id, B.Id, C.Id, D.Id FROM ((A LEFT JOIN B ON A.Id = B.AId) LEFT JOIN C ON B.Id = C.BId) INNER JOIN D ON C.Id = D.CId ORDER BY A.Id, B.Id, C.Id, D.Id"),
                    ("j20_r_l_l",       "SELECT A.Id, B.Id, C.Id, D.Id FROM ((A RIGHT JOIN B ON A.Id = B.AId) LEFT JOIN C ON B.Id = C.BId) LEFT JOIN D ON C.Id = D.CId ORDER BY A.Id, B.Id, C.Id, D.Id"),
                    ("j21_bushy_lr",    "SELECT A.Id, B.Id, C.Id, D.Id FROM (A LEFT JOIN B ON A.Id = B.AId) LEFT JOIN (C RIGHT JOIN D ON C.Id = D.CId) ON A.Id = D.AId ORDER BY A.Id, B.Id, C.Id, D.Id"),
                    ("j22_in_l_r_deep", "SELECT A.Id, B.Id, C.Id, D.Id FROM ((A INNER JOIN B ON A.Id = B.AId) LEFT JOIN C ON A.Id = C.AId) RIGHT JOIN D ON A.Id = D.AId ORDER BY A.Id, B.Id, C.Id, D.Id"),
                ];

                foreach (var (name, sql) in queries)
                    Query(p, name, sql, Dao.OpenSnapshot, readMeta: false, checkErrors: true);

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 3. Preserved-side ON predicates (OuterJoinPreservedSideOnPredicate — 21 queries)

    private static Probe OuterJoinPreservedOn(string format) =>
        new(Card, "outer-join-preserved-on-" + format, Refs,
            $"Preserved-side ON predicates on {format.ToUpperInvariant()} (21 queries): " +
            "unparenthesized vs parenthesized A.Tag='X', A.Val>10, A.Val IS NOT NULL, A.Val=A.Val2 on LEFT JOIN and " +
            "symmetric B.Tag='Y' on RIGHT JOIN (with unmatched preserved rows A(2,'X') and B(60,'Y') settling pre-filter vs " +
            "inner-join demotion), across Snapshot/Dynaset/ForwardOnly, unordered, WHERE, both-sides conjunct, null-side control, " +
            "WHERE control, GROUP BY, 3-table nesting, and OR.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                (string Name, string Sql, int RsType)[] queries =
                [
                    // Unparenthesized preserved-side ON predicates
                    ("p01_unp_eq",      "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON A.Id = B.AId AND A.Tag = 'X' ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p02_unp_gt",      "SELECT A.Id, A.Val, B.Id FROM A LEFT JOIN B ON A.Id = B.AId AND A.Val > 10 ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p03_unp_isnn",    "SELECT A.Id, A.Val, B.Id FROM A LEFT JOIN B ON A.Id = B.AId AND A.Val IS NOT NULL ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p04_unp_cols",    "SELECT A.Id, A.Val, A.Val2, B.Id FROM A LEFT JOIN B ON A.Id = B.AId AND A.Val = A.Val2 ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p05_unp_right",   "SELECT A.Id, B.Id, B.Tag FROM A RIGHT JOIN B ON A.Id = B.AId AND B.Tag = 'Y' ORDER BY B.Id, A.Id", Dao.OpenSnapshot),

                    // Parenthesized preserved-side ON predicates (A(2,'X') has NO match in B!)
                    ("p06_par_eq_snap", "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p07_par_eq_dyn",  "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') ORDER BY A.Id, B.Id", Dao.OpenDynaset),
                    ("p08_par_eq_fwd",  "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') ORDER BY A.Id, B.Id", Dao.OpenForwardOnly),
                    ("p09_par_noord_s", "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X')", Dao.OpenSnapshot),
                    ("p10_par_noord_d", "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X')", Dao.OpenDynaset),
                    ("p11_par_gt",      "SELECT A.Id, A.Val, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Val > 10) ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p12_par_isnn",    "SELECT A.Id, A.Val, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Val IS NOT NULL) ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p13_par_cols",    "SELECT A.Id, A.Val, A.Val2, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Val = A.Val2) ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p14_par_right",   "SELECT A.Id, B.Id, B.Tag FROM A RIGHT JOIN B ON (A.Id = B.AId AND B.Tag = 'Y') ORDER BY B.Id, A.Id", Dao.OpenSnapshot),
                    ("p15_par_where",   "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') WHERE A.Id <= 4 ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p16_par_both",    "SELECT A.Id, A.Tag, B.Id, B.Tag FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X' AND B.Tag = 'Y') ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p17_par_nullside","SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId AND B.Tag = 'Y') ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p18_ctrl_where",  "SELECT A.Id, A.Tag, B.Id FROM A LEFT JOIN B ON A.Id = B.AId WHERE A.Tag = 'X' ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                    ("p19_par_groupby", "SELECT A.Tag, Count(*) AS Cnt FROM A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X') GROUP BY A.Tag ORDER BY A.Tag", Dao.OpenSnapshot),
                    ("p20_par_3tbl",    "SELECT A.Id, B.Id, C.Id FROM (A LEFT JOIN B ON (A.Id = B.AId AND A.Tag = 'X')) LEFT JOIN C ON A.Id = C.AId ORDER BY A.Id, B.Id, C.Id", Dao.OpenSnapshot),
                    ("p21_par_or",      "SELECT A.Id, B.Id FROM A LEFT JOIN B ON (A.Id = B.AId OR A.Tag = 'X') ORDER BY A.Id, B.Id", Dao.OpenSnapshot),
                ];

                foreach (var (name, sql, rsType) in queries)
                    Query(p, name, sql, rsType, readMeta: false, checkErrors: true);

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 4. GROUP BY expressions, HAVING without GROUP BY / fields, & positional ORDER BY (39 queries)

    private static Probe GroupByHavingOrderBy(string format) =>
        new(Card, "groupby-having-orderby-" + format, Refs,
            $"GROUP BY expressions, HAVING clauses, and positional ORDER BY on {format.ToUpperInvariant()} (39 queries): " +
            "GROUP BY Val+1, Left(Name,1), IIf(Val>10,'Hi','Lo'), Abs(Val), non-matching SELECT (3122), subquery key, " +
            "derived Boolean/GUID/Binary keys, mixed-type IIf key, Null key (with Field.Type/Size); HAVING without GROUP BY " +
            "(aggregate true/false, bare field, WHERE+bare field, mixed bare field+aggregate), HAVING on non-selected/ungrouped fields; " +
            "positional ORDER BY 1, 2 DESC/1 ASC, 0, 99, -1, 1+1, 1.5, GROUP BY, DISTINCT, UNION (including 1.5/0/99), SELECT *, " +
            "Binary/GUID IIf projections, and unaliased derived-table comma join.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                // GROUP BY expressions (with Field.Type/Size metadata!)
                (string Name, string Sql, bool Meta)[] groupQueries =
                [
                    ("g01_add",         "SELECT Val + 1 AS V1, Count(*) AS Cnt FROM G GROUP BY Val + 1 ORDER BY Val + 1", true),
                    ("g02_left",        "SELECT Left(Name, 1) AS Init, Count(*) AS Cnt, Sum(Val) AS S FROM G GROUP BY Left(Name, 1) ORDER BY Left(Name, 1)", true),
                    ("g03_iif",         "SELECT IIf(Val > 10, 'Hi', 'Lo') AS Band, Count(*) AS Cnt FROM G GROUP BY IIf(Val > 10, 'Hi', 'Lo') ORDER BY IIf(Val > 10, 'Hi', 'Lo')", true),
                    ("g04_abs",         "SELECT Abs(Val) AS AV, Count(*) AS Cnt FROM G GROUP BY Abs(Val) ORDER BY Abs(Val)", true),
                    ("g05_mismatch",    "SELECT Val + 2 AS V2, Count(*) AS Cnt FROM G GROUP BY Val + 1", false),
                    ("g06_subq_key",    "SELECT Count(*) AS Cnt FROM G GROUP BY (SELECT Max(Val) FROM G2)", false),
                    ("g07_der_bool",    "SELECT d.Flag, Count(*) AS Cnt FROM (SELECT Flag FROM GBin) AS d GROUP BY d.Flag ORDER BY d.Flag", true),
                    ("g08_der_guid",    "SELECT d.U1, Count(*) AS Cnt FROM (SELECT U1 FROM GBin) AS d GROUP BY d.U1", true),
                    ("g09_der_bin",     "SELECT d.B1, Count(*) AS Cnt FROM (SELECT B1 FROM GBin) AS d GROUP BY d.B1", true),
                    ("g10_mix_iif",     "SELECT IIf(Val > 10, 1, 'x') AS Mix, Count(*) AS Cnt FROM G GROUP BY IIf(Val > 10, 1, 'x') ORDER BY IIf(Val > 10, 1, 'x')", true),
                    ("g11_null_key",    "SELECT Null AS N, Count(*) AS Cnt FROM G GROUP BY Null", true),
                ];

                // HAVING without GROUP BY & ungrouped fields
                (string Name, string Sql, bool Meta)[] havingQueries =
                [
                    ("h01_nogrp_true",  "SELECT Count(*) AS Cnt FROM G HAVING Count(*) > 1", false),
                    ("h02_nogrp_false", "SELECT Count(*) AS Cnt FROM G HAVING Count(*) > 999", false),
                    ("h03_nogrp_sum",   "SELECT Sum(Val) AS S FROM G HAVING Sum(Val) > 0", false),
                    ("h04_nogrp_id",    "SELECT Id FROM G HAVING Id > 2 ORDER BY Id", false),
                    ("h05_whr_havfld",  "SELECT Count(*) AS Cnt FROM G WHERE Grp <= 2 HAVING Val > 5", false),
                    ("h06_mix_fld_agg", "SELECT Count(*) AS Cnt FROM G HAVING Val > 5 AND Count(*) > 1", false),
                    ("h07_agg_notsel",  "SELECT Grp, Sum(Val) AS S FROM G GROUP BY Grp HAVING Max(Id) > 2 ORDER BY Grp", false),
                    ("h08_key_in_hav",  "SELECT Grp, Sum(Val) AS S FROM G GROUP BY Grp HAVING Grp > 1 ORDER BY Grp", false),
                    ("h09_ungrp_3122",  "SELECT Grp, Sum(Val) AS S FROM G GROUP BY Grp HAVING Val > 5", false),
                    ("h10_key_notsel",  "SELECT Sum(Val) AS S FROM G GROUP BY Grp HAVING Grp > 1 ORDER BY Grp", false),
                ];

                // Positional ORDER BY & derived-table FROM boundary
                (string Name, string Sql, bool Meta)[] orderQueries =
                [
                    ("o01_pos1",        "SELECT Id, Name, Val FROM G ORDER BY 1", false),
                    ("o02_pos2d_1a",    "SELECT Id, Name, Val FROM G ORDER BY 2 DESC, 1 ASC", false),
                    ("o03_pos0",        "SELECT Id, Name, Val FROM G ORDER BY 0", false),
                    ("o04_pos99",       "SELECT Id, Name, Val FROM G ORDER BY 99", false),
                    ("o05_pos_neg1",    "SELECT Id, Name, Val FROM G ORDER BY -1", false),
                    ("o06_expr_1p1",    "SELECT Id, Name, Val FROM G ORDER BY 1 + 1, Id", false),
                    ("o07_num_1p5",     "SELECT Id, Name, Val FROM G ORDER BY 1.5, Id", false),
                    ("o08_groupby_pos", "SELECT Grp, Sum(Val) AS S FROM G GROUP BY Grp ORDER BY 2 DESC, 1 ASC", false),
                    ("o09_dist_pos",    "SELECT DISTINCT Grp, Opt FROM G ORDER BY 2 DESC, 1 ASC", false),
                    ("o10_union_pos",   "SELECT Id, Name, Val FROM G UNION SELECT Id, Name, Val FROM G2 ORDER BY 3 DESC, 1 ASC", false),
                    ("o11_union_1p5",   "SELECT Id, Name, Val FROM G UNION SELECT Id, Name, Val FROM G2 ORDER BY 1.5", false),
                    ("o12_union_0",     "SELECT Id, Name, Val FROM G UNION SELECT Id, Name, Val FROM G2 ORDER BY 0", false),
                    ("o13_union_99",    "SELECT Id, Name, Val FROM G UNION SELECT Id, Name, Val FROM G2 ORDER BY 99", false),
                    ("o14_star_pos",    "SELECT * FROM G ORDER BY 2 DESC, 1 ASC", false),
                    ("o15_bin_iif_pos", "SELECT Id, IIf(Flag, B1, B2) AS Bx FROM GBin ORDER BY 2, 1", true),
                    ("o16_gid_iif_pos", "SELECT Id, IIf(Flag, U1, U2) AS Ux FROM GBin ORDER BY 2, 1", true),
                    ("o17_der_alias_c", "SELECT d.Id, G2.Id FROM (SELECT Id FROM G WHERE Id <= 2) AS d, G2 ORDER BY d.Id, G2.Id", false),
                    ("o18_der_unali_c", "SELECT G2.Id FROM (SELECT Id FROM G WHERE Id <= 2), G2 ORDER BY G2.Id", false),
                ];

                foreach (var (name, sql, meta) in groupQueries.Concat(havingQueries).Concat(orderQueries))
                    Query(p, name, sql, Dao.OpenSnapshot, readMeta: meta, checkErrors: true);

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 5. Action subqueries: INSERT / UPDATE / DELETE with full page byte retention (15 statements)

    private static Probe ActionSubqueries(string format) =>
        new(Card, "action-subqueries-" + format, Refs,
            $"Action SQL subqueries on {format.ToUpperInvariant()} with full nativeRead(keep: true) page bytes before/after every statement: " +
            "INSERT VALUES top-level/nested scalar subquery, FROM-less INSERT SELECT scalar subquery, FROM INSERT SELECT scalar subquery; " +
            "UPDATE SET correlated/non-correlated/non-agg scalar subquery (3073?) and UPDATE WHERE IN/EXISTS/correlated scalar; " +
            "DELETE WHERE IN, EXISTS, correlated scalar, NOT IN, and NOT EXISTS.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                // INSERT with subqueries
                ExecKeep(p, "ins-val-subq",     "INSERT INTO T (Id, Val, Tag) VALUES (99, (SELECT Max(Amt) FROM S), 'v1')");
                ExecKeep(p, "ins-val-nest",     "INSERT INTO T (Id, Val, Tag) VALUES (98, 1 + (SELECT Max(Amt) FROM S), 'v2')");
                ExecKeep(p, "ins-const-sel",    "INSERT INTO T (Id, Val, Tag) SELECT 97, (SELECT Max(Amt) FROM S), 'v3'");
                ExecKeep(p, "ins-from-subq",    "INSERT INTO T (Id, Val, Tag) SELECT 96, 10 + (SELECT Max(Amt) FROM S), 'v4' FROM SPk WHERE RefId = 1");

                // UPDATE with subqueries in SET vs WHERE
                ExecKeep(p, "upd-set-corr",     "UPDATE T SET Val = (SELECT Max(Amt) FROM S WHERE S.RefId = T.Id) WHERE Id = 1");
                ExecKeep(p, "upd-set-uncorr",   "UPDATE T SET Val = (SELECT Max(Amt) FROM S) WHERE Id = 1");
                ExecKeep(p, "upd-set-noagg",    "UPDATE T SET Val = (SELECT Amt FROM SPk WHERE SPk.RefId = T.Id) WHERE Id = 1");
                ExecKeep(p, "upd-whr-in",       "UPDATE T SET Val = Val + 1 WHERE Id IN (SELECT RefId FROM S WHERE Flag = 1)");
                ExecKeep(p, "upd-whr-exists",   "UPDATE T SET Val = Val + 2 WHERE EXISTS (SELECT 1 FROM S WHERE S.RefId = T.Id AND S.Flag = 1)");
                ExecKeep(p, "upd-whr-scalar",   "UPDATE T SET Val = Val + 3 WHERE Val < (SELECT Max(Amt) FROM S WHERE S.RefId = T.Id)");

                Query(p, "t_after_upd", "SELECT Id, Val, Tag FROM T ORDER BY Id", Dao.OpenSnapshot);

                // DELETE with subqueries in WHERE
                ExecKeep(p, "del-whr-in",       "DELETE FROM T WHERE Id IN (SELECT RefId FROM S WHERE Flag = 1)");
                ExecKeep(p, "del-whr-exists",   "DELETE FROM T WHERE EXISTS (SELECT 1 FROM S WHERE S.RefId = T.Id AND S.Flag = 0)");
                ExecKeep(p, "del-whr-scalar",   "DELETE FROM T WHERE Val < (SELECT Max(Amt) FROM SPk WHERE SPk.RefId = T.Id)");
                ExecKeep(p, "del-whr-notin",    "DELETE FROM T WHERE Id NOT IN (SELECT RefId FROM SPk WHERE Flag = 1)");
                ExecKeep(p, "del-whr-notex",    "DELETE FROM T WHERE NOT EXISTS (SELECT 1 FROM S WHERE S.RefId = T.Id)");

                Query(p, "t_after_del", "SELECT Id, Val, Tag FROM T ORDER BY Id", Dao.OpenSnapshot);

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 6. Joined & derived UPDATE statements with full page byte retention (10 statements)

    private static Probe ActionJoinedUpdate(string format) =>
        new(Card, "action-joined-update-" + format, Refs,
            $"Joined and derived UPDATE statements on {format.ToUpperInvariant()} with full nativeRead(keep: true) page bytes before/after every statement: " +
            "PK-to-PK INNER JOIN, non-PK INNER JOIN, 1-to-many INNER JOIN, LEFT JOIN with unmatched row, multi-table UPDATE without dbFailOnError (options=0), " +
            "UPDATE targeting derived subquery, joined UPDATE with ungrouped derived subquery, grouped derived subquery, grouped saved query Q_SAgg, and targeting derived side.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                ExecKeep(p, "u01-pk-inner",     "UPDATE (T INNER JOIN SPk ON T.Id = SPk.RefId) SET T.Val = SPk.Amt WHERE SPk.Flag = 1");
                ExecKeep(p, "u02-nopk-inner",   "UPDATE T INNER JOIN SNoPk ON T.Id = SNoPk.RefId SET T.Val = SNoPk.Amt WHERE SNoPk.Flag = 1");
                ExecKeep(p, "u03-1tom-inner",   "UPDATE T INNER JOIN S ON T.Id = S.RefId SET T.Val = S.Amt WHERE S.Flag = 1");
                ExecKeep(p, "u04-left-join",    "UPDATE T LEFT JOIN SPk ON T.Id = SPk.RefId SET T.Val = IIf(SPk.Amt Is Null, -1, SPk.Amt) WHERE T.Id IN (4, 5)");
                ExecKeep(p, "u05-multi-noerr",  "UPDATE T INNER JOIN SPk ON T.Id = SPk.RefId SET T.Val = T.Val + 1, SPk.Amt = SPk.Amt + 1 WHERE T.Id = 1", options: 0);
                ExecKeep(p, "u06-target-der",   "UPDATE (SELECT Id, Val FROM T) AS d SET d.Val = 777 WHERE d.Id = 1");
                ExecKeep(p, "u07-join-der",     "UPDATE T INNER JOIN (SELECT RefId, Amt FROM SPk WHERE Flag = 1) AS d ON T.Id = d.RefId SET T.Val = d.Amt");
                ExecKeep(p, "u08-join-der-agg", "UPDATE T INNER JOIN (SELECT RefId, Max(Amt) AS MA FROM S GROUP BY RefId) AS d ON T.Id = d.RefId SET T.Val = d.MA");
                ExecKeep(p, "u09-join-qagg",    "UPDATE T INNER JOIN Q_SAgg ON T.Id = Q_SAgg.RefId SET T.Val = Q_SAgg.MaxAmt");
                ExecKeep(p, "u10-join-set-der", "UPDATE T INNER JOIN (SELECT RefId, Amt FROM SPk) AS d ON T.Id = d.RefId SET d.Amt = 888 WHERE T.Id = 2");

                Query(p, "t_after", "SELECT Id, Val, Tag FROM T ORDER BY Id", Dao.OpenSnapshot);
                Query(p, "spk_after", "SELECT RefId, Amt, Flag FROM SPk ORDER BY RefId", Dao.OpenSnapshot);

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 7. Joined & derived DELETE statements with full page byte retention (17 statements)

    private static Probe ActionJoinedDelete(string format) =>
        new(Card, "action-joined-delete-" + format, Refs,
            $"Joined and derived DELETE statements on {format.ToUpperInvariant()} with full nativeRead(keep: true) page bytes before/after every statement: " +
            "DELETE *, DELETE (no target), DELETE T.Id (unparenthesized & parenthesized), parenthesized DELETE T.*, comma DELETE T.*, unknown qualifier, " +
            "non-PK join with/without DISTINCTROW, duplicate-target join without dbFailOnError (options=0) and with DISTINCTROW, " +
            "derived subquery join (ungrouped & grouped, with/without DISTINCTROW), and LEFT JOIN delete on preserved vs null-extended side.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);
                KeepPages(p, "opened");

                ExecKeep(p, "d01-del-star",     "DELETE * FROM T INNER JOIN SPk ON T.Id = SPk.RefId WHERE SPk.Flag = 1");
                ExecKeep(p, "d02-del-bare",     "DELETE FROM T INNER JOIN SPk ON T.Id = SPk.RefId WHERE SPk.Flag = 1");
                ExecKeep(p, "d03-del-col",      "DELETE T.Id FROM T INNER JOIN SPk ON T.Id = SPk.RefId WHERE SPk.Flag = 1");
                ExecKeep(p, "d04-del-par-star", "DELETE T.* FROM (T INNER JOIN SPk ON T.Id = SPk.RefId) WHERE SPk.RefId = 1");
                ExecKeep(p, "d05-del-par-col",  "DELETE T.Id FROM (T INNER JOIN SPk ON T.Id = SPk.RefId) WHERE SPk.RefId = 1");
                ExecKeep(p, "d06-del-comma",    "DELETE T.* FROM T, SPk WHERE T.Id = SPk.RefId AND SPk.RefId = 7");
                ExecKeep(p, "d07-del-badqual",  "DELETE NoSuch.* FROM T INNER JOIN SPk ON T.Id = SPk.RefId");
                ExecKeep(p, "d08-del-nopk",     "DELETE T.* FROM T INNER JOIN SNoPk ON T.Id = SNoPk.RefId WHERE SNoPk.RefId = 3");
                ExecKeep(p, "d09-del-nopk-dr",  "DELETE DISTINCTROW T.* FROM T INNER JOIN SNoPk ON T.Id = SNoPk.RefId WHERE SNoPk.RefId = 3");
                ExecKeep(p, "d10-del-dup-noer", "DELETE T.* FROM T INNER JOIN S ON T.Id = S.RefId WHERE S.RefId = 2", options: 0);
                ExecKeep(p, "d11-del-dup-dr",   "DELETE DISTINCTROW T.* FROM T INNER JOIN S ON T.Id = S.RefId WHERE S.RefId = 2");
                ExecKeep(p, "d12-del-der",      "DELETE T.* FROM T INNER JOIN (SELECT RefId FROM SPk WHERE RefId = 4) AS d ON T.Id = d.RefId");
                ExecKeep(p, "d13-del-der-dr",   "DELETE DISTINCTROW T.* FROM T INNER JOIN (SELECT RefId FROM SPk WHERE RefId = 4) AS d ON T.Id = d.RefId");
                ExecKeep(p, "d14-del-der-agg",  "DELETE T.* FROM T INNER JOIN (SELECT RefId, Max(Amt) AS MA FROM S GROUP BY RefId) AS d ON T.Id = d.RefId WHERE d.RefId = 6");
                ExecKeep(p, "d15-del-dagg-dr",  "DELETE DISTINCTROW T.* FROM T INNER JOIN (SELECT RefId, Max(Amt) AS MA FROM S GROUP BY RefId) AS d ON T.Id = d.RefId WHERE d.RefId = 6");
                ExecKeep(p, "d16-del-left-nl",  "DELETE SPk.* FROM T LEFT JOIN SPk ON T.Id = SPk.RefId WHERE T.Id = 5");
                ExecKeep(p, "d17-del-left-pr",  "DELETE T.* FROM T LEFT JOIN SPk ON T.Id = SPk.RefId WHERE T.Id = 5");

                Query(p, "t_after", "SELECT Id, Val, Tag FROM T ORDER BY Id", Dao.OpenSnapshot);
                Query(p, "spk_after", "SELECT RefId, Amt, Flag FROM SPk ORDER BY RefId", Dao.OpenSnapshot);

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void Exec(P p, string sql) =>
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));

    private static void ExecKeep(P p, string label, string sql, int options = Dao.FailOnError)
    {
        p.Call("db", "Execute", A.Str(sql), A.I4(options))
            .Get("db", "RecordsAffected");
        p.Errors();
        KeepPages(p, label);
    }

    private static void KeepPages(P p, string label) =>
        p.FilePages(label)
            .NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, FullReadBytes, keep: true)
            .NativeClose("pages");

    private static void Query(P p, string rs, string sql, int rsType, bool readMeta = false, bool checkErrors = false)
    {
        p.OpenRs(rs, "db", sql, rsType);
        if (checkErrors)
            p.Errors();
        if (readMeta)
        {
            p.GetBind(rs + "_f", rs, "Fields")
                .Each(rs + "_f", "f", 16, b => b.Get("f", "Name").Get("f", "Type").Get("f", "Size"))
                .Release(rs + "_f");
        }
        p.Get(rs, "EOF")
            .Call(rs, "GetRows", A.I4(64))
            .Call(rs, "Close").Release(rs);
    }
}
