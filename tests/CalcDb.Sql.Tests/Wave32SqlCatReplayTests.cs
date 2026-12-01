using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Byte-exact kept-page replay and composition tests for Wave 32 (<c>r-q57-ready-gate</c>):
/// 1. <c>idx-bulk-null-unique-counts-accdb</c> (<c>27f3c5d004</c>): bulk <c>CREATE INDEX</c> with Null rows sets
///    <c>UniqueEntryCount = nonNullDistinct + 1</c> across Long, DateTime, Text (ASC/DESC), and DateTime2 (ASC/DESC).
/// 2. <c>idx-disallow-null-3058-accdb</c> (<c>df99dec5f1</c>): fresh and post-activity <c>WITH DISALLOW NULL</c> returns
///    ACE 3058 with exact extent reservation / rolled-back page / <c>0xE02</c> bytes.
/// 3. <c>cat-write-pending-deferred-qd-accdb</c> (<c>e22bb8ff55</c>): eager composition/flushing of pending
///    <see cref="DeferredCatalogCommitKind.QueryDef"/> and <see cref="DeferredCatalogCommitKind.TableDefAppend"/> across
///    <c>ALTER TABLE DROP COLUMN</c>, <c>TableDefs.Append</c>, <c>CreateQueryDef</c>, <c>Properties.Append</c>,
///    <c>TableDefs.Delete</c>, <c>ALTER TABLE ALTER COLUMN</c>, and <c>Relations.Append</c>.
/// 4. <c>ddl-alter-add-dec28-sql-mdb</c> (<c>751e6d834e</c>): Jet 4 MDB <c>ALTER TABLE ADD COLUMN</c> for
///    <c>BIGINT</c>/<c>DATETIME2</c> (<c>3001</c> + page-1 rollback extent), DAO <c>DECIMAL(28,0)</c> (<c>3292</c>),
///    and ADO <c>DECIMAL(28,0)</c> (admitted).
/// </summary>
public sealed class Wave32SqlCatReplayTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void R_q57_idx_bulk_null_unique_counts_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "idx-bulk-null-unique-counts-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        (string Sql, string Label, string IxName, uint ExpectedUnique)[] steps =
        [
            ("CREATE INDEX IX_N ON M (N)", "after-ix-n", "IX_N", 4),
            ("CREATE INDEX IX_N_IGN ON M (N) WITH IGNORE NULL", "after-ix-n-ign", "IX_N_IGN", 3),
            ("CREATE INDEX IX_D ON M (D)", "after-ix-d", "IX_D", 4),
            ("CREATE INDEX IX_S_ASC ON M (S)", "after-ix-s-asc", "IX_S_ASC", 4),
            ("CREATE INDEX IX_S_DESC ON M (S DESC)", "after-ix-s-desc", "IX_S_DESC", 4),
            ("CREATE INDEX IX_DT2 ON M (DT2)", "after-ix-dt2", "IX_DT2", 4),
            ("CREATE INDEX IX_DT2_DESC ON M (DT2 DESC)", "after-ix-dt2-desc", "IX_DT2_DESC", 4),
        ];

        foreach ((string sql, string label, string ixName, uint expectedUnique) in steps)
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], "M");
            db.DateBitsProvider = () => dt;
            ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(outcome.Succeeded, $"{label} `{sql}` failed: {outcome.Failure}");
            AssertImagesEqual($"idx-bulk-null-unique-counts-accdb [{label}]", snaps[label], db.Image.Snapshot());

            TableDefinition mDef = db.Table("M")!;
            LogicalIndex li = mDef.LogicalIndexes.Single(l => l.Name == ixName);
            PhysicalIndex pi = mDef.PhysicalIndexes.Single(p => p.Number == li.PhysicalNumber);
            Assert.Equal(expectedUnique, pi.UniqueEntryCount);
        }

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("idx-bulk-null-unique-counts-accdb [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q57_idx_disallow_null_3058_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "idx-disallow-null-3058-accdb");

        // Session 1: fresh-session DISALLOW NULL -> 3058, extent reservation + 1 rolled-back page, then Close.
        using (var db1 = new WritableSqlFixture((byte[])snaps["after-setup"].Clone()))
        {
            ActionOutcome fresh = ActionExecutor.Execute("CREATE UNIQUE INDEX UxA ON Ib1 (A, B) WITH DISALLOW NULL", db1, options: 128);
            Assert.False(fresh.Succeeded);
            Assert.False(fresh.Failure?.IsNotModelled);
            Assert.Equal(3058, fresh.Failure?.Number);
            AssertImagesEqual("idx-disallow-null-3058-accdb [after-fresh-3058]", snaps["after-fresh-3058"], db1.Image.Snapshot());

            Assert.True(db1.Workspace.NeedsCloseCommit(db1.Cache));
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            AssertImagesEqual("idx-disallow-null-3058-accdb [after-fresh-close]", snaps["after-fresh-close"], db1.Image.Snapshot());
        }

        // Session 2: post-INSERT -> DISALLOW NULL (3058) -> UNIQUE dup (3022) -> DISALLOW NULL (3058) -> Close.
        using (var db2 = new WritableSqlFixture((byte[])snaps["after-fresh-close"].Clone()))
        {
            ActionOutcome ins = ActionExecutor.Execute("INSERT INTO Ib1 VALUES (9, 9)", db2, options: 128);
            Assert.True(ins.Succeeded, $"INSERT failed: {ins.Failure}");
            // Note: ACE's ~0.5s TXN-FLUSH-BEHIND buffer holds this INSERT in memory at after-post-insert (0 pages changed)
            // and flushes Ib1 TDEF/data (pages 42, 44) before/with UxB (after-post-uxb-3058: pages 0, 1, 42, 44); CalcDb
            // commits INSERT at Execute end (TXN-STMT), so both states converge byte-exact at after-post-uxb-3058.

            ActionOutcome uxb = ActionExecutor.Execute("CREATE UNIQUE INDEX UxB ON Ib2 (A, B) WITH DISALLOW NULL", db2, options: 128);
            Assert.False(uxb.Succeeded);
            Assert.Equal(3058, uxb.Failure?.Number);
            AssertImagesEqual("idx-disallow-null-3058-accdb [after-post-uxb-3058]", snaps["after-post-uxb-3058"], db2.Image.Snapshot());

            ActionOutcome uxc = ActionExecutor.Execute("CREATE UNIQUE INDEX UxC ON Ib1 (A, B)", db2, options: 128);
            Assert.False(uxc.Succeeded);
            Assert.Equal(3022, uxc.Failure?.Number);
            AssertImagesEqual("idx-disallow-null-3058-accdb [after-post-uxc-3022]", snaps["after-post-uxc-3022"], db2.Image.Snapshot());

            ActionOutcome uxd = ActionExecutor.Execute("CREATE INDEX UxD ON Ib1 (A, B) WITH DISALLOW NULL", db2, options: 128);
            Assert.False(uxd.Succeeded);
            Assert.Equal(3058, uxd.Failure?.Number);
            AssertImagesEqual("idx-disallow-null-3058-accdb [after-post-uxd-3058]", snaps["after-post-uxd-3058"], db2.Image.Snapshot());

            Assert.True(db2.Workspace.NeedsCloseCommit(db2.Cache));
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            AssertImagesEqual("idx-disallow-null-3058-accdb [after-close]", snaps["after-close"], db2.Image.Snapshot());
        }
    }

    [Fact]
    public void R_q57_cat_write_pending_deferred_qd_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "cat-write-pending-deferred-qd-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        // 1. CreateQueryDef("QDep", ...)
        (ulong q1Create, ulong q1Vac, ulong q1Live) = ExtractQueryDates(snaps["after-create-qd1"], "QDep");
        QueryDefinitionCompilation c1 = QueryDefinitionCompiler.Compile("SELECT ID, B FROM T;");
        Assert.True(c1.Succeeded);
        SchemaWriter w1 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o1 = w1.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QDep", c1.Family, c1.Rows!), q1Create, q1Live, out _, initialDateUpdateBits: q1Vac);
        Assert.True(o1.Succeeded, o1.Refused?.NotWritten ?? o1.Accepted.Detail);
        db.OnSchemaPublished(o1.ExtentPages);
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-create-qd1]", snaps["after-create-qd1"], db.Image.Snapshot());

        // 2. ALTER TABLE T DROP COLUMN C immediately flushes pending QueryDef deferred commit (+2 total on 0xE02).
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-drop-col"], "T");
        ActionOutcome dropCol = ActionExecutor.Execute("ALTER TABLE T DROP COLUMN C", db, options: 128);
        Assert.True(dropCol.Succeeded, $"ALTER DROP COLUMN failed: {dropCol.Failure}");
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-drop-col]", snaps["after-drop-col"], db.Image.Snapshot());

        // 3. CreateQueryDef("QNew", ...)
        (ulong q2Create, ulong q2Vac, ulong q2Live) = ExtractQueryDates(snaps["after-create-qd2"], "QNew");
        QueryDefinitionCompilation c2 = QueryDefinitionCompiler.Compile("SELECT ID FROM T;");
        Assert.True(c2.Succeeded);
        SchemaWriter w2 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o2 = w2.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QNew", c2.Family, c2.Rows!), q2Create, q2Live, out _, initialDateUpdateBits: q2Vac);
        Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);
        db.OnSchemaPublished(o2.ExtentPages);
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-create-qd2]", snaps["after-create-qd2"], db.Image.Snapshot());

        // 4. DAO TableDefs.Append(TDNew) absorbs pending QueryDef deferred commit and defers TableDefAppend.
        ulong tdCreate = ReadObjectDateCreate(snaps["after-tdef-append"], "TDNew");
        ulong tdUpdate = ReadObjectDateUpdate(snaps["after-tdef-append"], "TDNew");
        SchemaWriter w3 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o3 = w3.CreateTable(db.Workspace, new CreateTableRequest("TDNew", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Dao), tdCreate, tdUpdate);
        Assert.True(o3.Succeeded, o3.Refused?.NotWritten ?? o3.Accepted.Detail);
        db.OnSchemaPublished(o3.ExtentPages);
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-tdef-append]", snaps["after-tdef-append"], db.Image.Snapshot());

        // 5. CreateQueryDef("QProp", ...) absorbs pending TableDefAppend commit in Commit 1 (+4 total on 0xE02).
        (ulong q3Create, ulong q3Vac, ulong q3Live) = ExtractQueryDates(snaps["after-create-qd3"], "QProp");
        QueryDefinitionCompilation c3 = QueryDefinitionCompiler.Compile("SELECT ID FROM TDNew;");
        Assert.True(c3.Succeeded);
        SchemaWriter w4 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o4 = w4.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QProp", c3.Family, c3.Rows!), q3Create, q3Live, out _, initialDateUpdateBits: q3Vac);
        Assert.True(o4.Succeeded, o4.Refused?.NotWritten ?? o4.Accepted.Detail);
        db.OnSchemaPublished(o4.ExtentPages);
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-create-qd3]", snaps["after-create-qd3"], db.Image.Snapshot());

        // 6. Database.Properties.Append("PAfterQD", dbLong, 77) absorbs pending QueryDef deferred commit (+1 total on 0xE02).
        CatalogEntry msysDb = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _)!.Entries.Single(e => e.Name == "MSysDb");
        byte[] val77 = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(val77, 77);
        var prop = new StoredProperty("PAfterQD", 0, NativeTypes.Long, val77);
        SchemaWriter w5 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o5 = w5.MutateUserProperty(db.Workspace, msysDb.Root, "Database (MSysDb)", PropertySectionKind.ObjectValues, "", "PAfterQD", prop, isAppend: true);
        Assert.True(o5.Succeeded, o5.Refused?.NotWritten ?? o5.Accepted.Detail);
        db.OnSchemaPublished(o5.ExtentPages);
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-prop-append]", snaps["after-prop-append"], db.Image.Snapshot());

        // 7. TableDefs.Delete("TDNew") and Close.
        SchemaWriter w6 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o6 = w6.DropTable(db.Workspace, new DropTableRequest("TDNew", SchemaRoute.Dao));
        Assert.True(o6.Succeeded, o6.Refused?.NotWritten ?? o6.Accepted.Detail);
        db.OnSchemaPublished(o6.ExtentPages);
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-tdef-delete]", snaps["after-tdef-delete"], db.Image.Snapshot());

        Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("cat-write-pending-deferred-qd-accdb [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void CreateQueryDef_pending_flushes_cleanly_before_AlterModifyColumn_and_AddForeignKey()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "cat-write-pending-deferred-qd-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        QueryDefinitionCompilation q = QueryDefinitionCompiler.Compile("SELECT ID, B FROM T;");
        Assert.True(q.Succeeded);
        SchemaWriter w1 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o1 = w1.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QType", q.Family, q.Rows!), 0, 0, out _);
        Assert.True(o1.Succeeded, o1.Refused?.NotWritten ?? o1.Accepted.Detail);
        db.OnSchemaPublished(o1.ExtentPages);
        Assert.True(db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _));

        // Generalized from r-q57-ready-gate/cat-write-pending-deferred-qd-accdb (e22bb8ff55, ALTER DROP COLUMN) for
        // r-cat-1/column-type-change: ALTER TABLE T ALTER COLUMN B TEXT(10) after CreateQueryDef flushes QueryDef.
        ActionOutcome alt = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B TEXT(10)", db, options: 128);
        Assert.True(alt.Succeeded, $"ALTER COLUMN failed: {alt.Failure}");
        Assert.False(db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _));

        // Generalized from e22bb8ff55 for r-dao-1-err-1/coll-mutation-refresh: DAO Relations.Append flushes QueryDef.
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (CID LONG, V LONG)", db, options: 128).Succeeded);
        SchemaWriter w2 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome q2 = w2.CreateQueryDef(db.Workspace, new CreateQueryDefRequest("QNew", q.Family, q.Rows!), 0, 0, out _);
        Assert.True(q2.Succeeded);
        db.OnSchemaPublished(q2.ExtentPages);
        Assert.True(db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _));

        SchemaWriter w3 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome rel = w3.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest("C", new NewForeignKey("RelTC", ["CID"], "T", ["ID"]), SchemaRoute.Dao),
            0,
            0);
        Assert.True(rel.Succeeded, rel.Refused?.NotWritten ?? rel.Accepted.Detail);
        Assert.False(db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _));
    }

    [Fact]
    public void R_q57_ddl_alter_add_dec28_sql_mdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q57-ready-gate", "ddl-alter-add-dec28-sql-mdb");

        // Session 1 (DAO): BIGINT (3001) -> DATETIME2 (3001) -> DECIMAL(28,0) (3292) -> Close.
        using (var daoDb = new WritableSqlFixture((byte[])snaps["after-setup"].Clone()))
        {
            ActionOutcome daoBig = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN V BIGINT", daoDb, options: 128);
            Assert.False(daoBig.Succeeded);
            Assert.False(daoBig.Failure?.IsNotModelled);
            Assert.Equal(3001, daoBig.Failure?.Number);
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-dao-bigint]", snaps["after-dao-bigint"], daoDb.Image.Snapshot());

            ActionOutcome daoDt2 = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN V DATETIME2", daoDb, options: 128);
            Assert.False(daoDt2.Succeeded);
            Assert.Equal(3001, daoDt2.Failure?.Number);
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-dao-dt2]", snaps["after-dao-dt2"], daoDb.Image.Snapshot());

            ActionOutcome daoDec = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN V DECIMAL(28,0)", daoDb, options: 128);
            Assert.False(daoDec.Succeeded);
            Assert.Equal(3292, daoDec.Failure?.Number);
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-dao-dec28]", snaps["after-dao-dec28"], daoDb.Image.Snapshot());

            Assert.True(daoDb.Workspace.NeedsCloseCommit(daoDb.Cache));
            Assert.Equal(MutationOpen.None, daoDb.Workspace.PublishCloseCommit(daoDb.Cache).Open);
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-dao-close]", snaps["after-dao-close"], daoDb.Image.Snapshot());
        }

        // Session 2 (ADO): BIGINT (3001) -> DATETIME2 (3001) -> DECIMAL(28,0) (succeeds) -> Close.
        using (var adoDb = new WritableSqlFixture((byte[])snaps["after-dao-close"].Clone()))
        {
            ActionOutcome adoBig = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN V BIGINT", adoDb, source: ActionErrorSource.Ado);
            Assert.False(adoBig.Succeeded);
            Assert.False(adoBig.Failure?.IsNotModelled);
            Assert.Equal(3001, adoBig.Failure?.Number);
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-ado-bigint]", snaps["after-ado-bigint"], adoDb.Image.Snapshot());

            ActionOutcome adoDt2 = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN V DATETIME2", adoDb, source: ActionErrorSource.Ado);
            Assert.False(adoDt2.Succeeded);
            Assert.Equal(3001, adoDt2.Failure?.Number);
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-ado-dt2]", snaps["after-ado-dt2"], adoDb.Image.Snapshot());

            adoDb.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-ado-dec28"], "T");
            ActionOutcome adoDec = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN Fm DECIMAL(28,0)", adoDb, source: ActionErrorSource.Ado);
            Assert.True(adoDec.Succeeded, $"ADO ADD COLUMN DECIMAL(28,0) failed: {adoDec.Failure}");
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-ado-dec28]", snaps["after-ado-dec28"], adoDb.Image.Snapshot());

            Assert.True(adoDb.Workspace.NeedsCloseCommit(adoDb.Cache));
            Assert.Equal(MutationOpen.None, adoDb.Workspace.PublishCloseCommit(adoDb.Cache).Open);
            AssertImagesEqual("ddl-alter-add-dec28-sql-mdb [after-close]", snaps["after-close"], adoDb.Image.Snapshot());
        }
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).Last();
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

    private static (ulong Created, ulong VacatedUpdated, ulong LiveUpdated) ExtractQueryDates(byte[] aceImage, string name)
    {
        using var file = new MemoryDatabaseFile(aceImage, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = catalog.Entries.Single(e => e.Name == name && e.ParentId == catalog.TablesContainer);
        ulong created = entry.DateCreateBits!.Value;
        ulong liveUpdated = entry.DateUpdateBits!.Value;

        using PagePin pin = cache.Pin(entry.Root.Page).Pin!;
        SlotView slot = DataPages.CheckedSlot(pin.Bytes, entry.Root.Row, D, out _)!.Value;
        int dateUpdateOffset = D.Row.FixedBase + catalog.ObjectTable.Columns.Single(c => c.Name == "DateUpdate").FixedOffset;
        int vacStart = slot.Start - 56;
        ulong vacUpdated = vacStart >= 0 && vacStart + dateUpdateOffset + 8 <= pin.Bytes.Length
            ? BitConverter.ToUInt64(pin.Bytes.Slice(vacStart + dateUpdateOffset, 8))
            : liveUpdated;
        return (created, vacUpdated, liveUpdated);
    }

    private static void AssertImagesEqual(string context, byte[] expected, byte[] actual)
    {
        Assert.True(expected.Length == actual.Length, $"{context}: file length ours {actual.Length} ({actual.Length / D.PageSize}p), ACE {expected.Length} ({expected.Length / D.PageSize}p)");
        List<string> diffs = [];
        int pages = expected.Length / D.PageSize;
        for (long page = 0; page < pages; page++)
        {
            int baseOff = (int)(page * D.PageSize);
            for (int i = 0; i < D.PageSize; i++)
            {
                if (actual[baseOff + i] != expected[baseOff + i])
                {
                    diffs.Add($"page {page} +{i}: ours {actual[baseOff + i]:X2}, ACE {expected[baseOff + i]:X2}");
                }
            }
        }
        Assert.True(diffs.Count == 0, $"{context}: {diffs.Count} byte differences:\n" + string.Join("\n", diffs.Take(40)));
    }
}
