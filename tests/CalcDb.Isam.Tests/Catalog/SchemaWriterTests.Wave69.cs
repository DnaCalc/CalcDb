using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

public sealed partial class SchemaWriterTests
{
    [Fact]
    public void AlterColumn_refuses_compressed_text_via_ExtendedFlags_and_keeps_uncompressed_ExtendedFlags_zero()
    {
        // BUG-CRB-134 #1: AlterColumn must inspect (col.ExtendedFlags & 0x01) rather than (col.Flags & 0x10),
        // and keep ExtendedFlags == 0x00 on altered Long/Double/Text ColumnSpecs.
        byte[] empty = Fixture();
        using var session = new Session(empty);
        session.Create(
            new CreateTableRequest(
                "T",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("CompS", NewFieldType.Text, 20, UnicodeCompression: true),
                    new NewField("PlainS", NewFieldType.Text, 20, UnicodeCompression: false),
                ],
                SchemaRoute.Ado),
            1,
            1);

        // Compressed Text column (ExtendedFlags = 0x01) must be refused cleanly by AlterModifyColumn.
        SchemaOutcome compRefusal = session.Writer().AlterModifyColumn(
            session.Workspace,
            new AlterModifyColumnRequest("T", "CompS", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Text, 40),
            2);
        Assert.False(compRefusal.Succeeded);
        Assert.Contains("compressed Text", compRefusal.Refused?.NotWritten);

        SchemaOutcome compToLong = session.Writer().AlterModifyColumn(
            session.Workspace,
            new AlterModifyColumnRequest("T", "CompS", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Long),
            2);
        Assert.False(compToLong.Succeeded);
        Assert.Contains("compressed Text", compToLong.Refused?.NotWritten);

        // Uncompressed Text -> Text widen and Text -> Long keep ExtendedFlags == 0x00.
        SchemaOutcome plainWiden = session.Writer().AlterModifyColumn(
            session.Workspace,
            new AlterModifyColumnRequest("T", "PlainS", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Text, 40),
            2);
        Assert.True(plainWiden.Succeeded, $"{plainWiden.Refused} {plainWiden.Accepted}");
        session.SyncExtent();

        CatalogSnapshot cat1 = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _)!;
        CatalogEntry entry1 = cat1.Entries.Single(e => e.Name == "T");
        TableDefinition t1 = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry1.Id, p => session.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)entry1.Id,
            D,
            out _)!;
        ColumnDescriptor plainAfterWiden = t1.Columns.Single(c => c.Name == "PlainS");
        Assert.Equal(0x00, plainAfterWiden.ExtendedFlags);
        Assert.Equal(80, plainAfterWiden.Length);

        SchemaOutcome plainToLong = session.Writer().AlterModifyColumn(
            session.Workspace,
            new AlterModifyColumnRequest("T", "PlainS", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Long),
            3);
        Assert.True(plainToLong.Succeeded, $"{plainToLong.Refused} {plainToLong.Accepted}");
        session.SyncExtent();

        CatalogSnapshot cat2 = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _)!;
        CatalogEntry entry2 = cat2.Entries.Single(e => e.Name == "T");
        TableDefinition t2 = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry2.Id, p => session.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)entry2.Id,
            D,
            out _)!;
        ColumnDescriptor plainAfterLong = t2.Columns.Single(c => c.Name == "PlainS");
        Assert.Equal(NativeTypes.Long, plainAfterLong.TypeCode);
        Assert.Equal(0x00, plainAfterLong.ExtendedFlags);
    }

    [Fact]
    public void DropTable_refuses_when_MSysObjects_has_Type9_check_row_even_without_ObjectValues_LvProp()
    {
        // BUG-CRB-134 #3: DropTable must check CheckConstraintCatalog.Read and refuse if an MSysObjects Type = 9 row targets the table.
        Kept kept = Kept.Of("alt-check-empty-accdb-ado", "r-q34-ddl-sweep", requireReads: false);
        byte[] startImage = Kept.AfterSetupImage("alt-check-empty-accdb-ado", "r-q34-ddl-sweep");
        byte[] ace = kept.AceImage(startImage);

        using var session = new Session(ace);
        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _)!;
        IReadOnlyList<CheckConstraintCatalogEntry>? checks = CheckConstraintCatalog.Read(session.Cache, D, cat, session.Pages, out _);
        Assert.NotNull(checks);
        Assert.NotEmpty(checks!);
        string targetTable = checks![0].TableName;

        SchemaOutcome dropOutcome = session.Writer().DropTable(session.Workspace, new DropTableRequest(targetTable, SchemaRoute.Sql));
        Assert.False(dropOutcome.Succeeded);
        Assert.NotNull(dropOutcome.Refused?.NotWritten);
    }

    [Fact]
    public unsafe void Calculated_memo_runtime_error_refuses_by_name_and_chained_lval_delete_frees_cleanly()
    {
        // BUG-CRB-135 #2 & Gate 4 RowWriter.CompileDelete:
        // Calculated Memo must not emit inline CalculatedError on runtime errors (100 / [D]),
        // and deleting a non-emptying LVAL Calculated Memo row must free its LVAL slot for both
        // SchemaWriter-created (TypeCode == 12) and ACE-authored (TypeCode == 10, CalculatedResultType == 12;
        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb 60435d744e.a1) Calculated Memo columns.
        byte[] empty = Fixture();
        using var session = new Session(empty);
        var binder = new ExpressionRuleBinder(new ExpressionContext(
            7177,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
            ExpressionUse.Query));

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "TCM",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("D", NewFieldType.Long),
                    new NewField("CM", NewFieldType.Memo, Expression: "String(400, 'm') & (100 / [D])"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();
        session.SyncExtent();

        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == "TCM");
        TableDefinition raw = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => session.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        PropertyBlob props = PropertyBlob.Read(entry.Properties!, out _)!;
        TableDefinition table = ScalarCodecs.BindCalculatedResults(raw, props, D.Payload);

        using MutationSemantics sem = MutationSemantics.Compile("TCM", table, props, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(session.Cache, D, table, session.Pages),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(session.Cache, D, table, session.Pages));
        using var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
        var frame = new EditFrame(ctx, cursor, session.Workspace);

        // Insert two rows with single-row LVAL Calculated Memo payloads sharing one LVAL page.
        foreach (int id in new[] { 1, 2 })
        {
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)id }).Succeeded);
            Assert.True(frame.Assign(table.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }).Succeeded);
            UpdateOutcome ok = frame.Update();
            Assert.True(ok.Succeeded, $"{ok.Error} {ok.Open} {ok.Detail}");
        }
        session.Close();
        session.SyncExtent();

        RowLocator cmMap = table.LongValueMaps.Single(m => m.PhysicalNumber == table.Columns[2].PhysicalNumber).OwnedMap;
        IReadOnlyList<uint>? ownedTcm;
        using (PagePin lvMapBefore = session.Cache.Pin(cmMap.Page).Pin!)
        {
            ownedTcm = MapPages.InlinePages(lvMapBefore.Bytes, cmMap.Row, D, out _);
        }
        Assert.NotNull(ownedTcm);
        Assert.NotEmpty(ownedTcm!);

        // Division by zero on Calculated Memo must refuse with MutationOpen.ColumnType (not CalculatedError).
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 }).Succeeded);
        Assert.True(frame.Assign(table.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 }).Succeeded);
        UpdateOutcome divZero = frame.Update();
        Assert.False(divZero.Succeeded);
        Assert.Equal(MutationOpen.ColumnType, divZero.Open);
        Assert.Contains("CalculatedEvaluationError", divZero.Detail);

        // Deleting row 1 frees LVAL slot 0 while keeping LVAL slot 1 live on the page.
        using (var delCursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!)
        {
            var delFrame = new EditFrame(ctx, delCursor, session.Workspace);
            Assert.Equal(MoveOutcome.Moved, delCursor.MoveFirst());
            UpdateOutcome del = delFrame.Delete();
            Assert.True(del.Succeeded, $"{del.Error} {del.Open} {del.Detail}");
            session.Close();
            session.SyncExtent();
        }
        using (PagePin lvAfter = session.Cache.Pin(ownedTcm![0]).Pin!)
        {
            Assert.True(DataPages.CheckedSlot(lvAfter.Bytes, 0, D, out _)!.Value.Deleted);
            Assert.False(DataPages.CheckedSlot(lvAfter.Bytes, 1, D, out _)!.Value.Deleted);
        }

        // Also test ACE-authored Calculated Memo (TypeCode == 10 Text, CalculatedResultType == 12 Memo)
        // from evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1 pc1):
        // CompileDelete must reclaim its LVAL slot via UsesLongValueStorage.
        string recPath = Directory.GetFiles(
            Path.Combine(ReplayFixture.Root(), "evidence", "r-q74-lab-ready-gate", "calc-memo-decimal-empty-accdb"),
            "*.a1.json").Single();
        byte[] aceDdl = null!;
        using (System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(recPath)))
        {
            foreach (System.Text.Json.JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
            {
                if (ev.TryGetProperty("op", out var op) && op.ValueKind == System.Text.Json.JsonValueKind.String && op.GetString() == "read"
                    && ev.TryGetProperty("handle", out var h) && h.ValueKind == System.Text.Json.JsonValueKind.String && h.GetString() == "pc1"
                    && ev.TryGetProperty("bytes", out var bytes))
                {
                    aceDdl = Convert.FromHexString(bytes.GetString()!);
                    break;
                }
            }
        }
        Assert.NotNull(aceDdl);
        using var aceSession = new Session(aceDdl);
        CatalogSnapshot aceCat = CatalogBootstrap.Open(aceSession.Cache, D, aceSession.Pages, out _, readProperties: true)!;
        CatalogEntry tcEntry = aceCat.Entries.Single(e => e.Name == "TC");
        TableDefinition tcRaw = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)tcEntry.Id, p => aceSession.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out _)!,
            (uint)tcEntry.Id,
            D,
            out _)!;
        PropertyBlob tcProps = PropertyBlob.Read(tcEntry.Properties!, out _)!;
        TableDefinition tcTable = ScalarCodecs.BindCalculatedResults(tcRaw, tcProps, D.Payload);
        ColumnDescriptor cmDirect = tcTable.Columns.Single(c => c.Name == "CMDirect");
        Assert.Equal(NativeTypes.Text, cmDirect.TypeCode);
        Assert.Equal(NativeTypes.Memo, cmDirect.CalculatedResultType);

        using MutationSemantics tcSem = MutationSemantics.Compile("TC", tcTable, tcProps, binder, D.IndexDescriptor);
        var tcCtx = new TableEditContext(
            tcSem,
            new StoredUniqueProbe(aceSession.Cache, D, tcTable, aceSession.Pages),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(aceSession.Cache, D, tcTable, aceSession.Pages));
        using var tcCursor = TableCursor.Open(aceSession.Cache, D, tcTable, aceSession.Pages, 1, out _)!;
        var tcFrame = new EditFrame(tcCtx, tcCursor, aceSession.Workspace);
        using OwnedVariant sVal = OwnedVariant.FromText("s");
        using OwnedVariant mVal = OwnedVariant.FromText(new string('q', 400));
        foreach (int id in new[] { 1, 2 })
        {
            Assert.True(tcFrame.AddNew().Succeeded);
            Assert.True(tcFrame.Assign(tcTable.Columns.Single(c => c.Name == "ID"), new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)id }).Succeeded);
            Assert.True(tcFrame.Assign(tcTable.Columns.Single(c => c.Name == "A"), new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }).Succeeded);
            Assert.True(tcFrame.Assign(tcTable.Columns.Single(c => c.Name == "S"), *sVal.Pointer).Succeeded);
            Assert.True(tcFrame.Assign(tcTable.Columns.Single(c => c.Name == "M"), *mVal.Pointer).Succeeded);
            UpdateOutcome tcIns = tcFrame.Update();
            Assert.True(tcIns.Succeeded, $"{tcIns.Error} {tcIns.Open} {tcIns.Detail}");
        }
        aceSession.Close();
        aceSession.SyncExtent();

        RowLocator aceCmMap = tcTable.LongValueMaps.Single(m => m.PhysicalNumber == cmDirect.PhysicalNumber).OwnedMap;
        IReadOnlyList<uint>? aceOwnedBefore;
        using (PagePin lvBefore = aceSession.Cache.Pin(aceCmMap.Page).Pin!)
        {
            aceOwnedBefore = MapPages.InlinePages(lvBefore.Bytes, aceCmMap.Row, D, out _);
        }
        Assert.NotNull(aceOwnedBefore);
        Assert.NotEmpty(aceOwnedBefore!);
        using (PagePin lvPageBefore = aceSession.Cache.Pin(aceOwnedBefore![0]).Pin!)
        {
            Assert.NotNull(DataPages.CheckedSlot(lvPageBefore.Bytes, 0, D, out _));
            Assert.NotNull(DataPages.CheckedSlot(lvPageBefore.Bytes, 1, D, out _));
        }

        using (var aceDelCursor = TableCursor.Open(aceSession.Cache, D, tcTable, aceSession.Pages, 1, out _)!)
        {
            var aceDelFrame = new EditFrame(tcCtx, aceDelCursor, aceSession.Workspace);
            Assert.Equal(MoveOutcome.Moved, aceDelCursor.MoveFirst());
            UpdateOutcome tcDel = aceDelFrame.Delete();
            Assert.True(tcDel.Succeeded, $"{tcDel.Error} {tcDel.Open} {tcDel.Detail}");
            aceSession.Close();
            aceSession.SyncExtent();
        }

        using (PagePin lvPageAfter = aceSession.Cache.Pin(aceOwnedBefore[0]).Pin!)
        {
            Assert.True(DataPages.CheckedSlot(lvPageAfter.Bytes, 0, D, out _)!.Value.Deleted);
            Assert.False(DataPages.CheckedSlot(lvPageAfter.Bytes, 1, D, out _)!.Value.Deleted);
        }
    }

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }
}
