using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 151 Track 1 ISAM byte-exact &amp; 0-finding <see cref="NativeImageComparison"/> replay of
/// <c>evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb</c> (<c>1f7121b281.a1</c>):
/// ADO <c>AddNew</c>/<c>Update</c> with <c>VT_DATE 0</c> into unindexed <c>T</c> and indexed <c>TI</c>
/// (<c>CREATE INDEX IX_D ON TI (D)</c>) stores the raw 42-byte <c>DBTIMESTAMP</c> payload and indexes it
/// with the standard 55-byte <c>DATETIME2</c> chunk-key encoder (page 49 <c>IX_D</c>, pages 50 &amp; 51).
/// </summary>
public sealed class Wave151IndexedDateTime2RawKeyTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void R_q87_indexed_ado_dt2_addnew_matches_after_ado_close_with_zero_findings_and_exact_pages()
    {
        // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1)
        Dictionary<string, byte[]> snaps = ReadLabelSnapshots(
            "r-q87-ready-gate",
            "dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb");
        byte[] afterSetup = snaps["after-setup"];
        byte[] afterAdoClose = snaps["after-ado-close"];

        using var session = new Session((byte[])afterSetup.Clone());
        session.InsertAdoDateZeroRow("T", 3);
        session.InsertAdoDateZeroRow("TI", 3);

        byte[] candidate = session.File.Snapshot();

        // 1. 0-finding 4-view NativeImageComparison parity on after-ado-close (II-15 §14).
        NativeImageVerdict verdict = NativeImageComparison.Compare(afterAdoClose, candidate, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"r-q87 after-ado-close: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));

        // 2. Exact byte-for-byte parity on every page 1..51 (including TI IX_D leaf page 49 and data pages 50 & 51).
        Assert.Equal(afterAdoClose.Length, candidate.Length);
        int pageCount = afterAdoClose.Length / D.PageSize;
        for (int p = 1; p < pageCount; p++)
        {
            ReadOnlySpan<byte> expectedPage = afterAdoClose.AsSpan(p * D.PageSize, D.PageSize);
            ReadOnlySpan<byte> actualPage = candidate.AsSpan(p * D.PageSize, D.PageSize);
            Assert.True(expectedPage.SequenceEqual(actualPage), $"Page {p} differed from ACE 16 after-ado-close");
        }

        // 3. Verify IX_D traversal order on TI: ID=2 (NULL), ID=1 (ASCII '2026-03-05...'), ID=3 (raw 42-byte DBTIMESTAMP).
        CatalogSnapshot catalog = CatalogBootstrap.Open(session.Cache, D, session.File.PageCount, out CatalogFailure? catFail, readProperties: true)!;
        Assert.Null(catFail);
        CatalogEntry tiEntry = catalog.LocalTables(D).First(e => string.Equals(e.Name, "TI", StringComparison.OrdinalIgnoreCase));
        TableDefinition tiDef = DecodeTable(session.Cache, (uint)tiEntry.Id);
        ColumnDescriptor colId = tiDef.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor colD = tiDef.Columns.Single(c => c.Name == "D");
        using TableCursor cur = TableCursor.Open(new PageSource(session.Cache), D, tiDef, session.File.PageCount, (ulong)tiEntry.Id, out TraversalFailure? openFail)!;
        Assert.Null(openFail);
        Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_D"));

        var rows = new List<(int Id, NativeKind Kind, byte[]? Bytes)>();
        while (!cur.Eof)
        {
            int id = (int)cur.Read(colId).Value.Integer;
            NativeValue dVal = cur.Read(colD).Value;
            rows.Add((id, dVal.Kind, dVal.Bytes));
            cur.MoveNext();
        }
        Assert.Equal(3, rows.Count);
        Assert.Equal((2, NativeKind.Null), (rows[0].Id, rows[0].Kind));
        Assert.Equal((1, NativeKind.ExtendedDateTime), (rows[1].Id, rows[1].Kind));
        Assert.True(ExtendedDateTimeCodec.TryDecode(rows[1].Bytes!, out ExtendedDateTimeValue d1));
        Assert.Equal("03/05/2026 13:45:01.1234567", d1.FormatDao());

        byte[] expectedRaw = new byte[42];
        new byte[] { 0x6B, 0x07, 0x0C, 0x00, 0x1E, 0x00 }.CopyTo(expectedRaw, 0);
        Assert.Equal((3, NativeKind.ExtendedDateTime), (rows[2].Id, rows[2].Kind));
        Assert.Equal(expectedRaw, rows[2].Bytes);
    }

    private sealed class Session : IPublicationTarget, IDisposable
    {
        public Session(byte[] image)
        {
            File = new MemoryDatabaseFile(image, D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 128);
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }

        public void InsertAdoDateZeroRow(string tableName, int idValue)
        {
            CatalogSnapshot catalog = CatalogBootstrap.Open(Cache, D, File.PageCount, out CatalogFailure? catFail, readProperties: true)!;
            Assert.Null(catFail);
            CatalogEntry entry = catalog.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
            TableDefinition def = DecodeTable(Cache, (uint)entry.Id);
            using var semantics = MutationSemantics.Compile(tableName, def, null, new NoRules(), D.IndexDescriptor);
            var context = new TableEditContext(semantics, new StoredUniqueProbe(Cache, D, def, File.PageCount), 1033, false, new TableFootprints(Cache, D, def, File.PageCount));
            using TableCursor cursor = TableCursor.Open(Cache, D, def, File.PageCount, (ulong)entry.Id, out TraversalFailure? openFail)!;
            Assert.Null(openFail);
            using var frame = new EditFrame(context, cursor, Workspace) { UseAdoOleDbDateTime2Timestamp = true };
            Assert.True(frame.AddNew().Succeeded);

            NativeVariant vId = new() { Vt = (ushort)VarType.I4, Int64 = (uint)idValue };
            NativeVariant vDate = new() { Vt = (ushort)VarType.Date, Double = 0.0 };
            Assert.True(frame.Assign(def.Columns.Single(c => c.Name == "ID"), vId).Succeeded);
            Assert.True(frame.Assign(def.Columns.Single(c => c.Name == "D"), vDate).Succeeded);
            UpdateOutcome commit = frame.Update();
            Assert.True(commit.Succeeded && commit.Change?.Physical is not null, commit.Error?.ToString() ?? commit.Change?.NotWritten ?? commit.Detail ?? commit.Open.ToString());
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string expression, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string expression, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string expression, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }
    }

    private static TableDefinition DecodeTable(PageCache cache, uint tablePage)
    {
        TableDefSegmentView view = TableDefSegmentView.Open(tablePage, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin is null ? null : (ReadOnlyMemory<byte>?)pin.Bytes.ToArray();
        }, D, 64, out _)!;
        return TableDefDecoder.Decode(view, tablePage, D, out _)!;
    }

    private static Dictionary<string, byte[]> ReadLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
