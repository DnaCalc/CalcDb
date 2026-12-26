using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 196 Track 1 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>II-11 §28</c>):
/// <list type="bullet">
/// <item>Deliverable 1 (<c>evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb</c>
/// <c>d0faa914be.a1</c> calls 276..357): replays the full exclusive Jet 4 MDB session (<c>CreateDatabase(..., 64)</c>)
/// verifying step 342 (<c>CREATE TABLE TDup1 (A LONG, a LONG)</c> -> ACE 3380, never <c>NotModelled</c>),
/// steps 343..356 (<c>TDup2</c>, <c>TAcc1</c>, <c>TAcc2</c>, <c>TRes</c>, <c>TLen64</c>, <c>TLen65</c>, <c>TSpc*</c>),
/// and 0-finding <see cref="NativeImageComparison"/> parity against the kept <c>mdb-after-all</c> snapshot (52p),
/// while keeping shared (both non-reserved and reserved-extent) and depth-1 transactional Jet 4 MDB SQL 3380 refused by name.</item>
/// <item>Deliverable 3b engine closure (<c>evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb</c>
/// <c>09167f3967.a1</c> call 137): verifies <see cref="SchemaWriter.DropCheckConstraint"/> and
/// <see cref="SchemaWriter.AddCheckConstraint"/> scope prior-publication checks to <see cref="PageCache.Counters"/>
/// (<see cref="CacheCounters.Publications"/>) so a fresh <c>OpenDatabase</c> session sharing a
/// <see cref="TransactionCoordinator"/> with previously closed sessions succeeds on multi-CHECK
/// <c>ALTER TABLE ... ADD/DROP CONSTRAINT</c>, while a prior non-allocating publication on the same session stays refused.</item>
/// </list>
/// </summary>
public sealed class Wave196R103R106EngineClosureTests
{
    private const int DbFailOnError = 128;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedNow = new(2026, 12, 26, 10, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public void R_q103_exclusive_jet4_mdb_ddl_3380_and_fieldname_pairs_match_mdb_after_all_with_zero_findings()
    {
        // evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb
        // (d0faa914be.a1 calls 276..357: eng.CreateDatabase(..., 64) opens Jet 4 MDB exclusively).
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q103-ready-gate",
            "sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb");
        byte[] oracleSnap = snaps["mdb-after-all"];

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D);
        using var db = new WritableSqlFixture(empty, exclusive: true);

        AssertOk(ActionExecutor.Execute("CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, Cat TEXT(10), Grp TEXT(10), Score LONG, Val LONG)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (1, 'A', 'X', 100, 10)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (2, 'A', 'Y', 100, 20)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (3, 'B', 'X', 80, 30)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (4, 'B', 'Y', 80, 40)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (5, 'C', 'X', 60, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (6, 'C', 'Y', 40, 60)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TC (CID LONG CONSTRAINT PK_TC PRIMARY KEY, PID LONG, Tag TEXT(10))", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (10, 1, 't1')", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (11, 1, 't2')", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (12, 2, 't3')", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (13, 3, 't4')", db, DbFailOnError));

        // Call 308: CreateQueryDef QOwner
        QueryDefinitionCompilation qOwnerComp = QueryDefinitionCompiler.Compile("SELECT ID, Cat FROM TP ORDER BY ID WITH OWNERACCESS OPTION");
        Assert.True(qOwnerComp.Succeeded, qOwnerComp.Failure?.ToString());
        ulong nowBits = SchemaWriter.DateBits(FixedNow);
        SchemaOutcome qOwnerOut = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("QOwner", qOwnerComp.Family, qOwnerComp.Rows!),
            nowBits,
            nowBits,
            out _);
        Assert.True(qOwnerOut.Succeeded, qOwnerOut.Refused?.NotWritten ?? qOwnerOut.Accepted.Detail);
        db.OnSchemaPublished(qOwnerOut.ExtentPages);

        // Calls 312..337: TScan
        AssertOk(ActionExecutor.Execute("CREATE TABLE TScan (ID LONG, Pad TEXT(255))", db, DbFailOnError));
        for (int i = 1; i <= 18; i++)
        {
            char ch = (char)('a' + i - 1);
            AssertOk(ActionExecutor.Execute($"INSERT INTO TScan VALUES ({i}, String(240,'{ch}'))", db, DbFailOnError));
        }
        AssertOk(ActionExecutor.Execute("DELETE FROM TScan WHERE ID IN (2, 10, 11, 12, 13)", db, DbFailOnError));
        for (int i = 0; i < 6; i++)
        {
            char ch = (char)('A' + i);
            AssertOk(ActionExecutor.Execute($"INSERT INTO TScan VALUES ({101 + i}, String(240,'{ch}'))", db, DbFailOnError));
        }

        // Call 342 (CP62 stop): CREATE TABLE TDup1 (A LONG, a LONG) -> ACE 3380 (never NotModelled!)
        ActionOutcome dupCreate = ActionExecutor.Execute("CREATE TABLE TDup1 (A LONG, a LONG)", db, DbFailOnError);
        Assert.False(dupCreate.Succeeded);
        Assert.False(dupCreate.Failure?.IsNotModelled);
        Assert.Equal(3380, dupCreate.Failure?.Number);
        Assert.Equal("Field 'a' already exists in table 'TDup1'.", dupCreate.Failure?.Message);

        // Calls 343..356
        AssertOk(ActionExecutor.Execute("CREATE TABLE TDup2 (A LONG)", db, DbFailOnError));
        ActionOutcome dupAlter = ActionExecutor.Execute("ALTER TABLE TDup2 ADD COLUMN a LONG", db, DbFailOnError);
        Assert.False(dupAlter.Succeeded);
        Assert.False(dupAlter.Failure?.IsNotModelled);
        Assert.Equal(3380, dupAlter.Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE TAcc1 (e LONG, é LONG)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TAcc2 (e LONG)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("ALTER TABLE TAcc2 ADD COLUMN é LONG", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TRes ([Select] LONG, [From] LONG, [Order] LONG, [Group] LONG, [Text] TEXT(10), [Date] DATETIME, [Value] LONG, [Index] LONG)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TLen64 (c012345678901234567890123456789012345678901234567890123456789012 LONG)", db, DbFailOnError));
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE TLen65 (c0123456789012345678901234567890123456789012345678901234567890123 LONG)", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE t012345678901234567890123456789012345678901234567890123456789012 (ID LONG)", db, DbFailOnError));
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE t0123456789012345678901234567890123456789012345678901234567890123 (ID LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE TSpc1 ([ A ] LONG)", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE TSpc3 ([A ] LONG)", db, DbFailOnError));
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [ TSpcT1 ] (ID LONG)", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE [TSpcT2 ] (ID LONG)", db, DbFailOnError));

        FlushClose(db);
        byte[] finalImg = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(finalImg, D).Problems);

        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleSnap, finalImg, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"mdb-after-all (exclusive): NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void Jet4_mdb_duplicate_field_3380_refuses_unrecorded_shared_and_in_transaction_neighbours()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D);

        // 1. Shared Jet 4 MDB with no reserved session pages still refuses by name.
        using (var shared = new WritableSqlFixture(empty, exclusive: false))
        {
            ActionOutcome res = ActionExecutor.Execute("CREATE TABLE TDup1 (A LONG, a LONG)", shared, DbFailOnError);
            Assert.False(res.Succeeded);
            Assert.True(res.Failure?.IsNotModelled);
            Assert.Equal("NotModelled.SchemaWriter", res.Failure?.NotModelled);
        }

        // 2. Shared Jet 4 MDB WITH >= 2 reserved session pages (after an earlier CREATE TABLE) also refuses by name
        //    (only exclusive-session Jet 4 MDB SQL 3380 is recorded in d0faa914be.a1 calls 276, 342).
        using (var sharedReserved = new WritableSqlFixture(empty, exclusive: false))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TPrior (ID LONG)", sharedReserved, DbFailOnError));
            Assert.True(sharedReserved.Workspace.SessionReservedPages(sharedReserved.Cache).Count >= 2);
            ActionOutcome res = ActionExecutor.Execute("CREATE TABLE TDup1 (A LONG, a LONG)", sharedReserved, DbFailOnError);
            Assert.False(res.Succeeded);
            Assert.True(res.Failure?.IsNotModelled);
            Assert.Equal("NotModelled.SchemaWriter", res.Failure?.NotModelled);
        }

        // 3. Exclusive Jet 4 MDB inside BeginTrans (depth 1) still refuses by name.
        using (var excl = new WritableSqlFixture(empty, exclusive: true))
        {
            Assert.Null(excl.Workspace.BeginTrans());
            ActionOutcome res = ActionExecutor.Execute("CREATE TABLE TDup1 (A LONG, a LONG)", excl, DbFailOnError);
            Assert.False(res.Succeeded);
            Assert.True(res.Failure?.IsNotModelled);
            Assert.Null(excl.Workspace.Rollback().Error);
        }
    }

    [Fact]
    public void R_q106_drop_one_of_multiple_checks_succeeds_in_fresh_session_sharing_workspace_with_prior_closed_session()
    {
        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 call 137):
        // adb3 opens q106-p1-check.accdb fresh on the same DAO Workspace where earlier closed sessions (adb0/adb1)
        // had already recorded publications in TransactionCoordinator.Publications.
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q106-ready-gate",
            "ddl-check-constraints-and-syntax-accdb-mdb");
        byte[] beforeDrop = snaps["accdb-after-dml"];
        byte[] expectedAfterDrop = snaps["accdb-after-drop"];

        var publisher = new MultiSessionPublisher();
        var sharedWorkspace = new TransactionCoordinator(new LockerId(1)) { Publisher = publisher };
        // Simulate an earlier closed session publishing on the same Workspace (different PageCache FileIncarnation).
        byte[] scratchEmpty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using (var earlierFile = new MemoryDatabaseFile(scratchEmpty, D.PageSize))
        {
            var earlierCache = new PageCache(earlierFile, earlierFile.Incarnation, D.PageSize, 64);
            publisher.Bind(earlierCache, earlierFile);
            CatalogSnapshot earlierCat = CatalogBootstrap.Open(earlierCache, D, earlierFile.PageCount, out _)!;
            var earlierWriter = new SchemaWriter(earlierCache, D, earlierCat, earlierFile.PageCount, NewDatabaseRequest.GeneralLegacySort);
            SchemaOutcome created = earlierWriter.CreateTable(
                sharedWorkspace,
                new CreateTableRequest("TEarlier", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
                SchemaWriter.DateBits(FixedNow),
                SchemaWriter.DateBits(FixedNow));
            Assert.True(created.Succeeded);
            Assert.NotEmpty(sharedWorkspace.Publications);
            if (sharedWorkspace.NeedsCloseCommit(earlierCache))
            {
                (MutationOpen closeOpen, string? closeDetail) = sharedWorkspace.PublishCloseCommit(earlierCache);
                Assert.Equal(MutationOpen.None, closeOpen);
                Assert.Null(closeDetail);
            }
        }

        // Now open accdb-after-dml in a fresh session (new PageCache FileIncarnation) sharing sharedWorkspace,
        // and execute call 137: DAO ALTER TABLE C2 DROP CONSTRAINT CK_C2_Pos.
        byte[] afterCall137;
        using (var file = new MemoryDatabaseFile([.. beforeDrop], D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
            publisher.Bind(cache, file);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
            var writer = new SchemaWriter(cache, D, cat, file.PageCount, NewDatabaseRequest.GeneralLegacySort);
            SchemaOutcome dropped = writer.DropCheckConstraint(
                sharedWorkspace,
                new DropCheckConstraintRequest("C2", "CK_C2_Pos", SchemaRoute.Sql),
                SchemaWriter.DateBits(FixedNow));
            Assert.True(dropped.Succeeded, dropped.Refused?.NotWritten ?? dropped.Accepted.Detail);
            if (sharedWorkspace.NeedsCloseCommit(cache))
            {
                (MutationOpen closeOpen, string? closeDetail) = sharedWorkspace.PublishCloseCommit(cache);
                Assert.Equal(MutationOpen.None, closeOpen);
                Assert.Null(closeDetail);
            }
            afterCall137 = file.Snapshot();
        }

        // Then session acn4 (calls 148..152): ADO ALTER TABLE C1 DROP CONSTRAINT CK_C1_Age + post-drop INSERTs -> matches accdb-after-drop!
        byte[] afterCall152;
        using (var db2 = new WritableSqlFixture(afterCall137))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE C1 DROP CONSTRAINT CK_C1_Age", db2, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("INSERT INTO C2 VALUES (10, -5, 10)", db2, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("INSERT INTO C1 VALUES (10, -99, 'afterdrop')", db2, DbFailOnError, source: ActionErrorSource.Ado));
            FlushClose(db2);
            afterCall152 = db2.Image.Snapshot();
        }

        NativeImageVerdict verdict = NativeImageComparison.Compare(expectedAfterDrop, afterCall152, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"accdb-after-drop: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));

        // Fresh session sharing sharedWorkspace (which already has prior publications on other PageCaches) also
        // succeeds on AddCheckConstraint onto an existing LvProp table (r-q106 call 46 C2 ADD CHECK).
        using (var addFile = new MemoryDatabaseFile(snaps["accdb-after-create"], D.PageSize))
        {
            var addCache = new PageCache(addFile, addFile.Incarnation, D.PageSize, 128);
            publisher.Bind(addCache, addFile);
            CatalogSnapshot addCat = CatalogBootstrap.Open(addCache, D, addFile.PageCount, out _)!;
            var addWriter = new SchemaWriter(addCache, D, addCat, addFile.PageCount, NewDatabaseRequest.GeneralLegacySort);
            SchemaOutcome added = addWriter.AddCheckConstraint(
                sharedWorkspace,
                new AddCheckConstraintRequest("C2", "CK_C2_Pos", "Lo", "Lo >= 0", SchemaRoute.Ado),
                SchemaWriter.DateBits(FixedNow),
                SchemaWriter.DateBits(FixedNow));
            Assert.True(added.Succeeded, added.Refused?.NotWritten ?? added.Accepted.Detail);
        }

        // Same-session non-allocating publication on the active PageCache STILL refuses DropCheckConstraint by name.
        using (var sameSession = new WritableSqlFixture(beforeDrop))
        {
            AssertOk(ActionExecutor.Execute("UPDATE C2 SET Lo = 2 WHERE ID = 1", sameSession, DbFailOnError));
            Assert.False(sameSession.Workspace.NeedsCloseCommit(sameSession.Cache));
            Assert.True(sameSession.Cache.Counters.Publications > 0);
            ActionOutcome refused = ActionExecutor.Execute("ALTER TABLE C2 DROP CONSTRAINT CK_C2_Pos", sameSession, DbFailOnError);
            Assert.False(refused.Succeeded);
            Assert.True(refused.Failure?.IsNotModelled == true, $"Expected NotModelled, got: {refused.Failure}");
            Assert.Equal("NotModelled.SchemaWriter", refused.Failure?.NotModelled);
        }
    }

    private static void AssertOk(ActionOutcome outcome) =>
        Assert.True(outcome.Succeeded, outcome.Failure?.ToString() ?? "Action failed");

    private sealed class MultiSessionPublisher : IPublicationTarget
    {
        private readonly Dictionary<PageCache, MemoryDatabaseFile> _files = [];

        public void Bind(PageCache cache, MemoryDatabaseFile file) => _files[cache] = file;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            if (_files.TryGetValue(cache, out MemoryDatabaseFile? file))
            {
                failure = null;
                return file;
            }
            failure = "unknown cache";
            return null;
        }
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            db.OnSchemaPublished(db.PageCount);
        }
    }

    private static Dictionary<string, byte[]> ReadAllDbSnapshots(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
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
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= D.PageSize)
                {
                    result[currentLabel] = bytes;
                    currentLabel = null;
                }
            }
        }
        return result;
    }

    private static string RepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        while (cur is not null && !File.Exists(Path.Combine(cur, "CalcDb.slnx")))
        {
            cur = Path.GetDirectoryName(cur);
        }
        return cur ?? throw new InvalidOperationException("CalcDb.slnx not found.");
    }
}
