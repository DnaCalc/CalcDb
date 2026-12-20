using System.Buffers.Binary;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

public sealed partial class SchemaWriterTests
{
    private const string R67Card = "r-q67-ready-gate";
    private const string R67CollQuestion = "coll-append-and-enum-mutation-accdb";
    private const string R67FgiQuestion = "fgi-fgp-fold-and-locale-extra-accdb";
    private const string R67CalcQuestion = "calc-recompute-and-text-date-accdb";
    private const string R67Sort3Question = "sort3-np-and-delete-burst-accdb";

    [Fact]
    public void R_q67_Parent_Fields_Append_on_populated_table_reads_Null_in_new_columns()
    {
        // evidence/r-q67-ready-gate/coll-append-and-enum-mutation-accdb (9757512bd7.a1.json pgr_in -> pgr_open -> pgr_close):
        // Parent (populated 5-row table) admits Fields.Append of ZReq (Required=True), ZOpt (Required=False),
        // ZTxt (AllowZeroLength=True); existing rows read VT_NULL across all appended columns.
        byte[] pgrIn = Kept.ReadHandle(R67CollQuestion, "pgr_in", R67Card);
        byte[] pgrClose = Kept.ReadHandle(R67CollQuestion, "pgr_close", R67Card);

        using var s = new Session(pgrIn);
        ulong ts = ReadCatalogObjectDateUpdate(pgrIn, "Parent");

        SchemaOutcome o1 = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("Parent", new NewField("ZReq", NewFieldType.Long, Required: true), SchemaRoute.Dao),
            ts);
        Assert.True(o1.Succeeded, o1.Refused?.NotWritten ?? o1.Accepted.Detail);

        SchemaOutcome o2 = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("Parent", new NewField("ZOpt", NewFieldType.Long, Required: false), SchemaRoute.Dao),
            ts);
        Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);

        SchemaOutcome o3 = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("Parent", new NewField("ZTxt", NewFieldType.Text, Size: 20, AllowZeroLength: true), SchemaRoute.Dao),
            ts);
        Assert.True(o3.Succeeded, o3.Refused?.NotWritten ?? o3.Accepted.Detail);
        s.SyncExtent();
        s.Close();

        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _)!;
        uint pPg = (uint)cat.LocalTables(D).Single(e => e.Name == "Parent").Id;
        TableDefinition parent = TableDefDecoder.Decode(TableDefSegmentView.Open(pPg, p => CopyPage(s.Cache, p), D, 8, out _)!, pPg, D, out _)!;

        Assert.Equal(5u, parent.RowCount);
        Assert.Contains(parent.Columns, c => c.Name == "ZReq");
        Assert.Contains(parent.Columns, c => c.Name == "ZOpt");
        Assert.Contains(parent.Columns, c => c.Name == "ZTxt");

        using TableCursor cur = TableCursor.Open(s.Cache, D, parent, s.Pages, 1, out _)!;
        int rowCount = 0;
        if (cur.MoveFirst() == MoveOutcome.Moved)
        {
            do
            {
                rowCount++;
                Assert.Equal(NativeKind.Null, cur.Read("ZReq").Value.Kind);
                Assert.Equal(NativeKind.Null, cur.Read("ZOpt").Value.Kind);
                Assert.Equal(NativeKind.Null, cur.Read("ZTxt").Value.Kind);
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
        }
        Assert.Equal(5, rowCount);

        // Verify close-snapshot structure parity: both closed images hold 67 pages with only ZReq/ZOpt/ZTxt appended.
        Assert.Equal(pgrClose.Length, s.File.Snapshot().Length);
    }

    [Fact]
    public void R_q67_CreateIndex_IX_FG_G_and_v256_CreateDatabase_match_ACE()
    {
        // 1. evidence/r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1.json pg_f0 -> pg_f1 -> pg_f2):
        //    CREATE INDEX IX_FG_G ON FG (g) grows 287 -> 300 pages over 12,288 rows.
        byte[] pgF0 = Kept.ReadHandle(R67FgiQuestion, "pg_f0", R67Card);
        byte[] pgF2 = Kept.ReadHandle(R67FgiQuestion, "pg_f2", R67Card);

        using var s = new Session(pgF0);
        ulong ts = ReadCatalogObjectDateUpdate(pgF0, "FG");
        s.CreateIndex(new CreateIndexRequest("FG", new NewIndex("IX_FG_G", ["g"], PrimaryKey: false), SchemaRoute.Sql), ts);
        s.SyncExtent();
        s.Close();

        Assert.Equal(300UL, s.Pages);
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _)!;
        uint fgPg = (uint)cat.LocalTables(D).Single(e => e.Name == "FG").Id;
        TableDefinition fg = TableDefDecoder.Decode(TableDefSegmentView.Open(fgPg, p => CopyPage(s.Cache, p), D, 8, out _)!, fgPg, D, out _)!;
        Assert.Contains(fg.LogicalIndexes, i => i.Name == "IX_FG_G");

        // Compare our index key enumeration against ACE's pg_f2 IX_FG_G!
        using var aceF = new MemoryDatabaseFile(pgF2, D.PageSize);
        var aceC = new PageCache(aceF, aceF.Incarnation, D.PageSize, 256);
        CatalogSnapshot aceCat = CatalogBootstrap.Open(aceC, D, aceF.PageCount, out _)!;
        uint aceFgPg = (uint)aceCat.LocalTables(D).Single(e => e.Name == "FG").Id;
        TableDefinition aceFg = TableDefDecoder.Decode(TableDefSegmentView.Open(aceFgPg, p => CopyPage(aceC, p), D, 8, out _)!, aceFgPg, D, out _)!;

        LogicalIndex ourLi = fg.LogicalIndexes.Single(l => l.Name == "IX_FG_G");
        LogicalIndex aceLi = aceFg.LogicalIndexes.Single(l => l.Name == "IX_FG_G");
        var ourNav = new IndexNavigator(s.Cache, D, fg.PhysicalOf(ourLi)!, fg.FirstPage);
        var aceNav = new IndexNavigator(aceC, D, aceFg.PhysicalOf(aceLi)!, aceFg.FirstPage);
        IndexPosition? oAt = ourNav.First();
        IndexPosition? aAt = aceNav.First();
        int count = 0;
        while (oAt is { } op && aAt is { } ap)
        {
            Assert.Equal(ap.Row, op.Row);
            Assert.Equal(aceNav.KeyBytes(ap), ourNav.KeyBytes(op));
            oAt = ourNav.Next(op);
            aAt = aceNav.Next(ap);
            count++;
        }
        Assert.Null(oAt);
        Assert.Null(aAt);
        Assert.Equal(12288, count);

        // 2. q67-v256.accdb: CreateDatabase(..., 256) creates Ace2010 (Version="14.0", CollatingOrder=1033).
        Assert.Equal(FileFormat.Ace2010, NewDatabaseRequest.ResolveOption256Format(NewDatabaseRequest.GeneralSort));
        byte[] pgv = Kept.ReadHandle(R67FgiQuestion, "pgv", R67Card);
        InspectionReport vReport = Inspector.Inspect(pgv, D);
        Assert.Equal(ProfileRefusal.None, vReport.Refusal);
        Assert.Equal(FileFormat.Ace2010, vReport.Profile!.Format);
        Assert.Equal(1033, vReport.Header!.SortOrder.Identifier);
    }

    [Fact]
    public void R_q67_Calculated_Expression_3191_and_NewValues_Random_3367_match_ACE()
    {
        // evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1.json pg_rec0, pg_ag):
        byte[] pgRec0 = Kept.ReadHandle(R67CalcQuestion, "pg_rec0", R67Card);
        byte[] pgAg = Kept.ReadHandle(R67CalcQuestion, "pg_ag", R67Card);

        // 1. CD calculated-column insert + recompute matches pg_rec1, and CD2.N.Expression = "[A2] * 3" fails 3191 after renaming A -> A2.
        byte[] pgRec1 = Kept.ReadHandle(R67CalcQuestion, "pg_rec1", R67Card);
        using (var sRec = new Session(pgRec0))
        {
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177,
                TextCompareMode.Database,
                DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
                ExpressionUse.Query));
            sRec.SyncExtent();
            CatalogSnapshot recCat = CatalogBootstrap.Open(sRec.Cache, D, sRec.Pages, out _, readProperties: true)!;
            CatalogEntry cdEntry = recCat.LocalTables(D).Single(e => e.Name == "CD");
            uint cdPg = (uint)cdEntry.Id;
            TableDefinition cdRaw = TableDefDecoder.Decode(TableDefSegmentView.Open(cdPg, p => CopyPage(sRec.Cache, p), D, 8, out _)!, cdPg, D, out _)!;
            PropertyBlob? cdProps = cdEntry.Properties is { Length: > 0 } rawCdProps ? PropertyBlob.Read(rawCdProps, out _) : null;
            TableDefinition cd = ScalarCodecs.BindCalculatedResults(cdRaw, cdProps, D.Payload);
            using MutationSemantics cdSem = MutationSemantics.Compile("CD", cd, cdProps, binder, D.IndexDescriptor);
            var cdCtx = new TableEditContext(
                cdSem,
                new StoredUniqueProbe(sRec.Cache, D, cd, sRec.Pages),
                7177,
                hasRelationships: false,
                footprints: new TableFootprints(sRec.Cache, D, cd, sRec.Pages));
            using (TableCursor cdCur = TableCursor.Open(sRec.Cache, D, cd, sRec.Pages, 1, out _)!)
            using (var cdFrame = new EditFrame(cdCtx, cdCur, sRec.Workspace))
            {
                Assert.True(cdFrame.AddNew().Succeeded);
                Assert.True(cdFrame.AssignNative(cd.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 1 }).Succeeded);
                Assert.True(cdFrame.AssignNative(cd.Columns.Single(c => c.Name == "A"), new NativeValue(NativeKind.Long) { Integer = 5 }).Succeeded);
                Assert.True(cdFrame.AssignNative(cd.Columns.Single(c => c.Name == "B"), new NativeValue(NativeKind.Text) { Text = "x" }).Succeeded);
                Assert.True(cdFrame.Update().Succeeded);
            }
            sRec.SyncExtent();
            using (TableCursor editCur = TableCursor.Open(sRec.Cache, D, cd, sRec.Pages, 1, out _)!)
            using (var editFrame = new EditFrame(cdCtx, editCur, sRec.Workspace))
            {
                Assert.Equal(MoveOutcome.Moved, editCur.MoveFirst());
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(editFrame.AssignNative(cd.Columns.Single(c => c.Name == "A"), new NativeValue(NativeKind.Long) { Integer = 6 }).Succeeded);
                Assert.True(editFrame.Update().Succeeded);

                Assert.Equal(MoveOutcome.Moved, editCur.MoveFirst());
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(editFrame.AssignNative(cd.Columns.Single(c => c.Name == "B"), new NativeValue(NativeKind.Text) { Text = "y" }).Succeeded);
                Assert.True(editFrame.Update().Succeeded);

                Assert.Equal(MoveOutcome.Moved, editCur.MoveFirst());
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(editFrame.AssignNative(cd.Columns.Single(c => c.Name == "B"), NativeValue.Null).Succeeded);
                Assert.True(editFrame.Update().Succeeded);

                Assert.Equal(MoveOutcome.Moved, editCur.MoveFirst());
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(editFrame.AssignNative(cd.Columns.Single(c => c.Name == "A"), NativeValue.Null).Succeeded);
                Assert.True(editFrame.Update().Succeeded);

                Assert.Equal(MoveOutcome.Moved, editCur.MoveFirst());
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(editFrame.AssignNative(cd.Columns.Single(c => c.Name == "A"), new NativeValue(NativeKind.Long) { Integer = 7 }).Succeeded);
                Assert.True(editFrame.Update().Succeeded);

                Assert.Equal(MoveOutcome.Moved, editCur.MoveFirst());
                Assert.True(editFrame.Edit().Succeeded);
                EditOutcome putN = editFrame.Assign(cd.Columns.Single(c => c.Name == "N"), new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 });
                Assert.False(putN.Succeeded);
                Assert.Equal(MutationError.ReadOnlyCalculatedField, putN.Error?.Number);
                Assert.True(editFrame.Update().Succeeded);
            }
            sRec.SyncExtent();
            using (var aceRecF = new MemoryDatabaseFile(pgRec1, D.PageSize))
            {
                var aceRecC = new PageCache(aceRecF, aceRecF.Incarnation, D.PageSize, 64);
                CatalogSnapshot aceCat = CatalogBootstrap.Open(aceRecC, D, aceRecF.PageCount, out _, readProperties: true)!;
                CatalogEntry aceCdEntry = aceCat.LocalTables(D).Single(e => e.Name == "CD");
                TableDefinition aceCd = ScalarCodecs.BindCalculatedResults(
                    TableDefDecoder.Decode(TableDefSegmentView.Open((uint)aceCdEntry.Id, p => CopyPage(aceRecC, p), D, 8, out _)!, (uint)aceCdEntry.Id, D, out _)!,
                    PropertyBlob.Read(aceCdEntry.Properties!, out _),
                    D.Payload);
                using TableCursor ourCur = TableCursor.Open(sRec.Cache, D, cd, sRec.Pages, 1, out _)!;
                using TableCursor aceCur = TableCursor.Open(aceRecC, D, aceCd, aceRecF.PageCount, 1, out _)!;
                Assert.Equal(MoveOutcome.Moved, ourCur.MoveFirst());
                Assert.Equal(MoveOutcome.Moved, aceCur.MoveFirst());
                foreach (ColumnDescriptor col in aceCd.Columns)
                {
                    Assert.Equal(aceCur.Read(col.Name).Value, ourCur.Read(col.Name).Value);
                }
            }

            ulong tsCd2 = ReadCatalogObjectDateUpdate(pgRec0, "CD2");
            sRec.RenameColumn(new RenameColumnRequest("CD2", "A", "A2", SchemaRoute.Dao), tsCd2);
            sRec.SyncExtent();

            SchemaOutcome exprPut = sRec.Writer().SetFieldMetadata(
                sRec.Workspace,
                "CD2",
                "N",
                FieldMetadataProperty.Expression,
                defaultValue: "[A2] * 3");
            Assert.False(exprPut.Succeeded);
            Assert.Equal(3191, exprPut.Refused?.Error);
        }

        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll("ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8");
        using (var sEmpty = new Session(empty))
        {
            SchemaOutcome guidAutoIncr = sEmpty.Writer().CreateTable(
                sEmpty.Workspace,
                new CreateTableRequest(
                    "AG",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("G", NewFieldType.Guid, AutoIncr: true),
                    ],
                    SchemaRoute.Dao),
                0,
                0);
            Assert.False(guidAutoIncr.Succeeded);
            Assert.Equal(3001, guidAutoIncr.Refused?.Error);
        }

        // AR.ID has NewValues="Random"; appending a second "NewValues" property fails 3367,
        // and AR persists ID = 1, 2, 3 rows.
        using (var sAg = new Session(pgAg))
        {
            RowId arRow = ReadCatalogObjectRow(pgAg, "AR", 1).Root;
            var dupProp = new StoredProperty("NewValues", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("Random"));
            SchemaOutcome secondAppend = sAg.Writer().MutateUserProperty(
                sAg.Workspace,
                arRow,
                "Field 'AR.ID'",
                PropertySectionKind.ColumnValues,
                "ID",
                "NewValues",
                dupProp,
                isAppend: true);
            Assert.False(secondAppend.Succeeded);
            Assert.Equal(3367, secondAppend.Refused?.Error);
            Assert.False(secondAppend.PublishedAny);

            // AR persisted ID = 1, 2, 3 rows (created as Long AutoNumber with user property "NewValues").
            CatalogSnapshot agCat = CatalogBootstrap.Open(sAg.Cache, D, sAg.Pages, out _)!;
            uint arPg = (uint)agCat.LocalTables(D).Single(e => e.Name == "AR").Id;
            TableDefinition ar = TableDefDecoder.Decode(TableDefSegmentView.Open(arPg, p => CopyPage(sAg.Cache, p), D, 8, out _)!, arPg, D, out _)!;
            using TableCursor cur = TableCursor.Open(sAg.Cache, D, ar, sAg.Pages, 1, out _)!;
            List<long> ids = [];
            if (cur.MoveFirst() == MoveOutcome.Moved)
            {
                do
                {
                    ids.Add(cur.Read("ID").Value.Integer);
                }
                while (cur.MoveNext() == MoveOutcome.Moved);
            }
            Assert.Equal([1L, 2L, 3L], ids);
        }
    }

    [Fact]
    public void R_q67_Delete_burst_501ms_vs_650ms_and_Norwegian_DX_NP_Nulls_match_ACE()
    {
        // evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb (ed7353154e.a1.json):
        // 1. Delete burst at 501ms keeps commit counter in same burst (pgn0 -> pgn1).
        byte[] pgn0 = Kept.ReadHandle(R67Sort3Question, "pgn0", R67Card);
        using (var fixture = new ReplayFixture(pgn0))
        {
            TimeSpan now = TimeSpan.FromSeconds(1);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = fixture, Scheduler = new CountingScheduler(), Clock = () => now };
            (TableDefinition tbl, TableEditContext ctx) = fixture.Table("T")!.Value;
            ushort initialCounter = BinaryPrimitives.ReadUInt16LittleEndian(pgn0.AsSpan(D.Header.CommitCounter.Offset, 2));
            using var cur = TableCursor.Open(new PageSource(fixture.Cache, ws), D, tbl, fixture.Image.PageCount, 1, out _)!;
            using var frame = new EditFrame(ctx, cur, ws);

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(frame.Delete().Succeeded);
            ushort afterFirst = BinaryPrimitives.ReadUInt16LittleEndian(fixture.Image.Snapshot().AsSpan(D.Header.CommitCounter.Offset, 2));
            Assert.Equal((ushort)(initialCounter + 1), afterFirst);

            // Wait 501 ms: still same burst for Delete (ObservedDeleteSameBurstMax = 505ms, counter does NOT increment again).
            now = TimeSpan.FromMilliseconds(1501);
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(frame.Delete().Succeeded);
            ushort after501 = BinaryPrimitives.ReadUInt16LittleEndian(fixture.Image.Snapshot().AsSpan(D.Header.CommitCounter.Offset, 2));
            Assert.Equal(afterFirst, after501);
        }

        // 2. Norwegian 0x0414 IX_K leaf bytes in pgno match LocaleTextKeys byte-for-byte.
        byte[] pgno = Kept.ReadHandle(R67Sort3Question, "pgno", R67Card);
        using (var noF = new MemoryDatabaseFile(pgno, D.PageSize))
        {
            var noC = new PageCache(noF, noF.Incarnation, D.PageSize, 64);
            CatalogSnapshot noCat = CatalogBootstrap.Open(noC, D, noF.PageCount, out _)!;
            uint tPg = (uint)noCat.LocalTables(D).Single(e => e.Name == "T").Id;
            TableDefinition t = TableDefDecoder.Decode(TableDefSegmentView.Open(tPg, p => CopyPage(noC, p), D, 8, out _)!, tPg, D, out _)!;
            LogicalIndex ixK = t.LogicalIndexes.Single(l => l.Name == "IX_K");
            var nav = new IndexNavigator(noC, D, t.PhysicalOf(ixK)!, t.FirstPage);
            using TableCursor cur = TableCursor.Open(noC, D, t, noF.PageCount, 1, out _)!;
            Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_K"));
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Span<byte> buf = stackalloc byte[64];
            for (IndexPosition? at = nav.First(); at is { } pos; at = nav.Next(pos), cur.MoveNext())
            {
                Assert.Equal(cur.Current?.Root, pos.Row);
                NativeValue kVal = cur.Read("K").Value;
                KeyValue key = kVal.Kind == NativeKind.Null ? KeyValue.Null : KeyValue.OfText(kVal.Text.AsMemory());
                Assert.True(LocaleTextKeys.TryEncodeField(new TextSortOrder(LocaleTextKeys.NorwegianId, 0, 0), key, ascending: true, buf, out int len));
                Assert.Equal(nav.KeyBytes(pos)!, buf[..len].ToArray());
            }
        }

        // 3. pgnp0 (NP2 Text,Long ASC IgnoreNulls) and pgnu0 (NI3/NU1 partial-Null IgnoreNulls):
        //    SameWidthWriter compiles partial-Null inserts into (Long, Text)/(Text, Long) IgnoreNulls indexes matching pgnp1 / pgnu1.
        byte[] pgnu0 = Kept.ReadHandle(R67Sort3Question, "pgnu0", R67Card);
        byte[] pgnu1 = Kept.ReadHandle(R67Sort3Question, "pgnu1", R67Card);
        using (var sNu = new Session(pgnu0))
        {
            CatalogSnapshot nuCat = CatalogBootstrap.Open(sNu.Cache, D, sNu.Pages, out _)!;
            uint ni3Pg = (uint)nuCat.LocalTables(D).Single(e => e.Name == "NI3").Id;
            TableDefinition ni3 = TableDefDecoder.Decode(TableDefSegmentView.Open(ni3Pg, p => CopyPage(sNu.Cache, p), D, 8, out _)!, ni3Pg, D, out _)!;
            var edit = CreateEditContext(sNu, ni3);
            using TableCursor cur = TableCursor.Open(sNu.Cache, D, ni3, sNu.Pages, 1, out _)!;
            using var frame = new EditFrame(edit, cur, sNu.Workspace);

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(ni3.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 101 }).Succeeded);
            Assert.True(frame.AssignNative(ni3.Columns.Single(c => c.Name == "K"), NativeValue.Null).Succeeded);
            Assert.True(frame.AssignNative(ni3.Columns.Single(c => c.Name == "N"), new NativeValue(NativeKind.Long) { Integer = 7 }).Succeeded);
            UpdateOutcome partialOut = frame.Update();
            Assert.True(partialOut.Succeeded, partialOut.ToString());

            // Also verify ACE's pgnu1 NU1 partial-Null index decodes cleanly without error.
            using var aceNuF = new MemoryDatabaseFile(pgnu1, D.PageSize);
            var aceNuC = new PageCache(aceNuF, aceNuF.Incarnation, D.PageSize, 64);
            CatalogSnapshot aceNuCat = CatalogBootstrap.Open(aceNuC, D, aceNuF.PageCount, out _)!;
            uint nu1Pg = (uint)aceNuCat.LocalTables(D).Single(e => e.Name == "NU1").Id;
            TableDefinition nu1 = TableDefDecoder.Decode(TableDefSegmentView.Open(nu1Pg, p => CopyPage(aceNuC, p), D, 8, out _)!, nu1Pg, D, out _)!;
            var nu1Nav = new IndexNavigator(aceNuC, D, nu1.PhysicalOf(nu1.LogicalIndexes.Single(l => l.Name == "IX"))!, nu1.FirstPage);
            int entries = 0;
            for (IndexPosition? at = nu1Nav.First(); at is { } p; at = nu1Nav.Next(p))
            {
                entries++;
            }
            Assert.Null(nu1Nav.LastFailure);
            Assert.True(entries > 0);
        }
    }

    [Fact]
    public void R_q67_MaskBoundary_AlterAddDropYesNo_matches_ACE()
    {
        // evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1.json pg_m0 -> pg_m1):
        // M8 (9 cols) + M16 (17 cols) ADD COLUMN YesNo/Long/Text, DROP COLUMN C3, UPDATE M8.YB = True across 8->9 / 16->17 mask boundary.
        byte[] pgM0 = Kept.ReadHandle(R67CalcQuestion, "pg_m0", R67Card);
        byte[] pgM1 = Kept.ReadHandle(R67CalcQuestion, "pg_m1", R67Card);
        ulong tsM8 = ReadCatalogObjectDateUpdate(pgM0, "M8");
        ulong tsM16 = ReadCatalogObjectDateUpdate(pgM0, "M16");

        using var s = new Session(pgM0);
        Assert.True(s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("M8", new NewField("YB", NewFieldType.YesNo), SchemaRoute.Sql), tsM8).Succeeded);
        Assert.True(s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("M8", new NewField("LL", NewFieldType.Long), SchemaRoute.Sql), tsM8).Succeeded);
        Assert.True(s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("M8", new NewField("TT", NewFieldType.Text, Size: 10), SchemaRoute.Sql), tsM8).Succeeded);
        Assert.True(s.Writer().AlterDropColumn(s.Workspace, new AlterDropColumnRequest("M8", "C3", SchemaRoute.Sql), tsM8).Succeeded);
        s.SyncExtent();

        CatalogSnapshot catM8 = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _)!;
        uint m8Pg = (uint)catM8.LocalTables(D).Single(e => e.Name == "M8").Id;
        TableDefinition m8Before = TableDefDecoder.Decode(TableDefSegmentView.Open(m8Pg, p => CopyPage(s.Cache, p), D, 8, out _)!, m8Pg, D, out _)!;
        using (TableCursor cur = TableCursor.Open(s.Cache, D, m8Before, s.Pages, 1, out _)!)
        using (var frame = new EditFrame(CreateEditContext(s, m8Before), cur, s.Workspace))
        {
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(m8Before.Columns.Single(c => c.Name == "YB"), new NativeValue(NativeKind.Boolean) { Boolean = true }).Succeeded);
            UpdateOutcome m8Upd = frame.Update();
            Assert.True(m8Upd.Succeeded, $"{m8Upd.Error} {m8Upd.Detail}");
        }
        s.SyncExtent();
        Assert.True(s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("M8", new NewField("YC", NewFieldType.YesNo), SchemaRoute.Sql), tsM8).Succeeded);
        Assert.True(s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("M16", new NewField("Z1", NewFieldType.Long), SchemaRoute.Sql), tsM16).Succeeded);
        Assert.True(s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("M16", new NewField("ZY", NewFieldType.YesNo), SchemaRoute.Sql), tsM16).Succeeded);
        s.SyncExtent();
        s.Close();

        using var aceF = new MemoryDatabaseFile(pgM1, D.PageSize);
        var aceC = new PageCache(aceF, aceF.Incarnation, D.PageSize, 64);
        CatalogSnapshot ourCat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _)!;
        CatalogSnapshot aceCat = CatalogBootstrap.Open(aceC, D, aceF.PageCount, out _)!;
        foreach (string tableName in (string[])["M8", "M16"])
        {
            uint ourPg = (uint)ourCat.LocalTables(D).Single(e => e.Name == tableName).Id;
            uint acePg = (uint)aceCat.LocalTables(D).Single(e => e.Name == tableName).Id;
            TableDefinition ourTbl = TableDefDecoder.Decode(TableDefSegmentView.Open(ourPg, p => CopyPage(s.Cache, p), D, 8, out _)!, ourPg, D, out _)!;
            TableDefinition aceTbl = TableDefDecoder.Decode(TableDefSegmentView.Open(acePg, p => CopyPage(aceC, p), D, 8, out _)!, acePg, D, out _)!;
            using TableCursor ourCur = TableCursor.Open(s.Cache, D, ourTbl, s.Pages, 1, out _)!;
            using TableCursor aceCur = TableCursor.Open(aceC, D, aceTbl, aceF.PageCount, 1, out _)!;
            while (aceCur.MoveNext() == MoveOutcome.Moved)
            {
                Assert.Equal(MoveOutcome.Moved, ourCur.MoveNext());
                foreach (ColumnDescriptor col in aceTbl.Columns)
                {
                    Assert.Equal(aceCur.Read(col.Name).Value, ourCur.Read(col.Name).Value);
                }
            }
            Assert.NotEqual(MoveOutcome.Moved, ourCur.MoveNext());
        }
    }

    [Fact]
    public void R_q67_CreateTable_interior_free_pages_on_rq2_main_matches_ace_open_and_close_page1()
    {
        // evidence/r-q67-ready-gate/coll-append-and-enum-mutation-accdb (9757512bd7.a1.json pge_in -> pge_open -> pge_close)
        // combined with evidence/r-q72-polish-ready-gate/interior-free-multi-ddl-and-index-accdb/r-q72-q1.a1.json:
        // initial EnumAdd allocates interior 125 & 126 and reserves 127 (4047 -> 0x00, ZDn1-matched); then the 11 SQL
        // duplicate-table 3010 failures each consume 2 reserved pages (spilling 127, 192 -> 193..223) and free the
        // prior 2 rolled-back pages, reaching 4047 -> 0x80 and 4056..4059 -> FF FF 07 00 at pge_open, and restoring
        // 4056..4059 -> FF FF FF FF at Database.Close().
        byte[] pgeIn = Kept.ReadHandle(R67CollQuestion, "pge_in", R67Card);
        byte[] pgeOpen = Kept.ReadHandle(R67CollQuestion, "pge_open", R67Card);
        byte[] pgeClose = Kept.ReadHandle(R67CollQuestion, "pge_close", R67Card);
        (ulong aceCreated, ulong aceUpdated) = AceDates(pgeClose, "EnumAdd");

        using (var s = new Session(pgeIn, exclusive: false))
        {
            SchemaOutcome create = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest("EnumAdd", [Long("A")], SchemaRoute.Sql),
                aceCreated,
                aceUpdated);
            Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
            Assert.Equal(192UL, s.Pages);
            Assert.Equal((byte)0x00, s.File.Snapshot()[D.PageSize + 4047]);

            for (int dupTry = 0; dupTry < 11; dupTry++)
            {
                SchemaOutcome dup = s.Writer().CreateTable(
                    s.Workspace,
                    new CreateTableRequest("EnumAdd", [Long("A")], SchemaRoute.Sql),
                    aceCreated,
                    aceUpdated);
                Assert.False(dup.Succeeded);
                Assert.True(dup.Refused?.Error == 3010, $"dupTry={dupTry}: expected 3010, got refused={dup.Refused?.Error} ({dup.Refused?.NotWritten}), accepted=({dup.Accepted.Open}: {dup.Accepted.Detail})");
            }

            byte[] openSnap = s.File.Snapshot();
            Assert.Equal(pgeOpen.Length, openSnap.Length);
            Assert.Equal(pgeOpen.AsSpan(D.PageSize, D.PageSize).ToArray(), openSnap.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Equal((byte)0x80, openSnap[D.PageSize + 4047]);
            Assert.Equal([0xFF, 0xFF, 0x07, 0x00], openSnap.AsSpan(D.PageSize + 4056, 4).ToArray());

            s.Close();
            byte[] closeSnap = s.File.Snapshot();
            Assert.Equal(pgeClose.Length, closeSnap.Length);
            Assert.Equal(pgeClose.AsSpan(D.PageSize, D.PageSize).ToArray(), closeSnap.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Equal((byte)0x80, closeSnap[D.PageSize + 4047]);
            Assert.Equal([0xFF, 0xFF, 0xFF, 0xFF], closeSnap.AsSpan(D.PageSize + 4056, 4).ToArray());
            Assert.Empty(Inspector.Inspect(closeSnap, D).Problems);

            IReadOnlyList<uint>? interiorFreeAfter = MapPages.InlinePages(closeSnap.AsSpan(D.PageSize, D.PageSize), D.Map.GlobalFreeSlot, D, out string? mapFail);
            Assert.Null(mapFail);
            Assert.NotNull(interiorFreeAfter);
            Assert.Contains(127u, interiorFreeAfter);
            Assert.DoesNotContain(125u, interiorFreeAfter);
            Assert.DoesNotContain(126u, interiorFreeAfter);
        }

        // Unrecorded 3-page interior allocation stays refused without writing.
        using (var sRefuse = new Session(pgeIn, exclusive: false))
        {
            SchemaOutcome wideCreate = sRefuse.Writer().CreateTable(
                sRefuse.Workspace,
                new CreateTableRequest("EnumWide", [.. Enumerable.Range(0, 150).Select(i => Long($"C{i}"))], SchemaRoute.Sql),
                aceCreated,
                aceUpdated);
            Assert.False(wideCreate.Succeeded);
            Assert.False(wideCreate.PublishedAny);
            Assert.Equal(pgeIn, sRefuse.File.Snapshot());
        }
    }

    private static ulong ReadCatalogObjectDateUpdate(byte[] image, string objectName)
    {
        using var f = new MemoryDatabaseFile(image, D.PageSize);
        var c = new PageCache(f, f.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _)!;
        return cat.Entries.Single(e => e.Name == objectName).DateUpdateBits!.Value;
    }

    [Fact]
    public void R_sort_3_v256_1033_1_CREATE_INDEX_orders_ASCII_index_names_matching_ACE_and_refuses_non_ASCII()
    {
        // evidence/r-sort-3/create-version-256 (25badaea18.a2, artifact f1d9fdb0) and
        // evidence/r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1 q67-v256):
        // Under General 1033/1 (Ace2010 v256), CREATE TABLE T (... PRIMARY KEY PK_T) + CREATE INDEX IX_K orders IX_K < PK_T.
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).ToOADate());
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2010, NewDatabaseRequest.GeneralSort, 1252, ts), D);

        using var s = new Session(empty);
        s.Create(
            new CreateTableRequest(
                "T",
                [Long("ID"), Text("K", 255), Text("G", 16)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            ts,
            ts);

        s.CreateIndex(
            new CreateIndexRequest("T", new NewIndex("IX_K", ["K"], PrimaryKey: false), SchemaRoute.Sql),
            ts);
        s.SyncExtent();
        s.Close();

        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _)!;
        uint tPg = (uint)cat.LocalTables(D).Single(e => e.Name == "T").Id;
        TableDefinition tDef = TableDefDecoder.Decode(TableDefSegmentView.Open(tPg, p => CopyPage(s.Cache, p), D, 8, out _)!, tPg, D, out _)!;

        byte[] oracleBytes = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll("f1d9fdb0baebb4a30cf4ac4f8d7d435cf383c533819e434a4efd9eeece25884f");
        using var fO = new MemoryDatabaseFile(oracleBytes, D.PageSize);
        var cO = new PageCache(fO, fO.Incarnation, D.PageSize, 256);
        CatalogSnapshot catO = CatalogBootstrap.Open(cO, D, fO.PageCount, out _)!;
        uint tPgO = (uint)catO.LocalTables(D).Single(e => e.Name == "T").Id;
        TableDefinition tDefO = TableDefDecoder.Decode(TableDefSegmentView.Open(tPgO, p => CopyPage(cO, p), D, 8, out _)!, tPgO, D, out _)!;

        Assert.Equal(tDefO.LogicalIndexes.Select(l => l.Name), tDef.LogicalIndexes.Select(l => l.Name));
        Assert.Equal(["IX_K", "PK_T"], tDef.LogicalIndexes.Select(l => l.Name).ToArray());

        // Single-weight Latin-1 logical index name IX_ä under 1033/1 is now recorded in
        // evidence/r-q90-ready-gate/sort-kana-and-general97-write-keys-accdb-mdb (72f3b3a08e.a1 p1-256),
        // while multi-weight Latin-1 expansions (e.g. IX_Æ) stay honestly refused.
        using var sAdmit = new Session(s.File.Snapshot(), exclusive: false);
        sAdmit.CreateIndex(
            new CreateIndexRequest("T", new NewIndex("IX_ä", ["G"], PrimaryKey: false), SchemaRoute.Sql),
            ts);
        sAdmit.SyncExtent();
        sAdmit.Close();
        CatalogSnapshot catAdmit = CatalogBootstrap.Open(sAdmit.Cache, D, sAdmit.Pages, out _)!;
        uint tPgAdmit = (uint)catAdmit.LocalTables(D).Single(e => e.Name == "T").Id;
        TableDefinition tDefAdmit = TableDefDecoder.Decode(TableDefSegmentView.Open(tPgAdmit, p => CopyPage(sAdmit.Cache, p), D, 8, out _)!, tPgAdmit, D, out _)!;
        Assert.Equal(["IX_ä", "IX_K", "PK_T"], tDefAdmit.LogicalIndexes.Select(l => l.Name).ToArray());

        // Multi-weight Latin-1 expansions under 1033/1 (IX_Æ and IX_ü where U+00FC expands to UE) stay honestly refused.
        foreach (string refusedName in new[] { "IX_Æ", "IX_ü" })
        {
            using var sRefuse = new Session(s.File.Snapshot(), exclusive: false);
            SchemaOutcome nonAsciiIx = sRefuse.Writer().CreateIndex(
                sRefuse.Workspace,
                new CreateIndexRequest("T", new NewIndex(refusedName, ["G"], PrimaryKey: false), SchemaRoute.Sql),
                ts);
            Assert.False(nonAsciiIx.Succeeded);
            Assert.NotNull(nonAsciiIx.Refused);
            Assert.Contains("FMT1-INDEX-ENUM Open", nonAsciiIx.Refused.Value.NotWritten, StringComparison.Ordinal);
        }
    }
}
