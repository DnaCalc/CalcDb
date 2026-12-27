using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 205 Track 1 (R-SQL-1 / R-EXPR-1 / R-SORT-3 / R-TXN-1 / R-FMT-2):
/// <list type="bullet">
/// <item><b>Deliverable 1</b> (<c>evidence/r-ado-1b/fields-meta-expressions</c>,
/// <c>r-ado-1b.fields-meta-expressions.79b112b382.a1.json</c> seq 586 <c>programPath "55[0].1[3].0"</c> x1s
/// &amp; seq 716 <c>programPath "72[0].1[3].0"</c> x1c; <c>evidence/r-sql-13b/agg-min-max-text</c>, <c>3c20621bb8.a1</c>;
/// <c>evidence/r-def-expr-sql/str-group-distinct-order-union</c>, <c>1b97fd21ef.a1</c>):
/// ungrouped <c>Min(Text)</c> over a bare non-calculated Text column returns <c>VT_NULL</c> when its winning minimum
/// non-Null value is zero-length <c>""</c>, while keeping non-empty minima (<c>"alpha"</c>), <c>"" -&gt; " "</c>
/// (<c>r-sql-13b</c>), <c>"\u0000"</c> (<c>r-def-expr-sql</c>), and direct column reads of <c>""</c> intact, and
/// refusing unrecorded neighbours (<c>GROUP BY</c>, Text expressions, derived tables) as <c>NotModelled.MinEmptyText</c>.</item>
/// <item><b>Deliverable 2</b> (<c>evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb</c>,
/// <c>r-q113-unique-3022-holes-rover-v3.a1.json</c>;
/// <c>evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb</c>, <c>r-q112-len-series-sharp-s-v2.a1.json</c>;
/// <c>evidence/r-q-fmt-sort/len-series-sharp-s-accdb</c>):
/// (A) Shared ACCDB <c>AddNew</c>/<c>Update</c> <c>ObservedSharedAccdbInsertNewBurstMin</c> (750 ms) starts a new
/// commit-counter burst (<c>0x0109 -&gt; 0x010A -&gt; 0x010B -&gt; 0x010C -&gt; 0x010D</c>), while <c>&lt; 750 ms</c>,
/// exclusive sessions, MDB, and <c>Edit</c> remain refused as <c>CommitBurstGap</c>;
/// (B) Depth-0 non-AutoNumber ACCDB Recordset <c>AddNew</c> <c>3022</c> unique-key refusal coalesces into the active
/// <c>LazyBurst</c> and, when the refusing unique root leaf cannot fit the entry, frees the next 2 session-reserved
/// split pages directly back to Page 1 (<c>{62, 63}</c> on <c>LB</c> row 83, <c>{65, 66}</c> on <c>LC</c> row 44),
/// zero-filling skipped gap pages on subsequent inserts and refilling ascending from Page 1 on chunk exhaustion
/// (<c>LD</c> row 51 takes <c>{62, 63}</c> for <c>IX_KD</c> and <c>{65, 66}</c> for <c>LD</c> data pages 2..3 -&gt;
/// <c>LD OwnedMap = {65, 66, 71}</c> -&gt; <c>[52..72, 73..83, 11..51]</c>), matching all 7 snapshots of <c>r-q113</c>
/// and both <c>full-after-close</c> and <c>lcld-after-close</c> of <c>r-q112</c> with 0 structural findings.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave205R113Unique3022HolesAndMinSTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string Ado1bMainSha = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a"; // r-sql-13b-main.accdb
    private const string DefExprSqlMainSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70"; // r-def-expr-sql-main.accdb

    private static readonly int[] SharpSLens = [100, 127, 128, 200, 250, 253, 254, 255];

    private static Dictionary<string, byte[]> ReadLabelledNativeReads(string card, string question)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String)
            {
                lastLabel = labelEl.GetString();
            }
            if (ev.TryGetProperty("op", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String && opEl.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl) && bytesEl.ValueKind == JsonValueKind.String
                && lastLabel is not null)
            {
                result[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return result;
    }

    private static Dictionary<string, byte[]> ReadHandleNativeReads(string card, string question)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String && opEl.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handleEl) && handleEl.ValueKind == JsonValueKind.String
                && ev.TryGetProperty("bytes", out JsonElement bytesEl) && bytesEl.ValueKind == JsonValueKind.String)
            {
                result[handleEl.GetString()!] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return result;
    }

    private static string SharpS(int count) => new('\u00DF', count);

    private static NativeVariant IntVar(int v) => new() { Vt = (ushort)VarType.I4, Int64 = v };

    private static EditOutcome AssignText(EditFrame frame, ColumnDescriptor col, string s)
    {
        nint bstr = Bstrs.FromUnits(s.Length, s, static (dest, src) => src.AsSpan().CopyTo(dest));
        try
        {
            var v = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            return frame.Assign(col, in v);
        }
        finally
        {
            Bstrs.Free(bstr);
        }
    }

    private static void ExecuteDdl(WritableSqlFixture db, string sql)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(outcome.Succeeded, $"{sql}: {outcome.Failure}");
    }

    private static (TableDefinition Table, TableEditContext Context, TableCursor Cursor, EditFrame Frame) OpenTableFrame(
        WritableSqlFixture db,
        string name,
        bool deferInsertCounts = false)
    {
        TableDefinition table = db.Table(name) ?? throw new InvalidOperationException($"Table {name} not found");
        TableEditContext ctx = db.EditContext(name, out string? fail) ?? throw new InvalidOperationException($"EditContext {name}: {fail}");
        TableCursor cursor = db.OpenCursor(table, out fail) ?? throw new InvalidOperationException($"OpenCursor {name}: {fail}");
        var frame = new EditFrame(ctx, cursor, db.Workspace, updatable: true)
        {
            DeferInsertTableDefCounts = deferInsertCounts,
        };
        return (table, ctx, cursor, frame);
    }

    private static UpdateOutcome AddRow3(EditFrame frame, TableDefinition table, int id, string k, int n)
    {
        Assert.True(frame.AddNew().Succeeded);
        NativeVariant idv = IntVar(id);
        NativeVariant nv = IntVar(n);
        Assert.True(frame.Assign(table.Columns[0], in idv).Succeeded);
        Assert.True(AssignText(frame, table.Columns[1], k).Succeeded);
        Assert.True(frame.Assign(table.Columns[2], in nv).Succeeded);
        return frame.Update();
    }

    private static UpdateOutcome AddRow2(EditFrame frame, TableDefinition table, int id, string k)
    {
        Assert.True(frame.AddNew().Succeeded);
        NativeVariant idv = IntVar(id);
        Assert.True(frame.Assign(table.Columns[0], in idv).Succeeded);
        Assert.True(AssignText(frame, table.Columns[1], k).Succeeded);
        return frame.Update();
    }

    private static void PopulateLA(WritableSqlFixture db, bool deferInsertCounts = false)
    {
        (TableDefinition table, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "LA", deferInsertCounts);
        using (cursor)
        using (frame)
        {
            for (int i = 0; i < SharpSLens.Length; i++)
            {
                int b = (i + 1) * 10;
                string k = SharpS(SharpSLens[i]);
                UpdateOutcome u1 = AddRow3(frame, table, b + 1, k, 2);
                Assert.True(u1.Succeeded, $"LA {b + 1}: {u1.Error?.Describe() ?? u1.Detail}");
                UpdateOutcome u2 = AddRow3(frame, table, b + 2, k, 1);
                Assert.True(u2.Succeeded, $"LA {b + 2}: {u2.Error?.Describe() ?? u2.Detail}");
            }
        }
    }

    private static void PopulateLB(WritableSqlFixture db, bool deferInsertCounts = false)
    {
        (TableDefinition table, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "LB", deferInsertCounts);
        using (cursor)
        using (frame)
        {
            for (int i = 0; i < SharpSLens.Length; i++)
            {
                int b = (i + 1) * 10;
                string k = SharpS(SharpSLens[i]);
                UpdateOutcome u1 = AddRow3(frame, table, b + 1, k, 2);
                Assert.True(u1.Succeeded, $"LB {b + 1}: {u1.Error?.Describe() ?? u1.Detail}");
                UpdateOutcome u2 = AddRow3(frame, table, b + 2, k, 1);
                Assert.True(u2.Succeeded, $"LB {b + 2}: {u2.Error?.Describe() ?? u2.Detail}");
                UpdateOutcome dup = AddRow3(frame, table, b + 3, k, 1);
                Assert.False(dup.Succeeded, $"LB {b + 3} expected 3022");
                Assert.True(dup.Error?.Number == MutationError.Duplicate, $"LB {b + 3}: expected 3022, got Error={dup.Error?.Describe()}, Open={dup.Open}, Detail={dup.Detail}");
            }
        }
    }

    private static void PopulateLC(WritableSqlFixture db, bool deferInsertCounts = false)
    {
        (TableDefinition table, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "LC", deferInsertCounts);
        using (cursor)
        using (frame)
        {
            for (int i = 0; i < SharpSLens.Length; i++)
            {
                int b = (i + 1) * 10;
                int len = SharpSLens[i];
                string body = SharpS(len - 1);
                UpdateOutcome u1 = AddRow2(frame, table, b + 1, body + "x");
                Assert.True(u1.Succeeded, $"LC {b + 1}: {u1.Error?.Describe() ?? u1.Detail}");
                UpdateOutcome u2 = AddRow2(frame, table, b + 2, body + "y");
                Assert.True(u2.Succeeded, $"LC {b + 2}: {u2.Error?.Describe() ?? u2.Detail}");
                UpdateOutcome u3 = AddRow2(frame, table, b + 3, "y" + body);
                Assert.True(u3.Succeeded, $"LC {b + 3}: {u3.Error?.Describe() ?? u3.Detail}");
                UpdateOutcome dup = AddRow2(frame, table, b + 4, body + "x");
                Assert.False(dup.Succeeded, $"LC {b + 4} expected 3022");
                Assert.True(dup.Error?.Number == MutationError.Duplicate, $"LC {b + 4}: expected 3022, got Error={dup.Error?.Describe()}, Open={dup.Open}, Detail={dup.Detail}");
            }
        }
    }

    private static void PopulateLD(WritableSqlFixture db, bool deferInsertCounts = false, Action? afterRow51 = null)
    {
        (TableDefinition table, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "LD", deferInsertCounts);
        using (cursor)
        using (frame)
        {
            for (int i = 0; i < SharpSLens.Length; i++)
            {
                int b = (i + 1) * 10;
                int len = SharpSLens[i];
                string body = SharpS(len - 1);
                UpdateOutcome u1 = AddRow2(frame, table, b + 1, body + "x");
                Assert.True(u1.Succeeded, $"LD {b + 1}: {u1.Error?.Describe() ?? u1.Detail}");
                if (b + 1 == 51 && afterRow51 is not null)
                {
                    afterRow51();
                }
                UpdateOutcome u2 = AddRow2(frame, table, b + 2, body + "y");
                Assert.True(u2.Succeeded, $"LD {b + 2}: {u2.Error?.Describe() ?? u2.Detail}");
                UpdateOutcome u3 = AddRow2(frame, table, b + 3, "y" + body);
                Assert.True(u3.Succeeded, $"LD {b + 3}: {u3.Error?.Describe() ?? u3.Detail}");
            }
        }
    }

    private static List<object?[]> RunSelect(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? prepFail);
        Assert.Null(prepFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        var rows = new List<object?[]>();
        while (!cur!.Eof)
        {
            var row = new object?[cur.Columns.Count];
            for (int c = 0; c < cur.Columns.Count; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                row[c] = (VarType)v.Vt switch
                {
                    VarType.Null => null,
                    VarType.I2 => (short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.R8 => v.Double,
                    VarType.Date => v.Double,
                    VarType.Currency => decimal.FromOACurrency(v.Int64),
                    VarType.Bstr => new string(Bstrs.Chars(v.Pointer)),
                    _ => v.Vt,
                };
            }
            rows.Add(row);
            cur.MoveNext();
        }
        return rows;
    }

    // -------------------------------------------------------------------------
    // Deliverable 1: r-ado-1b/fields-meta-expressions Min(S) -> VT_NULL
    // -------------------------------------------------------------------------

    [Fact]
    public void Deliverable1_MinText_returns_Null_when_minimum_is_empty_string_preserving_nonempty_space_and_nul_controls()
    {
        // evidence/r-ado-1b/fields-meta-expressions (79b112b382.a1 seq 586 programPath "55[0].1[3].0" x1s,
        // seq 716 programPath "72[0].1[3].0" x1c):
        // T.S holds {'alpha', 'Beta', 'gamma', 'alpha', Null, "it's", ''}; ungrouped Min(S) AS a4 returns VT_NULL.
        var ado1b = new SqlFixture(Ado1bMainSha);
        List<object?[]> agg = RunSelect(
            ado1b,
            "SELECT Count(*) AS a1, Sum(L) AS a2, Avg(D) AS a3, Min(S) AS a4, Max(Dt) AS a5, Sum(C) AS a6, Sum(Sh) AS a7, First(M) AS a8, Count(L) AS a9 FROM T");
        Assert.Single(agg);
        Assert.Equal(7, agg[0][0]);
        Assert.Equal(135.0, agg[0][1]);
        Assert.Equal(0.875, agg[0][2]);
        Assert.Null(agg[0][3]); // a4 = Min(S) -> VT_NULL
        Assert.Equal(45355.5, agg[0][4]);
        Assert.Equal(1236.8178m, agg[0][5]);
        Assert.Equal(7.0, agg[0][6]);
        Assert.Equal("memo one", agg[0][7]);
        Assert.Equal(6, agg[0][8]);

        // Control 1: direct SELECT of row g7 still reads VT_BSTR "" (not Null).
        List<object?[]> g7 = RunSelect(ado1b, "SELECT ID, S FROM T WHERE Code = 'g7'");
        Assert.Single(g7);
        Assert.Equal(7, g7[0][0]);
        Assert.Equal(string.Empty, g7[0][1]);

        // Control 2: excluding "" restores non-empty Min(S) = "alpha" and Max(S) = "it's".
        List<object?[]> nonEmpty = RunSelect(ado1b, "SELECT Min(S) AS lo, Max(S) AS hi FROM T WHERE S <> ''");
        Assert.Single(nonEmpty);
        Assert.Equal("alpha", nonEmpty[0][0]);
        Assert.Equal("it's", nonEmpty[0][1]);

        // Control 3: r-sql-13b/agg-min-max-text (TB has "" followed by " ") still returns " ".
        var sql13b = new SqlFixture(Sql13bMainSha);
        List<object?[]> tbMin = RunSelect(sql13b, "SELECT Min(t) AS mn, Max(t) AS mx FROM TB");
        Assert.Single(tbMin);
        Assert.Equal(" ", tbMin[0][0]);
        Assert.Equal("b", tbMin[0][1]);

        // Control 4: r-def-expr-sql/str-group-distinct-order-union (Tx has "\u0000" and "") still returns "\u0000".
        var defSql = new SqlFixture(DefExprSqlMainSha);
        List<object?[]> txMin = RunSelect(defSql, "SELECT Min(T) AS a, Max(T) AS b FROM Tx");
        Assert.Single(txMin);
        Assert.Equal("\0", txMin[0][0]);
        Assert.Equal("\u30A2", txMin[0][1]);

        // Negative boundaries (Gate 4 Finding 1): unrecorded Min(Text) == "" neighbours refuse as NotModelled.MinEmptyText.
        foreach (string unrecordedSql in new[]
        {
            "SELECT Code, Min(S) AS m FROM T WHERE Code = 'g7' GROUP BY Code",
            "SELECT Min(UCase(S)) AS m FROM T",
            "SELECT Min(S) AS m FROM (SELECT S FROM T) AS D",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(unrecordedSql, ado1b, out SqlFailure? prepFail);
            Assert.Null(prepFail);
            using SelectCursor? cur = SelectCursor.Open(plan!, ado1b, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.NotNull(openFail);
            Assert.Equal("NotModelled.MinEmptyText", openFail!.NotModelled);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: r-q113 shared 7-snapshot byte-exact replay
    // -------------------------------------------------------------------------

    [Fact]
    public void Deliverable2_r_q113_shared_accdb_750ms_burst_and_3022_split_holes_match_all_7_ace_snapshots_verbatim()
    {
        Dictionary<string, byte[]> snaps = ReadLabelledNativeReads(
            "r-q113-ready-gate",
            "unique-3022-split-rollback-holes-and-rover-accdb");
        Assert.Equal(7, snaps.Count);

        DateTime ts = new(2026, 12, 27, 1, 44, 0, DateTimeKind.Utc);
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));

        TimeSpan now = TimeSpan.Zero;
        using var db = new WritableSqlFixture(fresh, exclusive: false);
        db.Workspace.Clock = () => now;

        ExecuteDdl(db, "CREATE TABLE LA (ID LONG CONSTRAINT PK_LA PRIMARY KEY, K TEXT(255), N LONG)");
        ExecuteDdl(db, "CREATE INDEX IX_KN ON LA (K, N)");
        ExecuteDdl(db, "CREATE TABLE LB (ID LONG CONSTRAINT PK_LB PRIMARY KEY, K TEXT(255), N LONG)");
        ExecuteDdl(db, "CREATE UNIQUE INDEX UX_KN ON LB (K, N)");
        ExecuteDdl(db, "CREATE TABLE LC (ID LONG CONSTRAINT PK_LC PRIMARY KEY, K TEXT(255))");
        ExecuteDdl(db, "CREATE UNIQUE INDEX UX_K ON LC (K)");
        ExecuteDdl(db, "CREATE TABLE LD (ID LONG CONSTRAINT PK_LD PRIMARY KEY, K TEXT(255))");
        ExecuteDdl(db, "CREATE INDEX IX_KD ON LD (K)");

        AssertSnapshotMatches("after-ddl-open", snaps["after-ddl-open"], db.Image.Snapshot(), expectedPages: 58, expectedP0Counter: 0x0108);

        PopulateLA(db, deferInsertCounts: true);
        now += TimeSpan.FromMilliseconds(750);
        AssertSnapshotMatches("after-la-open", snaps["after-la-open"], db.Image.Snapshot(), expectedPages: 60, expectedP0Counter: 0x0109);

        // seq 124 (LB row 11 after 750 ms pause) starts a new burst cleanly; LB row 83 3022 frees {62, 63} to Page 1 byte 7 (0xC0).
        PopulateLB(db, deferInsertCounts: true);
        now += TimeSpan.FromMilliseconds(750);
        byte[] afterLb = db.Image.Snapshot();
        Assert.Equal(0xC0, afterLb[D.PageSize + 0x0FC7]);
        Assert.Equal(0x00, afterLb[D.PageSize + 0x0FC8]);
        AssertSnapshotMatches("after-lb-open", snaps["after-lb-open"], afterLb, expectedPages: 62, expectedP0Counter: 0x010A);

        // LC skips zero-filled {62, 63} -> data 64; LC row 44 3022 frees {65, 66} to Page 1 byte 8 (0x06); LC takes 67..70.
        PopulateLC(db, deferInsertCounts: true);
        now += TimeSpan.FromMilliseconds(750);
        byte[] afterLc = db.Image.Snapshot();
        Assert.Equal(0xC0, afterLc[D.PageSize + 0x0FC7]);
        Assert.Equal(0x06, afterLc[D.PageSize + 0x0FC8]);
        AssertSnapshotMatches("after-lc-open", snaps["after-lc-open"], afterLc, expectedPages: 71, expectedP0Counter: 0x010B);

        // LD row 11 takes 71 (exhausting chunk 40..71); LD row 51 refills [56..87] -> IX_KD at {62, 63}; LD rows 52..83 take {65, 66}.
        PopulateLD(db, deferInsertCounts: true, afterRow51: () =>
        {
            now += TimeSpan.FromMilliseconds(750);
            byte[] afterLdP1 = db.Image.Snapshot();
            Assert.Equal(0x00, afterLdP1[D.PageSize + 0x0FC7]);
            Assert.Equal(0x00, afterLdP1[D.PageSize + 0x0FC8]);
            Assert.Equal(0x00, afterLdP1[D.PageSize + 0x0FC9]);
            Assert.Equal(0x00, afterLdP1[D.PageSize + 0x0FCA]);
            Assert.Equal(0xFF, afterLdP1[D.PageSize + 0x0FCB]);
            AssertSnapshotMatches(
                "after-ld-p1-open",
                snaps["after-ld-p1-open"],
                afterLdP1,
                expectedPages: 72,
                expectedP0Counter: 0x010C,
                expectedSymmetricUnreachablePages: [65u, 66u]);
        });
        now += TimeSpan.FromMilliseconds(750);
        AssertSnapshotMatches("after-ld-all-open", snaps["after-ld-all-open"], db.Image.Snapshot(), expectedPages: 72, expectedP0Counter: 0x010D);

        // Once LD consumes all 4 3022-freed hole pages ({62, 63, 65, 66}), the pending 3022 split-hole tracker clears cleanly.
        Assert.False(db.Workspace.Has3022SplitRollbackGap(db.Cache));

        // Verify LD OwnedMap = {65, 66, 71} and exact scan + self-join order matching seq 509 and 513.
        TableDefinition ld = db.Table("LD")!;
        IReadOnlyList<uint> ldOwned = UsageMaps.Pages(new PageSource(db.Cache), D, ld.OwnedMap, db.Image.PageCount, out _)!;
        Assert.Equal([65u, 66u, 71u], ldOwned);

        int[] expectedScan =
        [
            52, 53, 61, 62, 63, 71, 72, 73, 81, 82, 83,
            11, 12, 13, 21, 22, 23, 31, 32, 33, 41, 42, 43, 51,
        ];
        List<object?[]> scanRows = RunSelect(db, "SELECT ID FROM LD");
        Assert.Equal(expectedScan, scanRows.Select(r => (int)r[0]!).ToArray());

        (int A, int B)[] expectedLt =
        [
            (52, 53), (61, 62), (62, 63), (71, 72), (72, 73), (81, 82), (82, 83),
            (11, 12), (12, 13), (21, 22), (22, 23), (31, 32), (32, 33), (41, 42), (42, 43),
            (51, 52),
        ];
        List<object?[]> ltRows = RunSelect(db, "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K < B.K WHERE A.ID + 1 = B.ID");
        Assert.Equal(expectedLt, ltRows.Select(r => ((int)r[0]!, (int)r[1]!)).ToArray());

        // Close releases unused {72..87} -> Page 1 bytes 9..10 become 0xFF 0xFF.
        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        byte[] afterClose = db.Image.Snapshot();
        Assert.Equal(0xFF, afterClose[D.PageSize + 0x0FC9]);
        Assert.Equal(0xFF, afterClose[D.PageSize + 0x0FCA]);
        AssertSnapshotMatches("after-close", snaps["after-close"], afterClose, expectedPages: 72, expectedP0Counter: 0x010E);
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: r-q112 exclusive Part 1 (full-after-close) & Part 2 (lcld-after-close)
    // -------------------------------------------------------------------------

    [Fact]
    public void Deliverable2_r_q112_exclusive_accdb_part1_and_part2_match_ace_snapshots_verbatim()
    {
        Dictionary<string, byte[]> snaps = ReadHandleNativeReads(
            "r-q112-ready-gate",
            "len-series-sharp-s-owned-map-and-order-accdb");
        DateTime ts = new(2026, 12, 27, 1, 0, 0, DateTimeKind.Utc);

        // Part 1: LA + LB + LC + LD in an exclusive session -> LD OwnedMap = {65, 66, 71}, 0x0E00 = 0x010B.
        byte[] freshFull = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        using (var dbFull = new WritableSqlFixture(freshFull, exclusive: true))
        {
            ExecuteDdl(dbFull, "CREATE TABLE LA (ID LONG CONSTRAINT PK_LA PRIMARY KEY, K TEXT(255), N LONG)");
            ExecuteDdl(dbFull, "CREATE INDEX IX_KN ON LA (K, N)");
            ExecuteDdl(dbFull, "CREATE TABLE LB (ID LONG CONSTRAINT PK_LB PRIMARY KEY, K TEXT(255), N LONG)");
            ExecuteDdl(dbFull, "CREATE UNIQUE INDEX UX_KN ON LB (K, N)");
            ExecuteDdl(dbFull, "CREATE TABLE LC (ID LONG CONSTRAINT PK_LC PRIMARY KEY, K TEXT(255))");
            ExecuteDdl(dbFull, "CREATE UNIQUE INDEX UX_K ON LC (K)");
            ExecuteDdl(dbFull, "CREATE TABLE LD (ID LONG CONSTRAINT PK_LD PRIMARY KEY, K TEXT(255))");
            ExecuteDdl(dbFull, "CREATE INDEX IX_KD ON LD (K)");

            PopulateLA(dbFull);
            PopulateLB(dbFull);
            PopulateLC(dbFull);
            PopulateLD(dbFull);

            (MutationOpen closeOpen, string? closeDetail) = dbFull.Workspace.PublishCloseCommit(dbFull.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            byte[] actualFull = dbFull.Image.Snapshot();
            Assert.Equal(0x010Bu, D.Header.ExclusiveCommitCounter.Read(actualFull));
            TableDefinition ldFull = dbFull.Table("LD")!;
            Assert.Equal([65u, 66u, 71u], UsageMaps.Pages(new PageSource(dbFull.Cache), D, ldFull.OwnedMap, dbFull.Image.PageCount, out _)!);

            NativeImageVerdict verdict = NativeImageComparison.Compare(snaps["hf1"], actualFull, D);
            Assert.True(verdict.Findings.Count == 0, $"r-q112 Part 1 (hf1) findings: {string.Join("; ", verdict.Findings)}");
        }

        // Part 2: LC + LD only in an exclusive session -> {51, 52} stays free in Page 1 (0x0FC6=0x18), LD OwnedMap = {57, 60, 61}, 0x0E00 = 0x0107.
        byte[] freshLcld = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        using (var dbLcld = new WritableSqlFixture(freshLcld, exclusive: true))
        {
            ExecuteDdl(dbLcld, "CREATE TABLE LC (ID LONG CONSTRAINT PK_LC PRIMARY KEY, K TEXT(255))");
            ExecuteDdl(dbLcld, "CREATE UNIQUE INDEX UX_K ON LC (K)");
            ExecuteDdl(dbLcld, "CREATE TABLE LD (ID LONG CONSTRAINT PK_LD PRIMARY KEY, K TEXT(255))");
            ExecuteDdl(dbLcld, "CREATE INDEX IX_KD ON LD (K)");

            PopulateLC(dbLcld);
            PopulateLD(dbLcld);

            (MutationOpen closeOpen, string? closeDetail) = dbLcld.Workspace.PublishCloseCommit(dbLcld.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            byte[] actualLcld = dbLcld.Image.Snapshot();
            Assert.Equal(0x0107u, D.Header.ExclusiveCommitCounter.Read(actualLcld));
            Assert.Equal(0x18, actualLcld[D.PageSize + 0x0FC6]);
            Assert.Equal(0xC0, actualLcld[D.PageSize + 0x0FC7]);
            Assert.Equal(0xFF, actualLcld[D.PageSize + 0x0FC8]);
            TableDefinition ldLcld = dbLcld.Table("LD")!;
            Assert.Equal([57u, 60u, 61u], UsageMaps.Pages(new PageSource(dbLcld.Cache), D, ldLcld.OwnedMap, dbLcld.Image.PageCount, out _)!);

            NativeImageVerdict verdict = NativeImageComparison.Compare(snaps["hl1"], actualLcld, D);
            Assert.True(verdict.Findings.Count == 0, $"r-q112 Part 2 (hl1) findings: {string.Join("; ", verdict.Findings)}");
        }
    }

    // -------------------------------------------------------------------------
    // Negative-boundary guards: burst gap boundaries & unrecorded 3022 split shapes
    // -------------------------------------------------------------------------

    [Fact]
    public void Deliverable2_negative_boundaries_preserve_CommitBurstGap_and_refuse_unrecorded_3022_split_shapes()
    {
        DateTime ts = new(2026, 12, 27, 2, 0, 0, DateTimeKind.Utc);

        // 1a. Shared ACCDB AddNew pause at 600 ms (< 750 ms) still refuses CommitBurstGap.
        byte[] freshShared600 = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        TimeSpan now600 = TimeSpan.Zero;
        using (var db = new WritableSqlFixture(freshShared600, exclusive: false))
        {
            db.Workspace.Clock = () => now600;
            ExecuteDdl(db, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(50))");
            (TableDefinition t, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "T");
            using (cursor)
            using (frame)
            {
                Assert.True(AddRow2(frame, t, 1, "a").Succeeded);

                now600 += TimeSpan.FromMilliseconds(600);
                UpdateOutcome gap600 = AddRow2(frame, t, 2, "b");
                Assert.False(gap600.Succeeded);
                Assert.Equal(MutationOpen.CommitBurstGap, gap600.Open);
            }
        }

        // 1b. Shared ACCDB AddNew pause at 750 ms succeeds cleanly; Edit (not Insert) at 750 ms still refuses CommitBurstGap.
        byte[] freshShared750 = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        TimeSpan now750 = TimeSpan.Zero;
        using (var db = new WritableSqlFixture(freshShared750, exclusive: false))
        {
            db.Workspace.Clock = () => now750;
            ExecuteDdl(db, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(50))");
            (TableDefinition t, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "T");
            using (cursor)
            using (frame)
            {
                Assert.True(AddRow2(frame, t, 1, "a").Succeeded);

                now750 += TimeSpan.FromMilliseconds(750);
                Assert.True(AddRow2(frame, t, 2, "b").Succeeded);
            }

            // Edit (not Insert) at 750 ms still refuses CommitBurstGap.
            (TableDefinition tEdit, _, TableCursor editCursor, EditFrame editFrame) = OpenTableFrame(db, "T");
            using (editCursor)
            using (editFrame)
            {
                now750 += TimeSpan.FromMilliseconds(750);
                Assert.Equal(MoveOutcome.Moved, editCursor.MoveFirst());
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(AssignText(editFrame, tEdit.Columns[1], "a2").Succeeded);
                UpdateOutcome editGap750 = editFrame.Update();
                Assert.False(editGap750.Succeeded);
                Assert.Equal(MutationOpen.CommitBurstGap, editGap750.Open);
            }
        }

        // 1c. Shared ACCDB Edit -> 750 ms -> AddNew still refuses CommitBurstGap (750 ms is recorded only for Insert -> Insert).
        byte[] freshEditThenInsert = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        TimeSpan nowEditIns = TimeSpan.Zero;
        using (var db = new WritableSqlFixture(freshEditThenInsert, exclusive: false))
        {
            db.Workspace.Clock = () => nowEditIns;
            ExecuteDdl(db, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(50))");
            ExecuteDdl(db, "INSERT INTO T VALUES (1, 'a')");
            (TableDefinition t, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "T");
            using (cursor)
            using (frame)
            {
                Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
                Assert.True(frame.Edit().Succeeded);
                Assert.True(AssignText(frame, t.Columns[1], "a2").Succeeded);
                Assert.True(frame.Update().Succeeded);

                nowEditIns += TimeSpan.FromMilliseconds(750);
                UpdateOutcome insAfterEdit = AddRow2(frame, t, 2, "b");
                Assert.False(insAfterEdit.Succeeded);
                Assert.Equal(MutationOpen.CommitBurstGap, insAfterEdit.Open);
            }
        }

        // 2a. Exclusive ACCDB AddNew pause at 750 ms still refuses CommitBurstGap.
        byte[] freshExcl = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        TimeSpan nowExcl = TimeSpan.Zero;
        using (var db = new WritableSqlFixture(freshExcl, exclusive: true))
        {
            db.Workspace.Clock = () => nowExcl;
            ExecuteDdl(db, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(50))");
            (TableDefinition t, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "T");
            using (cursor)
            using (frame)
            {
                Assert.True(AddRow2(frame, t, 1, "a").Succeeded);
                nowExcl += TimeSpan.FromMilliseconds(750);
                UpdateOutcome exclGap750 = AddRow2(frame, t, 2, "b");
                Assert.False(exclGap750.Succeeded);
                Assert.Equal(MutationOpen.CommitBurstGap, exclGap750.Open);
            }
        }

        // 2b. Shared Jet 4 MDB AddNew pause at 750 ms still refuses CommitBurstGap.
        byte[] freshMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(ts));
        TimeSpan nowMdb = TimeSpan.Zero;
        using (var db = new WritableSqlFixture(freshMdb, exclusive: false))
        {
            db.Workspace.Clock = () => nowMdb;
            ExecuteDdl(db, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(50))");
            (TableDefinition t, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(db, "T");
            using (cursor)
            using (frame)
            {
                Assert.True(AddRow2(frame, t, 1, "a").Succeeded);
                nowMdb += TimeSpan.FromMilliseconds(750);
                UpdateOutcome mdbGap750 = AddRow2(frame, t, 2, "b");
                Assert.False(mdbGap750.Succeeded);
                Assert.Equal(MutationOpen.CommitBurstGap, mdbGap750.Open);
            }
        }

        // 3. Refused 3022 unique insert requiring a root-leaf split WITHOUT an active session extent reservation
        //    (reopened DB, 0 session reserved pages) or with interior / non-contiguous session reserved pages
        //    refuses honestly as MutationOpen.Publication / NotWritten.
        byte[] freshReopen = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        byte[] seeded;
        using (var dbSetup = new WritableSqlFixture(freshReopen, exclusive: false))
        {
            ExecuteDdl(dbSetup, "CREATE TABLE LB (ID LONG CONSTRAINT PK_LB PRIMARY KEY, K TEXT(255), N LONG)");
            ExecuteDdl(dbSetup, "CREATE UNIQUE INDEX UX_KN ON LB (K, N)");
            (TableDefinition lb, _, TableCursor cursor, EditFrame frame) = OpenTableFrame(dbSetup, "LB");
            using (cursor)
            using (frame)
            {
                for (int i = 0; i < SharpSLens.Length; i++)
                {
                    int b = (i + 1) * 10;
                    string k = SharpS(SharpSLens[i]);
                    Assert.True(AddRow3(frame, lb, b + 1, k, 2).Succeeded);
                    Assert.True(AddRow3(frame, lb, b + 2, k, 1).Succeeded);
                }
            }
            Assert.Equal(MutationOpen.None, dbSetup.Workspace.PublishCloseCommit(dbSetup.Cache).Open);
            seeded = dbSetup.Image.Snapshot();
        }
        using (var dbReopened = new WritableSqlFixture(seeded, exclusive: false))
        {
            (TableDefinition lb, TableEditContext ctx, TableCursor cursor, EditFrame frame) = OpenTableFrame(dbReopened, "LB");
            using (cursor)
            using (frame)
            {
                UpdateOutcome noReserve = AddRow3(frame, lb, 83, SharpS(255), 1);
                Assert.False(noReserve.Succeeded);
                Assert.Equal(MutationOpen.Publication, noReserve.Open);
                Assert.Contains("outside recorded secondary-index root-leaf contiguous tail reservation", noReserve.Detail, StringComparison.Ordinal);
                Assert.True(frame.CancelUpdate().Succeeded);
            }

            // Direct SameWidthWriter negative guards: interior hole0 (< extent) and non-contiguous pair refuse honestly.
            SameWidthWriter writer = (SameWidthWriter)ctx.Writer!;
            NativeValue[] dupVals =
            [
                new NativeValue(NativeKind.Long) { Integer = 83 },
                new NativeValue(NativeKind.Text) { Text = SharpS(255) },
                new NativeValue(NativeKind.Long) { Integer = 1 },
            ];
            uint ext = (uint)dbReopened.Image.PageCount;

            CompiledChange interiorRefused = writer.CompileRefusedUniqueInsert(
                ctx.Semantics!, dupVals, refusingPhysicalNumber: 1, autoNumberFloor: null, seen: null, reseedAutoNumber: false,
                sessionReservedPages: [ext - 2, ext - 1], checkSplitRollback: true);
            Assert.Null(interiorRefused.Change);
            Assert.Contains("outside recorded secondary-index root-leaf contiguous tail reservation", interiorRefused.NotWritten, StringComparison.Ordinal);

            CompiledChange nonContigRefused = writer.CompileRefusedUniqueInsert(
                ctx.Semantics!, dupVals, refusingPhysicalNumber: 1, autoNumberFloor: null, seen: null, reseedAutoNumber: false,
                sessionReservedPages: [ext, ext + 2], checkSplitRollback: true);
            Assert.Null(nonContigRefused.Change);
            Assert.Contains("outside recorded secondary-index root-leaf contiguous tail reservation", nonContigRefused.NotWritten, StringComparison.Ordinal);
        }
    }

    private static void AssertSnapshotMatches(
        string label,
        byte[] expected,
        byte[] actual,
        int expectedPages,
        uint expectedP0Counter,
        uint[]? expectedSymmetricUnreachablePages = null)
    {
        Assert.Equal(expectedPages * D.PageSize, actual.Length);
        Assert.Equal(expectedP0Counter, D.Header.CommitCounter.Read(actual));
        NativeImageVerdict verdict = NativeImageComparison.Compare(expected, actual, D);
        if (expectedSymmetricUnreachablePages is { Length: > 0 })
        {
            // Open-handle snapshot mid-session: pages {65, 66} are already claimed in Page 1 by LD's refill chunk
            // [56..87] and not yet placed in LD.OwnedMap, so both oracle and candidate symmetrically report
            // AllocationUnreachableAllocatedPage for each page.
            string[] expectedPaths =
            [
                .. expectedSymmetricUnreachablePages.Select(p => $"oracle.page[{p}]"),
                .. expectedSymmetricUnreachablePages.Select(p => $"candidate.page[{p}]"),
            ];
            Assert.All(
                verdict.Findings,
                f => Assert.Equal("AllocationUnreachableAllocatedPage", f.Code));
            Assert.Equal(
                expectedPaths.OrderBy(static s => s, StringComparer.Ordinal).ToArray(),
                verdict.Findings.Select(static f => f.Path).OrderBy(static s => s, StringComparer.Ordinal).ToArray());
            return;
        }
        Assert.True(verdict.Findings.Count == 0, $"{label} findings: {string.Join("; ", verdict.Findings)}");
    }
}
