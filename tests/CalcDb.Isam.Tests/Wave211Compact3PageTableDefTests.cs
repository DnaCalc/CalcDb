using System.Buffers.Binary;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 211 Track 2 (<c>M-03</c>, <c>R-REBUILD-1</c>, <c>RB-CLEAN</c>, <c>II-04</c>, <c>II-06</c>):
/// replays <c>evidence/r-ado-stream-record-adox/compact-3page-250col-tabledef-accdb/r-ado-stream-record-adox.compact-3page-250col-tabledef-accdb.ca6689ca40.a1.json</c>
/// (250-col <c>Wide250</c> with 2 dropped cols <c>C050</c>/<c>C150</c>, 3-page TableDef chain
/// <c>42-&gt;51-&gt;50</c> -&gt; <c>41-&gt;53-&gt;52</c>, 8,855 bytes, 248 live cols, 3 rows), verifying 0-finding
/// <see cref="NativeImageComparison"/> and <see cref="NativeImageInspector"/>, exact <c>ColumnId</c>/<c>OrdinalPosition</c>
/// preservation (<c>0, 1, 49, 51, 149, 151, 249</c>), and 3-row readback; plus honest
/// <c>NotModelled.CompactMultiPageTableDef</c> refusals for Jet 4 MDB / cross-format neighbors.
/// </summary>
public sealed class Wave211Compact3PageTableDefTests
{
    private const string RecordRelPath =
        "evidence/r-ado-stream-record-adox/compact-3page-250col-tabledef-accdb/r-ado-stream-record-adox.compact-3page-250col-tabledef-accdb.ca6689ca40.a1.json";

    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void CompactDatabase_3page_250col_wide250_matches_ca6689ca40_with_zero_findings()
    {
        (byte[] beforeCompact, byte[] aceAfterCompact) = LoadBeforeAndAfterReads(RecordRelPath);

        ulong dstDateBits = ReadCreationDateBits(aceAfterCompact);
        CompactResult result = DatabaseCompactor.Compact(
            beforeCompact,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        // 1. Structural image inspection: 0 problems.
        InspectionReport inspect = Inspector.Inspect(result.Image!, D);
        Assert.Equal(ProfileRefusal.None, inspect.Refusal);
        Assert.Empty(inspect.Problems);

        // 2. NativeImageComparison against ACE 16's exact after-compact image: 0 structural findings.
        NativeImageVerdict verdict = NativeImageComparison.Compare(aceAfterCompact, result.Image!, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched,
            $"Expected structural Match against ca6689ca40.a1 after-compact; got {verdict.Status} with {verdict.Findings.Count} finding(s): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
        Assert.Empty(verdict.Findings);

        // 3. Verify 3-page TableDef chain, 248 live columns, MaxColumns=248, VariableColumns=247, exact ColumnIds, and 3 rows.
        using var file = new MemoryDatabaseFile(result.Image!, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == "Wide250" && e.ParentId == cat.TablesContainer);
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin!.Bytes.ToArray(), D, 16, out _)!;
        TableDefinition wide = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;

        Assert.Equal(3, wide.Segments.Count);
        Assert.Equal(248, wide.Columns.Count);
        Assert.Equal(248, wide.MaxColumns);
        Assert.Equal(247, wide.VariableColumns);
        Assert.Equal(3u, wide.RowCount);
        Assert.DoesNotContain(wide.Columns, static c => c.Name is "C050" or "C150");

        // Boundary column names and preserved OrdinalPosition/ColumnId matching ca6689ca40.a1 calls 33..70.
        AssertBoundaryColumn(wide.Columns[0], "ID", phys: 0, colId: 0);
        AssertBoundaryColumn(wide.Columns[1], "C001", phys: 1, colId: 1);
        AssertBoundaryColumn(wide.Columns[49], "C049", phys: 49, colId: 49);
        AssertBoundaryColumn(wide.Columns[50], "C051", phys: 50, colId: 51);
        AssertBoundaryColumn(wide.Columns[148], "C149", phys: 148, colId: 149);
        AssertBoundaryColumn(wide.Columns[149], "C151", phys: 149, colId: 151);
        AssertBoundaryColumn(wide.Columns[247], "C249", phys: 247, colId: 249);

        // Verify 3-row readback matching ca6689ca40.a1 calls 99..180.
        ColumnDescriptor cId = wide.Columns[0];
        ColumnDescriptor c001 = wide.Columns[1];
        ColumnDescriptor c049 = wide.Columns[49];
        ColumnDescriptor c051 = wide.Columns[50];
        ColumnDescriptor c100 = wide.Columns.Single(static c => c.Name == "C100");
        ColumnDescriptor c149 = wide.Columns[148];
        ColumnDescriptor c151 = wide.Columns[149];
        ColumnDescriptor c249 = wide.Columns[247];

        var rows = new List<(int Id, string? C001, string? C049, string? C051, string? C100, string? C149, string? C151, string? C249)>();
        using TableCursor cursor = TableCursor.Open(cache, D, wide, file.PageCount, 1, out TraversalFailure? openFail)!;
        Assert.Null(openFail);
        Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
        while (!cursor.Eof)
        {
            rows.Add((
                (int)cursor.Read(cId).Value.Integer,
                ReadTextOrNull(cursor, c001),
                ReadTextOrNull(cursor, c049),
                ReadTextOrNull(cursor, c051),
                ReadTextOrNull(cursor, c100),
                ReadTextOrNull(cursor, c149),
                ReadTextOrNull(cursor, c151),
                ReadTextOrNull(cursor, c249)));
            if (cursor.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        rows.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        Assert.Equal(
        [
            (1, "r1-001", null, null, "r1-100", null, null, "r1-249"),
            (2, "r2-001", null, null, "r2-100", null, null, "r2-249"),
            (3, "r3-001", null, null, "r3-100", null, null, "r3-249"),
        ],
        rows);
    }

    [Fact]
    public void CompactDatabase_3page_tabledef_keeps_cross_format_and_jet4_mdb_honestly_refused()
    {
        (byte[] beforeCompact, _) = LoadBeforeAndAfterReads(RecordRelPath);

        // Cross-format ACCDB -> Jet 4 MDB on a 3-page TableDef stays refused.
        CompactResult accdbToMdb = DatabaseCompactor.Compact(
            beforeCompact,
            new CompactRequest(FileFormat.Jet4, CreationDateBits: FixedDateBits),
            D);
        Assert.False(accdbToMdb.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, accdbToMdb.FailureKind);
        Assert.Equal("NotModelled.CompactMultiPageTableDef", accdbToMdb.NotModelledTag);
    }

    private static void AssertBoundaryColumn(ColumnDescriptor col, string expectedName, int phys, int colId)
    {
        Assert.Equal(expectedName, col.Name);
        Assert.Equal(phys, col.PhysicalNumber);
        Assert.Equal(colId, col.ColumnId);
    }

    private static string? ReadTextOrNull(TableCursor cursor, ColumnDescriptor col)
    {
        FieldResult read = cursor.Read(col);
        Assert.True(read.Succeeded, read.Detail);
        return read.Value.Kind == NativeKind.Null ? null : read.Value.Text;
    }

    private static (byte[] Before, byte[] After) LoadBeforeAndAfterReads(string relativeRecordPath)
    {
        string root = FindRepoRoot();
        string fullPath = Path.Combine(root, relativeRecordPath.Replace('/', Path.DirectorySeparatorChar));
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(fullPath);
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

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing CalcDb.slnx.");
    }
}
