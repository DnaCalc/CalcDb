using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Wave 73 follow-up tests for <see cref="DatabaseCompactor"/> guarding unrecorded
/// DESC and composite 0-byte <c>Binary</c> index keys as <see cref="CompactFailureKind.NotModelled"/>
/// while preserving recorded ASC single-column 0-byte <c>Binary</c> (<c>[0x7F]</c>,
/// <c>evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb</c> <c>39636e482a.a1</c> page 45).
/// </summary>
public sealed class Wave75CompactorEmptyBinaryTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void Compact_preserves_recorded_single_column_asc_empty_binary_index_from_39636e482a()
    {
        // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1, after-emptybin-dml-close):
        // TB has IX_B (B ASC) with 0-byte VARBINARY on row 4 encoded as [0x7F].
        byte[] srcBytes = ReadLabelSnapshot(
            Path.Combine("r-q74-lab-ready-gate", "empty-binary-ado-write-and-orderby-accdb"),
            "after-emptybin-dml-close");

        CompactResult res = DatabaseCompactor.Compact(srcBytes, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(res.Succeeded, $"{res.FailureKind} {res.NotModelledTag} {res.Detail}");
        Assert.NotNull(res.Image);

        using var mem = new MemoryDatabaseFile(res.Image!, D.PageSize);
        var cache = new PageCache(mem, 1, D.PageSize, 128);
        CatalogSnapshot? cat = CatalogBootstrap.Open(cache, D, (ulong)(res.Image!.Length / D.PageSize), out CatalogFailure? cf);
        Assert.Null(cf);
        CatalogEntry tbEntry = cat!.LocalTables(D).Single(e => e.Name == "TB");
        TableDefinition tb = DecodeTable(cache, (uint)tbEntry.Id);
        LogicalIndex ixB = tb.FindIndex("IX_B")!;
        PhysicalIndex physIxB = tb.PhysicalOf(ixB)!;

        // Inspect compacted leaf page entries of IX_B: [0x00], [0x00], [0x7F], [0x7F 01 02 ...], [0x7F 61 ...].
        byte[] leafPage = res.Image.AsSpan((int)physIxB.RootPage * D.PageSize, D.PageSize).ToArray();
        IndexPage? indexPage = IndexPages.Decode(leafPage, D, out string? pageFail);
        Assert.Null(pageFail);
        Assert.NotNull(indexPage);
        byte[][] entries = IndexPages.Entries(indexPage!);
        Assert.Equal(5, entries.Length);
        Assert.Equal(new byte[] { 0x00 }, entries[0][..^4]);
        Assert.Equal(new byte[] { 0x00 }, entries[1][..^4]);
        Assert.Equal(new byte[] { 0x7F }, entries[2][..^4]);
    }

    [Fact]
    public void Compact_refuses_desc_and_composite_empty_binary_index_keys_as_NotModelled()
    {
        // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1, after-emptybin-dml-close):
        // Mutate TB's TableDef IX_B descriptor to DESC single-column, composite ASC (B ASC, ID ASC), and
        // composite DESC (B DESC, ID ASC) and verify DatabaseCompactor refuses each as NotModelled (not Malformed).
        byte[] baseBytes = ReadLabelSnapshot(
            Path.Combine("r-q74-lab-ready-gate", "empty-binary-ado-write-and-orderby-accdb"),
            "after-emptybin-dml-close");

        // 1. Single-column DESC 0-byte Binary -> NotModelled.CompactEmptyBinaryIndexKey
        byte[] descBytes = MutateIxB(baseBytes, static (bPhys, _) => [new IndexColumn(bPhys, Ascending: false, Flags: 0x00)]);
        CompactResult descRes = DatabaseCompactor.Compact(descBytes, new CompactRequest(FileFormat.Ace2007), D);
        Assert.False(descRes.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, descRes.FailureKind);
        Assert.Equal("NotModelled.CompactEmptyBinaryIndexKey", descRes.NotModelledTag);

        // 2. Composite ASC (B ASC, ID ASC) 0-byte Binary -> NotModelled.CompactEmptyBinaryIndexKey
        byte[] compAscBytes = MutateIxB(baseBytes, static (bPhys, idPhys) => [new IndexColumn(bPhys, Ascending: true, Flags: 0x01), new IndexColumn(idPhys, Ascending: true, Flags: 0x01)]);
        CompactResult compAscRes = DatabaseCompactor.Compact(compAscBytes, new CompactRequest(FileFormat.Ace2007), D);
        Assert.False(compAscRes.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, compAscRes.FailureKind);
        Assert.Equal("NotModelled.CompactEmptyBinaryIndexKey", compAscRes.NotModelledTag);

        // 3. Composite DESC (B DESC, ID ASC) 0-byte Binary -> NotModelled.CompactEmptyBinaryIndexKey
        byte[] compDescBytes = MutateIxB(baseBytes, static (bPhys, idPhys) => [new IndexColumn(bPhys, Ascending: false, Flags: 0x00), new IndexColumn(idPhys, Ascending: true, Flags: 0x01)]);
        CompactResult compDescRes = DatabaseCompactor.Compact(compDescBytes, new CompactRequest(FileFormat.Ace2007), D);
        Assert.False(compDescRes.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, compDescRes.FailureKind);
        Assert.Equal("NotModelled.CompactEmptyBinaryIndexKey", compDescRes.NotModelledTag);
    }

    private static byte[] MutateIxB(byte[] sourceBytes, Func<int, int, IReadOnlyList<IndexColumn>> buildColumns)
    {
        byte[] copy = (byte[])sourceBytes.Clone();
        using var mem = new MemoryDatabaseFile(copy, D.PageSize);
        var cache = new PageCache(mem, 1, D.PageSize, 128);
        CatalogSnapshot? cat = CatalogBootstrap.Open(cache, D, (ulong)(copy.Length / D.PageSize), out CatalogFailure? cf);
        Assert.Null(cf);
        CatalogEntry tbEntry = cat!.LocalTables(D).Single(e => e.Name == "TB");
        TableDefinition tb = DecodeTable(cache, (uint)tbEntry.Id);
        int idPhys = tb.Columns.Single(c => c.Name == "ID").PhysicalNumber;
        int bPhys = tb.Columns.Single(c => c.Name == "B").PhysicalNumber;
        int ixBPhysNum = tb.FindIndex("IX_B")!.PhysicalNumber;

        TableDefSpec? baseSpec = TableDefEncoder.SpecOf(tb, out string? specFail);
        Assert.Null(specFail);
        Assert.NotNull(baseSpec);

        TableDefSpec mutated = baseSpec! with
        {
            PhysicalIndexes =
            [
                .. baseSpec.PhysicalIndexes.Select((p, idx) => idx == ixBPhysNum ? p with { Columns = buildColumns(bPhys, idPhys) } : p),
            ],
        };

        TableDefEncoder.Encode(copy.AsSpan((int)tb.FirstPage * D.PageSize, D.PageSize), mutated, D);
        return copy;
    }

    private static TableDefinition DecodeTable(PageCache cache, uint tdefPage)
    {
        TableDefSegmentView? view = TableDefSegmentView.Open(
            tdefPage,
            p =>
            {
                PinResult pr = cache.Pin(p);
                if (!pr.Succeeded)
                {
                    return null;
                }
                using PagePin pin = pr.Pin!;
                return pin.Bytes.ToArray();
            },
            D,
            64,
            out string? vf);
        Assert.Null(vf);
        TableDefinition? def = TableDefDecoder.Decode(view!, tdefPage, D, out string? df);
        Assert.Null(df);
        return def!;
    }

    private static byte[] ReadLabelSnapshot(string relativeFolder, string targetLabel)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", relativeFolder);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
        using var doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString();
            }
            else if (kind == "handle"
                && currentLabel == targetLabel
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Snapshot '{targetLabel}' not found in {recordPath}");
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CalcDb.slnx")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }
        return dir ?? throw new InvalidOperationException("Repository root not found");
    }
}
