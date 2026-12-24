using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 170 (<c>R-TXN-1</c>, <c>R-CAT-1</c>, <c>R-FMT-1</c>, <c>R-SQL-1</c>):
/// replays <c>evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb</c> (<c>12304ba162.a1</c>)
/// end-to-end on BOTH ACCDB (<c>dbVersion120=128</c>) and Jet 4 MDB (<c>dbVersion40=64</c>):
/// <list type="bullet">
///   <item>Round 1 (Rollback): <c>BeginTrans</c> -> <c>CREATE TABLE TNew</c>, <c>ALTER TABLE TBase ADD COLUMN Extra TEXT(20)</c>,
///     <c>CREATE INDEX IX_BaseV ON TBase (V)</c>, <c>DROP INDEX IX_DropMe ON TDropMe</c>, <c>DROP TABLE TDropMe</c>,
///     <c>INSERT INTO TNew</c>, <c>UPDATE TBase SET Extra = 'x'</c> -> verify in-txn visibility and 0 bytes written to disk ->
///     <c>Rollback</c> -> verify reverted schema/rows -> <c>Close</c> -> byte-exact parity with
///     <c>accdb-after-rollback</c> / <c>mdb-after-rollback</c> (<c>p0+0xE02: 00 -> 03</c>, <c>MSysObjects</c>/<c>MSysACEs</c> counts).</item>
///   <item>Round 2 (CommitTrans): reopen -> <c>BeginTrans</c> -> <c>CREATE TABLE TCommit</c>,
///     <c>ALTER TABLE TBase ADD COLUMN ExtraC TEXT(20)</c>, <c>CREATE INDEX IX_BaseVC ON TBase (V)</c>,
///     <c>DROP INDEX IX_DropMe ON TDropMe</c>, <c>DROP TABLE TDropMe</c>, <c>INSERT INTO TCommit</c> ->
///     verify 0 bytes written to disk -> <c>CommitTrans</c> + <c>Close</c> -> byte-exact parity with
///     <c>accdb-after-commit</c> / <c>mdb-after-commit</c> (<c>p0+0xE02: 03 -> 05</c>).</item>
/// </list>
/// </summary>
public sealed class Wave170R94TransactionalDdlTests
{
    private const int DbFailOnError = 128;

    [Theory]
    [InlineData("accdb", "q94-p2-txnddl.accdb")]
    [InlineData("mdb", "q94-p2-txnddl.mdb")]
    public void R_q94_depth1_transactional_ddl_rollback_and_commit_match_ace_byte_exact(string prefix, string fileName)
    {
        EvidenceRecord record = LoadR94Record();
        byte[] beforeTxn = ReadSnapshotBytes(record, fileName, $"{prefix}-before-txn");
        byte[] inTxnBeforeRb = ReadSnapshotBytes(record, fileName, $"{prefix}-in-txn-before-rollback");
        byte[] afterRb = ReadSnapshotBytes(record, fileName, $"{prefix}-after-rollback");
        byte[] inTxnBeforeCommit = ReadSnapshotBytes(record, fileName, $"{prefix}-in-txn-before-commit");
        byte[] afterCommit = ReadSnapshotBytes(record, fileName, $"{prefix}-after-commit");

        Assert.Equal(beforeTxn, inTxnBeforeRb);
        Assert.Equal(afterRb, inTxnBeforeCommit);

        // Round 1: BeginTrans -> full DDL+DML mix -> inspect in-txn overlay -> Rollback -> Close.
        byte[] afterRbBytes;
        using (var db = new WritableSqlFixture((byte[])beforeTxn.Clone()))
        {
            ulong rbDateBits = ReadObjectDateUpdate(beforeTxn, "TBase");
            db.DateBitsProvider = () => rbDateBits;

            Assert.Null(db.Workspace.BeginTrans());

            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TNew (Id LONG CONSTRAINT PK_TNew PRIMARY KEY, Name TEXT(20))", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN Extra TEXT(20)", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_BaseV ON TBase (V)", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("DROP INDEX IX_DropMe ON TDropMe", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("DROP TABLE TDropMe", db, DbFailOnError));
            Assert.True(ActionExecutor.Execute("INSERT INTO TNew (Id, Name) VALUES (1, 'in-txn')", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("UPDATE TBase SET Extra = 'x' WHERE Id = 1", db, DbFailOnError).Succeeded);

            // In-transaction visibility: TNew exists, TDropMe is gone, TBase has Extra & IX_BaseV, DML rows visible.
            Assert.NotNull(db.Table("TNew"));
            Assert.Null(db.Table("TDropMe"));
            TableDefinition tBaseInTxn = db.Table("TBase")!;
            Assert.Contains(tBaseInTxn.Columns, c => c.Name == "Extra");
            Assert.Contains(tBaseInTxn.LogicalIndexes, ix => ix.Name == "IX_BaseV");
            Assert.Equal(["1|in-txn"], QueryRows(db, "SELECT Id, Name FROM TNew"));
            Assert.Equal(["1|100|x"], QueryRows(db, "SELECT Id, V, Extra FROM TBase"));

            // Zero bytes written to disk while inside BeginTrans.
            AssertImagesEqual($"{prefix}-in-txn-before-rollback", inTxnBeforeRb, db.Image.Snapshot());

            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, $"{rb.Error} {rb.Open} {rb.Detail}");
            db.OnSchemaPublished(db.PageCount);

            // Post-rollback visibility in the same session: TNew gone, TDropMe back with IX_DropMe, TBase reverted.
            Assert.Null(db.Table("TNew"));
            TableDefinition tDropBack = db.Table("TDropMe")!;
            Assert.Contains(tDropBack.LogicalIndexes, ix => ix.Name == "IX_DropMe");
            TableDefinition tBaseBack = db.Table("TBase")!;
            Assert.DoesNotContain(tBaseBack.Columns, c => c.Name == "Extra");
            Assert.DoesNotContain(tBaseBack.LogicalIndexes, ix => ix.Name == "IX_BaseV");
            Assert.Equal(["1|100"], QueryRows(db, "SELECT * FROM TBase"));
            Assert.Equal(["1|10"], QueryRows(db, "SELECT * FROM TDropMe"));

            // Close publishes deferred MSysObjects/MSysACEs counts (+1) and frees reserved extent (+1) -> p0+0xE02: 00 -> 03.
            Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            afterRbBytes = db.Image.Snapshot();
            AssertImagesEqual($"{prefix}-after-rollback", afterRb, afterRbBytes);
        }

        // Round 2: Reopen after-rollback image -> BeginTrans -> full DDL+DML mix -> CommitTrans -> Close.
        (ulong commitCreateDate, ulong commitUpdateDate) = ReadObjectDates(afterCommit, "TCommit");
        ulong commitBaseDate = ReadObjectDateUpdate(afterCommit, "TBase");
        byte[] afterCommitBytes;
        using (var db = new WritableSqlFixture((byte[])afterRbBytes.Clone()))
        {
            Assert.Null(db.Workspace.BeginTrans());

            int createDateCall = 0;
            db.DateBitsProvider = () => createDateCall++ == 0 ? commitCreateDate : commitUpdateDate;
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TCommit (Id LONG CONSTRAINT PK_TCommit PRIMARY KEY, Name TEXT(20))", db, DbFailOnError));

            db.DateBitsProvider = () => commitBaseDate;
            AssertDdlOk(ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN ExtraC TEXT(20)", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_BaseVC ON TBase (V)", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("DROP INDEX IX_DropMe ON TDropMe", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("DROP TABLE TDropMe", db, DbFailOnError));
            Assert.True(ActionExecutor.Execute("INSERT INTO TCommit (Id, Name) VALUES (1, 'committed')", db, DbFailOnError).Succeeded);

            // Zero bytes written to disk before CommitTrans.
            AssertImagesEqual($"{prefix}-in-txn-before-commit", inTxnBeforeCommit, db.Image.Snapshot());

            ResolutionOutcome cm = db.Workspace.CommitTrans();
            Assert.True(cm.Succeeded, $"{cm.Error} {cm.Open} {cm.Detail}");

            Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            afterCommitBytes = db.Image.Snapshot();
            AssertImagesEqual($"{prefix}-after-commit", afterCommit, afterCommitBytes);
        }

        // Fresh reopen verifies persisted schema and rows.
        using (var verify = new WritableSqlFixture((byte[])afterCommitBytes.Clone()))
        {
            Assert.Null(verify.Table("TDropMe"));
            TableDefinition tBaseFinal = verify.Table("TBase")!;
            Assert.Equal(["Id", "V", "ExtraC"], tBaseFinal.Columns.Select(c => c.Name).ToArray());
            Assert.Contains(tBaseFinal.LogicalIndexes, ix => ix.Name == "IX_BaseVC");
            Assert.Contains(tBaseFinal.LogicalIndexes, ix => ix.Name == "PK_TBase");
            Assert.Equal(["1|committed"], QueryRows(verify, "SELECT * FROM TCommit"));
        }
    }

    [Fact]
    public void Depth1_transactional_ddl_refuses_unrecorded_neighbours_by_name()
    {
        EvidenceRecord record = LoadR94Record();
        byte[] accdbBefore = ReadSnapshotBytes(record, "q94-p2-txnddl.accdb", "accdb-before-txn");

        using (var db = new WritableSqlFixture((byte[])accdbBefore.Clone()))
        {
            // Depth 2 nested BeginTrans refuses all DDL cleanly.
            Assert.Null(db.Workspace.BeginTrans());
            Assert.Null(db.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN X TEXT(10)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_D2 ON TBase (V)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("DROP INDEX IX_DropMe ON TDropMe", db, DbFailOnError).Failure?.NotModelled);
            Assert.True(db.Workspace.Rollback().Succeeded);

            // Depth 1 ADO route refuses ALTER ADD COLUMN LONG (only nullable Text on ACCDB is recorded in r-q63/r-oledb-odbc),
            // CREATE INDEX, and DROP INDEX cleanly.
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN X LONG", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_Ado ON TBase (V)", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlDropIndex",
                ActionExecutor.Execute("DROP INDEX IX_DropMe ON TDropMe", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);

            // Depth 1 unrecorded SQL shapes: NOT NULL, MEMO, UNIQUE index, DESC index, ALTER DROP COLUMN, ALTER DROP CONSTRAINT, QueryDef route.
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN M MEMO", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN Req LONG NOT NULL", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE UNIQUE INDEX UX_V ON TBase (V)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_VD ON TBase (V DESC)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase DROP COLUMN V", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TDropMe DROP CONSTRAINT IX_DropMe", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("DROP INDEX PK_TDropMe ON TDropMe", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN ExtraQ TEXT(20)", db, DbFailOnError, source: ActionErrorSource.QueryDef).Failure?.NotModelled);

            Assert.True(db.Workspace.Rollback().Succeeded);
        }

        // Jet 4 MDB depth 1 refuses unrecorded ALTER TABLE ADD COLUMN DOUBLE (Text is recorded in r-q94; Long is recorded in r-q98 b5b92e02aa.a1).
        byte[] mdbBefore = ReadSnapshotBytes(record, "q94-p2-txnddl.mdb", "mdb-before-txn");
        using (var mdb = new WritableSqlFixture((byte[])mdbBefore.Clone()))
        {
            Assert.Null(mdb.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN D DOUBLE", mdb, DbFailOnError).Failure?.NotModelled);
            Assert.True(mdb.Workspace.Rollback().Succeeded);
        }

        // Depth 1 exclusive session refuses ALTER ADD COLUMN / CREATE INDEX / DROP INDEX cleanly.
        using (var excl = new WritableSqlFixture((byte[])accdbBefore.Clone(), exclusive: true))
        {
            Assert.Null(excl.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN Extra TEXT(20)", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("CREATE INDEX IX_BaseV ON TBase (V)", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("DROP INDEX IX_DropMe ON TDropMe", excl, DbFailOnError).Failure?.NotModelled);
            Assert.True(excl.Workspace.Rollback().Succeeded);
        }

        // Depth 1 allocating CREATE INDEX + Rollback without CREATE TABLE (even if DROP TABLE also ran) refuses Rollback cleanly.
        using (var dbIdxRb = new WritableSqlFixture((byte[])accdbBefore.Clone()))
        {
            Assert.Null(dbIdxRb.Workspace.BeginTrans());
            AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_BaseV ON TBase (V)", dbIdxRb, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("DROP TABLE TDropMe", dbIdxRb, DbFailOnError));
            ResolutionOutcome rb = dbIdxRb.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }
    }

    private static void AssertDdlOk(ActionOutcome outcome) =>
        Assert.True(outcome.Succeeded, outcome.Failure?.ToString());

    private static string[] QueryRows(WritableSqlFixture db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        using (plan)
        {
            using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(cursor);
            List<string> rows = [];
            for (MoveOutcome m = cursor.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
            {
                Assert.Null(cursor.FetchFailure);
                string[] cols = new string[plan.Columns.Count];
                for (int i = 0; i < cols.Length; i++)
                {
                    Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                    cols[i] = v.Type switch
                    {
                        VarType.Null => "<NULL>",
                        VarType.I4 => ((int)v.Int64).ToString(),
                        VarType.Bstr => v.Pointer == 0 ? "" : new string(Bstrs.Chars(v.Pointer)),
                        _ => v.Type.ToString(),
                    };
                }
                rows.Add(string.Join("|", cols));
            }
            Assert.Null(cursor.FetchFailure);
            return [.. rows];
        }
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName) =>
        ReadObjectDates(image, objectName).DateUpdate;

    private static void AssertImagesEqual(string label, byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        const int PageSize = 4096;
        List<string> diffs = [];
        for (int p = 0; p < expected.Length / PageSize; p++)
        {
            int pageStart = p * PageSize;
            for (int off = 0; off < PageSize; off++)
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

    private static EvidenceRecord LoadR94Record()
    {
        string path = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q94-ready-gate",
            "txn-ddl-begintrans-commit-rollback-accdb-mdb",
            "r-q94-ready-gate.txn-ddl-begintrans-commit-rollback-accdb-mdb.12304ba162.a1.json");
        return EvidenceJson.Read<EvidenceRecord>(path);
    }

    private static byte[] ReadSnapshotBytes(EvidenceRecord record, string fileName, string pointName)
    {
        bool seenPoint = false;
        foreach (CaptureEvent ev in record.Capture!.Events)
        {
            if (ev is FilesEvent fse && string.Equals(fse.Label, pointName, StringComparison.Ordinal))
            {
                seenPoint = true;
            }
            else if (seenPoint && ev is HandleEvent he && he.Op == "read" && he.Bytes is { Length: > 0 }
                && (he.RelativePath?.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return Convert.FromHexString(he.Bytes);
            }
        }
        throw new InvalidOperationException($"Snapshot {pointName}/{fileName} not found.");
    }

    private static (ulong DateCreate, ulong DateUpdate) ReadObjectDates(byte[] image, string objectName)
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        using var file = new MemoryDatabaseFile(image, d.PageSize);
        var cache = new PageCache(file, file.Incarnation, d.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, d, file.PageCount, out _)!;
        CatalogEntry entry = catalog.Entries.Single(e =>
            string.Equals(e.Name, objectName, StringComparison.OrdinalIgnoreCase) && e.ParentId == catalog.TablesContainer);
        return (entry.DateCreateBits!.Value, entry.DateUpdateBits!.Value);
    }
}
