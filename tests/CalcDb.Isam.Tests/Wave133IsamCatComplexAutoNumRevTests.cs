using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 133 Track 2 ISAM, Catalog, and Expressions parity &amp; safety regression tests:
/// <list type="bullet">
///   <item>Row-level shared <c>ComplexAutoNumber</c> (<c>TDEF+28</c>) across multiple complex columns in
///     <see cref="EditFrame"/> (<c>R-COMPLEX-1</c>; <c>evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put</c>
///     <c>f910b433a2.a1</c> page 42/60; <c>evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator</c>
///     <c>c152f0be3f.a1</c> <c>TMulti</c>).</item>
///   <item><c>BUG-REV-035</c>: <see cref="SchemaWriter"/> <c>CREATE TABLE</c> <c>CHECK</c> expression/column-type
///     validation and <c>FOREIGN KEY</c> <c>UNIQUE</c>-column overlap guard (<c>II-11 §28</c>).</item>
///   <item><c>BUG-REV-007</c>: <see cref="PositionState{T}.Move"/> preserving <c>NoMatch = true</c> when stepping away
///     from a seek miss (<c>R-CURSOR-1 CUR-SEEK</c>, <c>evidence/w-04-key-navigation/seek-miss-position</c>).</item>
///   <item><c>BUG-REV-092</c> (item 2): <see cref="CollationLikePrefix"/> propagating multi-placeholder override offset
///     advance from <see cref="LocaleTextKeys.TryGetOverrideAdvance"/>.</item>
///   <item><c>BUG-REV-012</c>: <see cref="StoragePercentLanding.Approximate"/> <c>O(1)</c> page-pin bound on normal
///     in-range and clearly out-of-range <c>PercentPosition</c> assignments (<c>R-CURSOR-1 CUR-POP</c>,
///     <c>evidence/r-q72-polish-ready-gate/percent-position-partial-and-pages-accdb</c>).</item>
/// </list>
/// </summary>
public sealed class Wave133IsamCatComplexAutoNumRevTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedTsBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());

    // -------------------------------------------------------------------------
    // 1. Row-level shared ComplexAutoNumber (TDEF+28) in EditFrame (R-COMPLEX-1)
    // -------------------------------------------------------------------------

    [Fact]
    public void EditFrame_shares_row_level_ComplexAutoNumber_across_Tags_and_Docs_matching_f910b433a2()
    {
        // Reproduces evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put (f910b433a2.a1):
        // Table T has Tags (dbComplexText=109) + Docs (dbAttachment=101) and 2 rows ->
        // Row 0: Tags=1, Docs=1; Row 1: Tags=2, Docs=2; TDEF+28 (ComplexAutoNumber) = 2.
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var s = new MemoryTestSession(image);

        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();

        Assert.True(s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText, Size: 20), SchemaRoute.Dao),
            FixedTsBits).Succeeded);
        s.Close();

        Assert.True(s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Docs", NewFieldType.Attachment), SchemaRoute.Dao),
            FixedTsBits).Succeeded);
        s.Close();

        InsertRow(s, "T", "row-addnew");
        InsertRow(s, "T", "row-edit");
        s.Close();

        TableDefinition def = DecodeTableDef(s, "T");
        Assert.Equal(2u, def.RowCount);
        Assert.Equal(2u, def.ComplexAutoNumber);

        ColumnDescriptor tagsCol = def.Columns.Single(c => c.Name == "Tags");
        ColumnDescriptor docsCol = def.Columns.Single(c => c.Name == "Docs");
        var rowIds = new List<(int Tags, int Docs)>();
        using (TableCursor cur = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!)
        {
            while (!cur.Eof)
            {
                rowIds.Add(((int)cur.Read(tagsCol).Value.Integer, (int)cur.Read(docsCol).Value.Integer));
                if (cur.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        Assert.Equal([(1, 1), (2, 2)], rowIds);
    }

    [Fact]
    public void EditFrame_shares_row_level_ComplexAutoNumber_on_TMulti_3_cols_2_rows_matching_c152f0be3f()
    {
        // Reproduces evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator (c152f0be3f.a1 TMulti):
        // 3 dbComplexText columns and 2 rows -> row 0 has (1,1,1), row 1 has (2,2,2), TDEF+28 = 2 (NOT 4 or 6).
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var s = new MemoryTestSession(image);

        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "TMulti",
                [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)],
                SchemaRoute.Sql,
                [new NewIndex("PK_TMulti", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();

        foreach (string colName in new[] { "C1", "C2", "C3" })
        {
            Assert.True(s.Writer().AddField(
                s.Workspace,
                new AddFieldRequest("TMulti", new NewField(colName, NewFieldType.ComplexText, Size: 20), SchemaRoute.Dao),
                FixedTsBits).Succeeded);
            s.Close();
        }

        InsertRow(s, "TMulti", "r1");
        InsertRow(s, "TMulti", "r2");
        s.Close();

        TableDefinition def = DecodeTableDef(s, "TMulti");
        Assert.Equal(2u, def.RowCount);
        Assert.Equal(2u, def.ComplexAutoNumber);

        ColumnDescriptor c1 = def.Columns.Single(c => c.Name == "C1");
        ColumnDescriptor c2 = def.Columns.Single(c => c.Name == "C2");
        ColumnDescriptor c3 = def.Columns.Single(c => c.Name == "C3");
        var triples = new List<(int, int, int)>();
        using (TableCursor cur = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!)
        {
            while (!cur.Eof)
            {
                triples.Add(((int)cur.Read(c1).Value.Integer, (int)cur.Read(c2).Value.Integer, (int)cur.Read(c3).Value.Integer));
                if (cur.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        Assert.Equal([(1, 1, 1), (2, 2, 2)], triples);
    }

    [Fact]
    public void EnsureComplexColumnId_reuses_existing_sibling_complex_id_on_Edit()
    {
        // Insert a row with Tags=1, Docs=1 (TDEF+28=1), then enter Edit(), clear Docs to Null in-buffer
        // while sibling Tags still holds 1, and call EnsureComplexColumnId(Docs): must reuse Tags's
        // row-level ID (1) instead of allocating 2.
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var s = new MemoryTestSession(image);

        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "TReuse",
                [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)],
                SchemaRoute.Sql,
                [new NewIndex("PK_TReuse", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();

        Assert.True(s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("TReuse", new NewField("Tags", NewFieldType.ComplexText, Size: 20), SchemaRoute.Dao),
            FixedTsBits).Succeeded);
        s.Close();

        Assert.True(s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("TReuse", new NewField("Docs", NewFieldType.Attachment), SchemaRoute.Dao),
            FixedTsBits).Succeeded);
        s.Close();

        InsertRow(s, "TReuse", "r1");
        s.Close();
        Assert.Equal(1u, DecodeTableDef(s, "TReuse").ComplexAutoNumber);

        TableDefinition def = DecodeTableDef(s, "TReuse");
        using (MutationSemantics sem = MutationSemantics.Compile("TReuse", def, null, NoRules.Instance, D.IndexDescriptor))
        {
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
            using TableCursor cur = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!;
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            using var frame = new EditFrame(ctx, cur, s.Workspace);
            Assert.True(frame.Edit().Succeeded);
            ColumnDescriptor tags = def.Columns.Single(c => c.Name == "Tags");
            ColumnDescriptor docs = def.Columns.Single(c => c.Name == "Docs");
            Assert.Equal(1, (int)frame.Read(tags).Value.Integer);
            Assert.True(frame.AssignNative(docs, NativeValue.Null).Succeeded);
            Assert.Equal(NativeKind.Null, frame.Read(docs).Value.Kind);

            int? docsId = frame.EnsureComplexColumnId(docs);
            Assert.Equal(1, docsId);

            // Gate 4 Finding 1: a 0-valued complex cell must not short-circuit and return 0;
            // it must reuse the positive sibling complex ID (1) or allocate >= 1.
            Assert.True(frame.AssignNative(docs, new NativeValue(NativeKind.Long) { Integer = 0, Bits = 0 }).Succeeded);
            Assert.Equal(1, frame.EnsureComplexColumnId(docs));

            // If both complex cells hold 0, EnsureComplexColumnId allocates nextId >= 1 (2) and shares it.
            Assert.True(frame.AssignNative(tags, new NativeValue(NativeKind.Long) { Integer = 0, Bits = 0 }).Succeeded);
            Assert.True(frame.AssignNative(docs, new NativeValue(NativeKind.Long) { Integer = 0, Bits = 0 }).Succeeded);
            Assert.Equal(2, frame.EnsureComplexColumnId(tags));
            Assert.Equal(2, frame.EnsureComplexColumnId(docs));

            // Restore shared ID 1 before committing to verify TDEF+28 stays 1 on reuse.
            Assert.True(frame.AssignNative(tags, new NativeValue(NativeKind.Long) { Integer = 1, Bits = 1 }).Succeeded);
            Assert.True(frame.AssignNative(docs, new NativeValue(NativeKind.Long) { Integer = 1, Bits = 1 }).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
        }
        s.Close();
        Assert.Equal(1u, DecodeTableDef(s, "TReuse").ComplexAutoNumber);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-REV-035: SchemaWriter.CheckCore CHECK type match & FK/UNIQUE overlap
    // -------------------------------------------------------------------------

    [Fact]
    public void SchemaWriter_CheckCore_refuses_mismatched_CHECK_column_type_and_FK_UNIQUE_overlap()
    {
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var s = new MemoryTestSession(image);

        // Parent table for FK tests.
        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "Parent",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_Parent", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();

        // 1. CHECK Long literal on Text column -> refused.
        SchemaOutcome longOnText = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "BadChk1",
                [new NewField("ID", NewFieldType.Long), new NewField("Code", NewFieldType.Text, Size: 10)],
                SchemaRoute.Ado,
                [new NewIndex("PK_BadChk1", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_Bad1", "Code", "Code > 0")),
            FixedTsBits,
            FixedTsBits);
        Assert.False(longOnText.Succeeded);
        Assert.NotNull(longOnText.Refused);
        Assert.Contains("does not match Long literal", longOnText.Refused!.Value.NotWritten);

        // 2. CHECK Text literal on Long column -> refused.
        SchemaOutcome textOnLong = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "BadChk2",
                [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Ado,
                [new NewIndex("PK_BadChk2", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_Bad2", "V", "V <> 'bad'")),
            FixedTsBits,
            FixedTsBits);
        Assert.False(textOnLong.Succeeded);
        Assert.NotNull(textOnLong.Refused);
        Assert.Contains("does not match Text literal", textOnLong.Refused!.Value.NotWritten);

        // 3. CHECK expression column differs from CheckConstraint.ColumnName -> refused.
        SchemaOutcome wrongCol = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "BadChk3",
                [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long), new NewField("W", NewFieldType.Long)],
                SchemaRoute.Ado,
                [new NewIndex("PK_BadChk3", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_Bad3", "V", "W > 0")),
            FixedTsBits,
            FixedTsBits);
        Assert.False(wrongCol.Succeeded);
        Assert.NotNull(wrongCol.Refused);
        Assert.Contains("does not match 'V'", wrongCol.Refused!.Value.NotWritten);

        // 4. Unparseable CHECK expression -> refused.
        SchemaOutcome badExpr = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "BadChk4",
                [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Ado,
                [new NewIndex("PK_BadChk4", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_Bad4", "V", "V > 1.5")),
            FixedTsBits,
            FixedTsBits);
        Assert.False(badExpr.Succeeded);
        Assert.NotNull(badExpr.Refused);

        // 5. CREATE TABLE FOREIGN KEY overlapping a UNIQUE index on the same column -> refused cleanly.
        SchemaOutcome fkOverUnique = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "BadFkUq",
                [new NewField("ID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)],
                SchemaRoute.Ado,
                [
                    new NewIndex("PK_BadFkUq", ["ID"], PrimaryKey: true),
                    new NewIndex("UQ_BadFkUq_PID", ["PID"], PrimaryKey: false, Unique: true),
                ],
                ForeignKey: new NewForeignKey("FK_BadFkUq", ["PID"], "Parent", ["ID"])),
            FixedTsBits,
            FixedTsBits);
        Assert.False(fkOverUnique.Succeeded);
        Assert.NotNull(fkOverUnique.Refused);
        Assert.Contains("overlapping constraint 'UQ_BadFkUq_PID'", fkOverUnique.Refused!.Value.NotWritten);

        // 6. Verify no Type = 9 CHECK rows were persisted from any refused call.
        CatalogSnapshot catAfterRefusals = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        IReadOnlyList<CheckConstraintCatalogEntry>? checks = CheckConstraintCatalog.Read(s.Cache, D, catAfterRefusals, s.Pages, out string? chkFail);
        Assert.Null(chkFail);
        Assert.Empty(checks!);

        // 7. Valid ADO CREATE TABLE with matching Long CHECK and Text CHECK both succeed.
        SchemaOutcome goodLong = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "GoodLongChk",
                [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Ado,
                [new NewIndex("PK_GoodLongChk", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_GoodLong", "V", "V >= 0 AND V <= 100")),
            FixedTsBits,
            FixedTsBits);
        Assert.True(goodLong.Succeeded, goodLong.Refused?.NotWritten ?? goodLong.Accepted.Detail);
        s.Close();

        SchemaOutcome goodText = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "GoodTextChk",
                [new NewField("ID", NewFieldType.Long), new NewField("Code", NewFieldType.Text, Size: 10)],
                SchemaRoute.Ado,
                [new NewIndex("PK_GoodTextChk", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_GoodText", "Code", "  Code <> 'bad'  ")),
            FixedTsBits,
            FixedTsBits);
        Assert.True(goodText.Succeeded, goodText.Refused?.NotWritten ?? goodText.Accepted.Detail);
        s.Close();

        // Gate 4 Finding 2: persisted Type = 9 Connect expression is trimmed, matching AddCheckConstraint.
        CatalogSnapshot catAfterGood = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        IReadOnlyList<CheckConstraintCatalogEntry>? savedChecks = CheckConstraintCatalog.Read(s.Cache, D, catAfterGood, s.Pages, out string? savedFail);
        Assert.Null(savedFail);
        Assert.Contains(savedChecks!, c => c.Name == "CK_GoodText" && c.Expression == "Code <> 'bad'");
    }

    // -------------------------------------------------------------------------
    // 3. BUG-REV-007: PositionState<T>.Move(long) preserves NoMatch when stepping away
    // -------------------------------------------------------------------------

    [Fact]
    public void PositionState_Move_preserves_NoMatch_when_stepping_away_from_SeekMiss()
    {
        // R-CURSOR-1 CUR-SEEK (evidence/w-04-key-navigation/seek-miss-position):
        // Only a move that lands on a row, MoveFirst, or MoveLast clears NoMatch.
        var p = new PositionState<int>(new ListSource(3), forwardOnly: false);

        // SeekMissAfter (= / > / >= miss): Move(1) steps away -> sets EOF and KEEPS NoMatch = true.
        p.SeekMissed(afterDirection: true);
        Assert.True(p.NoMatch);
        Assert.False(p.Bof);
        Assert.False(p.Eof);

        Assert.Equal(MoveOutcome.ReachedBoundary, p.Move(1));
        Assert.True(p.NoMatch);
        Assert.False(p.Bof);
        Assert.True(p.Eof);

        // Second Move(1) -> NoCurrentRecord and STILL NoMatch = true.
        Assert.Equal(MoveOutcome.NoCurrentRecord, p.Move(1));
        Assert.True(p.NoMatch);
        Assert.True(p.Eof);

        // Move(0) -> NoCurrentRecord and STILL NoMatch = true.
        Assert.Equal(MoveOutcome.NoCurrentRecord, p.Move(0));
        Assert.True(p.NoMatch);

        // Move(-1) steps toward rows -> lands on last row (2) and clears NoMatch = false.
        Assert.Equal(MoveOutcome.Moved, p.Move(-1));
        Assert.False(p.NoMatch);
        Assert.Equal(2, p.Current);
        Assert.False(p.Bof);
        Assert.False(p.Eof);

        // SeekMissBefore (< / <= miss): Move(-1) steps away -> sets BOF and KEEPS NoMatch = true.
        p.SeekMissed(afterDirection: false);
        Assert.True(p.NoMatch);
        Assert.Equal(MoveOutcome.ReachedBoundary, p.Move(-1));
        Assert.True(p.NoMatch);
        Assert.True(p.Bof);
        Assert.False(p.Eof);

        // Second Move(-1) -> NoCurrentRecord and STILL NoMatch = true.
        Assert.Equal(MoveOutcome.NoCurrentRecord, p.Move(-1));
        Assert.True(p.NoMatch);

        // Move(1) steps toward rows -> lands on first row (0) and clears NoMatch = false.
        Assert.Equal(MoveOutcome.Moved, p.Move(1));
        Assert.False(p.NoMatch);
        Assert.Equal(0, p.Current);

        // FindFailed at EOF: failing Move(1) (NoCurrentRecord) must not clear NoMatch either.
        Assert.Equal(MoveOutcome.ReachedBoundary, p.Move(10));
        Assert.True(p.Eof);
        p.FindFailed();
        Assert.True(p.NoMatch);
        Assert.Equal(MoveOutcome.NoCurrentRecord, p.Move(1));
        Assert.True(p.NoMatch);
    }

    // -------------------------------------------------------------------------
    // 4. BUG-REV-092 (item 2): CollationLikePrefix multi-placeholder override offset
    // -------------------------------------------------------------------------

    [Fact]
    public void DatabaseCollation_Czech_dz_caron_positional_offset_matches_expanded_dz_and_distinguishes_interior_hyphen()
    {
        DatabaseCollation? czech = DatabaseCollation.For(new TextSortOrder(LocaleTextKeys.CzechId, 0, 0));
        Assert.NotNull(czech);

        // "ǆ-a" places '-' at positional offset 2 (matching "dž-a"), whereas "d-ž" places '-' at offset 1.
        // Before BUG-REV-092, "ǆ-a" used offset 1 and falsely compared equal to "d-ž" (and unequal to "dž-a").
        Assert.True(czech!.TryCompare("ǆ-a", "dž-a", out int eqOrder));
        Assert.Equal(0, eqOrder);

        Assert.True(czech.TryCompare("ǆ-a", "d-ž", out int diffOrder));
        Assert.True(diffOrder > 0, $"Expected 'ǆ-a' (offset 2) > 'd-ž' (offset 1), got {diffOrder}");
    }

    // -------------------------------------------------------------------------
    // 5. BUG-REV-012: StoragePercentLanding.Approximate O(1) page-pin bound
    // -------------------------------------------------------------------------

    [Fact]
    public void StoragePercentLanding_uses_O1_page_pins_on_multi_page_table_and_preserves_r_q72_q3_bounds()
    {
        // Replay evidence/r-q72-polish-ready-gate/percent-position-partial-and-pages-accdb (r-q72-q3 Big, 114 pages, 2048 rows).
        byte[] p0a = ReadQ3Handle("p0a");
        using (var rawFile = new MemoryDatabaseFile(p0a, D.PageSize))
        using (var ws = new TransactionCoordinator(new LockerId(1)))
        {
            var counting = new CountingPageSource(rawFile);
            var cache = new PageCache(counting, rawFile.Incarnation, D.PageSize, 256);
            TableDefinition bigDef = OpenTableDef(cache, rawFile.PageCount, "Big");
            ColumnDescriptor idCol = bigDef.Columns.Single(c => c.Name == "ID");
            var src = new PageSource(cache, ws);

            using TableCursor cur = TableCursor.Open(src, D, bigDef, rawFile.PageCount, rawFile.Incarnation, out TraversalFailure? curFail)!;
            Assert.Null(curFail);

            // Each normal in-range PercentPosition assignment on the 114-page table must read O(1) pages
            // (<= 2 uncached data pages), NOT scan all 114 pages.
            foreach ((float assign, int expectedId) in new (float, int)[]
            {
                (0f, 1),
                (49f, 962),
                (50f, 991),
                (51f, 1010),
                (100f, 2048),
            })
            {
                counting.ResetLoads();
                Assert.Null(cur.SetPercentPosition(assign));
                Assert.True(counting.LoadCount <= 2, $"SetPercentPosition({assign}) loaded {counting.LoadCount} pages on 114-page Big table (expected <= 2)");

                using RowView? rv = RowResolver.Resolve(src, D, cur.CurrentRow!.Value, out TraversalFailure? rvFail);
                Assert.Null(rvFail);
                Assert.Equal(expectedId, FieldDecoder.Read(rv!.Value, bigDef, idCol, src, D).Integer);
            }

            // Clearly out-of-range values (t <= -1 or t >= pages + 1, or non-finite) perform 0 page reads.
            foreach (float bad in new[] { -5f, 105f, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            {
                counting.ResetLoads();
                Assert.Equal(CursorFailure.OutOfRange, cur.SetPercentPosition(bad));
                Assert.Equal(0, counting.LoadCount);
            }
        }

        // Also verify r-q72-q3 M (28 owned pages, empty page 0, live=1 page): -1 -> OutOfRange, 101 -> valid, 103.6 -> OutOfRange (0 reads).
        byte[] p0b = ReadQ3Handle("p0b");
        using (var rawM = new MemoryDatabaseFile(p0b, D.PageSize))
        using (var wsM = new TransactionCoordinator(new LockerId(2)))
        {
            var countingM = new CountingPageSource(rawM);
            var cacheM = new PageCache(countingM, rawM.Incarnation, D.PageSize, 256);
            TableDefinition mDef = OpenTableDef(cacheM, rawM.PageCount, "M");
            var srcM = new PageSource(cacheM, wsM);
            using TableCursor mCur = TableCursor.Open(srcM, D, mDef, rawM.PageCount, rawM.Incarnation, out TraversalFailure? mFail)!;
            Assert.Null(mFail);

            countingM.ResetLoads();
            Assert.Equal(CursorFailure.OutOfRange, mCur.SetPercentPosition(103.6f));
            Assert.Equal(0, countingM.LoadCount);

            Assert.Equal(CursorFailure.OutOfRange, mCur.SetPercentPosition(-1f));
            Assert.Null(mCur.SetPercentPosition(101f));
        }

        // Empty table (0 owned pages): StoragePercentLanding.Approximate refuses every value with OutOfRange.
        byte[] emptyImg = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var sEmpty = new MemoryTestSession(emptyImg);
        Assert.True(sEmpty.Writer().CreateTable(
            sEmpty.Workspace,
            new CreateTableRequest("EmptyT", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
            FixedTsBits,
            FixedTsBits).Succeeded);
        sEmpty.Close();
        TableDefinition emptyDef = DecodeTableDef(sEmpty, "EmptyT");
        using ScanNavigator emptyNav = ScanNavigator.Open(new PageSource(sEmpty.Cache), D, emptyDef, sEmpty.Pages, out _)!;
        foreach (float pct in new[] { -0.5f, 0f, 50f, 100f, 100.5f })
        {
            Assert.Null(StoragePercentLanding.Approximate(emptyNav, pct, out CursorFailure? emptyRefusal));
            Assert.Equal(CursorFailure.OutOfRange, emptyRefusal);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new DirectoryNotFoundException("CalcDb.slnx not found above AppContext.BaseDirectory");
    }

    private static byte[] ReadQ3Handle(string handle)
    {
        string folder = Path.Combine(FindRepoRoot(), "evidence", "r-q72-polish-ready-gate", "percent-position-partial-and-pages-accdb");
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement bytes))
            {
                return Convert.FromHexString(bytes.GetString()!);
            }
        }
        throw new InvalidOperationException($"r-q72-q3: no {handle} read in record");
    }

    private static TableDefinition OpenTableDef(PageCache cache, ulong pages, string tableName)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == tableName);
        TableDefSegmentView? stream = TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? pin.Bytes.ToArray() : null, D, 16, out string? sFail);
        Assert.Null(sFail);
        TableDefinition? def = TableDefDecoder.Decode(stream!, (uint)entry.Id, D, out string? dFail);
        Assert.Null(dFail);
        return def!;
    }

    private static TableDefinition DecodeTableDef(MemoryTestSession s, string tableName)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg =>
        {
            using PagePin? p = s.Cache.Pin(pg).Pin;
            return p?.Bytes.ToArray();
        }, D, (int)s.Pages, out _)!;
        return TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
    }

    private static void InsertRow(MemoryTestSession s, string tableName, string name)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition def = DecodeTableDef(s, tableName);
        PropertyBlob? props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
        using MutationSemantics sem = MutationSemantics.Compile(entry.Name, def, props, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
        using TableCursor cursor = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!;
        using var frame = new EditFrame(ctx, cursor, s.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        ColumnDescriptor nameCol = def.Columns.Single(c => c.Name == "Name");
        Assert.True(frame.AssignNative(nameCol, new NativeValue(NativeKind.Text) { Text = name }).Succeeded);
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
    }

    private sealed class ListSource(int count) : IOrderedSource<int>
    {
        public int? Next(int? after) => (after ?? -1) + 1 < count ? (after ?? -1) + 1 : null;
        public int? Previous(int? before) => before is null ? (count > 0 ? count - 1 : null) : before > 0 ? before - 1 : null;
    }

    private sealed class CountingPageSource(IPageSource inner) : IPageSource
    {
        public int LoadCount { get; private set; }
        public void ResetLoads() => LoadCount = 0;

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            LoadCount++;
            return inner.Load(image, frame, unwanted);
        }

        public bool TryGetExtentPages(out ulong pageCount) => inner.TryGetExtentPages(out pageCount);
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private sealed class MemoryTestSession : IPublicationTarget, IDisposable
    {
        private readonly MemoryDatabaseFile _mem;
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public MemoryTestSession(byte[] image)
        {
            _mem = new MemoryDatabaseFile([.. image], D.PageSize);
            Cache = new PageCache(_mem, _mem.Incarnation, D.PageSize, 256);
            Pages = _mem.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return _mem;
        }

        public SchemaWriter Writer()
        {
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralSort);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
        }

        public void Dispose() => _mem.Dispose();
    }
}
