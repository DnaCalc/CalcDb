using System.Buffers.Binary;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values.Scalar;
using CalcDb.Isam.Edit;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 148 Track 2 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>W-07/ddl-full-coverage</c>):
/// <list type="bullet">
/// <item>End-to-end kept-page replay of <c>evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb</c>
/// (<c>7eededa746.a1</c>, snapshots <c>p0..p2</c>): 10-column composite index <c>IX_W10</c> on <c>W10(C1..C10)</c>
/// with 2 inserted rows and <c>ORDER BY C1, C10</c> (<c>p1</c>), plus 32-column table <c>X32</c> with 32 indexes
/// <c>IX_X1..IX_X32</c> overflowing <c>TableDef</c> from 1 to 2 pages at <c>IX_X29</c> and reallocating the
/// continuation page <c>77 -> 79 -> 81 -> 83</c> with prior continuation pages freed in page 1 at Close (<c>p2</c>),
/// matching ACE 16 with <c>0</c> findings under <see cref="NativeImageComparison"/> at both <c>p1</c> and <c>p2</c>.</item>
/// <item>Unblocked <c>r-def-expr-sql/ddl-name-and-size-limits</c> (<c>24eb350589.a1</c>) wide-index (<c>IX_W10</c>
/// succeeds, <c>IX_W11</c> fails 3277) and 32-index (<c>IX_X1..IX_X32</c> succeed across the 1-to-2 page overflow
/// and 32-page session extent boundary, <c>IX_X33</c> fails 3626) cases.</item>
/// <item>Review #12 negative-boundary guards: 11-col index (3277), 4..10-col <c>UNIQUE</c>/<c>PRIMARY</c>/<c>DISALLOW NULL</c>/
/// <c>IGNORE NULL</c>/<c>DESC</c>/non-<c>LONG</c>/ADO/DAO/Jet 4 MDB/exclusive/populated/<c>ALTER TABLE ADD CONSTRAINT</c>,
/// plus 3-page TDEF overflow, Jet 4 MDB / exclusive / <c>BeginTrans</c> / ADO / <c>UNIQUE</c> / <c>DESC</c> /
/// non-<c>LONG</c> / populated 2-page <c>CREATE INDEX</c>, <c>DROP INDEX</c> on 2-page TDEF, and <c>R-PRESERVE-1</c>
/// continuation-page tail guard.</item>
/// </list>
/// </summary>
public sealed class Wave148R86Ddl10ColAnd32IndexTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    [Fact]
    public void R_q86_ddl_10col_index_and_32index_multipage_accdb_matches_ace_p1_and_p2_with_zero_findings()
    {
        // evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb (7eededa746.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q86-ready-gate", "ddl-10col-index-and-32index-multipage-accdb");
        byte[] current = (byte[])snaps["p0"].Clone();

        // Step 1 (p0 -> p1): 10-column composite index IX_W10 + 2 rows + ORDER BY C1, C10.
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1"], "W10");
            ActionOutcome rIx = ActionExecutor.Execute(
                "CREATE INDEX IX_W10 ON W10 (C1, C2, C3, C4, C5, C6, C7, C8, C9, C10)",
                db1,
                DbFailOnError);
            Assert.True(rIx.Succeeded, rIx.Failure?.ToString());

            ActionOutcome rIns1 = ActionExecutor.Execute(
                "INSERT INTO W10 (C1, C2, C3, C4, C5, C6, C7, C8, C9, C10) VALUES (1, 2, 3, 4, 5, 6, 7, 8, 9, 10)",
                db1,
                DbFailOnError);
            Assert.True(rIns1.Succeeded, rIns1.Failure?.ToString());

            ActionOutcome rIns2 = ActionExecutor.Execute(
                "INSERT INTO W10 (C1, C2, C3, C4, C5, C6, C7, C8, C9, C10) VALUES (1, 2, 3, 4, 5, 6, 7, 8, 9, 5)",
                db1,
                DbFailOnError);
            Assert.True(rIns2.Succeeded, rIns2.Failure?.ToString());

            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            current = db1.Image.Snapshot();

            // Reopen from snapshot (like dbV in 7eededa746.a1) to inspect committed TDEF counts and query order.
            using var db1Verify = new WritableSqlFixture((byte[])current.Clone());
            TableDefinition w10 = db1Verify.Table("W10")!;
            LogicalIndex ixW10 = Assert.Single(w10.LogicalIndexes);
            Assert.Equal("IX_W10", ixW10.Name);
            PhysicalIndex physW10 = w10.PhysicalOf(ixW10)!;
            Assert.Equal(10, physW10.Columns.Count);
            Assert.Equal(Enumerable.Range(0, 10).ToArray(), physW10.Columns.Select(c => (int)c.PhysicalNumber).ToArray());
            Assert.All(physW10.Columns, c => Assert.True(c.Ascending));
            Assert.Equal(44u, physW10.RootPage);
            Assert.Equal((byte)0x80, physW10.Flags);
            Assert.Equal(0u, physW10.EntryCount);
            Assert.Equal(2u, physW10.UniqueEntryCount);

            // Verify SELECT C1, C10 FROM W10 ORDER BY C1, C10 matches calls 77[0] and 77[1] in 7eededa746.a1.
            Assert.Equal([(1, 5), (1, 10)], QueryTwoLongColumns(db1Verify, "SELECT C1, C10 FROM W10 ORDER BY C1, C10"));

            // Verify exact page-level parity on W10 TDEF (42), map (43), index leaf (44), data page (45), and global map (1).
            Assert.Equal(snaps["p1"].Length, current.Length);
            AssertPageEqual("p1 page 1 (global map)", snaps["p1"], current, 1);
            AssertPageEqual("p1 page 42 (W10 TDEF)", snaps["p1"], current, 42);
            AssertPageEqual("p1 page 43 (W10 maps)", snaps["p1"], current, 43);
            AssertPageEqual("p1 page 44 (IX_W10 leaf)", snaps["p1"], current, 44);
            AssertPageEqual("p1 page 45 (W10 data)", snaps["p1"], current, 45);
            AssertNativeImageMatched("r-q86 10-col index p1 (W10 + IX_W10)", snaps["p1"], current);
        }

        // Step 2 (p1 -> p2): X32 (32 LONG columns) + IX_X1..IX_X32 overflowing TableDef 1 -> 2 pages.
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2"], "X32");
            string cols32 = string.Join(", ", Enumerable.Range(1, 32).Select(i => $"C{i} LONG"));
            ActionOutcome rCreate = ActionExecutor.Execute($"CREATE TABLE X32 ({cols32})", db2, DbFailOnError);
            Assert.True(rCreate.Succeeded, rCreate.Failure?.ToString());

            for (int i = 1; i <= 32; i++)
            {
                ActionOutcome rIdx = ActionExecutor.Execute($"CREATE INDEX IX_X{i} ON X32 (C{i})", db2, DbFailOnError);
                Assert.True(rIdx.Succeeded, $"IX_X{i}: {rIdx.Failure}");
            }

            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            current = db2.Image.Snapshot();

            TableDefinition x32 = db2.Table("X32")!;
            Assert.Equal(32, x32.LogicalIndexes.Count);
            Assert.Equal(32, x32.PhysicalIndexes.Count);
            Assert.Equal(2, x32.Segments.Count);
            Assert.Equal(46u, x32.Segments[0].Page);
            Assert.Equal(83u, x32.Segments[1].Page);

            // Verify exact TableDef stream length (0x117D = 4477) and continuation free count (0x0E73 = 3699).
            ReadOnlySpan<byte> page46 = current.AsSpan(46 * D.PageSize, D.PageSize);
            ReadOnlySpan<byte> page83 = current.AsSpan(83 * D.PageSize, D.PageSize);
            Assert.Equal(83u, (uint)D.TableDef.NextPage.Read(page46));
            Assert.Equal(0x117Du, (uint)D.TableDef.DefinitionLength.Read(page46));
            Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(page46[2..]));
            Assert.Equal(0u, (uint)D.TableDef.NextPage.Read(page83));
            Assert.Equal((ushort)0x0E73, BinaryPrimitives.ReadUInt16LittleEndian(page83[2..]));

            // Logical index enumeration order matches 7eededa746.a1 calls 72[0]..72[31].
            string[] expectedOrder =
            [
                "IX_X1", "IX_X10", "IX_X11", "IX_X12", "IX_X13", "IX_X14", "IX_X15", "IX_X16",
                "IX_X17", "IX_X18", "IX_X19", "IX_X2", "IX_X20", "IX_X21", "IX_X22", "IX_X23",
                "IX_X24", "IX_X25", "IX_X26", "IX_X27", "IX_X28", "IX_X29", "IX_X3", "IX_X30",
                "IX_X31", "IX_X32", "IX_X4", "IX_X5", "IX_X6", "IX_X7", "IX_X8", "IX_X9",
            ];
            Assert.Equal(expectedOrder, x32.LogicalIndexes.Select(li => li.Name).ToArray());

            // Verify exact page-level parity on global map (1), X32 TDEF chain (46 -> 83), map page (47),
            // and superseded freed continuation pages (77, 79, 81).
            Assert.Equal(snaps["p2"].Length, current.Length);
            AssertPageEqual("p2 page 1 (global map with 77, 79, 81 freed)", snaps["p2"], current, 1);
            AssertPageEqual("p2 page 46 (X32 TDEF head)", snaps["p2"], current, 46);
            AssertPageEqual("p2 page 47 (X32 maps)", snaps["p2"], current, 47);
            AssertPageEqual("p2 page 77 (superseded cont page 1)", snaps["p2"], current, 77);
            AssertPageEqual("p2 page 79 (superseded cont page 2)", snaps["p2"], current, 79);
            AssertPageEqual("p2 page 81 (superseded cont page 3)", snaps["p2"], current, 81);
            AssertPageEqual("p2 page 83 (X32 TDEF continuation)", snaps["p2"], current, 83);

            // Standalone NativeImageInspector and 4-view NativeImageComparison both report 0 findings on p2.
            NativeImageReport oracleReport = NativeImageInspector.VerifyStandalone(snaps["p2"], D);
            NativeImageReport candReport = NativeImageInspector.VerifyStandalone(current, D);
            Assert.True(oracleReport.IsValid && oracleReport.Findings.Count == 0);
            Assert.True(candReport.IsValid && candReport.Findings.Count == 0);
            AssertNativeImageMatched("r-q86 32-index multipage TDEF p2 (X32 + IX_X1..IX_X32)", snaps["p2"], current);

            // Raw Format.Inspector (which ignores page-1 free bits) flags the same 3 freed continuation pages (77, 79, 81) on both images.
            InspectionReport rawOracle = Inspector.Inspect(snaps["p2"], D);
            InspectionReport rawCand = Inspector.Inspect(current, D);
            Assert.Equal(rawOracle.Problems, rawCand.Problems);
        }
    }

    [Fact]
    public void R_def_expr_sql_ddl_name_and_size_limits_10col_and_32_index_unblocked()
    {
        // evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1 calls 102, 107, 112..277)
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        string cols12 = string.Join(", ", Enumerable.Range(1, 12).Select(i => $"c{i} LONG"));
        Assert.True(ActionExecutor.Execute($"CREATE TABLE Wi ({cols12})", db, DbFailOnError).Succeeded);
        ActionOutcome w10 = ActionExecutor.Execute(
            "CREATE INDEX IX_W10 ON Wi (c1, c2, c3, c4, c5, c6, c7, c8, c9, c10)",
            db,
            DbFailOnError);
        Assert.True(w10.Succeeded, w10.Failure?.ToString());

        ActionOutcome w11 = ActionExecutor.Execute(
            "CREATE INDEX IX_W11 ON Wi (c1, c2, c3, c4, c5, c6, c7, c8, c9, c10, c11)",
            db,
            DbFailOnError);
        Assert.False(w11.Succeeded);
        Assert.Equal(3277, w11.Failure?.Number);
        Assert.Equal("Cannot have more than 10 fields in an index.", w11.Failure?.Message);

        // Wx (40 LONG cols): overflows 1 -> 2 TDEF pages at IX_X26 and crosses the 32-page session extent at IX_X28.
        string cols40 = string.Join(", ", Enumerable.Range(1, 40).Select(i => $"c{i} LONG"));
        Assert.True(ActionExecutor.Execute($"CREATE TABLE Wx ({cols40})", db, DbFailOnError).Succeeded);
        for (int i = 1; i <= 32; i++)
        {
            ActionOutcome ix = ActionExecutor.Execute($"CREATE INDEX IX_X{i} ON Wx (c{i})", db, DbFailOnError);
            Assert.True(ix.Succeeded, $"IX_X{i}: {ix.Failure}");
        }

        ActionOutcome ix33 = ActionExecutor.Execute("CREATE INDEX IX_X33 ON Wx (c33)", db, DbFailOnError);
        Assert.False(ix33.Succeeded);
        Assert.Equal(3626, ix33.Failure?.Number);
        Assert.Contains("too many indexes on table 'Wx'", ix33.Failure?.Message);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        TableDefinition wx = db.Table("Wx")!;
        Assert.Equal(32, wx.LogicalIndexes.Count);
        Assert.Equal(2, wx.Segments.Count);

        NativeImageReport report = NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D);
        Assert.True(
            report.IsValid && report.Findings.Count == 0,
            string.Join("; ", report.Findings.Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void Negative_boundaries_for_wide_index_and_multipage_tdef_create_index_refuse_by_name()
    {
        // 1. 4..10 column composite index negative boundaries on shared ACCDB.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            string cols12 = string.Join(", ", Enumerable.Range(1, 12).Select(i => $"C{i} LONG"));
            Assert.True(ActionExecutor.Execute($"CREATE TABLE W ({cols12}, T TEXT(10))", db, DbFailOnError).Succeeded);

            // 11 columns fails ACE 3277.
            Assert.Equal(3277,
                ActionExecutor.Execute("CREATE INDEX IX_11 ON W (C1, C2, C3, C4, C5, C6, C7, C8, C9, C10, C11)", db, DbFailOnError).Failure?.Number);

            // Unrecorded 4..10 column modifiers/types/routes refuse with NotModelled.DdlIndexShape.
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("CREATE UNIQUE INDEX UX_4 ON W (C1, C2, C3, C4)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("CREATE INDEX PK_4 ON W (C1, C2, C3, C4) WITH PRIMARY", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("CREATE INDEX DN_4 ON W (C1, C2, C3, C4) WITH DISALLOW NULL", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("CREATE INDEX IN_4 ON W (C1, C2, C3, C4) WITH IGNORE NULL", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("CREATE INDEX DS_4 ON W (C1, C2, C3, C4 DESC)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("CREATE INDEX TX_4 ON W (C1, C2, C3, T)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("CREATE INDEX ADO_4 ON W (C1, C2, C3, C4)", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexShape",
                ActionExecutor.Execute("ALTER TABLE W ADD CONSTRAINT UQ_4 UNIQUE (C1, C2, C3, C4)", db, DbFailOnError).Failure?.NotModelled);

            // DAO Indexes.Append route with 4 columns refuses by name in SchemaWriter.
            CatalogSnapshot snap = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? catFail)!;
            Assert.Null(catFail);
            var writer = new SchemaWriter(db.Cache, D, snap, db.PageCount, new TextSortOrder(1033, 0, 0));
            SchemaOutcome daoWide = writer.CreateIndex(
                db.Workspace,
                new CreateIndexRequest("W", new NewIndex("DAO_4", ["C1", "C2", "C3", "C4"], PrimaryKey: false, Unique: false), SchemaRoute.Dao),
                0UL);
            Assert.False(daoWide.Succeeded);
            Assert.NotNull(daoWide.Refused);
            Assert.Null(daoWide.Refused!.Value.Error);
            Assert.NotNull(daoWide.Refused.Value.NotWritten);

            // Populated table refuses 4..10 column CREATE INDEX by name in SchemaWriter.
            Assert.True(ActionExecutor.Execute("INSERT INTO W (C1, C2, C3, C4) VALUES (1, 2, 3, 4)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE INDEX IX_4_Pop ON W (C1, C2, C3, C4)", db, DbFailOnError).Failure?.NotModelled);
        }

        // 2. 4..10 column composite index on Jet 4 MDB refuses by name.
        using (var mdb = new WritableSqlFixture(ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha)))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE Wm (C1 LONG, C2 LONG, C3 LONG, C4 LONG)", mdb, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE INDEX IX_M4 ON Wm (C1, C2, C3, C4)", mdb, DbFailOnError).Failure?.NotModelled);
        }

        // 3. 4..10 column composite index in an exclusive ACCDB session refuses by name.
        byte[] exclWideSeed;
        using (var prepExcl = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE We (C1 LONG, C2 LONG, C3 LONG, C4 LONG)", prepExcl, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, prepExcl.Workspace.PublishCloseCommit(prepExcl.Cache).Open);
            exclWideSeed = prepExcl.Image.Snapshot();
        }
        using (var excl = new WritableSqlFixture(exclWideSeed, exclusive: true))
        {
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE INDEX IX_E4 ON We (C1, C2, C3, C4)", excl, DbFailOnError).Failure?.NotModelled);
        }

        // 4. Multi-page TableDef CREATE INDEX negative boundaries (1->2 and 2->2).
        // Build a 1-page -> 2-page TableDef snapshot with Mp (33 LONG + 1 Text) + 29 indexes (2-page TDEF).
        byte[] twoPageAccdb;
        using (var prep = new WritableSqlFixture(EmptyAccdbSha))
        {
            string cols = string.Join(", ", Enumerable.Range(1, 33).Select(i => $"C{i} LONG")) + ", T TEXT(10)";
            Assert.True(ActionExecutor.Execute($"CREATE TABLE Mp ({cols})", prep, DbFailOnError).Succeeded);
            for (int i = 1; i <= 29; i++)
            {
                Assert.True(ActionExecutor.Execute($"CREATE INDEX IX_M{i} ON Mp (C{i})", prep, DbFailOnError).Succeeded);
            }
            Assert.Equal(MutationOpen.None, prep.Workspace.PublishCloseCommit(prep.Cache).Open);
            Assert.Equal(2, prep.Table("Mp")!.Segments.Count);
            twoPageAccdb = prep.Image.Snapshot();
        }

        // 4a. Unrecorded index shapes / routes / DROP INDEX / BeginTrans on 2-page TDEF refuse by name.
        using (var mpDb = new WritableSqlFixture((byte[])twoPageAccdb.Clone()))
        {
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE UNIQUE INDEX UX_30 ON Mp (C30)", mpDb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_30D ON Mp (C30 DESC)", mpDb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_T ON Mp (T)", mpDb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_30Ado ON Mp (C30)", mpDb, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("DROP INDEX IX_M29 ON Mp", mpDb, DbFailOnError).Failure?.NotModelled);

            // BeginTrans refuses CREATE INDEX on 2-page TDEF.
            Assert.Null(mpDb.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_30Txn ON Mp (C30)", mpDb, DbFailOnError).Failure?.NotModelled);
            Assert.True(mpDb.Workspace.Rollback().Succeeded);
        }

        // 4b. Exclusive ACCDB session refuses 2-page CREATE INDEX by name.
        using (var mpExcl = new WritableSqlFixture((byte[])twoPageAccdb.Clone(), exclusive: true))
        {
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_30Excl ON Mp (C30)", mpExcl, DbFailOnError).Failure?.NotModelled);
        }

        // 4c. Populated 2-page TableDef refuses CREATE INDEX by name.
        using (var mpPop = new WritableSqlFixture((byte[])twoPageAccdb.Clone()))
        {
            Assert.True(ActionExecutor.Execute("INSERT INTO Mp (C1) VALUES (42)", mpPop, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_30Pop ON Mp (C30)", mpPop, DbFailOnError).Failure?.NotModelled);
        }

        // 4d. R-PRESERVE-1: non-zero trailing byte past FF FF on continuation page refuses 2-page CREATE INDEX.
        byte[] dirtyTail = (byte[])twoPageAccdb.Clone();
        uint contPage;
        using (var inspect = new WritableSqlFixture((byte[])twoPageAccdb.Clone()))
        {
            contPage = inspect.Table("Mp")!.Segments[1].Page;
        }
        dirtyTail[(int)(contPage * D.PageSize) + D.PageSize - 1] = 0x5A;
        using (var mpDirty = new WritableSqlFixture(dirtyTail))
        {
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_30Dirty ON Mp (C30)", mpDirty, DbFailOnError).Failure?.NotModelled);
        }

        // 4e. Jet 4 MDB 1-page -> 2-page TableDef overflow on CREATE INDEX refuses by name.
        using (var mdbMp = new WritableSqlFixture(ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha)))
        {
            string cols32 = string.Join(", ", Enumerable.Range(1, 32).Select(i => $"C{i} LONG"));
            Assert.True(ActionExecutor.Execute($"CREATE TABLE X32m ({cols32})", mdbMp, DbFailOnError).Succeeded);
            for (int i = 1; i <= 28; i++)
            {
                Assert.True(ActionExecutor.Execute($"CREATE INDEX IX_M{i} ON X32m (C{i})", mdbMp, DbFailOnError).Succeeded, $"MDB IX_M{i}");
            }
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_M29 ON X32m (C29)", mdbMp, DbFailOnError).Failure?.NotModelled);
        }

        // 4f. 2-page -> 3-page overflow AND pre-existing >=3-page TableDef CREATE INDEX both refuse by name.
        using (var threePageDb = new WritableSqlFixture(EmptyAccdbSha))
        {
            // 165 LONG columns with 11-char names: 63 + 165*(25 + 2 + 22) + 2 = 8,150 bytes (2-page TDEF; max 2-page = 8,176).
            // Adding one index pushes past 8,176 bytes -> 3-page overflow refuses cleanly by name.
            string cols165 = string.Join(", ", Enumerable.Range(1, 165).Select(i => $"Col_{i:D5}_X LONG"));
            Assert.True(ActionExecutor.Execute($"CREATE TABLE Wide2To3 ({cols165})", threePageDb, DbFailOnError).Succeeded);
            Assert.Equal(2, threePageDb.Table("Wide2To3")!.Segments.Count);
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_W23 ON Wide2To3 (Col_00001_X)", threePageDb, DbFailOnError).Failure?.NotModelled);

            // 255 LONG columns with 11-char names (~12,560 bytes -> 4-page TDEF) also refuses CREATE INDEX by name.
            string cols255 = string.Join(", ", Enumerable.Range(1, 255).Select(i => $"Col_{i:D5}_X LONG"));
            Assert.True(ActionExecutor.Execute($"CREATE TABLE Wide4 ({cols255})", threePageDb, DbFailOnError).Succeeded);
            Assert.True(threePageDb.Table("Wide4")!.Segments.Count >= 3);
            Assert.Equal("NotModelled.SchemaAccept.Publication",
                ActionExecutor.Execute("CREATE INDEX IX_W4 ON Wide4 (Col_00001_X)", threePageDb, DbFailOnError).Failure?.NotModelled);
        }
    }

    private static List<(int, int)> QueryTwoLongColumns(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf)!;
        Assert.Null(sf);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out sf)!;
        Assert.Null(sf);
        var rows = new List<(int, int)>();
        while (!cur.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out _));
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            rows.Add(((int)v0.Int64, (int)v1.Int64));
            cur.MoveNext();
        }
        return rows;
    }

    private static void AssertPageEqual(string context, byte[] oracleImage, byte[] candidateImage, int pageNumber)
    {
        int offset = pageNumber * D.PageSize;
        ReadOnlySpan<byte> expected = oracleImage.AsSpan(offset, D.PageSize);
        ReadOnlySpan<byte> actual = candidateImage.AsSpan(offset, D.PageSize);
        if (!expected.SequenceEqual(actual))
        {
            for (int i = 0; i < D.PageSize; i++)
            {
                if (expected[i] != actual[i])
                {
                    Assert.Fail($"{context} (page {pageNumber}) first differs at offset 0x{i:X3}: expected 0x{expected[i]:X2}, actual 0x{actual[i]:X2}");
                }
            }
        }
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }
}
