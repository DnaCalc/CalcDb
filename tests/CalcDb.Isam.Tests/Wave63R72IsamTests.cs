using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Track 1 ISAM cursor polish tests backed by <c>evidence/r-q72-polish-ready-gate/percent-position-partial-and-pages-accdb/r-q72-q3.a1.json</c>.
/// </summary>
public sealed class Wave63R72IsamTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static string FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new DirectoryNotFoundException("CalcDb.slnx not found above AppContext.BaseDirectory");
    }

    private static byte[] ReadQ3Handle(string handle)
    {
        string folder = Path.Combine(FindRepoRoot(), "evidence", "r-q72-polish-ready-gate", "percent-position-partial-and-pages-accdb");
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement bytes))
            {
                return Convert.FromHexString(bytes.GetString()!);
            }
        }
        throw new InvalidOperationException($"r-q72-q3: no {handle} read in record");
    }

    private static TableDefinition OpenTableDef(PageCache cache, ulong pages, string tableName)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == tableName);
        TableDefSegmentView? stream = TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? pin.Bytes.ToArray() : null, D, 16, out string? sFail);
        Assert.Null(sFail);
        TableDefinition? def = TableDefDecoder.Decode(stream!, (uint)entry.Id, D, out string? dFail);
        Assert.Null(dFail);
        return def!;
    }

    [Fact]
    public void R_q72_q3_percent_position_big_and_m_match_ace_values()
    {
        // 1. r-q72-q3 Big (r-q2-cursor-dao-main.accdb, 114 owned pages, 2048 rows): 49 / 50 / 51 / 100%.
        byte[] p0a = ReadQ3Handle("p0a");
        using (var file = new MemoryDatabaseFile(p0a, D.PageSize))
        using (var ws = new TransactionCoordinator(new LockerId(1)))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
            TableDefinition bigDef = OpenTableDef(cache, file.PageCount, "Big");
            ColumnDescriptor idCol = bigDef.Columns.Single(c => c.Name == "ID");
            var src = new PageSource(cache, ws);

            using TableCursor bigCur = TableCursor.Open(src, D, bigDef, file.PageCount, file.Incarnation, out TraversalFailure? curFail)!;
            Assert.Null(curFail);

            foreach ((float assign, int expectedId, float expectedPct) in new (float, int, float)[]
            {
                (49f, 962, 47.709553f),
                (50f, 991, 49.122807f),
                (51f, 1010, 50.048733f),
                (100f, 2048, 99.93734f),
            })
            {
                Assert.Null(bigCur.SetPercentPosition(assign));
                float? actualPct = bigCur.PercentPosition(out CursorFailure? pctFail);
                Assert.Null(pctFail);
                Assert.NotNull(actualPct);
                Assert.Equal(expectedPct, actualPct.Value, precision: 4);
                using RowView? rv = RowResolver.Resolve(src, D, bigCur.CurrentRow!.Value, out TraversalFailure? rvFail);
                Assert.Null(rvFail);
                Assert.True(rv.HasValue);
                Assert.Equal(expectedId, FieldDecoder.Read(rv!.Value, bigDef, idCol, src, D).Integer);
            }
        }

        // 2. r-q72-q3 M (r-cursor-1-pages.accdb, 28 owned pages, empty page 0):
        //    Exact row & PercentPosition matches: 3.5/3.6 -> 3.5714285 (ID=101), 7.2 -> 4.017857 (ID=102);
        //    Owned-page landing matches for 42.8 (owned page 10), 46.4 (owned page 11), 46.5 (owned page 12) while
        //    unrecorded multi-page slot wrap offsets at M 7.0/7.1, 42.8, 46.4, 46.5 remain documented open approximations
        //    on StoragePercentLanding.Approximate; bounds: -1 -> OutOfRange, 101 -> valid, 103.6 -> OutOfRange.
        byte[] p0b = ReadQ3Handle("p0b");
        using (var file = new MemoryDatabaseFile(p0b, D.PageSize))
        using (var ws = new TransactionCoordinator(new LockerId(2)))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
            TableDefinition mDef = OpenTableDef(cache, file.PageCount, "M");
            ColumnDescriptor idCol = mDef.Columns.Single(c => c.Name == "ID");
            var src = new PageSource(cache, ws);

            using TableCursor mCur = TableCursor.Open(src, D, mDef, file.PageCount, file.Incarnation, out TraversalFailure? curFail)!;
            Assert.Null(curFail);

            foreach ((float assign, int expectedId, float expectedPct) in new (float, int, float)[]
            {
                (3.5f, 101, 3.5714285f),
                (3.6f, 101, 3.5714285f),
                (7.2f, 102, 4.017857f),
            })
            {
                Assert.Null(mCur.SetPercentPosition(assign));
                float? actualPct = mCur.PercentPosition(out CursorFailure? pctFail);
                Assert.Null(pctFail);
                Assert.NotNull(actualPct);
                Assert.Equal(expectedPct, actualPct.Value, precision: 4);
                using RowView? rv = RowResolver.Resolve(src, D, mCur.CurrentRow!.Value, out TraversalFailure? rvFail);
                Assert.Null(rvFail);
                Assert.True(rv.HasValue);
                Assert.Equal(expectedId, FieldDecoder.Read(rv!.Value, mDef, idCol, src, D).Integer);
            }

            foreach ((float assign, int expectedOwnedPage) in new (float, int)[]
            {
                (7.0f, 1),
                (7.1f, 1),
                (42.8f, 10),
                (46.4f, 11),
                (46.5f, 12),
            })
            {
                Assert.Null(mCur.SetPercentPosition(assign));
                float? actualPct = mCur.PercentPosition(out CursorFailure? pctFail);
                Assert.Null(pctFail);
                Assert.NotNull(actualPct);
                Assert.Equal(expectedOwnedPage, (int)Math.Floor(actualPct.Value * 28.0 / 100.0 + 1e-6));
            }

            Assert.Equal(CursorFailure.OutOfRange, mCur.SetPercentPosition(-1f));
            Assert.Null(mCur.SetPercentPosition(101f));
            Assert.Equal(CursorFailure.OutOfRange, mCur.SetPercentPosition(103.6f));
        }
    }
}
