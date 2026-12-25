using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage.Linux;

namespace CalcDb.Storage.Tests;

/// <summary>
/// End-to-end Linux native storage integration tests (W-03/positioned-native, II-03 §§2.4-2.5):
/// verifies real retained <c>.accdb</c> and Jet 4 <c>.mdb</c> catalog &amp; table reads through
/// <see cref="PosixFile"/> -> <see cref="FilePageSource"/> -> <see cref="PageCache"/> -> <see cref="CatalogBootstrap"/>
/// against <see cref="ImagePageSource"/>, plus <see cref="NativeProgramExecutor"/> persistence + <c>fsync</c> reopen.
/// </summary>
public sealed class LinuxIntegrationTests : IDisposable
{
    private const int PageSize = 4096;

    // Retained ACE-created fixtures from evidence/artifacts (probes/fixtures.json):
    // - T1Fixture: R-ORACLE-1 .accdb (486e67a3...)
    // - MdbCatalogFixture: r-cat-1-mdb-catalog.mdb Jet 4 .mdb (3bf69bb7...)
    private const string AccdbT1Fixture = "486e67a3af61f4fedf267d3345b50d0b3dc6e10db7dea76bc93a2aad8fc57b32";
    private const string MdbCatalogFixture = "3bf69bb7d2a529c8be3ca4cc705aec1924489790023b3ec58ee4ebf836c2810e";

    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w03-linux-int-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static byte[] LoadArtifactBytes(string sha256)
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return ArtifactStore.ForRepository(dir).ReadAll(sha256);
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static List<string> ReadCatalogSummary(PageCache cache, ulong pageCount)
    {
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, D, pageCount, out CatalogFailure? failure);
        Assert.True(catalog is not null, failure?.ToString());

        var summary = new List<string>();
        foreach (CatalogEntry entry in catalog.LocalTables(D).OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            TableDefSegmentView? view = TableDefSegmentView.Open(
                (uint)entry.Id,
                p => cache.Pin(p).Pin is { } pin ? Copy(pin) : null,
                D,
                8,
                out _);
            Assert.NotNull(view);
            TableDefinition? table = TableDefDecoder.Decode(view, (uint)entry.Id, D, out _);
            Assert.NotNull(table);
            string cols = string.Join(",", table.Columns.Select(c => $"{c.Name}:{c.TypeCode}"));
            summary.Add($"{entry.Name}({cols})");
        }
        return summary;
    }

    [LinuxOnlyTheory]
    [InlineData(AccdbT1Fixture, "t1.accdb")]
    [InlineData(MdbCatalogFixture, "catalog.mdb")]
    public void Retained_accdb_and_mdb_catalog_and_columns_via_PosixFile_match_ImagePageSource(string sha256, string fileName)
    {
        byte[] rawBytes = LoadArtifactBytes(sha256);
        string tempPath = Path.Combine(_dir, fileName);
        File.WriteAllBytes(tempPath, rawBytes);

        // Baseline: in-memory ImagePageSource.
        var imageSource = new ImagePageSource(rawBytes, D.PageSize);
        var imageCache = new PageCache(imageSource, fileIncarnation: 1, D.PageSize, 16);
        List<string> expected = ReadCatalogSummary(imageCache, imageSource.PageCount);
        Assert.NotEmpty(expected);
        Assert.Equal(0, imageCache.Counters.TotalPins);

        // Live Linux PosixFile -> FilePageSource -> PageCache -> CatalogBootstrap.
        PosixOpenResult open = PosixFile.Open(tempPath, PosixAdmission.SingleWriterShareRead);
        Assert.True(open.Succeeded, $"PosixFile.Open failed with errno {open.NativeError}");
        using PosixFile file = open.File!;
        ulong pages = file.GetExtent() / (ulong)D.PageSize;
        Assert.Equal(imageSource.PageCount, pages);

        var fileCache = new PageCache(
            new FilePageSource(file, (uint)D.PageSize, 0xFFFFFF, uint.MaxValue),
            file.Incarnation,
            D.PageSize,
            16);
        List<string> actual = ReadCatalogSummary(fileCache, pages);

        Assert.Equal(expected, actual);
        Assert.True(fileCache.Counters.Loads > 0);
        Assert.Equal(0, fileCache.Counters.TotalPins);
    }

    [LinuxOnlyFact]
    public void NativeProgramExecutor_writes_pages_with_Flush_through_PosixFile_and_reopens_byte_exact()
    {
        string dbPath = Path.Combine(_dir, "executor-persist.accdb");
        byte[] initial = new byte[2 * PageSize];
        for (int i = 0; i < initial.Length; i++)
        {
            initial[i] = (byte)(i * 17);
        }

        byte[] page1 = new byte[PageSize];
        byte[] page3 = new byte[PageSize];
        for (int i = 0; i < PageSize; i++)
        {
            page1[i] = (byte)(0xA0 ^ (i & 0xFF));
            page3[i] = (byte)(0x55 ^ (i & 0xFF));
        }

        PosixOpenResult created = PosixFile.CreateFresh(dbPath, PosixAdmission.Exclusive);
        Assert.True(created.Succeeded, $"CreateFresh failed with errno {created.NativeError}");
        using (PosixFile writer = created.File!)
        {
            TransferReceipt seed = writer.WriteAt(0, initial);
            Assert.Equal(TransferStatus.Complete, seed.Status);
            Assert.Equal((ulong)initial.Length, seed.ProvenPrefixBytes);

            var unit = new PreparedUnit(PageSize, [new PreparedRevision(0, 1, page1), new PreparedRevision(1, 3, page3)]);
            ProgramPolicy policy = ProgramPolicy.CrashOrderData with { FinalFlush = true };
            NativeProgram program = NativeProgram.Compile(unit, policy, writer.Incarnation, writer.GetExtent()).Program!;
            NativeOutcome outcome = NativeProgramExecutor.Run(program, writer);

            Assert.True(outcome.Completed, outcome.Cause);
            Assert.Equal(4UL * PageSize, writer.GetExtent());
            Assert.Single(program.Progress.CompletedFlushes);
            Assert.All(program.Progress.Capture, r => Assert.Equal(TransferStatus.Complete, r.Status));
            ProgramConservation.Settled(program);
        }

        // Reopen with a second PosixFile and verify every single written page byte-for-byte.
        PosixOpenResult reopened = PosixFile.Open(dbPath, PosixAdmission.ReaderOnly);
        Assert.True(reopened.Succeeded, $"Reopen failed with errno {reopened.NativeError}");
        using (PosixFile reader = reopened.File!)
        {
            Assert.Equal(4UL * PageSize, reader.GetExtent());

            byte[] readPage0 = new byte[PageSize];
            byte[] readPage1 = new byte[PageSize];
            byte[] readPage3 = new byte[PageSize];

            Assert.Equal(PageReadOutcome.FullPage, PageReads.ReadFullPage(reader, new ByteRange(0, PageSize), readPage0).Outcome);
            Assert.Equal(PageReadOutcome.FullPage, PageReads.ReadFullPage(reader, new ByteRange(PageSize, 2 * PageSize), readPage1).Outcome);
            Assert.Equal(PageReadOutcome.FullPage, PageReads.ReadFullPage(reader, new ByteRange(3 * PageSize, 4 * PageSize), readPage3).Outcome);

            Assert.Equal(initial[..PageSize], readPage0);
            Assert.Equal(page1, readPage1);
            Assert.Equal(page3, readPage3);
        }
    }

    private static ReadOnlyMemory<byte> Copy(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }
}
