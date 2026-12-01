using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Storage;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

public sealed partial class SchemaWriterTests
{
    private static ExpressionRuleBinder MakeCalcBinder() => new(new ExpressionContext(
        7177,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.Query));

    private static byte[] ExtractPage(byte[] image, int pageNumber) =>
        image.AsSpan(pageNumber * D.PageSize, D.PageSize).ToArray();

    [Fact]
    public void R_q59_calculated_table_create_alter_drop_and_3859_rollback_match_ACE_bytes()
    {
        const string q = "calc-field-expression-accdb";
        const string card = "r-q59-ready-gate";
        byte[] pg0 = Kept.ReadHandle(q, "pg0", card);
        byte[] pg1 = Kept.ReadHandle(q, "pg1", card);
        byte[] pg3 = Kept.ReadHandle(q, "pg3", card);
        byte[] pg4 = Kept.ReadHandle(q, "pg4", card);
        byte[] pg5 = Kept.ReadHandle(q, "pg5", card);
        byte[] pg6 = Kept.ReadHandle(q, "pg6", card);

        ExpressionRuleBinder binder = MakeCalcBinder();
        (ulong cdCreate, ulong cdUpdate1) = AceDates(pg1, "CD");

        // 1. pg0 -> pg1: DAO TableDefs.Append of CD with C (Text), D (Long), E (Decimal) calculated columns.
        byte[] afterCreate;
        using (var s1 = new Session(pg0))
        {
            SchemaOutcome created = s1.Writer().CreateTable(
                s1.Workspace,
                new CreateTableRequest(
                    "CD",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("A", NewFieldType.Long),
                        new NewField("B", NewFieldType.Text, Size: 20),
                        new NewField("C", NewFieldType.Text, Size: 40, Expression: "[B] & '-' & [A]"),
                        new NewField("D", NewFieldType.Long, Expression: "[A] * 1000"),
                        new NewField("E", NewFieldType.Decimal, Expression: "[A] * 100000000000000"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                cdCreate,
                cdUpdate1);
            Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
            s1.Close();
            afterCreate = s1.File.Snapshot();
        }

        // Page 0 version bumped to 0x03; CD TDEF page 42 and LvProp page 44 match ACE pg1 byte-for-byte.
        Assert.Equal(pg1.Length, afterCreate.Length);
        Assert.Equal((byte)0x03, afterCreate[D.Header.Version.Offset]);
        Assert.Equal(ExtractPage(pg1, 42), ExtractPage(afterCreate, 42));
        Assert.Equal(ExtractPage(pg1, 44), ExtractPage(afterCreate, 44));

        // 2. pg3 -> pg4: SQL ALTER TABLE CD DROP COLUMN A updates TDEF (page 42) and LvProp (page 44) matching ACE pg4.
        (_, ulong cdUpdate4) = AceDates(pg4, "CD");
        byte[] afterDrop;
        using (var s2 = new Session(pg3))
        {
            SchemaOutcome dropped = s2.Writer().AlterDropColumn(
                s2.Workspace,
                new AlterDropColumnRequest("CD", "A", SchemaRoute.Sql),
                cdUpdate4);
            Assert.True(dropped.Succeeded, $"{dropped.Refused} {dropped.Accepted}");
            s2.Close();
            afterDrop = s2.File.Snapshot();
        }
        Assert.Equal(ExtractPage(pg4, 42), ExtractPage(afterDrop, 42));
        Assert.Equal(ExtractPage(pg4, 44), ExtractPage(afterDrop, 44));

        // Verify remaining calculated columns C, D, E compile with InvalidExpression (3883) after column A is gone.
        using (var sCheck = new Session(afterDrop))
        {
            TableDefinition cdAfter = OpenTableDef(sCheck, "CD");
            CatalogSnapshot cat = CatalogBootstrap.Open(sCheck.Cache, D, sCheck.Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => e.Name == "CD" && e.ParentId == cat.TablesContainer);
            PropertyBlob? props = PropertyBlob.Read(entry.Properties!, out _);
            TableDefinition bound = ScalarCodecs.BindCalculatedResults(cdAfter, props, D.Payload);
            using MutationSemantics sem = MutationSemantics.Compile("CD", bound, props, binder, D.IndexDescriptor);
            Assert.All(["C", "D", "E"], colName =>
            {
                ColumnSemantics cs = sem.Columns.Single(c => c.Column.Name == colName);
                Assert.Equal(CalculatedBindStatus.InvalidExpression, cs.CalculatedStatus);
            });
        }

        // 3. Same session after CD (session extent reservation 46..75 active): CDbad fails 3859 and drops page 46 matching pg6.
        using (var s3 = new Session(pg0))
        {
            SchemaOutcome cdOk = s3.Writer().CreateTable(
                s3.Workspace,
                new CreateTableRequest(
                    "CD",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("A", NewFieldType.Long),
                        new NewField("B", NewFieldType.Text, Size: 20),
                        new NewField("C", NewFieldType.Text, Size: 40, Expression: "[B] & '-' & [A]"),
                        new NewField("D", NewFieldType.Long, Expression: "[A] * 1000"),
                        new NewField("E", NewFieldType.Decimal, Expression: "[A] * 100000000000000"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                cdCreate,
                cdUpdate1);
            Assert.True(cdOk.Succeeded, $"{cdOk.Refused} {cdOk.Accepted}");
            Assert.Equal(MutationOpen.None, s3.Workspace.FlushDeferredCatalogCommit(s3.Cache).Open);
            s3.SyncExtent();

            // Insert 1 row on page 45 (so CDbad allocates pages 46 and 47, matching pg6).
            TableDefinition cdTable = ScalarCodecs.BindCalculatedResults(
                OpenTableDef(s3, "CD"),
                PropertyBlob.Read(CatalogBootstrap.Open(s3.Cache, D, s3.Pages, out _, readProperties: true)!.Entries.Single(e => e.Name == "CD").Properties!, out _),
                D.Payload);
            var insWriter = new SameWidthWriter(new TableFootprints(s3.Cache, D, cdTable, s3.Pages));
            using MutationSemantics cdSem = MutationSemantics.Compile("CD", cdTable, null, binder, D.IndexDescriptor);
            CompiledChange insRow = insWriter.CompileInsert(
                cdSem,
                [
                    new(NativeKind.Long) { Integer = 1 },
                    new(NativeKind.Long) { Integer = 5 },
                    new(NativeKind.Text) { Text = "x" },
                    new(NativeKind.Text) { Text = "x-5" },
                    new(NativeKind.Long) { Integer = 5000 },
                    NativeValue.Of(new NativeDecimal(false, 500_000_000_000_000, 0)),
                ],
                null,
                s3.Workspace.OverlayOf(s3.Cache),
                sessionReservedPages: s3.Workspace.SessionReservedPages(s3.Cache));
            Assert.NotNull(insRow.Change);
            Assert.True(s3.Workspace.Accept(new AcceptedRowChange(cdSem, RowChangeKind.Insert, null, [], [], null, insRow)).Accepted);
            s3.SyncExtent();
            s3.Now = TimeSpan.FromSeconds(2);

            SchemaOutcome refused = s3.Writer().CreateTable(
                s3.Workspace,
                new CreateTableRequest(
                    "CDbad",
                    [
                        new NewField("A", NewFieldType.Long),
                        new NewField("C", NewFieldType.Text, Size: 255, Expression: "CStr([A])"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                dateCreateBits: cdCreate,
                dateUpdateBits: cdUpdate4);
            Assert.False(refused.Succeeded);
            Assert.True(refused.Refused?.Error == 3859, $"Refused={refused.Refused} | Accepted={refused.Accepted}");
            s3.Close();
            byte[] afterRefusal = s3.File.Snapshot();
            Assert.Equal(pg6.Length, afterRefusal.Length);
            Assert.Equal(ExtractPage(pg6, 46), ExtractPage(afterRefusal, 46));
            Assert.Equal(ExtractPage(pg6, 47), ExtractPage(afterRefusal, 47));
        }
    }

    [Fact]
    public void Calculated_columns_refuse_MDB_SQL_route_and_missing_binder()
    {
        ExpressionRuleBinder binder = MakeCalcBinder();
        byte[] emptyAccdb = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        byte[] emptyMdb = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyMdb);

        using (var mdbSession = new Session(emptyMdb))
        {
            SchemaOutcome mdbRefusal = mdbSession.Writer().CreateTable(
                mdbSession.Workspace,
                new CreateTableRequest("T", [new NewField("A", NewFieldType.Long), new NewField("C", NewFieldType.Long, Expression: "[A] * 2")], SchemaRoute.Dao, RuleBinder: binder),
                1, 1);
            Assert.False(mdbRefusal.Succeeded);
            Assert.Null(mdbRefusal.Refused?.Error);
            Assert.Contains("MDB", mdbRefusal.Refused?.NotWritten);
        }

        using (var accdbSession = new Session(emptyAccdb))
        {
            SchemaOutcome sqlRefusal = accdbSession.Writer().CreateTable(
                accdbSession.Workspace,
                new CreateTableRequest("T", [new NewField("A", NewFieldType.Long), new NewField("C", NewFieldType.Long, Expression: "[A] * 2")], SchemaRoute.Sql, RuleBinder: binder),
                1, 1);
            Assert.False(sqlRefusal.Succeeded);
            Assert.Null(sqlRefusal.Refused?.Error);

            SchemaOutcome noBinder = accdbSession.Writer().CreateTable(
                accdbSession.Workspace,
                new CreateTableRequest("T", [new NewField("A", NewFieldType.Long), new NewField("C", NewFieldType.Long, Expression: "[A] * 2")], SchemaRoute.Dao),
                1, 1);
            Assert.False(noBinder.Succeeded);
            Assert.Contains("RuleBinder", noBinder.Refused?.NotWritten);
        }
    }
}
