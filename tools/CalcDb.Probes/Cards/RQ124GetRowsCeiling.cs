namespace CalcDb.Probes.Cards;

/// <summary>
/// W-08 / R-DAO-1 / R-CURSOR-1 — Wave 221 live ACE 16 <c>GetRows</c> count-ceiling (<c>3035</c>) and
/// <c>SafeArrayRedim</c> unshrunk-array cliff probe suite (<c>r-q124-getrows-ceiling</c>).
/// Builds compact identical ACCDB (<c>dbVersion120 = 128</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>) fixtures
/// (<c>r-q124-getrows-accdb</c>, <c>r-q124-getrows-mdb</c>) and discriminates across both formats:
/// (1) Exact DAO <c>3035</c> threshold <c>cols * NumRows * 24 &gt; uint.MaxValue</c> for <c>cols in {1,2,3,4,5,6,8,10}</c>
///     across cursors <c>1 (Table)</c>, <c>2 (Dynaset)</c>, <c>4 (Snapshot)</c>, <c>8 (ForwardOnly)</c>, and <c>Options = 256</c>;
/// (2) Exact unshrunk-array threshold <c>(NumRows - actualRows) * cols * 24 &gt;= 2^31</c> immediately below and at
///     the cliff across all cursor types, <c>Options = 256</c>, middle-band counts (<c>5001, 65537, 100000, 1000001</c>),
///     and varying <c>actualRows</c> (<c>3</c> vs <c>5005</c>);
/// (3) Empty, EOF, and BOF precedence (<c>3035</c> vs <c>3021</c>) across cursor types <c>1, 2, 4, 8</c> and <c>1, 5, 10</c> columns;
/// (4) Self-deleted row-0 dynaset (<c>cols = 1, 2, 5, 10</c>) and <c>dbOpenTable</c> (<c>cols = 4</c>) at middle-band,
///     unshrunk cliff, <c>N_max</c>, <c>N_max + 1</c>, and <c>int.MaxValue</c>;
/// (5) Actual <c>rows == count &gt; 5,000</c> (<c>5,001</c> on 5,005-row 1-column <c>T6k</c>) across all cursor types.
/// </summary>
public sealed class RQ124GetRowsCeiling : ICard
{
    private const string Card = "r-q124-getrows-ceiling";
    private const string FixturePrefix = "r-q124-getrows";
    private static readonly string[] Refs = ["W-08", "R-DAO-1", "R-CURSOR-1"];
    private static readonly int[] AllCols = [1, 2, 3, 4, 5, 6, 8, 10];
    private static readonly int[] MidBandCols = [1, 3, 4, 5, 10];
    private static readonly int[] MidBandCounts = [5_001, 65_537, 100_000, 1_000_001];
    private const int FullReadBytes = 1_048_576;

    public IEnumerable<Probe> Probes()
    {
        foreach (var (format, version) in new[] { ("accdb", Dao.Version120), ("mdb", Dao.Version40) })
        {
            yield return CreateFixture(format, version);
            yield return Select3035Cursors(format);
            yield return SelectUnshrunkCursors(format);
            yield return SelectOptions256AndMidBand(format);
            yield return TableCursorsCeilings(format);
            yield return EmptyBofEofPrecedence(format);
            yield return DeletedRow0Unshrunk(format);
            yield return ActualRowsGt5000(format);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // Threshold helpers (x64 VARIANT = 24 bytes)

    private static int NMax(int cols) => checked((int)(uint.MaxValue / (cols * 24L)));

    private static int NUnshrunk(int cols, int actualRows) =>
        checked(actualRows + (int)((0x8000_0000L + (cols * 24L) - 1) / (cols * 24L)));

    private static string SelectT10(int cols, string table = "T10")
    {
        string list = cols == 1
            ? "Id"
            : "Id, " + string.Join(", ", Enumerable.Range(2, cols - 1).Select(i => "C" + i));
        return $"SELECT {list} FROM {table} ORDER BY Id";
    }

    private static void Exec(P p, string sql) =>
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));

    private static void KeepPages(P p, string label) =>
        p.FilePages(label)
            .NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, FullReadBytes, keep: true)
            .NativeClose("pages");

    // -----------------------------------------------------------------------------------------------
    // 1. Fixture creation (ACCDB dbVersion120 = 128 and Jet 4 MDB dbVersion40 = 64)

    private static Probe CreateFixture(string format, int version) =>
        new(Card, "create-getrows-" + format, Refs,
            $"Compact GetRows ceiling fixture in {format.ToUpperInvariant()} (dbVersion={version}): " +
            "3-row tables T1 (1 col), T4 (4 cols), T5 (5 cols), T10 (10 cols); empty tables T1Empty (1 col), T5Empty (5 cols), T10Empty (10 cols); " +
            "and 5,005-row 1-column table T6k built via 2-way cross joins over D10 (10 rows) and T100 (100 rows).",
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
        // 3-row tables for 1, 4, 5, and 10 columns
        Exec(p, "CREATE TABLE T1 (Id LONG CONSTRAINT PK_T1 PRIMARY KEY)");
        for (int r = 1; r <= 3; r++)
            Exec(p, $"INSERT INTO T1 (Id) VALUES ({r})");

        Exec(p, "CREATE TABLE T4 (Id LONG CONSTRAINT PK_T4 PRIMARY KEY, C2 LONG, C3 LONG, C4 LONG)");
        for (int r = 1; r <= 3; r++)
            Exec(p, $"INSERT INTO T4 (Id, C2, C3, C4) VALUES ({r}, {r * 10 + 2}, {r * 10 + 3}, {r * 10 + 4})");

        Exec(p, "CREATE TABLE T5 (Id LONG CONSTRAINT PK_T5 PRIMARY KEY, C2 LONG, C3 LONG, C4 LONG, C5 LONG)");
        for (int r = 1; r <= 3; r++)
            Exec(p, $"INSERT INTO T5 (Id, C2, C3, C4, C5) VALUES ({r}, {r * 10 + 2}, {r * 10 + 3}, {r * 10 + 4}, {r * 10 + 5})");

        Exec(p, "CREATE TABLE T10 (Id LONG CONSTRAINT PK_T10 PRIMARY KEY, C2 LONG, C3 LONG, C4 LONG, C5 LONG, C6 LONG, C7 LONG, C8 LONG, C9 LONG, C10 LONG)");
        for (int r = 1; r <= 3; r++)
            Exec(p, $"INSERT INTO T10 (Id, C2, C3, C4, C5, C6, C7, C8, C9, C10) VALUES ({r}, {r * 10 + 2}, {r * 10 + 3}, {r * 10 + 4}, {r * 10 + 5}, {r * 10 + 6}, {r * 10 + 7}, {r * 10 + 8}, {r * 10 + 9}, {r * 10 + 10})");

        // Empty tables for 1, 5, and 10 columns
        Exec(p, "CREATE TABLE T1Empty (Id LONG CONSTRAINT PK_T1E PRIMARY KEY)");
        Exec(p, "CREATE TABLE T5Empty (Id LONG CONSTRAINT PK_T5E PRIMARY KEY, C2 LONG, C3 LONG, C4 LONG, C5 LONG)");
        Exec(p, "CREATE TABLE T10Empty (Id LONG CONSTRAINT PK_T10E PRIMARY KEY, C2 LONG, C3 LONG, C4 LONG, C5 LONG, C6 LONG, C7 LONG, C8 LONG, C9 LONG, C10 LONG)");

        // 5,005-row 1-column table T6k via D10 (10) -> T100 (100) -> T6k (5,005)
        Exec(p, "CREATE TABLE D10 (N LONG CONSTRAINT PK_D10 PRIMARY KEY)");
        for (int d = 0; d < 10; d++)
            Exec(p, $"INSERT INTO D10 (N) VALUES ({d})");

        Exec(p, "CREATE TABLE T100 (N LONG CONSTRAINT PK_T100 PRIMARY KEY)");
        Exec(p, "INSERT INTO T100 (N) SELECT a.N * 10 + b.N FROM D10 AS a, D10 AS b");

        Exec(p, "CREATE TABLE T6k (Id LONG CONSTRAINT PK_T6k PRIMARY KEY)");
        Exec(p, "INSERT INTO T6k (Id) SELECT a.N * 100 + b.N + 1 FROM T100 AS a, T100 AS b WHERE a.N <= 50 AND a.N * 100 + b.N < 5005");
    }

    // -----------------------------------------------------------------------------------------------
    // 2. Exact DAO 3035 threshold across SELECT cursors 2 (Dynaset), 4 (Snapshot), 8 (ForwardOnly)

    private static Probe Select3035Cursors(string format) =>
        new(Card, "select-3035-cursors-" + format, Refs,
            $"Exact DAO 3035 threshold N_max(c) vs N_max(c)+1 on {format.ToUpperInvariant()} SELECT over 3-row T10 for cols in {{1,2,3,4,5,6,8,10}} across dbOpenDynaset (2), dbOpenSnapshot (4), and dbOpenForwardOnly (8), verifying BOF/EOF/Id and DBEngine.Errors remain intact after 3035.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);
                foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
                {
                    foreach (int c in AllCols)
                    {
                        string sql = SelectT10(c);
                        int nMax = NMax(c);
                        if (type == Dao.OpenForwardOnly)
                        {
                            string r1 = $"f{c}_max";
                            p.OpenRs(r1, "db", sql, type)
                                .Call(r1, "GetRows", A.I4(nMax))
                                .Get(r1, "EOF")
                                .Call(r1, "Close").Release(r1);

                            string r2 = $"f{c}_over";
                            p.OpenRs(r2, "db", sql, type)
                                .Call(r2, "GetRows", A.I4(nMax + 1))
                                .Get(r2, "EOF")
                                .Get(r2, "Collect", A.Str("Id"));
                            if (c is 1 or 5 or 10)
                                p.Errors();
                            p.Call(r2, "Close").Release(r2);
                        }
                        else
                        {
                            string rs = $"t{type}_c{c}";
                            p.OpenRs(rs, "db", sql, type)
                                .Call(rs, "GetRows", A.I4(nMax))
                                .Get(rs, "EOF")
                                .Call(rs, "MoveFirst")
                                .Call(rs, "GetRows", A.I4(nMax + 1))
                                .Get(rs, "BOF")
                                .Get(rs, "EOF")
                                .Get(rs, "Collect", A.Str("Id"));
                            if (c is 1 or 5 or 10)
                                p.Errors();
                            p.Call(rs, "Close").Release(rs);
                        }
                    }
                }
                p.FinishLite("db");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 3. Exact unshrunk-array cliff across SELECT cursors 2, 4, 8

    private static Probe SelectUnshrunkCursors(string format) =>
        new(Card, "select-unshrunk-cursors-" + format, Refs,
            $"Exact SafeArrayRedim unshrunk-array cliff N_unshrunk(c,3)-1 vs N_unshrunk(c,3) on {format.ToUpperInvariant()} SELECT over 3-row T10 for cols in {{1,2,3,4,5,6,8,10}} across dbOpenDynaset (2), dbOpenSnapshot (4), and dbOpenForwardOnly (8).",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);
                foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
                {
                    foreach (int c in AllCols)
                    {
                        string sql = SelectT10(c);
                        int cliff = NUnshrunk(c, 3);
                        if (type == Dao.OpenForwardOnly)
                        {
                            string r1 = $"f{c}_below";
                            p.OpenRs(r1, "db", sql, type)
                                .Call(r1, "GetRows", A.I4(cliff - 1))
                                .Get(r1, "EOF")
                                .Call(r1, "Close").Release(r1);

                            string r2 = $"f{c}_at";
                            p.OpenRs(r2, "db", sql, type)
                                .Call(r2, "GetRows", A.I4(cliff))
                                .Get(r2, "EOF")
                                .Call(r2, "Close").Release(r2);
                        }
                        else
                        {
                            string rs = $"u{type}_c{c}";
                            p.OpenRs(rs, "db", sql, type)
                                .Call(rs, "GetRows", A.I4(cliff - 1))
                                .Get(rs, "EOF")
                                .Call(rs, "MoveFirst")
                                .Call(rs, "GetRows", A.I4(cliff))
                                .Get(rs, "EOF")
                                .Call(rs, "Close").Release(rs);
                        }
                    }
                }
                p.FinishLite("db");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 4. Options = 256 (dbForwardOnly) thresholds + middle-band counts across cursors 2, 4, 8 and Options = 256

    private static Probe SelectOptions256AndMidBand(string format) =>
        new(Card, "select-options256-and-midband-" + format, Refs,
            $"Middle-band counts (5001, 65537, 100000, 1000001) across cols in {{1,3,4,5,10}} x cursors 2, 4, 8 and Options=256 (dbForwardOnly on Snapshot and Dynaset), plus full Options=256 unshrunk cliff and 3035 threshold for cols in {{1,2,3,4,5,6,8,10}} on {format.ToUpperInvariant()}.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                // (a) Middle-band counts across Options=0 cursors 2, 4, 8
                foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
                {
                    foreach (int c in MidBandCols)
                    {
                        string sql = SelectT10(c);
                        if (type == Dao.OpenForwardOnly)
                        {
                            foreach (int n in MidBandCounts)
                            {
                                string rs = $"mb8_c{c}_{n}";
                                p.OpenRs(rs, "db", sql, type)
                                    .Call(rs, "GetRows", A.I4(n))
                                    .Get(rs, "EOF")
                                    .Call(rs, "Close").Release(rs);
                            }
                        }
                        else
                        {
                            string rs = $"mb{type}_c{c}";
                            p.OpenRs(rs, "db", sql, type);
                            for (int i = 0; i < MidBandCounts.Length; i++)
                            {
                                if (i > 0)
                                    p.Call(rs, "MoveFirst");
                                p.Call(rs, "GetRows", A.I4(MidBandCounts[i])).Get(rs, "EOF");
                            }
                            p.Call(rs, "Close").Release(rs);
                        }
                    }
                }

                // (b) Options = 256 (dbForwardOnly) on Snapshot (4): middle-band + exact cliff & 3035 across all 8 column counts
                foreach (int c in MidBandCols)
                {
                    string sql = SelectT10(c);
                    foreach (int n in MidBandCounts)
                    {
                        string rs = $"o4m_c{c}_{n}";
                        p.OpenRs(rs, "db", sql, Dao.OpenSnapshot, A.I4(Dao.ForwardOnlyOpt))
                            .Call(rs, "GetRows", A.I4(n))
                            .Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }
                }
                foreach (int c in AllCols)
                {
                    string sql = SelectT10(c);
                    int cliff = NUnshrunk(c, 3);
                    int nMax = NMax(c);
                    foreach (var (tag, n) in new[] { ("b", cliff - 1), ("a", cliff), ("m", nMax) })
                    {
                        string rs = $"o4_c{c}_{tag}";
                        p.OpenRs(rs, "db", sql, Dao.OpenSnapshot, A.I4(Dao.ForwardOnlyOpt))
                            .Call(rs, "GetRows", A.I4(n))
                            .Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }
                    string rOver = $"o4_c{c}_o";
                    p.OpenRs(rOver, "db", sql, Dao.OpenSnapshot, A.I4(Dao.ForwardOnlyOpt))
                        .Call(rOver, "GetRows", A.I4(nMax + 1))
                        .Get(rOver, "EOF")
                        .Get(rOver, "Collect", A.Str("Id"))
                        .Call(rOver, "GetRows", A.I4(int.MaxValue))
                        .Get(rOver, "EOF")
                        .Call(rOver, "Close").Release(rOver);
                }

                // (c) Options = 256 (dbForwardOnly) on Dynaset (2) for cols in {1, 5, 10}
                foreach (int c in new[] { 1, 5, 10 })
                {
                    string sql = SelectT10(c);
                    int cliff = NUnshrunk(c, 3);
                    int nMax = NMax(c);
                    foreach (var (tag, n) in new[] { ("5k", 5_001), ("64k", 65_537), ("1m", 1_000_001), ("b", cliff - 1), ("a", cliff), ("m", nMax) })
                    {
                        string rs = $"o2_c{c}_{tag}";
                        p.OpenRs(rs, "db", sql, Dao.OpenDynaset, A.I4(Dao.ForwardOnlyOpt))
                            .Call(rs, "GetRows", A.I4(n))
                            .Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }
                    string rOver = $"o2_c{c}_o";
                    p.OpenRs(rOver, "db", sql, Dao.OpenDynaset, A.I4(Dao.ForwardOnlyOpt))
                        .Call(rOver, "GetRows", A.I4(nMax + 1))
                        .Get(rOver, "EOF")
                        .Call(rOver, "GetRows", A.I4(int.MaxValue))
                        .Get(rOver, "EOF")
                        .Call(rOver, "Close").Release(rOver);
                }

                p.FinishLite("db");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 5. Table-opened recordsets: dbOpenTable (1) and table-opened types 2, 4, 8, 4+256

    private static Probe TableCursorsCeilings(string format) =>
        new(Card, "table-cursors-ceilings-" + format, Refs,
            $"Table-opened recordsets on {format.ToUpperInvariant()}: dbOpenTable (1) across T1 (1 col), T4 (4 cols), T5 (5 cols), T10 (10 cols) and table-opened types 2, 4, 8, and 4+256 across T1, T4, T10 at 65537, 1000001, N_unshrunk-1, N_unshrunk, N_max, N_max+1, and int.MaxValue.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                // (a) dbOpenTable (1) on T1, T4, T5, T10
                foreach (var (table, c) in new[] { ("T1", 1), ("T4", 4), ("T5", 5), ("T10", 10) })
                {
                    int cliff = NUnshrunk(c, 3);
                    int nMax = NMax(c);
                    string rs = $"tb1_{table}";
                    p.OpenRs(rs, "db", table, Dao.OpenTable)
                        .Call(rs, "GetRows", A.I4(65_537)).Get(rs, "EOF")
                        .Call(rs, "MoveFirst")
                        .Call(rs, "GetRows", A.I4(1_000_001)).Get(rs, "EOF")
                        .Call(rs, "MoveFirst")
                        .Call(rs, "GetRows", A.I4(cliff - 1)).Get(rs, "EOF")
                        .Call(rs, "MoveFirst")
                        .Call(rs, "GetRows", A.I4(cliff)).Get(rs, "EOF")
                        .Call(rs, "MoveFirst")
                        .Call(rs, "GetRows", A.I4(nMax)).Get(rs, "EOF")
                        .Call(rs, "MoveFirst")
                        .Call(rs, "GetRows", A.I4(nMax + 1)).Get(rs, "BOF").Get(rs, "EOF").Get(rs, "Collect", A.Str("Id"))
                        .Call(rs, "GetRows", A.I4(int.MaxValue)).Get(rs, "BOF").Get(rs, "EOF").Get(rs, "Collect", A.Str("Id"))
                        .Call(rs, "Close").Release(rs);
                }

                // (b) Table-opened types 2, 4, 8, and 4+256 on T1, T4, T10
                foreach (var (table, c) in new[] { ("T1", 1), ("T4", 4), ("T10", 10) })
                {
                    int cliff = NUnshrunk(c, 3);
                    int nMax = NMax(c);
                    foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                    {
                        string rs = $"tb{type}_{table}";
                        p.OpenRs(rs, "db", table, type)
                            .Call(rs, "GetRows", A.I4(1_000_001)).Get(rs, "EOF")
                            .Call(rs, "MoveFirst")
                            .Call(rs, "GetRows", A.I4(cliff - 1)).Get(rs, "EOF")
                            .Call(rs, "MoveFirst")
                            .Call(rs, "GetRows", A.I4(cliff)).Get(rs, "EOF")
                            .Call(rs, "MoveFirst")
                            .Call(rs, "GetRows", A.I4(nMax)).Get(rs, "EOF")
                            .Call(rs, "MoveFirst")
                            .Call(rs, "GetRows", A.I4(nMax + 1)).Get(rs, "BOF").Get(rs, "EOF").Get(rs, "Collect", A.Str("Id"))
                            .Call(rs, "GetRows", A.I4(int.MaxValue)).Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }

                    foreach (var (tag, type, opt) in new[] { ("f8", Dao.OpenForwardOnly, 0), ("s256", Dao.OpenSnapshot, Dao.ForwardOnlyOpt) })
                    {
                        Arg[] extra = opt == 0 ? [] : [A.I4(opt)];
                        foreach (var (ctag, n) in new[] { ("1m", 1_000_001), ("b", cliff - 1), ("a", cliff), ("m", nMax) })
                        {
                            string rs = $"tb_{tag}_{table}_{ctag}";
                            p.OpenRs(rs, "db", table, type, extra)
                                .Call(rs, "GetRows", A.I4(n)).Get(rs, "EOF")
                                .Call(rs, "Close").Release(rs);
                        }
                        string rOver = $"tb_{tag}_{table}_o";
                        p.OpenRs(rOver, "db", table, type, extra)
                            .Call(rOver, "GetRows", A.I4(nMax + 1)).Get(rOver, "EOF").Get(rOver, "Collect", A.Str("Id"))
                            .Call(rOver, "GetRows", A.I4(int.MaxValue)).Get(rOver, "EOF")
                            .Call(rOver, "Close").Release(rOver);
                    }
                }

                p.FinishLite("db");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 6. Empty, EOF, and BOF precedence (3035 vs 3021) across cursors 1, 2, 4, 8 and 1, 5, 10 cols

    private static Probe EmptyBofEofPrecedence(string format) =>
        new(Card, "empty-bof-eof-precedence-" + format, Refs,
            $"Empty, EOF, and BOF GetRows precedence (3035 vs 3021) and BOF/EOF preservation on {format.ToUpperInvariant()} across table-opened (1, 2, 4, 8) and SELECT (2, 4, 8, 4+256) recordsets for 1, 5, and 10 columns.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                var colsSpec = new[] { ("T1Empty", "T1", 1), ("T5Empty", "T5", 5), ("T10Empty", "T10", 10) };

                // (a) Empty recordsets: table-open types 1, 2, 4, 8 and SELECT types 2, 4, 8, 4+256
                foreach (var (emptyTbl, _, c) in colsSpec)
                {
                    int cliff0 = NUnshrunk(c, 0);
                    int nMax = NMax(c);
                    foreach (int type in new[] { Dao.OpenTable, Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
                    {
                        string rs = $"et{type}_c{c}";
                        p.OpenRs(rs, "db", emptyTbl, type)
                            .Call(rs, "GetRows", A.I4(1))
                            .Call(rs, "GetRows", A.I4(cliff0))
                            .Call(rs, "GetRows", A.I4(nMax))
                            .Call(rs, "GetRows", A.I4(nMax + 1))
                            .Get(rs, "BOF").Get(rs, "EOF");
                        if (type == Dao.OpenTable && c == 1)
                            p.Errors();
                        p.Call(rs, "GetRows", A.I4(int.MaxValue))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }

                    string emptySql = SelectT10(c, "T10Empty");
                    foreach (var (tag, type, opt) in new[]
                    {
                        ("s2", Dao.OpenDynaset, 0),
                        ("s4", Dao.OpenSnapshot, 0),
                        ("s8", Dao.OpenForwardOnly, 0),
                        ("s4o", Dao.OpenSnapshot, Dao.ForwardOnlyOpt),
                    })
                    {
                        Arg[] extra = opt == 0 ? [] : [A.I4(opt)];
                        string rs = $"e{tag}_c{c}";
                        p.OpenRs(rs, "db", emptySql, type, extra)
                            .Call(rs, "GetRows", A.I4(1))
                            .Call(rs, "GetRows", A.I4(cliff0))
                            .Call(rs, "GetRows", A.I4(nMax))
                            .Call(rs, "GetRows", A.I4(nMax + 1))
                            .Get(rs, "BOF").Get(rs, "EOF");
                        if (tag == "s4o" && c == 10)
                            p.Errors();
                        p.Call(rs, "GetRows", A.I4(int.MaxValue))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }
                }

                // (b) EOF on populated recordsets (after GetRows(10) -> EOF=True): table 1 and SELECT 2, 4, 8, 4+256
                foreach (var (_, tbl, c) in colsSpec)
                {
                    int nMax = NMax(c);
                    string rt = $"eof1_c{c}";
                    p.OpenRs(rt, "db", tbl, Dao.OpenTable)
                        .Call(rt, "GetRows", A.I4(10))
                        .Get(rt, "BOF").Get(rt, "EOF")
                        .Call(rt, "GetRows", A.I4(1))
                        .Call(rt, "GetRows", A.I4(nMax))
                        .Call(rt, "GetRows", A.I4(nMax + 1))
                        .Get(rt, "BOF").Get(rt, "EOF")
                        .Call(rt, "GetRows", A.I4(int.MaxValue))
                        .Get(rt, "BOF").Get(rt, "EOF")
                        .Call(rt, "Close").Release(rt);

                    string sql = SelectT10(c);
                    foreach (var (tag, type, opt) in new[]
                    {
                        ("s2", Dao.OpenDynaset, 0),
                        ("s4", Dao.OpenSnapshot, 0),
                        ("s8", Dao.OpenForwardOnly, 0),
                        ("s4o", Dao.OpenSnapshot, Dao.ForwardOnlyOpt),
                    })
                    {
                        Arg[] extra = opt == 0 ? [] : [A.I4(opt)];
                        string rs = $"eof_{tag}_c{c}";
                        p.OpenRs(rs, "db", sql, type, extra)
                            .Call(rs, "GetRows", A.I4(10))
                            .Get(rs, "EOF")
                            .Call(rs, "GetRows", A.I4(1))
                            .Call(rs, "GetRows", A.I4(nMax))
                            .Call(rs, "GetRows", A.I4(nMax + 1))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "GetRows", A.I4(int.MaxValue))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }
                }

                // (c) BOF on populated recordsets (MovePrevious from row 1 -> BOF=True, EOF=False): table 1,2,4 and SELECT 2,4
                foreach (var (_, tbl, c) in colsSpec)
                {
                    int nMax = NMax(c);
                    foreach (int type in new[] { Dao.OpenTable, Dao.OpenDynaset, Dao.OpenSnapshot })
                    {
                        string rs = $"boft{type}_c{c}";
                        p.OpenRs(rs, "db", tbl, type)
                            .Call(rs, "MovePrevious")
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "GetRows", A.I4(1))
                            .Call(rs, "GetRows", A.I4(nMax))
                            .Call(rs, "GetRows", A.I4(nMax + 1))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "GetRows", A.I4(int.MaxValue))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }

                    string sql = SelectT10(c);
                    foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                    {
                        string rs = $"bofs{type}_c{c}";
                        p.OpenRs(rs, "db", sql, type)
                            .Call(rs, "MovePrevious")
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "GetRows", A.I4(1))
                            .Call(rs, "GetRows", A.I4(nMax))
                            .Call(rs, "GetRows", A.I4(nMax + 1))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "GetRows", A.I4(int.MaxValue))
                            .Get(rs, "BOF").Get(rs, "EOF")
                            .Call(rs, "Close").Release(rs);
                    }
                }

                p.FinishLite("db");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 7. Self-deleted row-0 (rows == 0) across SELECT dynaset cols 1, 2, 5, 10 and dbOpenTable col 4

    private static Probe DeletedRow0Unshrunk(string format) =>
        new(Card, "deleted-row0-unshrunk-" + format, Refs,
            $"Self-deleted row-0 (rows == 0) GetRows at 5001, 65537, 1000001, N_unshrunk(c,0)-1, N_unshrunk(c,0), N_max(c), N_max(c)+1, and int.MaxValue on {format.ToUpperInvariant()} SELECT dynaset (cols 1, 2, 5, 10) and dbOpenTable (4 cols on T4). Retains full DB page bytes before open and after close.",
            p =>
            {
                p.Files("before-open").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);

                // c = 1 on T1 (deletes row 1), c = 2, 5, 10 on T10 (deletes rows 1, 2, 3 in sequence)
                var cases = new[]
                {
                    ("d1", "SELECT Id FROM T1 ORDER BY Id", Dao.OpenDynaset, 1),
                    ("d2", SelectT10(2), Dao.OpenDynaset, 2),
                    ("d5", SelectT10(5), Dao.OpenDynaset, 5),
                    ("d10", SelectT10(10), Dao.OpenDynaset, 10),
                    ("t4", "T4", Dao.OpenTable, 4),
                };

                foreach (var (rs, source, type, c) in cases)
                {
                    int cliff0 = NUnshrunk(c, 0);
                    int nMax = NMax(c);
                    p.OpenRs(rs, "db", source, type)
                        .Call(rs, "Delete")
                        .Get(rs, "BOF").Get(rs, "EOF")
                        .Call(rs, "GetRows", A.I4(5_001))
                        .Call(rs, "GetRows", A.I4(65_537))
                        .Call(rs, "GetRows", A.I4(1_000_001))
                        .Call(rs, "GetRows", A.I4(cliff0 - 1))
                        .Call(rs, "GetRows", A.I4(cliff0))
                        .Call(rs, "GetRows", A.I4(nMax))
                        .Call(rs, "GetRows", A.I4(nMax + 1))
                        .Call(rs, "GetRows", A.I4(int.MaxValue))
                        .Get(rs, "BOF").Get(rs, "EOF")
                        .Call(rs, "Close").Release(rs);
                }

                p.Call("db", "Close").Release("db").Release("eng")
                    .Files("after-close", keep: true);
                KeepPages(p, "after-close-pages");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 8. Actual rows == count > 5,000 (5,001 on 5,005-row T6k) + actualRows=5005 unshrunk-cliff shift

    private static Probe ActualRowsGt5000(string format) =>
        new(Card, "actual-rows-gt-5000-" + format, Refs,
            $"Actual rows == count = 5,001 on 5,005-row 1-column T6k ({format.ToUpperInvariant()}) across dbOpenTable (1), dbOpenDynaset (2), dbOpenSnapshot (4), dbOpenForwardOnly (8), and Snapshot+256 followed by remaining 4 rows, plus actualRows=5005 unshrunk-cliff shift N_unshrunk(1,5005)-1 (89483490) vs N_unshrunk(1,5005) (89483491) and 3035 at 178956971.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                // (a) rows == count == 5,001 across all 5 cursor configurations
                const string sql = "SELECT Id FROM T6k ORDER BY Id";
                var modes = new (string Tag, string Source, int Type, Arg[] Extra)[]
                {
                    ("t1", "T6k", Dao.OpenTable, []),
                    ("s2", sql, Dao.OpenDynaset, []),
                    ("s4", sql, Dao.OpenSnapshot, []),
                    ("s8", sql, Dao.OpenForwardOnly, []),
                    ("s4o", sql, Dao.OpenSnapshot, [A.I4(Dao.ForwardOnlyOpt)]),
                };
                foreach (var (tag, src, type, extra) in modes)
                {
                    string rs = "r5k_" + tag;
                    p.OpenRs(rs, "db", src, type, extra)
                        .Call(rs, "GetRows", A.I4(5_001))
                        .Get(rs, "EOF")
                        .Call(rs, "GetRows", A.I4(10))
                        .Get(rs, "EOF")
                        .Call(rs, "Close").Release(rs);
                }

                // (b) actualRows = 5,005 shifts the 1-col unshrunk cliff from 89478489 (3 rows) to 89483491 (5005 rows)
                int cliff5k = NUnshrunk(1, 5_005); // 89,483,491
                int nMax1 = NMax(1);               // 178,956,970
                p.OpenRs("rs_shift", "db", sql, Dao.OpenSnapshot)
                    .Call("rs_shift", "GetRows", A.I4(cliff5k - 1)).Get("rs_shift", "EOF")
                    .Call("rs_shift", "MoveFirst")
                    .Call("rs_shift", "GetRows", A.I4(cliff5k)).Get("rs_shift", "EOF")
                    .Call("rs_shift", "MoveFirst")
                    .Call("rs_shift", "GetRows", A.I4(nMax1)).Get("rs_shift", "EOF")
                    .Call("rs_shift", "MoveFirst")
                    .Call("rs_shift", "GetRows", A.I4(nMax1 + 1)).Get("rs_shift", "BOF").Get("rs_shift", "EOF")
                    .Call("rs_shift", "Close").Release("rs_shift");

                p.FinishLite("db");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };
}
