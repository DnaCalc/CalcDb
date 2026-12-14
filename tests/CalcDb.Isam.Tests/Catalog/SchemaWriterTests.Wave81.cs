using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Wave 81 ACE 16 parity regression tests for <see cref="SchemaWriter"/> (<c>W-07</c>, <c>R-DDL-1</c>):
/// <list type="bullet">
///   <item>Child-side <c>DROP TABLE</c> removes <c>MSysRelationships</c>/<c>MSysObjects</c> Type 8/<c>MSysACEs</c>
///     and the parent's hidden <c>.r*</c> logical index cleanly across close/reopen while parent-side stays 3281
///     (<c>r-def-cat-txn/cat-drop-table-in-relation</c>, <c>r-fix-cat-txn/cat-drop-table-in-relation</c>).</item>
///   <item><c>Field.AllowZeroLength = False</c> on a populated table with non-empty values succeeds and persists,
///     while an existing empty string row stays refused by name (<c>r-err-1b/create-accdb-base</c> call 34).</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    private const string DefCatTxnRelAccdbSha = "35a5476c66ac933457a4d71bb52c15e87206924a81929dca575fc1b7bc7784d3";

    [Fact]
    public void DropTable_child_in_relation_removes_relation_and_parent_hidden_index_and_survives_reopen()
    {
        // evidence/r-def-cat-txn/cat-drop-table-in-relation (53e902b4c1.a1 calls 13, 26, 39),
        // evidence/r-fix-cat-txn/cat-drop-table-in-relation (a4ef5f985a.a1 calls 20, 40, 44-51, 60, 82-93).
        byte[] start = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(DefCatTxnRelAccdbSha);
        using var session = new Session(start);

        Assert.True(session.Writer().IsTablePrimaryInRelationship("Parent"));
        Assert.False(session.Writer().IsTablePrimaryInRelationship("Child"));

        // Primary side fails 3281 with 0 bytes written.
        byte[] beforeParent = session.File.Snapshot();
        SchemaOutcome parentDrop = session.Writer().DropTable(session.Workspace, new DropTableRequest("Parent", SchemaRoute.Sql));
        Assert.False(parentDrop.Succeeded);
        Assert.Equal(3281, parentDrop.Refused?.Error);
        Assert.Equal(beforeParent, session.File.Snapshot());

        // Child side on DAO route keeps 3281 with 0 bytes written.
        SchemaOutcome childDao = session.Writer().DropTable(session.Workspace, new DropTableRequest("Child", SchemaRoute.Dao));
        Assert.False(childDao.Succeeded);
        Assert.Equal(3281, childDao.Refused?.Error);
        Assert.Equal(beforeParent, session.File.Snapshot());

        // Child side on SQL route succeeds and removes R_Child while preserving R_CD and R_CU.
        SchemaOutcome childSql = session.Writer().DropTable(session.Workspace, new DropTableRequest("Child", SchemaRoute.Sql));
        Assert.True(childSql.Succeeded, $"{childSql.Refused} {childSql.Accepted}");
        session.Close();

        // Reopen closed image and verify catalog, MSysRelationships, and Parent's TableDef.
        byte[] reopenedImage = session.File.Snapshot();
        using var reopen = new Session(reopenedImage);
        CatalogSnapshot cat = CatalogBootstrap.Open(reopen.Cache, D, reopen.Pages, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        Assert.DoesNotContain(cat.Entries, e => e.Name.Equals("Child", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(cat.Entries, e => e.Type == 8 && e.Name.Equals("R_Child", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(cat.Entries, e => e.Name.Equals("Parent", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<Relationship>? rels = RelationshipCatalog.Read(reopen.Cache, D, cat, reopen.Pages, out string? relFail);
        Assert.Null(relFail);
        Assert.Equal(["R_CD", "R_CU"], rels!.Select(r => r.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());

        CatalogEntry parentEntry = cat.Entries.Single(e => e.Name == "Parent");
        TableDefinition parentDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)parentEntry.Id, p => reopen.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)parentEntry.Id,
            D,
            out _)!;
        // Parent originally had 3 hidden .r* relationship indexes; after dropping Child, only 2 remain.
        Assert.Equal(2, parentDef.LogicalIndexes.Count(li => li.IndexType == D.IndexDescriptor.ForeignKeyType));
    }

    [Fact]
    public unsafe void AllowZeroLength_false_on_populated_table_admits_non_empty_rows_and_refuses_empty_string_rows()
    {
        // evidence/r-err-1b/create-accdb-base (f5515d5482.a1 calls 34-36):
        // preq.AllowZeroLength(VT_BOOL 0) on populated table P with non-empty values ('r1', 'r2', 'r3') succeeds.
        byte[] empty = Fixture();
        using var session = new Session(empty);
        session.Create(
            new CreateTableRequest(
                "P",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("Req", NewFieldType.Text, 10, Required: true),
                ],
                SchemaRoute.Sql),
            1,
            1);

        // Insert 3 non-empty rows ('r1', 'r2', 'r3'), matching r-err-1b/create-accdb-base calls 6-8.
        InsertTextRow(session, "P", 1, "r1");
        InsertTextRow(session, "P", 2, "r2");
        InsertTextRow(session, "P", 3, "r3");

        SchemaOutcome setFalseOk = session.Writer().SetFieldAllowZeroLength(session.Workspace, "P", "Req", false, dateUpdateBits: 2);
        Assert.True(setFalseOk.Succeeded, $"{setFalseOk.Refused} {setFalseOk.Accepted}");

        // Verify persisted AllowZeroLength = False in P's MSysObjects.LvProp blob.
        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == "P");
        Assert.NotNull(entry.Properties);
        PropertyBlob blob = PropertyBlob.Read(entry.Properties!, out string? blobFail)!;
        Assert.Null(blobFail);
        PropertyMap reqMap = blob.Maps.Single(m => m.Kind == PropertySectionKind.ColumnValues && m.MapName == "Req");
        StoredProperty azl = reqMap.Properties.Single(p => p.Name == "AllowZeroLength");
        Assert.Equal(new byte[] { 0x00 }, azl.Payload);

        // Unrecorded neighbor: populated table with an existing empty string "" in a column stays refused by name.
        session.Create(
            new CreateTableRequest(
                "PEmpty",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("S", NewFieldType.Text, 10),
                ],
                SchemaRoute.Sql),
            3,
            3);
        InsertTextRow(session, "PEmpty", 1, "");

        byte[] beforeRefusal = session.File.Snapshot();
        SchemaOutcome setFalseEmptyRow = session.Writer().SetFieldAllowZeroLength(session.Workspace, "PEmpty", "S", false, dateUpdateBits: 4);
        Assert.False(setFalseEmptyRow.Succeeded);
        Assert.Null(setFalseEmptyRow.Refused?.Error);
        Assert.Contains("empty string", setFalseEmptyRow.Refused?.NotWritten);
        Assert.Equal(beforeRefusal, session.File.Snapshot());
    }

    private static unsafe void InsertTextRow(Session session, string tableName, int id, string text)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == tableName);
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => session.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        PropertyBlob? props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
        var binder = new ExpressionRuleBinder(new ExpressionContext(
            7177,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
            ExpressionUse.Query));
        using MutationSemantics sem = MutationSemantics.Compile(tableName, table, props, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(session.Cache, D, table, session.Pages),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(session.Cache, D, table, session.Pages));
        using var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
        var frame = new EditFrame(ctx, cursor, session.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)id }).Succeeded);
        nint bstr = Bstrs.FromUnits(text.Length, text, static (dst, src) => src.AsSpan().CopyTo(dst));
        try
        {
            Assert.True(frame.Assign(table.Columns[1], new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr }).Succeeded);
            UpdateOutcome ok = frame.Update();
            Assert.True(ok.Succeeded, $"{ok.Error} {ok.Open} {ok.Detail}");
        }
        finally
        {
            Bstrs.Free(bstr);
        }
        session.SyncExtent();
    }
}
