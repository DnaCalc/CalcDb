using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 135 Track 2 structural comparison tests for canonical Attachment <c>FileData</c> ZLib normalization
/// (<c>calls.structural@2</c>, <c>R-COMPLEX-1</c>, <c>II-15 §14</c>;
/// <c>evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put</c> <c>f910b433a2.a1</c>,
/// <c>evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb</c> <c>c83dc94e25.a1</c>).
/// </summary>
public sealed class Wave135AttachmentStructuralComparisonTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void Attachment_FileData_different_valid_zlib_streams_785e_vs_789c_and_7801_match_structurally()
    {
        // Take ACE 16's retained attachment DB from evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put
        // (f910b433a2.a1, which stores loaded.a.b.pdf and loaded-noext with zlib header 78 5E) and rebuild an
        // equivalent DB with the exact same decompressed wrapper+payload recompressed via Optimal (78 9C) and
        // Fastest (78 01). Both f_*_Docs and parent table T must match structurally.
        byte[] aceImage = LoadLastImageRead(
            @"evidence\r-q79-ready-gate\complex-child-delete-and-attachment-put\r-q79-ready-gate.complex-child-delete-and-attachment-put.f910b433a2.a1.json");
        NativeImageReport aceReport = NativeImageInspector.VerifyStandalone(aceImage, D);
        Assert.True(aceReport.IsValid, string.Join(" | ", aceReport.Findings.Select(static f => $"{f.Code}@{f.Path}: {f.Message}")));

        InspectedTable docs = aceReport.UserTables.Single(static t => t.Entry.Name.EndsWith("_Docs", StringComparison.Ordinal));
        int fdIdx = FindCol(docs.Definition, "FileData");
        int fnIdx = FindCol(docs.Definition, "FileName");
        InspectedRow loadedRow = docs.Rows.Single(r => r.Values[fnIdx].Text == "loaded.a.b.pdf");
        byte[] aceFileData = loadedRow.Values[fdIdx].Bytes!;
        Assert.Equal((byte)0x78, aceFileData[8]);
        Assert.Equal((byte)0x5E, aceFileData[9]);
        Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(aceFileData, out byte[]? uncompressed, out _));
        Assert.NotNull(uncompressed);

        byte[] optimalBlob = CompressAttachment(uncompressed!, CompressionLevel.Optimal);
        Assert.Equal((byte)0x78, optimalBlob[8]);
        Assert.Equal((byte)0x9C, optimalBlob[9]);
        Assert.False(optimalBlob.SequenceEqual(aceFileData));

        byte[] fastestBlob = CompressAttachment(uncompressed!, CompressionLevel.Fastest);
        Assert.Equal((byte)0x78, fastestBlob[8]);
        Assert.Equal((byte)0x01, fastestBlob[9]);
        Assert.False(fastestBlob.SequenceEqual(aceFileData));

        byte[] dbAceBytes = BuildSingleAttachmentDatabase("loaded.a.b.pdf", "pdf", aceFileData);
        byte[] dbOptimal = BuildSingleAttachmentDatabase("loaded.a.b.pdf", "pdf", optimalBlob);
        byte[] dbFastest = BuildSingleAttachmentDatabase("loaded.a.b.pdf", "pdf", fastestBlob);

        NativeImageVerdict matchOptimal = NativeImageComparison.Compare(dbAceBytes, dbOptimal, D);
        Assert.True(
            matchOptimal.Status == ComparisonStatus.Matched,
            $"Expected 78 5E vs 78 9C match: " + string.Join(" | ", matchOptimal.Findings.Select(static f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Empty(matchOptimal.Findings);

        NativeImageVerdict matchFastest = NativeImageComparison.Compare(dbAceBytes, dbFastest, D);
        Assert.True(
            matchFastest.Status == ComparisonStatus.Matched,
            $"Expected 78 5E vs 78 01 match: " + string.Join(" | ", matchFastest.Findings.Select(static f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Empty(matchFastest.Findings);

        // Also verify against larger 276-byte stored-block doc1.txt from
        // evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb (c83dc94e25.a1).
        byte[] r80Image = LoadFirstImageRead(
            @"evidence\r-q80-ready-gate\complex-row-sql-delete-pages-accdb\r-q80-ready-gate.complex-row-sql-delete-pages-accdb.c83dc94e25.a1.json");
        NativeImageReport r80Report = NativeImageInspector.VerifyStandalone(r80Image, D);
        Assert.True(r80Report.IsValid);
        InspectedTable r80Docs = r80Report.UserTables.Single(static t => t.Entry.Name.EndsWith("_Docs", StringComparison.Ordinal));
        byte[] aceDoc1 = r80Docs.Rows.Single(r => r.Values[FindCol(r80Docs.Definition, "FileName")].Text == "doc1.txt")
            .Values[FindCol(r80Docs.Definition, "FileData")].Bytes!;
        Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(aceDoc1, out byte[]? doc1Uncompressed, out _));
        byte[] doc1Optimal = CompressAttachment(doc1Uncompressed!, CompressionLevel.Optimal);
        Assert.False(doc1Optimal.SequenceEqual(aceDoc1));

        byte[] dbDoc1Ace = BuildSingleAttachmentDatabase("doc1.txt", "txt", aceDoc1);
        byte[] dbDoc1Opt = BuildSingleAttachmentDatabase("doc1.txt", "txt", doc1Optimal);
        NativeImageVerdict matchDoc1 = NativeImageComparison.Compare(dbDoc1Ace, dbDoc1Opt, D);
        Assert.Equal(ComparisonStatus.Matched, matchDoc1.Status);
        Assert.Empty(matchDoc1.Findings);
    }

    [Fact]
    public void Attachment_FileData_payload_diff_wrapper_diff_flag_diff_and_corrupt_zlib_strictly_fail()
    {
        byte[] uncompressed = BuildAttachmentWrapper("txt", Encoding.ASCII.GetBytes("hello"));
        byte[] valid5E = CompressAttachment(uncompressed, level: 5);
        byte[] baseline = BuildSingleAttachmentDatabase("note.txt", "txt", valid5E);

        // 1. 1-byte difference in raw file payload -> strictly fails on both f_*_Docs and parent T.
        byte[] diffPayload = (byte[])uncompressed.Clone();
        diffPayload[^1] ^= 0x01;
        byte[] dbDiffPayload = BuildSingleAttachmentDatabase("note.txt", "txt", CompressAttachment(diffPayload, CompressionLevel.Optimal));
        NativeImageVerdict payloadVerdict = NativeImageComparison.Compare(baseline, dbDiffPayload, D);
        Assert.Equal(ComparisonStatus.Mismatched, payloadVerdict.Status);
        Assert.Contains(payloadVerdict.Findings, static f => f.View == StructuralView.LogicalRows && f.Path.Contains("_Docs", StringComparison.Ordinal));
        Assert.Contains(payloadVerdict.Findings, static f => f.View == StructuralView.LogicalRows && f.Path == "table[T].rows");

        // 2. 1-byte difference in Access wrapper header (extension "txt" -> "txu") -> strictly fails.
        byte[] diffHeader = BuildAttachmentWrapper("txu", Encoding.ASCII.GetBytes("hello"));
        byte[] dbDiffHeader = BuildSingleAttachmentDatabase("note.txt", "txt", CompressAttachment(diffHeader, CompressionLevel.Optimal));
        NativeImageVerdict headerVerdict = NativeImageComparison.Compare(baseline, dbDiffHeader, D);
        Assert.Equal(ComparisonStatus.Mismatched, headerVerdict.Status);
        Assert.Contains(headerVerdict.Findings, static f => f.View == StructuralView.LogicalRows);

        // 3. compressedFlag 0 vs 1 (even with identical uncompressed bytes!) -> strictly fails.
        byte[] uncompressedFlag0 = new byte[4 + uncompressed.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressedFlag0.AsSpan(0, 4), 0u);
        uncompressed.CopyTo(uncompressedFlag0.AsSpan(4));
        byte[] dbFlag0 = BuildSingleAttachmentDatabase("note.txt", "txt", uncompressedFlag0);
        NativeImageVerdict flagVerdict = NativeImageComparison.Compare(baseline, dbFlag0, D);
        Assert.Equal(ComparisonStatus.Mismatched, flagVerdict.Status);
        Assert.Contains(flagVerdict.Findings, static f => f.View == StructuralView.LogicalRows);

        // 4. Corrupt ZLib deflate bytes (flipped byte in compressed stream / Adler-32) -> strictly fails.
        byte[] corruptZlib = (byte[])valid5E.Clone();
        corruptZlib[^1] ^= 0xFF;
        byte[] dbCorrupt = BuildSingleAttachmentDatabase("note.txt", "txt", corruptZlib);
        NativeImageVerdict corruptVerdict = NativeImageComparison.Compare(baseline, dbCorrupt, D);
        Assert.Equal(ComparisonStatus.Mismatched, corruptVerdict.Status);
        Assert.Contains(corruptVerdict.Findings, static f => f.View == StructuralView.LogicalRows);

        // 5. Crafted raw bytes masquerading as [flag=1][len][uncompressedBytes] (not valid ZLib) -> must NOT collide with canonical form!
        byte[] craftedRaw = new byte[8 + uncompressed.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(craftedRaw.AsSpan(0, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(craftedRaw.AsSpan(4, 4), (uint)uncompressed.Length);
        uncompressed.CopyTo(craftedRaw.AsSpan(8));
        byte[] dbCrafted = BuildSingleAttachmentDatabase("note.txt", "txt", craftedRaw);
        NativeImageVerdict craftedVerdict = NativeImageComparison.Compare(baseline, dbCrafted, D);
        Assert.Equal(ComparisonStatus.Mismatched, craftedVerdict.Status);
        Assert.Contains(craftedVerdict.Findings, static f => f.View == StructuralView.LogicalRows);

        // 6. Trailing garbage bytes after a valid ZLib stream (single NUL byte or arbitrary bytes) -> strictly fails
        //    on both f_*_Docs and parent T (Gate 4 Finding #1).
        foreach (byte[] trailing in new byte[][] { [0x00], [0xDE, 0xAD], [.. valid5E[8..]] })
        {
            byte[] withTrailing = [.. valid5E, .. trailing];
            byte[] dbTrailing = BuildSingleAttachmentDatabase("note.txt", "txt", withTrailing);
            NativeImageVerdict trailingVerdict = NativeImageComparison.Compare(baseline, dbTrailing, D);
            Assert.Equal(ComparisonStatus.Mismatched, trailingVerdict.Status);
            Assert.Contains(trailingVerdict.Findings, static f => f.View == StructuralView.LogicalRows && f.Path.Contains("_Docs", StringComparison.Ordinal));
            Assert.Contains(trailingVerdict.Findings, static f => f.View == StructuralView.LogicalRows && f.Path == "table[T].rows");
        }
    }

    [Fact]
    public void Non_attachment_LongBinary_column_even_named_FileData_never_normalizes_zlib_streams()
    {
        // A regular user table column named FileData (NativeTypes.Ole / LongBinary) is NOT an Attachment backing
        // table and must continue comparing exact raw bytes.
        byte[] uncompressed = BuildAttachmentWrapper("txt", Encoding.ASCII.GetBytes("hello"));
        byte[] blob5E = CompressAttachment(uncompressed, level: 5);
        byte[] blob9C = CompressAttachment(uncompressed, CompressionLevel.Optimal);
        Assert.False(blob5E.SequenceEqual(blob9C));

        byte[] left = BuildPlainLongBinaryDatabase(blob5E);
        byte[] right = BuildPlainLongBinaryDatabase(blob9C);
        NativeImageVerdict verdict = NativeImageComparison.Compare(left, right, D);
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
        Assert.Contains(verdict.Findings, static f => f.View == StructuralView.LogicalRows && f.Path == "table[TPlain].rows");
    }

    private static byte[] BuildSingleAttachmentDatabase(string fileName, string fileType, byte[] fileData)
    {
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var file = new MemoryDatabaseFile(img, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        var pub = new TestPublicationTarget(file);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = pub, Clock = static () => TimeSpan.Zero };

        ulong pages = file.PageCount;
        SchemaOutcome create = new SchemaWriter(cache, D, CatalogBootstrap.Open(cache, D, pages, out _)!, pages, NewDatabaseRequest.GeneralLegacySort)
            .CreateTable(
                ws,
                new CreateTableRequest(
                    "T",
                    [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                FixedDateBits,
                FixedDateBits);
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        pages = create.ExtentPages;

        SchemaOutcome addAtt = new SchemaWriter(cache, D, CatalogBootstrap.Open(cache, D, pages, out _)!, pages, NewDatabaseRequest.GeneralLegacySort)
            .AddField(
                ws,
                new AddFieldRequest("T", new NewField("Docs", NewFieldType.Attachment), SchemaRoute.Dao, ComplexFlatGuid: Guid.Parse("11111111-2222-3333-4444-555555555555")),
                FixedDateBits);
        Assert.True(addAtt.Succeeded, addAtt.Refused?.NotWritten ?? addAtt.Accepted.Detail);
        pages = addAtt.ExtentPages;
        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }

        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
        CatalogEntry parentEntry = cat.LocalTables(D).Single(static e => e.Name == "T");
        CatalogEntry flatEntry = cat.LocalTables(D).Single(static e => e.Name.StartsWith("f_", StringComparison.Ordinal));
        TableDefinition parentDef = DecodeTable(cache, parentEntry.Id);
        TableDefinition flatDef = DecodeTable(cache, flatEntry.Id);

        NativeValue complexId;
        {
            PropertyBlob? parentProps = parentEntry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
            using MutationSemantics sem = MutationSemantics.Compile(parentEntry.Name, parentDef, parentProps, NoRules.Instance, D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, parentDef, pages), 1033, hasRelationships: false, new TableFootprints(cache, D, parentDef, pages));
            using TableCursor cursor = TableCursor.Open(new PageSource(cache), D, parentDef, pages, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, ws);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(parentDef.Columns.Single(static c => c.Name == "Name"), new NativeValue(NativeKind.Text) { Text = "r1" }).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
            pages = file.PageCount;
        }
        using (TableCursor readCur = TableCursor.Open(new PageSource(cache), D, parentDef, pages, 0, out _)!)
        {
            Assert.False(readCur.Eof);
            complexId = readCur.Read(parentDef.Columns.Single(static c => c.Name == "Docs")).Value;
        }
        Assert.Equal(NativeKind.Long, complexId.Kind);

        {
            PropertyBlob? flatProps = flatEntry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
            using MutationSemantics sem = MutationSemantics.Compile(flatEntry.Name, flatDef, flatProps, NoRules.Instance, D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, flatDef, pages), 1033, hasRelationships: false, new TableFootprints(cache, D, flatDef, pages));
            using TableCursor cursor = TableCursor.Open(new PageSource(cache), D, flatDef, pages, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, ws);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(flatDef.Columns.Single(static c => c.Name == "_Docs"), complexId).Succeeded);
            Assert.True(frame.AssignNative(flatDef.Columns.Single(static c => c.Name == "FileData"), new NativeValue(NativeKind.LongBinary) { Bytes = fileData }).Succeeded);
            Assert.True(frame.AssignNative(flatDef.Columns.Single(static c => c.Name == "FileName"), new NativeValue(NativeKind.Text) { Text = fileName }).Succeeded);
            Assert.True(frame.AssignNative(flatDef.Columns.Single(static c => c.Name == "FileType"), new NativeValue(NativeKind.Text) { Text = fileType }).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
        }

        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }
        return file.Snapshot();
    }

    private static byte[] BuildPlainLongBinaryDatabase(byte[] blob)
    {
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var file = new MemoryDatabaseFile(img, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        var pub = new TestPublicationTarget(file);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = pub, Clock = static () => TimeSpan.Zero };

        ulong pages = file.PageCount;
        SchemaOutcome create = new SchemaWriter(cache, D, CatalogBootstrap.Open(cache, D, pages, out _)!, pages, NewDatabaseRequest.GeneralLegacySort)
            .CreateTable(
                ws,
                new CreateTableRequest(
                    "TPlain",
                    [new NewField("ID", NewFieldType.Counter), new NewField("FileData", NewFieldType.Ole)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_TPlain", ["ID"], PrimaryKey: true)]),
                FixedDateBits,
                FixedDateBits);
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        pages = create.ExtentPages;
        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }

        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.LocalTables(D).Single(static e => e.Name == "TPlain");
        TableDefinition def = DecodeTable(cache, entry.Id);
        PropertyBlob? props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
        using MutationSemantics sem = MutationSemantics.Compile(entry.Name, def, props, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, def, pages), 1033, hasRelationships: false, new TableFootprints(cache, D, def, pages));
        using TableCursor cursor = TableCursor.Open(new PageSource(cache), D, def, pages, 0, out _)!;
        using var frame = new EditFrame(ctx, cursor, ws);
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.AssignNative(def.Columns.Single(static c => c.Name == "FileData"), new NativeValue(NativeKind.LongBinary) { Bytes = blob }).Succeeded);
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());

        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }
        return file.Snapshot();
    }

    private static TableDefinition DecodeTable(PageCache cache, int tableId)
    {
        var source = new PageSource(cache, overlay: null);
        TableDefSegmentView? seg = TableDefSegmentView.Open((uint)tableId, p => PinCopy(source, p), D, 16, out string? fail);
        Assert.NotNull(seg);
        return TableDefDecoder.Decode(seg!, (uint)tableId, D, out fail) ?? throw new InvalidOperationException(fail);
    }

    private static ReadOnlyMemory<byte>? PinCopy(PageSource source, uint page)
    {
        using PagePin? pin = source.Pin(page).Pin;
        return pin is null ? null : pin.Bytes.ToArray();
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) =>
            throw new InvalidOperationException("No default expected.");

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) =>
            throw new InvalidOperationException("No field rule expected.");

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) =>
            throw new InvalidOperationException("No table rule expected.");
    }

    private sealed class TestPublicationTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private static byte[] BuildAttachmentWrapper(string ext, byte[] rawPayload)
    {
        int extCharsWithNul = ext.Length + 1;
        int headerLen = 12 + (extCharsWithNul * 2);
        byte[] uncompressed = new byte[headerLen + rawPayload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressed.AsSpan(0, 4), (uint)headerLen);
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressed.AsSpan(4, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressed.AsSpan(8, 4), (uint)extCharsWithNul);
        if (ext.Length > 0)
        {
            Encoding.Unicode.GetBytes(ext, uncompressed.AsSpan(12, ext.Length * 2));
        }
        rawPayload.CopyTo(uncompressed.AsSpan(headerLen));
        return uncompressed;
    }

    private static byte[] CompressAttachment(byte[] uncompressed, CompressionLevel level)
    {
        using var ms = new MemoryStream();
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[..4], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[4..8], (uint)uncompressed.Length);
        ms.Write(prefix);
        using (var zlib = new ZLibStream(ms, level, leaveOpen: true))
        {
            zlib.Write(uncompressed);
        }
        return ms.ToArray();
    }

    private static byte[] CompressAttachment(byte[] uncompressed, int level)
    {
        using var ms = new MemoryStream();
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[..4], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[4..8], (uint)uncompressed.Length);
        ms.Write(prefix);
        using (var zlib = new ZLibStream(ms, new ZLibCompressionOptions { CompressionLevel = level }, leaveOpen: true))
        {
            zlib.Write(uncompressed);
        }
        return ms.ToArray();
    }

    private static int FindCol(TableDefinition def, string name)
    {
        for (int i = 0; i < def.Columns.Count; i++)
        {
            if (string.Equals(def.Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        throw new InvalidOperationException($"Column '{name}' not found.");
    }

    private static byte[] LoadFirstImageRead(string relativePath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relativePath));
        HandleEvent first = record.Capture!.Events.OfType<HandleEvent>().First(static e => e.Op == "read" && e.Bytes is { Length: > 0 });
        return Convert.FromHexString(first.Bytes!);
    }

    private static byte[] LoadLastImageRead(string relativePath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relativePath));
        HandleEvent last = record.Capture!.Events.OfType<HandleEvent>().Last(static e => e.Op == "read" && e.Bytes is { Length: > 0 });
        return Convert.FromHexString(last.Bytes!);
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
