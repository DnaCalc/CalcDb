using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests.Edit;

/// <summary>
/// End-to-end ISAM and catalog tests for all 5 closed <c>W-05/growth-structural-closure</c> paths:
/// odd-count leaf splits and multi-level interior B-tree splits, cross-leaf index fence updates (forward/backward/unlink),
/// global and object usage-map growth beyond page 511 via <c>0x01</c> reference declarations and <c>0x05</c> bitmap pages,
/// unfiltered <c>DELETE</c> across multi-page tables with Memo LVAL columns and multiple indexes, and multi-leaf bulk
/// <c>CREATE INDEX</c> on populated tables.
/// </summary>
public sealed class GrowthStructuralClosureTests
{
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private sealed class TestDb : IPublicationTarget, IDisposable
    {
        public TestDb(byte[]? initial = null)
        {
            byte[] seed = initial ?? ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
            File = new MemoryDatabaseFile([.. seed], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 512);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public MemoryDatabaseFile File { get; }

        public PageCache Cache { get; }

        public ulong Pages { get; set; }

        public TransactionCoordinator Workspace { get; }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = ReferenceEquals(cache, Cache) ? null : "wrong cache";
            return failure is null ? File : null;
        }

        public void SyncExtent() => Pages = Math.Max(Pages, Cache.KnownExtentPages);

        public SchemaWriter NewSchemaWriter()
        {
            SyncExtent();
            CatalogSnapshot catalog = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? catFail)!;
            Assert.Null(catFail);
            using PagePin page0 = Cache.Pin(0).Pin!;
            return new SchemaWriter(Cache, D, catalog, Pages, DatabaseHeader.Decode(page0.Bytes, D).SortOrder);
        }

        public void CreateTable(string name, NewField[] fields, NewIndex[]? indexes = null)
        {
            SchemaOutcome outcome = NewSchemaWriter().CreateTable(Workspace, new CreateTableRequest(name, fields, SchemaRoute.Sql, indexes), 1, 1);
            Assert.True(outcome.Succeeded, $"{outcome.Refused} {outcome.Accepted}");
            Pages = outcome.ExtentPages;
            // Close setup DDL session so its 32-page session extent does not block the later !InStatement DAO EditFrame loop
            // (taking a 2nd 32-page extent outside a SQL statement is unrecorded in TransactionCoordinator.cs:4476).
            Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            SyncExtent();
        }

        public void CreateIndex(string table, NewIndex index)
        {
            SchemaOutcome outcome = NewSchemaWriter().CreateIndex(Workspace, new CreateIndexRequest(table, index, SchemaRoute.Sql), 2);
            Assert.True(outcome.Succeeded, $"{outcome.Refused} {outcome.Accepted}");
            Pages = outcome.ExtentPages;
            // Close setup DDL session before the multi-row DAO EditFrame insert loop (see CreateTable above).
            Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            SyncExtent();
        }

        public TableDefinition LoadTable(string name)
        {
            SyncExtent();
            CatalogSnapshot catalog = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? catFail)!;
            Assert.Null(catFail);
            CatalogEntry entry = catalog.LocalTables(D).Single(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, p => Cache.Pin(p).Pin is { } pin ? pin.Bytes.ToArray() : null, D, 64, out string? fail)!;
            Assert.Null(fail);
            return TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;
        }

        public TableEditContext NewContext(string name, TableDefinition table)
        {
            var sem = MutationSemantics.Compile(name, table, null, NoRules.Instance, D.IndexDescriptor);
            return new TableEditContext(
                sem,
                new StoredUniqueProbe(Cache, D, table, Pages),
                1033,
                hasRelationships: false,
                footprints: new TableFootprints(Cache, D, table, Pages));
        }

        public (EditFrame Frame, TableCursor Cursor, TableDefinition Table) OpenTable(string name, string? indexName = null)
        {
            TableDefinition table = LoadTable(name);
            TableEditContext ctx = NewContext(name, table);
            TableCursor cursor = TableCursor.Open(Cache, D, table, Pages, 1, out _)!;
            if (indexName is not null)
            {
                Assert.Equal(IndexRefusal.None, cursor.SetIndex(indexName));
            }
            return (new EditFrame(ctx, cursor, Workspace), cursor, table);
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }
    }

    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };

    private static SeekKey KeyI4(int v) => new(new KeyValue(KeyValueKind.Integer, Integer: v));

    private static SeekKey KeyText(string s) => new(KeyValue.OfText(s.AsMemory()));

    private static int ReadI4(TableCursor cursor, ColumnDescriptor col) => (int)cursor.Read(col).Value.Integer;

    private static string ReadText(TableCursor cursor, ColumnDescriptor col) =>
        cursor.Read(col).Value.Text!;

    private static void AssignText(EditFrame frame, ColumnDescriptor col, string text)
    {
        nint bstr = Bstrs.FromUnits(text.Length, text, static (span, s) => s.AsSpan().CopyTo(span));
        try
        {
            EditOutcome outcome = frame.Assign(col, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
            Assert.True(outcome.Succeeded, outcome.ToString());
        }
        finally
        {
            Bstrs.Free(bstr);
        }
    }

    private static ColumnDescriptor Col(TableDefinition t, string name) =>
        t.Columns.Single(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    private static void AssertInspectorClean(byte[] image)
    {
        InspectionReport report = Inspector.Inspect(image);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public void Odd_count_leaf_split_and_multi_level_btree_integrity()
    {
        using var db = new TestDb();
        db.CreateTable(
            "T",
            [new NewField("id", NewFieldType.Long), new NewField("k", NewFieldType.Text, 200)],
            [new NewIndex("PK_T", ["id"], PrimaryKey: true)]);
        db.CreateIndex("T", new NewIndex("IX_K", ["k"], PrimaryKey: false));

        const int totalRows = 380;
        (EditFrame frame, TableCursor cursor, TableDefinition table) = db.OpenTable("T", "IX_K");
        using (frame)
        using (cursor)
        {
            // Insert with wide ~180-char keys so each leaf holds ~19 entries (odd count!) and ~17 leaves fill level-1 interior node,
            // pushing the tree to level >= 2 on subsequent splits.
            for (int i = 0; i < totalRows; i++)
            {
                int perm = ((i * 73) + 17) % totalRows;
                string key = $"P{perm / 60:D2}-{(perm % 60):D3}-" + new string((char)('A' + (perm % 26)), 170);
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(Col(table, "id"), I4(perm)).Succeeded);
                AssignText(frame, Col(table, "k"), key);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"row {i}: {upd}");
            }
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();

        byte[] snapshot = db.File.Snapshot();
        AssertInspectorClean(snapshot);

        TableDefinition reloaded = db.LoadTable("T");
        Assert.Equal((ulong)totalRows, reloaded.RowCount);
        PhysicalIndex ixK = reloaded.PhysicalOf(reloaded.FindIndex("IX_K")!)!;
        using (PagePin rootPin = db.Cache.Pin(ixK.RootPage).Pin!)
        {
            IndexPage root = IndexPages.Decode(rootPin.Bytes, D, out string? decFail)!;
            Assert.Null(decFail);
            Assert.False(root.IsLeaf);
            Assert.True(root.Level >= 2, $"expected multi-level B-tree (Level >= 2), got Level={root.Level}");
        }

        using TableCursor verifyCursor = TableCursor.Open(db.Cache, D, reloaded, db.Pages, 1, out _)!;
        Assert.Equal(IndexRefusal.None, verifyCursor.SetIndex("IX_K"));
        for (int perm = 0; perm < totalRows; perm++)
        {
            string key = $"P{perm / 60:D2}-{(perm % 60):D3}-" + new string((char)('A' + (perm % 26)), 170);
            Assert.Equal(IndexRefusal.None, verifyCursor.Seek(SeekOperator.Equal, [KeyText(key)], out bool found));
            Assert.True(found, $"Seek failed for key {perm}");
            Assert.Equal(perm, ReadI4(verifyCursor, Col(reloaded, "id")));
        }

        // Full sequential index scan checks doubly-linked leaf peer chain and sorted order.
        int scanned = 0;
        string? prevKey = null;
        verifyCursor.MoveFirst();
        while (!verifyCursor.Eof)
        {
            string k = ReadText(verifyCursor, Col(reloaded, "k"));
            if (prevKey is not null)
            {
                Assert.True(string.CompareOrdinal(prevKey, k) <= 0);
            }
            prevKey = k;
            scanned++;
            verifyCursor.MoveNext();
        }
        Assert.Equal(totalRows, scanned);
    }

    [Fact]
    public void Index_update_crossing_leaf_fence_forward_backward_and_emptying_leaf()
    {
        using var db = new TestDb();
        db.CreateTable(
            "T",
            [new NewField("id", NewFieldType.Long), new NewField("k", NewFieldType.Text, 200)],
            [new NewIndex("PK_T", ["id"], PrimaryKey: true)]);
        db.CreateIndex("T", new NewIndex("IX_K", ["k"], PrimaryKey: false));

        const int totalRows = 60;
        static string KeyFor(int bucket, int seq) => $"B{bucket:D2}-S{seq:D3}-" + new string('X', 165);

        (EditFrame frame, TableCursor cursor, TableDefinition table) = db.OpenTable("T");
        using (frame)
        using (cursor)
        {
            for (int i = 0; i < totalRows; i++)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(Col(table, "id"), I4(i)).Succeeded);
                AssignText(frame, Col(table, "k"), KeyFor(i / 20, i));
                Assert.True(frame.Update().Succeeded);
            }

            // Confirm multiple leaves exist now.
            PhysicalIndex ixBefore = db.LoadTable("T").PhysicalOf(table.FindIndex("IX_K")!)!;
            using (PagePin rp = db.Cache.Pin(ixBefore.RootPage).Pin!)
            {
                Assert.False(IndexPages.Decode(rp.Bytes, D, out _)!.IsLeaf);
            }

            // 1. Update a key in the first leaf forward past the leaf fence into the last leaf.
            Assert.Equal(IndexRefusal.None, cursor.SetIndex("PK_T"));
            Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [KeyI4(0)], out bool f0));
            Assert.True(f0);
            Assert.True(frame.Edit().Succeeded);
            AssignText(frame, Col(table, "k"), KeyFor(99, 500));
            UpdateOutcome uForward = frame.Update();
            Assert.True(uForward.Succeeded, uForward.ToString());

            // 2. Update a key in a higher leaf backward across fences into the first leaf.
            Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [KeyI4(totalRows - 1)], out bool fLast));
            Assert.True(fLast);
            Assert.True(frame.Edit().Succeeded);
            AssignText(frame, Col(table, "k"), KeyFor(0, 0));
            UpdateOutcome uBackward = frame.Update();
            Assert.True(uBackward.Succeeded, uBackward.ToString());

            // 3. Move every remaining entry of bucket 0 into bucket 90 to force UnlinkEmptyIndexLeaf on a non-root leaf.
            for (int i = 1; i < 20; i++)
            {
                Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [KeyI4(i)], out bool fi));
                Assert.True(fi);
                Assert.True(frame.Edit().Succeeded);
                AssignText(frame, Col(table, "k"), KeyFor(90, i));
                UpdateOutcome uDrain = frame.Update();
                Assert.True(uDrain.Succeeded, $"drain row {i}: {uDrain}");
            }
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();

        AssertInspectorClean(db.File.Snapshot());

        TableDefinition reloaded = db.LoadTable("T");
        using TableCursor check = TableCursor.Open(db.Cache, D, reloaded, db.Pages, 1, out _)!;
        Assert.Equal(IndexRefusal.None, check.SetIndex("IX_K"));

        Assert.Equal(IndexRefusal.None, check.Seek(SeekOperator.Equal, [KeyText(KeyFor(0, 0))], out bool hitMovedBack));
        Assert.True(hitMovedBack);
        Assert.Equal(totalRows - 1, ReadI4(check, Col(reloaded, "id")));

        Assert.Equal(IndexRefusal.None, check.Seek(SeekOperator.Equal, [KeyText(KeyFor(99, 500))], out bool hitMovedFwd));
        Assert.True(hitMovedFwd);
        Assert.Equal(0, ReadI4(check, Col(reloaded, "id")));

        int count = 0;
        check.MoveFirst();
        while (!check.Eof)
        {
            count++;
            check.MoveNext();
        }
        Assert.Equal(totalRows, count);
    }

    [Fact]
    public void Database_growth_beyond_inline_global_map_allocates_and_frees_bitmap_pages()
    {
        using var db = new TestDb();
        db.CreateTable(
            "Big",
            [new NewField("id", NewFieldType.Long), new NewField("payload", NewFieldType.Memo)],
            [new NewIndex("PK_Big", ["id"], PrimaryKey: true)]);

        // Each ~15 KB Memo allocates ~4 chain LVAL pages; 160 rows grow the database past 640 pages (> 512 inline limit).
        string chunk = new('M', 7_500);
        const int rowCount = 160;
        (EditFrame frame, TableCursor cursor, TableDefinition table) = db.OpenTable("Big");
        using (frame)
        using (cursor)
        {
            for (int i = 0; i < rowCount; i++)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(Col(table, "id"), I4(i)).Succeeded);
                AssignText(frame, Col(table, "payload"), chunk);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"row {i}: {upd}");
            }
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();
        Assert.True(db.Pages > 600, $"expected database to grow past 600 pages, got {db.Pages}");

        byte[] snapshotAfterGrow = db.File.Snapshot();
        AssertInspectorClean(snapshotAfterGrow);

        byte[] page1 = new byte[D.PageSize];
        Buffer.BlockCopy(snapshotAfterGrow, D.PageSize, page1, 0, D.PageSize);
        SlotView slot0 = DataPages.CheckedSlot(page1, D.Map.GlobalFreeSlot, D, out string? slotFail)!.Value;
        Assert.Null(slotFail);
        MapDeclaration globalDecl = MapDeclaration.Decode(page1.AsSpan(slot0.Start, slot0.Length), D, out string? declFail)!;
        Assert.Null(declFail);
        Assert.False(globalDecl.IsInline);
        Assert.True(globalDecl.BitmapPages.Count >= 17 && globalDecl.BitmapPages[0] > 0);
        uint bmpPage = globalDecl.BitmapPages[0];
        Assert.Equal(0x05, snapshotAfterGrow[bmpPage * D.PageSize]);
        Assert.Equal(0x01, snapshotAfterGrow[(bmpPage * D.PageSize) + 1]);

        TableDefinition grown = db.LoadTable("Big");
        IReadOnlyList<uint>? lvalOwnedBefore = UsageMaps.Pages(new PageSource(db.Cache), D, grown.LongValueMaps[0].OwnedMap, db.Pages, out TraversalFailure? ownedFail);
        Assert.Null(ownedFail);
        Assert.NotNull(lvalOwnedBefore);
        Assert.Contains(lvalOwnedBefore!, p => p >= 512);

        using (TableCursor delCur = TableCursor.Open(db.Cache, D, grown, db.Pages, 1, out _)!)
        {
            using var delFrame = new EditFrame(db.NewContext("Big", grown), delCur, db.Workspace);
            Assert.Equal(IndexRefusal.None, delCur.SetIndex("PK_Big"));
            Assert.Equal(IndexRefusal.None, delCur.Seek(SeekOperator.Equal, [KeyI4(rowCount - 1)], out bool hitLast));
            Assert.True(hitLast);
            Assert.True(delFrame.Delete().Succeeded);
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();
        AssertInspectorClean(db.File.Snapshot());
    }

    [Fact]
    public void Unfiltered_delete_on_multipage_table_with_lval_and_multiple_indexes()
    {
        using var db = new TestDb();
        db.CreateTable(
            "Items",
            [
                new NewField("id", NewFieldType.Long),
                new NewField("code", NewFieldType.Text, 120),
                new NewField("tag", NewFieldType.Long),
                new NewField("notes", NewFieldType.Memo),
            ],
            [new NewIndex("PK_Items", ["id"], PrimaryKey: true)]);
        db.CreateIndex("Items", new NewIndex("IX_Code", ["code"], PrimaryKey: false));
        db.CreateIndex("Items", new NewIndex("IX_Tag", ["tag"], PrimaryKey: false));

        const int rowCount = 90;
        (EditFrame frame, TableCursor cursor, TableDefinition table) = db.OpenTable("Items");
        using (frame)
        using (cursor)
        {
            for (int i = 0; i < rowCount; i++)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(Col(table, "id"), I4(i)).Succeeded);
                AssignText(frame, Col(table, "code"), $"C{i:D4}-" + new string('Z', 90));
                Assert.True(frame.Assign(Col(table, "tag"), I4(i % 13)).Succeeded);
                string memo = i % 3 == 0 ? new string('C', 5_000) : new string('S', 250);
                AssignText(frame, Col(table, "notes"), memo);
                Assert.True(frame.Update().Succeeded);
            }
        }
        db.SyncExtent();
        TableDefinition populated = db.LoadTable("Items");
        Assert.True(UsageMaps.Pages(new PageSource(db.Cache), D, populated.OwnedMap, db.Pages, out _)!.Count > 1);
        Assert.Equal(3, populated.PhysicalIndexes.Count);

        using (TableCursor delCur = TableCursor.Open(db.Cache, D, populated, db.Pages, 1, out _)!)
        {
            using var delFrame = new EditFrame(db.NewContext("Items", populated), delCur, db.Workspace);
            UpdateOutcome outcome = delFrame.DeleteEveryRow(out int deleted);
            Assert.True(outcome.Succeeded, outcome.Detail);
            Assert.Equal(rowCount, deleted);
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();
        AssertInspectorClean(db.File.Snapshot());

        TableDefinition cleared = db.LoadTable("Items");
        Assert.Equal(0UL, cleared.RowCount);
        Assert.Empty(UsageMaps.Pages(new PageSource(db.Cache), D, cleared.OwnedMap, db.Pages, out _)!);
        Assert.Empty(UsageMaps.Pages(new PageSource(db.Cache), D, cleared.LongValueMaps[0].OwnedMap, db.Pages, out _)!);
        foreach (PhysicalIndex pi in cleared.PhysicalIndexes)
        {
            IReadOnlyList<uint> idxPages = UsageMaps.Pages(new PageSource(db.Cache), D, pi.OwnedMap, db.Pages, out _)!;
            Assert.Equal([pi.RootPage], idxPages);
            using PagePin rp = db.Cache.Pin(pi.RootPage).Pin!;
            IndexPage root = IndexPages.Decode(rp.Bytes, D, out _)!;
            Assert.True(root.IsLeaf);
            Assert.Equal(0, root.Count);
        }

        (EditFrame frame2, TableCursor cursor2, TableDefinition table2) = db.OpenTable("Items");
        using (frame2)
        using (cursor2)
        {
            Assert.True(frame2.AddNew().Succeeded);
            Assert.True(frame2.Assign(Col(table2, "id"), I4(1001)).Succeeded);
            AssignText(frame2, Col(table2, "code"), "REUSED-001");
            Assert.True(frame2.Assign(Col(table2, "tag"), I4(7)).Succeeded);
            AssignText(frame2, Col(table2, "notes"), "after delete-all");
            Assert.True(frame2.Update().Succeeded);
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        Assert.Equal(1UL, db.LoadTable("Items").RowCount);
        AssertInspectorClean(db.File.Snapshot());
    }

    [Fact]
    public void Bulk_create_index_on_populated_multipage_table_over_600_rows()
    {
        using var db = new TestDb();
        db.CreateTable(
            "Pop",
            [new NewField("id", NewFieldType.Long), new NewField("code", NewFieldType.Text, 60)]);

        const int totalRows = 650;
        (EditFrame frame, TableCursor cursor, TableDefinition table) = db.OpenTable("Pop");
        using (frame)
        using (cursor)
        {
            for (int i = 0; i < totalRows; i++)
            {
                int perm = ((i * 97) + 13) % totalRows;
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(Col(table, "id"), I4(perm)).Succeeded);
                AssignText(frame, Col(table, "code"), $"K-{perm:D4}-{(char)('A' + (perm % 26))}-PAYLOAD");
                Assert.True(frame.Update().Succeeded);
            }
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();

        db.CreateIndex("Pop", new NewIndex("IX_Code", ["code"], PrimaryKey: false));
        db.CreateIndex("Pop", new NewIndex("UX_Id", ["id"], PrimaryKey: false, Unique: true));
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();

        AssertInspectorClean(db.File.Snapshot());

        TableDefinition indexed = db.LoadTable("Pop");
        PhysicalIndex ixCode = indexed.PhysicalOf(indexed.FindIndex("IX_Code")!)!;
        PhysicalIndex uxId = indexed.PhysicalOf(indexed.FindIndex("UX_Id")!)!;
        using (PagePin codeRootPin = db.Cache.Pin(ixCode.RootPage).Pin!)
        {
            IndexPage codeRoot = IndexPages.Decode(codeRootPin.Bytes, D, out _)!;
            Assert.False(codeRoot.IsLeaf);
            Assert.True(codeRoot.Level >= 1);
        }
        Assert.True(UsageMaps.Pages(new PageSource(db.Cache), D, ixCode.OwnedMap, db.Pages, out _)!.Count >= 3);
        Assert.True(UsageMaps.Pages(new PageSource(db.Cache), D, uxId.OwnedMap, db.Pages, out _)!.Count >= 2);

        using TableCursor seekCursor = TableCursor.Open(db.Cache, D, indexed, db.Pages, 1, out _)!;
        Assert.Equal(IndexRefusal.None, seekCursor.SetIndex("IX_Code"));
        for (int perm = 0; perm < totalRows; perm++)
        {
            string code = $"K-{perm:D4}-{(char)('A' + (perm % 26))}-PAYLOAD";
            Assert.Equal(IndexRefusal.None, seekCursor.Seek(SeekOperator.Equal, [KeyText(code)], out bool found));
            Assert.True(found, $"Bulk-built IX_Code Seek missed {code}");
            Assert.Equal(perm, ReadI4(seekCursor, Col(indexed, "id")));
        }

        Assert.Equal(IndexRefusal.None, seekCursor.SetIndex("UX_Id"));
        int sortedCount = 0;
        int prevId = -1;
        seekCursor.MoveFirst();
        while (!seekCursor.Eof)
        {
            int curId = ReadI4(seekCursor, Col(indexed, "id"));
            Assert.True(curId > prevId);
            prevId = curId;
            sortedCount++;
            seekCursor.MoveNext();
        }
        Assert.Equal(totalRows, sortedCount);
    }

    /// <summary>
    /// R-SORT-3 (<c>evidence/r-q-fmt-sort/memo-prefix-accdb</c> calls 89-206; <c>evidence/r-sort-3b/memo-index-ddl</c>,
    /// <c>create-memo</c>, <c>memo-text255-key</c>): a unique index on a Memo column compares the first 255 UTF-16 units
    /// for both ASCII (<c>m</c> x 254 + <c>x</c>/<c>y</c> both insert; <c>m</c> x 255 + <c>y</c> collides 3022 against
    /// <c>m</c> x 255 + <c>x</c>; <c>y</c> + <c>m</c> x 255 inserts) and non-ASCII values under modelled sort orders
    /// (<c>é</c> + <c>m</c> x 255 inserts; <c>é</c> + <c>m</c> x 254 + <c>y</c> collides 3022).
    /// </summary>
    [Fact]
    public void Unique_Memo_index_compares_255_unit_prefix_for_ASCII_and_non_ASCII()
    {
        using var db = new TestDb();
        db.CreateTable(
            "MB",
            [new NewField("ID", NewFieldType.Long), new NewField("M", NewFieldType.Memo)],
            [new NewIndex("PK_MB", ["ID"], PrimaryKey: true)]);
        db.CreateIndex("MB", new NewIndex("UX_M", ["M"], Unique: true, PrimaryKey: false));

        (EditFrame frame, TableCursor cursor, TableDefinition table) = db.OpenTable("MB");
        using (frame)
        using (cursor)
        {
            static void InsertOk(EditFrame frame, TableDefinition table, int id, string memo)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(Col(table, "ID"), I4(id)).Succeeded);
                AssignText(frame, Col(table, "M"), memo);
                UpdateOutcome u = frame.Update();
                Assert.True(u.Succeeded, u.Detail ?? u.Error?.Describe() ?? u.Open.ToString());
            }

            string m254 = new('m', 254);
            string m255 = new('m', 255);
            InsertOk(frame, table, 3, m254 + "x");
            InsertOk(frame, table, 4, m254 + "y");
            InsertOk(frame, table, 5, m255 + "x");

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(Col(table, "ID"), I4(6)).Succeeded);
            AssignText(frame, Col(table, "M"), m255 + "y");
            UpdateOutcome dup = frame.Update();
            Assert.False(dup.Succeeded);
            Assert.Equal(MutationError.Duplicate, dup.Error?.Number);
            Assert.True(frame.CancelUpdate().Succeeded);

            InsertOk(frame, table, 15, "y" + m255);

            // Non-ASCII > 255 units under GeneralLegacy compares its 255-unit IndexedPrefix (r-sort-3b/create-memo, memo-text255-key).
            InsertOk(frame, table, 16, "\u00E9" + m255);

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(Col(table, "ID"), I4(17)).Succeeded);
            AssignText(frame, Col(table, "M"), "\u00E9" + m254 + "y");
            UpdateOutcome wideDup = frame.Update();
            Assert.False(wideDup.Succeeded);
            Assert.Equal(MutationError.Duplicate, wideDup.Error?.Number);
            Assert.True(frame.CancelUpdate().Succeeded);
        }
    }
}
