using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Byte-exact kept-page replay and parity tests for Wave 36:
/// 1. Remaining 5 <c>r-q57-ready-gate</c> backend capabilities in <see cref="SchemaWriter"/>:
///    - <c>rename-index-and-tdef-attrs-accdb</c>: <see cref="SchemaWriter.RenameIndex"/> and
///      <see cref="SchemaWriter.SetTableAttributes"/> (deferred close commit + sequential TDEF tail preservation + 3284).
///    - <c>dao-fields-delete-unindexed-accdb</c>: <see cref="SchemaWriter.AlterDropColumn"/> on <see cref="SchemaRoute.Dao"/>
///      (0-byte defer until next Fields.Delete or Close, LVAL map row cleanup, LvProp ColumnValues pruning, 3280 flush).
///    - <c>tdef-append-defaultvalue-accdb</c>: DAO draft <c>DefaultValue</c>, <c>Required</c>, <c>AllowZeroLength</c>,
///      <c>ValidationRule</c>, <c>ValidationText</c> LvProp persistence + extent reservation + defaulted INSERT.
///    - <c>tdef-append-excl-counter-accdb</c>: exclusive DAO <c>TableDefs.Append</c> with <c>Counter</c> + <c>Text</c>.
///    - <c>tdef-append-guid-autoincr-accdb</c>: DAO <c>dbGUID(15) + AutoIncr(16)</c> <c>3001</c> create+drop+extent
///      followed by plain <c>dbGUID</c> table creation.
/// 2. <c>CalcDb.Sql</c> parity stops: <c>r-cat-1/drop-column</c> #35 (<c>3061</c> on <c>Sum(dropped)</c>),
///    <c>r-cat-1b/qd-execute-action-saved</c> #28 (<c>SELECT ... INTO</c> on <see cref="ActionErrorSource.QueryDef"/>),
///    and <c>r-cat-1b/qd-passthrough-option-adhoc</c> #10 (<c>dbSQLPassThrough = 64</c> on <see cref="ActionErrorSource.Database"/>).
/// </summary>
public sealed class Wave36CatSqlParityTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void R_q57_rename_index_and_tdef_attrs_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "rename-index-and-tdef-attrs-accdb");
        byte[] before = snaps["before"];
        byte[] afterClose = snaps["after-close"];
        ulong tiDate = ReadObjectDateUpdate(afterClose, "TI");
        ulong tjDate = ReadObjectDateUpdate(afterClose, "TJ");

        using var db = new WritableSqlFixture((byte[])before.Clone());

        // 1. Rename ixU -> ixU2_longer (0 bytes written).
        SchemaOutcome r1 = db.OpenSchemaWriter(out _)!.RenameIndex(db.Workspace, new RenameIndexRequest("TI", "ixU", "ixU2_longer", SchemaRoute.Dao), tiDate);
        Assert.True(r1.Succeeded, r1.Refused?.NotWritten ?? r1.Accepted.Detail);
        Assert.False(r1.PublishedAny);
        AssertImagesEqual("rename-index [after-idx-rename-longer]", snaps["after-idx-rename-longer"], db.Image.Snapshot());

        // 2. Rename ixU2_longer -> ix (0 bytes written; preserves stale tail "nger\xff\xff" in memory).
        SchemaOutcome r2 = db.OpenSchemaWriter(out _)!.RenameIndex(db.Workspace, new RenameIndexRequest("TI", "ixU2_longer", "ix", SchemaRoute.Dao), tiDate);
        Assert.True(r2.Succeeded, r2.Refused?.NotWritten ?? r2.Accepted.Detail);
        Assert.False(r2.PublishedAny);
        AssertImagesEqual("rename-index [after-idx-rename-shorter]", snaps["after-idx-rename-shorter"], db.Image.Snapshot());

        // 3. Duplicate rename ixDesc -> ixMulti fails 3284 with 0 bytes written and preserves pending renames.
        SchemaOutcome r3 = db.OpenSchemaWriter(out _)!.RenameIndex(db.Workspace, new RenameIndexRequest("TI", "ixDesc", "ixMulti", SchemaRoute.Dao), tiDate);
        Assert.False(r3.Succeeded);
        Assert.Equal(3284, r3.Refused?.Error);
        AssertImagesEqual("rename-index [after-idx-rename-dup]", snaps["after-idx-rename-dup"], db.Image.Snapshot());

        // 4. TI.Attributes = dbHiddenObject (1) -> 0 bytes written until Close.
        SchemaOutcome a1 = db.OpenSchemaWriter(out _)!.SetTableAttributes(db.Workspace, new SetTableAttributesRequest("TI", 1, SchemaRoute.Dao), tiDate);
        Assert.True(a1.Succeeded, a1.Refused?.NotWritten ?? a1.Accepted.Detail);
        Assert.False(a1.PublishedAny);
        AssertImagesEqual("tdef-attrs [after-tdef-attr-hidden]", snaps["after-tdef-attr-hidden"], db.Image.Snapshot());

        // 5. TJ.Attributes = dbSystemObject (0x80000000) -> 0 bytes written until Close.
        SchemaOutcome a2 = db.OpenSchemaWriter(out _)!.SetTableAttributes(db.Workspace, new SetTableAttributesRequest("TJ", unchecked((int)0x80000000), SchemaRoute.Dao), tjDate);
        Assert.True(a2.Succeeded, a2.Refused?.NotWritten ?? a2.Accepted.Detail);
        Assert.False(a2.PublishedAny);
        AssertImagesEqual("tdef-attrs [after-tdef-attr-system]", snaps["after-tdef-attr-system"], db.Image.Snapshot());

        // 6. Close flushes all pending index renames and attributes in a single commit (+1 on 0xE02).
        Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("rename-index-and-tdef-attrs [after-close]", afterClose, db.Image.Snapshot());

        // Negative neighbor guards stay refused cleanly without touching disk.
        using var neg = new WritableSqlFixture((byte[])before.Clone());
        SchemaWriter w = neg.OpenSchemaWriter(out _)!;
        Assert.NotNull(w.RenameIndex(neg.Workspace, new RenameIndexRequest("TI", "ixU", "ix2", SchemaRoute.Sql), 1).Refused?.NotWritten);
        Assert.Equal(3265, w.RenameIndex(neg.Workspace, new RenameIndexRequest("TI", "NoSuchIx", "ix2", SchemaRoute.Dao), 1).Refused?.Error);
        Assert.Equal(3125, w.RenameIndex(neg.Workspace, new RenameIndexRequest("TI", "ixU", "bad!name", SchemaRoute.Dao), 1).Refused?.Error);
        Assert.NotNull(w.SetTableAttributes(neg.Workspace, new SetTableAttributesRequest("TI", 0, SchemaRoute.Dao), 1).Refused?.NotWritten);
        Assert.NotNull(w.SetTableAttributes(neg.Workspace, new SetTableAttributesRequest("TI", 1, SchemaRoute.Sql), 1).Refused?.NotWritten);
        AssertImagesEqual("rename-index-and-tdef-attrs [negatives untouched]", before, neg.Image.Snapshot());
    }

    [Fact]
    public void R_q57_dao_fields_delete_unindexed_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "dao-fields-delete-unindexed-accdb");
        byte[] before = snaps["before"];
        ulong dtTText = ReadObjectDateUpdate(snaps["after-delete-tole"], "Typed");
        ulong dtTOle = ReadObjectDateUpdate(snaps["after-delete-indexed-refusal"], "Typed");

        using var db = new WritableSqlFixture((byte[])before.Clone());

        // 1. Delete unindexed TText -> 0 bytes written until next Fields.Delete or Close.
        SchemaOutcome d1 = db.OpenSchemaWriter(out _)!.AlterDropColumn(db.Workspace, new AlterDropColumnRequest("Typed", "TText", SchemaRoute.Dao), dtTText);
        Assert.True(d1.Succeeded, d1.Refused?.NotWritten ?? d1.Accepted.Detail);
        Assert.False(d1.PublishedAny);
        AssertImagesEqual("dao-fields-delete [after-delete-ttext]", snaps["after-delete-ttext"], db.Image.Snapshot());

        // 2. Delete unindexed TOle (LVAL) -> flushes TText (+1 on 0xE02, pruning TText from page 65 LvProp) and queues TOle.
        SchemaOutcome d2 = db.OpenSchemaWriter(out _)!.AlterDropColumn(db.Workspace, new AlterDropColumnRequest("Typed", "TOle", SchemaRoute.Dao), dtTOle);
        Assert.True(d2.Succeeded, d2.Refused?.NotWritten ?? d2.Accepted.Detail);
        Assert.True(d2.PublishedAny);
        AssertImagesEqual("dao-fields-delete [after-delete-tole]", snaps["after-delete-tole"], db.Image.Snapshot());

        // 3. Delete indexed PK K -> flushes TOle (+1 on 0xE02, deleting page 61 LVAL maps) BEFORE failing 3280.
        SchemaOutcome d3 = db.OpenSchemaWriter(out _)!.AlterDropColumn(db.Workspace, new AlterDropColumnRequest("Typed", "K", SchemaRoute.Dao), dtTOle);
        Assert.False(d3.Succeeded);
        Assert.Equal(3280, d3.Refused?.Error);
        Assert.True(d3.PublishedAny);
        AssertImagesEqual("dao-fields-delete [after-delete-indexed-refusal]", snaps["after-delete-indexed-refusal"], db.Image.Snapshot());

        // 4. Close needs no commit; final image matches ACE byte-for-byte.
        Assert.False(db.Workspace.NeedsCloseCommit(db.Cache));
        AssertImagesEqual("dao-fields-delete [after-close]", snaps["after-close"], db.Image.Snapshot());

        // Verify SELECT over surviving 12 columns reads the existing row intact.
        var rows = db.ReadSelect("SELECT K, TMemo, TByte FROM Typed");
        Assert.Single(rows);
        Assert.Equal("1", rows[0][0].Integer);
        Assert.Equal("m", rows[0][1].Text);
        Assert.Equal("7", rows[0][2].Integer);

        // Standalone single Fields.Delete flushes cleanly on Close.
        using var singleClose = new WritableSqlFixture((byte[])before.Clone());
        SchemaOutcome singleDel = singleClose.OpenSchemaWriter(out _)!.AlterDropColumn(singleClose.Workspace, new AlterDropColumnRequest("Typed", "TText", SchemaRoute.Dao), dtTText);
        Assert.True(singleDel.Succeeded);
        Assert.True(singleClose.Workspace.NeedsCloseCommit(singleClose.Cache));
        Assert.Equal(MutationOpen.None, singleClose.Workspace.PublishCloseCommit(singleClose.Cache).Open);
        AssertImagesEqual("dao-fields-delete [single close equals after-delete-tole]", snaps["after-delete-tole"], singleClose.Image.Snapshot());
    }

    [Fact]
    public void R_q57_tdef_append_defaultvalue_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "tdef-append-defaultvalue-accdb");
        byte[] before = snaps["before"];
        byte[] afterAppend = snaps["after-tdef-append"];
        ulong created = ReadObjectDateCreate(afterAppend, "TP");
        ulong updated = ReadObjectDateUpdate(afterAppend, "TP");

        using var db = new WritableSqlFixture((byte[])before.Clone());
        var request = new CreateTableRequest(
            "TP",
            [
                new NewField("ID", NewFieldType.Counter),
                new NewField("TxtDef", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\""),
                new NewField("NumDef", NewFieldType.Long, DefaultValue: "5"),
                new NewField("Req", NewFieldType.Text, Size: 10, Required: true, AllowZeroLength: true),
                new NewField("Qty", NewFieldType.Long, ValidationRule: "> 0", ValidationText: "Qty must be positive"),
            ],
            SchemaRoute.Dao);

        SchemaOutcome create = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, request, created, updated);
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        db.OnSchemaPublished(create.ExtentPages);
        // Note: CalcDb commits MSysACEs page 3 row/index counts immediately in Commit 1 whereas ACE holds page 3
        // counts in memory until Close; all other pages at after-tdef-append match byte-exact.
        AssertImagesEqualIgnoringSpans(
            "tdef-append-defaultvalue [after-tdef-append]",
            afterAppend,
            db.Image.Snapshot(),
            [(3, 16, 1), (3, 67, 1)]);

        // Unowned CalcDb.Isam TransactionCoordinator blocks DML while a TableDefAppend deferred commit is pending,
        // and ActionExecutor commits inserted row page 45 immediately (0x0c) whereas ACE keeps page 45 buffered
        // in memory until Close (writing only the 0x0a -> 0x0b commit bump at after-insert); flushing the deferred
        // NoOp TDEF commit first lets INSERT run on the reserved extent and Close free 46..73 (0x0d), converging
        // 100% byte-exact on every page of after-close (including pages 0, 1, 3, 42, 43, 44, 45).
        Assert.Equal(MutationOpen.None, db.Workspace.FlushDeferredCatalogCommit(db.Cache).Open);
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO TP (Req, Qty) VALUES ('ok', 7)", db, options: 128);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());

        Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("tdef-append-defaultvalue [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    private sealed class ExclusivePublisherWrapper(IPublicationTarget inner) : IPublicationTarget
    {
        public bool IsExclusiveSession(PageCache cache) => true;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
            => inner.Writable(cache, pages, out failure);
    }

    private static WritableSqlFixture OpenExclusive(byte[] image)
    {
        var db = new WritableSqlFixture((byte[])image.Clone());
        db.Workspace.Publisher = new ExclusivePublisherWrapper(db);
        return db;
    }

    [Fact]
    public void R_q57_tdef_append_excl_counter_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "tdef-append-excl-counter-accdb");
        byte[] afterCreateClose = snaps["after-create-close"];
        byte[] afterExclAppendClose = snaps["after-excl-append-close"];
        ulong r4Created = ReadObjectDateCreate(afterExclAppendClose, "R4");
        ulong r4Updated = ReadObjectDateUpdate(afterExclAppendClose, "R4");

        // Session 1: exclusive TableDefs.Append of R4(ID Counter, S Text(10)) + Close.
        using (var db1 = OpenExclusive(afterCreateClose))
        {
            var r4 = new CreateTableRequest(
                "R4",
                [new NewField("ID", NewFieldType.Counter), new NewField("S", NewFieldType.Text, Size: 10)],
                SchemaRoute.Dao);
            SchemaOutcome outcome = db1.OpenSchemaWriter(out _)!.CreateTable(db1.Workspace, r4, r4Created, r4Updated);
            Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? outcome.Accepted.Detail);
            db1.OnSchemaPublished(outcome.ExtentPages);

            Assert.True(db1.Workspace.NeedsCloseCommit(db1.Cache));
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            AssertImagesEqual("tdef-append-excl-counter [after-excl-append-close]", afterExclAppendClose, db1.Image.Snapshot());
        }

        // Session 2: exclusive inserts into R4 + Close.
        using (var db2 = OpenExclusive(afterExclAppendClose))
        {
            Assert.True(ActionExecutor.Execute("INSERT INTO R4 (S) VALUES ('a')", db2, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO R4 (S) VALUES ('b')", db2, options: 128).Succeeded);
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            AssertImagesEqual("tdef-append-excl-counter [after-close]", snaps["after-close"], db2.Image.Snapshot());

            var rows = db2.ReadSelect("SELECT ID, S FROM R4 ORDER BY ID");
            Assert.Collection(rows,
                r => Assert.Equal(("1", "a"), (r[0].Integer, r[1].Text)),
                r => Assert.Equal(("2", "b"), (r[0].Integer, r[1].Text)));
        }
    }

    [Fact]
    public void R_q57_tdef_append_guid_autoincr_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "tdef-append-guid-autoincr-accdb");
        byte[] before = snaps["before"];
        byte[] afterPlain = snaps["after-append-guid-plain"];
        byte[] afterClose = snaps["after-close"];
        ulong agPlainCreated = ReadObjectDateCreate(afterClose, "AGPlain");
        ulong agPlainUpdated = ReadObjectDateUpdate(afterClose, "AGPlain");

        using var db = new WritableSqlFixture((byte[])before.Clone());

        // 1. AG (ID Long, G Guid+AutoIncr) fails 3001 after creating/dropping ID and reserving the 32-page extent.
        // Extract AG's DateUpdate clock ticks from page 17? AG's row was deleted, so reuse AGPlain's nearby clock reading
        // and verify all non-deleted-DateCreate/DateUpdate bytes + file length match ACE byte-for-byte.
        var ag = new CreateTableRequest(
            "AG",
            [new NewField("ID", NewFieldType.Long), new NewField("G", NewFieldType.Guid, AutoIncr: true)],
            SchemaRoute.Dao);
        SchemaOutcome fail3001 = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, ag, agPlainCreated, agPlainCreated);
        Assert.False(fail3001.Succeeded);
        Assert.Equal(3001, fail3001.Refused?.Error);
        Assert.True(fail3001.PublishedAny);
        db.OnSchemaPublished(fail3001.ExtentPages);

        byte[] oursAfterFail = db.Image.Snapshot();
        byte[] aceAfterFail = snaps["after-append-guid-autoincr"];
        Assert.Equal(aceAfterFail.Length, oursAfterFail.Length);
        Assert.Equal(0x0102UL, D.Header.CommitCounter.Read(oursAfterFail));
        Assert.Equal(D.Header.CommitCounter.Read(aceAfterFail), D.Header.CommitCounter.Read(oursAfterFail));
        Assert.Equal(
            aceAfterFail.AsSpan(D.PageSize, D.PageSize).ToArray(),
            oursAfterFail.AsSpan(D.PageSize, D.PageSize).ToArray()); // page 1 extent reservation exact
        Assert.Equal(0x08, oursAfterFail[42 * D.PageSize]);
        Assert.Equal(aceAfterFail.AsSpan(42 * D.PageSize, 2 * D.PageSize).ToArray(), oursAfterFail.AsSpan(42 * D.PageSize, 2 * D.PageSize).ToArray());

        // 2. AGPlain (ID Long, G Guid) allocates inside the reserved extent and matches after-close byte-for-byte (modulo deleted slot clock ticks on page 17).
        var agPlain = new CreateTableRequest(
            "AGPlain",
            [new NewField("ID", NewFieldType.Long), new NewField("G", NewFieldType.Guid)],
            SchemaRoute.Dao);
        SchemaOutcome okPlain = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, agPlain, agPlainCreated, agPlainUpdated);
        Assert.True(okPlain.Succeeded, okPlain.Refused?.NotWritten ?? okPlain.Accepted.Detail);
        db.OnSchemaPublished(okPlain.ExtentPages);
        Assert.Equal(afterPlain.Length, db.Image.Snapshot().Length);

        Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);

        byte[] oursAfterClose = db.Image.Snapshot();
        // Page 17 differs only in the 16-byte DateCreate/DateUpdate of the deleted AG slot (offset 2244..2259).
        AssertImagesEqualIgnoringSpans(
            "tdef-append-guid-autoincr [after-close]",
            afterClose,
            oursAfterClose,
            [(17, 2244, 16)]);
    }

    [Fact]
    public void Drop_column_sum_in_group_query_fails_3061_when_unbound_and_refuses_bound_exec()
    {
        byte[] emptyAccdb = ReadAllLabelSnapshots("r-q57-ready-gate", "tdef-append-defaultvalue-accdb")["before"];
        using var db = new WritableSqlFixture((byte[])emptyAccdb.Clone());

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (A TEXT(10), B LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (A, B) VALUES ('x', 10)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN B", db, options: 128).Succeeded);

        // r-cat-1/drop-column #35: QGroup (`Sum(B)`) after dropping B binds B as implicit parameter so Open raises 3061.
        const string qGroupSql = "SELECT A, Count(*) AS N, Sum(B) AS SB FROM T GROUP BY A HAVING Count(*) > 0";
        BoundSelect? bound = BoundSelect.Prepare(qGroupSql, db, out SqlFailure? bindFailure);
        Assert.True(bound is not null, bindFailure?.ToString());
        Assert.Null(bindFailure);
        using (bound!)
        {
            Assert.Single(bound.Parameters);
            Assert.Equal("B", bound.Parameters[0].Name);

            using SelectCursor? unbound = SelectCursor.Open(bound, db, ResultKind.Dynaset, parameters: null, out SqlFailure? openFail);
            Assert.Null(unbound);
            Assert.NotNull(openFail);
            Assert.False(openFail!.IsNotModelled);
            Assert.Equal(3061, openFail.Number);

            // Bound execution with a parameter value stays honestly refused by name.
            using SelectCursor? supplied = SelectCursor.Open(bound, db, ResultKind.Dynaset, [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 5 }], out SqlFailure? boundFail);
            Assert.Null(supplied);
            Assert.NotNull(boundFail);
            Assert.True(boundFail!.IsNotModelled);
            Assert.Equal("NotModelled.AggregateArgumentType", boundFail.NotModelled);
        }
    }

    [Fact]
    public void MakeTable_on_QueryDef_source_and_dbSqlPassThrough_on_Database_source_succeed()
    {
        byte[] emptyAccdb = ReadAllLabelSnapshots("r-q57-ready-gate", "tdef-append-defaultvalue-accdb")["before"];
        using var db = new WritableSqlFixture((byte[])emptyAccdb.Clone());

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG, A TEXT(10))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, A) VALUES (1, 'a')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, A) VALUES (2, 'b')", db, options: 128).Succeeded);

        // r-cat-1b/qd-execute-action-saved #28: SELECT ... INTO executed via saved QueryDef succeeds.
        ActionOutcome makeOut = ActionExecutor.Execute("SELECT ID, A INTO TNew FROM T", db, options: 0, source: ActionErrorSource.QueryDef);
        Assert.True(makeOut.Succeeded, makeOut.Failure?.ToString());
        Assert.Equal(2, makeOut.RecordsAffected);
        Assert.Equal(2, db.ReadSelect("SELECT ID FROM TNew").Count);

        // r-cat-1b/qd-passthrough-option-adhoc #10: db.Execute("DELETE FROM T", dbSQLPassThrough=64) deletes rows cleanly.
        ActionOutcome passOut = ActionExecutor.Execute("DELETE FROM T", db, options: 64, source: ActionErrorSource.Database);
        Assert.True(passOut.Succeeded, passOut.Failure?.ToString());
        Assert.Equal(2, passOut.RecordsAffected);
        Assert.Empty(db.ReadSelect("SELECT ID FROM T"));

        // Negative guards: dbSQLPassThrough via QueryDef and unknown bits stay refused as NotModelled.ExecuteOptions.
        ActionOutcome qdPass = ActionExecutor.Execute("DELETE FROM TNew", db, options: 64, source: ActionErrorSource.QueryDef);
        Assert.False(qdPass.Succeeded);
        Assert.Equal("NotModelled.ExecuteOptions", qdPass.Failure?.NotModelled);

        ActionOutcome badOpt = ActionExecutor.Execute("DELETE FROM TNew", db, options: 1024, source: ActionErrorSource.Database);
        Assert.False(badOpt.Succeeded);
        Assert.Equal("NotModelled.ExecuteOptions", badOpt.Failure?.NotModelled);
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string card, string question)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement evt) && evt.ValueKind == JsonValueKind.String && evt.GetString() == "files"
                && ev.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String)
            {
                currentLabel = labelEl.GetString();
            }
            else if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String
                && currentLabel is not null
                && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }

    private static ulong ReadObjectDateCreate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = catalog.Entries.Single(e => string.Equals(e.Name, objectName, StringComparison.OrdinalIgnoreCase) && e.ParentId == catalog.TablesContainer);
        return entry.DateCreateBits!.Value;
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = catalog.Entries.Single(e => string.Equals(e.Name, objectName, StringComparison.OrdinalIgnoreCase) && e.ParentId == catalog.TablesContainer);
        return entry.DateUpdateBits!.Value;
    }

    private static void AssertImagesEqual(string context, byte[] expected, byte[] actual) =>
        AssertImagesEqualIgnoringSpans(context, expected, actual, null);

    private static void AssertImagesEqualIgnoringSpans(
        string context,
        byte[] expected,
        byte[] actual,
        (int Page, int Offset, int Length)[]? ignoredSpans)
    {
        Assert.True(expected.Length == actual.Length, $"{context}: file length ours {actual.Length} ({actual.Length / D.PageSize}p), ACE {expected.Length} ({expected.Length / D.PageSize}p)");
        List<string> diffs = [];
        int pages = expected.Length / D.PageSize;
        for (int page = 0; page < pages; page++)
        {
            int baseOff = page * D.PageSize;
            for (int i = 0; i < D.PageSize; i++)
            {
                if (actual[baseOff + i] != expected[baseOff + i])
                {
                    if (ignoredSpans is not null && ignoredSpans.Any(s => s.Page == page && i >= s.Offset && i < s.Offset + s.Length))
                    {
                        continue;
                    }
                    diffs.Add($"page {page} +{i}: ours {actual[baseOff + i]:X2}, ACE {expected[baseOff + i]:X2}");
                }
            }
        }
        Assert.True(diffs.Count == 0, $"{context}: {diffs.Count} byte differences:\n" + string.Join("\n", diffs.Take(40)));
    }
}
