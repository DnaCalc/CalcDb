using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Expressions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 172 Track 1 (<c>R-SORT-3</c>, <c>R-LOCK-1</c>, <c>R-CAT-1</c>; <c>W-05</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>Bulk-insert index packing and leaf common-prefix parity against ACE 16 kept snapshots in
/// <c>evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages</c> (<c>c313cd5030.a1</c>).</item>
/// <item>Depth-0 <see cref="TransactionCoordinator.MaxLocksPerFile"/> partial autocommit before DAO 3035 vs depth&gt;=1
/// statement-only rollback matching <c>evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb</c>
/// (<c>53113f13f1.a1</c>), <c>evidence/r-txn-1b/implicit-exhaustion-failonerror</c>,
/// <c>evidence/r-txn-1b/implicit-exhaustion-nofail</c>, and
/// <c>evidence/r-txn-1/exhaust-locks-commit</c>.</item>
/// <item>CP52 <see cref="SchemaWriter"/> closures: Jet 4 MDB single-column named SQL <c>Short</c>/<c>Guid</c> PKs
/// (<c>evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb</c>, <c>e0c88af29b.a1</c>),
/// exclusive Jet 4 MDB <c>CreateLinkedTable</c>
/// (<c>evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb</c>, <c>0d00124a46.a1</c>),
/// attached calculated-column <c>Ace2010</c> page-0 header upgrade
/// (<c>evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb</c>, <c>b99afe390d.a1</c>),
/// and exclusive ACCDB <c>Long</c> + scalar <c>TableDefs.Append</c> with draft properties
/// (<c>evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb</c>, <c>bf094a5daa.a1</c>).</item>
/// </list>
/// </summary>
public sealed class Wave172BulkMaxLocksSchemaTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;

    private const string Q96BulkRecordRelativePath =
        "evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages/r-q96-ready-gate.r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages.c313cd5030.a1.json";

    private const string Q97RelRecordRelativePath =
        "evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb/r-q97-ready-gate.xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb.e0c88af29b.a1.json";

    private const string Q97LinkedRecordRelativePath =
        "evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb/r-q97-ready-gate.linked-tables-in-clause-and-ddl-refreshed-accdb-mdb.0d00124a46.a1.json";

    private const string Q97CompactRecordRelativePath =
        "evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb/r-q97-ready-gate.compact-repair-and-encrypted-compact-kept-pages-accdb-mdb.b99afe390d.a1.json";

    private const string RTxn1bMainSha =
        "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb";

    private static readonly ulong FixedCreatedBits =
        BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc).ToOADate());

    // =========================================================================
    // Deliverable 2: r-q96 Bulk-Insert Packing & Leaf Common-Prefix Parity
    // =========================================================================

    [Theory]
    [InlineData("accdb", 71, 118)]
    [InlineData("mdb", 48, 95)]
    public void R_q96_bulk_fresh_and_incremental_index_packing_matches_ace16_snapshots(
        string tag,
        int expectedAfterFreshPages,
        int expectedAfterIncrPages)
    {
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(Q96BulkRecordRelativePath);
        byte[] beforeFresh = snapshots[$"bulk-{tag}-before-fresh-ix"].Bytes;
        byte[] aceAfterFresh = snapshots[$"bulk-{tag}-after-fresh-ix"].Bytes;
        byte[] aceAfterIncr = snapshots[$"bulk-{tag}-after-incr-ix"].Bytes;

        // Stage 1: CREATE INDEX IX_KF / IX_KFD on 300-row TFresh -> after-fresh-ix.
        byte[] oursAfterFresh;
        using (var db = new WritableSqlFixture(beforeFresh, exclusive: false) { DateBitsProvider = () => FixedCreatedBits })
        {
            ExecOk(db, "CREATE INDEX IX_KF ON TFresh (K)");
            ExecOk(db, "CREATE INDEX IX_KFD ON TFresh (K DESC)");
            CloseDatabase(db);
            oursAfterFresh = db.Image.Snapshot();
        }

        Assert.Equal(expectedAfterFreshPages, oursAfterFresh.Length / 4096);
        Assert.Equal(aceAfterFresh.Length, oursAfterFresh.Length);
        AssertStandaloneAndMatched($"q96/{tag}/after-fresh-ix", aceAfterFresh, oursAfterFresh);

        // Verify TFresh IX_KF & IX_KFD exact leaf entry counts, prefix lengths, and free bytes match ACE 16.
        AssertIndexLeavesMatchAce(aceAfterFresh, oursAfterFresh, "TFresh", 1);
        AssertIndexLeavesMatchAce(aceAfterFresh, oursAfterFresh, "TFresh", 2);

        // Stage 2: TIncr (pre-indexed incremental INSERT ... SELECT) + TRepeat (3 repeated keys + CREATE INDEX IX_KR).
        byte[] oursAfterIncr;
        using (var db = new WritableSqlFixture(oursAfterFresh, exclusive: false) { DateBitsProvider = () => FixedCreatedBits })
        {
            ExecOk(db, "CREATE TABLE TIncr (Id LONG CONSTRAINT PK_TIncr PRIMARY KEY, K TEXT(60), V LONG)");
            ExecOk(db, "CREATE INDEX IX_KI ON TIncr (K)");
            ExecOk(db, "CREATE INDEX IX_KID ON TIncr (K DESC)");
            ActionOutcome insIncr = ActionExecutor.Execute(
                "INSERT INTO TIncr (Id, K, V) SELECT Id, K, V FROM TFresh ORDER BY Id",
                db,
                DbFailOnError);
            Assert.True(insIncr.Succeeded, $"INSERT TIncr failed: {insIncr.Failure}");
            Assert.Equal(300, insIncr.RecordsAffected);

            ExecOk(db, "CREATE TABLE TRepeat (Id LONG CONSTRAINT PK_TRepeat PRIMARY KEY, K TEXT(100))");
            NativeImageReport aceIncrRep = NativeImageInspector.VerifyStandalone(aceAfterIncr, D, NativeImageInspectionOptions.Strict);
            InspectedTable aceRepTbl = aceIncrRep.UserTables.Single(t => t.Entry.Name == "TRepeat");
            foreach (InspectedRow row in aceRepTbl.Rows)
            {
                long id = row.Values[0].Integer;
                string k = row.Values[1].Text!;
                ExecOk(db, $"INSERT INTO TRepeat (Id, K) VALUES ({id}, '{k}')");
            }

            ExecOk(db, "CREATE INDEX IX_KR ON TRepeat (K)");
            CloseDatabase(db);
            oursAfterIncr = db.Image.Snapshot();
        }

        Assert.Equal(expectedAfterIncrPages, oursAfterIncr.Length / 4096);
        Assert.Equal(aceAfterIncr.Length, oursAfterIncr.Length);
        AssertStandaloneAndMatched($"q96/{tag}/after-incr-ix", aceAfterIncr, oursAfterIncr);

        // Verify TRepeat IX_KR matches ACE 16's full leaf common-prefix (84 bytes, including shared RowId leading bytes):
        // entries=[67, 67, 66], prefix=[84, 84, 84], free=[3398, 3398, 3400].
        List<(int Entries, int Prefix, int Free)> repeatLeaves = ReadIndexLeafStats(oursAfterIncr, "TRepeat", 1);
        Assert.Equal([(67, 84, 3398), (67, 84, 3398), (66, 84, 3400)], repeatLeaves);
        AssertIndexLeavesMatchAce(aceAfterIncr, oursAfterIncr, "TRepeat", 1);
        AssertIndexLeavesMatchAce(aceAfterIncr, oursAfterIncr, "TIncr", 1);
    }

    // =========================================================================
    // Deliverable 3: r-q94 / r-txn-1b / r-txn-1 MaxLocksPerFile 3035 Parity
    // =========================================================================

    [Fact]
    public void R_q94_depth0_maxlocksperfile_partial_autocommit_and_depth1_rollback_match_53113f13f1()
    {
        // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 24-82)
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedCreatedBits));

        using var db = new WritableSqlFixture(empty, exclusive: true) { DateBitsProvider = () => FixedCreatedBits };
        ExecOk(db, "CREATE TABLE ML (Id LONG CONSTRAINT PK_ML PRIMARY KEY, V LONG)");
        ExecOk(db, "CREATE TABLE MLW (Id LONG CONSTRAINT PK_MLW PRIMARY KEY, V LONG, P1 TEXT(255), P2 TEXT(255))");

        string p1 = new('x', 200);
        string p2 = new('y', 200);

        // Insert ML and MLW in ACE 16's 3-way join (Seed a, b, c) evaluation order:
        // c=0..9, b=0..9, a=0..2 -> Id = a*100 + b*10 + c + 1 (75 data pages, 4 rows/page).
        for (int c = 0; c < 10; c++)
        {
            for (int b = 0; b < 10; b++)
            {
                for (int a = 0; a < 3; a++)
                {
                    int id = (a * 100) + (b * 10) + c + 1;
                    ExecOk(db, $"INSERT INTO ML (Id, V) VALUES ({id}, 0)");
                    ExecOk(db, $"INSERT INTO MLW (Id, V, P1, P2) VALUES ({id}, 0, '{p1}', '{p2}')");
                }
            }
        }

        // Call 34-39: MaxLocksPerFile = 20, depth 0 -> ML (2 data pages: 3 + 2 <= 20) succeeds (300 rows, SUM=300).
        db.Workspace.MaxLocksPerFile = 20;
        ActionOutcome mlUpd1 = ActionExecutor.Execute("UPDATE ML SET V = V + 1", db, DbFailOnError);
        Assert.True(mlUpd1.Succeeded, mlUpd1.Failure?.ToString());
        Assert.Equal(300, mlUpd1.RecordsAffected);
        Assert.Equal(300L, QuerySingleLong(db, "SELECT SUM(V) FROM ML"));

        // Call 41-47: MaxLocksPerFile = 20, depth 0 -> MLW fails 3035 (RecordsAffected=0) after committing 17 pages (22 rows):
        // MIN=0, MAX=1, SUM=22.
        ActionOutcome mlwUpd20 = ActionExecutor.Execute("UPDATE MLW SET V = V + 1", db, DbFailOnError);
        Assert.False(mlwUpd20.Succeeded);
        Assert.Equal(3035, mlwUpd20.Failure?.Number);
        Assert.Equal("System resource exceeded.", mlwUpd20.Failure?.Message);
        Assert.Equal(0, mlwUpd20.RecordsAffected);
        Assert.Equal((0L, 1L, 22L), QueryThreeLongs(db, "SELECT MIN(V), MAX(V), SUM(V) FROM MLW"));

        // Call 51-57: MaxLocksPerFile = 50, depth 0 -> MLW fails 3035 (RecordsAffected=0) after committing 47 pages (62 rows):
        // MIN=0, MAX=2, SUM=84.
        db.Workspace.MaxLocksPerFile = 50;
        ActionOutcome mlwUpd50 = ActionExecutor.Execute("UPDATE MLW SET V = V + 1", db, DbFailOnError);
        Assert.False(mlwUpd50.Succeeded);
        Assert.Equal(3035, mlwUpd50.Failure?.Number);
        Assert.Equal(0, mlwUpd50.RecordsAffected);
        Assert.Equal((0L, 2L, 84L), QueryThreeLongs(db, "SELECT MIN(V), MAX(V), SUM(V) FROM MLW"));

        // Call 59-72: MaxLocksPerFile = 20, depth 1 (BeginTrans):
        // UPDATE ML SET V = V + 10 succeeds (300); UPDATE MLW SET V = V + 10 fails 3035 and rolls back ONLY MLW;
        // Rollback() restores ML (SUM=300) and MLW (MIN=0, MAX=2, SUM=84).
        db.Workspace.MaxLocksPerFile = 20;
        db.Workspace.BeginTrans();
        ActionOutcome mlTxn = ActionExecutor.Execute("UPDATE ML SET V = V + 10", db, DbFailOnError);
        Assert.True(mlTxn.Succeeded, mlTxn.Failure?.ToString());
        Assert.Equal(300, mlTxn.RecordsAffected);
        Assert.Equal(3300L, QuerySingleLong(db, "SELECT SUM(V) FROM ML"));

        ActionOutcome mlwTxn = ActionExecutor.Execute("UPDATE MLW SET V = V + 10", db, DbFailOnError);
        Assert.False(mlwTxn.Succeeded);
        Assert.Equal(3035, mlwTxn.Failure?.Number);
        Assert.Equal(0, mlwTxn.RecordsAffected);

        // Before Rollback, ML retains its in-transaction edit (3300) while MLW is rolled back to its pre-statement state (84).
        Assert.Equal(3300L, QuerySingleLong(db, "SELECT SUM(V) FROM ML"));
        Assert.Equal((0L, 2L, 84L), QueryThreeLongs(db, "SELECT MIN(V), MAX(V), SUM(V) FROM MLW"));

        db.Workspace.Rollback();
        Assert.Equal(300L, QuerySingleLong(db, "SELECT SUM(V) FROM ML"));
        Assert.Equal((0L, 2L, 84L), QueryThreeLongs(db, "SELECT MIN(V), MAX(V), SUM(V) FROM MLW"));

        // Call 75-82: MaxLocksPerFile = 10000, depth 1 -> UPDATE MLW succeeds (300), CommitTrans -> MIN=1, MAX=3, SUM=384.
        db.Workspace.MaxLocksPerFile = 10000;
        db.Workspace.BeginTrans();
        ActionOutcome mlwOk = ActionExecutor.Execute("UPDATE MLW SET V = V + 1", db, DbFailOnError);
        Assert.True(mlwOk.Succeeded, mlwOk.Failure?.ToString());
        Assert.Equal(300, mlwOk.RecordsAffected);
        Assert.Equal(MutationOpen.None, db.Workspace.CommitTrans().Open);
        Assert.Equal((1L, 3L, 384L), QueryThreeLongs(db, "SELECT MIN(V), MAX(V), SUM(V) FROM MLW"));

        CloseDatabase(db);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D, NativeImageInspectionOptions.Strict);
        Assert.True(report.IsValid, FormatFindings(report.Findings));
    }

    [Theory]
    [InlineData(128)]
    [InlineData(0)]
    public void R_txn_1b_implicit_exhaustion_commits_510_rows_with_and_without_dbFailOnError(int options)
    {
        // evidence/r-txn-1b/implicit-exhaustion-failonerror and evidence/r-txn-1b/implicit-exhaustion-nofail
        // (Big: 512 rows across 3 pages [255, 255, 2]; MaxLocksPerFile=5):
        // pages 1..2 (3 + 2 = 5 <= 5) commit 510 rows, page 3 (3 + 3 = 6 > 5) fails 3035 regardless of dbFailOnError.
        byte[] img = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(RTxn1bMainSha);
        using var db = new WritableSqlFixture(img, exclusive: false) { DateBitsProvider = () => FixedCreatedBits };
        db.Workspace.MaxLocksPerFile = 5;

        ActionOutcome outcome = ActionExecutor.Execute("UPDATE Big SET V = V + 1", db, options);
        Assert.False(outcome.Succeeded);
        Assert.Equal(3035, outcome.Failure?.Number);
        Assert.Equal(0, outcome.RecordsAffected);

        Assert.Equal(512L, QuerySingleLong(db, "SELECT COUNT(*) FROM Big"));
        Assert.Equal(510L, QuerySingleLong(db, "SELECT SUM(V) FROM Big"));

        CloseDatabase(db);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D, NativeImageInspectionOptions.Strict);
        Assert.True(report.IsValid, FormatFindings(report.Findings));
    }

    [Fact]
    public void R_txn_1_depth1_exhaustion_rolls_back_only_failing_statement_and_nested_rollback_releases_locks()
    {
        // evidence/r-txn-1/exhaust-locks-commit: inside BeginTrans, earlier edits commit while the 3035 statement is rolled back;
        // nested BeginTrans -> Rollback releases inner frame's locked pages, while inner CommitTrans merges them into parent.
        byte[] img = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(RTxn1bMainSha);
        using var db = new WritableSqlFixture(img, exclusive: false) { DateBitsProvider = () => FixedCreatedBits };

        // Part A: Depth-1 statement-only rollback + CommitTrans keeps earlier edits.
        db.Workspace.MaxLocksPerFile = 5;
        db.Workspace.BeginTrans();
        ExecOk(db, "UPDATE Big SET V = 7 WHERE ID = 1");

        // Big spans 3 pages; 1 page already locked + 2 more = 3 + 3 = 6 > 5 -> fails 3035 and rolls back ONLY this UPDATE
        // (and restores ExplicitFrame.LockedDataPages via StatementFrameCheckpoint so page 2 is NOT leaked!).
        ActionOutcome failAll = ActionExecutor.Execute("UPDATE Big SET V = V + 100", db, DbFailOnError);
        Assert.False(failAll.Succeeded);
        Assert.Equal(3035, failAll.Failure?.Number);
        Assert.Equal(0, failAll.RecordsAffected);

        // Because statement.Abort() restored LockedDataPages to {page 1}, updating page 3 now has 1 + 1 = 2 held (3 + 2 <= 5).
        ExecOk(db, "UPDATE Big SET V = 5 WHERE ID = 511");
        Assert.Equal(MutationOpen.None, db.Workspace.CommitTrans().Open);

        Assert.Equal(12L, QuerySingleLong(db, "SELECT SUM(V) FROM Big"));

        // Part B: Nested BeginTrans -> Rollback releases inner frame's locked page count.
        // Page 1 has IDs 1..255, page 2 has IDs 256..510, page 3 has IDs 511..512.
        db.Workspace.MaxLocksPerFile = 5;
        db.Workspace.BeginTrans();
        ExecOk(db, "UPDATE Big SET V = 1 WHERE ID = 1"); // locks page 1 (1 held)
        db.Workspace.BeginTrans();
        ExecOk(db, "UPDATE Big SET V = 2 WHERE ID = 256"); // locks page 2 in inner frame (2 held)
        db.Workspace.Rollback(); // releases page 2; back to 1 held (page 1)
        // Updating page 3 now has 1 + 1 = 2 held -> 3 + 2 = 5 <= 5 -> succeeds!
        ExecOk(db, "UPDATE Big SET V = 3 WHERE ID = 511");
        Assert.Equal(MutationOpen.None, db.Workspace.CommitTrans().Open);

        Assert.Equal(4L, QuerySingleLong(db, "SELECT SUM(V) FROM Big"));
    }

    // =========================================================================
    // Deliverable 4a-1: r-q97 Jet 4 MDB Single-Column Named SQL Short/Guid PKs
    // =========================================================================

    [Fact]
    public void R_q97_jet4_mdb_named_sql_short_and_guid_pks_match_mdb_rel_before_and_refuse_unrecorded_neighbours()
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1 calls 258-272)
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(Q97RelRecordRelativePath);
        byte[] aceBefore = snapshots["mdb-rel-before"].Bytes;

        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, 1252, FixedCreatedBits));

        byte[] oursBefore;
        using (var db = new WritableSqlFixture(emptyMdb, exclusive: true) { DateBitsProvider = () => FixedCreatedBits })
        {
            ExecOk(db, "CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)");
            ExecOk(db, "CREATE TABLE P_Int (ID SMALLINT CONSTRAINT PK_PI PRIMARY KEY)");
            ExecOk(db, "CREATE TABLE P_Text10 (ID TEXT(10) CONSTRAINT PK_PT PRIMARY KEY)");
            ExecOk(db, "CREATE TABLE P_Guid (ID GUID CONSTRAINT PK_PG PRIMARY KEY)");
            ExecOk(db, "CREATE TABLE P_Counter (ID COUNTER CONSTRAINT PK_PC PRIMARY KEY)");
            ExecOk(db, "CREATE TABLE P_Comp (A LONG, B LONG, CONSTRAINT PK_PComp PRIMARY KEY (A, B))");
            ExecOk(db, "CREATE TABLE Child (FL LONG, FI SMALLINT, FT10 TEXT(10), FT20 TEXT(20), FG GUID, FB BYTE)");
            ExecOk(db, "CREATE TABLE CntT (ID COUNTER CONSTRAINT PK_CntT PRIMARY KEY, Tag TEXT(20))");
            ExecOk(db, "CREATE TABLE CntT2 (ID COUNTER CONSTRAINT PK_CntT2 PRIMARY KEY, Tag TEXT(20))");
            ExecOk(db, "INSERT INTO CntT (Tag) VALUES ('r1')");
            ExecOk(db, "INSERT INTO CntT (Tag) VALUES ('r2')");
            ExecOk(db, "INSERT INTO CntT2 (Tag) VALUES ('r1')");
            ExecOk(db, "INSERT INTO CntT2 (Tag) VALUES ('r2')");
            CloseDatabase(db);
            oursBefore = db.Image.Snapshot();
        }

        Assert.Equal(aceBefore.Length, oursBefore.Length);
        AssertStandaloneAndMatched("q97/mdb-rel-before", aceBefore, oursBefore);

        // Review #12 negative boundaries: unrecorded Jet 4 MDB Short/Guid PK neighbours stay refused.
        using (var dbNeg = new WritableSqlFixture((byte[])emptyMdb.Clone(), exclusive: false) { DateBitsProvider = () => FixedCreatedBits })
        {
            // Unnamed (generated-name) Short PK on Jet 4 MDB stays refused.
            ActionOutcome unnamedShort = ActionExecutor.Execute("CREATE TABLE NegUnnamed (ID SMALLINT PRIMARY KEY)", dbNeg, DbFailOnError);
            Assert.False(unnamedShort.Succeeded);
            Assert.NotNull(unnamedShort.Failure?.NotModelled);

            // Composite Short PK on Jet 4 MDB stays refused.
            ActionOutcome compShort = ActionExecutor.Execute(
                "CREATE TABLE NegComp (A SMALLINT, B SMALLINT, CONSTRAINT PK_NegComp PRIMARY KEY (A, B))",
                dbNeg,
                DbFailOnError);
            Assert.False(compShort.Succeeded);
            Assert.NotNull(compShort.Failure?.NotModelled);

            // DAO route Short PK on Jet 4 MDB stays refused.
            SchemaWriter writer = dbNeg.OpenSchemaWriter(out _)!;
            SchemaOutcome daoShort = writer.CreateTable(
                dbNeg.Workspace,
                new CreateTableRequest(
                    "NegDaoShort",
                    [new NewField("ID", NewFieldType.Short)],
                    SchemaRoute.Dao,
                    Indexes: [new NewIndex("PK_NegDao", ["ID"], PrimaryKey: true, Unique: true, DisallowNull: true)]),
                FixedCreatedBits,
                FixedCreatedBits);
            Assert.NotNull(daoShort.Refused);
            Assert.Null(daoShort.Refused!.Value.Error);
            Assert.NotNull(daoShort.Refused!.Value.NotWritten);
        }
    }

    // =========================================================================
    // Deliverable 4a-2: r-q97 Exclusive Jet 4 MDB CreateLinkedTable
    // =========================================================================

    [Fact]
    public void R_q97_exclusive_jet4_mdb_create_linked_table_matches_mdb_host_after_link_and_refuses_neighbours()
    {
        // evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb (0d00124a46.a1 calls 133-143)
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(Q97LinkedRecordRelativePath);
        byte[] aceHost = snapshots["mdb-host-after-link"].Bytes;

        // Read the exact Database path ACE stored in MSysObjects for LnkT so NativeImageComparison matches verbatim.
        NativeImageReport aceReport = NativeImageInspector.VerifyStandalone(aceHost, D, NativeImageInspectionOptions.Strict);
        Assert.True(aceReport.IsValid, FormatFindings(aceReport.Findings));
        InspectedLinkedTable aceLnk = aceReport.LinkedTables.Single(e => e.Entry.Name == "LnkT");
        Assert.NotNull(aceLnk.Database);

        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, 1252, FixedCreatedBits));

        byte[] oursHost;
        using (var db = new WritableSqlFixture(emptyMdb, exclusive: true) { DateBitsProvider = () => FixedCreatedBits })
        {
            SchemaWriter writer = db.OpenSchemaWriter(out _)!;
            SchemaOutcome outcome = writer.CreateLinkedTable(
                db.Workspace,
                new CreateLinkedTableRequest("LnkT", "SrcT", aceLnk.Database!),
                FixedCreatedBits,
                FixedCreatedBits);
            Assert.True(outcome.Succeeded, $"CreateLinkedTable refused: {outcome.Refused}");
            db.OnSchemaPublished(outcome.ExtentPages);

            // Review #12 negative boundaries: SavePassword and explicit Connect on Jet 4 MDB stay refused.
            SchemaWriter writerNeg = db.OpenSchemaWriter(out _)!;
            SchemaOutcome savePwd = writerNeg.CreateLinkedTable(
                db.Workspace,
                new CreateLinkedTableRequest("LnkPwd", "SrcT", aceLnk.Database!, SavePassword: true),
                FixedCreatedBits,
                FixedCreatedBits);
            Assert.NotNull(savePwd.Refused);
            Assert.Null(savePwd.Refused!.Value.Error);
            Assert.NotNull(savePwd.Refused!.Value.NotWritten);

            SchemaOutcome explicitConn = writerNeg.CreateLinkedTable(
                db.Workspace,
                new CreateLinkedTableRequest("LnkConn", "SrcT", aceLnk.Database!, Connect: "MS Access;PWD=secret"),
                FixedCreatedBits,
                FixedCreatedBits);
            Assert.NotNull(explicitConn.Refused);
            Assert.Null(explicitConn.Refused!.Value.Error);
            Assert.NotNull(explicitConn.Refused!.Value.NotWritten);

            CloseDatabase(db);
            oursHost = db.Image.Snapshot();
        }

        Assert.Equal(aceHost.Length, oursHost.Length);
        Assert.Equal((byte)0x03, oursHost[0x0e00]);
        AssertStandaloneAndMatched("q97/mdb-host-after-link", aceHost, oursHost);
    }

    // =========================================================================
    // Deliverable 4b: r-q97 Attached Calculated Field Ace2010 Page-0 Upgrade
    // =========================================================================

    [Fact]
    public void R_q97_attached_calculated_field_upgrades_ace2007_header_to_ace2010_matching_b99afe390d()
    {
        // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb (b99afe390d.a1 call 15)
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(Q97CompactRecordRelativePath);
        byte[] aceBeforeCompact = snapshots["accdb-before-compact"].Bytes;
        NativeImageReport aceReport = NativeImageInspector.VerifyStandalone(aceBeforeCompact, D, NativeImageInspectionOptions.Strict);
        Assert.True(aceReport.IsValid, FormatFindings(aceReport.Findings));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(aceBeforeCompact.AsSpan(0x14, 4)));

        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedCreatedBits));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(emptyAccdb.AsSpan(0x14, 4)));

        byte[] afterPlainAdd;
        using (var dbPlain = new WritableSqlFixture((byte[])emptyAccdb.Clone(), exclusive: true) { DateBitsProvider = () => FixedCreatedBits })
        {
            ExecOk(dbPlain, "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, K TEXT(30), V LONG, M MEMO)");
            SchemaWriter wPlain = dbPlain.OpenSchemaWriter(out _)!;
            SchemaOutcome plainRes = wPlain.AddField(
                dbPlain.Workspace,
                new AddFieldRequest("T", new NewField("PlainCol", NewFieldType.Long), SchemaRoute.Dao),
                FixedCreatedBits);
            Assert.True(plainRes.Succeeded, $"Plain AddField refused: {plainRes.Refused}");
            dbPlain.OnSchemaPublished(plainRes.ExtentPages);
            CloseDatabase(dbPlain);
            afterPlainAdd = dbPlain.Image.Snapshot();
        }

        // Control: appending a non-calculated field keeps page 0 version at 0x02 (Ace2007).
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(afterPlainAdd.AsSpan(0x14, 4)));

        byte[] afterCalcAdd;
        using (var db = new WritableSqlFixture(emptyAccdb, exclusive: true) { DateBitsProvider = () => FixedCreatedBits })
        {
            ExecOk(db, "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, K TEXT(30), V LONG, M MEMO)");
            ExecOk(db, "CREATE INDEX IX_K ON T (K)");

            SchemaWriter writer = db.OpenSchemaWriter(out _)!;
            SchemaOutcome calcRes = writer.AddField(
                db.Workspace,
                new AddFieldRequest(
                    "T",
                    new NewField("CalcV", NewFieldType.Long, Expression: "[V] * 2"),
                    SchemaRoute.Dao,
                    RuleBinder: new ExpressionRuleBinder(db.Context)),
                FixedCreatedBits);
            Assert.True(calcRes.Succeeded, $"Calculated AddField refused: {calcRes.Refused}");
            db.OnSchemaPublished(calcRes.ExtentPages);
            CloseDatabase(db);
            afterCalcAdd = db.Image.Snapshot();
        }

        // Page 0 offset 0x14 upgraded 0x02 (Ace2007) -> 0x03 (Ace2010), 0 inspector findings,
        // and FCMinReadVer/WriteVer/DesignVer persisted on table T's LvProp as 14.0.0000.0000.
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(afterCalcAdd.AsSpan(0x14, 4)));
        NativeImageReport report = NativeImageInspector.VerifyStandalone(afterCalcAdd, D, NativeImageInspectionOptions.Strict);
        Assert.True(report.IsValid, FormatFindings(report.Findings));
        PropertyMap tProps = report.UserTables.Single(t => t.Entry.Name == "T").Properties!.ObjectMap!;
        Assert.Equal("14.0.0000.0000", ReadPropText(tProps, "FCMinReadVer"));
        Assert.Equal("14.0.0000.0000", ReadPropText(tProps, "FCMinWriteVer"));
        Assert.Equal("14.0.0000.0000", ReadPropText(tProps, "FCMinDesignVer"));
    }

    // =========================================================================
    // Deliverable 4c: r-q95 Exclusive ACCDB Long + Scalar TableDefs.Append
    // =========================================================================

    [Fact]
    public void R_q95_exclusive_accdb_long_plus_scalar_tabledefs_append_succeeds_and_refuses_unrecorded_types()
    {
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb
        // (bf094a5daa.a1 calls 133 TIifDv, 150 TIifVr, 197 TDvShortTime, 222 TDvDouble, 247 TDvCur, 272 TDvText)
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedCreatedBits));

        byte[] snapshot;
        using (var db = new WritableSqlFixture(emptyAccdb, exclusive: true) { DateBitsProvider = () => FixedCreatedBits })
        {
            CreateDaoTableOk(db, "TIifDv", [
                new NewField("Id", NewFieldType.Long),
                new NewField("X", NewFieldType.Long, DefaultValue: "=IIf(False, 1)"),
            ]);
            ExecOk(db, "INSERT INTO TIifDv (Id) VALUES (1)");

            CreateDaoTableOk(db, "TIifVr", [
                new NewField("Id", NewFieldType.Long),
                new NewField("X", NewFieldType.Long, ValidationRule: "IIf(False, 1)"),
            ]);
            ExecOk(db, "INSERT INTO TIifVr (Id, X) VALUES (1, 10)");

            CreateDaoTableOk(db, "TDvShortTime", [
                new NewField("Id", NewFieldType.Long),
                new NewField("S", NewFieldType.Short, DefaultValue: "=Time()"),
                new NewField("SNoon", NewFieldType.Short, DefaultValue: "=#12:00:00#"),
                new NewField("SPm", NewFieldType.Short, DefaultValue: "=#12:00:01#"),
            ]);
            ExecOk(db, "INSERT INTO TDvShortTime (Id) VALUES (1)");

            CreateDaoTableOk(db, "TDvDouble", [
                new NewField("Id", NewFieldType.Long),
                new NewField("DDate", NewFieldType.Double, DefaultValue: "=Date()"),
                new NewField("DNow", NewFieldType.Double, DefaultValue: "=Now()"),
                new NewField("DTime", NewFieldType.Double, DefaultValue: "=Time()"),
            ]);
            ExecOk(db, "INSERT INTO TDvDouble (Id) VALUES (1)");

            CreateDaoTableOk(db, "TDvCur", [
                new NewField("Id", NewFieldType.Long),
                new NewField("CDateCol", NewFieldType.Currency, DefaultValue: "=Date()"),
                new NewField("CNowCol", NewFieldType.Currency, DefaultValue: "=Now()"),
                new NewField("CTimeCol", NewFieldType.Currency, DefaultValue: "=Time()"),
            ]);
            ExecOk(db, "INSERT INTO TDvCur (Id) VALUES (1)");

            CreateDaoTableOk(db, "TDvText", [
                new NewField("Id", NewFieldType.Long),
                new NewField("TDate", NewFieldType.Text, Size: 50, DefaultValue: "=Date()"),
                new NewField("TNow", NewFieldType.Text, Size: 50, DefaultValue: "=Now()"),
                new NewField("TTime", NewFieldType.Text, Size: 50, DefaultValue: "=Time()"),
            ]);
            ExecOk(db, "INSERT INTO TDvText (Id) VALUES (1)");

            // Review #12 negative boundaries: unrecorded exclusive Long + Byte, propertyless Long + Long,
            // and Long + Short with only ValidationRule (bf094a5daa.a1 records only DefaultValue on Short/Double/Currency) stay refused.
            SchemaWriter writerNeg = db.OpenSchemaWriter(out _)!;
            SchemaOutcome byteRes = writerNeg.CreateTable(
                db.Workspace,
                new CreateTableRequest(
                    "NegLongByte",
                    [new NewField("Id", NewFieldType.Long), new NewField("B", NewFieldType.Byte, DefaultValue: "1")],
                    SchemaRoute.Dao),
                FixedCreatedBits,
                FixedCreatedBits);
            Assert.NotNull(byteRes.Refused);
            Assert.Null(byteRes.Refused!.Value.Error);
            Assert.NotNull(byteRes.Refused!.Value.NotWritten);

            SchemaOutcome plainLongRes = writerNeg.CreateTable(
                db.Workspace,
                new CreateTableRequest(
                    "NegLongPlain",
                    [new NewField("Id", NewFieldType.Long), new NewField("X", NewFieldType.Long)],
                    SchemaRoute.Dao),
                FixedCreatedBits,
                FixedCreatedBits);
            Assert.NotNull(plainLongRes.Refused);
            Assert.Null(plainLongRes.Refused!.Value.Error);
            Assert.NotNull(plainLongRes.Refused!.Value.NotWritten);

            SchemaOutcome shortVrRes = writerNeg.CreateTable(
                db.Workspace,
                new CreateTableRequest(
                    "NegShortVr",
                    [new NewField("Id", NewFieldType.Long), new NewField("S", NewFieldType.Short, ValidationRule: "> 0")],
                    SchemaRoute.Dao,
                    RuleBinder: new ExpressionRuleBinder(db.Context)),
                FixedCreatedBits,
                FixedCreatedBits);
            Assert.NotNull(shortVrRes.Refused);
            Assert.Null(shortVrRes.Refused!.Value.Error);
            Assert.NotNull(shortVrRes.Refused!.Value.NotWritten);

            CloseDatabase(db);
            snapshot = db.Image.Snapshot();
        }

        NativeImageReport report = NativeImageInspector.VerifyStandalone(snapshot, D, NativeImageInspectionOptions.Strict);
        Assert.True(report.IsValid, FormatFindings(report.Findings));

        InspectedTable tiifDv = report.UserTables.Single(e => e.Entry.Name == "TIifDv");
        Assert.Equal("=IIf(False, 1)", ReadPropText(tiifDv.Properties!.Map(PropertySectionKind.ColumnValues, "X")!, "DefaultValue"));

        InspectedTable tiifVr = report.UserTables.Single(e => e.Entry.Name == "TIifVr");
        Assert.Equal("IIf(False, 1)", ReadPropText(tiifVr.Properties!.Map(PropertySectionKind.ColumnValues, "X")!, "ValidationRule"));

        InspectedTable tdvShort = report.UserTables.Single(e => e.Entry.Name == "TDvShortTime");
        Assert.Equal("=Time()", ReadPropText(tdvShort.Properties!.Map(PropertySectionKind.ColumnValues, "S")!, "DefaultValue"));

        InspectedTable tdvCur = report.UserTables.Single(e => e.Entry.Name == "TDvCur");
        Assert.Equal("=Date()", ReadPropText(tdvCur.Properties!.Map(PropertySectionKind.ColumnValues, "CDateCol")!, "DefaultValue"));
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string ReadPropText(PropertyMap map, string name)
    {
        StoredProperty prop = map.Properties.Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        return Encoding.Unicode.GetString(prop.Payload);
    }

    private static void CreateDaoTableOk(WritableSqlFixture db, string name, IReadOnlyList<NewField> fields)
    {
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome outcome = writer.CreateTable(
            db.Workspace,
            new CreateTableRequest(name, fields, SchemaRoute.Dao, RuleBinder: new ExpressionRuleBinder(db.Context)),
            FixedCreatedBits,
            FixedCreatedBits);
        Assert.True(outcome.Succeeded, $"DAO CreateTable({name}) failed: refused={outcome.Refused}, accepted={outcome.Accepted}");
        db.OnSchemaPublished(outcome.ExtentPages);
    }

    private static void AssertStandaloneAndMatched(string label, byte[] aceImg, byte[] oursImg)
    {
        NativeImageReport oursReport = NativeImageInspector.VerifyStandalone(oursImg, D, NativeImageInspectionOptions.Strict);
        Assert.True(oursReport.IsValid, $"{label} standalone findings: {FormatFindings(oursReport.Findings)}");

        NativeImageVerdict cmp = NativeImageComparison.Compare(aceImg, oursImg, D);
        Assert.Equal(ComparisonStatus.Matched, cmp.Status);
    }

    private static void AssertIndexLeavesMatchAce(byte[] aceImg, byte[] oursImg, string tableName, int physIndexOrdinal)
    {
        List<(int Entries, int Prefix, int Free)> aceLeaves = ReadIndexLeafStats(aceImg, tableName, physIndexOrdinal);
        List<(int Entries, int Prefix, int Free)> oursLeaves = ReadIndexLeafStats(oursImg, tableName, physIndexOrdinal);
        Assert.Equal(aceLeaves, oursLeaves);
    }

    private static List<(int Entries, int Prefix, int Free)> ReadIndexLeafStats(byte[] img, string tableName, int physIndexOrdinal)
    {
        NativeImageReport rep = NativeImageInspector.VerifyStandalone(img, D, NativeImageInspectionOptions.Strict);
        InspectedTable tbl = rep.UserTables.Single(t => t.Entry.Name == tableName);
        PhysicalIndex phys = tbl.Definition.PhysicalIndexes[physIndexOrdinal];
        using var fx = new WritableSqlFixture(img, readOnly: true);
        IReadOnlyList<uint> owned = UsageMaps.Pages(fx.Cache, D, phys.OwnedMap, (ulong)(img.Length / 4096), out _)!;
        var leaves = new List<(int Entries, int Prefix, int Free)>();
        foreach (uint pageNo in owned)
        {
            ReadOnlySpan<byte> page = img.AsSpan((int)pageNo * 4096, 4096);
            if (page[0] != 0x04)
            {
                continue;
            }

            IndexPage decoded = IndexPages.Decode(page, D, out _)!;
            leaves.Add((decoded.Count, decoded.PrefixLength, decoded.FreeCount));
        }

        return leaves;
    }

    private static long QuerySingleLong(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf)!;
        Assert.Null(sf);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out sf)!;
        Assert.Null(sf);
        Assert.False(cur.Eof);
        Assert.True(cur.Read(0, out NativeVariant v0, out _));
        return AsLong(v0);
    }

    private static (long, long, long) QueryThreeLongs(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf)!;
        Assert.Null(sf);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out sf)!;
        Assert.Null(sf);
        Assert.False(cur.Eof);
        Assert.True(cur.Read(0, out NativeVariant v0, out _));
        Assert.True(cur.Read(1, out NativeVariant v1, out _));
        Assert.True(cur.Read(2, out NativeVariant v2, out _));
        return (AsLong(v0), AsLong(v1), AsLong(v2));
    }

    private static Dictionary<string, (string Path, byte[] Bytes)> LoadKeptSnapshots(string recordRelativePath)
    {
        string fullPath = Path.Combine(SqlFixture.Root(), recordRelativePath.Replace('/', Path.DirectorySeparatorChar));
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        var snapshots = new Dictionary<string, (string Path, byte[] Bytes)>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString();
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op)
                && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                string filePath = ev.TryGetProperty("relativePath", out JsonElement pathEl) ? pathEl.GetString() ?? "" : "";
                byte[] image = Convert.FromHexString(bytesEl.GetString()!);
                snapshots[currentLabel] = (filePath, image);
                currentLabel = null;
            }
        }

        return snapshots;
    }

    private static void CloseDatabase(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        db.Workspace.Close();
    }

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(res.Succeeded, $"SQL '{sql}' failed: {res.Failure}");
    }

    private static string FormatFindings(IReadOnlyList<StructuralFinding> findings) =>
        string.Join("; ", findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}"));

    private static long AsLong(NativeVariant v) => v.Vt switch
    {
        5 => (long)v.Double, // VT_R8 (SUM)
        2 or 3 or 17 or 20 => v.Int64, // VT_I2 / VT_I4 / VT_UI1 / VT_I8
        _ => throw new InvalidOperationException($"Unexpected numeric variant vt={v.Vt}."),
    };

    [Theory]
    [InlineData((ushort)1031, (byte)1, (ushort)1252)] // 0x00010407 German Phonebook
    [InlineData((ushort)3082, (byte)0, (ushort)1252)] // 0x0C0A Spanish Modern
    [InlineData((ushort)1038, (byte)0, (ushort)1250)] // 0x040E Hungarian
    [InlineData((ushort)1039, (byte)0, (ushort)1252)] // 0x040F Icelandic
    [InlineData((ushort)1040, (byte)0, (ushort)1252)] // 0x0410 Italian
    public void R_q96_newly_admitted_locales_allow_ascii_ddl_field_name_pairs_and_refuse_non_ascii(
        ushort identifier,
        byte reserved,
        ushort codePage)
    {
        // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1)
        var sort = new TextSortOrder(identifier, reserved, 0);
        Assert.Equal(FieldNameClash.None, FieldNameComparison.FieldNameClashOf(["Id"], "S", sort, out _));
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.FieldNameClashOf(["Id"], "id", sort, out _));
        Assert.Equal(FieldNameClash.None, FieldNameComparison.ConstraintNameLookupClashOf("PK_K", "IX_S", sort, out _));

        // Review #12 negative boundaries: non-ASCII pairs (including German a/ä under 1031/1/0!) and unrecorded Reserved stay Undecided.
        Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameClashOf(["a"], "\u00e4", sort, out _));
        Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameClashOf(["Id"], "S", new TextSortOrder(1031, 2, 0), out _));

        // End-to-end multi-column CREATE TABLE K + CREATE INDEX IX_S under the locale.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, sort, codePage, FixedCreatedBits));
        using var db = new WritableSqlFixture(empty, exclusive: true) { DateBitsProvider = () => FixedCreatedBits };
        ExecOk(db, "CREATE TABLE K (Id LONG CONSTRAINT PK_K PRIMARY KEY, S TEXT(40))");
        ExecOk(db, "CREATE INDEX IX_S ON K (S)");
        CloseDatabase(db);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D, NativeImageInspectionOptions.Strict);
        Assert.True(report.IsValid, FormatFindings(report.Findings));
    }
}
