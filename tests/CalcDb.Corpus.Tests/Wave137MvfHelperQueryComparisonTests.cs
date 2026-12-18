using System.Buffers.Binary;
using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 137 Track 2 structural comparison tests for hidden internal MVF helper queries
/// (<c>Type = 5</c>, <c>Flags = 0x80020100</c>, <c>&lt;ParentQueryName&gt;_&lt;32HEX&gt;</c>;
/// <c>evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb</c>, <c>be9be34e8c.a1</c>):
/// verifies GUID-independent canonicalization for valid <c>0x80020100</c> helper queries while strictly catching
/// any discrepancy in helper <c>MSysQueries</c> rows, <c>Flags</c>, <c>MSysACEs</c>, or normal user query names.
/// </summary>
public sealed class Wave137MvfHelperQueryComparisonTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R81MvfRelPath =
        @"evidence\r-q81-ready-gate\mvf-join-on-value-and-helper-query-flags-accdb\r-q81-ready-gate.mvf-join-on-value-and-helper-query-flags-accdb.be9be34e8c.a1.json";

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Cannot locate CalcDb.slnx.");
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static byte[] Ord(int n)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, n);
        return b;
    }

    private static CreateQueryDefRequest BorrowOneRequest() => new(
        "qBorrowOne",
        QueryFamily.Select,
        [
            new QueryRow(default, 0, QueryAttributes.Start, null, 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.End, null, null, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Output, "Book.Title", 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Output, "Borrow.BRW_ID", 0, null, null, null, Ord(2)),
            new QueryRow(default, 0, QueryAttributes.Join, "Book.BK_ID = Borrow.Books.Value", 1, null, "Book", "Borrow", Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Book", null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Borrow", null, Ord(2)),
            new QueryRow(default, 0, QueryAttributes.OrderBy, "Borrow.BRW_ID", null, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.OrderBy, "Book.BK_ID", null, null, null, null, Ord(2)),
        ]);

    private static CreateQueryDefRequest BorrowTwoRequest() => new(
        "qBorrowTwo",
        QueryFamily.Select,
        [
            new QueryRow(default, 0, QueryAttributes.Start, null, 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.End, null, null, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Output, "Book.Title", 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Output, "Member.MName", 0, null, null, null, Ord(2)),
            new QueryRow(default, 0, QueryAttributes.Output, "Borrow.BRW_ID", 0, null, null, null, Ord(3)),
            new QueryRow(default, 0, QueryAttributes.Join, "Book.BK_ID = Borrow.Books.Value", 1, null, "Book", "Borrow", Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Join, "Member.M_ID = Borrow.Members.Value", 1, null, "Member", "Borrow", Ord(2)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Member", null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Book", null, Ord(2)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Borrow", null, Ord(3)),
            new QueryRow(default, 0, QueryAttributes.OrderBy, "Borrow.BRW_ID", null, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.OrderBy, "Book.BK_ID", null, null, null, null, Ord(2)),
            new QueryRow(default, 0, QueryAttributes.OrderBy, "Member.M_ID", null, null, null, null, Ord(3)),
        ]);

    private static CreateQueryDefRequest BorrowLeftRequest() => new(
        "qBorrowLeft",
        QueryFamily.Select,
        [
            new QueryRow(default, 0, QueryAttributes.Start, null, 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.End, null, null, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Output, "Borrow.BRW_ID", 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Output, "Book.Title", 0, null, null, null, Ord(2)),
            new QueryRow(default, 0, QueryAttributes.Join, "Borrow.Books.Value = Book.BK_ID", 2, null, "Borrow", "Book", Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Borrow", null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Book", null, Ord(2)),
            new QueryRow(default, 0, QueryAttributes.OrderBy, "Borrow.BRW_ID", null, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.OrderBy, "Book.BK_ID", null, null, null, null, Ord(2)),
        ]);

    private static CreateQueryDefRequest SimpleUserQueryRequest(string name) => new(
        name,
        QueryFamily.Select,
        [
            new QueryRow(default, 0, QueryAttributes.Start, null, 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.End, null, null, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Output, "Book.BK_ID", 0, null, null, null, Ord(1)),
            new QueryRow(default, 0, QueryAttributes.Source, null, null, null, "Book", null, Ord(1)),
        ]);

    private sealed class MemoryPublisher(MemoryDatabaseFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private static byte[] CreateQueriesFromP0(byte[] p0, params CreateQueryDefRequest[] requests)
    {
        using var file = new MemoryDatabaseFile(p0, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        using var workspace = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = new MemoryPublisher(file),
            Clock = static () => TimeSpan.Zero,
        };
        ulong extent = file.PageCount;
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 2, 21, 34));

        foreach (CreateQueryDefRequest req in requests)
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, extent, out CatalogFailure? cf, readProperties: true)
                ?? throw new InvalidOperationException($"CatalogBootstrap failed: {cf}");
            var writer = new SchemaWriter(cache, D, cat, extent, new TextSortOrder(TextSortOrder.GeneralIdentifier, 0, 1));
            SchemaOutcome outcome = writer.CreateQueryDef(workspace, req, ts, ts, out _);
            Assert.True(outcome.Succeeded, $"{req.Name}: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
            extent = Math.Max(extent, outcome.ExtentPages);
        }

        (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        Assert.Null(flushDetail);
        return file.Snapshot();
    }

    [Fact]
    public void Two_candidate_images_with_distinct_mvf_helper_guids_match_each_other_and_ace16_p1()
    {
        byte[] p0 = ReadHandle(R81MvfRelPath, "p0");
        byte[] p1 = ReadHandle(R81MvfRelPath, "p1");

        byte[] candA = CreateQueriesFromP0(p0, BorrowOneRequest(), BorrowTwoRequest(), BorrowLeftRequest());
        byte[] candB = CreateQueriesFromP0(p0, BorrowOneRequest(), BorrowTwoRequest(), BorrowLeftRequest());

        // Confirm the two candidate images actually generated distinct random 32-hex helper query names.
        NativeImageReport repA = NativeImageInspector.VerifyStandalone(candA);
        NativeImageReport repB = NativeImageInspector.VerifyStandalone(candB);
        Assert.Equal(6, repA.Queries.Count);
        Assert.Equal(6, repB.Queries.Count);
        string helperA = repA.Queries.Single(q => QueryCatalog.IsInternalMvfHelper(q.Entry) && q.Name.StartsWith("qBorrowOne_", StringComparison.Ordinal)).Name;
        string helperB = repB.Queries.Single(q => QueryCatalog.IsInternalMvfHelper(q.Entry) && q.Name.StartsWith("qBorrowOne_", StringComparison.Ordinal)).Name;
        Assert.NotEqual(helperA, helperB);

        // Both candidate images match each other AND ACE 16's p1 with 0 findings.
        NativeImageVerdict ab = NativeImageComparison.Compare(candA, candB);
        Assert.True(ab.Matched, string.Join("\n", ab.Findings.Select(f => $"{f.Code} {f.Path}: {f.Message}")));

        NativeImageVerdict p1A = NativeImageComparison.Compare(p1, candA);
        Assert.True(p1A.Matched, string.Join("\n", p1A.Findings.Select(f => $"{f.Code} {f.Path}: {f.Message}")));
    }

    [Fact]
    public void Strict_comparison_catches_tampered_helper_rows_flags_aces_and_never_canonicalizes_normal_user_queries()
    {
        byte[] p0 = ReadHandle(R81MvfRelPath, "p0");
        byte[] baseImg = CreateQueriesFromP0(p0, BorrowLeftRequest());

        NativeImageReport baseRep = NativeImageInspector.VerifyStandalone(baseImg, D);
        SavedQuery helper = baseRep.Queries.Single(q => QueryCatalog.IsInternalMvfHelper(q.Entry));

        // 1. Tamper helper query's MSysQueries Attribute 0x03 (DISTINCTROW Flag=8 -> Flag=2): must report SchemaQueryRowsMismatch.
        byte[] tamperedRows = (byte[])baseImg.Clone();
        {
            InspectedTable msysQueries = baseRep.SystemTables.Single(st => st.Entry.Name == "MSysQueries");
            ColumnDescriptor flagCol = msysQueries.Definition.Columns.Single(c => c.Name == "Flag");
            QueryRow optRow = helper.Role(QueryAttributes.Options).Single();
            int pageOff = (int)(optRow.Root.Page * (long)D.PageSize);
            SlotView slot = DataPages.CheckedSlot(tamperedRows.AsSpan(pageOff, D.PageSize), optRow.Root.Row, D, out _)!.Value;
            BinaryPrimitives.WriteInt16LittleEndian(tamperedRows.AsSpan(pageOff + slot.Start + D.Row.FixedBase + flagCol.FixedOffset, 2), 2);
        }
        NativeImageVerdict vRows = NativeImageComparison.Compare(baseImg, tamperedRows, D);
        Assert.Equal(ComparisonStatus.Mismatched, vRows.Status);
        Assert.Contains(vRows.Findings, static f => f.Code == "SchemaQueryRowsMismatch");

        // 2. Tamper helper query's MSysObjects.Flags (0x80020100 -> 0): must NOT be canonicalized.
        byte[] tamperedFlags = (byte[])baseImg.Clone();
        {
            InspectedTable msysObjects = baseRep.SystemTables.Single(st => st.Entry.Name == "MSysObjects");
            ColumnDescriptor flagsCol = msysObjects.Definition.Columns.Single(c => c.Name == "Flags");
            int pageOff = (int)(helper.Entry.Root.Page * (long)D.PageSize);
            SlotView slot = DataPages.CheckedSlot(tamperedFlags.AsSpan(pageOff, D.PageSize), helper.Entry.Root.Row, D, out _)!.Value;
            BinaryPrimitives.WriteInt32LittleEndian(tamperedFlags.AsSpan(pageOff + slot.Start + D.Row.FixedBase + flagsCol.FixedOffset, 4), 0);
        }
        NativeImageVerdict vFlags = NativeImageComparison.Compare(baseImg, tamperedFlags, D);
        Assert.Equal(ComparisonStatus.Mismatched, vFlags.Status);
        Assert.Contains(vFlags.Findings, static f => f.Code is "SchemaMissingQueryDef" or "SchemaQueryFlagsMismatch");

        // 3. Tamper one MSysACEs row ACM on the helper query: must report SchemaMissingAce / SchemaExtraAce.
        byte[] tamperedAce = (byte[])baseImg.Clone();
        {
            InspectedTable msysAces = baseRep.SystemTables.Single(st => st.Entry.Name == "MSysACEs");
            ColumnDescriptor acmCol = msysAces.Definition.Columns.Single(c => c.Name == "ACM");
            int objIdIdx = msysAces.Definition.Columns.ToList().FindIndex(c => c.Name == "ObjectId");
            InspectedRow aceRow = msysAces.Rows.First(r => r.Values[objIdIdx].Kind == NativeKind.Long && (int)r.Values[objIdIdx].Integer == helper.Entry.Id);
            int pageOff = (int)(aceRow.Root.Page * (long)D.PageSize);
            SlotView slot = DataPages.CheckedSlot(tamperedAce.AsSpan(pageOff, D.PageSize), aceRow.Root.Row, D, out _)!.Value;
            BinaryPrimitives.WriteInt32LittleEndian(tamperedAce.AsSpan(pageOff + slot.Start + D.Row.FixedBase + acmCol.FixedOffset, 4), 0x00000001);
        }
        NativeImageVerdict vAce = NativeImageComparison.Compare(baseImg, tamperedAce, D);
        Assert.Equal(ComparisonStatus.Mismatched, vAce.Status);
        Assert.Contains(vAce.Findings, static f => f.Code == "SchemaMissingAce");
        Assert.Contains(vAce.Findings, static f => f.Code == "SchemaExtraAce");

        // 4. Normal user queries (Flags = 0) with 32-hex suffixes are NEVER canonicalized.
        byte[] userA = CreateQueriesFromP0(p0, SimpleUserQueryRequest("qUser_0123456789ABCDEF0123456789ABCDEF"));
        byte[] userB = CreateQueriesFromP0(p0, SimpleUserQueryRequest("qUser_FEDCBA9876543210FEDCBA9876543210"));
        NativeImageVerdict vUser = NativeImageComparison.Compare(userA, userB, D);
        Assert.Equal(ComparisonStatus.Mismatched, vUser.Status);
        Assert.Contains(vUser.Findings, static f => f.Code == "SchemaMissingQueryDef");
        Assert.Contains(vUser.Findings, static f => f.Code == "SchemaExtraQueryDef");
    }
}
