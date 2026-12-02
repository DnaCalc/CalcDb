using System.Buffers.Binary;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Exclusive-session replay tests for <c>evidence/r-q61-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>calc-excl-and-eval-errors-accdb</c> (<c>2cc45b2b5b.a1</c>): exclusive calculated column
/// <c>TableDefs.Append</c> (<c>CT</c>) and <c>3859</c> rollback at <c>badIndex == 0</c> (<c>calc-excl-bad0.accdb</c>,
/// <c>CDbad0b</c>) and <c>badIndex == 1</c> (<c>CDbad1</c>).</item>
/// <item><c>excl-guid-autoincr-3001-and-ddl-null-indexes-accdb</c> (<c>d4ec3b6579.a1</c>): exclusive
/// <c>dbGUID + dbAutoIncrField</c> <c>3001</c> rollback (<c>excl-guid-create.accdb</c>, <c>excl-guid-reopen.accdb</c>)
/// and exclusive <c>CREATE UNIQUE INDEX</c> over multiple <c>NULL</c>s (<c>UX1</c>), duplicate non-null <c>3022</c>
/// (<c>UX_Dup</c>), and <c>WITH PRIMARY</c> / <c>WITH DISALLOW NULL</c> <c>3058</c> over <c>NULL</c> (<c>IX_X2</c>, <c>IX4</c>).</item>
/// </list>
/// </summary>
public sealed class ExclusiveCatalogR61ReplayTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string CalcExclEmptySha = "9bb279721d290765a64d5c81e40a95e5c3481849d35bf4681de2783b2c11827c";
    private const string CalcExclBad0AceSha = "b0b154aa947eb8519260b40cf6399ebf83d0f0e2e2c304ac67041281931cfc8a";
    private const string CalcExclCtCloseAceSha = "4cab90b0633aa0463518d3d174f3c1a42060a0a79ca1c2ba94afab0ebd4700ce";
    private const string CalcExclCdBad1AceSha = "331c0d75065e4e2dfee4b341991f5c7c310c1fc308de4b0b5d9b07f8ac55d753";
    private const string CalcExclCdBad0bAceSha = "80006ee6a6d672e3f464049532bcb57eb150a8d81e84fb38a6f43ad5d743190e";

    private const string ExclGuidEmptySha = "d6e278d2cf205589a84ddf71e8088adef17cbf95049fdc6f6924acae26539455";
    private const string ExclGuidCreateAceSha = "11518d634f337a1fc12811582cb3f2b3de2a58df9da56bde269d02f0a27f8e7d";
    private const string ExclGuidReopenAceSha = "7f411027d4025a9da1f584aeaae371372dd03e1d340607e16d93e7a8197c74ad";

    private const string ExclNullSetupSha = "e820b006f5034e149d5b9fd7923068ed7ba32a59d06cc28eb5ed19e4ee1acbde";
    private const string ExclNullUx1AndDup3022AceSha = "4d8d74e3b6d9406bf508bc05c70d17831a7d87c0cdb87599a55c7c7e3afd0334";
    private const string ExclNullPrimary3058AceSha = "70b17f41a1e36de65edf29ec66557141e7eb5c8e9e70543e00076094f9b31040";
    private const string ExclNullDisallow3058AceSha = "9b9d201e8d5d2d5fb510e931df88ce54b5886c9581e605ff820a535356fa9414";

    private static ExpressionRuleBinder MakeBinder() => new(new ExpressionContext(
        7177,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.Query));

    private sealed class ExclusiveSession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public ExclusiveSession(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public bool IsExclusiveSession(PageCache cache) => true;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public SchemaWriter Writer()
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Math.Max(Pages, Cache.KnownExtentPages), out CatalogFailure? fail, readProperties: false)!;
            Assert.Null(fail);
            using PagePin p0 = Cache.Pin(0).Pin!;
            return new SchemaWriter(Cache, D, cat, Pages, DatabaseHeader.Decode(p0.Bytes, D).SortOrder);
        }

        public SchemaOutcome CreateTable(CreateTableRequest request, ulong created, ulong updated)
        {
            SchemaOutcome outcome = Writer().CreateTable(Workspace, request, created, updated);
            Pages = Math.Max(outcome.ExtentPages, Cache.KnownExtentPages);
            return outcome;
        }

        public SchemaOutcome CreateIndex(CreateIndexRequest request, ulong updated)
        {
            SchemaOutcome outcome = Writer().CreateIndex(Workspace, request, updated);
            Pages = Math.Max(outcome.ExtentPages, Cache.KnownExtentPages);
            return outcome;
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(Pages, Cache.KnownExtentPages);
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static (ushort Exclusive, ushort Shared) ReadCounters(byte[] image)
    {
        ReadOnlySpan<byte> page0 = image.AsSpan(0, D.PageSize);
        return ((ushort)D.Header.ExclusiveCommitCounter.Read(page0), (ushort)D.Header.CommitCounter.Read(page0));
    }

    private static HashSet<int> ChangedPages(byte[] before, byte[] after)
    {
        var changed = new HashSet<int>();
        int maxPages = Math.Max(before.Length, after.Length) / D.PageSize;
        for (int p = 0; p < maxPages; p++)
        {
            int off = p * D.PageSize;
            ReadOnlySpan<byte> a = off + D.PageSize <= before.Length ? before.AsSpan(off, D.PageSize) : [];
            ReadOnlySpan<byte> b = off + D.PageSize <= after.Length ? after.AsSpan(off, D.PageSize) : [];
            if (!a.SequenceEqual(b))
            {
                changed.Add(p);
            }
        }
        return changed;
    }

    private static Dictionary<string, byte[]> LoadRecordReadsBySha(string relativeRecordPath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(ReplayFixture.Root(), relativeRecordPath));
        Assert.NotNull(record.Capture);
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (HandleEvent e in record.Capture.Events.OfType<HandleEvent>())
        {
            if (e.Op == "read" && e.Bytes is { Length: > 0 } && e.BytesSha256 is { Length: > 0 })
            {
                map.TryAdd(e.BytesSha256, Convert.FromHexString(e.Bytes));
            }
        }
        return map;
    }

    private const string CalcExclRecordPath = @"evidence\r-q61-ready-gate\calc-excl-and-eval-errors-accdb\r-q61-ready-gate.calc-excl-and-eval-errors-accdb.2cc45b2b5b.a1.json";
    private const string ExclGuidNullRecordPath = @"evidence\r-q61-ready-gate\excl-guid-autoincr-3001-and-ddl-null-indexes-accdb\r-q61-ready-gate.excl-guid-autoincr-3001-and-ddl-null-indexes-accdb.d4ec3b6579.a1.json";

    [Fact]
    public void Exclusive_calculated_TableDefs_Append_3859_bad0_and_success_match_r_q61_2cc45b2b5b()
    {
        Dictionary<string, byte[]> reads = LoadRecordReadsBySha(CalcExclRecordPath);
        byte[] emptyExcl = reads[CalcExclEmptySha];
        byte[] aceBad0 = reads[CalcExclBad0AceSha];
        byte[] aceCtClose = reads[CalcExclCtCloseAceSha];
        byte[] aceCdBad1 = reads[CalcExclCdBad1AceSha];
        byte[] aceCdBad0b = reads[CalcExclCdBad0bAceSha];
        ExpressionRuleBinder binder = MakeBinder();

        // 1. badIndex == 0 on fresh exclusive database (calc-excl-bad0.accdb): 42p -> 44p, +2 exclusive commits (0x0101 -> 0x0103).
        using (var bad0Session = new ExclusiveSession(emptyExcl))
        {
            SchemaOutcome bad0 = bad0Session.CreateTable(
                new CreateTableRequest(
                    "CDbad0",
                    [
                        new NewField("C", NewFieldType.Text, Size: 255, Expression: "CStr(1)"),
                        new NewField("A", NewFieldType.Long),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                created: 0x40E6A2B93C4A6224UL,
                updated: 0x40E6A2B93C4A6224UL);
            Assert.False(bad0.Succeeded);
            Assert.Equal(3859, bad0.Refused?.Error);
            Assert.Contains("CStr(1)", bad0.Refused?.Message, StringComparison.Ordinal);
            bad0Session.Close();

            byte[] actualBad0 = bad0Session.File.Snapshot();
            Assert.Equal(aceBad0.Length, actualBad0.Length);
            Assert.Equal(ReadCounters(aceBad0), ReadCounters(actualBad0));
            Assert.Equal(ChangedPages(emptyExcl, aceBad0), ChangedPages(emptyExcl, actualBad0));
            Assert.DoesNotContain(CatalogBootstrap.Open(bad0Session.Cache, D, bad0Session.Pages, out _)!.LocalTables(D), t => t.Name == "CDbad0");
        }

        // 2. Exclusive CT append (calc-excl.accdb): 42p -> 45p, Page 1 [0x0FC5] == 0xE0, counter == 0x0114.
        byte[] afterCtBytes;
        using (var ctSession = new ExclusiveSession(emptyExcl))
        {
            SchemaOutcome created = ctSession.CreateTable(
                new CreateTableRequest(
                    "CT",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("A", NewFieldType.Long),
                        new NewField("B", NewFieldType.Text, Size: 20),
                        new NewField("C", NewFieldType.Text, Size: 255, Expression: "[B] & '-' & [A]"),
                        new NewField("D", NewFieldType.Long, Expression: "[A] * 1000"),
                        new NewField("E", NewFieldType.Decimal, Expression: "[A] * 100000000000000"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                created: 0x40E6A2B93C4A6224UL,
                updated: 0x40E6A2B93C4A6224UL);
            Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
            ctSession.Close();

            afterCtBytes = ctSession.File.Snapshot();
            Assert.Equal(aceCtClose.Length, afterCtBytes.Length);
            Assert.Equal(ReadCounters(aceCtClose), ReadCounters(afterCtBytes));
            Assert.Equal(aceCtClose[D.PageSize + 0x0FC5], afterCtBytes[D.PageSize + 0x0FC5]);
            Assert.Contains(CatalogBootstrap.Open(ctSession.Cache, D, ctSession.Pages, out _)!.LocalTables(D), t => t.Name == "CT");
        }

        // 3. Reopen exclusive and append CDbad1 (badIndex == 1): 45p -> 47p, +3 exclusive commits (0x0114 -> 0x0117).
        byte[] afterCdBad1Bytes;
        using (var bad1Session = new ExclusiveSession(afterCtBytes))
        {
            SchemaOutcome bad1 = bad1Session.CreateTable(
                new CreateTableRequest(
                    "CDbad1",
                    [
                        new NewField("A", NewFieldType.Long),
                        new NewField("C", NewFieldType.Text, Size: 255, Expression: "CStr([A])"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                created: 0x40E6A2B93C4A6224UL,
                updated: 0x40E6A2B93C4A6224UL);
            Assert.False(bad1.Succeeded);
            Assert.Equal(3859, bad1.Refused?.Error);
            bad1Session.Close();

            afterCdBad1Bytes = bad1Session.File.Snapshot();
            Assert.Equal(aceCdBad1.Length, afterCdBad1Bytes.Length);
            Assert.Equal(ReadCounters(aceCdBad1), ReadCounters(afterCdBad1Bytes));
            Assert.Equal(ChangedPages(aceCtClose, aceCdBad1), ChangedPages(afterCtBytes, afterCdBad1Bytes));
            Assert.DoesNotContain(CatalogBootstrap.Open(bad1Session.Cache, D, bad1Session.Pages, out _)!.LocalTables(D), t => t.Name == "CDbad1");
        }

        // 4. Reopen exclusive and append CDbad0b (badIndex == 0): stays 47p, +2 exclusive commits (0x0117 -> 0x0119).
        using (var bad0bSession = new ExclusiveSession(afterCdBad1Bytes))
        {
            SchemaOutcome bad0b = bad0bSession.CreateTable(
                new CreateTableRequest(
                    "CDbad0b",
                    [
                        new NewField("C", NewFieldType.Text, Size: 255, Expression: "CStr(1)"),
                        new NewField("A", NewFieldType.Long),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                created: 0x40E6A2B93C4A6224UL,
                updated: 0x40E6A2B93C4A6224UL);
            Assert.False(bad0b.Succeeded);
            Assert.Equal(3859, bad0b.Refused?.Error);
            bad0bSession.Close();

            byte[] actualBad0b = bad0bSession.File.Snapshot();
            Assert.Equal(aceCdBad0b.Length, actualBad0b.Length);
            Assert.Equal(ReadCounters(aceCdBad0b), ReadCounters(actualBad0b));
            Assert.Equal(ChangedPages(aceCdBad1, aceCdBad0b), ChangedPages(afterCdBad1Bytes, actualBad0b));
            Assert.DoesNotContain(CatalogBootstrap.Open(bad0bSession.Cache, D, bad0bSession.Pages, out _)!.LocalTables(D), t => t.Name == "CDbad0b");
        }
    }

    [Fact]
    public void Exclusive_guid_autoincr_3001_rollback_matches_r_q61_d4ec3b6579()
    {
        Dictionary<string, byte[]> reads = LoadRecordReadsBySha(ExclGuidNullRecordPath);
        byte[] emptyExcl = reads[ExclGuidEmptySha];
        byte[] aceCreate = reads[ExclGuidCreateAceSha];
        byte[] aceReopen = reads[ExclGuidReopenAceSha];

        // Both freshly-created exclusive DB (128) and reopened exclusive DB produce identical 3001 rollback:
        // 42p -> 44p, exclusive counter 0x0101 -> 0x0104 (+3: table + drop + close), Page 1 [0x0FC5] == 0xFC.
        using var session = new ExclusiveSession(emptyExcl);
        SchemaOutcome outcome = session.CreateTable(
            new CreateTableRequest(
                "AG",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("G", NewFieldType.Guid, AutoIncr: true),
                ],
                SchemaRoute.Dao),
            created: 0x40E6A2B93C4A6224UL,
            updated: 0x40E6A2B93C4A6224UL);

        Assert.False(outcome.Succeeded);
        Assert.Equal(3001, outcome.Refused?.Error);
        session.Close();

        byte[] actual = session.File.Snapshot();
        Assert.Equal(aceReopen.Length, actual.Length);
        Assert.Equal(ReadCounters(aceCreate), ReadCounters(actual));
        Assert.Equal(ReadCounters(aceReopen), ReadCounters(actual));
        Assert.Equal(aceReopen[D.PageSize + 0x0FC5], actual[D.PageSize + 0x0FC5]);
        Assert.Equal(ChangedPages(emptyExcl, aceReopen), ChangedPages(emptyExcl, actual));
        Assert.DoesNotContain(CatalogBootstrap.Open(session.Cache, D, session.Pages, out _)!.LocalTables(D), t => t.Name == "AG");
    }

    [Fact]
    public void Exclusive_ddl_null_unique_3022_and_primary_disallow_null_3058_match_r_q61_d4ec3b6579()
    {
        Dictionary<string, byte[]> reads = LoadRecordReadsBySha(ExclGuidNullRecordPath);
        byte[] setup = reads[ExclNullSetupSha];
        byte[] aceUx1AndDup = reads[ExclNullUx1AndDup3022AceSha];
        byte[] acePrimary = reads[ExclNullPrimary3058AceSha];
        byte[] aceDisallow = reads[ExclNullDisallow3058AceSha];

        byte[] afterUx1;
        using (var s1 = new ExclusiveSession(setup))
        {
            // CREATE UNIQUE INDEX UX1 ON X (K): multiple NULLs + single '' succeeds.
            SchemaOutcome ux1 = s1.CreateIndex(
                new CreateIndexRequest("X", new NewIndex("UX1", ["K"], PrimaryKey: false, Unique: true), SchemaRoute.Sql),
                updated: 0x40E6A2B93C4A6224UL);
            Assert.True(ux1.Succeeded, $"{ux1.Refused} {ux1.Accepted}");

            // CREATE UNIQUE INDEX UX_Dup ON X_Dup (K): two '' fails 3022 with 0 extra commits (prior global-map activity).
            SchemaOutcome uxDup = s1.CreateIndex(
                new CreateIndexRequest("X_Dup", new NewIndex("UX_Dup", ["K"], PrimaryKey: false, Unique: true), SchemaRoute.Sql),
                updated: 0x40E6A2B93C4A6224UL);
            Assert.False(uxDup.Succeeded);
            Assert.Equal(3022, uxDup.Refused?.Error);
            s1.Close();

            afterUx1 = s1.File.Snapshot();
            Assert.Equal(aceUx1AndDup.Length, afterUx1.Length);
            Assert.Equal(ReadCounters(aceUx1AndDup), ReadCounters(afterUx1));
            Assert.Equal(ChangedPages(setup, aceUx1AndDup), ChangedPages(setup, afterUx1));
        }

        byte[] afterPrimary;
        using (var s2 = new ExclusiveSession(afterUx1))
        {
            // CREATE INDEX IX_X2 ON X2 (K) WITH PRIMARY over NULL: fails 3058, changed: [0] (+2 exclusive commits).
            SchemaOutcome primary = s2.CreateIndex(
                new CreateIndexRequest("X2", new NewIndex("IX_X2", ["K"], PrimaryKey: true), SchemaRoute.Sql),
                updated: 0x40E6A2B93C4A6224UL);
            Assert.False(primary.Succeeded);
            Assert.Equal(3058, primary.Refused?.Error);
            s2.Close();

            afterPrimary = s2.File.Snapshot();
            Assert.Equal(acePrimary.Length, afterPrimary.Length);
            Assert.Equal(ReadCounters(acePrimary), ReadCounters(afterPrimary));
            Assert.Equal(ChangedPages(aceUx1AndDup, acePrimary), ChangedPages(afterUx1, afterPrimary));
        }

        using (var s3 = new ExclusiveSession(afterPrimary))
        {
            // CREATE INDEX IX4 ON X (K) WITH DISALLOW NULL over NULL: fails 3058, changed: [0] (+2 exclusive commits).
            SchemaOutcome disallow = s3.CreateIndex(
                new CreateIndexRequest("X", new NewIndex("IX4", ["K"], PrimaryKey: false, Unique: false, DisallowNull: true), SchemaRoute.Sql),
                updated: 0x40E6A2B93C4A6224UL);
            Assert.False(disallow.Succeeded);
            Assert.Equal(3058, disallow.Refused?.Error);
            s3.Close();

            byte[] afterDisallow = s3.File.Snapshot();
            Assert.Equal(aceDisallow.Length, afterDisallow.Length);
            Assert.Equal(ReadCounters(aceDisallow), ReadCounters(afterDisallow));
            Assert.Equal(ChangedPages(acePrimary, aceDisallow), ChangedPages(afterPrimary, afterDisallow));
        }
    }
}
