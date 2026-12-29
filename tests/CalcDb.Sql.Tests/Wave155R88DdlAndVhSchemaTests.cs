using System.IO.Compression;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 155 Track 2 (<c>R-COMPLEX-1</c>, <c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>R-FMT-1</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>ACE 16 <c>VersionHistory</c> schema parity in <c>SchemaWriter.ComplexAndLinks.cs</c>: from-scratch replay
/// of <c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c>
/// (<c>354891b4ce.a1</c> <c>after-cx-src-close</c> AND <see cref="DatabaseCompactor.Compact"/> ->
/// <c>after-cx-compact</c>) and <c>evidence/r-fix-cat-txn/create-cx-history-accdb</c> (<c>f1375ec3f6.a1</c>) with
/// <c>0</c>-finding <see cref="NativeImageComparison"/> parity (no GUID overrides!).</item>
/// <item>End-to-end kept-page replay of <c>evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb</c>
/// (<c>6b9988aeca.a1</c>, ALL kept <c>mdb-p1..mdb-p5</c> and <c>accdb-p1..accdb-p5</c> snapshots) with
/// <c>0</c>-finding <see cref="NativeImageComparison"/> across BOTH Jet 4 MDB and ACCDB:
/// <c>ALTER TABLE At ADD COLUMN X8 COUNTER</c>, <c>CREATE TABLE Cc11 (A LONG NOT NULL UNIQUE)</c>,
/// <c>CREATE TABLE [~T] (A LONG)</c>, and <c>CREATE TABLE Dt72 (K LONG, C NUMERIC)</c>.</item>
/// <item>Thorough negative-boundary guards ensuring unrecorded neighbours of all 4 DDL rules remain refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave155R88DdlAndVhSchemaTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private const string RFixCxHistorySha = "348cc538f83ba1b15d56e4f3a509ba8e8f586df9e3cf0b2cd34fd6593bf19d1a";
    private static readonly DateTime FixedTs = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedDateBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());

    private sealed class NoRules : IMutationRuleBinder
    {
        public static readonly NoRules Instance = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "no-default"; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "no-field-rule"; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = "no-table-rule"; return null; }
    }

    [Fact]
    public void VersionHistory_from_scratch_matches_r_fix_cat_txn_create_cx_history_accdb_with_zero_findings()
    {
        // evidence/r-fix-cat-txn/create-cx-history-accdb (f1375ec3f6.a1):
        // Create T, attach Memo Notes, set AppendOnly=True with default ACE 16 constants (no GUID overrides),
        // insert 3 rows and update Notes -> 0-finding NativeImageComparison parity!
        byte[] oracleBytes = LoadArtifactBySha(RFixCxHistorySha);
        byte[] startImg = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);

        using var db = new WritableSqlFixture(startImg);
        db.DateBitsProvider = () => FixedDateBits;

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Title TEXT(20))", db, DbFailOnError).Succeeded);

        SchemaOutcome addNotes = db.OpenSchemaWriter(out _)!.AddField(
            db.Workspace,
            new AddFieldRequest("T", new NewField("Notes", NewFieldType.Memo), SchemaRoute.Dao),
            FixedDateBits);
        Assert.True(addNotes.Succeeded, addNotes.Refused?.NotWritten ?? addNotes.Accepted.Detail);
        db.OnSchemaPublished(addNotes.ExtentPages);

        SchemaOutcome setAo = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(
            db.Workspace,
            "T",
            "Notes",
            appendOnly: true,
            FixedDateBits);
        Assert.True(setAo.Succeeded, setAo.Refused?.NotWritten ?? setAo.Accepted.Detail);
        db.OnSchemaPublished(setAo.ExtentPages);

        // Verify ACE 16 exact VersionHistory schema names and coordinates.
        CatalogSnapshot cat = OpenCatalog(db);
        TableDefinition tDef = db.Table("T")!;
        ColumnDescriptor vhCol = Assert.Single(tDef.Columns, c => c.Name == "VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880");
        Assert.Equal(NativeTypes.Complex, vhCol.TypeCode);
        Assert.Equal(0x20, vhCol.ExtendedFlags);
        LogicalIndex vhHostIdx = Assert.Single(tDef.LogicalIndexes, i => i.Name.StartsWith("VersionHistory_F5F8918F-0A3F-4D_", StringComparison.Ordinal));
        Assert.Matches("^VersionHistory_F5F8918F-0A3F-4D_[0-9A-F]{32}$", vhHostIdx.Name);

        CatalogEntry vhTypeEntry = Assert.Single(cat.Entries, e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
        TableDefinition vhTypeDef = ComplexColumnsCatalog.OpenFlatTable(db.Cache, D, vhTypeEntry.Id, out _)!;
        Assert.Equal(["Modified_F9B5E312-4155-4c59-9AAE-391C1B295827", "Notes"], [.. vhTypeDef.Columns.Select(c => c.Name)]);
        Assert.Equal(1, vhTypeDef.Columns[0].PhysicalNumber);
        Assert.Equal(1, vhTypeDef.Columns[0].VariableIndex);
        Assert.Equal(0, vhTypeDef.Columns[1].PhysicalNumber);
        Assert.Equal(0, vhTypeDef.Columns[1].VariableIndex);

        CatalogEntry vhFlatEntry = Assert.Single(cat.Entries, e => e.Name.Contains("_VersionHistory_", StringComparison.Ordinal));
        TableDefinition vhFlatDef = ComplexColumnsCatalog.OpenFlatTable(db.Cache, D, vhFlatEntry.Id, out _)!;
        ColumnDescriptor flatIdCol = Assert.Single(vhFlatDef.Columns, c => c.Name == "_VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880");
        Assert.Equal(3, flatIdCol.PhysicalNumber);
        Assert.Equal(0, flatIdCol.FixedOffset);
        Assert.Equal("_VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880", vhFlatDef.LogicalIndexes[0].Name);

        InsertAppendOnlyRow(db, "T", "one", "v1");
        InsertAppendOnlyRow(db, "T", "two", "w1");
        InsertAppendOnlyRow(db, "T", "three", "t1");
        UpdateAppendOnlyNotes(db, "T", "ID", 1, "v2");
        UpdateAppendOnlyNotes(db, "T", "ID", 1, "v3");
        UpdateAppendOnlyNotes(db, "T", "ID", 1, "v4");
        UpdateAppendOnlyNotes(db, "T", "ID", 2, "w2");
        UpdateAppendOnlyNotes(db, "T", "ID", 2, "w3");

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] candidateBytes = db.Image.Snapshot();

        AssertNativeImageMatched("r-fix-cat-txn/create-cx-history-accdb (f1375ec3f6.a1)", oracleBytes, candidateBytes);
    }

    [Fact]
    public void VersionHistory_from_scratch_matches_r_q77_TCx_after_src_close_and_after_compact_with_zero_findings()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1):
        // Create TCx with Attachment (Att), MultiValue (Tags), and AppendOnly Memo (Notes), populate rows + child rows,
        // delete p3_del -> 0-finding parity against after-cx-src-close AND after DatabaseCompactor.Compact against after-cx-compact!
        Dictionary<string, byte[]> r77Snaps = ReadR77Snapshots();
        byte[] oracleSrc = r77Snaps["after-cx-src-close"];
        byte[] oracleCompact = r77Snaps["after-cx-compact"];
        byte[] att1Raw = ExtractAttachmentRawPayload(oracleSrc, "q77-att1.txt");
        byte[] att2Raw = ExtractAttachmentRawPayload(oracleSrc, "q77-att2.txt");
        byte[] startImg = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);

        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w155-att-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string att1Path = Path.Combine(tempDir, "q77-att1.txt");
            string att2Path = Path.Combine(tempDir, "q77-att2.txt");
            File.WriteAllBytes(att1Path, att1Raw);
            File.WriteAllBytes(att2Path, att2Raw);

            using var db = new WritableSqlFixture(startImg);
            db.DateBitsProvider = () => FixedDateBits;

            Assert.True(ActionExecutor.Execute("CREATE TABLE TCx (Id COUNTER CONSTRAINT PK_TCx PRIMARY KEY, Title TEXT(20))", db, DbFailOnError).Succeeded);

            SchemaOutcome addAtt = db.OpenSchemaWriter(out _)!.AddField(
                db.Workspace,
                new AddFieldRequest("TCx", new NewField("Att", NewFieldType.Attachment), SchemaRoute.Dao),
                FixedDateBits);
            Assert.True(addAtt.Succeeded, addAtt.Refused?.NotWritten ?? addAtt.Accepted.Detail);
            db.OnSchemaPublished(addAtt.ExtentPages);

            SchemaOutcome addTags = db.OpenSchemaWriter(out _)!.AddField(
                db.Workspace,
                new AddFieldRequest("TCx", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                FixedDateBits);
            Assert.True(addTags.Succeeded, addTags.Refused?.NotWritten ?? addTags.Accepted.Detail);
            db.OnSchemaPublished(addTags.ExtentPages);

            SchemaOutcome addNotes = db.OpenSchemaWriter(out _)!.AddField(
                db.Workspace,
                new AddFieldRequest("TCx", new NewField("Notes", NewFieldType.Memo, AppendOnly: true), SchemaRoute.Dao),
                FixedDateBits);
            Assert.True(addNotes.Succeeded, addNotes.Refused?.NotWritten ?? addNotes.Accepted.Detail);
            db.OnSchemaPublished(addNotes.ExtentPages);

            InsertAppendOnlyRow(db, "TCx", "p1", "v1");
            InsertAppendOnlyRow(db, "TCx", "p2", "n2a");
            InsertAppendOnlyRow(db, "TCx", "p3_del", "n3");
            UpdateAppendOnlyNotes(db, "TCx", "Id", 1, "v2");
            UpdateAppendOnlyNotes(db, "TCx", "Id", 1, "v3");

            // Attach q77-att1.txt and Tags ('alpha', 'beta') to p1 (Id=1), and q77-att2.txt to p2 (Id=2).
            AppendAttachmentChildRow(db, "TCx", "Att", parentComplexKey: 1, att1Path);
            AppendComplexTextChildRow(db, "TCx", "Tags", parentComplexKey: 1, "alpha");
            AppendComplexTextChildRow(db, "TCx", "Tags", parentComplexKey: 1, "beta");
            AppendAttachmentChildRow(db, "TCx", "Att", parentComplexKey: 2, att2Path);

            Assert.True(ActionExecutor.Execute("DELETE FROM TCx WHERE Title = 'p3_del'", db, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            byte[] candidateSrc = db.Image.Snapshot();

            AssertNativeImageMatched("r-q77 TCx after-cx-src-close (354891b4ce.a1)", oracleSrc, candidateSrc);

            CompactResult compacted = DatabaseCompactor.Compact(
                candidateSrc,
                new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
                D);
            Assert.True(compacted.Succeeded, compacted.Detail);
            AssertNativeImageMatched("r-q77 TCx after-cx-compact (354891b4ce.a1)", oracleCompact, compacted.Image!);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void R_q88_ddl_4stops_mdb_matches_ace_p1_to_p5_with_zero_findings()
    {
        // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1, Jet 4 MDB)
        Dictionary<string, byte[]> snaps = ReadR88Snapshots("mdb");
        ReplayR88Sequence("r-q88 MDB", snaps, isJet4Mdb: true);
    }

    [Fact]
    public void R_q88_ddl_4stops_accdb_matches_ace_p1_to_p5_with_zero_findings()
    {
        // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1, ACCDB)
        Dictionary<string, byte[]> snaps = ReadR88Snapshots("accdb");
        ReplayR88Sequence("r-q88 ACCDB", snaps, isJet4Mdb: false);
    }

    private static void ReplayR88Sequence(string labelPrefix, Dictionary<string, byte[]> snaps, bool isJet4Mdb)
    {
        string prefix = isJet4Mdb ? "mdb" : "accdb";
        byte[] current = (byte[])snaps[$"{prefix}-p0"].Clone();

        // Step 1 (p1-at): CREATE TABLE At + 3 rows
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p1-at"], "At");
            Assert.True(ActionExecutor.Execute("CREATE TABLE At (ID LONG CONSTRAINT PK_At PRIMARY KEY, A TEXT(10), B LONG)", db1, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B) VALUES (1, 'abc', 1)", db1, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B) VALUES (2, 'def', 2)", db1, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B) VALUES (3, NULL, 3)", db1, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            current = db1.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} p1-at", snaps[$"{prefix}-p1-at"], current);
        }

        // Step 2 (p2-counter): ALTER TABLE At ADD COLUMN X8 COUNTER + INSERT row 4
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p2-counter"], "At");
            ActionOutcome alterOut = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN X8 COUNTER", db2, DbFailOnError);
            Assert.True(alterOut.Succeeded, alterOut.Failure?.ToString());

            TableDefinition atAfterAlter = db2.Table("At")!;
            ColumnDescriptor x8 = Assert.Single(atAfterAlter.Columns, c => c.Name == "X8");
            Assert.Equal(NativeTypes.Long, x8.TypeCode);
            Assert.True(x8.IsAutoNumber);
            Assert.Equal(3u, atAfterAlter.AutoNumber);
            Assert.Equal(1, atAfterAlter.AutoNumberIncrement);

            Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B) VALUES (4, 'ghi', 4)", db2, DbFailOnError).Succeeded);
            TableDefinition atAfterIns = ComplexColumnsCatalog.OpenFlatTable(db2.Cache, D, (int)atAfterAlter.FirstPage, out _)!;
            Assert.Equal(4u, atAfterIns.AutoNumber);

            IReadOnlyList<NativeVariant[]> atRows = QueryAll(db2, "SELECT ID, X8 FROM At ORDER BY ID", 2);
            Assert.Equal([(1L, 1L), (2L, 2L), (3L, 3L), (4L, 4L)], [.. atRows.Select(r => (r[0].Int64, r[1].Int64))]);

            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            current = db2.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} p2-counter", snaps[$"{prefix}-p2-counter"], current);
        }

        // Step 3 (p3-cc11): CREATE TABLE Cc11 (A LONG NOT NULL UNIQUE) + NULL->3314, 1->OK, 1->3022
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p3-cc11"], "Cc11");
            ActionOutcome createCc11 = ActionExecutor.Execute("CREATE TABLE Cc11 (A LONG NOT NULL UNIQUE)", db3, DbFailOnError);
            Assert.True(createCc11.Succeeded, createCc11.Failure?.ToString());

            TableDefinition cc11 = db3.Table("Cc11")!;
            LogicalIndex uqIdx = Assert.Single(cc11.LogicalIndexes);
            Assert.Matches("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", uqIdx.Name);
            Assert.Equal((byte)0, uqIdx.IndexType);
            Assert.Equal(0x81, cc11.PhysicalOf(uqIdx)!.Flags);

            ActionOutcome nullIns = ActionExecutor.Execute("INSERT INTO Cc11 (A) VALUES (NULL)", db3, DbFailOnError);
            Assert.False(nullIns.Succeeded);
            Assert.Equal(3314, nullIns.Failure?.Number);

            Assert.True(ActionExecutor.Execute("INSERT INTO Cc11 (A) VALUES (1)", db3, DbFailOnError).Succeeded);

            ActionOutcome dupIns = ActionExecutor.Execute("INSERT INTO Cc11 (A) VALUES (1)", db3, DbFailOnError);
            Assert.False(dupIns.Succeeded);
            Assert.Equal(3022, dupIns.Failure?.Number);

            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            current = db3.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} p3-cc11", snaps[$"{prefix}-p3-cc11"], current);
        }

        // Step 4 (p4-tilde): CREATE TABLE [~T] (A LONG) + INSERT 7
        using (var db4 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db4.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p4-tilde"], "~T");
            ActionOutcome createTilde = ActionExecutor.Execute("CREATE TABLE [~T] (A LONG)", db4, DbFailOnError);
            Assert.True(createTilde.Succeeded, createTilde.Failure?.ToString());

            CatalogEntry tildeEntry = OpenCatalog(db4).LocalTables(D).Single(e => e.Name == "~T");
            Assert.Equal(0, tildeEntry.Flags);
            Assert.True(ActionExecutor.Execute("INSERT INTO [~T] (A) VALUES (7)", db4, DbFailOnError).Succeeded);
            IReadOnlyList<NativeVariant[]> tildeRows = QueryAll(db4, "SELECT A FROM [~T]", 1);
            Assert.Equal(7L, Assert.Single(tildeRows)[0].Int64);

            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            current = db4.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} p4-tilde", snaps[$"{prefix}-p4-tilde"], current);
        }

        // Step 5 (p5-dt72): CREATE TABLE Dt72 (K LONG, C NUMERIC) + 2 rows
        using (var db5 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db5.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p5-dt72"], "Dt72");
            ActionOutcome createDt72 = ActionExecutor.Execute("CREATE TABLE Dt72 (K LONG, C NUMERIC)", db5, DbFailOnError);
            Assert.True(createDt72.Succeeded, createDt72.Failure?.ToString());

            TableDefinition dt72 = db5.Table("Dt72")!;
            ColumnDescriptor cCol = dt72.Columns[1];
            Assert.Equal("C", cCol.Name);
            Assert.Equal(NativeTypes.Double, cCol.TypeCode);
            Assert.Equal(8, cCol.Length);

            Assert.True(ActionExecutor.Execute("INSERT INTO Dt72 (K, C) VALUES (1, 123456789012345678)", db5, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Dt72 (K, C) VALUES (2, 12.34)", db5, DbFailOnError).Succeeded);
            IReadOnlyList<NativeVariant[]> dtRows = QueryAll(db5, "SELECT K, C FROM Dt72 ORDER BY K", 2);
            Assert.Equal(2, dtRows.Count);
            Assert.Equal(123456789012345680.0, dtRows[0][1].Double);
            Assert.Equal(12.34, dtRows[1][1].Double);

            Assert.Equal(MutationOpen.None, db5.Workspace.PublishCloseCommit(db5.Cache).Open);
            current = db5.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} p5-dt72", snaps[$"{prefix}-p5-dt72"], current);
        }
    }

    [Theory]
    [InlineData(EmptyAccdbSha)]
    [InlineData(EmptyMdbSha)]
    public void R_q88_negative_boundaries_keep_unrecorded_neighbours_refused_by_name(string emptySha)
    {
        using var db = new WritableSqlFixture(emptySha);

        // 1. ALTER TABLE ADD COLUMN COUNTER boundaries
        Assert.True(ActionExecutor.Execute("CREATE TABLE EmptyT (ID LONG CONSTRAINT PK_ET PRIMARY KEY)", db, DbFailOnError).Succeeded);
        // Empty table ADD COLUMN COUNTER is unrecorded -> refused by name.
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute("ALTER TABLE EmptyT ADD COLUMN C COUNTER", db, DbFailOnError).Failure?.NotModelled);

        Assert.True(ActionExecutor.Execute("CREATE TABLE PopT (ID LONG CONSTRAINT PK_PT PRIMARY KEY, A TEXT(10))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PopT (ID, A) VALUES (1, 'x')", db, DbFailOnError).Succeeded);
        // Seeded, NOT NULL, ADO, and BeginTrans ADD COLUMN COUNTER stay refused.
        Assert.Equal("NotModelled.DdlAlterTable",
            ActionExecutor.Execute("ALTER TABLE PopT ADD COLUMN C1 COUNTER(10, 1)", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlAlterTable",
            ActionExecutor.Execute("ALTER TABLE PopT ADD COLUMN C2 COUNTER NOT NULL", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlAlterTable",
            ActionExecutor.Execute("ALTER TABLE PopT ADD COLUMN C3 COUNTER", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);

        Assert.Null(db.Workspace.BeginTrans());
        Assert.Equal("NotModelled.TransactionalDdlOverlay",
            ActionExecutor.Execute("ALTER TABLE PopT ADD COLUMN C4 COUNTER", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal(MutationOpen.None, db.Workspace.Rollback().Open);

        // After adding one COUNTER, a second COUNTER fails ACE 3090 cleanly.
        Assert.True(ActionExecutor.Execute("ALTER TABLE PopT ADD COLUMN C COUNTER", db, DbFailOnError).Succeeded);
        ActionOutcome secondCounter = ActionExecutor.Execute("ALTER TABLE PopT ADD COLUMN C2 COUNTER", db, DbFailOnError);
        Assert.False(secondCounter.Succeeded);
        Assert.Equal(3090, secondCounter.Failure?.Number);

        // Table with dropped-column gap stays refused.
        Assert.True(ActionExecutor.Execute("CREATE TABLE DropGap (ID LONG CONSTRAINT PK_DG PRIMARY KEY, X LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO DropGap (ID, X) VALUES (1, 10)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE DropGap DROP COLUMN X", db, DbFailOnError).Succeeded);
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute("ALTER TABLE DropGap ADD COLUMN C COUNTER", db, DbFailOnError).Failure?.NotModelled);

        // Gate 4 Finding 2: deleted row slots and Memo/LVAL tables stay refused by name on ADD COLUMN COUNTER.
        Assert.True(ActionExecutor.Execute("CREATE TABLE DelSlot (ID LONG CONSTRAINT PK_DS PRIMARY KEY)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO DelSlot (ID) VALUES (1)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO DelSlot (ID) VALUES (2)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("DELETE FROM DelSlot WHERE ID = 1", db, DbFailOnError).Succeeded);
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute("ALTER TABLE DelSlot ADD COLUMN C COUNTER", db, DbFailOnError).Failure?.NotModelled);

        Assert.True(ActionExecutor.Execute("CREATE TABLE MemoT (ID LONG CONSTRAINT PK_MT PRIMARY KEY, M MEMO)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO MemoT (ID, M) VALUES (1, 'hi')", db, DbFailOnError).Succeeded);
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute("ALTER TABLE MemoT ADD COLUMN C COUNTER", db, DbFailOnError).Failure?.NotModelled);

        // Gate 4 Finding 2: multi-page table / FreeMap threshold (<= 2040 bytes free) stay refused by name.
        Assert.True(ActionExecutor.Execute("CREATE TABLE BigPage (ID LONG CONSTRAINT PK_BP PRIMARY KEY, S TEXT(255))", db, DbFailOnError).Succeeded);
        string pad200 = new('Z', 200);
        for (int i = 1; i <= 10; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO BigPage (ID, S) VALUES ({i}, '{pad200}')", db, DbFailOnError).Succeeded);
        }
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute("ALTER TABLE BigPage ADD COLUMN C COUNTER", db, DbFailOnError).Failure?.NotModelled);

        // 2. Standalone NOT NULL UNIQUE without PK:
        // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-accdb, long-unique-ddl-dao-mdb,
        // long-unique-ddl-ado-accdb, long-unique-ddl-ado-mdb (L7-L9) and text-unique-ddl-dao-accdb,
        // text-unique-ddl-dao-mdb (T6-T8) admit single-column Text/Long NOT NULL UNIQUE (multi-col table,
        // inline named/unnamed or table-level named, SQL/ADO, ACCDB/MDB); table-level unnamed NOT NULL UNIQUE,
        // 2-col NOT NULL UNIQUE, sibling NOT NULL, and LvProp > 64B spill stay refused.
        Assert.True(ActionExecutor.Execute("CREATE TABLE UqNnMulti (A LONG NOT NULL UNIQUE, B LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE UqNnNamed (A LONG NOT NULL CONSTRAINT UQ_A UNIQUE)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE UqNnTblNamed (A LONG NOT NULL, CONSTRAINT UQ_A2 UNIQUE (A))", db, DbFailOnError).Succeeded);
        Assert.Equal("NotModelled.DdlColumnNotNull",
            ActionExecutor.Execute("CREATE TABLE UqNnTbl (A LONG NOT NULL, UNIQUE (A))", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlColumnNotNull",
            ActionExecutor.Execute("CREATE TABLE UqNn2Col (A LONG NOT NULL, B LONG NOT NULL, UNIQUE (A, B))", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlColumnNotNull",
            ActionExecutor.Execute("CREATE TABLE UqNnSibling (A LONG UNIQUE, B LONG NOT NULL)", db, DbFailOnError).Failure?.NotModelled);
        Assert.True(ActionExecutor.Execute("CREATE TABLE UqNnAdo (A LONG NOT NULL UNIQUE)", db, DbFailOnError, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE UqNnText (A TEXT(10) NOT NULL UNIQUE)", db, DbFailOnError).Succeeded);
        // Long column name spilling LvProp past 64 bytes alongside standalone UNIQUE stays refused!
        string longCol = new('X', 30);
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute($"CREATE TABLE UqNnSpill ({longCol} LONG NOT NULL UNIQUE)", db, DbFailOnError).Failure?.NotModelled);

        // 3. Bare SQL NUMERIC boundaries
        Assert.Equal("NotModelled.DdlFieldType",
            ActionExecutor.Execute("CREATE TABLE NumUq (C NUMERIC UNIQUE)", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlFieldType",
            ActionExecutor.Execute("CREATE TABLE NumNull (C NUMERIC NULL)", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlColumnNotNull",
            ActionExecutor.Execute("CREATE TABLE NumNn (C NUMERIC NOT NULL)", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlFieldType",
            ActionExecutor.Execute("CREATE TABLE NumPk (C NUMERIC PRIMARY KEY)", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlAlterTable",
            ActionExecutor.Execute("ALTER TABLE PopT ADD COLUMN N NUMERIC", db, DbFailOnError).Failure?.NotModelled);
        // Parameterized NUMERIC(10, 2) on SQL fails 3290 as before.
        ActionOutcome numParam = ActionExecutor.Execute("CREATE TABLE NumP (C NUMERIC(10, 2))", db, DbFailOnError);
        Assert.False(numParam.Succeeded);
        Assert.Equal(3290, numParam.Failure?.Number);
    }

    [Fact]
    public void R_def_expr_sql_ddl_alter_column_forms_prefix_then_add_counter_and_3090_succeeds_cleanly()
    {
        // Replays the exact prefix from probes/r-def-expr-sql/ddl-alter-column-forms.question.json
        // (ADD X1, ADD X2 NOT NULL, ADD X4/X5, then ADD X8 COUNTER, then ADD X9 COUNTER -> 3090) and verifies
        // clean standalone NativeImageInspector verification + exact logical readback of all columns.
        const ushort VtNull = 1;
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE At (ID LONG CONSTRAINT PK_At PRIMARY KEY, A TEXT(10), B LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B) VALUES (1, 'abc', 1)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B) VALUES (2, 'def', 2)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B) VALUES (3, NULL, 3)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE At ADD X1 LONG", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE At ADD COLUMN X2 LONG NOT NULL", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE At ADD COLUMN X4 LONG, X5 LONG", db, DbFailOnError).Succeeded);
        ActionOutcome addX8 = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN X8 COUNTER", db, DbFailOnError);
        Assert.True(addX8.Succeeded, addX8.Failure?.ToString());

        ActionOutcome addX9 = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN X9 COUNTER", db, DbFailOnError);
        Assert.False(addX9.Succeeded);
        Assert.Equal(3090, addX9.Failure?.Number);

        List<(long Id, string? A, long B, bool X1Null, bool X2Null, bool X4Null, bool X5Null, long X8)> rows = [];
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT ID, A, B, X1, X2, X4, X5, X8 FROM At ORDER BY ID", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? openFail);
            Assert.Null(openFail);
            while (!cur!.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant vId, out _));
                Assert.True(cur.Read(1, out NativeVariant vA, out _));
                Assert.True(cur.Read(2, out NativeVariant vB, out _));
                Assert.True(cur.Read(3, out NativeVariant vX1, out _));
                Assert.True(cur.Read(4, out NativeVariant vX2, out _));
                Assert.True(cur.Read(5, out NativeVariant vX4, out _));
                Assert.True(cur.Read(6, out NativeVariant vX5, out _));
                Assert.True(cur.Read(7, out NativeVariant vX8, out _));
                string? aStr = vA.Vt == VtNull ? null : System.Runtime.InteropServices.Marshal.PtrToStringBSTR(vA.Pointer);
                rows.Add((vId.Int64, aStr, vB.Int64, vX1.Vt == VtNull, vX2.Vt == VtNull, vX4.Vt == VtNull, vX5.Vt == VtNull, vX8.Int64));
                if (cur.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        Assert.Equal(3, rows.Count);
        Assert.Equal((1L, "abc", 1L, true, true, true, true, 1L), rows[0]);
        Assert.Equal((2L, "def", 2L, true, true, true, true, 2L), rows[1]);
        Assert.Equal((3L, (string?)null, 3L, true, true, true, true, 3L), rows[2]);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D);
        Assert.DoesNotContain(report.Findings, f => f.Severity == StructuralSeverity.Fault);
    }

    [Fact]
    public void R_q88_exclusive_session_refuses_add_column_counter_and_notnull_unique()
    {
        byte[] seed;
        using (var setup = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", setup, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID) VALUES (1)", setup, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, setup.Workspace.PublishCloseCommit(setup.Cache).Open);
            seed = setup.Image.Snapshot();
        }

        using var db = new WritableSqlFixture(seed, exclusive: true);
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute("ALTER TABLE T ADD COLUMN C COUNTER", db, DbFailOnError).Failure?.NotModelled);
        Assert.Equal("NotModelled.SchemaWriter",
            ActionExecutor.Execute("CREATE TABLE UqExcl (A LONG NOT NULL UNIQUE)", db, DbFailOnError).Failure?.NotModelled);
    }

    private static CatalogSnapshot OpenCatalog(WritableSqlFixture db) =>
        CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _, readProperties: true)!;

    private static TableEditContext CreateAppendOnlyEditContext(WritableSqlFixture db, string tableName, out TableDefinition def)
    {
        CatalogSnapshot cat = OpenCatalog(db);
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        def = db.Table(tableName)!;
        PropertyBlob blob = PropertyBlob.Read(entry.Properties!, out _)!;
        MutationSemantics sem = MutationSemantics.Compile(entry.Name, def, blob, NoRules.Instance, D.IndexDescriptor);
        return new TableEditContext(sem, new StoredUniqueProbe(db.Cache, D, def, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, def, db.PageCount))
        {
            AfterRowMutation = (w, kind, newVals, oldVals) =>
                ComplexVersionHistory.RecordIfNeeded(
                    db.Cache, D, cat, db.PageCount, 1033, sem, entry.Id, NoRules.Instance, w, kind, newVals, oldVals,
                    nowDateBits: () => FixedDateBits),
        };
    }

    private static void InsertAppendOnlyRow(WritableSqlFixture db, string tableName, string title, string notes)
    {
        TableEditContext ctx = CreateAppendOnlyEditContext(db, tableName, out TableDefinition def);
        try
        {
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(db.Cache, db.Workspace), D, def, db.PageCount, forwardOnly: false, out _)!;
            using var frame = new EditFrame(ctx, cur, db.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(def.FindColumn("Title")!, new NativeValue(NativeKind.Text) { Text = title }).Succeeded);
            Assert.True(frame.AssignNative(def.FindColumn("Notes")!, new NativeValue(NativeKind.Text) { Text = notes }).Succeeded);
            UpdateOutcome ins = frame.Update();
            Assert.True(ins.Succeeded, ins.Detail ?? ins.Error?.ToString());
            db.OnSchemaPublished(db.PageCount);
        }
        finally
        {
            ctx.Semantics.Dispose();
        }
    }

    private static void UpdateAppendOnlyNotes(WritableSqlFixture db, string tableName, string idColName, int idValue, string newNotes)
    {
        TableEditContext ctx = CreateAppendOnlyEditContext(db, tableName, out TableDefinition def);
        try
        {
            ColumnDescriptor idCol = def.FindColumn(idColName)!;
            ColumnDescriptor notesCol = def.FindColumn("Notes")!;
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(db.Cache, db.Workspace), D, def, db.PageCount, forwardOnly: false, out _)!;
            using var frame = new EditFrame(ctx, cur, db.Workspace);
            bool found = false;
            for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                FieldResult idVal = cur.Read(idCol);
                if (idVal.Succeeded && idVal.Value.Kind == NativeKind.Long && idVal.Value.Integer == idValue)
                {
                    Assert.True(frame.Edit().Succeeded);
                    Assert.True(frame.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = newNotes }).Succeeded);
                    UpdateOutcome upd = frame.Update();
                    Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
                    db.OnSchemaPublished(db.PageCount);
                    found = true;
                    break;
                }
            }
            Assert.True(found, $"Row {idColName}={idValue} not found in {tableName}");
        }
        finally
        {
            ctx.Semantics.Dispose();
        }
    }

    private static Dictionary<string, byte[]> ReadR77Snapshots()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q77-lab-ready-gate",
            "compactor-complex-self-fk-insert-select-and-group-expr",
            "r-q77-lab-ready-gate.compactor-complex-self-fk-insert-select-and-group-expr.354891b4ce.a1.json");
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private static byte[] ExtractAttachmentRawPayload(byte[] oracleImage, string expectedFileName)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(oracleImage, D);
        InspectedTable attFlat = report.UserTables.Concat(report.SystemTables).Single(t => t.Entry.Name.EndsWith("_Att", StringComparison.OrdinalIgnoreCase));
        int nameIdx = attFlat.Definition.FindColumn("FileName")!.Ordinal;
        int dataIdx = attFlat.Definition.FindColumn("FileData")!.Ordinal;
        InspectedRow row = attFlat.Rows.Single(r => r.Values[nameIdx].Kind == NativeKind.Text && string.Equals(r.Values[nameIdx].Text, expectedFileName, StringComparison.OrdinalIgnoreCase));
        return AttachmentBlobCodec.ExtractRawPayload(row.Values[dataIdx].Bytes!);
    }

    private static void AppendAttachmentChildRow(WritableSqlFixture db, string hostTable, string complexColName, int parentComplexKey, string filePath)
    {
        byte[] encoded = HostSpillTestHelpers.EncodeAttachmentFromFile(filePath, out string fileName, out string fileType);
        CatalogSnapshot cat = OpenCatalog(db);
        CatalogEntry hostEntry = cat.LocalTables(D).Single(e => string.Equals(e.Name, hostTable, StringComparison.OrdinalIgnoreCase));
        ComplexColumnInfo cxInfo = ComplexColumnsCatalog.ReadForTable(db.Cache, D, cat, db.PageCount, hostEntry.Id, out _)!
            .Single(c => string.Equals(c.ColumnName, complexColName, StringComparison.OrdinalIgnoreCase));
        TableDefinition flatDef = ComplexColumnsCatalog.OpenFlatTable(db.Cache, D, cxInfo.FlatTableId, out _)!;

        using MutationSemantics sem = MutationSemantics.Compile(cxInfo.FlatTableName, flatDef, null, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(db.Cache, D, flatDef, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, flatDef, db.PageCount));
        using PopulationCursor cur = PopulationCursor.Open(new PageSource(db.Cache, db.Workspace), D, flatDef, db.PageCount, forwardOnly: false, out _)!;
        using var frame = new EditFrame(ctx, cur, db.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        foreach (ColumnDescriptor col in flatDef.Columns)
        {
            if (col.IsAutoNumber)
            {
                continue;
            }
            if (string.Equals(col.Name, "FileData", StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.LongBinary) { Bytes = encoded }).Succeeded);
            }
            else if (string.Equals(col.Name, "FileName", StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.Text) { Text = fileName }).Succeeded);
            }
            else if (string.Equals(col.Name, "FileType", StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.Text) { Text = fileType }).Succeeded);
            }
            else if (string.Equals(col.Name, "_" + complexColName, StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.Long) { Integer = parentComplexKey, Bits = unchecked((uint)parentComplexKey) }).Succeeded);
            }
        }
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
        db.OnSchemaPublished(db.PageCount);
    }

    private static void AppendComplexTextChildRow(WritableSqlFixture db, string hostTable, string complexColName, int parentComplexKey, string value)
    {
        CatalogSnapshot cat = OpenCatalog(db);
        CatalogEntry hostEntry = cat.LocalTables(D).Single(e => string.Equals(e.Name, hostTable, StringComparison.OrdinalIgnoreCase));
        ComplexColumnInfo cxInfo = ComplexColumnsCatalog.ReadForTable(db.Cache, D, cat, db.PageCount, hostEntry.Id, out _)!
            .Single(c => string.Equals(c.ColumnName, complexColName, StringComparison.OrdinalIgnoreCase));
        TableDefinition flatDef = ComplexColumnsCatalog.OpenFlatTable(db.Cache, D, cxInfo.FlatTableId, out _)!;

        using MutationSemantics sem = MutationSemantics.Compile(cxInfo.FlatTableName, flatDef, null, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(db.Cache, D, flatDef, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, flatDef, db.PageCount));
        using PopulationCursor cur = PopulationCursor.Open(new PageSource(db.Cache, db.Workspace), D, flatDef, db.PageCount, forwardOnly: false, out _)!;
        using var frame = new EditFrame(ctx, cur, db.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        foreach (ColumnDescriptor col in flatDef.Columns)
        {
            if (col.IsAutoNumber)
            {
                continue;
            }
            if (string.Equals(col.Name, "Value", StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.Text) { Text = value }).Succeeded);
            }
            else if (string.Equals(col.Name, "_" + complexColName, StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(frame.AssignNative(col, new NativeValue(NativeKind.Long) { Integer = parentComplexKey, Bits = unchecked((uint)parentComplexKey) }).Succeeded);
            }
        }
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
        db.OnSchemaPublished(db.PageCount);
    }

    private static IReadOnlyList<NativeVariant[]> QueryAll(WritableSqlFixture db, string sql, int colCount)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? openFail);
        Assert.Null(openFail);
        List<NativeVariant[]> rows = [];
        while (!cur!.Eof)
        {
            var vals = new NativeVariant[colCount];
            for (int i = 0; i < colCount; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                vals[i] = v;
            }
            rows.Add(vals);
            if (cur.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        return rows;
    }

    private static void AssertNativeImageMatched(string label, byte[] oracleBytes, byte[] candidateBytes)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D);
        if (verdict.Status != ComparisonStatus.Matched || verdict.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                verdict.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})"));
            Assert.Fail($"{label}: NativeImageComparison returned {verdict.Status} with {verdict.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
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

    private static Dictionary<string, byte[]> ReadR88Snapshots(string targetPrefix)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q88-ready-gate",
            "ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb",
            "r-q88-ready-gate.ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb.6b9988aeca.a1.json");
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        string expectedSuffix = targetPrefix == "mdb" ? ".mdb" : ".accdb";
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && lastLabel.StartsWith(targetPrefix + "-", StringComparison.Ordinal)
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private static byte[] LoadArtifactBySha(string sha256)
    {
        string path = Path.Combine(RepoRoot(), "evidence", "artifacts", sha256 + ".gz");
        using FileStream fs = File.OpenRead(path);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
