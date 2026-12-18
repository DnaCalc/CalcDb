using System.Buffers.Binary;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 135 Track 2 parity tests:
/// <list type="bullet">
/// <item><c>R-REBUILD-1</c>, <c>R-COMPLEX-1</c>, <c>II-06</c>: <see cref="DatabaseCompactor"/> renumbers out-of-order
/// column <c>PhysicalNumber</c>, <c>VariableIndex</c>, <c>FixedOffset</c>, <c>PhysicalIndex</c> column references, and
/// <c>LvalColumnMaps</c> in ordinal order during compaction of ACCDB complex backing tables (<c>f_*_Tags</c>,
/// <c>f_*_Att</c>, <c>f_*_VersionHistory_*</c>) and <c>VersionHistory</c> host tables, matching ACE 16 across
/// <c>evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator</c> (<c>c152f0be3f.a1</c>),
/// <c>evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb</c> (<c>d1d4396056.a1</c>), and
/// <c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c> (<c>354891b4ce.a1</c>).</item>
/// <item><c>R-COMPLEX-1</c>: <see cref="AttachmentBlobCodec.EncodeFromFile"/> emits ACE 16's <c>0x78 0x5E</c>
/// (<c>FLEVEL=1</c>) ZLib header and round-trips recorded attachment payloads from
/// <c>evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put</c> (<c>f910b433a2.a1</c>) and
/// <c>evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb</c> (<c>c83dc94e25.a1</c>).</item>
/// </list>
/// </summary>
public sealed class Wave135ComplexCompactAndAttachmentTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void CompactDatabase_renumbers_f_table_columns_and_matches_c152f0be3f_structurally()
    {
        // evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator (c152f0be3f.a1):
        // All 14 tables (6 parent tables + 8 f_*_Tags flat tables) must match ACE 16 structurally after compaction.
        (byte[] srcBytes, byte[] aceDstBytes) = LoadTwoImageReads(
            @"evidence\r-q79-ready-gate\compact-complex-autonumber-discriminator\r-q79-ready-gate.compact-complex-autonumber-discriminator.c152f0be3f.a1.json");

        ulong dstDateBits = ReadCreationDateBits(aceDstBytes);
        CompactResult result = DatabaseCompactor.Compact(
            srcBytes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceDstBytes, result.Image!, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched,
            $"Expected structural Match against c152f0be3f.a1 compacted output; got {verdict.Status} with {verdict.Findings.Count} finding(s): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
        Assert.Empty(verdict.Findings);

        // Verify exact f_*_Tags column layout (phys=0,1,2; varIdx=0,1,2; fixOff=0,0,0) and index remapping.
        NativeImageReport ourReport = verdict.CandidateReport!;
        InspectedTable[] flatTables = [.. ourReport.UserTables.Where(static t => t.Entry.Name.StartsWith("f_", StringComparison.Ordinal))];
        Assert.Equal(8, flatTables.Length);
        foreach (InspectedTable flat in flatTables)
        {
            Assert.Equal(3, flat.Definition.Columns.Count);
            AssertColumn(flat.Definition.Columns[0], expectedPhys: 0, expectedVarIdx: 0, expectedFlags: 0x02, expectedExt: 0x08, expectedFixed: false, expectedFixOff: 0);
            AssertColumn(flat.Definition.Columns[1], expectedPhys: 1, expectedVarIdx: 1, expectedFlags: 0x06, expectedExt: 0x04, expectedFixed: false, expectedFixOff: 0);
            AssertColumn(flat.Definition.Columns[2], expectedPhys: 2, expectedVarIdx: 2, expectedFlags: 0x02, expectedExt: 0x00, expectedFixed: false, expectedFixOff: 0);

            LogicalIndex ixId = flat.Definition.LogicalIndexes.Single(l => l.Name.StartsWith("_Tags", StringComparison.Ordinal));
            LogicalIndex ixFk = flat.Definition.LogicalIndexes.Single(l => l.Name == "IdxFKPrimaryScalar");
            LogicalIndex ixPk = flat.Definition.LogicalIndexes.Single(l => l.Name == "MSysComplexPKIndex");
            Assert.Equal([0], flat.Definition.PhysicalOf(ixId)!.Columns.Select(static c => c.PhysicalNumber));
            Assert.Equal([0, 2], flat.Definition.PhysicalOf(ixFk)!.Columns.Select(static c => c.PhysicalNumber));
            Assert.Equal([1], flat.Definition.PhysicalOf(ixPk)!.Columns.Select(static c => c.PhysicalNumber));
        }
    }

    [Fact]
    public void CompactDatabase_renumbers_f_table_columns_and_matches_d1d4396056_structurally()
    {
        // evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb (d1d4396056.a1):
        // All 6 tables (3 emptied parent tables + 3 f_*_Tags flat tables) must match ACE 16's compacted output,
        // with zero schema findings (note: ACE 16 itself leaves 3 orphan f_* rows after unfiltered DELETE FROM TAllDel,
        // which NativeImageComparison flags symmetrically on both sides).
        (byte[] srcBytes, byte[] aceDstBytes) = LoadTwoImageReads(
            @"evidence\r-q80-ready-gate\compact-complex-all-deleted-rows-accdb\r-q80-ready-gate.compact-complex-all-deleted-rows-accdb.d1d4396056.a1.json");

        ulong dstDateBits = ReadCreationDateBits(aceDstBytes);
        CompactResult result = DatabaseCompactor.Compact(
            srcBytes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceDstBytes, result.Image!, D);
        // Zero CatalogAndSchema, BTree, or Allocation findings; only symmetric ComplexOrphanFlatRow from ACE's own unfiltered DELETE.
        Assert.DoesNotContain(verdict.Findings, static f => f.View != StructuralView.LogicalRows);
        Assert.DoesNotContain(verdict.Findings, static f => f.Code != "ComplexOrphanFlatRow");
        Assert.Equal(3, verdict.Findings.Count(static f => f.Code == "ComplexOrphanFlatRow" && f.Path.StartsWith("oracle.", StringComparison.Ordinal)));
        Assert.Equal(3, verdict.Findings.Count(static f => f.Code == "ComplexOrphanFlatRow" && !f.Path.StartsWith("oracle.", StringComparison.Ordinal)));

        InspectedTable[] flatTables = [.. verdict.CandidateReport!.UserTables.Where(static t => t.Entry.Name.StartsWith("f_", StringComparison.Ordinal))];
        Assert.Equal(3, flatTables.Length);
        foreach (InspectedTable flat in flatTables)
        {
            AssertColumn(flat.Definition.Columns[0], expectedPhys: 0, expectedVarIdx: 0, expectedFlags: 0x02, expectedExt: 0x08, expectedFixed: false, expectedFixOff: 0);
            AssertColumn(flat.Definition.Columns[1], expectedPhys: 1, expectedVarIdx: 1, expectedFlags: 0x06, expectedExt: 0x04, expectedFixed: false, expectedFixOff: 0);
            AssertColumn(flat.Definition.Columns[2], expectedPhys: 2, expectedVarIdx: 2, expectedFlags: 0x02, expectedExt: 0x00, expectedFixed: false, expectedFixOff: 0);
        }
    }

    [Fact]
    public void CompactDatabase_renumbers_attachment_mvf_versionhistory_and_host_columns_matching_354891b4ce()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1):
        // reads[0] is TCx (with VersionHistory_*, Att, Tags, Notes) before compact; reads[1] is ACE 16's compacted output.
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(
            RepoRoot(),
            @"evidence\r-q77-lab-ready-gate\compactor-complex-self-fk-insert-select-and-group-expr\r-q77-lab-ready-gate.compactor-complex-self-fk-insert-select-and-group-expr.354891b4ce.a1.json"));
        HandleEvent[] reads = [.. record.Capture!.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.True(reads.Length >= 2);
        byte[] srcBytes = Convert.FromHexString(reads[0].Bytes!);
        byte[] aceDstBytes = Convert.FromHexString(reads[1].Bytes!);

        ulong dstDateBits = ReadCreationDateBits(aceDstBytes);
        CompactResult result = DatabaseCompactor.Compact(
            srcBytes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceDstBytes, result.Image!, D);
        // Zero findings on f_*_Att, f_*_Tags, LogicalRows, BTree, or Allocation across all 4 tables;
        // every column's PhysicalNumber, VariableIndex, FixedOffset, LVAL map, and index column ref matches ACE 16.
        // (Only pre-existing Memo sort=0/0/0 on Notes and dynamic MSysComplexTypeVH_* page-ID in MSysComplexColumns differ.)
        Assert.DoesNotContain(verdict.Findings, static f => f.View != StructuralView.CatalogAndSchema);
        Assert.DoesNotContain(verdict.Findings, static f => f.Path.Contains("_Att", StringComparison.Ordinal) || f.Path.Contains("_Tags", StringComparison.Ordinal));
        Assert.DoesNotContain(verdict.Findings, static f => f.Code == "SchemaIndexMismatch");

        // Verify exact column layout parity (PhysicalNumber, VariableIndex, FixedOffset, Flags, ExtendedFlags, LVAL maps)
        // against ACE 16's compacted output on all 4 tables (f_*_Att, f_*_Tags, f_*_VersionHistory_*, TCx).
        foreach (InspectedTable aceTable in verdict.OracleReport!.UserTables)
        {
            InspectedTable ourTable = verdict.CandidateReport!.UserTables.Single(t => t.Entry.Name == aceTable.Entry.Name);
            Assert.Equal(aceTable.Definition.Columns.Count, ourTable.Definition.Columns.Count);
            for (int c = 0; c < aceTable.Definition.Columns.Count; c++)
            {
                ColumnDescriptor oc = aceTable.Definition.Columns[c];
                ColumnDescriptor cc = ourTable.Definition.Columns[c];
                Assert.Equal(oc.Name, cc.Name);
                Assert.Equal(oc.PhysicalNumber, cc.PhysicalNumber);
                Assert.Equal(oc.VariableIndex, cc.VariableIndex);
                Assert.Equal(oc.ColumnId, cc.ColumnId);
                Assert.Equal(oc.Flags, cc.Flags);
                Assert.Equal(oc.ExtendedFlags, cc.ExtendedFlags);
                Assert.Equal(oc.IsFixed, cc.IsFixed);
                Assert.Equal(oc.FixedOffset, cc.FixedOffset);
                Assert.Equal(oc.Length, cc.Length);
            }
            Assert.Equal(
                aceTable.Definition.LongValueMaps.Select(static m => m.PhysicalNumber),
                ourTable.Definition.LongValueMaps.Select(static m => m.PhysicalNumber));
        }

        // Verify exact Attachment flat table (f_*_Att) renumbered columns, LVAL maps, and indexes.
        InspectedTable attFlat = verdict.CandidateReport!.UserTables.Single(static t => t.Entry.Name.EndsWith("_Att", StringComparison.Ordinal));
        Assert.Equal(8, attFlat.Definition.Columns.Count);
        AssertColumn(attFlat.Definition.Columns[0], 0, 0, 0x02, 0x08, false, 0); // _Att
        AssertColumn(attFlat.Definition.Columns[1], 1, 1, 0x02, 0x10, false, 0); // FileData
        AssertColumn(attFlat.Definition.Columns[2], 2, 2, 0x03, 0x10, true, 0);  // FileFlags
        AssertColumn(attFlat.Definition.Columns[3], 3, 2, 0x02, 0x10, false, 0); // FileName
        AssertColumn(attFlat.Definition.Columns[4], 4, 3, 0x03, 0x10, true, 4);  // FileTimeStamp
        AssertColumn(attFlat.Definition.Columns[5], 5, 3, 0x02, 0x10, false, 0); // FileType
        AssertColumn(attFlat.Definition.Columns[6], 6, 4, 0x02, 0x10, false, 0); // FileURL
        AssertColumn(attFlat.Definition.Columns[7], 7, 5, 0x06, 0x04, false, 0); // TCx_Att
        Assert.Equal([1, 6], attFlat.Definition.LongValueMaps.Select(static m => (int)m.PhysicalNumber));

        // Verify TCx host table with VersionHistory_* at ord=1 (renumbered phys=1, varIdx=0, fixOff=4).
        InspectedTable host = verdict.CandidateReport!.UserTables.Single(static t => t.Entry.Name == "TCx");
        AssertColumn(host.Definition.Columns[0], 0, 0, 0x07, 0x00, true, 0);  // Id
        AssertColumn(host.Definition.Columns[1], 1, 0, 0x07, 0x20, true, 4);  // VersionHistory_*
        AssertColumn(host.Definition.Columns[2], 2, 0, 0x02, 0x00, false, 0); // Title
        AssertColumn(host.Definition.Columns[3], 3, 1, 0x07, 0x00, true, 8);  // Att
        AssertColumn(host.Definition.Columns[4], 4, 1, 0x07, 0x00, true, 12); // Tags
        AssertColumn(host.Definition.Columns[5], 5, 1, 0x02, 0x00, false, 0); // Notes
        Assert.Equal([5], host.Definition.LongValueMaps.Select(static m => (int)m.PhysicalNumber));
    }

    [Fact]
    public void CompactDatabase_renumbers_synthetic_fixed_scalar_mvf_and_attachment_tables_cleanly()
    {
        // Build an ACCDB containing a fixed-scalar MVF (ComplexLong), a text MVF (ComplexText), and an Attachment
        // column, compact it, verify standalone 4-view integrity, exact renumbered f_* column layouts, and
        // idempotence across a second compaction.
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
                    [new NewField("ID", NewFieldType.Counter), new NewField("Label", NewFieldType.Text, Size: 20)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                FixedDateBits,
                FixedDateBits);
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        pages = create.ExtentPages;

        foreach (NewField f in new[]
        {
            new NewField("Nums", NewFieldType.ComplexLong),
            new NewField("Tags", NewFieldType.ComplexText, Size: 255),
            new NewField("Docs", NewFieldType.Attachment),
        })
        {
            SchemaOutcome add = new SchemaWriter(cache, D, CatalogBootstrap.Open(cache, D, pages, out _)!, pages, NewDatabaseRequest.GeneralLegacySort)
                .AddField(ws, new AddFieldRequest("T", f, SchemaRoute.Dao), FixedDateBits);
            Assert.True(add.Succeeded, add.Refused?.NotWritten ?? add.Accepted.Detail);
            pages = add.ExtentPages;
        }
        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }

        byte[] source = file.Snapshot();
        CompactResult compact1 = DatabaseCompactor.Compact(source, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.True(compact1.Succeeded, $"{compact1.FailureKind} {compact1.NotModelledTag} {compact1.Detail}");

        NativeImageReport report1 = NativeImageInspector.VerifyStandalone(compact1.Image!, D);
        Assert.True(report1.IsValid, string.Join(" | ", report1.Findings.Select(static f => $"{f.Code}@{f.Path}: {f.Message}")));

        // Fixed-scalar MVF f_*_Nums: _Nums(var 0), T_Nums(var 1), Value(fixed off=0, varIdx=2).
        InspectedTable numsFlat = report1.UserTables.Single(static t => t.Entry.Name.EndsWith("_Nums", StringComparison.Ordinal));
        AssertColumn(numsFlat.Definition.Columns[0], 0, 0, 0x02, 0x08, false, 0);
        AssertColumn(numsFlat.Definition.Columns[1], 1, 1, 0x06, 0x04, false, 0);
        AssertColumn(numsFlat.Definition.Columns[2], 2, 2, 0x03, 0x00, true, 0);

        // Attachment f_*_Docs: mixed fixed+variable+LVAL renumbered in ordinal order.
        InspectedTable docsFlat = report1.UserTables.Single(static t => t.Entry.Name.EndsWith("_Docs", StringComparison.Ordinal));
        AssertColumn(docsFlat.Definition.Columns[0], 0, 0, 0x02, 0x08, false, 0);
        AssertColumn(docsFlat.Definition.Columns[1], 1, 1, 0x02, 0x10, false, 0);
        AssertColumn(docsFlat.Definition.Columns[2], 2, 2, 0x03, 0x10, true, 0);
        AssertColumn(docsFlat.Definition.Columns[3], 3, 2, 0x02, 0x10, false, 0);
        AssertColumn(docsFlat.Definition.Columns[4], 4, 3, 0x03, 0x10, true, 4);
        AssertColumn(docsFlat.Definition.Columns[5], 5, 3, 0x02, 0x10, false, 0);
        AssertColumn(docsFlat.Definition.Columns[6], 6, 4, 0x02, 0x10, false, 0);
        AssertColumn(docsFlat.Definition.Columns[7], 7, 5, 0x06, 0x04, false, 0);
        Assert.Equal([1, 6], docsFlat.Definition.LongValueMaps.Select(static m => (int)m.PhysicalNumber));

        // Second compaction is structurally identical.
        CompactResult compact2 = DatabaseCompactor.Compact(compact1.Image!, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.True(compact2.Succeeded, $"{compact2.FailureKind} {compact2.NotModelledTag} {compact2.Detail}");
        NativeImageVerdict idempotent = NativeImageComparison.Compare(compact1.Image!, compact2.Image!, D);
        Assert.Equal(ComparisonStatus.Matched, idempotent.Status);
        Assert.Empty(idempotent.Findings);
    }

    [Fact]
    public void AttachmentBlobCodec_EncodeFromFile_emits_78_5e_zlib_header_and_matches_recorded_uncompressed_bytes()
    {
        // Verify ZLib header 0x78 0x5E (FLEVEL=1) matching ACE 16 in
        // evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put (f910b433a2.a1) and
        // evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb (c83dc94e25.a1).
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w135-att-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string notePath = Path.Combine(tempDir, "note.txt");
            byte[] noteRaw = Encoding.ASCII.GetBytes("hello");
            File.WriteAllBytes(notePath, noteRaw);

            byte[] encoded = AttachmentBlobCodec.EncodeFromFile(notePath, out string fileName, out string fileType);
            Assert.Equal("note.txt", fileName);
            Assert.Equal("txt", fileType);
            Assert.True(encoded.Length >= 14);
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(0, 4)));
            Assert.Equal(25u, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(4, 4)));
            Assert.Equal((byte)0x78, encoded[8]);
            Assert.Equal((byte)0x5E, encoded[9]);

            Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(encoded, out byte[]? ourUncompressed, out string? fail));
            Assert.Null(fail);
            Assert.NotNull(ourUncompressed);
            Assert.Equal(noteRaw, AttachmentBlobCodec.ExtractRawPayload(encoded));

            // Compare our decoded uncompressed bytes against ACE 16's retained FileData in f910b433a2.a1 (loaded.a.b.pdf).
            EvidenceRecord r79 = EvidenceJson.Read<EvidenceRecord>(Path.Combine(
                RepoRoot(),
                @"evidence\r-q79-ready-gate\complex-child-delete-and-attachment-put\r-q79-ready-gate.complex-child-delete-and-attachment-put.f910b433a2.a1.json"));
            HandleEvent[] r79Reads = [.. r79.Capture!.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
            NativeImageReport r79Rep = NativeImageInspector.VerifyStandalone(Convert.FromHexString(r79Reads[^1].Bytes!), D);
            InspectedTable docs = r79Rep.UserTables.Single(static t => t.Entry.Name.EndsWith("_Docs", StringComparison.Ordinal));
            int fdIdx = docs.Definition.Columns.ToList().FindIndex(static c => c.Name == "FileData");
            int fnIdx = docs.Definition.Columns.ToList().FindIndex(static c => c.Name == "FileName");
            InspectedRow loadedRow = docs.Rows.Single(r => r.Values[fnIdx].Text == "loaded.a.b.pdf");
            byte[] aceFileData = loadedRow.Values[fdIdx].Bytes!;
            Assert.Equal((byte)0x78, aceFileData[8]);
            Assert.Equal((byte)0x5E, aceFileData[9]);

            Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(aceFileData, out byte[]? aceUncompressed, out _));
            Assert.Equal(aceUncompressed, ourUncompressed);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static (byte[] Src, byte[] Dst) LoadTwoImageReads(string relativePath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relativePath));
        Assert.NotNull(record.Capture);
        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.Equal(2, reads.Length);
        return (Convert.FromHexString(reads[0].Bytes!), Convert.FromHexString(reads[1].Bytes!));
    }

    private static ulong ReadCreationDateBits(byte[] image)
    {
        byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        return BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
    }

    private static void AssertColumn(
        ColumnDescriptor c,
        int expectedPhys,
        int expectedVarIdx,
        byte expectedFlags,
        byte expectedExt,
        bool expectedFixed,
        int expectedFixOff)
    {
        Assert.Equal(expectedPhys, c.PhysicalNumber);
        Assert.Equal(expectedVarIdx, c.VariableIndex);
        Assert.Equal(expectedFlags, c.Flags);
        Assert.Equal(expectedExt, c.ExtendedFlags);
        Assert.Equal(expectedFixed, c.IsFixed);
        Assert.Equal(expectedFixOff, c.FixedOffset);
    }

    private sealed class TestPublicationTarget(IPositionedFile file) : IPublicationTarget
    {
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
