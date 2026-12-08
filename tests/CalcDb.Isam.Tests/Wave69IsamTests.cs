using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

public sealed unsafe class Wave69IsamTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string QMain = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";

    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };

    private static byte[] LvalPage(byte[] payload, ushort flags)
    {
        var page = new byte[D.PageSize];
        page[0] = 0x01;
        page[1] = 0x01;
        "LVAL"u8.CopyTo(page.AsSpan(4, 4));
        BitConverter.GetBytes((ushort)1).CopyTo(page, 12);
        int start = D.PageSize - payload.Length;
        payload.CopyTo(page, start);
        BitConverter.GetBytes((ushort)(start | flags)).CopyTo(page, 14);
        BitConverter.GetBytes((ushort)(start - 16)).CopyTo(page, 2);
        return page;
    }

    [Theory]
    [InlineData((ushort)0x8000)] // SlotView.Deleted
    [InlineData((ushort)0x4000)] // SlotView.Overflow
    [InlineData((ushort)0xC000)] // Both Deleted and Overflow
    public void LongValueReader_Read_rejects_deleted_and_overflow_lval_slots(ushort flags)
    {
        // BUG-REV-099 / BUG-CRB-135: LongValueReader.Read must reject deleted/overflow LVAL slots just like ChainPages.
        byte[] payload = "AB"u8.ToArray();
        var pages = new Dictionary<uint, byte[]> { [70] = LvalPage(payload, flags) };
        var cache = new PageCache(ImagePageSource.FromPages(pages, D.PageSize), 1, D.PageSize, 8);
        byte[] single = Convert.FromHexString("02000040" + "00460000" + "00000000");
        LongValuePlan plan = LongValuePlan.Inspect(single, out _)!;

        byte[]? read = LongValueReader.Read(plan, single, cache, D, 1 << 20, out TraversalFailure? failure);
        Assert.Null(read);
        Assert.NotNull(failure);
        Assert.Contains("not a live row", failure!.Predicate);
    }

    [Fact]
    public void TableCursor_Seek_descending_inexact_above_lands_on_correct_boundary()
    {
        // BUG-REV-097 #1: On a DESC index [3, 2, 1], seeking with InexactAbove (1.5 -> floor 1, InexactAbove = true)
        // must land on 1 for >= / > and on 2 for <= / <, and return NoMatch for =.
        using var file = new ReplayFixture(EmptyAccdbSha);
        var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = file, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        CatalogSnapshot cat = CatalogBootstrap.Open(file.Cache, D, file.Image.PageCount, out _)!;
        using PagePin page0 = file.Cache.Pin(0).Pin!;
        var writer = new SchemaWriter(file.Cache, D, cat, file.Image.PageCount, DatabaseHeader.Decode(page0.Bytes, D).SortOrder);
        SchemaOutcome created = writer.CreateTable(
            ws,
            new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
            1,
            1);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        ulong extent1 = created.ExtentPages;
        CatalogSnapshot catIx = CatalogBootstrap.Open(file.Cache, D, extent1, out _)!;
        var writerIx = new SchemaWriter(file.Cache, D, catIx, extent1, DatabaseHeader.Decode(page0.Bytes, D).SortOrder);
        SchemaOutcome ixCreated = writerIx.CreateIndex(
            ws,
            new CreateIndexRequest("T", new NewIndex("IX_DESC", ["ID"], PrimaryKey: false, Descending: [true]), SchemaRoute.Sql),
            2);
        Assert.True(ixCreated.Succeeded, $"{ixCreated.Refused} {ixCreated.Accepted}");
        if (ws.NeedsCloseCommit(file.Cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(file.Cache).Open);
        }

        using var file2 = new ReplayFixture(file.Image.Snapshot());
        var ws2 = new TransactionCoordinator(new LockerId(2)) { Publisher = file2, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        (TableDefinition table, TableEditContext ctx) = file2.Table("T")!.Value;
        using var cursor = TableCursor.Open(new PageSource(file2.Cache), D, table, file2.Image.PageCount, 1, out _)!;
        using var frame = new EditFrame(ctx, cursor, ws2);
        foreach (int id in new[] { 1, 2, 3 })
        {
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(table.Columns[0], I4(id)).Succeeded);
            UpdateOutcome uSeed = frame.Update();
            Assert.True(uSeed.Succeeded, $"{uSeed.Error} {uSeed.Open} {uSeed.Detail}");
        }

        using var scan = TableCursor.Open(new PageSource(file2.Cache), D, table, file2.Image.PageCount, 1, out _)!;
        Assert.Equal(IndexRefusal.None, scan.SetIndex("IX_DESC"));
        SeekKey k15 = new(new KeyValue(KeyValueKind.Integer, Integer: 1), InexactAbove: true);

        Assert.Equal(IndexRefusal.None, scan.Seek(SeekOperator.Equal, [k15], out bool foundEq));
        Assert.False(foundEq);
        Assert.True(scan.NoMatch);

        Assert.Equal(IndexRefusal.None, scan.Seek(SeekOperator.GreaterOrEqual, [k15], out bool foundGe));
        Assert.True(foundGe);
        Assert.Equal(1, scan.Read("ID").Value!.Integer);

        Assert.Equal(IndexRefusal.None, scan.Seek(SeekOperator.Greater, [k15], out bool foundGt));
        Assert.True(foundGt);
        Assert.Equal(1, scan.Read("ID").Value!.Integer);

        Assert.Equal(IndexRefusal.None, scan.Seek(SeekOperator.LessOrEqual, [k15], out bool foundLe));
        Assert.True(foundLe);
        Assert.Equal(2, scan.Read("ID").Value!.Integer);

        Assert.Equal(IndexRefusal.None, scan.Seek(SeekOperator.Less, [k15], out bool foundLt));
        Assert.True(foundLt);
        Assert.Equal(2, scan.Read("ID").Value!.Integer);
    }

    [Fact]
    public void TableCursor_Clone_inside_BeginTrans_sees_uncommitted_overlay_extent_pages()
    {
        // BUG-REV-097 #2: TableCursor.Clone must compute extent via PageAllocator.ExtentOf(..., pages.Overlay)
        // so uncommitted rows written onto newly allocated overlay pages are visible to the clone.
        using var file = new ReplayFixture(EmptyAccdbSha);
        var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = file, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        CatalogSnapshot cat = CatalogBootstrap.Open(file.Cache, D, file.Image.PageCount, out _)!;
        using PagePin page0 = file.Cache.Pin(0).Pin!;
        var writer = new SchemaWriter(file.Cache, D, cat, file.Image.PageCount, DatabaseHeader.Decode(page0.Bytes, D).SortOrder);
        Assert.True(writer.CreateTable(
            ws,
            new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long), new NewField("Pad", NewFieldType.Text, 255)], SchemaRoute.Sql),
            1,
            1).Succeeded);
        if (ws.NeedsCloseCommit(file.Cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(file.Cache).Open);
        }

        using var file2 = new ReplayFixture(file.Image.Snapshot());
        var ws2 = new TransactionCoordinator(new LockerId(2)) { Publisher = file2, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        (TableDefinition table, TableEditContext ctx) = file2.Table("T")!.Value;
        Assert.Null(ws2.BeginTrans());

        var txnSource = new PageSource(file2.Cache, ws2);
        using var cursor = TableCursor.Open(txnSource, D, table, file2.Image.PageCount, 1, out _)!;
        using var frame = new EditFrame(ctx, cursor, ws2);
        string big = new('X', 250);
        using OwnedVariant bigOwned = OwnedVariant.FromText(big);
        for (int i = 1; i <= 20; i++)
        {
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(table.Columns[0], I4(i)).Succeeded);
            Assert.True(frame.Assign(table.Columns[1], *bigOwned.Pointer).Succeeded);
            UpdateOutcome uSeed = frame.Update();
            Assert.True(uSeed.Succeeded, $"{uSeed.Error} {uSeed.Open} {uSeed.Detail}");
        }

        Assert.True(PageAllocator.ExtentOf(file2.Cache, file2.Image.PageCount, ws2.OverlayOf(file2.Cache)) > file2.Cache.KnownExtentPages);
        using TableCursor? cloned = cursor.Clone(out TraversalFailure? cloneFail, source: txnSource);
        Assert.Null(cloneFail);
        Assert.NotNull(cloned);
        int count = 0;
        for (MoveOutcome m = cloned!.MoveFirst(); m == MoveOutcome.Moved; m = cloned.MoveNext())
        {
            count++;
        }
        Assert.Equal(20, count);
    }

    [Fact]
    public void EditFrame_LockForUpdate_returns_3167_when_row_is_concurrently_deleted()
    {
        // BUG-CRB-135 / BUG-REV-099: optimistic Edit + Update after concurrent Delete must return 3167 RecordDeleted,
        // not NotModelled.Edit.ColumnType.
        using var init = new ReplayFixture(EmptyAccdbSha);
        var wsInit = new TransactionCoordinator(new LockerId(1)) { Publisher = init, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        CatalogSnapshot cat = CatalogBootstrap.Open(init.Cache, D, init.Image.PageCount, out _)!;
        using PagePin page0 = init.Cache.Pin(0).Pin!;
        var writer = new SchemaWriter(init.Cache, D, cat, init.Image.PageCount, DatabaseHeader.Decode(page0.Bytes, D).SortOrder);
        Assert.True(writer.CreateTable(wsInit, new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)], SchemaRoute.Sql), 1, 1).Succeeded);
        if (wsInit.NeedsCloseCommit(init.Cache))
        {
            Assert.Equal(MutationOpen.None, wsInit.PublishCloseCommit(init.Cache).Open);
        }

        using var file = new ReplayFixture(init.Image.Snapshot());
        var ws = new TransactionCoordinator(new LockerId(2)) { Publisher = file, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        (TableDefinition tbl, TableEditContext ctx) = file.Table("T")!.Value;
        using (var seedCur = TableCursor.Open(new PageSource(file.Cache), D, tbl, file.Image.PageCount, 1, out _)! )
        using (var seedFrame = new EditFrame(ctx, seedCur, ws))
        {
            Assert.True(seedFrame.AddNew().Succeeded);
            Assert.True(seedFrame.Assign(tbl.Columns[0], I4(1)).Succeeded);
            Assert.True(seedFrame.Assign(tbl.Columns[1], I4(10)).Succeeded);
            UpdateOutcome uIns = seedFrame.Update();
            Assert.True(uIns.Succeeded, $"{uIns.Error} {uIns.Open} {uIns.Detail}");
        }

        var ws2 = new TransactionCoordinator(new LockerId(3)) { Publisher = file, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        var src1 = new PageSource(file.Cache, ws);
        var src2 = new PageSource(file.Cache, ws2);
        using var c1 = PopulationCursor.Open(src1, D, tbl, file.Image.PageCount, forwardOnly: false, out _, KeysetBookmark.FirstBase)!;
        using var c2 = PopulationCursor.Open(src2, D, tbl, file.Image.PageCount, forwardOnly: false, out _, KeysetBookmark.FirstBase)!;
        using var f1 = new EditFrame(ctx, c1, ws) { ConflictSource = MutationErrorSource.Recordset, LockEdits = false };
        using var f2 = new EditFrame(ctx, c2, ws2) { ConflictSource = MutationErrorSource.Recordset };

        Assert.Equal(MoveOutcome.Moved, c1.MoveFirst());
        Assert.Equal(MoveOutcome.Moved, c2.MoveFirst());
        Assert.True(f1.Edit().Succeeded);
        Assert.True(f1.Assign(tbl.Columns[1], I4(999)).Succeeded);
        Assert.True(f2.Delete().Succeeded);

        UpdateOutcome upd = f1.Update();
        Assert.False(upd.Succeeded);
        Assert.True(upd.Open == MutationOpen.None, $"{upd.Error} {upd.Open} {upd.Detail}");
        Assert.Equal(MutationError.RecordDeleted, upd.Error?.Number);
    }

    [Fact]
    public void PopulationFamily_Delete_plus_AddNew_plus_Rollback_marks_Unrecorded_instead_of_skipping_truncation()
    {
        // BUG-CRB-135 #3: Delete + MoveFirst + AddNew + Rollback kept net ObservedCount unchanged (beforeCount == savedCount)
        // and silently skipped truncation without marking HadDelete.
        using var file = new ReplayFixture(QMain);
        var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = file, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        (TableDefinition big, TableEditContext ctx) = file.Table("Big")!.Value;
        using var rs = PopulationCursor.Open(new PageSource(file.Cache, ws), D, big, file.Image.PageCount, forwardOnly: false, out _, KeysetBookmark.FirstBase)!;
        using var frame = new EditFrame(ctx, rs, ws);
        Assert.Equal(MoveOutcome.Moved, rs.MoveLast());
        Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());

        Assert.Null(ws.BeginTrans());
        ExplicitFrame f1 = ws.Frames[^1];
        Assert.True(frame.Delete().Succeeded);
        Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(big.Columns.Single(c => c.Name == "ID"), I4(9001)).Succeeded);
        Assert.True(frame.Update().Succeeded);

        Assert.True(ws.Rollback().Succeeded);
        Assert.Equal(PopulationRollbackKind.Unrecorded, rs.RollbackKind(f1));
        Assert.NotNull(rs.UnrecordedRollback);
    }
}
