using System.Security.Cryptography;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 98 Track 1 byte-for-byte replay tests for all 4 freshly sealed <c>r-q78-dao-inproc-ready-gate</c>
/// Catalog &amp; ISAM records (<c>R-COMPLEX-1</c>, <c>R-CALC-1</c>, <c>R-LINK-1</c>, <c>R-CURSOR-1</c>, <c>R-FMT-2</c>):
/// <list type="bullet">
///   <item><c>att-nonempty-3058-pages</c> (<c>fce50923ad.a1</c>) + <c>r-fix-cat-txn/att-file-failures-reacquired</c> call 100</item>
///   <item><c>link-clear-savepwd-pages</c> (<c>0509ce8de5.a1</c>) + <c>r-enc-link/link-credentials</c></item>
///   <item><c>cplx-calc-rename-pages</c> (<c>6ab1f9442f.a1</c>) + <c>r-cplx-rebuild/desc-rename-drop</c></item>
///   <item><c>index-null-sorts-after-dup-uxd-pages</c> (<c>a1f032bc49.a1</c>) + <c>r-q2-cursor-dao/index-null-sorts-after-duplicate</c> call 44</item>
/// </list>
/// </summary>
public sealed class Wave98Q78CatalogIsamBytesTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void Rule3_AttachmentNonEmpty3058_MatchesKeptSnapshotBytesExactSha256()
    {
        // evidence/r-q78-dao-inproc-ready-gate/att-nonempty-3058-pages (fce50923ad.a1):
        // p2 = after-s1-close (9f4ab300eb35...), p5 = after-s2-close (c7f570e7b916...), p6 = after-s3-close (8419a3159d72...).
        string rec = Path.Combine("evidence", "r-q78-dao-inproc-ready-gate", "att-nonempty-3058-pages", "r-q78-dao-inproc-ready-gate.att-nonempty-3058-pages.fce50923ad.a1.json");
        byte[] afterS1Close = LoadKeptHandleBytes(rec, "p2");
        byte[] expectedS2Close = LoadKeptHandleBytes(rec, "p5");
        byte[] expectedS3Close = LoadKeptHandleBytes(rec, "p6");

        // Refused neighbour (Finding 1): AddNew + CancelUpdate without a recorded 3058 Update stays honestly refused
        // with NotModelled.Edit.CounterWrite and writes 0 bytes.
        using (var cancelHarness = new RawDbHarness(afterS1Close))
        {
            CatalogEntry attEntry = cancelHarness.Catalog.Entries.Single(o => o.Name.StartsWith("f_", StringComparison.Ordinal) && o.Name.EndsWith("_Att", StringComparison.Ordinal));
            TableDefinition attTable = cancelHarness.DecodeTable((uint)attEntry.Id);
            using var semantics = MutationSemantics.Compile(attEntry.Name, attTable, null, new NoRules(), D.IndexDescriptor);
            var ctx = new TableEditContext(semantics, new StoredUniqueProbe(cancelHarness.Cache, D, attTable, cancelHarness.PageCount), 1033, false, new TableFootprints(cancelHarness.Cache, D, attTable, cancelHarness.PageCount));
            using TableCursor cursor = TableCursor.Open(cancelHarness.Cache, D, attTable, cancelHarness.PageCount, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, cancelHarness.Workspace);

            Assert.True(frame.AddNew().Succeeded);
            EditOutcome cancel = frame.CancelUpdate();
            Assert.False(cancel.Succeeded);
            Assert.Equal(MutationOpen.CounterWrite, cancel.Open);
            Assert.Equal(afterS1Close, cancelHarness.Image.Snapshot());
        }

        // Session 2 (s2): AddNew on non-empty f_*_Att with parent complex ID _Att = 1 and Null FileName -> DAO 3058.
        byte[] workBytes = [.. afterS1Close];
        using (var harness = new RawDbHarness(workBytes))
        {
            CatalogEntry attEntry = harness.Catalog.Entries.Single(o => o.Name.StartsWith("f_", StringComparison.Ordinal) && o.Name.EndsWith("_Att", StringComparison.Ordinal));
            TableDefinition attTable = harness.DecodeTable((uint)attEntry.Id);
            using var semantics = MutationSemantics.Compile(attEntry.Name, attTable, null, new NoRules(), D.IndexDescriptor);
            var ctx = new TableEditContext(semantics, new StoredUniqueProbe(harness.Cache, D, attTable, harness.PageCount), 1033, false, new TableFootprints(harness.Cache, D, attTable, harness.PageCount));
            using TableCursor cursor = TableCursor.Open(harness.Cache, D, attTable, harness.PageCount, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, harness.Workspace);

            Assert.True(frame.AddNew().Succeeded);
            ColumnDescriptor fkCol = attTable.Columns.Single(c => c.Name == "_Att");
            Assert.True(frame.Assign(fkCol, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);

            UpdateOutcome outcome = frame.Update();
            Assert.False(outcome.Succeeded);
            Assert.Equal(MutationOpen.None, outcome.Open);
            Assert.Equal(MutationError.NullInIndex, outcome.Error?.Number);
            frame.CancelUpdate();

            // While open (before Close), 0 bytes changed on disk (matches after-s2-3058-open == after-s1-close):
            Assert.Equal(afterS1Close, harness.Image.Snapshot());

            // Close flushes page 0 +3586 (+2) and page 45 +0x14 (+1) & +0x43 (+1):
            (MutationOpen closeOpen, string? closeDetail) = harness.Workspace.PublishCloseCommit(harness.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            workBytes = harness.Image.Snapshot();
            Assert.Equal(Sha256Hex(expectedS2Close), Sha256Hex(workBytes));
            Assert.Equal(expectedS2Close, workBytes);
        }

        // Session 3 (s3): second failed AddNew+Update (3058) + Close matches p6 (8419a3159d72...) byte-for-byte:
        using (var harness = new RawDbHarness(workBytes))
        {
            CatalogEntry attEntry = harness.Catalog.Entries.Single(o => o.Name.StartsWith("f_", StringComparison.Ordinal) && o.Name.EndsWith("_Att", StringComparison.Ordinal));
            TableDefinition attTable = harness.DecodeTable((uint)attEntry.Id);
            using var semantics = MutationSemantics.Compile(attEntry.Name, attTable, null, new NoRules(), D.IndexDescriptor);
            var ctx = new TableEditContext(semantics, new StoredUniqueProbe(harness.Cache, D, attTable, harness.PageCount), 1033, false, new TableFootprints(harness.Cache, D, attTable, harness.PageCount));
            using TableCursor cursor = TableCursor.Open(harness.Cache, D, attTable, harness.PageCount, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, harness.Workspace);

            Assert.True(frame.AddNew().Succeeded);
            ColumnDescriptor fkCol = attTable.Columns.Single(c => c.Name == "_Att");
            Assert.True(frame.Assign(fkCol, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);

            UpdateOutcome outcome = frame.Update();
            Assert.False(outcome.Succeeded);
            Assert.Equal(MutationError.NullInIndex, outcome.Error?.Number);
            frame.CancelUpdate();

            (MutationOpen closeOpen, string? closeDetail) = harness.Workspace.PublishCloseCommit(harness.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            byte[] afterS3 = harness.Image.Snapshot();
            Assert.Equal(Sha256Hex(expectedS3Close), Sha256Hex(afterS3));
            Assert.Equal(expectedS3Close, afterS3);
        }
    }

    [Fact]
    public void Rule4_LinkedTableClearSavePwd_MatchesKeptPage17BytesAndKeepsConnectUntouched()
    {
        // evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1):
        // p2 = after-attr0-open (077321577605...), p3 = after-attr0-close (e6a9d7539475...).
        string rec = Path.Combine("evidence", "r-q78-dao-inproc-ready-gate", "link-clear-savepwd-pages", "r-q78-dao-inproc-ready-gate.link-clear-savepwd-pages.0509ce8de5.a1.json");
        byte[] beforeAttr0 = LoadKeptHandleBytes(rec, "p2");
        byte[] expectedAfterClose = LoadKeptHandleBytes(rec, "p3");

        // Extract ACE's exact DateUpdate bits for LKP from p3 so page 17 compares byte-for-byte:
        ulong aceDateUpdateBits;
        using (var expHarness = new RawDbHarness(expectedAfterClose))
        {
            CatalogEntry expLkp = expHarness.Catalog.Entries.Single(o => o.Name == "LKP");
            Assert.Equal(0, expLkp.Flags);
            Assert.Equal("MS Access;PWD=secret1;", expLkp.Connect);
            aceDateUpdateBits = expLkp.DateUpdateBits!.Value;
        }

        using var harness = new RawDbHarness(beforeAttr0);
        CatalogEntry lkpBefore = harness.Catalog.Entries.Single(o => o.Name == "LKP");
        Assert.Equal(0x00200000, lkpBefore.Flags);
        Assert.Equal("MS Access;PWD=secret1;", lkpBefore.Connect);

        SchemaWriter writer = harness.OpenSchemaWriter();
        SchemaOutcome outcome = writer.SetTableAttributes(
            harness.Workspace,
            new SetTableAttributesRequest("LKP", 0, SchemaRoute.Dao),
            aceDateUpdateBits);
        Assert.True(outcome.Succeeded, outcome.ToString());
        Assert.False(outcome.PublishedAny);

        // 0 bytes written while open (matches after-attr0-open):
        Assert.Equal(beforeAttr0, harness.Image.Snapshot());

        // Close flushes MSysObjects page 17 + page 0 +3586:
        (MutationOpen closeOpen, string? closeDetail) = harness.Workspace.PublishCloseCommit(harness.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        byte[] afterClose = harness.Image.Snapshot();
        // Only pages 0 (+3586 commit counter +1 in isolated session) and 17 changed, and page 17 matches p3 byte-for-byte!
        Assert.Equal([0, 17], DiffPages(beforeAttr0, afterClose));
        Assert.Equal((byte)(beforeAttr0[3586] + 1), afterClose[3586]);
        Assert.Equal(
            expectedAfterClose.AsSpan(17 * 4096, 4096).ToArray(),
            afterClose.AsSpan(17 * 4096, 4096).ToArray());

        // Reload catalog and verify Flags cleared to 0 while Connect stays intact:
        using var reloaded = new RawDbHarness(afterClose);
        CatalogEntry lkpAfter = reloaded.Catalog.Entries.Single(o => o.Name == "LKP");
        Assert.Equal(0, lkpAfter.Flags);
        Assert.Equal("MS Access;PWD=secret1;", lkpAfter.Connect);

        // Refused neighbours: Attributes = 0 on local table L, or linked table LK without Connect, stay refused.
        SchemaOutcome localZero = reloaded.OpenSchemaWriter().SetTableAttributes(
            reloaded.Workspace,
            new SetTableAttributesRequest("L", 0, SchemaRoute.Dao),
            aceDateUpdateBits);
        Assert.False(localZero.Succeeded);
        Assert.NotNull(localZero.Refused);

        SchemaOutcome lkZero = reloaded.OpenSchemaWriter().SetTableAttributes(
            reloaded.Workspace,
            new SetTableAttributesRequest("LK", 0, SchemaRoute.Dao),
            aceDateUpdateBits);
        Assert.False(lkZero.Succeeded);
        Assert.NotNull(lkZero.Refused);
    }

    [Fact]
    public void Rule5_ComplexFieldRenameAndComplexCalcTableRename_MatchKeptQ78Pages()
    {
        // evidence/r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1):
        // p0 = before-rename-close, p1 = after-field-rename-close, p2 = after-table-rename-open == p3.
        string rec = Path.Combine("evidence", "r-q78-dao-inproc-ready-gate", "cplx-calc-rename-pages", "r-q78-dao-inproc-ready-gate.cplx-calc-rename-pages.6ab1f9442f.a1.json");
        byte[] p0 = LoadKeptHandleBytes(rec, "p0");
        byte[] p1 = LoadKeptHandleBytes(rec, "p1");
        byte[] p2 = LoadKeptHandleBytes(rec, "p2");

        ulong fieldRenameDateBits;
        using (var h1 = new RawDbHarness(p1))
        {
            fieldRenameDateBits = h1.Catalog.Entries.Single(o => o.Name == "T").DateUpdateBits!.Value;
        }
        ulong tableRenameDateBits;
        using (var h2 = new RawDbHarness(p2))
        {
            tableRenameDateBits = h2.Catalog.Entries.Single(o => o.Name == "T2").DateUpdateBits!.Value;
        }

        // Step 1: Rename complex column T.Tags -> Tags2 (p0 -> p1)
        byte[] afterFieldRename;
        using (var h = new RawDbHarness(p0))
        {
            // Refused neighbours: renaming calculated column CalcCol or base column Name on complex table stays refused.
            SchemaOutcome calcRename = h.OpenSchemaWriter().RenameColumn(
                h.Workspace,
                new RenameColumnRequest("T", "CalcCol", "CalcCol2", SchemaRoute.Dao),
                fieldRenameDateBits);
            Assert.False(calcRename.Succeeded);
            Assert.NotNull(calcRename.Refused);

            SchemaOutcome baseOnComplex = h.OpenSchemaWriter().RenameColumn(
                h.Workspace,
                new RenameColumnRequest("T", "Name", "Name2", SchemaRoute.Dao),
                fieldRenameDateBits);
            Assert.False(baseOnComplex.Succeeded);
            Assert.NotNull(baseOnComplex.Refused);

            SchemaOutcome colRes = h.OpenSchemaWriter().RenameColumn(
                h.Workspace,
                new RenameColumnRequest("T", "Tags", "Tags2", SchemaRoute.Dao),
                fieldRenameDateBits);
            Assert.True(colRes.Succeeded, colRes.ToString());
            afterFieldRename = h.Image.Snapshot();
        }

        // Verify ONLY pages 0, 17, 42, 50 changed and ALL 4 pages match ACE p1 byte-for-byte (exact image SHA-256)!
        List<int> fieldChangedPages = DiffPages(p0, afterFieldRename);
        Assert.Equal([0, 17, 42, 50], fieldChangedPages);
        Assert.Equal(p1.AsSpan(0, 4096).ToArray(), afterFieldRename.AsSpan(0, 4096).ToArray());
        Assert.Equal(p1.AsSpan(17 * 4096, 4096).ToArray(), afterFieldRename.AsSpan(17 * 4096, 4096).ToArray());
        Assert.Equal(p1.AsSpan(42 * 4096, 4096).ToArray(), afterFieldRename.AsSpan(42 * 4096, 4096).ToArray());
        Assert.Equal(p1.AsSpan(50 * 4096, 4096).ToArray(), afterFieldRename.AsSpan(50 * 4096, 4096).ToArray());
        Assert.Equal(Sha256Hex(p1), Sha256Hex(afterFieldRename));

        // Verify MSysComplexColumns row now has ColumnName = "Tags2" and f_*_Tags table name untouched:
        using (var hCheck1 = new RawDbHarness(afterFieldRename))
        {
            IReadOnlyList<SystemRow>? ccRows = SystemTables.Read(
                hCheck1.Cache, D, hCheck1.Catalog, hCheck1.PageCount,
                "MSysComplexColumns",
                [("ConceptualTableID", NativeTypes.Long), ("ColumnName", NativeTypes.Text)],
                out string? ccFail);
            Assert.Null(ccFail);
            Assert.Contains(ccRows!, r => r.Values[1].Text == "Tags2");
            Assert.DoesNotContain(ccRows!, r => r.Values[1].Text == "Tags");
            Assert.Contains(hCheck1.Catalog.Entries, o => o.Name.StartsWith("f_", StringComparison.Ordinal) && o.Name.EndsWith("_Tags", StringComparison.Ordinal));
        }

        // Step 2: Rename TableDef T -> T2 (p1 -> p2)
        byte[] afterTableRename;
        using (var h = new RawDbHarness(p1))
        {
            SchemaOutcome tblRes = h.OpenSchemaWriter().RenameTable(
                h.Workspace,
                new RenameTableRequest("T", "T2", SchemaRoute.Dao),
                tableRenameDateBits);
            Assert.True(tblRes.Succeeded, tblRes.ToString());
            afterTableRename = h.Image.Snapshot();
        }

        // Verify ONLY pages 0, 7 (ParentIdName index), 17 (MSysObjects) changed and ALL 3 match ACE p2 byte-for-byte!
        // TDEF (page 42), MSysComplexColumns (page 50), CalcCol.Expression, and f_* child tables stay 100% untouched!
        List<int> tableChangedPages = DiffPages(p1, afterTableRename);
        Assert.Equal([0, 7, 17], tableChangedPages);
        Assert.Equal(p2.AsSpan(0, 4096).ToArray(), afterTableRename.AsSpan(0, 4096).ToArray());
        Assert.Equal(p2.AsSpan(7 * 4096, 4096).ToArray(), afterTableRename.AsSpan(7 * 4096, 4096).ToArray());
        Assert.Equal(p2.AsSpan(17 * 4096, 4096).ToArray(), afterTableRename.AsSpan(17 * 4096, 4096).ToArray());
        Assert.Equal(Sha256Hex(p2), Sha256Hex(afterTableRename));

        using (var hCheck2 = new RawDbHarness(afterTableRename))
        {
            Assert.Contains(hCheck2.Catalog.Entries, o => o.Name == "T2" && o.Id == 42);
            Assert.DoesNotContain(hCheck2.Catalog.Entries, o => o.Name == "T");
        }
    }

    [Fact]
    public void Rule6_IndexNullSortsAfterDupUxD_MatchesAllFiveKeptSnapshotsExactSha256()
    {
        // evidence/r-q78-dao-inproc-ready-gate/index-null-sorts-after-dup-uxd-pages (a1f032bc49.a1):
        // UxA (3058) -> UxB (3058) -> UxC (3022) -> UxD (3058) -> Close on r-q2-cursor-dao-main.accdb (1473d5a4c263).
        string rec = Path.Combine("evidence", "r-q78-dao-inproc-ready-gate", "index-null-sorts-after-dup-uxd-pages", "r-q78-dao-inproc-ready-gate.index-null-sorts-after-dup-uxd-pages.a1f032bc49.a1.json");
        byte[] p0 = LoadKeptHandleBytes(rec, "p0");
        byte[] expectedUxa = LoadKeptHandleBytes(rec, "p1");
        byte[] expectedUxb = LoadKeptHandleBytes(rec, "p2");
        byte[] expectedUxc = LoadKeptHandleBytes(rec, "p3");
        byte[] expectedUxd = LoadKeptHandleBytes(rec, "p4");
        byte[] expectedClose = LoadKeptHandleBytes(rec, "p5");

        using var h = new RawDbHarness(p0);
        ulong dateBits = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc));

        SchemaOutcome uxa = h.OpenSchemaWriter().CreateIndex(
            h.Workspace,
            new CreateIndexRequest("IbA", new NewIndex("UxA", ["A", "B"], PrimaryKey: false, Unique: true, DisallowNull: true), SchemaRoute.Sql),
            dateBits);
        Assert.Equal(3058, uxa.Refused?.Error);
        Assert.Equal(Sha256Hex(expectedUxa), Sha256Hex(h.Image.Snapshot()));

        SchemaOutcome uxb = h.OpenSchemaWriter().CreateIndex(
            h.Workspace,
            new CreateIndexRequest("IbB", new NewIndex("UxB", ["A", "B"], PrimaryKey: false, Unique: true, DisallowNull: true), SchemaRoute.Sql),
            dateBits);
        Assert.Equal(3058, uxb.Refused?.Error);
        Assert.Equal(Sha256Hex(expectedUxb), Sha256Hex(h.Image.Snapshot()));

        SchemaOutcome uxc = h.OpenSchemaWriter().CreateIndex(
            h.Workspace,
            new CreateIndexRequest("IbA", new NewIndex("UxC", ["A", "B"], PrimaryKey: false, Unique: true, DisallowNull: false), SchemaRoute.Sql),
            dateBits);
        Assert.Equal(3022, uxc.Refused?.Error);
        Assert.Equal(Sha256Hex(expectedUxc), Sha256Hex(h.Image.Snapshot()));

        SchemaOutcome uxd = h.OpenSchemaWriter().CreateIndex(
            h.Workspace,
            new CreateIndexRequest("IbA", new NewIndex("UxD", ["A", "B"], PrimaryKey: false, Unique: false, DisallowNull: true), SchemaRoute.Sql),
            dateBits);
        Assert.Equal(3058, uxd.Refused?.Error);
        Assert.Equal(Sha256Hex(expectedUxd), Sha256Hex(h.Image.Snapshot()));

        (MutationOpen closeOpen, string? closeDetail) = h.Workspace.PublishCloseCommit(h.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        Assert.Equal(Sha256Hex(expectedClose), Sha256Hex(h.Image.Snapshot()));
    }

    private sealed class RawDbHarness : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile Image { get; }
        public PageCache Cache { get; }
        public CatalogSnapshot Catalog { get; }
        public TextSortOrder SortOrder { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong PageCount => Image.PageCount;

        public RawDbHarness(byte[] fileBytes)
        {
            byte[] copy = [.. fileBytes];
            Image = new MemoryDatabaseFile(copy, D.PageSize);
            Cache = new PageCache(Image, Image.Incarnation, D.PageSize, 256);
            Catalog = CatalogBootstrap.Open(Cache, D, Image.PageCount, out CatalogFailure? fail, readProperties: true)
                ?? throw new InvalidOperationException($"CatalogBootstrap failed: {fail}");
            DatabaseHeader header = DatabaseHeader.Decode(copy.AsSpan(0, D.PageSize), D);
            SortOrder = header.SortOrder;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Scheduler = new CountingScheduler(),
                Clock = static () => TimeSpan.Zero,
            };
        }

        public TableDefinition DecodeTable(uint tdefPage)
        {
            TableDefSegmentView seg = TableDefSegmentView.Open(
                tdefPage,
                p => Cache.Pin(p).Pin is { } pin ? Copy(pin) : null,
                D,
                16,
                out string? segFail) ?? throw new InvalidOperationException($"TableDefSegmentView failed: {segFail}");
            return TableDefDecoder.Decode(seg, tdefPage, D, out string? decFail)
                ?? throw new InvalidOperationException($"TableDefDecoder failed: {decFail}");
        }

        private static byte[] Copy(PagePin pin)
        {
            using (pin)
            {
                return pin.Bytes.ToArray();
            }
        }

        public SchemaWriter OpenSchemaWriter() =>
            new(Cache, D, Catalog, PageCount, SortOrder, Workspace.OverlayOf(Cache));

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = ReferenceEquals(cache, Cache) ? null : "wrong cache";
            return failure is null ? Image : null;
        }

        public void Dispose()
        {
            Image.Dispose();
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
        throw new InvalidOperationException("Repository root not found");
    }

    private static byte[] LoadKeptHandleBytes(string relativeRecordPath, string handleName)
    {
        string path = Path.Combine(RepoRoot(), relativeRecordPath);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' not found in {relativeRecordPath}");
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static List<int> DiffPages(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        var pages = new List<int>();
        int count = a.Length / 4096;
        for (int p = 0; p < count; p++)
        {
            if (!a.AsSpan(p * 4096, 4096).SequenceEqual(b.AsSpan(p * 4096, 4096)))
            {
                pages.Add(p);
            }
        }
        return pages;
    }
}
