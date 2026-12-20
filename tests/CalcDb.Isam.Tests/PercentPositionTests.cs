using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using System.Globalization;
using System.Security.Cryptography;

namespace CalcDb.Isam.Tests;

/// <summary>
/// R-CURSOR-1 CUR-POP, PercentPosition (W-08/native-read, task thhj; T-ISAM-12): ACE's retained answers replayed on the
/// cursors over the same fixtures. Every expected value is ACE's, from the record named on the test.
/// </summary>
public sealed class PercentPositionTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string Pages = "640b1893caaa6a8450731932e84ffa0e2a8be91a00a0be188bae767d7a31db34"; // r-cursor-1-pages
    private const string Pct = "8274b648030eb4e8042fb868da35aaa109fcb19110b4c0d343a4f7cce408cc99"; // r-cursor-1-pct-pct
    private const string Bulk = "f5167e00f7a93b27d0877cb4e247f92911d186619aaa14a6a578eb37fac58702"; // r-cursor-1b-bulk
    private const string Q2Main = "1473d5a4c26300ae8206b5c014d9179b424cca71dfbb02144ed21ce064d473c2"; // r-q2-cursor-dao-main

    private static (PageCache Cache, ulong Pages, TableDefinition Table) Open(string sha, string table)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        byte[] file = CalcDb.Evidence.ArtifactStore.ForRepository(root).ReadAll(sha);
        var image = new ImagePageSource(file, D.PageSize);
        var cache = new PageCache(image, 1, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, image.PageCount, out _)!;
        CatalogEntry entry = catalog.LocalTables(D).Single(e => e.Name == table);
        TableDefinition def = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? Copy(pin) : null, D, 8, out _)!, (uint)entry.Id, D, out _)!;
        return (cache, image.PageCount, def);
    }

    private static TableCursor Table(string sha, string table)
    {
        (PageCache cache, ulong pages, TableDefinition def) = Open(sha, table);
        return TableCursor.Open(cache, D, def, pages, 1, out _)!;
    }

    private static PopulationCursor Dynaset(string sha, string table)
    {
        (PageCache cache, ulong pages, TableDefinition def) = Open(sha, table);
        return PopulationCursor.Open(cache, D, def, pages, forwardOnly: false, out _)!;
    }

    private static float Percent(TableCursor rs) => rs.PercentPosition(out _)!.Value;

    private static long Id(IRecordCursor rs) => rs.Read(rs.Table.Columns.Single(c => c.Name == "ID")).Value!.Integer;

    [Fact]
    public void Storage_order_reads_the_usage_map_pages_with_the_rank_among_live_rows()
    {
        // r-cursor-1b/percent-table-pages: M has 28 owned pages, the first with no live row.
        using TableCursor rs = Table(Pages, "M");
        (Func<MoveOutcome>? Move, float Percent, long Id)[] ace =
        [
            (null, 3.5714285f, 101),
            (() => rs.Move(7), 6.696429f, 108),
            (() => rs.MoveNext(), 7.142857f, 109),
            (() => rs.Move(90), 42.857143f, 199),
            (() => rs.MoveNext(), 46.42857f, 321),
            (() => rs.Move(3), 49.107143f, 324),
            (() => rs.MoveLast(), 99.55357f, 449),
        ];
        foreach ((Func<MoveOutcome>? move, float percent, long id) in ace)
        {
            move?.Invoke();
            Assert.Equal(percent, Percent(rs));
            Assert.Equal(id, Id(rs));
        }
        rs.MoveNext();
        Assert.Equal(100f, Percent(rs));
        rs.MoveFirst();
        rs.MovePrevious();
        Assert.Equal(0f, Percent(rs));
    }

    [Fact]
    public void Half_live_pages_count_only_their_live_rows()
    {
        // r-cursor-1-pct/getter-walk-h: 29 pages of 4 or 5 live rows; ID 3 is the second of five on the first page.
        using TableCursor rs = Table(Pct, "H");
        rs.MoveNext();
        Assert.Equal(3, Id(rs));
        Assert.Equal(0.6896552f, Percent(rs));
        rs.MoveNext();
        Assert.Equal(1.3793104f, Percent(rs));
    }

    [Fact]
    public void Under_an_index_assignment_takes_the_truncated_ordinal_and_the_getter_reads_one_behind()
    {
        // r-cursor-1-pct/index-u: 256 rows on PK_U.
        using TableCursor rs = Table(Pct, "U");
        Assert.Equal(IndexRefusal.None, rs.SetIndex("PK_U"));
        Assert.Equal(0f, Percent(rs));
        foreach ((float assigned, float percent, long id) in new[] { (2.5f, 1.953125f, 7L), (50f, 49.609375f, 129L), (100f, 99.21875f, 256L) })
        {
            Assert.Null(rs.SetPercentPosition(assigned));
            Assert.Equal(id, Id(rs));
            Assert.Equal(percent, Percent(rs));
        }
        // r-cursor-1-pct/index-g: past the deleted range 100-180, 57.5% of 175 is ordinal 100, ID 182.
        using TableCursor g = Table(Pct, "G");
        g.SetIndex("PK_G");
        Assert.Null(g.SetPercentPosition(57.5f));
        Assert.Equal(182, Id(g));
    }

    [Fact]
    public void One_page_table_assignment_and_bounds()
    {
        // r-cursor-1b/percent-assign and percent-assign-bounds: B has 20 rows on one page.
        using TableCursor rs = Table(Bulk, "B");
        foreach ((float assigned, float percent, long id) in new[] { (37.5f, 35f, 8L), (50f, 50f, 11L), (99.99f, 95f, 20L), (104.9f, 95f, 20L), (-4.9f, 0f, 1L), (-1f, 0f, 1L) })
        {
            Assert.Null(rs.SetPercentPosition(assigned));
            Assert.Equal(id, Id(rs));
            Assert.Equal(percent, Percent(rs));
        }
        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(105f));
        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(-5f));
        Assert.Equal(1, Id(rs));
    }

    [Fact]
    public void Dynaset_reads_and_assigns_over_the_populated_count()
    {
        // r-cursor-1b/percent-partial-population: Big has 2048 rows; the first MoveNext populates 501.
        using PopulationCursor rs = Dynaset(Q2Main, "Big");
        rs.MoveNext();
        Assert.Equal(501, rs.RecordCount);
        Assert.Equal(0.1996008f, rs.PercentPosition(out _));
        foreach ((float assigned, int ordinal, float percent) in new[] { (50f, 250, 49.9002f), (99f, 495, 98.8024f), (100f, 500, 99.8004f) })
        {
            Assert.Null(rs.SetPercentPosition(assigned));
            Assert.Equal(501, rs.RecordCount);
            Assert.Equal(ordinal, rs.Ordinal);
            Assert.Equal(percent, rs.PercentPosition(out _));
        }
        rs.MoveLast();
        Assert.Null(rs.SetPercentPosition(50f));
        Assert.Equal(1024, rs.Ordinal);
        Assert.Equal(50f, rs.PercentPosition(out _));
    }

    [Fact]
    public void Dynaset_bounds_follow_the_populated_count()
    {
        // r-cursor-1b/percent-assign-bounds: at count 1, 199 lands on the row and 200 refuses; at 20, 104.9 and -4.9 land, 105 and -5 refuse.
        using PopulationCursor rs = Dynaset(Bulk, "B");
        Assert.Null(rs.SetPercentPosition(199f));
        Assert.Equal(0, rs.Ordinal);
        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(200f));
        rs.MoveLast();
        Assert.Null(rs.SetPercentPosition(104.9f));
        Assert.Equal(19, rs.Ordinal);
        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(105f));
        Assert.Null(rs.SetPercentPosition(-4.9f));
        Assert.Equal(0, rs.Ordinal);
        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(-5f));
    }

    [Fact]
    public void Empty_tables()
    {
        // r-cursor-1b/position-assign-empty-single: table-type reads 100 and refuses 3001; a dynaset has no current record.
        using TableCursor table = Table(Bulk, "E");
        Assert.Equal(100f, Percent(table));
        Assert.Equal(CursorFailure.OutOfRange, table.SetPercentPosition(50f));
        using PopulationCursor dynaset = Dynaset(Bulk, "E");
        Assert.Null(dynaset.PercentPosition(out CursorFailure? failure));
        Assert.Equal(CursorFailure.NoCurrentRecord, failure);
        Assert.Equal(CursorFailure.NoCurrentRecord, dynaset.SetPercentPosition(50f));
    }

    [Fact]
    public void Multi_leaf_index_scales_get_and_set_by_leaf_page()
    {
        // R-CURSOR-1 CUR-POP (evidence/r-q55-cat-pct/pct-sparse-and-indexed, DL.IX_K, 3 leaf pages):
        // 100 * (k + max(r - 1, 0) / l) / N_leaves; assignment lands at leaf k = floor(t), ordinal trunc((t - k) * l).
        using TableCursor rs = Table(Pages, "DL");
        Assert.Equal(IndexRefusal.None, rs.SetIndex("IX_K"));
        Assert.Equal(1001, Id(rs));
        Assert.Equal(0f, Percent(rs));

        Assert.Equal(MoveOutcome.Moved, rs.Move(5));
        Assert.Equal(5, Id(rs));
        Assert.Equal(7.4074073f, Percent(rs));

        foreach ((float assigned, float expectedPct, long expectedId) in new[]
        {
            (0f, 0f, 1001L),
            (20f, 16.666666f, 10L),
            (50f, 49.790794f, 137L),
            (75f, 66.666664f, 1002L),
            (100f, 66.666664f, 1002L),
        })
        {
            Assert.Null(rs.SetPercentPosition(assigned));
            Assert.Equal(expectedId, Id(rs));
            Assert.Equal(expectedPct, Percent(rs));
        }

        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(-1f));
        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(101f));
    }

    [Fact]
    public void Indexed_table_cursor_percent_position_on_deleted_first_and_last_row_matches_ace()
    {
        // r-def-cursor-dao/mdb-pos-table (#117, #136): deleting the first row under PK_T reads PercentPosition 0;
        // deleting an intermediate row keeps NotObserved; deleting the last row fails 3021 (NoCurrentRecord).
        const string mdbDef = "af2f812ccca59485010332dfa1dea88a41aec02f070d61373c18905ec48d8c06";
        using var fixture = new ReplayFixture(mdbDef);
        (TableDefinition table, TableEditContext ctx) = fixture.Table("T")!.Value;
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        var source = new PageSource(fixture.Cache, ws);
        using var rs = TableCursor.Open(source, D, table, fixture.Image.PageCount, 1, out _)!;
        Assert.Equal(IndexRefusal.None, rs.SetIndex("PK_T"));
        using var frame = new EditFrame(ctx, rs, ws);

        // #117: MoveFirst (ID=1) -> Delete -> PercentPosition == 0.
        Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
        Assert.True(frame.Delete().Succeeded);
        Assert.False(rs.Bof);
        Assert.False(rs.Eof);
        Assert.Equal(0f, rs.PercentPosition(out CursorFailure? firstFail));
        Assert.Null(firstFail);

        // Intermediate deleted row (r-q63-ready-gate/percent-position-table-and-index-accdb-mdb #67-68, #253-254;
        // r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb 6f38ad30ea.a1 S6):
        // after MoveFirst->Delete->PercentPosition (which stepped anchor onto ID=2), Move(2) lands on ID=4; deleting
        // it leaves 6 live rows [2,3,5,6,7,8] with successor ID=5 at 0-based ordinal 2 -> S6 0xFFFFFF step = 2 -> 100 * 2 / 6 = 33.333332f.
        Assert.Equal(MoveOutcome.Moved, rs.Move(2));
        Assert.True(frame.Delete().Succeeded);
        Assert.Equal(33.333332f, rs.PercentPosition(out CursorFailure? midFail));
        Assert.Null(midFail);

        // #136: MoveLast -> Delete -> PercentPosition fails NoCurrentRecord (3021).
        Assert.Equal(MoveOutcome.Moved, rs.MoveLast());
        Assert.True(frame.Delete().Succeeded);
        Assert.False(rs.Bof);
        Assert.False(rs.Eof);
        Assert.Null(rs.PercentPosition(out CursorFailure? lastFail));
        Assert.Equal(CursorFailure.NoCurrentRecord, lastFail);
    }

    [Fact]
    public void Indexed_table_cursor_percent_position_at_bof_matches_normal_vs_deleted_retreat()
    {
        // r-def-cursor-dao/mdb-pos-table (#45-#49): MoveFirst -> MovePrevious -> BOF reads PercentPosition 0f.
        // r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb (#35-#40): MoveLast -> Delete -> PercentPosition (3021)
        // -> MovePrevious -> BOF keeps NoCurrentRecord (3021).
        const string mdbDef = "af2f812ccca59485010332dfa1dea88a41aec02f070d61373c18905ec48d8c06";
        using var fixture = new ReplayFixture(mdbDef);
        (TableDefinition table, TableEditContext ctx) = fixture.Table("T")!.Value;
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        var source = new PageSource(fixture.Cache, ws);
        using var rs = TableCursor.Open(source, D, table, fixture.Image.PageCount, 1, out _)!;
        Assert.Equal(IndexRefusal.None, rs.SetIndex("PK_T"));
        using var frame = new EditFrame(ctx, rs, ws);

        Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
        Assert.Equal(MoveOutcome.ReachedBoundary, rs.MovePrevious());
        Assert.True(rs.Bof);
        Assert.False(rs.Eof);
        Assert.Equal(0f, rs.PercentPosition(out CursorFailure? normalBofFail));
        Assert.Null(normalBofFail);

        // Retreat after deleting the last row stays 3021 at BOF; moving forward clears the retreat marker.
        Assert.Equal(MoveOutcome.Moved, rs.MoveLast());
        Assert.True(frame.Delete().Succeeded);
        Assert.Null(rs.PercentPosition(out CursorFailure? delLastFail));
        Assert.Equal(CursorFailure.NoCurrentRecord, delLastFail);
        Assert.Equal(MoveOutcome.ReachedBoundary, rs.MovePrevious());
        Assert.True(rs.Bof);
        Assert.Null(rs.PercentPosition(out CursorFailure? retreatedBofFail));
        Assert.Equal(CursorFailure.NoCurrentRecord, retreatedBofFail);

        Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
        Assert.Equal(MoveOutcome.ReachedBoundary, rs.MovePrevious());
        Assert.True(rs.Bof);
        Assert.Equal(0f, rs.PercentPosition(out CursorFailure? freshBofFail));
        Assert.Null(freshBofFail);
    }

    [Fact]
    public void Multipage_storage_order_assign_matches_r_cursor_1_pct_records_exact()
    {
        // R-CURSOR-1 CUR-POP (x6bq Open 1): replay r-cursor-1-pct/assign-fresh-u (N=29, R=256),
        // assign-fresh-h (N=29, R=128, half-live 4/5 rows per page), and assign-fresh-g (N=21, R=175, empty page 11)
        // directly from sealed records: every interior assignment matches ACE 16's exact ID and PercentPosition.
        string repoRoot = FindRepoRoot();
        foreach ((string tableName, string folder) in new[]
        {
            ("U", "assign-fresh-u"),
            ("H", "assign-fresh-h"),
            ("G", "assign-fresh-g"),
        })
        {
            string recordPath = Directory.GetFiles(Path.Combine(repoRoot, "evidence", "r-cursor-1-pct", folder), "*.a1.json").Single();
            EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
            using TableCursor rs = Table(Pct, tableName);

            double? pendingAssign = null;
            float? expectedPct = null;
            int checkedCount = 0;
            foreach (InvokeEvent ev in rec.Capture!.Events.OfType<InvokeEvent>())
            {
                if (ev.Member == "PercentPosition" && ev.Args.Count == 1)
                {
                    string? raw = ev.Args[0].Display ?? ev.Args[0].Integer;
                    pendingAssign = raw is not null ? double.Parse(raw, CultureInfo.InvariantCulture) : null;
                    expectedPct = null;
                }
                else if (ev.Member == "PercentPosition" && ev.Args.Count == 0 && pendingAssign is not null && ev.Result is { } pctRes)
                {
                    string? raw = pctRes.Display ?? pctRes.Integer;
                    expectedPct = raw is not null ? float.Parse(raw, CultureInfo.InvariantCulture) : null;
                }
                else if (ev.Member == "Value" && pendingAssign is double assigned && ev.Result?.Integer is { } idText)
                {
                    long expectedId = long.Parse(idText, CultureInfo.InvariantCulture);
                    Assert.Null(rs.SetPercentPosition((float)assigned));
                    Assert.Equal(expectedId, Id(rs));
                    if (expectedPct is float ep)
                    {
                        Assert.Equal(ep, Percent(rs), precision: 4);
                    }
                    checkedCount++;
                    pendingAssign = null;
                    expectedPct = null;
                }
            }
            Assert.True(checkedCount >= 200, $"{folder}: expected >= 200 checked assignments, got {checkedCount}");
        }
    }

    [Fact]
    public void Indexed_single_leaf_getter_matches_r_cursor_1_pct_index_g_and_r_q89_t20_exact()
    {
        // R-CURSOR-1 CUR-POP (x6bq Open 3): SingleLeafPercentPosition 24-bit 0xFFFFFF quantization matches
        // all 175 rows of r-cursor-1-pct/index-g (gcd(175, 0xFFFFFF)=35 -> period-5 exact-ordinal jumps)
        // and all 20 rows of evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb (06a1fb34c1.a1 T20,
        // gcd(20, 0xFFFFFF)=5 -> period-4 exact-ordinal jumps: 0,0,5,10,20,20,25,30,...).
        string repoRoot = FindRepoRoot();
        string indexGRecord = Directory.GetFiles(Path.Combine(repoRoot, "evidence", "r-cursor-1-pct", "index-g"), "*.a1.json").Single();
        EvidenceRecord indexGRec = EvidenceJson.Read<EvidenceRecord>(indexGRecord);
        using (TableCursor g = Table(Pct, "G"))
        {
            Assert.Equal(IndexRefusal.None, g.SetIndex("PK_G"));
            int checkedRows = 0;
            foreach (InvokeEvent ev in indexGRec.Capture!.Events.OfType<InvokeEvent>())
            {
                if (ev.Member == "PercentPosition"
                    && ev.Args.Count == 0
                    && ev.Result is { } pctRes
                    && checkedRows < 175)
                {
                    string raw = (pctRes.Display ?? pctRes.Integer)!;
                    Assert.Equal(float.Parse(raw, CultureInfo.InvariantCulture), Percent(g), precision: 5);
                    checkedRows++;
                    g.MoveNext();
                }
            }
            Assert.Equal(175, checkedRows);
        }

        // Replay T20 (indexed PK, 20 rows) and T (N=8, 72 rows) from evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb (06a1fb34c1.a1 p1).
        string q89Path = Path.Combine(
            repoRoot,
            "evidence",
            "r-q89-ready-gate",
            "percent-position-multipage-ladder-accdb",
            "r-q89-ready-gate.percent-position-multipage-ladder-accdb.06a1fb34c1.a1.json");
        EvidenceRecord q89Rec = EvidenceJson.Read<EvidenceRecord>(q89Path);
        byte[] p1Bytes = ReconstructKeptFile(q89Rec, ".accdb");
        using var file = new MemoryDatabaseFile(p1Bytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;

        // T20 indexed getter (calls 340[0..19]):
        CatalogEntry t20Entry = cat.LocalTables(D).Single(e => e.Name == "T20");
        TableDefinition t20Def = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)t20Entry.Id, p => cache.Pin(p).Pin is { } pin ? Copy(pin) : null, D, 8, out _)!,
            (uint)t20Entry.Id,
            D,
            out _)!;
        using (TableCursor t20 = TableCursor.Open(cache, D, t20Def, file.PageCount, file.Incarnation, out _)!)
        {
            Assert.Equal(IndexRefusal.None, t20.SetIndex("PK"));
            float[] expectedT20 = [0, 0, 5, 10, 20, 20, 25, 30, 40, 40, 45, 50, 60, 60, 65, 70, 80, 80, 85, 90];
            for (int i = 0; i < expectedT20.Length; i++)
            {
                Assert.Equal(i + 1, Id(t20));
                Assert.Equal(expectedT20[i], Percent(t20));
                t20.MoveNext();
            }
            Assert.True(t20.Eof);
        }

        // T (N=8 pages of L=9 rows, 72 rows total; calls 291..326):
        CatalogEntry tEntry = cat.LocalTables(D).Single(e => e.Name == "T");
        TableDefinition tDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)tEntry.Id, p => cache.Pin(p).Pin is { } pin ? Copy(pin) : null, D, 8, out _)!,
            (uint)tEntry.Id,
            D,
            out _)!;
        using (TableCursor t8 = TableCursor.Open(cache, D, tDef, file.PageCount, file.Incarnation, out _)!)
        {
            foreach ((float assign, long expectedId, float expectedPct) in new (float, long, float)[]
            {
                (0f, 1, 0f),
                (10f, 1, 0f),
                (25f, 17, 22.222221f),
                (33.33f, 18, 23.61111f),
                (50f, 32, 43.055557f),
                (66.67f, 45, 61.11111f),
                (75f, 48, 65.27778f),
                (90f, 56, 76.388885f),
                (99.9f, 63, 86.111115f),
            })
            {
                Assert.Null(t8.SetPercentPosition(assign));
                Assert.Equal(expectedId, Id(t8));
                Assert.Equal(expectedPct, Percent(t8), precision: 4);
            }
        }
    }

    private static string FindRepoRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        return root;
    }

    private static ReadOnlyMemory<byte> Copy(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static byte[] ReconstructKeptFile(EvidenceRecord rec, string suffix)
    {
        FileObservation obs = rec.Capture!.Events
            .OfType<FilesEvent>()
            .SelectMany(fe => fe.Files)
            .Last(f => f.RelativePath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && f.Sha256 is not null && f.Length > 0);
        byte[] buffer = new byte[(int)obs.Length!.Value];
        foreach (HandleEvent h in rec.Capture.Events.OfType<HandleEvent>())
        {
            if (h.Op == "read" && h.Success
                && string.Equals(h.RelativePath, obs.RelativePath, StringComparison.OrdinalIgnoreCase)
                && h.Offset is { } off and >= 0 && h.Bytes is not null)
            {
                byte[] chunk = Convert.FromHexString(h.Bytes);
                Buffer.BlockCopy(chunk, 0, buffer, (int)off, chunk.Length);
            }
        }
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(buffer));
        Assert.Equal(obs.Sha256, actualSha, StringComparer.OrdinalIgnoreCase);
        return buffer;
    }

    [Fact]
    public void Multi_leaf_indexed_getter_and_setter_match_r_q90_a9f9988558_all_256_rows_and_11_targets_exact()
    {
        // R-CURSOR-1 CUR-POP (x6bq Open 2): replay evidence/r-q90-ready-gate/percent-position-multileaf-index-accdb
        // (a9f9988558.a1 p1, TMulti.IX_K: 256 rows across 6 leaf pages [54, 56, 58, 35, 34, 19]) directly from the
        // sealed record: every one of all 256 getter values and all 11 setter targets (0..99.9) match ACE 16 bit-for-bit.
        string q90Path = Path.Combine(
            FindRepoRoot(),
            "evidence",
            "r-q90-ready-gate",
            "percent-position-multileaf-index-accdb",
            "r-q90-ready-gate.percent-position-multileaf-index-accdb.a9f9988558.a1.json");
        EvidenceRecord q90Rec = EvidenceJson.Read<EvidenceRecord>(q90Path);
        byte[] p1Bytes = ReconstructKeptFile(q90Rec, ".accdb");
        using var file = new MemoryDatabaseFile(p1Bytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == "TMulti");
        TableDefinition def = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? Copy(pin) : null, D, 8, out _)!,
            (uint)entry.Id,
            D,
            out _)!;

        // Parse the 256 scan pairs (ID, PercentPosition) and 11 setter checks from the sealed record.
        var scanExpected = new List<(long Id, float Pct)>(256);
        var setterExpected = new List<(float Target, long Id, string K, byte[] Bookmark, float Pct)>(11);
        long? pendingScanId = null;
        bool inSetterPhase = false;
        float? pendingTarget = null;
        long? pendingSetId = null;
        string? pendingSetK = null;
        byte[]? pendingSetBm = null;

        foreach (InvokeEvent ev in q90Rec.Capture!.Events.OfType<InvokeEvent>())
        {
            if (ev.Member == "PercentPosition" && ev.Args.Count == 1)
            {
                inSetterPhase = true;
                pendingTarget = float.Parse((ev.Args[0].Display ?? ev.Args[0].Integer)!, CultureInfo.InvariantCulture);
                pendingSetId = null;
                pendingSetK = null;
                pendingSetBm = null;
            }
            else if (!inSetterPhase)
            {
                if (ev.Member == "Value" && ev.Target == "fId" && ev.Result?.Integer is { } idStr)
                {
                    pendingScanId = long.Parse(idStr, CultureInfo.InvariantCulture);
                }
                else if (ev.Member == "PercentPosition" && ev.Args.Count == 0 && pendingScanId is long sid && ev.Result is { } pctRes)
                {
                    float pct = float.Parse((pctRes.Display ?? pctRes.Integer)!, CultureInfo.InvariantCulture);
                    scanExpected.Add((sid, pct));
                    pendingScanId = null;
                }
            }
            else if (pendingTarget is float target)
            {
                if (ev.Member == "Value" && ev.Target == "fId" && ev.Result?.Integer is { } idStr)
                {
                    pendingSetId = long.Parse(idStr, CultureInfo.InvariantCulture);
                }
                else if (ev.Member == "Value" && ev.Target == "fK" && ev.Result?.Text is { } kText)
                {
                    pendingSetK = kText;
                }
                else if (ev.Member == "Bookmark" && ev.Result?.Array?.Bytes is { } bmHex)
                {
                    pendingSetBm = Convert.FromHexString(bmHex);
                }
                else if (ev.Member == "PercentPosition" && ev.Args.Count == 0 && ev.Result is { } pctRes
                    && pendingSetId is long eid && pendingSetK is not null && pendingSetBm is not null)
                {
                    float pct = float.Parse((pctRes.Display ?? pctRes.Integer)!, CultureInfo.InvariantCulture);
                    setterExpected.Add((target, eid, pendingSetK, pendingSetBm, pct));
                    pendingTarget = null;
                }
            }
        }

        Assert.Equal(256, scanExpected.Count);
        Assert.Equal(11, setterExpected.Count);

        using TableCursor rs = TableCursor.Open(cache, D, def, file.PageCount, file.Incarnation, out _)!;
        Assert.Equal(IndexRefusal.None, rs.SetIndex("IX_K"));
        ColumnDescriptor kCol = def.Columns.Single(c => c.Name == "K");

        // Verify all 256 rows' exact ID and PercentPosition getter value.
        for (int i = 0; i < scanExpected.Count; i++)
        {
            Assert.False(rs.Eof);
            Assert.Equal(scanExpected[i].Id, Id(rs));
            Assert.Equal(scanExpected[i].Pct, Percent(rs));
            rs.MoveNext();
        }
        Assert.True(rs.Eof);

        // Verify all 11 setter targets (0..99.9) match exact ID, K, Bookmark, and post-assign PercentPosition.
        foreach ((float target, long expectedId, string expectedK, byte[] expectedBm, float expectedPct) in setterExpected)
        {
            Assert.Null(rs.SetPercentPosition(target));
            Assert.Equal(expectedId, Id(rs));
            Assert.Equal(expectedK, rs.Read(kCol).Value.Text);
            Assert.Equal(expectedBm, rs.GetBookmark(out CursorFailure? bmFail));
            Assert.Null(bmFail);
            Assert.Equal(expectedPct, Percent(rs));
        }

        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(-1f));
        Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(101f));
    }
}
