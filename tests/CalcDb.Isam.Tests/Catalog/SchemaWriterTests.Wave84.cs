using CalcDb.Catalog;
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
/// Wave 84 ACE 16 catalog &amp; <see cref="SchemaWriter"/> parity tests (<c>W-05/W-07/R-DDL-1/R-CAT-1</c>):
/// <list type="bullet">
///   <item><c>evidence/r-def-cat-txn/cat-rel-type-pairs</c> (<c>faee8cb732.a1</c> #4..#161):
///     single-column SQL <c>SMALLINT PRIMARY KEY</c> (<c>P_Int</c>) and type-pair DAO Relation admission / 3368 refusals.</item>
///   <item><c>evidence/r-def-cat-txn/cat-rel-self-reference-plain</c> (<c>306145f8bc.a1</c> #4..#15) &amp;
///     <c>cat-rel-self-reference-cascade</c> (<c>304e55f8dd.a1</c> #4..#15):
///     populated 1-column Long self-referencing DAO Relation with NULL root FK passes verification and produces valid page layout.</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    [Fact]
    public void Rel_type_pairs_smallint_pk_and_3368_mismatch_sequence()
    {
        // Replay evidence/r-def-cat-txn/cat-rel-type-pairs (faee8cb732.a1 #4..#161).
        ulong createdBits = SchemaWriter.DateBits(new DateTime(2026, 12, 15, 10, 0, 0));
        byte[] initial = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, createdBits), D);

        byte[] closedImage;
        using (var s = new Session(initial))
        {
            ulong t0 = SchemaWriter.DateBits(new DateTime(2026, 12, 15, 10, 0, 1));

            s.Create(new CreateTableRequest("P_Long", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_PL", ["ID"], PrimaryKey: true)]), t0, t0);
            s.Create(new CreateTableRequest("P_Text", [new NewField("ID", NewFieldType.Text, Size: 10)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_PT", ["ID"], PrimaryKey: true)]), t0, t0);
            s.Create(new CreateTableRequest("P_Counter", [new NewField("ID", NewFieldType.Counter)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_PC2", ["ID"], PrimaryKey: true)]), t0, t0);
            // #7: CREATE TABLE P_Int (ID SMALLINT CONSTRAINT PK_PI PRIMARY KEY)
            s.Create(new CreateTableRequest("P_Int", [new NewField("ID", NewFieldType.Short)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_PI", ["ID"], PrimaryKey: true)]), t0, t0);
            s.Create(
                new CreateTableRequest(
                    "F",
                    [
                        new NewField("L", NewFieldType.Long),
                        new NewField("I", NewFieldType.Short),
                        new NewField("D", NewFieldType.Double),
                        new NewField("T10", NewFieldType.Text, Size: 10),
                        new NewField("T20", NewFieldType.Text, Size: 20),
                        new NewField("B", NewFieldType.Byte),
                    ],
                    SchemaRoute.Sql),
                t0,
                t0);

            Assert.True(s.AddForeignKey(new AddForeignKeyRequest("F", new NewForeignKey("R_1", ["L"], "P_Long", ["ID"]), SchemaRoute.Dao), t0, t0).Succeeded);
            Assert.Equal(3368, TryAddForeignKey(s, new AddForeignKeyRequest("F", new NewForeignKey("R_2", ["I"], "P_Long", ["ID"]), SchemaRoute.Dao), t0, t0).Refused?.Error);
            Assert.Equal(3368, TryAddForeignKey(s, new AddForeignKeyRequest("F", new NewForeignKey("R_3", ["D"], "P_Long", ["ID"]), SchemaRoute.Dao), t0, t0).Refused?.Error);
            Assert.Equal(3368, TryAddForeignKey(s, new AddForeignKeyRequest("F", new NewForeignKey("R_4", ["T10"], "P_Long", ["ID"]), SchemaRoute.Dao), t0, t0).Refused?.Error);
            Assert.Equal(3368, TryAddForeignKey(s, new AddForeignKeyRequest("F", new NewForeignKey("R_5", ["B"], "P_Long", ["ID"]), SchemaRoute.Dao), t0, t0).Refused?.Error);
            Assert.True(s.AddForeignKey(new AddForeignKeyRequest("F", new NewForeignKey("R_6", ["T10"], "P_Text", ["ID"]), SchemaRoute.Dao), t0, t0).Succeeded);
            Assert.True(s.AddForeignKey(new AddForeignKeyRequest("F", new NewForeignKey("R_7", ["T20"], "P_Text", ["ID"]), SchemaRoute.Dao), t0, t0).Succeeded);
            Assert.True(s.AddForeignKey(new AddForeignKeyRequest("F", new NewForeignKey("R_8", ["L"], "P_Counter", ["ID"]), SchemaRoute.Dao), t0, t0).Succeeded);
            Assert.Equal(3368, TryAddForeignKey(s, new AddForeignKeyRequest("F", new NewForeignKey("R_9", ["I"], "P_Counter", ["ID"]), SchemaRoute.Dao), t0, t0).Refused?.Error);
            Assert.Equal(3368, TryAddForeignKey(s, new AddForeignKeyRequest("F", new NewForeignKey("R_10", ["L"], "P_Int", ["ID"]), SchemaRoute.Dao), t0, t0).Refused?.Error);
            Assert.Equal(3368, TryAddForeignKey(s, new AddForeignKeyRequest("F", new NewForeignKey("R_11", ["B"], "P_Int", ["ID"]), SchemaRoute.Dao), t0, t0).Refused?.Error);

            s.Close();
            closedImage = s.File.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(closedImage, D).Problems);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Populated_self_referencing_dao_relation_with_null_root_fk_passes_inspector(bool onDeleteCascade)
    {
        // Replay evidence/r-def-cat-txn/cat-rel-self-reference-plain (306145f8bc.a1 #4..#15) &
        // evidence/r-def-cat-txn/cat-rel-self-reference-cascade (304e55f8dd.a1 #4..#15).
        ulong createdBits = SchemaWriter.DateBits(new DateTime(2026, 12, 15, 10, 0, 0));
        byte[] initial = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, createdBits), D);

        byte[] closedImage;
        using (var s = new Session(initial))
        {
            ulong t0 = SchemaWriter.DateBits(new DateTime(2026, 12, 15, 10, 0, 1));
            s.Create(
                new CreateTableRequest(
                    "S",
                    [new NewField("ID", NewFieldType.Long), new NewField("Up", NewFieldType.Long)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_S", ["ID"], PrimaryKey: true)]),
                t0,
                t0);

            InsertLongNullablePair(s, "S", 1, null);
            InsertLongNullablePair(s, "S", 2, 1);
            InsertLongNullablePair(s, "S", 3, 2);
            InsertLongNullablePair(s, "S", 4, 1);

            SchemaOutcome relOut = s.AddForeignKey(
                new AddForeignKeyRequest("S", new NewForeignKey("R_Self", ["Up"], "S", ["ID"], OnDeleteCascade: onDeleteCascade), SchemaRoute.Dao),
                t0,
                t0);
            Assert.True(relOut.Succeeded, $"{relOut.Refused} {relOut.Accepted}");

            s.Close();
            closedImage = s.File.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(closedImage, D).Problems);
    }

    private static SchemaOutcome TryAddForeignKey(Session session, AddForeignKeyRequest request, ulong created, ulong updated)
    {
        SchemaOutcome outcome = session.Writer().AddForeignKey(session.Workspace, request, created, updated);
        session.SyncExtent();
        return outcome;
    }

    private static void InsertLongNullablePair(Session session, string tableName, int id, int? up)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == tableName);
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => session.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        var binder = new ExpressionRuleBinder(new ExpressionContext(
            7177,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
            ExpressionUse.Query));
        using MutationSemantics sem = MutationSemantics.Compile(tableName, table, null, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(session.Cache, D, table, session.Pages),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(session.Cache, D, table, session.Pages));
        using TableCursor cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
        var frame = new EditFrame(ctx, cursor, session.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)id }).Succeeded);
        NativeVariant upVal = up.HasValue
            ? new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)up.Value }
            : new NativeVariant { Vt = (ushort)VarType.Null };
        Assert.True(frame.Assign(table.Columns[1], upVal).Succeeded);
        UpdateOutcome ok = frame.Update();
        Assert.True(ok.Succeeded, $"{ok.Error} {ok.Open} {ok.Detail}");
        session.SyncExtent();
    }
}
