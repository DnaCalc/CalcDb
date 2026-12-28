using System.Buffers.Binary;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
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
/// Wave 141 Track 1 (<c>R-REBUILD-1</c>, <c>R-CAT-1</c>, <c>II-04</c>, <c>II-06</c>, <c>BUG-HRV-144</c>, <c>BUG-HRV-147</c>):
/// replays every snapshot and mutation of
/// <c>evidence/r-q84-ready-gate/compact-and-alter-multipage-tabledef-accdb/r-q84-ready-gate.compact-and-alter-multipage-tabledef-accdb.8615c973d3.a1.json</c>
/// (2-page ACCDB <c>Wide</c> TableDef <c>CompactDatabase</c> and <c>ALTER TABLE Wide ADD COLUMN C121 LONG</c> +
/// <c>UPDATE Wide SET C121 = 999 WHERE Id = 1</c>), verifying 0-finding <see cref="NativeImageComparison"/> on both
/// <c>after-compact</c> and <c>after-alter</c>, and asserting honest refusal boundaries for unrecorded Jet 4 MDB,
/// cross-format, 1-to-2 growth, ADO/exclusive/non-LONG, and DROP/ALTER COLUMN/CREATE INDEX neighbours
/// (ACCDB-&gt;ACCDB &gt;=3-page TableDef compaction was subsequently closed by Wave 211 / <c>ca6689ca40.a1</c>).
/// </summary>
public sealed class Wave141MultiPageTableDefCompactAndAlterTests
{
    private const string RecordRelPath =
        "evidence/r-q84-ready-gate/compact-and-alter-multipage-tabledef-accdb/r-q84-ready-gate.compact-and-alter-multipage-tabledef-accdb.8615c973d3.a1.json";

    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void CompactDatabase_two_page_accdb_tabledef_matches_8615c973d3_after_compact_with_zero_findings()
    {
        (byte[] beforeCompact, byte[] aceAfterCompact, _) = LoadThreeImageReads(RecordRelPath);

        ulong dstDateBits = ReadCreationDateBits(aceAfterCompact);
        CompactResult result = DatabaseCompactor.Compact(
            beforeCompact,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceAfterCompact, result.Image!, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched,
            $"Expected structural Match against 8615c973d3.a1 after-compact; got {verdict.Status} with {verdict.Findings.Count} finding(s): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
        Assert.Empty(verdict.Findings);

        InspectedTable wide = Assert.Single(verdict.CandidateReport!.UserTables);
        Assert.Equal("Wide", wide.Entry.Name);
        Assert.Equal(2, wide.Definition.Segments.Count);
        Assert.Equal(121, wide.Definition.Columns.Count);
        Assert.Equal(121, wide.Definition.MaxColumns);
        Assert.Equal(2, wide.Rows.Count);

        // Verify exact row values from 8615c973d3.a1 calls 30[0..1].
        List<(int Id, int C001, int C060, int C120)> rows = ReadWideRows121(result.Image!);
        Assert.Equal([(1, 101, 160, 1120), (2, 201, 260, 2120)], rows);
    }

    [Fact]
    public void AlterTable_add_column_long_on_two_page_accdb_tabledef_matches_8615c973d3_after_alter_with_zero_findings()
    {
        (byte[] beforeCompact, byte[] aceAfterCompact, byte[] aceAfterAlter) = LoadThreeImageReads(RecordRelPath);

        // 1. Replay ALTER TABLE Wide ADD COLUMN C121 LONG + UPDATE Wide SET C121 = 999 WHERE Id = 1 starting from ACE's after-compact image.
        byte[] alteredFromAce = RunAlterAndUpdateWide(aceAfterCompact);
        AssertMatchesAfterAlter(aceAfterAlter, alteredFromAce, "from-ace-after-compact");

        // 2. End-to-end replay starting from CalcDb's own compacted image of before-compact.
        ulong dstDateBits = ReadCreationDateBits(aceAfterCompact);
        CompactResult compacted = DatabaseCompactor.Compact(
            beforeCompact,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");

        byte[] alteredFromCalcDb = RunAlterAndUpdateWide(compacted.Image!);
        AssertMatchesAfterAlter(aceAfterAlter, alteredFromCalcDb, "from-calcdb-after-compact");
    }

    [Fact]
    public void MultiPage_tabledef_compact_and_alter_gate_unrecorded_neighbors_honestly()
    {
        (byte[] beforeCompact, byte[] aceAfterCompact, _) = LoadThreeImageReads(RecordRelPath);

        // 1. CompactDatabase: ACCDB -> Jet 4 MDB with 2-page TableDef -> NotModelled.CompactMultiPageTableDef.
        CompactResult accdbToMdb = DatabaseCompactor.Compact(
            beforeCompact,
            new CompactRequest(FileFormat.Jet4, CreationDateBits: FixedDateBits),
            D);
        Assert.False(accdbToMdb.Succeeded);
        Assert.Equal("NotModelled.CompactMultiPageTableDef", accdbToMdb.NotModelledTag);

        // 2. CompactDatabase: 3-page ACCDB TableDef (250 LONG columns) -> now admitted for ACCDB -> ACCDB
        //    (evidence/r-ado-stream-record-adox/compact-3page-250col-tabledef-accdb ca6689ca40.a1),
        //    while cross-format 3-page ACCDB -> Jet 4 MDB stays refused as NotModelled.CompactMultiPageTableDef.
        byte[] threePageAccdb = CreateWideAccdb("TooWide", 250);
        CompactResult threePageCompact = DatabaseCompactor.Compact(
            threePageAccdb,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
            D);
        Assert.True(threePageCompact.Succeeded, $"{threePageCompact.FailureKind} {threePageCompact.NotModelledTag} {threePageCompact.Detail}");
        Assert.Empty(Inspector.Inspect(threePageCompact.Image!, D).Problems);

        CompactResult threePageToMdb = DatabaseCompactor.Compact(
            threePageAccdb,
            new CompactRequest(FileFormat.Jet4, CreationDateBits: FixedDateBits),
            D);
        Assert.False(threePageToMdb.Succeeded);
        Assert.Equal("NotModelled.CompactMultiPageTableDef", threePageToMdb.NotModelledTag);

        // 3. AlterAddColumn on 2-page ACCDB TableDef: unrecorded neighbours refuse honestly without writing.
        // (a) ADO route -> refused.
        AssertAlterAddRefused(aceAfterCompact, new AlterAddColumnRequest("Wide", new NewField("C121", NewFieldType.Long), SchemaRoute.Ado));
        // (b) Non-LONG column (Text) -> refused.
        AssertAlterAddRefused(aceAfterCompact, new AlterAddColumnRequest("Wide", new NewField("C121", NewFieldType.Text, 20), SchemaRoute.Sql));
        // (c) NOT NULL LONG -> refused.
        AssertAlterAddRefused(aceAfterCompact, new AlterAddColumnRequest("Wide", new NewField("C121", NewFieldType.Long, Required: true), SchemaRoute.Sql));
        // (d) Exclusive session -> refused.
        AssertAlterAddRefused(aceAfterCompact, new AlterAddColumnRequest("Wide", new NewField("C121", NewFieldType.Long), SchemaRoute.Sql), exclusive: true);

        // (e) Non-zero trailing byte past FF FF on continuation page -> R-PRESERVE-1 refusal without writing.
        {
            byte[] dirtyTail = [.. aceAfterCompact];
            // In 8615c973d3.a1 after-compact, Wide's continuation TableDef page is page 59; dirty its last byte.
            dirtyTail[(59 * D.PageSize) + (D.PageSize - 1)] = 0x5A;
            AssertAlterAddRefused(dirtyTail, new AlterAddColumnRequest("Wide", new NewField("C121", NewFieldType.Long), SchemaRoute.Sql));
        }

        // 4. AlterAddColumn on 3-page ACCDB TableDef -> refused.
        AssertAlterAddRefused(threePageAccdb, new AlterAddColumnRequest("TooWide", new NewField("Extra", NewFieldType.Long), SchemaRoute.Sql));

        // 5. AlterAddColumn growing a 1-page ACCDB TableDef to 2 pages -> refused.
        // 112 columns fits on 1 page (4083 bytes <= 4088); adding column 113 overflows 4088 bytes!
        byte[] nearBoundaryOnePage = CreateWideAccdb("NearEdge", 112);
        using (var checkFile = new MemoryDatabaseFile(nearBoundaryOnePage, D.PageSize))
        {
            var checkCache = new PageCache(checkFile, checkFile.Incarnation, D.PageSize, 128);
            TableDefinition nearDef = OpenTableDef(checkCache, checkFile.PageCount, "NearEdge");
            Assert.Single(nearDef.Segments);
        }
        AssertAlterAddRefused(nearBoundaryOnePage, new AlterAddColumnRequest("NearEdge", new NewField("OverflowCol", NewFieldType.Long), SchemaRoute.Sql));

        // 5b. AlterAddColumn growing a 2-page ACCDB TableDef to 3 pages -> refused.
        // 228 columns fits on 2 pages (8143 bytes <= 8176); adding a 9-char LONG column overflows to 3 pages!
        byte[] nearBoundaryTwoPage = CreateWideAccdb("NearTwo", 228);
        using (var checkFile2 = new MemoryDatabaseFile(nearBoundaryTwoPage, D.PageSize))
        {
            var checkCache2 = new PageCache(checkFile2, checkFile2.Incarnation, D.PageSize, 128);
            TableDefinition nearDef2 = OpenTableDef(checkCache2, checkFile2.PageCount, "NearTwo");
            Assert.Equal(2, nearDef2.Segments.Count);
        }
        AssertAlterAddRefused(nearBoundaryTwoPage, new AlterAddColumnRequest("NearTwo", new NewField("Overflow2", NewFieldType.Long), SchemaRoute.Sql));

        // 6. DROP COLUMN, ALTER COLUMN, and CREATE INDEX on 2-page ACCDB TableDef remain refused (TableDefEncoder.SpecOf).
        byte[] beforeUnchanged = [.. aceAfterCompact];
        using (var file = new MemoryDatabaseFile(aceAfterCompact, D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
            DatabaseHeader header = DatabaseHeader.Decode(aceAfterCompact.AsSpan(0, D.PageSize), D);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new TestPublicationTarget(file) };
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
            var writer = new SchemaWriter(cache, D, cat, file.PageCount, header.SortOrder);

            SchemaOutcome dropCol = writer.AlterDropColumn(ws, new AlterDropColumnRequest("Wide", "C120", SchemaRoute.Sql), FixedDateBits);
            Assert.False(dropCol.Succeeded);
            Assert.NotNull(dropCol.Refused?.NotWritten);

            SchemaOutcome modCol = writer.AlterModifyColumn(ws, new AlterModifyColumnRequest("Wide", "C120", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Double), FixedDateBits);
            Assert.False(modCol.Succeeded);
            Assert.NotNull(modCol.Refused?.NotWritten);

            SchemaOutcome createIx = writer.CreateIndex(ws, new CreateIndexRequest("Wide", new NewIndex("ix_c001", ["C001"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits);
            Assert.False(createIx.Succeeded);
            Assert.Contains("spans 2 pages", createIx.Refused?.NotWritten ?? createIx.Accepted.Detail ?? "");

            Assert.Equal(beforeUnchanged, file.Snapshot());
        }
    }

    private static void AssertMatchesAfterAlter(byte[] aceAfterAlter, byte[] candidateAfterAlter, string label)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(aceAfterAlter, candidateAfterAlter, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched,
            $"[{label}] Expected structural Match against 8615c973d3.a1 after-alter; got {verdict.Status} with {verdict.Findings.Count} finding(s): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
        Assert.Empty(verdict.Findings);

        InspectedTable wide = Assert.Single(verdict.CandidateReport!.UserTables);
        Assert.Equal("Wide", wide.Entry.Name);
        Assert.Equal(2, wide.Definition.Segments.Count);
        Assert.Equal(122, wide.Definition.Columns.Count);
        Assert.Equal(122, wide.Definition.MaxColumns);

        // Verify C121 metadata matches 8615c973d3.a1 calls 46-50 (Name="C121", Type=4 Long, Size=4, OrdinalPosition=121).
        ColumnDescriptor c121 = wide.Definition.Columns[^1];
        Assert.Equal("C121", c121.Name);
        Assert.Equal(NativeTypes.Long, c121.TypeCode);
        Assert.Equal(4, c121.Length);
        Assert.Equal(121, c121.ColumnId);
        Assert.Equal(121, c121.PhysicalNumber);

        // Verify persisted rows match 8615c973d3.a1 calls 59[0..1]: (1,101,160,1120,999), (2,201,260,2120,NULL).
        List<(int Id, int C001, int C060, int C120, int? C121)> rows = ReadWideRows122(candidateAfterAlter);
        Assert.Equal([(1, 101, 160, 1120, 999), (2, 201, 260, 2120, null)], rows);
    }

    private static byte[] RunAlterAndUpdateWide(byte[] image)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        DatabaseHeader header = DatabaseHeader.Decode(image.AsSpan(0, D.PageSize), D);
        var context = new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(header.SortOrder), ExpressionUse.Query);
        var binder = new ExpressionRuleBinder(context);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new TestPublicationTarget(file) };

        // Call 33: ALTER TABLE Wide ADD COLUMN C121 LONG.
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        var writer = new SchemaWriter(cache, D, cat, file.PageCount, header.SortOrder);
        SchemaOutcome addRes = writer.AlterAddColumn(ws, new AlterAddColumnRequest("Wide", new NewField("C121", NewFieldType.Long), SchemaRoute.Sql), FixedDateBits);
        Assert.True(addRes.Succeeded, addRes.Refused?.NotWritten ?? addRes.Refused?.Message ?? addRes.Accepted.Detail);

        // Call 34: UPDATE Wide SET C121 = 999 WHERE Id = 1.
        ulong pages = Math.Max(file.PageCount, cache.KnownExtentPages);
        TableDefinition wideDef = OpenTableDef(cache, pages, "Wide", out PropertyBlob? wideProps);
        using MutationSemantics sem = MutationSemantics.Compile("Wide", wideDef, wideProps, binder, D.IndexDescriptor);
        var footprints = new TableFootprints(cache, D, wideDef, pages);
        var probe = new StoredUniqueProbe(cache, D, wideDef, pages);
        var editCtx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);

        using TableCursor cursor = TableCursor.Open(cache, D, wideDef, pages, 1, out TraversalFailure? openFail)!;
        Assert.Null(openFail);
        Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
        bool foundRow1 = false;
        while (!cursor.Eof)
        {
            if (cursor.Read(wideDef.Columns[0]).Value.Integer == 1)
            {
                foundRow1 = true;
                break;
            }
            if (cursor.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        Assert.True(foundRow1);

        var frame = new EditFrame(editCtx, cursor, ws);
        Assert.True(frame.Edit().Succeeded);
        Assert.True(frame.Assign(wideDef.Columns[121], I4(999)).Succeeded);
        UpdateOutcome updRes = frame.Update();
        Assert.True(updRes.Succeeded, $"{updRes.Error} {updRes.Detail}");

        (MutationOpen closeOpen, string? closeDetail) = ws.PublishCloseCommit(cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        return file.Snapshot();
    }

    private static void AssertAlterAddRefused(byte[] image, AlterAddColumnRequest request, bool exclusive = false)
    {
        byte[] before = [.. image];
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        DatabaseHeader header = DatabaseHeader.Decode(image.AsSpan(0, D.PageSize), D);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new TestPublicationTarget(file, exclusive) };
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        var writer = new SchemaWriter(cache, D, cat, file.PageCount, header.SortOrder);
        SchemaOutcome outcome = writer.AlterAddColumn(ws, request, FixedDateBits);
        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Refused?.NotWritten);
        Assert.Equal(before, file.Snapshot());
    }

    private static byte[] CreateWideAccdb(string tableName, int totalColumns)
    {
        byte[] baseImg = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        var fields = new List<NewField>(totalColumns) { new("Id", NewFieldType.Long) };
        for (int i = 1; i < totalColumns; i++)
        {
            fields.Add(new($"C{i:D3}", NewFieldType.Long));
        }
        using var file = new MemoryDatabaseFile(baseImg, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        DatabaseHeader header = DatabaseHeader.Decode(baseImg.AsSpan(0, D.PageSize), D);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new TestPublicationTarget(file) };
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        var writer = new SchemaWriter(cache, D, cat, file.PageCount, header.SortOrder);
        SchemaOutcome res = writer.CreateTable(
            ws,
            new CreateTableRequest(tableName, fields, SchemaRoute.Sql, Indexes: [new NewIndex("pk_w", ["Id"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits);
        Assert.True(res.Succeeded, res.Refused?.NotWritten ?? res.Refused?.Message ?? res.Accepted.Detail);
        (MutationOpen closeOpen, string? closeDetail) = ws.PublishCloseCommit(cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        return file.Snapshot();
    }

    private static TableDefinition OpenTableDef(PageCache cache, ulong pageCount, string tableName) =>
        OpenTableDef(cache, pageCount, tableName, out _);

    private static TableDefinition OpenTableDef(PageCache cache, ulong pageCount, string tableName, out PropertyBlob? props)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pageCount, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, page =>
        {
            using PagePin pin = cache.Pin(page).Pin!;
            return pin.Bytes.ToArray();
        }, D, 16, out string? segFail)!;
        Assert.Null(segFail);
        TableDefinition def = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out string? decFail)!;
        Assert.Null(decFail);
        props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
        return def;
    }

    private static List<(int Id, int C001, int C060, int C120)> ReadWideRows121(byte[] image)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        TableDefinition def = OpenTableDef(cache, file.PageCount, "Wide");
        using TableCursor cursor = TableCursor.Open(cache, D, def, file.PageCount, 1, out _)!;
        var rows = new List<(int, int, int, int)>();
        if (cursor.MoveFirst() == MoveOutcome.Moved)
        {
            while (!cursor.Eof)
            {
                rows.Add((
                    (int)cursor.Read(def.Columns[0]).Value.Integer,
                    (int)cursor.Read(def.Columns[1]).Value.Integer,
                    (int)cursor.Read(def.Columns[60]).Value.Integer,
                    (int)cursor.Read(def.Columns[120]).Value.Integer));
                if (cursor.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        rows.Sort(static (a, b) => a.Item1.CompareTo(b.Item1));
        return rows;
    }

    private static List<(int Id, int C001, int C060, int C120, int? C121)> ReadWideRows122(byte[] image)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        TableDefinition def = OpenTableDef(cache, file.PageCount, "Wide");
        using TableCursor cursor = TableCursor.Open(cache, D, def, file.PageCount, 1, out _)!;
        var rows = new List<(int, int, int, int, int?)>();
        if (cursor.MoveFirst() == MoveOutcome.Moved)
        {
            while (!cursor.Eof)
            {
                NativeValue c121Val = cursor.Read(def.Columns[121]).Value;
                int? c121 = c121Val.Kind == NativeKind.Null ? null : (int)c121Val.Integer;
                rows.Add((
                    (int)cursor.Read(def.Columns[0]).Value.Integer,
                    (int)cursor.Read(def.Columns[1]).Value.Integer,
                    (int)cursor.Read(def.Columns[60]).Value.Integer,
                    (int)cursor.Read(def.Columns[120]).Value.Integer,
                    c121));
                if (cursor.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        rows.Sort(static (a, b) => a.Item1.CompareTo(b.Item1));
        return rows;
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static (byte[] BeforeCompact, byte[] AfterCompact, byte[] AfterAlter) LoadThreeImageReads(string relativePath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relativePath));
        Assert.NotNull(record.Capture);
        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.Equal(3, reads.Length);
        return (
            Convert.FromHexString(reads[0].Bytes!),
            Convert.FromHexString(reads[1].Bytes!),
            Convert.FromHexString(reads[2].Bytes!));
    }

    private static ulong ReadCreationDateBits(byte[] image)
    {
        byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        return BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
    }

    private sealed class TestPublicationTarget(IPositionedFile file, bool exclusive = false) : IPublicationTarget
    {
        public bool IsExclusiveSession(PageCache cache) => exclusive;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root containing CalcDb.slnx not found.");
    }
}
