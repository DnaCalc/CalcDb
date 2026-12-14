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
/// Wave 82 ACE 16 parity regression tests for <see cref="SchemaWriter"/> and <see cref="DatabaseCompactor"/>
/// (<c>W-07</c>, <c>R-DDL-1</c>, <c>R-CAT-1</c>):
/// <list type="bullet">
///   <item>Exclusive ACCDB <c>TableDef.Attributes = 1</c> (<c>dbHiddenObject</c>), followed by
///     <c>TableDef.Name = "T2x"</c>, <c>QueryDef.Name = "Q1x"</c>, close, and <c>CompactDatabase</c>
///     preserving <c>MSysObjects.Flags = 1</c>, renamed table/query names, and row data
///     (<c>evidence/r-def-cat-txn/rb-compact-hidden-attributes</c> <c>2b2fad159c.a1</c> calls 3..59).</item>
///   <item>Exclusive ACCDB <c>SetTableAttributes</c> with unrecorded <c>dbSystemObject (0x80000000)</c> stays
///     refused, and standalone exclusive <c>SetTableAttributes(1)</c> flushes on close.</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    [Fact]
    public void Exclusive_hidden_attributes_table_and_query_renames_survive_close_and_compact()
    {
        // Replay evidence/r-def-cat-txn/rb-compact-hidden-attributes (2b2fad159c.a1 calls 3..59).
        ulong createdBits = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 0));
        var createReq = new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, createdBits);
        byte[] initial = NewDatabaseSynthesizer.SynthesizeImage(createReq, D);

        byte[] closedImage;
        using (var s = new Session(initial, exclusive: true))
        {
            ulong t0 = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 1));
            s.Create(
                new CreateTableRequest(
                    "T1",
                    [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_T1", ["ID"], PrimaryKey: true)]),
                t0,
                t0);

            s.Create(
                new CreateTableRequest(
                    "T2",
                    [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_T2", ["ID"], PrimaryKey: true)]),
                t0,
                t0);

            InsertLongPair(s, "T1", 1, 10);
            InsertLongPair(s, "T2", 1, 20);

            // Call 8: db.CreateQueryDef("Q1", "SELECT * FROM T1;")
            QueryRow[] q1Rows =
            [
                new(default, 0, 0x00, null, null, null, null, null, null),
                new(default, 0, 0xFF, null, null, null, null, null, null),
                new(default, 0, 0x01, null, 0, null, null, null, null),
                new(default, 0, 0x05, null, 0, null, "T1", null, null),
                new(default, 0, 0x06, "T1.*", 0, null, null, null, null),
            ];
            var q1Req = new CreateQueryDefRequest("Q1", QueryFamily.Select, q1Rows);
            SchemaOutcome q1Out = s.Writer().CreateQueryDef(s.Workspace, q1Req, t0, t0, out _);
            Assert.True(q1Out.Succeeded, $"{q1Out.Refused} {q1Out.Accepted}");
            s.SyncExtent();

            // Call 11: h1.Attributes = 1 (dbHiddenObject) right after CreateQueryDef("Q1") while its deferred
            // MSysQueries catalog commit is still pending (exact call 8 -> call 11 sequence of rb-compact-hidden-attributes).
            Assert.True(s.Workspace.TryPeekDeferredCatalogCommit(s.Cache, out _));
            ulong t1 = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 2));
            SchemaOutcome attrOut = s.Writer().SetTableAttributes(s.Workspace, new SetTableAttributesRequest("T1", 1, SchemaRoute.Dao), t1);
            Assert.True(attrOut.Succeeded, $"{attrOut.Refused} {attrOut.Accepted}");

            // Unrecorded dbSystemObject (0x80000000) in exclusive session stays refused cleanly.
            SchemaOutcome sysOut = s.Writer().SetTableAttributes(s.Workspace, new SetTableAttributesRequest("T2", unchecked((int)0x80000000), SchemaRoute.Dao), t1);
            Assert.False(sysOut.Succeeded);

            // Call 17: h2.Name = "T2x" (Database.RenameTable flushes pending deferred QueryDef commit first,
            // then SchemaWriter.RenameTable absorbs the pending MSysObjects Flags=1 close edit cleanly).
            (MutationOpen flushOpen, string? flushDetail) = s.Workspace.FlushDeferredCatalogCommit(s.Cache);
            Assert.Equal(MutationOpen.None, flushOpen);
            Assert.Null(flushDetail);
            ulong t2 = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 3));
            SchemaOutcome rtOut = s.Writer().RenameTable(s.Workspace, new RenameTableRequest("T2", "T2x", SchemaRoute.Dao), t2);
            Assert.True(rtOut.Succeeded, $"{rtOut.Refused} {rtOut.Accepted}");
            Assert.True(rtOut.PublishedAny);

            // Call 21: q1.Name = "Q1x" succeeds in exclusive ACCDB session.
            ulong t3 = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 4));
            SchemaOutcome rqOut = s.Writer().RenameQueryDef(s.Workspace, new RenameQueryDefRequest("Q1", "Q1x", SchemaRoute.Dao), t3);
            Assert.True(rqOut.Succeeded, $"{rqOut.Refused} {rqOut.Accepted}");
            Assert.True(rqOut.PublishedAny);

            // Call 34: db.Close()
            s.Close();
            closedImage = s.File.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(closedImage, D).Problems);

        // Verify pre-compact catalog state (calls 25..33).
        VerifyCatalogAndRows(closedImage);

        // Call 37: eng.CompactDatabase(..., ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)
        CompactResult compacted = DatabaseCompactor.Compact(
            closedImage,
            new CompactRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, CreationDateBits: createdBits),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind}: {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

        // Calls 41..59: reopen compacted database and verify T1 Flags=1, T2x Flags=0, Q1x, and row payloads.
        VerifyCatalogAndRows(compacted.Image!);
    }

    [Fact]
    public void Exclusive_SetTableAttributes_flushes_on_close_without_intervening_rename()
    {
        ulong createdBits = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 0));
        var createReq = new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, createdBits);
        byte[] initial = NewDatabaseSynthesizer.SynthesizeImage(createReq, D);

        byte[] closedImage;
        using (var s = new Session(initial, exclusive: true))
        {
            ulong t0 = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 1));
            s.Create(
                new CreateTableRequest(
                    "T1",
                    [new NewField("ID", NewFieldType.Long)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_T1", ["ID"], PrimaryKey: true)]),
                t0,
                t0);

            ulong t1 = SchemaWriter.DateBits(new DateTime(2026, 12, 14, 12, 0, 2));
            SchemaOutcome attrOut = s.Writer().SetTableAttributes(s.Workspace, new SetTableAttributesRequest("T1", 1, SchemaRoute.Dao), t1);
            Assert.True(attrOut.Succeeded, $"{attrOut.Refused} {attrOut.Accepted}");
            Assert.False(attrOut.PublishedAny);

            s.Close();
            closedImage = s.File.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(closedImage, D).Problems);
        using var reopen = new Session(closedImage);
        CatalogSnapshot cat = CatalogBootstrap.Open(reopen.Cache, D, reopen.Pages, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        CatalogEntry t1Entry = cat.Entries.Single(e => e.Name == "T1");
        Assert.Equal(1, t1Entry.Flags);
    }

    private static unsafe void InsertLongPair(Session session, string tableName, int id, int val)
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
        Assert.True(frame.Assign(table.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)val }).Succeeded);
        UpdateOutcome ok = frame.Update();
        Assert.True(ok.Succeeded, $"{ok.Error} {ok.Open} {ok.Detail}");
        session.SyncExtent();
    }

    private static void VerifyCatalogAndRows(byte[] image)
    {
        using var s = new Session(image);
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out CatalogFailure? cf)!;
        Assert.Null(cf);

        CatalogEntry t1 = cat.Entries.Single(e => e.Name == "T1");
        Assert.Equal(1, t1.Flags);

        CatalogEntry t2x = cat.Entries.Single(e => e.Name == "T2x");
        Assert.Equal(0, t2x.Flags);
        Assert.DoesNotContain(cat.Entries, e => e.Name == "T2");

        Assert.Contains(cat.Entries, e => e.Type == 5 && e.Name == "Q1x");
        Assert.DoesNotContain(cat.Entries, e => e.Type == 5 && e.Name == "Q1");

        AssertSingleLongPairRow(s, t1, 1, 10);
        AssertSingleLongPairRow(s, t2x, 1, 20);
    }

    private static void AssertSingleLongPairRow(Session s, CatalogEntry entry, int expectedId, int expectedV)
    {
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => s.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        using TableCursor cursor = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out TraversalFailure? openFail)!;
        Assert.Null(openFail);
        Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
        Assert.False(cursor.Eof);
        NativeValue idVal = cursor.Read("ID").Value;
        NativeValue vVal = cursor.Read("V").Value;
        Assert.Equal(expectedId, (int)idVal.Integer);
        Assert.Equal(expectedV, (int)vVal.Integer);
        Assert.Equal(MoveOutcome.ReachedBoundary, cursor.MoveNext());
        Assert.True(cursor.Eof);
    }
}
