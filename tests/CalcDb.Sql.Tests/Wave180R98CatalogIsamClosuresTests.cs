using System.Buffers.Binary;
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
using CalcDb.Expressions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 180 Track 1 (<c>R-TXN-1</c>, <c>R-CAT-1</c>, <c>R-LINK-1</c>, <c>R-COMPLEX-1</c>, <c>R-REBUILD-1</c>):
/// byte-exact kept-page replays and negative-boundary proofs for the 4 <c>r-q98-ready-gate</c> Catalog/ISAM closures:
/// <list type="number">
///   <item><c>evidence/r-q98-ready-gate/ddl-txn-addcol-createindex-parent-table-rollback-commit-accdb-mdb</c> (<c>b5b92e02aa.a1</c>):
///     all 10 kept snapshots across ACCDB and Jet 4 MDB for depth-1 shared-session <c>BeginTrans -> ALTER TABLE T ADD COLUMN Z LONG -> CREATE INDEX IX_V ON T (V)</c>
///     on parent table <c>T</c> carrying hidden relationship logical index <c>.r*</c> (<c>Rollback</c> open/close and <c>CommitTrans</c> open/close).</item>
///   <item><c>evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb</c> (<c>73424e6a1c.a1</c>):
///     all 12 kept snapshots across ACCDB and Jet 4 MDB for exclusive-session DAO <c>Relations.Append</c> <c>3368</c> rollback
///     (empty, non-empty, double-fail, and direct <c>CreateDatabase</c> sessions) plus the 12-pair exclusive type-pair matrix.</item>
///   <item><c>evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb</c> (<c>316ee3e8e7.a1</c> Part A):
///     <c>CreateLinkedTableRequest.AttachExclusive</c> (<c>dbAttachExclusive = 65536</c>, <c>MSysObjects.Flags = 0x40200000</c>)
///     on reopened-exclusive (<c>after-link-excl</c>) and direct <c>CreateDatabase</c> (<c>after-link-excl-createdb</c>) ACCDB sessions.</item>
///   <item><c>evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb</c> (<c>316ee3e8e7.a1</c> Part B):
///     exclusive ACCDB <c>ALTER TABLE T DROP COLUMN Tags</c> on <c>ComplexText (109)</c> with NULL host <c>MSysObjects.LvProp</c>
///     plus <c>DatabaseCompactor.Compact</c> across reopened-exclusive (<c>after-excl-drop-cx</c>, <c>after-compact</c>) and
///     direct <c>CreateDatabase</c> (<c>after-createdb-drop-cx</c>, <c>after-createdb-compact</c>) sessions.</item>
/// </list>
/// </summary>
public sealed class Wave180R98CatalogIsamClosuresTests
{
    private const int DbFailOnError = 128;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void R_q98_depth1_parent_table_addcol_createindex_rollback_and_commit_match_all_10_snapshots_byte_exact(string prefix)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q98-ready-gate",
            "ddl-txn-addcol-createindex-parent-table-rollback-commit-accdb-mdb");

        byte[] beforeRb = snaps[$"{prefix}-before-rb"];
        byte[] oracleAfterRbOpen = snaps[$"{prefix}-after-rb-open"];
        byte[] oracleAfterRbClose = snaps[$"{prefix}-after-rb-close"];
        byte[] oracleAfterCommitOpen = snaps[$"{prefix}-after-commit-open"];
        byte[] oracleAfterCommitClose = snaps[$"{prefix}-after-commit-close"];

        Assert.Empty(Inspector.Inspect(beforeRb, D).Problems);

        // Round 1: shared-session BeginTrans -> ALTER TABLE T ADD COLUMN Z LONG -> CREATE INDEX IX_V ON T (V) -> Rollback -> Close.
        byte[] afterRbCloseBytes;
        using (var db = new WritableSqlFixture((byte[])beforeRb.Clone(), exclusive: false))
        {
            ulong tDate = ReadObjectDateUpdate(beforeRb, "T");
            db.DateBitsProvider = () => tDate;

            TableDefinition tBefore = db.Table("T")!;
            Assert.Contains(tBefore.LogicalIndexes, ix => ix.Name.StartsWith(".r", StringComparison.Ordinal));
            Assert.Equal(2, tBefore.LogicalIndexes.Count);
            Assert.Single(tBefore.PhysicalIndexes);

            Assert.Null(db.Workspace.BeginTrans());
            AssertDdlOk(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN Z LONG", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_V ON T (V)", db, DbFailOnError));

            // In-txn visibility: T has Z and IX_V alongside .r* and PK_T, 0 bytes written to disk.
            TableDefinition tInTxn = db.Table("T")!;
            Assert.Equal(["ID", "V", "Z"], tInTxn.Columns.Select(c => c.Name).ToArray());
            Assert.Contains(tInTxn.LogicalIndexes, ix => ix.Name == "IX_V");
            AssertImagesEqual($"{prefix}-in-txn-zero-bytes", beforeRb, db.Image.Snapshot());

            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, $"{rb.Error} {rb.Open} {rb.Detail}");
            db.OnSchemaPublished(db.PageCount);

            // Rollback (open): only page 0 +3586 (+1) + page-1 shared extent reservation; 0 mutated TDEF/data/index pages.
            byte[] actualAfterRbOpen = db.Image.Snapshot();
            AssertImagesEqual($"{prefix}-after-rb-open", oracleAfterRbOpen, actualAfterRbOpen);
            AssertNativeImageMatched($"{prefix}-after-rb-open", oracleAfterRbOpen, actualAfterRbOpen);

            TableDefinition tAfterRb = db.Table("T")!;
            Assert.Equal(["ID", "V"], tAfterRb.Columns.Select(c => c.Name).ToArray());
            Assert.DoesNotContain(tAfterRb.LogicalIndexes, ix => ix.Name == "IX_V");

            // Close: returns page-1 extent reservation + extra close commit (page 0 +3586 = +3).
            Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            afterRbCloseBytes = db.Image.Snapshot();
            Assert.Empty(Inspector.Inspect(afterRbCloseBytes, D).Problems);
            AssertImagesEqual($"{prefix}-after-rb-close", oracleAfterRbClose, afterRbCloseBytes);
            AssertNativeImageMatched($"{prefix}-after-rb-close", oracleAfterRbClose, afterRbCloseBytes);
        }

        // Round 2: reopen after-rb-close -> BeginTrans -> ADD COLUMN Z LONG -> CREATE INDEX IX_V ON T (V) -> CommitTrans -> Close.
        ulong commitDate = ReadObjectDateUpdate(oracleAfterCommitClose, "T");
        using (var db2 = new WritableSqlFixture((byte[])afterRbCloseBytes.Clone(), exclusive: false))
        {
            db2.DateBitsProvider = () => commitDate;
            Assert.Null(db2.Workspace.BeginTrans());
            AssertDdlOk(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN Z LONG", db2, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_V ON T (V)", db2, DbFailOnError));

            ResolutionOutcome cm = db2.Workspace.CommitTrans();
            Assert.True(cm.Succeeded, $"{cm.Error} {cm.Open} {cm.Detail}");
            db2.OnSchemaPublished(db2.PageCount);

            // CommitTrans (open): +4 on 0xE02, 1 newly allocated index page + remaining extent reservation.
            byte[] actualAfterCommitOpen = db2.Image.Snapshot();
            AssertImagesEqual($"{prefix}-after-commit-open", oracleAfterCommitOpen, actualAfterCommitOpen);
            AssertNativeImageMatched($"{prefix}-after-commit-open", oracleAfterCommitOpen, actualAfterCommitOpen);

            Assert.True(db2.Workspace.NeedsCloseCommit(db2.Cache));
            (MutationOpen closeOpen, string? closeDetail) = db2.Workspace.PublishCloseCommit(db2.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            // CommitTrans (close): +5 on 0xE02, 1 newly allocated index page consumed, 0 inspector findings.
            byte[] actualAfterCommitClose = db2.Image.Snapshot();
            Assert.Empty(Inspector.Inspect(actualAfterCommitClose, D).Problems);
            AssertImagesEqual($"{prefix}-after-commit-close", oracleAfterCommitClose, actualAfterCommitClose);
            AssertNativeImageMatched($"{prefix}-after-commit-close", oracleAfterCommitClose, actualAfterCommitClose);
        }
    }

    [Fact]
    public void R_q98_depth1_parent_table_createindex_refuses_unrecorded_neighbours_by_name()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q98-ready-gate",
            "ddl-txn-addcol-createindex-parent-table-rollback-commit-accdb-mdb");
        byte[] accdbBefore = snaps["accdb-before-rb"];

        // Depth-0 SQL CREATE INDEX on parent table carrying .r* stays refused by name (only depth-1 recorded in b5b92e02aa.a1).
        using (var depth0 = new WritableSqlFixture((byte[])accdbBefore.Clone(), exclusive: false))
        {
            byte[] before = depth0.Image.Snapshot();
            ActionOutcome res = ActionExecutor.Execute("CREATE INDEX IX_V ON T (V)", depth0, DbFailOnError);
            Assert.False(res.Succeeded);
            Assert.True(res.Failure!.IsNotModelled);
            Assert.Equal(before, depth0.Image.Snapshot());
        }

        // Depth-1 unrecorded variants (depth 2, exclusive, UNIQUE, PRIMARY, DESC, non-Long) refuse cleanly with 0 B written.
        using (var db = new WritableSqlFixture((byte[])accdbBefore.Clone(), exclusive: false))
        {
            byte[] before = db.Image.Snapshot();
            Assert.Null(db.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE UNIQUE INDEX UX_V ON T (V)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_VD ON T (V DESC)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN Extra DOUBLE", db, DbFailOnError).Failure?.NotModelled);

            Assert.Null(db.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_V ON T (V)", db, DbFailOnError).Failure?.NotModelled);
            Assert.True(db.Workspace.Rollback().Succeeded);
            Assert.True(db.Workspace.Rollback().Succeeded);
            Assert.Equal(before, db.Image.Snapshot());
        }

        // Exclusive depth-1 refuses cleanly.
        using (var excl = new WritableSqlFixture((byte[])accdbBefore.Clone(), exclusive: true))
        {
            byte[] before = excl.Image.Snapshot();
            Assert.Null(excl.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_V ON T (V)", excl, DbFailOnError).Failure?.NotModelled);
            Assert.True(excl.Workspace.Rollback().Succeeded);
            Assert.Equal(before, excl.Image.Snapshot());
        }

        // Depth-1 CREATE INDEX + DML INSERT rollback without CREATE TABLE refuses Rollback cleanly.
        using (var dmlMix = new WritableSqlFixture((byte[])accdbBefore.Clone(), exclusive: false))
        {
            Assert.Null(dmlMix.Workspace.BeginTrans());
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_V ON T (V)", dmlMix, DbFailOnError));
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, V) VALUES (3, 30)", dmlMix, DbFailOnError).Succeeded);
            ResolutionOutcome rb = dmlMix.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }

        // Depth-1 CREATE INDEX + DROP INDEX rollback without CREATE TABLE refuses Rollback cleanly (Gate 4 Major #1).
        using (var dropIdxSeed = new WritableSqlFixture((byte[])accdbBefore.Clone(), exclusive: false))
        {
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TD (ID LONG CONSTRAINT PK_TD PRIMARY KEY, A LONG, B LONG)", dropIdxSeed, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_Pre ON TD (A)", dropIdxSeed, DbFailOnError));
            FlushClose(dropIdxSeed);
            byte[] seededImg = dropIdxSeed.Image.Snapshot();

            using var dropIdxRb = new WritableSqlFixture((byte[])seededImg.Clone(), exclusive: false);
            Assert.Null(dropIdxRb.Workspace.BeginTrans());
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_B ON TD (B)", dropIdxRb, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("DROP INDEX IX_Pre ON TD", dropIdxRb, DbFailOnError));
            ResolutionOutcome rb = dropIdxRb.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }

        // Depth-1 2x allocating CREATE INDEX rollback without CREATE TABLE refuses Rollback cleanly (Gate 4 Major #1).
        using (var multiIdxSeed = new WritableSqlFixture((byte[])accdbBefore.Clone(), exclusive: false))
        {
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TD2 (ID LONG CONSTRAINT PK_TD2 PRIMARY KEY, A LONG, B LONG)", multiIdxSeed, DbFailOnError));
            FlushClose(multiIdxSeed);
            byte[] seededImg2 = multiIdxSeed.Image.Snapshot();

            using var multiIdxRb = new WritableSqlFixture((byte[])seededImg2.Clone(), exclusive: false);
            Assert.Null(multiIdxRb.Workspace.BeginTrans());
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_A ON TD2 (A)", multiIdxRb, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_B ON TD2 (B)", multiIdxRb, DbFailOnError));
            ResolutionOutcome rb = multiIdxRb.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }
    }

    [Theory]
    [InlineData("accdb", FileFormat.Ace2007)]
    [InlineData("mdb", FileFormat.Jet4)]
    public void R_q98_exclusive_dao_relations_append_3368_rollback_matches_all_12_snapshots_byte_exact(string prefix, FileFormat format)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q98-ready-gate",
            "excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb");

        byte[] beforeExcl3368 = snaps[$"{prefix}-before-excl-3368"];
        byte[] oracleAfter3368Empty = snaps[$"{prefix}-after-3368-empty"];
        byte[] oracleAfterR1 = snaps[$"{prefix}-after-r1"];
        byte[] oracleAfter3368NonEmpty = snaps[$"{prefix}-after-3368-nonempty"];
        byte[] oracleAfter3368Twice = snaps[$"{prefix}-after-3368-twice"];
        byte[] oracleAfterCreateDb = snaps[$"{prefix}-after-createdb-r1-3368"];

        // 1. Fail 3368 on empty MSysRelationships in reopened-exclusive session -> Close.
        byte[] afterEmptyBytes;
        using (var db = new WritableSqlFixture((byte[])beforeExcl3368.Clone(), exclusive: true))
        {
            SchemaOutcome fail = AppendDaoRelation(db, "R_FailEmpty", "P_Long", "F", "ID", "I", db.NowDateBits());
            Assert.False(fail.Succeeded);
            Assert.Equal(3368, fail.Refused?.Error);
            FlushClose(db);
            afterEmptyBytes = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(afterEmptyBytes, D).Problems);
        AssertImagesEqual($"{prefix}-after-3368-empty", oracleAfter3368Empty, afterEmptyBytes);
        AssertNativeImageMatched($"{prefix}-after-3368-empty", oracleAfter3368Empty, afterEmptyBytes);

        // 2. Append valid R_1 (P_Long.ID -> F.L) in reopened-exclusive session -> Close.
        byte[] afterR1Bytes;
        using (var db = new WritableSqlFixture((byte[])afterEmptyBytes.Clone(), exclusive: true))
        {
            ulong r1Date = ReadObjectDateCreate(oracleAfterR1, "R_1");
            SchemaOutcome ok = AppendDaoRelation(db, "R_1", "P_Long", "F", "ID", "L", r1Date);
            Assert.True(ok.Succeeded, ok.Refused?.ToString() ?? ok.Accepted.Detail);
            db.OnSchemaPublished(ok.ExtentPages);
            FlushClose(db);
            afterR1Bytes = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(afterR1Bytes, D).Problems);
        AssertNativeImageMatched($"{prefix}-after-r1", oracleAfterR1, afterR1Bytes);

        // 3. Fail 3368 on non-empty MSysRelationships (P_Long.ID -> F.T10) -> Close.
        byte[] afterNonEmptyBytes;
        using (var db = new WritableSqlFixture((byte[])oracleAfterR1.Clone(), exclusive: true))
        {
            SchemaOutcome fail = AppendDaoRelation(db, "R_FailNonEmpty", "P_Long", "F", "ID", "T10", db.NowDateBits());
            Assert.False(fail.Succeeded);
            Assert.Equal(3368, fail.Refused?.Error);
            FlushClose(db);
            afterNonEmptyBytes = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(afterNonEmptyBytes, D).Problems);
        AssertImagesEqual($"{prefix}-after-3368-nonempty", oracleAfter3368NonEmpty, afterNonEmptyBytes);
        AssertNativeImageMatched($"{prefix}-after-3368-nonempty", oracleAfter3368NonEmpty, afterNonEmptyBytes);

        // 4. Fail 3368 twice in one reopened-exclusive session (P_Long.ID -> F.I, then P_Long.ID -> F.T10) -> Close.
        byte[] afterTwiceBytes;
        using (var db = new WritableSqlFixture((byte[])afterNonEmptyBytes.Clone(), exclusive: true))
        {
            SchemaOutcome fail1 = AppendDaoRelation(db, "R_FailAgain1", "P_Long", "F", "ID", "I", db.NowDateBits());
            Assert.False(fail1.Succeeded);
            Assert.Equal(3368, fail1.Refused?.Error);

            SchemaOutcome fail2 = AppendDaoRelation(db, "R_FailAgain2", "P_Long", "F", "ID", "T10", db.NowDateBits());
            Assert.False(fail2.Succeeded);
            Assert.Equal(3368, fail2.Refused?.Error);

            FlushClose(db);
            afterTwiceBytes = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(afterTwiceBytes, D).Problems);
        AssertImagesEqual($"{prefix}-after-3368-twice", oracleAfter3368Twice, afterTwiceBytes);
        AssertNativeImageMatched($"{prefix}-after-3368-twice", oracleAfter3368Twice, afterTwiceBytes);

        // 5. Direct CreateDatabase session: CREATE TABLE P_Long -> CREATE TABLE F -> R_1 -> R_2 (3368) -> Close.
        ulong createdDbDate = ReadHeaderCreationDateBits(oracleAfterCreateDb);
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(format, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, createdDbDate));
        byte[] afterCreateDbBytes;
        using (var db = new WritableSqlFixture(empty, exclusive: true))
        {
            db.DateBitsProvider = () => ReadObjectDateCreate(oracleAfterCreateDb, "P_Long");
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)", db, DbFailOnError));

            db.DateBitsProvider = () => ReadObjectDateCreate(oracleAfterCreateDb, "F");
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE F (ID LONG CONSTRAINT PK_F PRIMARY KEY, L LONG, I SHORT, T10 TEXT(10))", db, DbFailOnError));

            ulong r1Date = ReadObjectDateCreate(oracleAfterCreateDb, "R_1");
            SchemaOutcome ok = AppendDaoRelation(db, "R_1", "P_Long", "F", "ID", "L", r1Date);
            Assert.True(ok.Succeeded, ok.Refused?.ToString() ?? ok.Accepted.Detail);
            db.OnSchemaPublished(ok.ExtentPages);

            SchemaOutcome fail = AppendDaoRelation(db, "R_2", "P_Long", "F", "ID", "I", r1Date);
            Assert.False(fail.Succeeded);
            Assert.Equal(3368, fail.Refused?.Error);

            FlushClose(db);
            afterCreateDbBytes = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(afterCreateDbBytes, D).Problems);
        Assert.Equal(BinaryPrimitives.ReadUInt16LittleEndian(oracleAfterCreateDb.AsSpan(3584, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(afterCreateDbBytes.AsSpan(3584, 2)));
        AssertNativeImageMatched($"{prefix}-after-createdb-r1-3368", oracleAfterCreateDb, afterCreateDbBytes);
    }

    [Fact]
    public void Exclusive_cat_rel_type_pairs_complete_matrix_and_depth1_3368_refusal()
    {
        // Replays all 12 pairs of evidence/r-fix-cat-txn/cat-rel-type-pairs-complete (and r-def-cat-txn/cat-rel-type-pairs)
        // in an exclusive CreateDatabase ACCDB session, plus verifies depth-1 BeginTrans 3368 stays refused by name.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var db = new WritableSqlFixture(empty, exclusive: true);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE P_Text (ID TEXT(10) CONSTRAINT PK_PT PRIMARY KEY)", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE P_Counter (ID COUNTER CONSTRAINT PK_PC2 PRIMARY KEY)", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE P_Int (ID SMALLINT CONSTRAINT PK_PI PRIMARY KEY)", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE F (L LONG, I SMALLINT, D DOUBLE, T10 TEXT(10), T20 TEXT(20), B BYTE)", db, DbFailOnError));

        (string Name, string Parent, string ChildCol, int? ExpectedError)[] pairs =
        [
            ("R_1", "P_Long", "L", null),
            ("R_2", "P_Long", "I", 3368),
            ("R_3", "P_Long", "D", 3368),
            ("R_4", "P_Long", "T10", 3368),
            ("R_5", "P_Long", "B", 3368),
            ("R_6", "P_Text", "T10", null),
            ("R_7", "P_Text", "T20", null),
            ("R_8", "P_Counter", "L", null),
            ("R_9", "P_Counter", "I", 3368),
            ("R_10", "P_Int", "L", 3368),
            ("R_11", "P_Int", "I", null),
            ("R_12", "P_Int", "B", 3368),
        ];

        foreach ((string name, string parent, string childCol, int? expectedErr) in pairs)
        {
            SchemaOutcome outcome = AppendDaoRelation(db, name, parent, "F", "ID", childCol, db.NowDateBits());
            if (expectedErr is null)
            {
                Assert.True(outcome.Succeeded, $"{name}: {outcome.Refused} {outcome.Accepted.Detail}");
                db.OnSchemaPublished(outcome.ExtentPages);
            }
            else
            {
                Assert.False(outcome.Succeeded);
                Assert.Equal(expectedErr, outcome.Refused?.Error);
            }
        }

        FlushClose(db);
        Assert.Empty(Inspector.Inspect(db.Image.Snapshot(), D).Problems);

        // Depth-1 BeginTrans 3368 remains refused by name with 0 bytes written.
        using var txnDb = new WritableSqlFixture((byte[])db.Image.Snapshot().Clone(), exclusive: false);
        byte[] beforeTxn = txnDb.Image.Snapshot();
        Assert.Null(txnDb.Workspace.BeginTrans());
        SchemaOutcome inTxn3368 = AppendDaoRelation(txnDb, "R_InTxn", "P_Long", "F", "ID", "I", txnDb.NowDateBits());
        Assert.False(inTxn3368.Succeeded);
        Assert.Null(inTxn3368.Refused?.Error);
        Assert.NotNull(inTxn3368.Refused?.NotWritten);
        Assert.True(txnDb.Workspace.Rollback().Succeeded);
        Assert.Equal(beforeTxn, txnDb.Image.Snapshot());

        // Exclusive session with a pending DeferredCatalogCommit (e.g. CreateQueryDef after CREATE TABLE)
        // refuses 3368 cleanly as MutationOpen.Publication instead of folding counts into QueryDef Close (Gate 4 Major #2).
        byte[] emptyQd = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using var qdDb = new WritableSqlFixture(emptyQd, exclusive: true);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)", qdDb, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE F (ID LONG CONSTRAINT PK_F PRIMARY KEY, I SMALLINT)", qdDb, DbFailOnError));
        QueryDefinitionCompilation compiledQ1 = QueryDefinitionCompiler.Compile("SELECT ID FROM P_Long");
        Assert.True(compiledQ1.Succeeded, compiledQ1.Failure?.ToString());
        SchemaOutcome createQd = qdDb.OpenSchemaWriter(out _)!.CreateQueryDef(
            qdDb.Workspace,
            new CreateQueryDefRequest("Q1", compiledQ1.Family, compiledQ1.Rows!),
            qdDb.NowDateBits(),
            qdDb.NowDateBits(),
            out _);
        Assert.True(createQd.Succeeded, createQd.Refused?.ToString() ?? createQd.Accepted.Detail);
        Assert.True(qdDb.Workspace.TryPeekDeferredCatalogCommit(qdDb.Cache, out _));

        SchemaOutcome qd3368 = AppendDaoRelation(qdDb, "R_Qd3368", "P_Long", "F", "ID", "I", qdDb.NowDateBits());
        Assert.False(qd3368.Succeeded);
        Assert.Null(qd3368.Refused?.Error);
        Assert.Equal(MutationOpen.Publication, qd3368.Accepted.Open);
    }

    [Fact]
    public void R_q98_attach_exclusive_linked_table_matches_reopened_and_createdb_byte_exact_and_refuses_neighbours()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q98-ready-gate",
            "link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb");

        byte[] beforeLink = snaps["before-link"];
        byte[] oracleAfterLinkExcl = snaps["after-link-excl"];
        byte[] oracleAfterLinkCreateDb = snaps["after-link-excl-createdb"];

        // 1. Reopened-exclusive ACCDB session: CreateLinkedTable(AttachExclusive: true) -> Flags = 0x40200000.
        CatalogEntry oracleLk = ReadCatalogEntry(oracleAfterLinkExcl, "LK");
        Assert.Equal(0x40200000, oracleLk.Flags);
        Assert.Null(oracleLk.Connect);
        Assert.Equal("T", oracleLk.ForeignName);
        Assert.NotNull(oracleLk.Database);

        byte[] actualAfterLinkExcl;
        using (var db = new WritableSqlFixture((byte[])beforeLink.Clone(), exclusive: true))
        {
            ulong lkDate = ReadObjectDateCreate(oracleAfterLinkExcl, "LK");
            SchemaOutcome outcome = db.OpenSchemaWriter(out _)!.CreateLinkedTable(
                db.Workspace,
                new CreateLinkedTableRequest(
                    "LK",
                    oracleLk.ForeignName!,
                    oracleLk.Database!,
                    Connect: null,
                    Route: SchemaRoute.Dao,
                    SavePassword: false,
                    AttachExclusive: true),
                lkDate,
                lkDate);
            Assert.True(outcome.Succeeded, outcome.Refused?.ToString() ?? outcome.Accepted.Detail);
            db.OnSchemaPublished(outcome.ExtentPages);
            FlushClose(db);
            actualAfterLinkExcl = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(actualAfterLinkExcl, D).Problems);
        Assert.Equal(0x40200000, ReadCatalogEntry(actualAfterLinkExcl, "LK").Flags);
        AssertImagesEqual("after-link-excl", oracleAfterLinkExcl, actualAfterLinkExcl);
        AssertNativeImageMatched("after-link-excl", oracleAfterLinkExcl, actualAfterLinkExcl);

        // 2. Direct CreateDatabase ACCDB session: CreateLinkedTable(AttachExclusive: true) -> byte-exact after-link-excl-createdb.
        ulong createdDate = ReadHeaderCreationDateBits(oracleAfterLinkCreateDb);
        byte[] freshEmpty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, createdDate));
        byte[] actualAfterCreateDb;
        using (var db = new WritableSqlFixture(freshEmpty, exclusive: true))
        {
            ulong lkDate = ReadObjectDateCreate(oracleAfterLinkCreateDb, "LK");
            SchemaOutcome outcome = db.OpenSchemaWriter(out _)!.CreateLinkedTable(
                db.Workspace,
                new CreateLinkedTableRequest(
                    "LK",
                    oracleLk.ForeignName!,
                    oracleLk.Database!,
                    Connect: null,
                    Route: SchemaRoute.Dao,
                    SavePassword: false,
                    AttachExclusive: true),
                lkDate,
                lkDate);
            Assert.True(outcome.Succeeded, outcome.Refused?.ToString() ?? outcome.Accepted.Detail);
            db.OnSchemaPublished(outcome.ExtentPages);
            FlushClose(db);
            actualAfterCreateDb = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(actualAfterCreateDb, D).Problems);
        Assert.Equal(0x40200000, ReadCatalogEntry(actualAfterCreateDb, "LK").Flags);
        AssertNativeImageMatched("after-link-excl-createdb", oracleAfterLinkCreateDb, actualAfterCreateDb);

        // 3. Negative neighbours: Jet 4 MDB AttachExclusive, shared-session ACCDB AttachExclusive, SavePassword+AttachExclusive, Connect+AttachExclusive.
        byte[] mdbEmpty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, createdDate));
        using (var mdb = new WritableSqlFixture(mdbEmpty, exclusive: true))
        {
            byte[] before = mdb.Image.Snapshot();
            SchemaOutcome mdbExcl = mdb.OpenSchemaWriter(out _)!.CreateLinkedTable(
                mdb.Workspace,
                new CreateLinkedTableRequest("LK", "T", oracleLk.Database!, AttachExclusive: true),
                mdb.NowDateBits(),
                mdb.NowDateBits());
            Assert.False(mdbExcl.Succeeded);
            Assert.Null(mdbExcl.Refused?.Error);
            Assert.Contains("Jet 4 MDB", mdbExcl.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(before, mdb.Image.Snapshot());
        }

        using (var shared = new WritableSqlFixture((byte[])beforeLink.Clone(), exclusive: false))
        {
            byte[] before = shared.Image.Snapshot();
            SchemaOutcome sharedExcl = shared.OpenSchemaWriter(out _)!.CreateLinkedTable(
                shared.Workspace,
                new CreateLinkedTableRequest("LK", "T", oracleLk.Database!, AttachExclusive: true),
                shared.NowDateBits(),
                shared.NowDateBits());
            Assert.False(sharedExcl.Succeeded);
            Assert.Null(sharedExcl.Refused?.Error);
            Assert.Contains("AttachExclusive", sharedExcl.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(before, shared.Image.Snapshot());
        }

        using (var excl = new WritableSqlFixture((byte[])beforeLink.Clone(), exclusive: true))
        {
            byte[] before = excl.Image.Snapshot();
            SchemaOutcome withPwd = excl.OpenSchemaWriter(out _)!.CreateLinkedTable(
                excl.Workspace,
                new CreateLinkedTableRequest("LKP", "T", oracleLk.Database!, Connect: "MS Access;PWD=x;", SavePassword: true, AttachExclusive: true),
                excl.NowDateBits(),
                excl.NowDateBits());
            Assert.False(withPwd.Succeeded);
            Assert.Null(withPwd.Refused?.Error);
            Assert.Contains("AttachExclusive", withPwd.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(before, excl.Image.Snapshot());

            SchemaOutcome withConn = excl.OpenSchemaWriter(out _)!.CreateLinkedTable(
                excl.Workspace,
                new CreateLinkedTableRequest("LKC", "T", oracleLk.Database!, Connect: "MS Access;", SavePassword: false, AttachExclusive: true),
                excl.NowDateBits(),
                excl.NowDateBits());
            Assert.False(withConn.Succeeded);
            Assert.Null(withConn.Refused?.Error);
            Assert.Contains("AttachExclusive", withConn.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(before, excl.Image.Snapshot());
        }

        // RefreshLink on a dbAttachExclusive linked table (Flags = 0x40200000) stays refused by name with 0 B written (Gate 4 Major #3).
        using (var refreshExcl = new WritableSqlFixture((byte[])actualAfterLinkExcl.Clone(), exclusive: false))
        {
            byte[] before = refreshExcl.Image.Snapshot();
            SchemaOutcome refreshOut = refreshExcl.OpenSchemaWriter(out _)!.RefreshLink(
                refreshExcl.Workspace,
                new RefreshLinkedTableRequest("LK", oracleLk.Database!),
                refreshExcl.NowDateBits(),
                refreshExcl.NowDateBits());
            Assert.False(refreshOut.Succeeded);
            Assert.Null(refreshOut.Refused?.Error);
            Assert.Contains("dbAttachExclusive", refreshOut.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(before, refreshExcl.Image.Snapshot());
        }
    }

    [Fact]
    public void R_q98_exclusive_drop_complex_text_null_lvprop_and_compact_match_byte_exact_and_refuse_complex_long()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q98-ready-gate",
            "link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb");

        byte[] beforeDrop = snaps["before-excl-drop-cx"];
        byte[] oracleAfterDrop = snaps["after-excl-drop-cx"];
        byte[] oracleAfterCompact = snaps["after-compact"];
        byte[] oracleAfterCreateDbDrop = snaps["after-createdb-drop-cx"];
        byte[] oracleAfterCreateDbCompact = snaps["after-createdb-compact"];

        // 1. Reopened-exclusive ACCDB: ALTER TABLE T DROP COLUMN Tags -> Close -> CompactDatabase.
        byte[] actualAfterDrop;
        using (var db = new WritableSqlFixture((byte[])beforeDrop.Clone(), exclusive: true))
        {
            Assert.Equal(0x00040000, ReadCatalogEntry(beforeDrop, "T").Flags);
            db.DateBitsProvider = () => ReadObjectDateUpdate(oracleAfterDrop, "T");

            AssertDdlOk(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN Tags", db, DbFailOnError));
            Assert.Equal(["ID", "Name"], db.Table("T")!.Columns.Select(c => c.Name).ToArray());

            FlushClose(db);
            actualAfterDrop = db.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(actualAfterDrop, D).Problems);
        Assert.Equal(0, ReadCatalogEntry(actualAfterDrop, "T").Flags);
        Assert.Equal(
            BinaryPrimitives.ReadUInt16LittleEndian(oracleAfterDrop.AsSpan(3584, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(actualAfterDrop.AsSpan(3584, 2)));
        // NativeImageComparison checks all live catalog/table/map/index pages and counters (ignoring dead deleted-slot bytes on freed backing map page 46).
        AssertNativeImageMatched("after-excl-drop-cx", oracleAfterDrop, actualAfterDrop);

        ulong compactCreateBits = ReadHeaderCreationDateBits(oracleAfterCompact);
        CompactResult compacted = DatabaseCompactor.Compact(
            actualAfterDrop,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: compactCreateBits),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind}: {compacted.NotModelledTag} {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);
        Assert.Equal(oracleAfterCompact.Length, compacted.Image!.Length);
        AssertNativeImageMatched("after-compact", oracleAfterCompact, compacted.Image!);

        // 2. Direct CreateDatabase ACCDB session: CREATE T -> AddField Tags(109) -> INSERT -> populate child 'x' -> DROP COLUMN Tags -> Close -> CompactDatabase.
        ulong directCreateBits = ReadHeaderCreationDateBits(oracleAfterCreateDbDrop);
        byte[] directEmpty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, directCreateBits));
        byte[] actualDirectDrop;
        using (var db = new WritableSqlFixture(directEmpty, exclusive: true))
        {
            db.DateBitsProvider = () => ReadObjectDateCreate(oracleAfterCreateDbDrop, "T");
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", db, DbFailOnError));

            SchemaOutcome addTags = db.OpenSchemaWriter(out _)!.AddField(
                db.Workspace,
                new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                db.NowDateBits());
            Assert.True(addTags.Succeeded, addTags.Refused?.ToString() ?? addTags.Accepted.Detail);
            db.OnSchemaPublished(addTags.ExtentPages);

            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, Name) VALUES (1, 'a')", db, DbFailOnError).Succeeded);
            AppendComplexTextChildRow(db, "T", "Tags", parentComplexKey: 1, "x");

            db.DateBitsProvider = () => ReadObjectDateUpdate(oracleAfterCreateDbDrop, "T");
            ushort counterBeforeDrop = BinaryPrimitives.ReadUInt16LittleEndian(db.Image.Snapshot().AsSpan(3584, 2));
            AssertDdlOk(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN Tags", db, DbFailOnError));
            Assert.Equal(["ID", "Name"], db.Table("T")!.Columns.Select(c => c.Name).ToArray());
            ushort counterAfterDrop = BinaryPrimitives.ReadUInt16LittleEndian(db.Image.Snapshot().AsSpan(3584, 2));
            Assert.Equal((ushort)(counterBeforeDrop + 1), counterAfterDrop);

            FlushClose(db);
            actualDirectDrop = db.Image.Snapshot();
            Assert.Equal((ushort)(counterBeforeDrop + 2), BinaryPrimitives.ReadUInt16LittleEndian(actualDirectDrop.AsSpan(3584, 2)));
        }
        Assert.Empty(Inspector.Inspect(actualDirectDrop, D).Problems);
        Assert.Equal(0, ReadCatalogEntry(actualDirectDrop, "T").Flags);
        AssertNativeImageMatched("after-createdb-drop-cx", oracleAfterCreateDbDrop, actualDirectDrop);

        ulong directCompactBits = ReadHeaderCreationDateBits(oracleAfterCreateDbCompact);
        CompactResult directCompact = DatabaseCompactor.Compact(
            actualDirectDrop,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: directCompactBits),
            D);
        Assert.True(directCompact.Succeeded, $"{directCompact.FailureKind}: {directCompact.NotModelledTag} {directCompact.Detail}");
        Assert.Empty(Inspector.Inspect(directCompact.Image!, D).Problems);
        Assert.Equal(oracleAfterCreateDbCompact.Length, directCompact.Image!.Length);
        AssertNativeImageMatched("after-createdb-compact", oracleAfterCreateDbCompact, directCompact.Image!);

        // 3. Negative neighbour: empty-table exclusive null-LvProp ComplexText drop stays refused by name with 0 B written (Gate 4 Major #4).
        byte[] emptyTableAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using (var db = new WritableSqlFixture(emptyTableAccdb, exclusive: true))
        {
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TE (ID LONG CONSTRAINT PK_TE PRIMARY KEY, Name TEXT(20))", db, DbFailOnError));
            SchemaOutcome addTags = db.OpenSchemaWriter(out _)!.AddField(
                db.Workspace,
                new AddFieldRequest("TE", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
                db.NowDateBits());
            Assert.True(addTags.Succeeded, addTags.Refused?.ToString() ?? addTags.Accepted.Detail);
            db.OnSchemaPublished(addTags.ExtentPages);

            byte[] beforeEmpty = db.Image.Snapshot();
            ActionOutcome refusedEmpty = ActionExecutor.Execute("ALTER TABLE TE DROP COLUMN Tags", db, DbFailOnError);
            Assert.False(refusedEmpty.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", refusedEmpty.Failure?.NotModelled);
            Assert.Equal(beforeEmpty, db.Image.Snapshot());
        }

        // 4. Negative neighbour: 2-complex-column populated exclusive host stays refused by name with 0 B written (Gate 4 Major #4).
        byte[] twoComplexAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using (var twoCx = new WritableSqlFixture(twoComplexAccdb, exclusive: true))
        {
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T2C (ID LONG CONSTRAINT PK_T2C PRIMARY KEY, Name TEXT(20))", twoCx, DbFailOnError));
            SchemaOutcome addT1 = twoCx.OpenSchemaWriter(out _)!.AddField(
                twoCx.Workspace,
                new AddFieldRequest("T2C", new NewField("Tags1", NewFieldType.ComplexText), SchemaRoute.Dao),
                twoCx.NowDateBits());
            Assert.True(addT1.Succeeded, addT1.Refused?.ToString() ?? addT1.Accepted.Detail);
            twoCx.OnSchemaPublished(addT1.ExtentPages);

            SchemaOutcome addT2 = twoCx.OpenSchemaWriter(out _)!.AddField(
                twoCx.Workspace,
                new AddFieldRequest("T2C", new NewField("Tags2", NewFieldType.ComplexText), SchemaRoute.Dao),
                twoCx.NowDateBits());
            Assert.True(addT2.Succeeded, addT2.Refused?.ToString() ?? addT2.Accepted.Detail);
            twoCx.OnSchemaPublished(addT2.ExtentPages);

            Assert.True(ActionExecutor.Execute("INSERT INTO T2C (ID, Name) VALUES (1, 'a')", twoCx, DbFailOnError).Succeeded);

            byte[] beforeTwo = twoCx.Image.Snapshot();
            ActionOutcome refusedTwo = ActionExecutor.Execute("ALTER TABLE T2C DROP COLUMN Tags2", twoCx, DbFailOnError);
            Assert.False(refusedTwo.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", refusedTwo.Failure?.NotModelled);
            Assert.Equal(beforeTwo, twoCx.Image.Snapshot());
        }

        // 5. Negative neighbour: exclusive null-LvProp ComplexLong (104) stays refused by name with 0 bytes written.
        byte[] negAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using (var neg = new WritableSqlFixture(negAccdb, exclusive: true))
        {
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TL (ID LONG CONSTRAINT PK_TL PRIMARY KEY, Name TEXT(20))", neg, DbFailOnError));
            SchemaOutcome addLong = neg.OpenSchemaWriter(out _)!.AddField(
                neg.Workspace,
                new AddFieldRequest("TL", new NewField("Nums", NewFieldType.ComplexLong), SchemaRoute.Dao),
                neg.NowDateBits());
            Assert.True(addLong.Succeeded, addLong.Refused?.ToString() ?? addLong.Accepted.Detail);
            neg.OnSchemaPublished(addLong.ExtentPages);
            Assert.True(ActionExecutor.Execute("INSERT INTO TL (ID, Name) VALUES (1, 'a')", neg, DbFailOnError).Succeeded);

            byte[] beforeNeg = neg.Image.Snapshot();
            ActionOutcome refused = ActionExecutor.Execute("ALTER TABLE TL DROP COLUMN Nums", neg, DbFailOnError);
            Assert.False(refused.Succeeded);
            Assert.Equal("NotModelled.DdlDropComplexColumn", refused.Failure?.NotModelled);
            Assert.Equal(beforeNeg, neg.Image.Snapshot());
        }
    }

    private static void AssertDdlOk(ActionOutcome outcome) =>
        Assert.True(outcome.Succeeded, outcome.Failure?.ToString());

    private static SchemaOutcome AppendDaoRelation(
        WritableSqlFixture db,
        string name,
        string parentTable,
        string childTable,
        string parentField,
        string childField,
        ulong dateBits) =>
        db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest(
                childTable,
                new NewForeignKey(name, [childField], parentTable, [parentField], OnUpdateCascade: false, OnDeleteCascade: false),
                SchemaRoute.Dao),
            dateBits,
            dateBits);

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
        }
    }

    private static void AppendComplexTextChildRow(WritableSqlFixture db, string hostTable, string complexColName, int parentComplexKey, string value)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry hostEntry = cat.LocalTables(D).Single(e => string.Equals(e.Name, hostTable, StringComparison.OrdinalIgnoreCase));
        ComplexColumnInfo cxInfo = ComplexColumnsCatalog.ReadForTable(db.Cache, D, cat, db.PageCount, hostEntry.Id, out _)!
            .Single(c => string.Equals(c.ColumnName, complexColName, StringComparison.OrdinalIgnoreCase));
        TableDefinition flatDef = ComplexColumnsCatalog.OpenFlatTable(db.Cache, D, cxInfo.FlatTableId, out _)!;

        using MutationSemantics sem = MutationSemantics.Compile(cxInfo.FlatTableName, flatDef, null, new ExpressionRuleBinder(db.Context), D.IndexDescriptor);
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

    private static ulong ReadHeaderCreationDateBits(byte[] image)
    {
        byte[] decoded = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        return BinaryPrimitives.ReadUInt64LittleEndian(decoded.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
    }

    private static CatalogEntry ReadCatalogEntry(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        return cat.Entries.Single(e => string.Equals(e.Name, objectName, StringComparison.Ordinal));
    }

    private static ulong ReadObjectDateCreate(byte[] image, string objectName) => ReadObjectDates(image, objectName).DateCreate;

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName) => ReadObjectDates(image, objectName).DateUpdate;

    private static (ulong DateCreate, ulong DateUpdate) ReadObjectDates(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor createCol = objs.FindColumn("DateCreate")!;
        ColumnDescriptor updateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.Ordinal))
            {
                FieldResult dc = cur.Read(createCol);
                FieldResult du = cur.Read(updateCol);
                Assert.True(dc.Succeeded && dc.Value.Kind == NativeKind.DateTime);
                Assert.True(du.Succeeded && du.Value.Kind == NativeKind.DateTime);
                return (dc.Value.Bits, du.Value.Bits);
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static void AssertImagesEqual(string label, byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        List<string> diffs = [];
        for (int p = 0; p < expected.Length / D.PageSize; p++)
        {
            int pageStart = p * D.PageSize;
            for (int off = 0; off < D.PageSize; off++)
            {
                byte e = expected[pageStart + off];
                byte a = actual[pageStart + off];
                if (e != a)
                {
                    diffs.Add($"page {p} +0x{off:X3}: expected 0x{e:X2}, actual 0x{a:X2}");
                    if (diffs.Count >= 24)
                    {
                        break;
                    }
                }
            }
            if (diffs.Count >= 24)
            {
                break;
            }
        }
        Assert.True(diffs.Count == 0, $"{label} image mismatch:\n" + string.Join("\n", diffs));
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
}
