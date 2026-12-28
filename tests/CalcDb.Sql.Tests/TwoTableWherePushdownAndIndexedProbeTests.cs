using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Regression and scaling tests for two-table <c>WHERE</c> pushdown, multi-table <see cref="CompositeIndexSeek"/> slot
/// seeks, streaming single-slot <c>ScanAllFiltered</c>, and indexed inner B-tree join probes (<c>SelectCursor.ProduceTwoTable</c>).
/// </summary>
public sealed unsafe class TwoTableWherePushdownAndIndexedProbeTests
{
    private const int DbFailOnError = 128;
    private static readonly int[] Expected123 = [1, 2, 3];
    private static readonly int[] Expected101To103 = [101, 102, 103];
    private static readonly int[] Expected1To5 = [1, 2, 3, 4, 5];

    [Fact]
    public void Tbo_shareholders_join_indexed_slot_seek_and_indexed_inner_probe_is_sublinear()
    {
        using var db = CreateEmptyAccdb();
        ExecDdl(db, "CREATE TABLE Shareholders (Code TEXT(16) CONSTRAINT PK_Shareholders PRIMARY KEY, Name TEXT(64), CountryCode TEXT(8))");
        ExecDdl(db, "CREATE TABLE Holdings (ShareCode TEXT(16), [Date] DATETIME, ShareholderCode TEXT(16), NoOfShares LONG, PctOfShares DOUBLE, RandValue DOUBLE, Pad TEXT(120))");
        ExecDdl(db, "CREATE INDEX IX_Holdings_ShareDate ON Holdings (ShareCode, [Date])");
        FlushClose(db);

        // 2,500 multi-page Shareholders + 12,000 multi-page Holdings (only 20 match ShareCode='ANG' AND Date=#27 Nov 2026#).
        SeedShareholders(db, 2_500);
        SeedHoldings(db, totalRows: 12_000, shareholderCount: 2_500, targetCount: 20);

        int holdingsPages = TablePageCount(db, "Holdings");
        int shareholdersPages = TablePageCount(db, "Shareholders");
        Assert.True(holdingsPages >= 100, $"Expected multi-page Holdings (>= 100 pages), got {holdingsPages}.");
        Assert.True(shareholdersPages >= 30, $"Expected multi-page Shareholders (>= 30 pages), got {shareholdersPages}.");

        // Fresh cold-cache read session over the exact sealed bytes to measure true page loads.
        byte[] image = SnapshotBytes(db);
        using var cold = new WritableSqlFixture(image);

        string sql = """
            Select Holdings.ShareCode, Shareholders.Name, 1*Holdings.Date, Holdings.NoOfShares, Holdings.PctOfShares, Holdings.RandValue, Shareholders.CountryCode
            From Holdings
                Inner Join Shareholders ON Holdings.ShareholderCode = Shareholders.Code
            Where ShareCode = 'ANG' And Date = #27 Nov 2026#
            Order By NoOfShares Desc
            """;

        using BoundSelect? plan = BoundSelect.Prepare(sql, cold, out SqlFailure? bindFail);
        Assert.Null(bindFail);

        long loadsBefore = cold.Cache.Counters.Loads;
        using SelectCursor? cur = SelectCursor.Open(plan!, cold, ResultKind.Dynaset, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        long loadsDelta = cold.Cache.Counters.Loads - loadsBefore;

        List<object?[]> rows = DrainCursor(cur!);
        Assert.Equal(20, rows.Count);
        // Descending NoOfShares: 20_000 down to 1_000.
        Assert.Equal("ANG", rows[0][0]);
        Assert.Equal("Holder 000019", rows[0][1]);
        Assert.Equal(20_000, rows[0][3]);
        Assert.Equal("UK", rows[0][6]); // 19 % 3 == 1 -> "UK"
        Assert.Equal("Holder 000000", rows[^1][1]);
        Assert.Equal(1_000, rows[^1][3]);
        Assert.Equal("ZA", rows[^1][6]); // 0 % 3 == 0 -> "ZA"

        // Full scan of Holdings + Shareholders would load >= holdingsPages + shareholdersPages (> 130 pages).
        // Index seek on Holdings (ShareCode, Date) + 20 B-tree seeks into Shareholders.PK loads far fewer.
        Assert.True(
            loadsDelta < (holdingsPages + shareholdersPages) / 2,
            $"Expected sublinear page loads via slot seek + indexed inner probe, got {loadsDelta} vs {holdingsPages}+{shareholdersPages} table pages.");

        // 0-row early exit: missing ShareCode must not scan Shareholders at all.
        using var coldEmpty = new WritableSqlFixture(image);
        string missingSql = sql.Replace("'ANG'", "'ZZZ'", StringComparison.Ordinal);
        using BoundSelect? emptyPlan = BoundSelect.Prepare(missingSql, coldEmpty, out SqlFailure? emptyBind);
        Assert.Null(emptyBind);
        long emptyLoadsBefore = coldEmpty.Cache.Counters.Loads;
        using SelectCursor? emptyCur = SelectCursor.Open(emptyPlan!, coldEmpty, ResultKind.Dynaset, null, out SqlFailure? emptyOpen);
        Assert.Null(emptyOpen);
        long emptyLoadsDelta = coldEmpty.Cache.Counters.Loads - emptyLoadsBefore;
        Assert.Empty(DrainCursor(emptyCur!));
        Assert.True(emptyLoadsDelta <= 10, $"Expected O(log N) loads for 0-row index seek early exit, got {emptyLoadsDelta}.");
    }

    [Fact]
    public void Tbo_shareholders_join_both_sides_join_indexed_uses_seek_narrowed_side_as_driver()
    {
        using var db = CreateEmptyAccdb();
        ExecDdl(db, "CREATE TABLE Shareholders (Code TEXT(16) CONSTRAINT PK_Shareholders PRIMARY KEY, Name TEXT(64), CountryCode TEXT(8))");
        ExecDdl(db, "CREATE TABLE Holdings (ShareCode TEXT(16), [Date] DATETIME, ShareholderCode TEXT(16), NoOfShares LONG, PctOfShares DOUBLE, RandValue DOUBLE, Pad TEXT(120))");
        ExecDdl(db, "CREATE INDEX IX_Holdings_ShareholderCode ON Holdings (ShareholderCode)");
        ExecDdl(db, "CREATE INDEX IX_Holdings_ShareDate ON Holdings (ShareCode, [Date])");
        FlushClose(db);

        SeedShareholders(db, 2_000);
        SeedHoldings(db, totalRows: 8_000, shareholderCount: 2_000, targetCount: 16);

        int holdingsPages = TablePageCount(db, "Holdings");
        int shareholdersPages = TablePageCount(db, "Shareholders");
        byte[] image = SnapshotBytes(db);
        using var cold = new WritableSqlFixture(image);

        string sql = """
            Select Holdings.ShareCode, Shareholders.Name, Holdings.NoOfShares
            From Holdings
                Inner Join Shareholders ON Holdings.ShareholderCode = Shareholders.Code
            Where ShareCode = 'ANG' And Date = #27 Nov 2026#
            Order By NoOfShares Desc
            """;

        using BoundSelect? plan = BoundSelect.Prepare(sql, cold, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        long loadsBefore = cold.Cache.Counters.Loads;
        using SelectCursor? cur = SelectCursor.Open(plan!, cold, ResultKind.Dynaset, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        long loadsDelta = cold.Cache.Counters.Loads - loadsBefore;

        List<object?[]> rows = DrainCursor(cur!);
        Assert.Equal(16, rows.Count);
        Assert.Equal(16_000, rows[0][2]);
        Assert.Equal(1_000, rows[^1][2]);
        Assert.True(
            loadsDelta < (holdingsPages + shareholdersPages) / 2,
            $"Expected sublinear page loads when both join keys are indexed and Holdings is seek-narrowed, got {loadsDelta} vs {holdingsPages}+{shareholdersPages}.");
    }

    [Fact]
    public void Tbo_shareholders_join_unindexed_where_uses_streaming_filter_and_indexed_inner_probe()
    {
        using var db = CreateEmptyAccdb();
        ExecDdl(db, "CREATE TABLE Shareholders (Code TEXT(16) CONSTRAINT PK_Shareholders PRIMARY KEY, Name TEXT(64), CountryCode TEXT(8))");
        ExecDdl(db, "CREATE TABLE Holdings (ShareCode TEXT(16), [Date] DATETIME, ShareholderCode TEXT(16), NoOfShares LONG, PctOfShares DOUBLE, RandValue DOUBLE, Pad TEXT(120))");
        FlushClose(db);

        SeedShareholders(db, 2_500);
        SeedHoldings(db, totalRows: 4_000, shareholderCount: 2_500, targetCount: 18);

        // Verify both Dynaset and Snapshot succeed with tied NoOfShares too (preserving _recordedOrderedTwoTableInnerJoin).
        ExecAction(db, "INSERT INTO Holdings VALUES ('ANG', #27 Nov 2026#, 'SH000001', 5000, 0.01, 100.0, 'tie-row')");

        string sql = """
            Select Holdings.ShareCode, Shareholders.Name, Holdings.NoOfShares
            From Holdings
                Inner Join Shareholders ON Holdings.ShareholderCode = Shareholders.Code
            Where ShareCode = 'ANG' And Date = #27 Nov 2026#
            Order By NoOfShares Desc
            """;

        List<object?[]> dynRows = ReadRows(db, sql, ResultKind.Dynaset);
        List<object?[]> snapRows = ReadRows(db, sql, ResultKind.Snapshot);
        Assert.Equal(19, dynRows.Count);
        Assert.Equal(19, snapRows.Count);
        Assert.Equal(18_000, dynRows[0][2]);
        Assert.Equal(1_000, dynRows[^1][2]);
        for (int i = 0; i < dynRows.Count; i++)
        {
            Assert.Equal(dynRows[i][1], snapRows[i][1]);
            Assert.Equal(dynRows[i][2], snapRows[i][2]);
        }
    }

    [Fact]
    public void Left_and_right_joins_preserve_outer_semantics_with_inline_and_pushed_where()
    {
        using var db = CreateEmptyAccdb();
        ExecDdl(db, "CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, Tag TEXT(16), Pad TEXT(200))");
        ExecDdl(db, "CREATE INDEX IX_L_Tag ON L (Tag)");
        ExecDdl(db, "CREATE TABLE R (ID LONG CONSTRAINT PK_R PRIMARY KEY, LID LONG, Flag LONG, Pad TEXT(200))");
        ExecDdl(db, "CREATE INDEX IX_R_LID ON R (LID)");
        ExecDdl(db, "CREATE INDEX IX_R_Flag ON R (Flag)");
        FlushClose(db);

        // Make both tables multi-page (> 1 page).
        string pad = new('p', 180);
        Assert.Null(db.Workspace.BeginTrans());
        for (int i = 1; i <= 120; i++)
        {
            string tag = i <= 6 ? "KEEP" : "SKIP";
            ExecAction(db, $"INSERT INTO L VALUES ({i}, '{tag}', '{pad}')");
        }
        // R matches L.ID 1..3 with Flag=1, L.ID 4 with Flag=0 (non-matching on WHERE R.Flag=1), and L.ID 5..6 unmatched.
        ExecAction(db, $"INSERT INTO R VALUES (101, 1, 1, '{pad}')");
        ExecAction(db, $"INSERT INTO R VALUES (102, 2, 1, '{pad}')");
        ExecAction(db, $"INSERT INTO R VALUES (103, 3, 1, '{pad}')");
        ExecAction(db, $"INSERT INTO R VALUES (104, 4, 0, '{pad}')");
        for (int i = 5; i <= 120; i++)
        {
            ExecAction(db, $"INSERT INTO R VALUES ({200 + i}, {i + 500}, 0, '{pad}')");
        }
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        // 1. LEFT JOIN with WHERE touching preserved outer side (L.Tag = 'KEEP'):
        //    L.ID 1..4 join R (101..104); L.ID 5..6 emit NULL-extended rows -> 6 rows total.
        List<object?[]> leftOuterWhere = ReadRows(
            db,
            "SELECT L.ID, R.ID FROM L LEFT JOIN R ON L.ID = R.LID WHERE L.Tag = 'KEEP' ORDER BY L.ID ASC",
            ResultKind.Snapshot);
        Assert.Equal(6, leftOuterWhere.Count);
        Assert.Equal(101, leftOuterWhere[0][1]);
        Assert.Equal(104, leftOuterWhere[3][1]);
        Assert.Null(leftOuterWhere[4][1]);
        Assert.Null(leftOuterWhere[5][1]);

        // 2. LEFT JOIN with WHERE R.ID IS NULL (nullable side!):
        //    L.ID 4 matched R (104) so MUST NOT become NULL-extended; only L.ID 5..6 qualify.
        List<object?[]> leftAntiJoin = ReadRows(
            db,
            "SELECT L.ID, R.ID FROM L LEFT JOIN R ON L.ID = R.LID WHERE L.Tag = 'KEEP' AND R.ID IS NULL ORDER BY L.ID ASC",
            ResultKind.Snapshot);
        Assert.Equal(2, leftAntiJoin.Count);
        Assert.Equal(5, leftAntiJoin[0][0]);
        Assert.Equal(6, leftAntiJoin[1][0]);

        // 3. LEFT JOIN with WHERE R.Flag = 1 (nullable side has an index on Flag!):
        //    L.ID 4 matched R (Flag=0) so it MUST NOT become NULL-extended and MUST NOT pass; only L.ID 1..3 qualify.
        List<object?[]> leftInnerIndexedWhere = ReadRows(
            db,
            "SELECT L.ID, R.Flag FROM L LEFT JOIN R ON L.ID = R.LID WHERE R.Flag = 1 ORDER BY L.ID ASC",
            ResultKind.Snapshot);
        Assert.Equal(3, leftInnerIndexedWhere.Count);
        Assert.Equal(Expected123, leftInnerIndexedWhere.Select(static r => (int)r[0]!).ToArray());

        // 4. INNER JOIN with WHERE touching inner side (preFilterInner on R.Flag = 1):
        List<object?[]> innerRightWhere = ReadRows(
            db,
            "SELECT L.ID, R.ID FROM L INNER JOIN R ON L.ID = R.LID WHERE R.Flag = 1 ORDER BY L.ID ASC",
            ResultKind.Snapshot);
        Assert.Equal(3, innerRightWhere.Count);
        Assert.Equal(Expected123, innerRightWhere.Select(static r => (int)r[0]!).ToArray());

        // 5. RIGHT JOIN with WHERE touching preserved side (R.Flag = 1):
        List<object?[]> rightPreservedWhere = ReadRows(
            db,
            "SELECT L.ID, R.ID FROM L RIGHT JOIN R ON L.ID = R.LID WHERE R.Flag = 1 ORDER BY R.ID ASC",
            ResultKind.Snapshot);
        Assert.Equal(3, rightPreservedWhere.Count);
        Assert.Equal(Expected101To103, rightPreservedWhere.Select(static r => (int)r[1]!).ToArray());
    }

    [Fact]
    public void Inner_join_defers_single_side_where_failure_for_unmatched_rows()
    {
        using var db = CreateEmptyAccdb();
        ExecDdl(db, "CREATE TABLE A (K LONG, Val TEXT(16), Pad TEXT(200))");
        ExecDdl(db, "CREATE TABLE B (K LONG CONSTRAINT PK_B PRIMARY KEY, Val TEXT(16), Pad TEXT(200))");
        FlushClose(db);

        string pad = new('q', 180);
        Assert.Null(db.Workspace.BeginTrans());
        // Row with K=9999 has Val='notanumber' (would fail CLng(A.Val) > 0), but has NO match in B!
        ExecAction(db, $"INSERT INTO A VALUES (9999, 'notanumber', '{pad}')");
        for (int i = 1; i <= 80; i++)
        {
            ExecAction(db, $"INSERT INTO A VALUES ({i}, '{i}', '{pad}')");
            ExecAction(db, $"INSERT INTO B VALUES ({i}, '{i}', '{pad}')");
        }
        // Unmatched bad row in B as well.
        ExecAction(db, $"INSERT INTO B VALUES (8888, 'badb', '{pad}')");
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        // Unmatched bad outer row must NOT fail the INNER JOIN.
        List<object?[]> outerClean = ReadRows(
            db,
            "SELECT A.K FROM A INNER JOIN B ON A.K = B.K WHERE CLng(A.Val) <= 5 ORDER BY A.K ASC",
            ResultKind.Snapshot);
        Assert.Equal(Expected1To5, outerClean.Select(static r => (int)r[0]!).ToArray());

        // Unmatched bad inner row must NOT fail the INNER JOIN.
        List<object?[]> innerClean = ReadRows(
            db,
            "SELECT A.K FROM A INNER JOIN B ON A.K = B.K WHERE CLng(B.Val) <= 3 ORDER BY A.K ASC",
            ResultKind.Snapshot);
        Assert.Equal(Expected123, innerClean.Select(static r => (int)r[0]!).ToArray());

        // Matched bad outer row MUST fail cleanly at open.
        ExecAction(db, $"INSERT INTO B VALUES (9999, '9999', '{pad}')");
        using BoundSelect? badPlan = BoundSelect.Prepare(
            "SELECT A.K FROM A INNER JOIN B ON A.K = B.K WHERE CLng(A.Val) > 0 ORDER BY A.K ASC",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? badCur = SelectCursor.Open(badPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(badCur);
        Assert.NotNull(openFail);
    }

    [Fact]
    public void Unindexed_text_hash_join_evaluates_single_and_multi_table_where_inline()
    {
        using var db = CreateEmptyAccdb();
        ExecDdl(db, "CREATE TABLE Shareholders (Code TEXT(16), Name TEXT(64), CountryCode TEXT(8))");
        ExecDdl(db, "CREATE TABLE Holdings (ShareCode TEXT(16), [Date] DATETIME, ShareholderCode TEXT(16), NoOfShares LONG, PctOfShares DOUBLE, RandValue DOUBLE, Pad TEXT(120))");
        FlushClose(db);

        // Neither table has any index; Holdings (3,000 rows) > Shareholders (500 rows) so outer=Shareholders, inner=Holdings.
        SeedShareholders(db, 500);
        SeedHoldings(db, totalRows: 3_000, shareholderCount: 500, targetCount: 15);

        // Single-side WHERE on inner table (Holdings): exercises ScanAllFiltered + preFilterInner in TextHashJoin.
        List<object?[]> innerFiltered = ReadRows(
            db,
            "Select Holdings.ShareCode, Shareholders.Name, Holdings.NoOfShares From Holdings Inner Join Shareholders ON Holdings.ShareholderCode = Shareholders.Code Where ShareCode = 'ANG' And Date = #27 Nov 2026# Order By NoOfShares Desc",
            ResultKind.Snapshot);
        Assert.Equal(15, innerFiltered.Count);
        Assert.Equal(15_000, innerFiltered[0][2]);
        Assert.Equal(1_000, innerFiltered[^1][2]);

        // Multi-table WHERE touching both Holdings and Shareholders: exercises inlineWhere in TextHashJoin.
        List<object?[]> bothFiltered = ReadRows(
            db,
            "Select Holdings.ShareCode, Shareholders.Name, Holdings.NoOfShares, Shareholders.CountryCode From Holdings Inner Join Shareholders ON Holdings.ShareholderCode = Shareholders.Code Where ShareCode = 'ANG' And Date = #27 Nov 2026# And Shareholders.CountryCode = 'ZA' Order By NoOfShares Desc",
            ResultKind.Snapshot);
        Assert.Equal(5, bothFiltered.Count); // indices 0, 3, 6, 9, 12 -> 5 rows
        Assert.Equal(13_000, bothFiltered[0][2]);
        Assert.Equal(1_000, bothFiltered[^1][2]);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static WritableSqlFixture CreateEmptyAccdb()
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", "r-q105-ready-gate", "ddl-datetime-and-composite-pk-index-accdb-mdb");
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stream);
        string? currentLabel = null;
        foreach (System.Text.Json.JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel == "accdb-empty"
                && ev.TryGetProperty("op", out System.Text.Json.JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out System.Text.Json.JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= FormatDescriptor.Jet4Family.PageSize)
                {
                    return new WritableSqlFixture(bytes, minCacheFrames: 2048);
                }
            }
        }
        throw new InvalidOperationException("Could not locate accdb-empty snapshot in evidence.");
    }

    private static void SeedShareholders(WritableSqlFixture db, int count)
    {
        Assert.Null(db.Workspace.BeginTrans());
        for (int i = 0; i < count; i++)
        {
            string code = $"SH{i:D6}";
            string name = $"Holder {i:D6}";
            string cc = (i % 3) switch { 0 => "ZA", 1 => "UK", _ => "US" };
            ExecAction(db, $"INSERT INTO Shareholders VALUES ('{code}', '{name}', '{cc}')");
        }
        Assert.True(db.Workspace.CommitTrans().Succeeded);
    }

    private static void SeedHoldings(WritableSqlFixture db, int totalRows, int shareholderCount, int targetCount)
    {
        string pad = new('x', 100);
        string[] otherShares = ["BHP", "SBK", "FSR", "MTN", "SOL", "NPN", "SHP", "AGL", "BTI", "CFR"];
        Assert.Null(db.Workspace.BeginTrans());
        int insertedTarget = 0;
        int stride = Math.Max(1, totalRows / Math.Max(1, targetCount));
        for (int i = 0; i < totalRows; i++)
        {
            if (insertedTarget < targetCount && i % stride == 0)
            {
                string shCode = $"SH{insertedTarget:D6}";
                int shares = (insertedTarget + 1) * 1_000;
                ExecAction(db, $"INSERT INTO Holdings VALUES ('ANG', #27 Nov 2026#, '{shCode}', {shares}, 0.05, {shares * 100.0}, '{pad}')");
                insertedTarget++;
            }
            else
            {
                string sc = otherShares[i % otherShares.Length];
                int dayOffset = (i % 20) + 1;
                string shCode = $"SH{i % shareholderCount:D6}";
                ExecAction(db, $"INSERT INTO Holdings VALUES ('{sc}', #{dayOffset:D2} Oct 2026#, '{shCode}', {i + 1}, 0.01, {(i + 1) * 10.0}, '{pad}')");
            }
        }
        Assert.True(db.Workspace.CommitTrans().Succeeded);
    }

    private static int TablePageCount(WritableSqlFixture db, string tableName)
    {
        ISqlDatabase sqlDb = db;
        TableDefinition? table = sqlDb.Table(tableName);
        Assert.NotNull(table);
        RowReader? reader = sqlDb.OpenRows(table!, out string? rFail);
        Assert.Null(rFail);
        Assert.NotNull(reader);
        return reader!.Scan.Navigator.PageCount;
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            db.OnSchemaPublished(db.PageCount);
        }
    }

    private static byte[] SnapshotBytes(WritableSqlFixture db)
    {
        FlushClose(db);
        return db.Image.Snapshot();
    }

    private static void ExecDdl(WritableSqlFixture db, string sql)
    {
        ActionOutcome r = DdlExecutor.Execute(sql, db, options: DbFailOnError, source: ActionErrorSource.Database);
        Assert.True(r.Succeeded, $"DDL failed ({sql}): {r.Failure}");
    }

    private static void ExecAction(WritableSqlFixture db, string sql)
    {
        ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(r.Succeeded, $"Action failed ({sql}): {r.Failure}");
    }

    private static List<object?[]> ReadRows(WritableSqlFixture db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        return DrainCursor(cur!);
    }

    private static List<object?[]> DrainCursor(SelectCursor cur)
    {
        var rows = new List<object?[]>();
        for (cur.MoveFirst(); !cur.Eof; cur.MoveNext())
        {
            Assert.Null(cur.FetchFailure);
            object?[] row = new object?[cur.Columns.Count];
            for (int c = 0; c < cur.Columns.Count; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), $"col {c}: {rf}");
                row[c] = v.Vt switch
                {
                    (ushort)VarType.Empty or (ushort)VarType.Null => null,
                    (ushort)VarType.I2 => (short)v.Int64,
                    (ushort)VarType.I4 => (int)v.Int64,
                    (ushort)VarType.I8 => v.Int64,
                    (ushort)VarType.R8 or (ushort)VarType.Date => v.Double,
                    (ushort)VarType.Bstr => v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString(),
                    _ => v.Int64,
                };
            }
            rows.Add(row);
        }
        Assert.Null(cur.FetchFailure);
        return rows;
    }
}
