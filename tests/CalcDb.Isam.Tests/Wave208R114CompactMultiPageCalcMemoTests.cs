using System.Runtime.InteropServices;
using System.Text;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 208 Track 2 ISAM/Catalog tests covering <c>evidence/r-q114-engine-edges/compact-multipage-tdef-and-calcmemo-accdb</c>
/// (<c>3786ef449a.a1</c>):
/// <list type="bullet">
/// <item>2-page ACCDB ordinary TableDef with dropped columns (<c>WideT</c>: 170 columns created, <c>C002</c> and <c>C085</c> dropped -> 168 live columns, 6,051 bytes = 2 pages) compacts cleanly with 0 inspector findings.</item>
/// <item>Calculated Memo (<c>ResultType = 12</c>) table (<c>CalcMemoT</c>, including both inline and &gt;64B external LVAL values) on plaintext <c>Ace2010</c> (<c>03 00</c>) compacts cleanly via same-format <c>Ace2010</c> preserving header <c>03 00</c>, <c>TypeInfo = 0</c>, LVAL maps, and calculated values.</item>
/// <item>Dropped columns combined with FK relationship + column-level MR2 <c>LvProp</c> (<c>Description</c>) (<c>DropPropT</c>) compact cleanly, renumbering <c>PhysicalNumber</c>, preserving source <c>ColumnId</c> (<c>ca6689ca40.a1</c>), and remapping FKs.</item>
/// <item>Unrecorded neighbors (encrypting plaintext <c>Ace2010</c> Calculated Memo via <c>TargetPassword</c>, <c>Ace2010</c> with Calculated Memo -&gt; <c>Ace2007</c>, cross-format 2-page to Jet 4 MDB) stay refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave208R114CompactMultiPageCalcMemoTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void CompactDatabase_handles_2page_dropped_tabledef_calcmemo_and_fk_column_lvprop_with_zero_findings()
    {
        byte[] baseImg = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);

        byte[] sourceImage = BuildR114CombinedSourceImage(baseImg);
        Assert.Equal(0x03, sourceImage[D.Header.Version.Offset]);
        Assert.Equal(0x00, sourceImage[D.Header.Version.Offset + 1]);
        Assert.Empty(Inspector.Inspect(sourceImage, D).Problems);

        // Same-format compact (Options=0 -> FileFormat.Ace2010 plaintext 03 00), matching 3786ef449a.a1 call 50.
        CompactResult compacted = DatabaseCompactor.Compact(
            sourceImage,
            new CompactRequest(FileFormat.Ace2010, CreationDateBits: FixedDateBits),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");
        Assert.NotNull(compacted.Image);
        Assert.Equal(0x03, compacted.Image![D.Header.Version.Offset]);
        Assert.Equal(0x00, compacted.Image![D.Header.Version.Offset + 1]);

        InspectionReport inspect = Inspector.Inspect(compacted.Image!, D);
        Assert.Equal(ProfileRefusal.None, inspect.Refusal);
        Assert.Empty(inspect.Problems);

        // Reopen and verify all 4 tables: WideT (2-page with 2 dropped cols -> 168 live cols), CalcMemoT, ParentT, DropPropT.
        using var file = new MemoryDatabaseFile(compacted.Image!, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;

        // 1. WideT: 170 columns with C002 & C085 dropped -> compacted to 168 live columns, MaxColumns=168, 2-page TableDef, rows intact.
        TableDefinition wideDef = OpenTable(cache, cat, "WideT", out _);
        Assert.Equal(2, wideDef.Segments.Count);
        Assert.Equal(168, wideDef.Columns.Count);
        Assert.Equal(168, wideDef.MaxColumns);
        Assert.Equal(2u, wideDef.RowCount);
        Assert.DoesNotContain(wideDef.Columns, c => c.Name is "C002" or "C085");
        for (int i = 0; i < wideDef.Columns.Count; i++)
        {
            Assert.Equal(i, wideDef.Columns[i].PhysicalNumber);
            // ACE preserves source ColumnId across CompactDatabase (ca6689ca40.a1 Wide250: 0..49, 51..149, 151..249).
            int expectedColId = i < 2 ? i : (i < 84 ? i + 1 : i + 2);
            Assert.Equal(expectedColId, wideDef.Columns[i].ColumnId);
        }
        using (TableCursor wCur = TableCursor.Open(cache, D, wideDef, file.PageCount, 1, out _)!)
        {
            Assert.Equal(MoveOutcome.Moved, wCur.MoveFirst());
            Assert.Equal(1, (int)wCur.Read(wideDef.Columns[0]).Value.Integer);
            Assert.Equal("first", wCur.Read(wideDef.Columns[1]).Value.Text);
            Assert.Equal("last", wCur.Read(wideDef.Columns[^1]).Value.Text);
            Assert.Equal(MoveOutcome.Moved, wCur.MoveNext());
            Assert.Equal(2, (int)wCur.Read(wideDef.Columns[0]).Value.Integer);
            Assert.Equal("two", wCur.Read(wideDef.Columns[1]).Value.Text);
            Assert.Equal("end2", wCur.Read(wideDef.Columns[^1]).Value.Text);
        }

        // 2. CalcMemoT: Calculated Memo column preserves TypeInfo=0, LVAL map (including external >64B LVAL), and values.
        TableDefinition calcDef = OpenTable(cache, cat, "CalcMemoT", out PropertyBlob? calcProps);
        Assert.NotNull(calcProps);
        calcDef = ScalarCodecs.BindCalculatedResults(calcDef, calcProps!, D.Payload);
        ColumnDescriptor cmCol = calcDef.Columns.Single(c => c.Name == "CM");
        Assert.Equal(NativeTypes.Memo, cmCol.CalculatedResultType);
        Assert.Equal(0u, cmCol.TypeInfo);
        LvalColumnMapSpec cmMap = calcDef.LongValueMaps.Single(m => m.PhysicalNumber == cmCol.PhysicalNumber);
        IReadOnlyList<uint> cmOwned = UsageMaps.Pages(new PageSource(cache), D, cmMap.OwnedMap, file.PageCount, out _)!;
        Assert.NotEmpty(cmOwned);
        string longA = new('x', 45); // [A] & "-" & [A] => 91 chars (> 64B -> external single-row LVAL!)
        using (TableCursor cCur = TableCursor.Open(cache, D, calcDef, file.PageCount, 1, out _)!)
        {
            var calcRows = new List<(int Id, string A, string Cm)>();
            if (cCur.MoveFirst() == MoveOutcome.Moved)
            {
                while (!cCur.Eof)
                {
                    calcRows.Add((
                        (int)cCur.Read(calcDef.Columns[0]).Value.Integer,
                        cCur.Read(calcDef.Columns[1]).Value.Text!,
                        cCur.Read(cmCol).Value.Text!));
                    if (cCur.MoveNext() != MoveOutcome.Moved)
                    {
                        break;
                    }
                }
            }
            calcRows.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            Assert.Equal([(1, "hello", "hello-hello"), (2, "world", "world-world"), (3, longA, $"{longA}-{longA}")], calcRows);
        }

        // 3. DropPropT: DropMe removed, PhysicalNumber contiguous 0..2, source ColumnId [0,1,3] preserved (ca6689ca40.a1), FK remapped to ParentT, Description LvProp preserved.
        TableDefinition parentDef = OpenTable(cache, cat, "ParentT", out _);
        TableDefinition dropDef = OpenTable(cache, cat, "DropPropT", out PropertyBlob? dropProps);
        Assert.Equal(["ID", "KeepCol", "FkRef"], dropDef.Columns.Select(c => c.Name).ToArray());
        Assert.Equal(3, dropDef.MaxColumns);
        int[] expectedDropColIds = [0, 1, 3];
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(i, dropDef.Columns[i].PhysicalNumber);
            Assert.Equal(expectedDropColIds[i], dropDef.Columns[i].ColumnId);
        }
        LogicalIndex fkIdx = dropDef.LogicalIndexes.Single(l => l.RelatedTable != 0);
        Assert.Equal(parentDef.FirstPage, fkIdx.RelatedTable);
        Assert.Equal([2], dropDef.PhysicalOf(fkIdx)!.Columns.Select(c => c.PhysicalNumber).ToArray());
        Assert.NotNull(dropProps);
        PropertyMap keepMap = dropProps!.Maps.Single(m => m.Kind == PropertySectionKind.ColumnValues && m.MapName == "KeepCol");
        StoredProperty descProp = keepMap.Properties.Single(p => p.Name == "Description");
        Assert.Equal("kept column note", Encoding.Unicode.GetString(descProp.Payload));
        using (TableCursor dCur = TableCursor.Open(cache, D, dropDef, file.PageCount, 1, out _)!)
        {
            Assert.Equal(MoveOutcome.Moved, dCur.MoveFirst());
            Assert.Equal(1, (int)dCur.Read(dropDef.Columns[0]).Value.Integer);
            Assert.Equal("kept", dCur.Read(dropDef.Columns[1]).Value.Text);
            Assert.Equal(10, (int)dCur.Read(dropDef.Columns[2]).Value.Integer);
        }

        // Negative boundaries on the same combined source image:
        // - ACCDB -> Jet 4 MDB refuses NotModelled.CompactMultiPageTableDef on WideT (before ComplexToJet4 check).
        CompactResult toJet4 = DatabaseCompactor.Compact(sourceImage, new CompactRequest(FileFormat.Jet4, CreationDateBits: FixedDateBits), D);
        Assert.False(toJet4.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, toJet4.FailureKind);
        Assert.Equal("NotModelled.CompactMultiPageTableDef", toJet4.NotModelledTag);

        // - Plaintext Ace2010 with Calculated Memo -> Ace2007 (Options=128) stays refused as NotModelled.CompactSourceFormat.
        CompactResult toAce2007 = DatabaseCompactor.Compact(sourceImage, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.False(toAce2007.Succeeded);
        Assert.Equal("NotModelled.CompactSourceFormat", toAce2007.NotModelledTag);

        // - Plaintext Ace2010 with Calculated Memo + TargetPassword (encrypt on compact) stays refused as NotModelled.CompactSourceFormat.
        CompactResult toEncrypted = DatabaseCompactor.Compact(
            sourceImage,
            new CompactRequest(FileFormat.Ace2010, CreationDateBits: FixedDateBits, TargetPassword: "secret"),
            D);
        Assert.False(toEncrypted.Succeeded);
        Assert.Equal("NotModelled.CompactSourceFormat", toEncrypted.NotModelledTag);
    }

    private static byte[] BuildR114CombinedSourceImage(byte[] baseImg)
    {
        using var file = new MemoryDatabaseFile(baseImg, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        DatabaseHeader header = DatabaseHeader.Decode(baseImg.AsSpan(0, D.PageSize), D);
        var exprCtx = new ExpressionContext(1033, TextCompareMode.Database, DatabaseCollation.For(header.SortOrder), ExpressionUse.Query);
        var binder = new ExpressionRuleBinder(exprCtx);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new TestPublicationTarget(file) };

        ulong Pages() => Math.Max(file.PageCount, cache.KnownExtentPages);

        void RunSchema(Func<SchemaWriter, TransactionCoordinator, SchemaOutcome> action)
        {
            ulong pg = Pages();
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pg, out _, readProperties: true)!;
            var writer = new SchemaWriter(cache, D, cat, pg, header.SortOrder);
            SchemaOutcome outcome = action(writer, ws);
            Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? outcome.Refused?.Message ?? outcome.Accepted.Detail);
        }

        // 1. WideT matching 3786ef449a.a1: 170 columns (ID LONG PK, odd TEXT(20), even LONG, C169 TEXT(20)) -> 2-page TableDef.
        var wideFields = new List<NewField>(170) { new("ID", NewFieldType.Long) };
        for (int i = 1; i < 170; i++)
        {
            wideFields.Add((i & 1) == 1 ? new($"C{i:D3}", NewFieldType.Text, 20) : new($"C{i:D3}", NewFieldType.Long));
        }
        RunSchema((w, t) => w.CreateTable(
            t,
            new CreateTableRequest("WideT", wideFields, SchemaRoute.Sql, Indexes: [new NewIndex("PK_WideT", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits));
        InsertWideRows(cache, ws, Pages(), binder, "WideT");

        // Re-encode WideT's 2-page TableDef omitting C002 & C085 (keeping MaxColumns=170, VariableColumns=85, matching
        // ACE's ALTER TABLE WideT DROP COLUMN C002 / C085 in 3786ef449a.a1 calls 7-8).
        SimulateDropTwoColumnsOnTwoPageTableDef(file, cache, Pages(), "WideT", ["C002", "C085"]);

        // 2. CalcMemoT: ID LONG, A TEXT(50), CM Memo calculated "[A] & \"-\" & [A]".
        RunSchema((w, t) => w.CreateTable(
            t,
            new CreateTableRequest(
                "CalcMemoT",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("A", NewFieldType.Text, 50),
                    new NewField("CM", NewFieldType.Memo, Expression: "[A] & \"-\" & [A]"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            FixedDateBits,
            FixedDateBits));
        InsertCalcMemoRows(cache, ws, Pages(), binder);

        // 3. ParentT + DropPropT (with FK + KeepCol Description LvProp + DROP COLUMN DropMe).
        RunSchema((w, t) => w.CreateTable(
            t,
            new CreateTableRequest("ParentT", [new NewField("PID", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_ParentT", ["PID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits));
        InsertSingleLongRow(cache, ws, Pages(), binder, "ParentT", 10);

        RunSchema((w, t) => w.CreateTable(
            t,
            new CreateTableRequest(
                "DropPropT",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("KeepCol", NewFieldType.Text, 30),
                    new NewField("DropMe", NewFieldType.Long),
                    new NewField("FkRef", NewFieldType.Long),
                ],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_DropPropT", ["ID"], PrimaryKey: true)],
                ForeignKey: new NewForeignKey("FK_DropProp", ["FkRef"], "ParentT", ["PID"])),
            FixedDateBits,
            FixedDateBits));

        CatalogSnapshot catBeforeProp = CatalogBootstrap.Open(cache, D, Pages(), out _, readProperties: true)!;
        CatalogEntry dropEntry = catBeforeProp.Entries.Single(e => e.Name == "DropPropT" && e.ParentId == catBeforeProp.TablesContainer);
        RunSchema((w, t) => w.MutateUserProperty(
            t,
            dropEntry.Root,
            "DropPropT",
            PropertySectionKind.ColumnValues,
            "KeepCol",
            "Description",
            new StoredProperty("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("kept column note")),
            isAppend: true));

        InsertDropPropRow(cache, ws, Pages(), binder);
        RunSchema((w, t) => w.AlterDropColumn(t, new AlterDropColumnRequest("DropPropT", "DropMe", SchemaRoute.Sql), FixedDateBits));

        Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        return file.Snapshot();
    }

    private static void SimulateDropTwoColumnsOnTwoPageTableDef(
        MemoryDatabaseFile file,
        PageCache cache,
        ulong pages,
        string tableName,
        HashSet<string> dropNames)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
        TableDefinition def = OpenTable(cache, cat, tableName, out _);
        Assert.Equal(2, def.Segments.Count);
        List<ColumnSpec> kept =
        [
            .. def.Columns
                .Where(c => !dropNames.Contains(c.Name))
                .Select(c => new ColumnSpec(c.Name, c.TypeCode, (ushort)c.PhysicalNumber, (ushort)c.VariableIndex, (ushort)c.ColumnId, c.TypeInfo, c.Flags, c.ExtendedFlags, (ushort)c.FixedOffset, (ushort)c.Length))
        ];
        Assert.Equal(168, kept.Count);
        var droppedSpec = new TableDefSpec(
            TableType: def.TableType,
            RowCount: def.RowCount,
            AutoNumber: def.AutoNumber,
            MaxColumns: (ushort)def.MaxColumns,
            VariableColumns: (ushort)def.VariableColumns,
            OwnedMap: def.OwnedMap,
            FreeMap: def.FreeMap,
            Columns: kept,
            PhysicalIndexes: [.. def.PhysicalIndexes.Select(p => new PhysicalIndexSpec(p.Columns, p.OwnedMap, p.RootPage, p.Flags, p.EntryCount, p.UniqueEntryCount, p.ExtendedFlags))],
            LogicalIndexes: [.. def.LogicalIndexes.Select(l => new LogicalIndexSpec(l.Name, (uint)l.Number, (uint)l.PhysicalNumber, l.IndexType, l.RelatedTableType, l.RelatedIndex, l.RelatedTable, l.UpdateAction, l.DeleteAction))],
            LvalColumnMaps: [.. def.LongValueMaps],
            AutoNumberIncrement: def.AutoNumberIncrement,
            ComplexAutoNumber: def.ComplexAutoNumber);
        uint[] segPages = [.. def.Segments.Select(s => s.Page)];
        byte[][] bufs = [new byte[D.PageSize], new byte[D.PageSize]];
        TableDefEncoder.EncodePages(bufs, segPages, droppedSpec, D);
        for (int i = 0; i < segPages.Length; i++)
        {
            file.WriteAt(segPages[i] * (ulong)D.PageSize, bufs[i]);
            cache.PublishReuse(segPages[i]);
        }
    }

    private static void InsertWideRows(PageCache cache, TransactionCoordinator ws, ulong pages, ExpressionRuleBinder binder, string tableName)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
        TableDefinition def = OpenTable(cache, cat, tableName, out PropertyBlob? props);
        using MutationSemantics sem = MutationSemantics.Compile(tableName, def, props, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, def, pages), 1033, hasRelationships: false, footprints: new TableFootprints(cache, D, def, pages));
        using TableCursor cur = TableCursor.Open(cache, D, def, pages, 1, out _)!;
        using var frame = new EditFrame(ctx, cur, ws);

        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(def.Columns[0], I4(1)).Succeeded);
        Assert.True(frame.Assign(def.Columns[1], Bstr("first", out nint b1)).Succeeded);
        Assert.True(frame.Assign(def.Columns[2], I4(42)).Succeeded);
        Assert.True(frame.Assign(def.Columns[85], Bstr("mid", out nint bMid1)).Succeeded);
        Assert.True(frame.Assign(def.Columns[169], Bstr("last", out nint b2)).Succeeded);
        Assert.True(frame.Update().Succeeded);
        Marshal.FreeBSTR(b1);
        Marshal.FreeBSTR(bMid1);
        Marshal.FreeBSTR(b2);

        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(def.Columns[0], I4(2)).Succeeded);
        Assert.True(frame.Assign(def.Columns[1], Bstr("two", out nint b3)).Succeeded);
        Assert.True(frame.Assign(def.Columns[2], I4(84)).Succeeded);
        Assert.True(frame.Assign(def.Columns[85], Bstr("mid2", out nint bMid2)).Succeeded);
        Assert.True(frame.Assign(def.Columns[169], Bstr("end2", out nint b4)).Succeeded);
        Assert.True(frame.Update().Succeeded);
        Marshal.FreeBSTR(b3);
        Marshal.FreeBSTR(bMid2);
        Marshal.FreeBSTR(b4);
    }

    private static void InsertCalcMemoRows(PageCache cache, TransactionCoordinator ws, ulong pages, ExpressionRuleBinder binder)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
        TableDefinition def = OpenTable(cache, cat, "CalcMemoT", out PropertyBlob? props);
        def = ScalarCodecs.BindCalculatedResults(def, props!, D.Payload);
        using MutationSemantics sem = MutationSemantics.Compile("CalcMemoT", def, props, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, def, pages), 1033, hasRelationships: false, footprints: new TableFootprints(cache, D, def, pages));
        using TableCursor cur = TableCursor.Open(cache, D, def, pages, 1, out _)!;
        using var frame = new EditFrame(ctx, cur, ws);

        string longA = new('x', 45);
        foreach ((int id, string a) in new[] { (1, "hello"), (2, "world"), (3, longA) })
        {
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(def.Columns[0], I4(id)).Succeeded);
            Assert.True(frame.Assign(def.Columns[1], Bstr(a, out nint b)).Succeeded);
            UpdateOutcome u = frame.Update();
            Marshal.FreeBSTR(b);
            Assert.True(u.Succeeded, $"{u.Error} {u.Detail}");
        }
    }

    private static void InsertSingleLongRow(PageCache cache, TransactionCoordinator ws, ulong pages, ExpressionRuleBinder binder, string tableName, int val)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
        TableDefinition def = OpenTable(cache, cat, tableName, out PropertyBlob? props);
        using MutationSemantics sem = MutationSemantics.Compile(tableName, def, props, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, def, pages), 1033, hasRelationships: false, footprints: new TableFootprints(cache, D, def, pages));
        using TableCursor cur = TableCursor.Open(cache, D, def, pages, 1, out _)!;
        using var frame = new EditFrame(ctx, cur, ws);
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(def.Columns[0], I4(val)).Succeeded);
        Assert.True(frame.Update().Succeeded);
    }

    private static void InsertDropPropRow(PageCache cache, TransactionCoordinator ws, ulong pages, ExpressionRuleBinder binder)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
        TableDefinition def = OpenTable(cache, cat, "DropPropT", out PropertyBlob? props);
        using MutationSemantics sem = MutationSemantics.Compile("DropPropT", def, props, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, def, pages), 1033, hasRelationships: false, footprints: new TableFootprints(cache, D, def, pages));
        using TableCursor cur = TableCursor.Open(cache, D, def, pages, 1, out _)!;
        using var frame = new EditFrame(ctx, cur, ws);
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(def.Columns[0], I4(1)).Succeeded);
        Assert.True(frame.Assign(def.Columns[1], Bstr("kept", out nint b)).Succeeded);
        Assert.True(frame.Assign(def.Columns[2], I4(777)).Succeeded);
        Assert.True(frame.Assign(def.Columns[3], I4(10)).Succeeded);
        UpdateOutcome u = frame.Update();
        Marshal.FreeBSTR(b);
        Assert.True(u.Succeeded, $"{u.Error} {u.Detail}");
    }

    private static TableDefinition OpenTable(PageCache cache, CatalogSnapshot cat, string name, out PropertyBlob? props)
    {
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
        props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin!.Bytes.ToArray(), D, 16, out _)!;
        return TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static NativeVariant Bstr(string text, out nint ptr)
    {
        ptr = Marshal.StringToBSTR(text);
        return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
    }

    private sealed class TestPublicationTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }
}
