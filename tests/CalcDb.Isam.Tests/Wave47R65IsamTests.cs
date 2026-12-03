using System.Buffers.Binary;
using System.Text;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Catalog;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Byte-exact replay and behavioral tests for Wave 47 Track B Phase 1 ISAM / TransactionCoordinator /
/// EditFrame / Memo-DefaultValue closures against <c>evidence/r-q65-ready-gate</c> records:
/// <list type="bullet">
/// <item><c>6f38ad30ea.a1.json</c> (<c>percent-position-small-and-outer-rollback-accdb</c>): single-leaf indexed
/// <c>PercentPosition</c> steps on <c>S3, S4, S5, S5b, S6, S8, S10</c> plus post-<c>Delete</c> successor peek
/// (<c>R-CURSOR-1 CUR-POP</c>); outer <c>Rollback</c> after inner <c>Rollback</c> on <c>TNonAuto</c> and
/// <c>TBigNonAuto</c> (<c>550</c> rows, <c>+2</c> close commit on <c>0xE02</c>; <c>R-TXN-1</c>); and <c>MDef</c>
/// <c>Memo</c> <c>DefaultValue</c> storage prerequisites (<c>R-CAT-1</c>).</item>
/// <item><c>e3b7830578.a1.json</c> (<c>edit-publication-counter-and-rules-accdb-mdb</c>): <c>DX1</c> autocommit
/// unique-index <c>3022</c> refusal consuming Counter ticket <c>3</c> so next insert gets <c>S = 4</c>
/// (<c>R-EDIT-1</c>); <c>Delete</c> <c>650 ms</c> write-behind burst boundary (<c>Edit.CommitBurstGap</c>,
/// <c>R-TXN-1 TXN-FLUSH-BEHIND</c>); <c>UnpublishedRows</c> in-txn <c>Snapshot</c> overlay visibility across
/// <c>Rollback</c>; and stale <c>ValidationRule</c> <c>3799</c> (<c>MutationError.MissingField</c>).</item>
/// </list>
/// </summary>
public sealed class Wave47R65IsamTests
{
    private const string R65Card = "r-q65-ready-gate";
    private const string R65PctQuestion = "percent-position-small-and-outer-rollback-accdb";
    private const string R65EditQuestion = "edit-publication-counter-and-rules-accdb-mdb";

    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };

    private static SeekKey KeyI4(long v) => new(new KeyValue(KeyValueKind.Integer, Integer: v));

    private static long IdOf(IRecordCursor c, TableDefinition t) => c.Read(t.Columns.Single(col => col.Name == "ID")).Value.Integer;

    private static float PctOf(TableCursor c)
    {
        float? pct = c.PercentPosition(out CursorFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(pct);
        return pct.Value;
    }

    // ---- 1. Single-leaf PercentPosition & post-Delete successor peek (6f38ad30ea.a1) ----

    [Fact]
    public void R_q65_single_leaf_percent_position_steps_and_delete_successor_peek_match_oracle()
    {
        byte[] pgp0 = SchemaWriterTests.ReadKeptHandle(R65PctQuestion, "pgp0", R65Card);
        using var fixture = new ReplayFixture(pgp0);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        var source = new PageSource(fixture.Cache, ws);
        ulong pages = fixture.Image.PageCount;

        // S3 (3 rows): storage & PK_S3 walk, SetPercentPosition bounds, Delete(2) + Pct(0) + MoveNext -> EOF (calls 34-72).
        (TableDefinition s3, TableEditContext s3Ctx) = fixture.Table("S3")!.Value;
        using (TableCursor rs3 = TableCursor.Open(source, D, s3, pages, 1, out _)!)
        {
            Assert.Equal([0f, 33.333332f, 66.666664f], WalkPercentPositions(rs3));
            Assert.Equal(100f, PctOf(rs3)); // EOF storage-order == 100

            foreach ((float assign, long expectedId, float expectedPct) in new[]
            {
                (25f, 1L, 0f), (50f, 2L, 33.333332f), (75f, 3L, 66.666664f), (100f, 3L, 66.666664f), (-33f, 1L, 0f), (133f, 3L, 66.666664f),
            })
            {
                Assert.Null(rs3.SetPercentPosition(assign));
                Assert.Equal(expectedId, IdOf(rs3, s3));
                Assert.Equal(expectedPct, PctOf(rs3));
            }
            Assert.Equal(CursorFailure.OutOfRange, rs3.SetPercentPosition(-34f));
            Assert.Equal(CursorFailure.OutOfRange, rs3.SetPercentPosition(134f));

            Assert.Equal(IndexRefusal.None, rs3.SetIndex("PK_S3"));
            Assert.Equal(MoveOutcome.Moved, rs3.MoveFirst());
            Assert.Equal([0f, 33.333332f, 66.666664f], WalkPercentPositions(rs3));
            Assert.Equal(0f, PctOf(rs3)); // EOF indexed == 0

            Assert.Equal(IndexRefusal.None, rs3.Seek(SeekOperator.Equal, [KeyI4(2)], out bool found));
            Assert.True(found);
            Assert.Equal(33.333332f, PctOf(rs3));
            using var f3 = new EditFrame(s3Ctx, rs3, ws);
            Assert.True(f3.Delete().Succeeded);
            Assert.Equal(0f, PctOf(rs3));
            Assert.Equal(MoveOutcome.ReachedBoundary, rs3.MoveNext());
            Assert.True(rs3.Eof);
            Assert.Equal(0f, PctOf(rs3));
        }

        // S4 (4 rows): PK_S4 steps 0, 0, 25, 50; Delete(2) -> Pct=33.333332f peeks successor 3; MoveNext lands on ID=4 (calls 92-104).
        (TableDefinition s4, TableEditContext s4Ctx) = fixture.Table("S4")!.Value;
        using (TableCursor rs4 = TableCursor.Open(source, D, s4, pages, 1, out _)!)
        {
            Assert.Equal(IndexRefusal.None, rs4.SetIndex("PK_S4"));
            Assert.Equal(MoveOutcome.Moved, rs4.MoveFirst());
            Assert.Equal([0f, 0f, 25f, 50f], WalkPercentPositions(rs4));
            Assert.Equal(IndexRefusal.None, rs4.Seek(SeekOperator.Equal, [KeyI4(2)], out bool found));
            Assert.True(found);
            using var f4 = new EditFrame(s4Ctx, rs4, ws);
            Assert.True(f4.Delete().Succeeded);
            Assert.Equal(33.333332f, PctOf(rs4));
            Assert.Equal(MoveOutcome.Moved, rs4.MoveNext());
            Assert.Equal(4L, IdOf(rs4, s4));
            Assert.Equal(66.666664f, PctOf(rs4));
        }

        // S5 (5 rows): PK_S5 steps 0, 20, 40, 60, 80; Delete(3) + Pct(25f) -> MoveNext lands on ID=5 (calls 116-128).
        (TableDefinition s5, TableEditContext s5Ctx) = fixture.Table("S5")!.Value;
        using (TableCursor rs5 = TableCursor.Open(source, D, s5, pages, 1, out _)!)
        {
            Assert.Equal(IndexRefusal.None, rs5.SetIndex("PK_S5"));
            Assert.Equal(MoveOutcome.Moved, rs5.MoveFirst());
            Assert.Equal([0f, 20f, 40f, 60f, 80f], WalkPercentPositions(rs5));
            Assert.Equal(IndexRefusal.None, rs5.Seek(SeekOperator.Equal, [KeyI4(3)], out bool found));
            Assert.True(found);
            using var f5 = new EditFrame(s5Ctx, rs5, ws);
            Assert.True(f5.Delete().Succeeded);
            Assert.Equal(25f, PctOf(rs5));
            Assert.Equal(MoveOutcome.Moved, rs5.MoveNext());
            Assert.Equal(5L, IdOf(rs5, s5));
            Assert.Equal(50f, PctOf(rs5));
        }

        // S5b (5 rows): Delete(3) WITHOUT calling PercentPosition() -> MoveNext lands on immediate successor ID=4 (calls 133-141).
        (TableDefinition s5b, TableEditContext s5bCtx) = fixture.Table("S5b")!.Value;
        using (TableCursor rs5b = TableCursor.Open(source, D, s5b, pages, 1, out _)!)
        {
            Assert.Equal(IndexRefusal.None, rs5b.SetIndex("PK_S5b"));
            Assert.Equal(IndexRefusal.None, rs5b.Seek(SeekOperator.Equal, [KeyI4(3)], out bool found));
            Assert.True(found);
            using var f5b = new EditFrame(s5bCtx, rs5b, ws);
            Assert.True(f5b.Delete().Succeeded);
            Assert.Equal(MoveOutcome.Moved, rs5b.MoveNext());
            Assert.Equal(4L, IdOf(rs5b, s5b));
            Assert.Equal(25f, PctOf(rs5b));
        }

        // S6 (6 rows): PK_S6 steps 0, 0, 33.333332, 33.333332, 66.666664, 66.666664; Delete(3) + Pct(40f) -> MoveNext lands on ID=5 (calls 153-165).
        (TableDefinition s6, TableEditContext s6Ctx) = fixture.Table("S6")!.Value;
        using (TableCursor rs6 = TableCursor.Open(source, D, s6, pages, 1, out _)!)
        {
            Assert.Equal(IndexRefusal.None, rs6.SetIndex("PK_S6"));
            Assert.Equal(MoveOutcome.Moved, rs6.MoveFirst());
            Assert.Equal([0f, 0f, 33.333332f, 33.333332f, 66.666664f, 66.666664f], WalkPercentPositions(rs6));
            Assert.Equal(IndexRefusal.None, rs6.Seek(SeekOperator.Equal, [KeyI4(3)], out bool found));
            Assert.True(found);
            using var f6 = new EditFrame(s6Ctx, rs6, ws);
            Assert.True(f6.Delete().Succeeded);
            Assert.Equal(40f, PctOf(rs6));
            Assert.Equal(MoveOutcome.Moved, rs6.MoveNext());
            Assert.Equal(5L, IdOf(rs6, s6));
            Assert.Equal(60f, PctOf(rs6));
        }

        // S8 (8 rows): PK_S8 steps 0, 0, 12.5, 25, 37.5, 50, 62.5, 75; Delete(4) + Pct(42.857143f) -> MoveNext lands on ID=6 (calls 177-189).
        (TableDefinition s8, TableEditContext s8Ctx) = fixture.Table("S8")!.Value;
        using (TableCursor rs8 = TableCursor.Open(source, D, s8, pages, 1, out _)!)
        {
            Assert.Equal(IndexRefusal.None, rs8.SetIndex("PK_S8"));
            Assert.Equal(MoveOutcome.Moved, rs8.MoveFirst());
            Assert.Equal([0f, 0f, 12.5f, 25f, 37.5f, 50f, 62.5f, 75f], WalkPercentPositions(rs8));
            Assert.Equal(IndexRefusal.None, rs8.Seek(SeekOperator.Equal, [KeyI4(4)], out bool found));
            Assert.True(found);
            using var f8 = new EditFrame(s8Ctx, rs8, ws);
            Assert.True(f8.Delete().Succeeded);
            Assert.Equal(42.857143f, PctOf(rs8));
            Assert.Equal(MoveOutcome.Moved, rs8.MoveNext());
            Assert.Equal(6L, IdOf(rs8, s8));
            Assert.Equal(57.142857f, PctOf(rs8));
        }

        // S10 (10 rows): PK_S10 steps 0, 0, 20, 20, 40, 40, 60, 60, 80, 80; Delete(5) + Pct(44.444443f) -> MoveNext lands on ID=7 (calls 201-213).
        (TableDefinition s10, TableEditContext s10Ctx) = fixture.Table("S10")!.Value;
        using (TableCursor rs10 = TableCursor.Open(source, D, s10, pages, 1, out _)!)
        {
            Assert.Equal(IndexRefusal.None, rs10.SetIndex("PK_S10"));
            Assert.Equal(MoveOutcome.Moved, rs10.MoveFirst());
            Assert.Equal([0f, 0f, 20f, 20f, 40f, 40f, 60f, 60f, 80f, 80f], WalkPercentPositions(rs10));
            Assert.Equal(IndexRefusal.None, rs10.Seek(SeekOperator.Equal, [KeyI4(5)], out bool found));
            Assert.True(found);
            using var f10 = new EditFrame(s10Ctx, rs10, ws);
            Assert.True(f10.Delete().Succeeded);
            Assert.Equal(44.444443f, PctOf(rs10));
            Assert.Equal(MoveOutcome.Moved, rs10.MoveNext());
            Assert.Equal(7L, IdOf(rs10, s10));
            Assert.Equal(55.555557f, PctOf(rs10));
        }
    }

    private static List<float> WalkPercentPositions(TableCursor c)
    {
        var list = new List<float>();
        while (!c.Eof)
        {
            list.Add(PctOf(c));
            c.MoveNext();
        }
        return list;
    }

    // ---- 2. Outer Rollback after inner Rollback on non-AutoNumber tables (6f38ad30ea.a1 pgr0 -> pgr1) ----

    [Fact]
    public void R_q65_outer_rollback_after_inner_rollback_on_non_auto_tables_and_close_commit()
    {
        byte[] pgr0 = SchemaWriterTests.ReadKeptHandle(R65PctQuestion, "pgr0", R65Card);
        byte[] pgr1 = SchemaWriterTests.ReadKeptHandle(R65PctQuestion, "pgr1", R65Card);

        using var fixture = new ReplayFixture(pgr0);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        var source = new PageSource(fixture.Cache, ws);
        ulong pages = fixture.Image.PageCount;

        // TNonAuto (5 rows): outer BeginTrans -> AddNew(9000) -> inner BeginTrans -> AddNew(9001) -> inner Rollback -> outer Rollback (calls 248-274).
        (TableDefinition tna, TableEditContext tnaCtx) = fixture.Table("TNonAuto")!.Value;
        using (PopulationCursor dna = PopulationCursor.Open(source, D, tna, pages, forwardOnly: false, out _)!)
        using (var frame = new EditFrame(tnaCtx, dna, ws))
        {
            Assert.Null(ws.BeginTrans());
            frame.AddNew();
            Assert.True(frame.Assign(tna.Columns.Single(c => c.Name == "ID"), I4(9000)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            Assert.Null(ws.BeginTrans());
            frame.AddNew();
            Assert.True(frame.Assign(tna.Columns.Single(c => c.Name == "ID"), I4(9001)).Succeeded);
            Assert.True(frame.Update().Succeeded);
            Assert.Equal(7, dna.RecordCount);

            ResolutionOutcome innerRb = ws.Rollback();
            Assert.True(innerRb.Succeeded);
            Assert.Equal(6, dna.RecordCount);
            Assert.Equal(0, dna.Ordinal);
            Assert.False(dna.Bof);
            Assert.False(dna.Eof);
            Assert.Equal(1L, IdOf(dna, tna));

            ResolutionOutcome outerRb = ws.Rollback();
            Assert.True(outerRb.Succeeded);
            Assert.Equal(1, dna.RecordCount);
            Assert.Equal(0, dna.Ordinal);
            Assert.Equal(MoveOutcome.Moved, dna.MoveFirst());
            Assert.Equal(1L, IdOf(dna, tna));
        }

        // TBigNonAuto (550 rows): outer BeginTrans -> inner BeginTrans -> AddNew(9001) -> MoveNext -> 551 -> inner Rollback -> outer Rollback -> MoveLast (calls 275-301).
        (TableDefinition tbig, TableEditContext tbigCtx) = fixture.Table("TBigNonAuto")!.Value;
        using (PopulationCursor dbig = PopulationCursor.Open(source, D, tbig, pages, forwardOnly: false, out _)!)
        using (var bigFrame = new EditFrame(tbigCtx, dbig, ws))
        {
            Assert.Null(ws.BeginTrans());
            Assert.Null(ws.BeginTrans());
            bigFrame.AddNew();
            Assert.True(bigFrame.Assign(tbig.Columns.Single(c => c.Name == "ID"), I4(9001)).Succeeded);
            Assert.True(bigFrame.Update().Succeeded);
            Assert.Equal(MoveOutcome.Moved, dbig.MoveNext());
            Assert.Equal(551, dbig.RecordCount);

            Assert.True(ws.Rollback().Succeeded);
            Assert.Equal(1, dbig.RecordCount);
            Assert.Null(dbig.Ordinal);
            Assert.False(dbig.Bof);
            Assert.False(dbig.Eof);

            Assert.True(ws.Rollback().Succeeded);
            Assert.Equal(1, dbig.RecordCount);
            Assert.Null(dbig.Ordinal);
            Assert.Equal(MoveOutcome.Moved, dbig.MoveLast());
            Assert.Equal(1, dbig.RecordCount);
            Assert.Equal(1L, IdOf(dbig, tbig));
        }

        // Explicit refusal check: outer Rollback after inner Rollback on non-AutoNumber table with schema changes refuses as NotModelled.Edit.Publication.
        using (var exclFixture = new ReplayFixture(pgr0))
        using (var exclWs = new TransactionCoordinator(new LockerId(1)) { Publisher = exclFixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero })
        {
            var exclCat = CatalogBootstrap.Open(exclFixture.Cache, D, exclFixture.Image.PageCount, out _, readProperties: true)!;
            var sw = new SchemaWriter(exclFixture.Cache, D, exclCat, exclFixture.Image.PageCount, NewDatabaseRequest.GeneralSort);
            Assert.Null(exclWs.BeginTrans());
            Assert.True(sw.CreateTable(exclWs, new CreateTableRequest("TExtra", [new NewField("X", NewFieldType.Long)], SchemaRoute.Dao), 0, 0).Succeeded);
            Assert.Null(exclWs.BeginTrans());
            (TableDefinition tnaExcl, TableEditContext tnaExclCtx) = exclFixture.Table("TNonAuto")!.Value;
            using PopulationCursor cExcl = PopulationCursor.Open(new PageSource(exclFixture.Cache, exclWs), D, tnaExcl, exclFixture.Image.PageCount, forwardOnly: false, out _)!;
            using var fExcl = new EditFrame(tnaExclCtx, cExcl, exclWs);
            fExcl.AddNew();
            Assert.True(fExcl.Assign(tnaExcl.Columns.Single(c => c.Name == "ID"), I4(9002)).Succeeded);
            Assert.True(fExcl.Update().Succeeded);
            Assert.True(exclWs.Rollback().Succeeded); // inner
            ResolutionOutcome refusedOuter = exclWs.Rollback();
            Assert.Equal(MutationOpen.Publication, refusedOuter.Open);
        }

        // Database close publishes the +2 0xE02 commits and TableDef counts matching pgr1.
        Assert.True(ws.NeedsCloseCommit(fixture.Cache));
        Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(fixture.Cache).Open);
        byte[] snap = fixture.Image.Snapshot();
        Assert.Equal(pgr1[D.Header.CommitCounter.Offset], snap[D.Header.CommitCounter.Offset]);
        TableDefinition pgr1Tna = TableDefDecoder.Decode(TableDefSegmentView.Open(tna.FirstPage, p => pgr1.AsSpan((int)p * D.PageSize, D.PageSize).ToArray(), D, 8, out _)!, tna.FirstPage, D, out _)!;
        TableDefinition snapTna = TableDefDecoder.Decode(TableDefSegmentView.Open(tna.FirstPage, p => snap.AsSpan((int)p * D.PageSize, D.PageSize).ToArray(), D, 8, out _)!, tna.FirstPage, D, out _)!;
        Assert.Equal(pgr1Tna.RowCount, snapTna.RowCount);
        Assert.Equal(pgr1Tna.PhysicalIndexes[0].UniqueEntryCount, snapTna.PhysicalIndexes[0].UniqueEntryCount);
    }

    // ---- 3. Memo DefaultValue storage prerequisites (6f38ad30ea.a1 pgm0 MDef) ----

    [Fact]
    public void R_q65_memo_default_value_storage_prerequisites_match_oracle_pgm0()
    {
        byte[] pgm0 = SchemaWriterTests.ReadKeptHandle(R65PctQuestion, "pgm0", R65Card);
        using var fPgm0 = new MemoryDatabaseFile(pgm0, D.PageSize);
        var cPgm0 = new PageCache(fPgm0, fPgm0.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cPgm0, D, fPgm0.PageCount, out CatalogFailure? fail, readProperties: true)!;
        Assert.Null(fail);
        CatalogEntry mdef = cat.LocalTables(D).Single(e => e.Name == "MDef");
        PropertyBlob blob = PropertyBlob.Read(mdef.Properties!, out _)!;

        foreach ((string colName, string expectedExpr) in new[]
        {
            ("MDate", "Date()"),
            ("MNow", "Now()"),
            ("MTime", "Time()"),
            ("MRnd", "Rnd()"),
            ("DDate", "Date()"),
            ("TNow", "Now()"),
        })
        {
            PropertyMap colMap = blob.Map(PropertySectionKind.ColumnValues, colName)!;
            StoredProperty defProp = colMap.Properties.Single(p => p.Name == "DefaultValue");
            Assert.Equal(expectedExpr, PropertyBlob.Decode(defProp).Text);
        }

        // Also verify SchemaWriter.Create (exclusive DAO TableDefs.Append prerequisite) admits MDef with Memo DefaultValues.
        byte[] header0 = HeaderMask.Decode(pgm0.AsSpan(0, D.PageSize), D);
        ulong ts = BinaryPrimitives.ReadUInt64LittleEndian(header0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
        using var target = new MemTarget(pgm0, exclusive: true);
        CatalogSnapshot cat2 = CatalogBootstrap.Open(target.Cache, D, target.File.PageCount, out _, readProperties: true)!;
        var sw = new SchemaWriter(target.Cache, D, cat2, target.File.PageCount, NewDatabaseRequest.GeneralSort);
        SchemaOutcome createOut = sw.CreateTable(
            target.Ws,
            new CreateTableRequest(
                "MDef2",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("MDate", NewFieldType.Memo, DefaultValue: "Date()"),
                    new NewField("MNow", NewFieldType.Memo, DefaultValue: "Now()"),
                    new NewField("MTime", NewFieldType.Memo, DefaultValue: "Time()"),
                    new NewField("MRnd", NewFieldType.Memo, DefaultValue: "Rnd()"),
                    new NewField("DDate", NewFieldType.DateTime, DefaultValue: "Date()"),
                    new NewField("TNow", NewFieldType.Text, Size: 50, DefaultValue: "Now()"),
                ],
                SchemaRoute.Dao),
            ts,
            ts);
        Assert.True(createOut.Succeeded, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
    }

    // ---- 4. CounterWrite (DX1): 3022 unique-index failure consumes Counter ticket (e3b7830578.a1 pgc1 -> pgc2, pgmc) ----

    [Fact]
    public void R_q65_counter_write_dx1_3022_failure_consumes_ticket_and_autocommit_publishes()
    {
        // pgmc already ran in ACE (Jet 4 MDB): verify post-3022 rows [1, 2, 4] and Counter=4.
        byte[] pgmc = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgmc", R65Card);
        using (var fMdb = new ReplayFixture(pgmc))
        {
            (TableDefinition dxMdb, _) = fMdb.Table("DX1")!.Value;
            Assert.Equal(4u, dxMdb.AutoNumber);
            using var curMdb = TableCursor.Open(fMdb.Cache, D, dxMdb, fMdb.Image.PageCount, 1, out _)!;
            var idsMdb = new List<long>();
            ColumnDescriptor sColMdb = dxMdb.Columns.Single(c => c.Name == "S");
            while (!curMdb.Eof)
            {
                idsMdb.Add(curMdb.Read(sColMdb).Value.Integer);
                curMdb.MoveNext();
            }
            Assert.Equal([1L, 2L, 4L], idsMdb);
        }

        // ACCDB replay from pgc1 + IX -> pgc2 (remember ACE kept IX un-flushed in memory at pgc1 open):
        byte[] pgc1 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgc1", R65Card);
        byte[] pgc2 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgc2", R65Card);
        byte[] pgc1WithIx;
        using (var ixPrep = new MemTarget(pgc1, exclusive: false))
        {
            CatalogSnapshot ixCat = CatalogBootstrap.Open(ixPrep.Cache, D, ixPrep.File.PageCount, out _, readProperties: true)!;
            var swIx = new SchemaWriter(ixPrep.Cache, D, ixCat, ixPrep.File.PageCount, NewDatabaseRequest.GeneralSort);
            SchemaOutcome ixOut = swIx.CreateIndex(
                ixPrep.Ws,
                new CreateIndexRequest("DX1", new NewIndex("IX", ["K", "N"], PrimaryKey: false, Unique: true, IgnoreNull: true), SchemaRoute.Dao),
                0);
            Assert.True(ixOut.Succeeded, ixOut.Refused?.NotWritten ?? ixOut.Accepted.Detail);
            if (ixPrep.Ws.NeedsCloseCommit(ixPrep.Cache))
            {
                Assert.Equal(MutationOpen.None, ixPrep.Ws.PublishCloseCommit(ixPrep.Cache).Open);
            }
            pgc1WithIx = ixPrep.File.Snapshot();
        }
        using var fixture = new ReplayFixture(pgc1WithIx);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        (TableDefinition dx1, TableEditContext ctx) = fixture.Table("DX1")!.Value;
        ColumnDescriptor sCol = dx1.Columns.Single(c => c.Name == "S");
        ColumnDescriptor kCol = dx1.Columns.Single(c => c.Name == "K");
        ColumnDescriptor nCol = dx1.Columns.Single(c => c.Name == "N");
        using var cur = TableCursor.Open(new PageSource(fixture.Cache, ws), D, dx1, fixture.Image.PageCount, 1, out _)!;
        using var frame = new EditFrame(ctx, cur, ws);

        // Insert 1: (Null, Null) -> S = 1
        frame.AddNew();
        Assert.True(frame.Update().Succeeded);
        // Insert 2: ('a', 1) -> S = 2
        frame.AddNew();
        Assert.True(frame.AssignNative(kCol, new NativeValue(NativeKind.Text) { Text = "a" }).Succeeded);
        Assert.True(frame.Assign(nCol, I4(1)).Succeeded);
        Assert.True(frame.Update().Succeeded);

        // Insert 3 (autocommit): ('a', 1) fails 3022 unique index IX, consuming Counter ticket 3!
        frame.AddNew();
        Assert.True(frame.AssignNative(kCol, new NativeValue(NativeKind.Text) { Text = "a" }).Succeeded);
        Assert.True(frame.Assign(nCol, I4(1)).Succeeded);
        UpdateOutcome dup = frame.Update();
        Assert.False(dup.Succeeded);
        Assert.Equal(MutationError.Duplicate, dup.Error!.Value.Number);
        frame.CancelUpdate();

        // Insert 4: ('b', 2) gets S = 4!
        frame.AddNew();
        Assert.True(frame.AssignNative(kCol, new NativeValue(NativeKind.Text) { Text = "b" }).Succeeded);
        Assert.True(frame.Assign(nCol, I4(2)).Succeeded);
        Assert.True(frame.Update().Succeeded);

        using var readCur = TableCursor.Open(fixture.Cache, D, dx1, fixture.Image.PageCount, 1, out _)!;
        var sValues = new List<long>();
        while (!readCur.Eof)
        {
            sValues.Add(readCur.Read(sCol).Value.Integer);
            readCur.MoveNext();
        }
        Assert.Equal([1L, 2L, 4L], sValues);

        TableDefinition acePgc2Dx1 = TableDefDecoder.Decode(
            TableDefSegmentView.Open(dx1.FirstPage, p => pgc2.AsSpan((int)p * D.PageSize, D.PageSize).ToArray(), D, 8, out _)!,
            dx1.FirstPage,
            D,
            out _)!;
        byte[] snap = fixture.Image.Snapshot();
        TableDefinition replayDx1 = TableDefDecoder.Decode(
            TableDefSegmentView.Open(dx1.FirstPage, p => snap.AsSpan((int)p * D.PageSize, D.PageSize).ToArray(), D, 8, out _)!,
            dx1.FirstPage,
            D,
            out _)!;
        Assert.Equal(acePgc2Dx1.AutoNumber, replayDx1.AutoNumber);
        Assert.Equal(acePgc2Dx1.RowCount, replayDx1.RowCount);
    }

    // ---- 5. Delete 650ms burst boundary & 0xE02 counter (e3b7830578.a1 pgbd0 -> pgbd4) ----

    [Fact]
    public void R_q65_delete_650ms_burst_boundary_flushes_and_increments_commit_counter()
    {
        byte[] pgbd0 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgbd0", R65Card);
        byte[] pgbd1 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgbd1", R65Card);
        byte[] pgbd2 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgbd2", R65Card);
        byte[] pgbd4 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgbd4", R65Card);

        TimeSpan now = TimeSpan.Zero;
        using var fixture = new ReplayFixture(pgbd0);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = () => now };
        (TableDefinition td, TableEditContext ctx) = fixture.Table("TD")!.Value;
        using var cur = TableCursor.Open(new PageSource(fixture.Cache, ws), D, td, fixture.Image.PageCount, 1, out _)!;
        Assert.Equal(IndexRefusal.None, cur.SetIndex("PK_TD"));
        using var frame = new EditFrame(ctx, cur, ws);

        // Delete 1 at t=0 starts first burst (+1 on 0xE02); Delete 2 at t=101 ms joins active burst (+0).
        int baseCounter = pgbd0[D.Header.CommitCounter.Offset];
        Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [KeyI4(1)], out bool f1));
        Assert.True(f1);
        Assert.True(frame.Delete().Succeeded);
        Assert.Equal(baseCounter + 1, fixture.Image.Snapshot()[D.Header.CommitCounter.Offset]);
        now = TimeSpan.FromMilliseconds(101);
        Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [KeyI4(2)], out bool f2));
        Assert.True(f2);
        Assert.True(frame.Delete().Succeeded);
        Assert.Equal(baseCounter + 1, fixture.Image.Snapshot()[D.Header.CommitCounter.Offset]);

        // Gap 650 ms (t=751 ms): Delete starts a new write-behind burst at >= 650 ms (ObservedDeleteNewBurstMin) instead
        // of failing CommitBurstGap [500 ms, 1000 ms), incrementing 0xE02 (unlike pgbd1/pgbd2 where ACE held flush in memory).
        now = TimeSpan.FromMilliseconds(101 + 650);
        Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [KeyI4(3)], out bool f3));
        Assert.True(f3);
        Assert.True(frame.Delete().Succeeded);
        Assert.Equal(baseCounter + 2, fixture.Image.Snapshot()[D.Header.CommitCounter.Offset]);

        // Gap 1200 ms starts the third burst (+1 -> +3). Also confirm pgbd1..pgbd4 oracle header progression (0,0,1,1,2).
        now = TimeSpan.FromMilliseconds(101 + 650 + 1200);
        Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [KeyI4(4)], out bool f4));
        Assert.True(f4);
        Assert.True(frame.Delete().Succeeded);
        Assert.Equal(baseCounter + 3, fixture.Image.Snapshot()[D.Header.CommitCounter.Offset]);
        Assert.Equal(0, pgbd1[D.Header.CommitCounter.Offset]);
        Assert.Equal(1, pgbd2[D.Header.CommitCounter.Offset]);
        Assert.Equal(2, pgbd4[D.Header.CommitCounter.Offset]);
    }

    // ---- 6. UnpublishedRows Snapshot overlay + 3799 stale ValidationRule MissingField (e3b7830578.a1) ----

    [Fact]
    public void R_q65_unpublished_rows_snapshot_overlay_and_3799_stale_validation_rule()
    {
        byte[] pgu0 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgu0", R65Card);
        using (var fixture = new ReplayFixture(pgu0))
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero })
        {
            var source = new PageSource(fixture.Cache, ws);
            (TableDefinition t, TableEditContext ctx) = fixture.Table("T")!.Value;
            ColumnDescriptor nCol = t.Columns.Single(c => c.Name == "N");
            using TableCursor writer = TableCursor.Open(source, D, t, fixture.Image.PageCount, 1, out _)!;
            using var frame = new EditFrame(ctx, writer, ws);

            Assert.Null(ws.BeginTrans());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(nCol, I4(77)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            // Snapshot opened in-txn sees 77 and retains 77 across Rollback while committed T reverts to 10 (calls 150-198).
            using PopulationCursor snap = PopulationCursor.Open(source, D, t, fixture.Image.PageCount, forwardOnly: false, out _, snapshot: true)!;
            Assert.Equal(77L, snap.Read(nCol).Value.Integer);
            Assert.True(ws.Rollback().Succeeded);
            Assert.Equal(77L, snap.Read(nCol).Value.Integer);
            Assert.Equal(10L, writer.Read(nCol).Value.Integer);
        }

        // Stale table ValidationRule referencing renamed field Qty -> Qty2 (pgrr1) returns 3799 MissingField.
        byte[] pgrr1 = SchemaWriterTests.ReadKeptHandle(R65EditQuestion, "pgrr1", R65Card);
        using (var ruleFixture = new ReplayFixture(pgrr1))
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = ruleFixture, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero })
        {
            (TableDefinition tp, _) = ruleFixture.Table("TP")!.Value;
            byte[] propBytes = PropertyBlob.Encode([
                new PropertyMap(PropertySectionKind.ObjectValues, "", [
                    new StoredProperty("ValidationRule", 0x01, NativeTypes.Memo, Encoding.Unicode.GetBytes("[Qty] < 1000\0")),
                    new StoredProperty("ValidationText", 0x01, NativeTypes.Memo, Encoding.Unicode.GetBytes("bad row\0")),
                ]),
            ]);
            PropertyBlob? ruleBlob = PropertyBlob.Read(propBytes, out _);
            MutationSemantics sem = MutationSemantics.Compile(
                tp.FirstPage.ToString(System.Globalization.CultureInfo.InvariantCulture),
                tp,
                ruleBlob,
                new StaleQtyRuleBinder(),
                D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(ruleFixture.Cache, D, tp, ruleFixture.Image.PageCount), 1033, false, new TableFootprints(ruleFixture.Cache, D, tp, ruleFixture.Image.PageCount));
            using var cur = TableCursor.Open(new PageSource(ruleFixture.Cache, ws), D, tp, ruleFixture.Image.PageCount, 1, out _)!;
            using var frame = new EditFrame(ctx, cur, ws);

            frame.AddNew();
            Assert.True(frame.AssignNative(tp.Columns.Single(c => c.Name == "Req"), new NativeValue(NativeKind.Text) { Text = "r" }).Succeeded);
            Assert.True(frame.Assign(tp.Columns.Single(c => c.Name == "Qty2"), I4(5)).Succeeded);
            UpdateOutcome outcome = frame.Update();
            Assert.False(outcome.Succeeded);
            Assert.Equal(MutationError.MissingField, outcome.Error!.Value.Number);
            Assert.Equal("Qty", outcome.Error.Value.Argument);
            Assert.Equal("Could not find field 'Qty'.", outcome.Error.Value.Describe());
        }
    }

    private sealed class MemTarget : IPublicationTarget, IDisposable
    {
        private readonly bool _exclusive;

        public MemTarget(byte[] bytes, bool exclusive)
        {
            _exclusive = exclusive;
            File = new MemoryDatabaseFile(bytes, D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Ws = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Scheduler = new CountingScheduler(), Clock = static () => TimeSpan.Zero };
        }

        public bool IsExclusiveSession(PageCache cache) => _exclusive;

        public MemoryDatabaseFile File { get; }

        public PageCache Cache { get; }

        public TransactionCoordinator Ws { get; }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public void Dispose()
        {
            Ws.Dispose();
            File.Dispose();
        }
    }

    private sealed class StaleQtyRuleBinder : IMutationRuleBinder
    {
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
            notAdmitted = "missing field";
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted, out string? missingField)
        {
            notAdmitted = "Could not find field 'Qty'.";
            missingField = "Qty";
            return null;
        }
    }
}
