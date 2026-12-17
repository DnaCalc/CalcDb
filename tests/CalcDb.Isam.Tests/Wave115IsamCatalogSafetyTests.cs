using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 115 Track 1 regression tests covering:
/// <list type="bullet">
///   <item><c>BUG-CRB-054</c> (<c>W-04/cursor-algorithms</c>, <c>W-05/shared-write</c>, <c>II-03 §3</c>, <c>II-05 §7</c>,
///   <c>II-07 §11</c>, <c>II-09 §§21–24</c>, <c>R-CURSOR-1 CUR-POP</c>): non-finite <c>PercentPosition</c> guards,
///   <see cref="IndexNavigator"/> stale-ordinal &amp; <c>AtLeafFraction</c> guards, <see cref="UsageMaps"/> indirect bitmap
///   header &amp; duplicate/cyclic pointer validation, <see cref="SharedWriteCoordinator.PreparePublicationProgram"/> local
///   lock leak cleanup, and <see cref="ExternalCursorLifetime.InvokeWithRevalidation"/> stale <c>BoundSchemaGeneration</c> check.</item>
///   <item>CP31 <c>SchemaTableFlagsMismatch</c> (<c>R-COMPLEX-1</c>): ACE 16 <c>MSysObjects.Flags</c> (<c>0x800A0000</c> for
///   <c>f_*</c> flat tables and <c>0x80030000</c> for <c>MSysComplexType*</c> / <c>MSysComplexTypeVH_*</c>).</item>
///   <item><c>BUG-CRB-069</c> (<c>R-FMT-2 feff-*</c>, <c>R-REBUILD-1</c>, <c>II-04</c>, <c>II-06</c>, <c>II-14 §25</c>):
///   shared <see cref="FieldDecoder.AllowCompressedText"/> in compactor/repair preserving leading <c>U+FEFF</c> on uncompressed
///   <c>Text</c>/<c>Memo</c> and rejecting malformed text bytes, cross-table catalog link checks in <see cref="DamageClassifier"/>,
///   <see cref="DamageClassifier"/> orphan sub-page owner checks, and <see cref="ConservativeRepairer"/> positive allowlists &amp;
///   missing <c>MSysComplexColumns</c> complex-table suppression.</item>
///   <item><c>BUG-CRB-125</c> (<c>R-SORT-3</c>, <c>R-REBUILD-1</c>): compactor <c>ExtendedFlags</c> preservation and long accented
///   composite <c>Text(255)</c> / <c>MSysObjects.Name</c> key safety.</item>
/// </list>
/// </summary>
public sealed class Wave115IsamCatalogSafetyTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Unspecified);

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "CalcDb.slnx")))
        {
            dir = Path.GetDirectoryName(dir)!;
        }
        return dir;
    }

    private static byte[] LoadFrozenFixture(string name)
    {
        string root = FindRepoRoot();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "probes", "fixtures.json")));
        JsonElement entry = doc.RootElement.TryGetProperty("fixtures", out JsonElement group)
            ? group.GetProperty(name)
            : doc.RootElement.GetProperty(name);
        string sha = entry.GetProperty("sha256").GetString()!;
        string gzPath = Path.Combine(root, "evidence", "artifacts", sha + ".gz");
        using FileStream fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static TableDefinition DecodeTableDef(byte[] image, uint tdefPage)
    {
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out string? fail)!;
        Assert.Null(fail);
        return TableDefDecoder.Decode(seg, tdefPage, D, out string? decFail)!;
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private static byte[] EncodeInt32LE(int value)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, value);
        return b;
    }

    private static byte[] XorSid(ReadOnlySpan<byte> sid, ReadOnlySpan<byte> keystream)
    {
        byte[] result = sid.ToArray();
        for (int i = 0; i < result.Length && i < keystream.Length; i++)
        {
            result[i] ^= keystream[i];
        }
        return result;
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public MemorySession(byte[] startBytes)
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

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public SchemaWriter Writer()
        {
            Pages = Math.Max(Pages, Cache.KnownExtentPages);
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            Pages = Math.Max(Pages, Cache.KnownExtentPages);
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, page =>
            {
                using PagePin pin = Cache.Pin(page).Pin!;
                return pin.Bytes.ToArray();
            }, D, 16, out _)!;
            TableDefinition raw = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            MutationSemantics sem = MutationSemantics.Compile(name, raw, props, binder, D.IndexDescriptor);
            var footprints = new TableFootprints(Cache, D, raw, Pages);
            var probe = new StoredUniqueProbe(Cache, D, raw, Pages);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);
            return (raw, ctx, sem);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(File.PageCount, Cache.KnownExtentPages);
        }

        public byte[] Snapshot() => File.Snapshot();

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static byte[] BuildSimpleTableDb(int rowCount)
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong ts = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var s = new MemorySession(empty);
        SchemaOutcome create = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "Items",
                [new NewField("ID", NewFieldType.Long), new NewField("Name", NewFieldType.Text, Size: 40)],
                SchemaRoute.Sql,
                [new NewIndex("PK_Items", ["ID"], PrimaryKey: true)]),
            ts,
            ts);
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("Items");
        var cleanup = new List<OwnedVariant>();
        try
        {
            using (sem)
            using (var cursor = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
            {
                var frame = new EditFrame(ctx, cursor, s.Workspace);
                ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
                ColumnDescriptor nameCol = table.Columns.Single(c => c.Name == "Name");
                for (int i = 1; i <= rowCount; i++)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(idCol, I4(i)).Succeeded);
                    Assert.True(frame.Assign(nameCol, Bstr($"Row{i:D3}", cleanup)).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
            }
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
        s.Close();
        return s.Snapshot();
    }

    // -------------------------------------------------------------------------
    // Bundle 1: BUG-CRB-054
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_054_SetPercentPosition_and_StoragePercentLanding_reject_non_finite_without_mutating_state()
    {
        byte[] db = BuildSimpleTableDb(5);
        using var mem = new MemoryDatabaseFile(db, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out _, readProperties: false)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == "Items");
        TableDefinition table = DecodeTableDef(db, (uint)entry.Id);
        ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");

        // 1. Unindexed TableCursor + StoragePercentLanding.Approximate:
        using var tableCursor = TableCursor.Open(cache, D, table, mem.PageCount, 1, out _)!;
        Assert.Equal(MoveOutcome.Moved, tableCursor.MoveNext()); // ID=2
        Assert.Equal(MoveOutcome.Moved, tableCursor.MoveNext()); // ID=3
        Assert.Equal(3, tableCursor.Read("ID").Value.Integer);
        byte[] beforeBm = tableCursor.GetBookmark(out _)!;

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            Assert.Equal(CursorFailure.OutOfRange, tableCursor.SetPercentPosition(bad));
            Assert.Equal(beforeBm, tableCursor.GetBookmark(out _));
            Assert.Equal(3, tableCursor.Read("ID").Value.Integer);
        }

        // Direct StoragePercentLanding.Approximate guard:
        using ScanNavigator scanNav = ScanNavigator.Open(new PageSource(cache), D, table, mem.PageCount, out _)!;
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            RowId? hit = StoragePercentLanding.Approximate(scanNav, bad, out CursorFailure? refusal);
            Assert.Null(hit);
            Assert.Equal(CursorFailure.OutOfRange, refusal);
        }

        // 2. Indexed TableCursor:
        Assert.Equal(IndexRefusal.None, tableCursor.SetIndex("PK_Items"));
        Assert.Equal(MoveOutcome.Moved, tableCursor.MoveNext()); // ID=2
        Assert.Equal(2, tableCursor.Read("ID").Value.Integer);
        byte[] indexedBeforeBm = tableCursor.GetBookmark(out _)!;
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            Assert.Equal(CursorFailure.OutOfRange, tableCursor.SetPercentPosition(bad));
            Assert.Equal(indexedBeforeBm, tableCursor.GetBookmark(out _));
            Assert.Equal(2, tableCursor.Read("ID").Value.Integer);
        }

        // 3. PopulationCursor (Dynaset):
        using var popCursor = PopulationCursor.Open(cache, D, table, mem.PageCount, forwardOnly: false, out _)!;
        Assert.Equal(MoveOutcome.Moved, popCursor.MoveLast()); // populate all 5
        Assert.Equal(MoveOutcome.Moved, popCursor.MoveFirst());
        Assert.Equal(MoveOutcome.Moved, popCursor.MoveNext()); // ordinal 1 (ID=2)
        Assert.Equal(1, popCursor.Ordinal);
        Assert.Equal(2, popCursor.Read(idCol).Value.Integer);

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            Assert.Equal(CursorFailure.OutOfRange, popCursor.SetPercentPosition(bad));
            Assert.Equal(1, popCursor.Ordinal);
            Assert.Equal(2, popCursor.Read(idCol).Value.Integer);
        }

        // PopulationCursor at EOF still answers NoCurrentRecord before range check:
        Assert.Equal(MoveOutcome.Moved, popCursor.MoveLast());
        Assert.Equal(MoveOutcome.ReachedBoundary, popCursor.MoveNext());
        Assert.Equal(CursorFailure.NoCurrentRecord, popCursor.SetPercentPosition(float.NaN));
    }

    [Fact]
    public void BUG_CRB_054_IndexNavigator_stale_ordinals_interior_page_and_AtLeafFraction_infinity_clamp()
    {
        byte[] db = BuildSimpleTableDb(5);
        using var mem = new MemoryDatabaseFile(db, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out _, readProperties: false)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == "Items");
        TableDefinition table = DecodeTableDef(db, (uint)entry.Id);
        PhysicalIndex pk = table.PhysicalIndexes[0];

        var nav = new IndexNavigator(new PageSource(cache), D, pk, table.FirstPage);
        IndexPosition first = nav.First()!.Value;
        IndexPosition last = nav.Last()!.Value;
        byte[] firstKey = nav.KeyBytes(first)!;
        Assert.NotNull(firstKey);

        // Stale / out-of-range ordinals never throw IndexOutOfRangeException and reset LastFailure.
        IndexPosition negativeOrd = first with { Ordinal = -1 };
        IndexPosition pastEndOrd = first with { Ordinal = 999 };
        foreach (IndexPosition stale in new[] { negativeOrd, pastEndOrd })
        {
            Assert.False(nav.KeyMatches(stale, KeyBound.Low(firstKey)));
            Assert.Null(nav.LastFailure);
            Assert.Null(nav.CompareKey(stale, firstKey));
            Assert.Null(nav.LastFailure);
            Assert.Null(nav.KeyBytes(stale));
            Assert.Null(nav.LastFailure);
            Assert.False(nav.KeyEquals(stale, firstKey));
            Assert.Null(nav.LastFailure);

            // ExternalAnchorResumption.CaptureAnchor handles null KeyBytes cleanly.
            ExternalIndexAnchor? anchor = ExternalAnchorResumption.CaptureAnchor(
                nav, stale, new RowToken(1, 1, stale.Row), pk.Number, "PK_Items", 1, 1);
            Assert.Null(anchor);
        }

        // Extreme ordinals int.MaxValue / int.MinValue never wrap around in Next / Previous,
        // and Revalidate clears any prior LastFailure.
        Assert.Null(nav.Next(first with { Ordinal = int.MaxValue }));
        Assert.Null(nav.LastFailure);
        Assert.Null(nav.Previous(first with { Ordinal = int.MinValue }));
        Assert.Null(nav.LastFailure);

        // Trigger a LastFailure via invalid page, then verify Revalidate clears it on a fast-path hit.
        Assert.Null(nav.KeyBytes(first with { Leaf = 0 }));
        Assert.NotNull(nav.LastFailure);
        Assert.Equal(first, nav.Revalidate(first));
        Assert.Null(nav.LastFailure);

        // AtLeafFraction guards non-finite values and clamps large finite doubles >= 2^31 to last non-empty entry.
        Assert.Null(nav.AtLeafFraction(double.NaN));
        Assert.Null(nav.AtLeafFraction(double.PositiveInfinity));
        Assert.Null(nav.AtLeafFraction(double.NegativeInfinity));

        IndexPosition? clampedHigh = nav.AtLeafFraction(3_000_000_000.0); // >= 2^31 (previously wrapped to int.MinValue -> leaf 0)
        Assert.Equal(last, clampedHigh);
        Assert.Equal(last, nav.AtLeafFraction(double.MaxValue));

        IndexPosition? clampedLow = nav.AtLeafFraction(-1e20);
        Assert.Equal(first, clampedLow);
    }

    [Fact]
    public void BUG_CRB_054_UsageMaps_validates_indirect_bitmap_header_and_rejects_duplicate_or_self_pointers()
    {
        // Build a minimal 6-page database file:
        // Page 0: placeholder; Page 2: map declaration container; Page 3: valid 0x05/0x01 bitmap; Page 4: non-bitmap data page (0x01/0x01).
        byte[] image = new byte[6 * D.PageSize];

        // Page 3: valid indirect bitmap page (0x05 0x01 0x00 0x00) with bit for page 5 set.
        Span<byte> validBmp = image.AsSpan(3 * D.PageSize, D.PageSize);
        validBmp[0] = 0x05;
        validBmp[1] = 0x01;
        validBmp[D.Map.BitmapPageBodyOffset + (5 / 8)] = (byte)(1 << (5 % 8));

        // Page 4: ordinary data page (0x01 0x01), NOT a valid 0x05/0x01 bitmap page.
        DataPages.Initialize(image.AsSpan(4 * D.PageSize, D.PageSize), owner: 99, D);
        image[(4 * D.PageSize) + D.Map.BitmapPageBodyOffset] = 0xFF;

        // Page 2: map page holding 4 indirect declarations (type = 1):
        //   slot 0: valid -> [page 3]
        //   slot 1: invalid header -> [page 4]
        //   slot 2: duplicate pointer -> [page 3, page 3]
        //   slot 3: self-cyclic pointer -> [page 2]
        Span<byte> mapPage = image.AsSpan(2 * D.PageSize, D.PageSize);
        DataPages.Initialize(mapPage, owner: 0, D);
        static byte[] IndirectDecl(params uint[] ptrs)
        {
            byte[] decl = new byte[1 + (ptrs.Length * 4)];
            decl[0] = 1;
            for (int i = 0; i < ptrs.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(decl.AsSpan(1 + (i * 4), 4), ptrs[i]);
            }
            return decl;
        }
        Assert.True(DataPages.TryAppendRow(mapPage, IndirectDecl(3), D, out byte validSlot, out _));
        Assert.True(DataPages.TryAppendRow(mapPage, IndirectDecl(4), D, out byte badHeaderSlot, out _));
        Assert.True(DataPages.TryAppendRow(mapPage, IndirectDecl(3, 3), D, out byte dupSlot, out _));
        Assert.True(DataPages.TryAppendRow(mapPage, IndirectDecl(2), D, out byte cycleSlot, out _));

        using var mem = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 16);
        var src = new PageSource(cache);

        // Slot 0 (valid 0x05/0x01): succeeds in both Pages and ContainsPage.
        IReadOnlyList<uint>? okPages = UsageMaps.Pages(src, D, new RowLocator(2, validSlot), 6, out TraversalFailure? okFail);
        Assert.Null(okFail);
        Assert.Equal([5u], okPages);
        Assert.True(UsageMaps.ContainsPage(src, D, new RowLocator(2, validSlot), 5, out uint bmpUsed, out TraversalFailure? okContainsFail));
        Assert.Null(okContainsFail);
        Assert.Equal(3u, bmpUsed);

        // Slot 1 (non-bitmap 0x01/0x01 page): fails cleanly with TraversalFailure.
        Assert.Null(UsageMaps.Pages(src, D, new RowLocator(2, badHeaderSlot), 6, out TraversalFailure? hdrFail));
        Assert.NotNull(hdrFail);
        Assert.False(UsageMaps.ContainsPage(src, D, new RowLocator(2, badHeaderSlot), 0, out _, out TraversalFailure? hdrContainsFail));
        Assert.NotNull(hdrContainsFail);

        // Slot 2 (duplicate bitmap pointer): fails cleanly with TraversalFailure.
        Assert.Null(UsageMaps.Pages(src, D, new RowLocator(2, dupSlot), 6, out TraversalFailure? dupFail));
        Assert.NotNull(dupFail);
        Assert.False(UsageMaps.ContainsPage(src, D, new RowLocator(2, dupSlot), 5, out _, out TraversalFailure? dupContainsFail));
        Assert.NotNull(dupContainsFail);

        // Slot 3 (self-cyclic map page pointer): fails cleanly with TraversalFailure.
        Assert.Null(UsageMaps.Pages(src, D, new RowLocator(2, cycleSlot), 6, out TraversalFailure? cycFail));
        Assert.NotNull(cycFail);
        Assert.False(UsageMaps.ContainsPage(src, D, new RowLocator(2, cycleSlot), 5, out _, out TraversalFailure? cycContainsFail));
        Assert.NotNull(cycContainsFail);
    }

    [Fact]
    public void BUG_CRB_054_UsageMaps_ContainsPage_handles_more_than_16_indirect_bitmap_pages()
    {
        // Gate 4 Blocking #1 regression: VisitedSet in ContainsPage must spill past stackalloc[16]
        // (2 GiB Jet 4 / ACCDB databases need 17 indirect bitmap pages).
        const int bitmapCount = 17;
        int totalPages = 3 + bitmapCount; // page 0 placeholder, page 2 map container, pages 3..19 valid bitmaps
        byte[] image = new byte[totalPages * D.PageSize];
        uint[] ptrs = new uint[bitmapCount];
        long perBitmap = (long)(D.PageSize - D.Map.BitmapPageBodyOffset) * 8;
        uint targetPage = (uint)((16 * perBitmap) + 7); // page in the 17th bitmap block (block index 16)

        for (int i = 0; i < bitmapCount; i++)
        {
            uint bmpPage = (uint)(3 + i);
            ptrs[i] = bmpPage;
            Span<byte> bmp = image.AsSpan((int)bmpPage * D.PageSize, D.PageSize);
            bmp[0] = 0x05;
            bmp[1] = 0x01;
            if (i == 16)
            {
                bmp[D.Map.BitmapPageBodyOffset + (7 / 8)] = (byte)(1 << (7 % 8));
            }
        }

        byte[] decl = new byte[1 + (bitmapCount * 4)];
        decl[0] = 1;
        for (int i = 0; i < bitmapCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(decl.AsSpan(1 + (i * 4), 4), ptrs[i]);
        }
        Span<byte> mapPage = image.AsSpan(2 * D.PageSize, D.PageSize);
        DataPages.Initialize(mapPage, owner: 0, D);
        Assert.True(DataPages.TryAppendRow(mapPage, decl, D, out byte slot, out _));

        using var mem = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 32);
        var src = new PageSource(cache);

        Assert.True(UsageMaps.ContainsPage(src, D, new RowLocator(2, slot), targetPage, out uint bmpUsed, out TraversalFailure? fail), fail?.Predicate);
        Assert.Null(fail);
        Assert.Equal(19u, bmpUsed);
    }

    [Fact]
    public void BUG_CRB_054_SharedWriteCoordinator_releases_only_newly_acquired_local_claims_on_failure_and_replan()
    {
        byte[] image = new byte[20 * D.PageSize];
        DataPages.Initialize(image.AsSpan(17 * D.PageSize, D.PageSize), owner: 2, D);
        byte[] row0 = [0x01, 0x00, 0x07, 0x00, 0x00, 0x00, 0x01, 0x00, 0xFF];
        Assert.True(DataPages.TryAppendRow(image.AsSpan(17 * D.PageSize, D.PageSize), row0, D, out byte slot0, out _));
        SlotView sv0 = DataPages.CheckedSlot(image.AsSpan(17 * D.PageSize, D.PageSize), slot0, D, out _)!.Value;

        using var mem = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 32);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var lockerA = new LockerId(10);
        var lockerB = new LockerId(20);
        var preHeld = new LockResource(15, LockPurpose.DataPage);
        var newlyRequested = new LockResource(17, LockPurpose.DataPage);

        // LockerA already holds preHeld (page 15) BEFORE PreparePublicationProgram.
        Assert.True(localLocks.Acquire(lockerA, [preHeld], LockLifetime.Transaction, LockWaitPolicy.NoWait, new ThreadLockScheduler()).Granted);

        using PrivateOverlay overlayA = cache.CreateOverlay(lockerA);

        // Case 1: Failure in Step 5 (optimistic 3197 mismatch) must release newlyRequested (page 17) while preserving preHeld (page 15).
        byte[] staleOriginal = new byte[sv0.Length];
        staleOriginal[0] = 0xEE;
        PrepareProgramResult fail3197 = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 1,
            LockerId = lockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = new AcceptedSemanticReceipts(),
            ExistingHeldTransactionLocks = [preHeld],
            PreflightLocalClaims = [preHeld, newlyRequested],
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, slot0),
                    DataPage = 17,
                    OptimisticOriginal = new OptimisticOriginalState
                    {
                        RowRoot = new RowId(17, slot0),
                        RowOffset = sv0.Start,
                        OriginalRowBytes = staleOriginal,
                    },
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Failure, fail3197.Status);
        Assert.Equal(MutationError.WriteConflict, fail3197.Error?.Number);
        Assert.Equal(lockerA, localLocks.Holding(preHeld.Page)?.Holder);
        Assert.Null(localLocks.Holding(newlyRequested.Page)); // No leaked lock!
        // LockerB can immediately acquire page 17.
        Assert.True(localLocks.Acquire(lockerB, [newlyRequested], LockLifetime.Transaction, LockWaitPolicy.NoWait, new ThreadLockScheduler()).Granted);
        localLocks.Release(lockerB, [newlyRequested], LockLifetime.Transaction);

        // Case 2: Replan in Step 7 (LateClosureDiscovery) must also release newlyRequested (page 17) while preserving preHeld (page 15).
        PrepareProgramResult replan = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 2,
            LockerId = lockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = new AcceptedSemanticReceipts(),
            ExistingHeldTransactionLocks = [preHeld],
            PreflightLocalClaims = [preHeld, newlyRequested],
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, slot0),
                    DataPage = 17,
                },
            ],
            LateClosureDiscovery = _ => [new LateDiscoveredResource(new LockResource(18, LockPurpose.IndexLeaf), null, "late leaf")],
        });
        Assert.Equal(PrepareProgramStatus.ReplanPhysicalPreparation, replan.Status);
        Assert.Equal(lockerA, localLocks.Holding(preHeld.Page)?.Holder);
        Assert.Null(localLocks.Holding(newlyRequested.Page));
    }

    [Fact]
    public void BUG_CRB_054_ExternalCursorLifetime_InvokeWithRevalidation_detects_pre_existing_schema_advance()
    {
        var db = new ExternalDatabaseLifetime(100);
        ExternalCursorLifetime cursor = db.OpenCursor(new LockerId(1), ExternalCursorKind.Snapshot);

        var cert = new NativeReadCertificate(
            new FileIdentity("mem", "w115", "mem"), 1, 1, [],
            new SchemaAndTopologyEvidence(1, null, 1, 2, []),
            new AdmittedReadBoundary(1, 10, 40960, true, 0),
            new Dictionary<ulong, ImageId>(), [],
            new RetainedIdentityEvidence(false, "w115", []),
            CertificateValidityBoundary.UntilRefreshBoundary);
        var spool = new ExternalSourceSpool(4, 128);
        Assert.True(spool.TryCaptureUnderProtection(cert, [(new RowToken(1, 1, new RowId(2, 0)), new byte[] { 42 })], out _));

        // Schema advances AFTER cursor open / spool capture and BEFORE EvaluateAfterSeal / InvokeWithRevalidation.
        db.AdvanceSchemaGeneration();

        int invoked = 0;
        (ExternalContinuationStatus status, IReadOnlyList<byte> results) = spool.EvaluateAfterSeal(
            row =>
            {
                invoked++;
                return row.OwnedRowBytes.Span[0];
            },
            cursor);
        Assert.Equal(ExternalContinuationStatus.InterruptedBySchemaChange, status);
        Assert.Equal(0, invoked);
        Assert.Empty(results);

        // Even an empty item sequence must report InterruptedBySchemaChange when BoundSchemaGeneration is stale.
        Assert.Equal(
            ExternalContinuationStatus.InterruptedBySchemaChange,
            cursor.InvokeWithRevalidation(Array.Empty<int>(), _ => invoked++));
        Assert.Equal(0, invoked);

        // Requery rebinds BoundSchemaGeneration -> subsequent EvaluateAfterSeal succeeds.
        cursor.NotifyRequery();
        (ExternalContinuationStatus okStatus, IReadOnlyList<byte> okResults) = spool.EvaluateAfterSeal(
            row => row.OwnedRowBytes.Span[0],
            cursor);
        Assert.Equal(ExternalContinuationStatus.Completed, okStatus);
        Assert.Equal([42], okResults);
    }

    // -------------------------------------------------------------------------
    // Bundle 2: CP31 Complex MSysObjects.Flags + BUG-CRB-069 + BUG-CRB-125
    // -------------------------------------------------------------------------

    [Fact]
    public void CP31_complex_backing_table_flags_match_sealed_ACE16_fixtures_and_SchemaWriter()
    {
        // Verify exact ACE 16 MSysObjects.Flags across sealed retained fixtures:
        //   r-cplx-rebuild/create-cx-types, r-cplx-rebuild/create-cx-attach, r-cplx-rebuild/create-cx-mv-text,
        //   r-q2-ado-misc/create-cx, r-fix-cat-txn/create-cx-history-accdb.
        foreach (string fixtureName in new[]
        {
            "r-cplx-rebuild-cx-types",
            "r-cplx-rebuild-cx-attach",
            "r-cplx-rebuild-cx-mv-text",
            "r-q2-ado-misc-cx",
            "r-fix-cat-txn-cx-history-accdb",
        })
        {
            byte[] img = LoadFrozenFixture(fixtureName);
            using var mem = new MemoryDatabaseFile(img, D.PageSize);
            var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out CatalogFailure? fail, readProperties: false)!;
            Assert.Null(fail);

            CatalogEntry[] flatTables = [.. cat.Entries.Where(e => CatalogObjectClassifier.IsHiddenComplexFlatTableName(e.Name))];
            Assert.NotEmpty(flatTables);
            Assert.All(flatTables, e =>
            {
                Assert.Equal(CatalogObjectClassifier.HiddenComplexTableFlags, e.Flags);
                Assert.Equal(unchecked((int)0x800A0000), e.Flags);
                Assert.True(CatalogObjectClassifier.IsHiddenComplexTableEntry(e));
            });

            CatalogEntry[] typeTables = [.. cat.Entries.Where(e => e.Name.StartsWith("MSysComplexType", StringComparison.Ordinal))];
            Assert.NotEmpty(typeTables);
            Assert.All(typeTables, e =>
            {
                Assert.Equal(CatalogObjectClassifier.VersionHistoryComplexTypeFlags, e.Flags);
                Assert.Equal(unchecked((int)0x80030000), e.Flags);
                Assert.True(CatalogObjectClassifier.IsHiddenComplexTableEntry(e));
            });

            CatalogEntry ccEntry = cat.Entries.Single(e => e.Name == "MSysComplexColumns");
            Assert.Equal(unchecked((int)0x80000000), ccEntry.Flags);
            Assert.False(CatalogObjectClassifier.IsHiddenComplexTableEntry(ccEntry));
        }
    }

    [Fact]
    public void BUG_CRB_069_compactor_and_repair_preserve_leading_FEFF_on_uncompressed_text_and_memo_and_reject_corrupt_text()
    {
        // Build an ACCDB with uncompressed Text(50) (UnicodeCompression=false -> ExtendedFlags=0x00, UNIQUE index)
        // and uncompressed Memo (UnicodeCompression=false -> SingleRow & Chain LVAL).
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong ts = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        string singleRowMemo = "\uFEFF" + new string('M', 120); // > 64 bytes -> SingleRow LVAL, uncompressed
        string chainedMemo = "\uFEFF" + new string('C', 2500);  // > 3816 bytes -> Chain LVAL, uncompressed

        byte[] db;
        uint feffTdefPage;
        using (var s = new MemorySession(empty))
        {
            SchemaOutcome create = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest(
                    "FeffTable",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("TxtU", NewFieldType.Text, Size: 50, UnicodeCompression: false),
                        new NewField("MemoU", NewFieldType.Memo, UnicodeCompression: false),
                    ],
                    SchemaRoute.Dao,
                    [
                        new NewIndex("PK_Feff", ["ID"], PrimaryKey: true),
                    ]),
                ts,
                ts);
            Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
            s.Close();

            SchemaOutcome createUx = s.Writer().CreateIndex(
                s.Workspace,
                new CreateIndexRequest("FeffTable", new NewIndex("UX_TxtU", ["TxtU"], PrimaryKey: false, Unique: true), SchemaRoute.Sql),
                ts);
            Assert.True(createUx.Succeeded, createUx.Refused?.NotWritten ?? createUx.Accepted.Detail);
            s.Close();

            (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("FeffTable");
            feffTdefPage = table.FirstPage;
            ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor txtCol = table.Columns.Single(c => c.Name == "TxtU");
            ColumnDescriptor memoCol = table.Columns.Single(c => c.Name == "MemoU");
            Assert.Equal(0, txtCol.ExtendedFlags & 0x01);
            Assert.Equal(0, memoCol.ExtendedFlags & 0x01);

            var cleanup = new List<OwnedVariant>();
            try
            {
                using (sem)
                using (var cursor = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
                {
                    var frame = new EditFrame(ctx, cursor, s.Workspace);

                    // Row 1: "\uFEFF\u4E2D" (raw UTF-16LE: FF FE 2D 4E -> bespoke DecodeJetText misread as "-N"!)
                    // vs Row 2: "-N" (raw UTF-16LE: 2D 00 4E 00) — distinct keys under R-FMT-2 feff-*!
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
                    Assert.True(frame.Assign(txtCol, Bstr("\uFEFF\u4E2D", cleanup)).Succeeded);
                    Assert.True(frame.Assign(memoCol, Bstr(singleRowMemo, cleanup)).Succeeded);
                    Assert.True(frame.Update().Succeeded);

                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(idCol, I4(2)).Succeeded);
                    Assert.True(frame.Assign(txtCol, Bstr("-N", cleanup)).Succeeded);
                    Assert.True(frame.Assign(memoCol, Bstr(chainedMemo, cleanup)).Succeeded);
                    var u2 = frame.Update();
                    Assert.True(u2.Succeeded, $"u2 failed: err={u2.Error?.Number} open={u2.Open} detail={u2.Detail}");
                }
            }
            finally
            {
                foreach (OwnedVariant ov in cleanup) ov.Dispose();
            }
            s.Close();
            db = s.Snapshot();
        }

        // 1. DamageClassifier.Audit must NOT report false BTreeKeyMismatch / DamagedIndexWithVerifiedRows.
        DamageAuditReport audit = DamageClassifier.Audit(db, RepairPolicy.Default, D);
        Assert.False(audit.HasAnyDamage, string.Join("; ", audit.Entries.Select(e => $"{e.DamageClass}:{e.DefectEvidence}")));

        // 2. DatabaseCompactor.Compact preserves both rows, distinct unique index keys, and exact U+FEFF strings.
        CompactResult compacted = DatabaseCompactor.Compact(db, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind}: {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

        using (var dstMem = new MemoryDatabaseFile(compacted.Image!, D.PageSize))
        {
            var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
            CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
            TableDefinition dstTable = DecodeTableDef(compacted.Image!, (uint)dstCat.Entries.Single(e => e.Name == "FeffTable").Id);
            Assert.Contains(dstTable.LogicalIndexes, li => li.Name == "UX_TxtU");

            using var cur = TableCursor.Open(dstCache, D, dstTable, dstMem.PageCount, 1, out _)!;
            var byId = new Dictionary<int, (string Txt, string Memo)>();
            while (!cur.Eof)
            {
                byId[(int)cur.Read("ID").Value.Integer] = (cur.Read("TxtU").Value.Text!, cur.Read("MemoU").Value.Text!);
                if (cur.MoveNext() != MoveOutcome.Moved) break;
            }
            Assert.Equal("\uFEFF\u4E2D", byId[1].Txt);
            Assert.Equal("-N", byId[2].Txt);
            Assert.Equal(singleRowMemo, byId[1].Memo);
            Assert.Equal(chainedMemo, byId[2].Memo);
        }

        // 3. ConservativeRepairer.Salvage on damaged image (trailing bytes) must NOT drop UX_TxtU as a false duplicate key!
        byte[] withTrailing = new byte[db.Length + 17];
        db.CopyTo(withTrailing, 0);
        ConservativeRepairResult salvaged = ConservativeRepairer.Salvage(withTrailing, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.SalvagedWithManifest, salvaged.Manifest.Status);
        Assert.NotNull(salvaged.DestinationImage);
        Assert.DoesNotContain(salvaged.Manifest.Entries, e => e.RecoveryAction == "SuppressUniqueConstraintViolatedByRetainedRows");

        // 4. Corrupt / odd-length uncompressed UTF-16LE bytes on an indexed Text column fail DatabaseCompactor cleanly as Malformed!
        byte[] badTextDb = AppendSystemRow(db, feffTdefPage, def =>
            BuildEncodedRow(def, new Dictionary<string, EncodedField>
            {
                ["ID"] = EncodedField.OfBytes(EncodeInt32LE(3)),
                ["TxtU"] = EncodedField.OfBytes([0x48, 0x00, 0x65]), // odd-length truncated UTF-16LE
                ["MemoU"] = EncodedField.Null,
            }));
        CompactResult badCompact = DatabaseCompactor.Compact(badTextDb, new CompactRequest(FileFormat.Ace2007), D);
        Assert.False(badCompact.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, badCompact.FailureKind);
    }

    [Fact]
    public void BUG_CRB_069_DamageClassifier_and_ConservativeRepairer_detect_and_filter_dangling_catalog_links_via_positive_allowlists()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);

        // Inject dangling rows into MSysACEs (ObjectId=9991), MSysQueries (ObjectId=9992),
        // MSysRelationships ("GhostChild" -> "GhostParent"), and MSysComplexColumns (ConceptualTableID=9993, FlatTableID=9994)
        // WITHOUT suppressing any user table (so suppressedIds/suppressedNames start EMPTY!).
        byte[] mutated = (byte[])baseDb.Clone();

        // 1. MSysACEs (page 3): append dangling ACE for ObjectId=9991.
        mutated = AppendSystemRow(mutated, tdefPage: 3, def =>
        {
            byte[] sidKeystream = new byte[2];
            byte[] decodedPg0 = HeaderMask.Decode(mutated.AsSpan(0, D.PageSize), D);
            DatabaseHeaderEncoder.DeriveSidKeystream(decodedPg0, sidKeystream);
            byte[] sidMasked = XorSid(DefaultAdminSecurity.Admin, sidKeystream);
            return BuildEncodedRow(def, new Dictionary<string, EncodedField>
            {
                ["ObjectId"] = EncodedField.OfBytes(EncodeInt32LE(9991)),
                ["ACM"] = EncodedField.OfBytes(EncodeInt32LE(0x00060000)),
                ["FInheritable"] = EncodedField.OfBoolean(false),
                ["SID"] = EncodedField.OfBytes(sidMasked),
            });
        });

        // 2. MSysQueries (page 4): append dangling query row for ObjectId=9992.
        mutated = AppendSystemRow(mutated, tdefPage: 4, def =>
            BuildEncodedRow(def, new Dictionary<string, EncodedField>
            {
                ["ObjectId"] = EncodedField.OfBytes(EncodeInt32LE(9992)),
                ["Attribute"] = EncodedField.OfBytes([0x01]),
                ["Expression"] = EncodedField.Null,
            }));

        // 3. MSysRelationships (page 5): append dangling relationship referencing nonexistent GhostChild -> GhostParent.
        mutated = AppendSystemRow(mutated, tdefPage: 5, def =>
            BuildEncodedRow(def, new Dictionary<string, EncodedField>
            {
                ["szRelationship"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("FK_Ghost")),
                ["szObject"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("GhostChild")),
                ["szColumn"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("ParentId")),
                ["szReferencedObject"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("GhostParent")),
                ["szReferencedColumn"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("ID")),
                ["grbit"] = EncodedField.OfBytes(EncodeInt32LE(0)),
                ["icolumn"] = EncodedField.OfBytes(EncodeInt32LE(0)),
                ["ccolumn"] = EncodedField.OfBytes(EncodeInt32LE(1)),
            }));

        // 4. MSysComplexColumns (page 18): append dangling complex column row (9993, 9994).
        mutated = AppendSystemRow(mutated, tdefPage: 18, def =>
            BuildEncodedRow(def, new Dictionary<string, EncodedField>
            {
                ["ComplexID"] = EncodedField.OfBytes(EncodeInt32LE(1)),
                ["ComplexTypeObjectID"] = EncodedField.OfBytes(EncodeInt32LE(37)),
                ["ConceptualTableID"] = EncodedField.OfBytes(EncodeInt32LE(9993)),
                ["FlatTableID"] = EncodedField.OfBytes(EncodeInt32LE(9994)),
                ["ColumnName"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("GhostCol")),
            }));

        // DamageClassifier.Audit must report BrokenCatalogLink for all four tables.
        DamageAuditReport audit = DamageClassifier.Audit(mutated, RepairPolicy.Default, D);
        Assert.True(audit.HasAnyDamage);
        Assert.Contains(audit.Entries, e => e.DamageClass == DamageClass.BrokenCatalogLink && e.RecoveryAction == "ReportOrphanedAceCatalogLink" && e.NativeObjectId == 9991);
        Assert.Contains(audit.Entries, e => e.DamageClass == DamageClass.BrokenCatalogLink && e.RecoveryAction == "ReportOrphanedQueryCatalogLink" && e.NativeObjectId == 9992);
        Assert.Contains(audit.Entries, e => e.DamageClass == DamageClass.BrokenCatalogLink && e.RecoveryAction == "ReportOrphanedRelationshipCatalogLink" && e.ObjectName == "FK_Ghost");
        Assert.Contains(audit.Entries, e => e.DamageClass == DamageClass.BrokenCatalogLink && e.RecoveryAction == "ReportOrphanedComplexColumnCatalogLink");

        // ConservativeRepairer.Salvage must filter ALL four dangling rows out via positive allowlists!
        ConservativeRepairResult salvaged = ConservativeRepairer.Salvage(mutated, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.SalvagedWithManifest, salvaged.Manifest.Status);
        Assert.NotNull(salvaged.DestinationImage);
        Assert.Empty(Inspector.Inspect(salvaged.DestinationImage!, D).Problems);

        // Salvage emits a single BrokenCatalogLink manifest entry for the pre-existing dangling FK_Ghost (no duplicate!).
        Assert.Single(salvaged.Manifest.Entries, e => e.DamageClass == DamageClass.BrokenCatalogLink && e.ObjectName == "FK_Ghost");

        // Salvaged image must audit completely clean with zero dangling catalog rows.
        DamageAuditReport postAudit = DamageClassifier.Audit(salvaged.DestinationImage!, RepairPolicy.Default, D);
        Assert.False(postAudit.HasAnyDamage, string.Join("; ", postAudit.Entries.Select(e => $"{e.DamageClass}:{e.DefectEvidence}")));

        using var dstMem = new MemoryDatabaseFile(salvaged.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
        IReadOnlyList<SystemRow> dstAces = SystemTables.Read(dstCache, D, dstCat, dstMem.PageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out _)!;
        Assert.DoesNotContain(dstAces, r => r[0].Integer == 9991);
        Assert.Empty(SystemTables.Read(dstCache, D, dstCat, dstMem.PageCount, "MSysQueries", [("ObjectId", NativeTypes.Long)], out _)!);
        Assert.Empty(SystemTables.Read(dstCache, D, dstCat, dstMem.PageCount, "MSysRelationships", [("szRelationship", NativeTypes.Text)], out _)!);
        Assert.Empty(SystemTables.Read(dstCache, D, dstCat, dstMem.PageCount, "MSysComplexColumns", [("ComplexID", NativeTypes.Long)], out _)!);
    }

    [Fact]
    public void BUG_CRB_069_AuditOrphanPages_restricts_subpage_claims_to_unclaimed_non_free_pages_owned_by_orphan()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        uint basePages = (uint)(baseDb.Length / D.PageSize);

        // Append 5 extra pages past baseDb:
        //   pTdef (basePages + 0): orphan TableDef (allocated) whose OwnedMap (pMap) lists:
        //       - page 2 (ALREADY CLAIMED by MSysObjects!)
        //       - pOwnedData (basePages + 2, Owner == pTdef -> SHOULD be claimed by pTdef)
        //       - pOtherOrphanData (basePages + 3, Owner == 777 != pTdef -> must NOT be swallowed by pTdef!)
        //       - pFreePage (basePages + 4, marked FREE in Page 1 -> must NOT be claimed by pTdef!)
        //   pMap (basePages + 1): usage map page (Owner == 0, allocated)
        //   pOwnedData (basePages + 2): orphan data page owned by pTdef (allocated)
        //   pOtherOrphanData (basePages + 3): orphan data page owned by a different table (Owner = 777, allocated)
        //   pFreePage (basePages + 4): page marked free in Page 1 (even though its Owner == pTdef)
        uint pTdef = basePages;
        uint pMap = basePages + 1;
        uint pOwnedData = basePages + 2;
        uint pOtherOrphanData = basePages + 3;
        uint pFreePage = basePages + 4;

        byte[] img = new byte[(basePages + 5) * D.PageSize];
        baseDb.CopyTo(img, 0);

        // Clear GlobalMap (Page 1) free bits for pTdef, pMap, pOwnedData, pOtherOrphanData so they are allocated;
        // leave pFreePage marked free in Page 1.
        foreach (uint allocPage in new[] { pTdef, pMap, pOwnedData, pOtherOrphanData })
        {
            Assert.True(MapPages.TryInlineBit(img.AsSpan(D.PageSize, D.PageSize), 0, allocPage, D, out int off, out byte mask, out _));
            img[D.PageSize + off] &= (byte)~mask;
        }

        var orphanSpec = new TableDefSpec(
            TableType: 0x4E,
            RowCount: 1,
            AutoNumber: 0,
            MaxColumns: 1,
            VariableColumns: 0,
            OwnedMap: new RowLocator(pMap, 0),
            FreeMap: new RowLocator(pMap, 1),
            Columns: [new("ID", NativeTypes.Long, 0, 0, 0, 0, 0x03, 0x00, 0, 4)],
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: []);
        TableDefEncoder.Encode(img.AsSpan((int)pTdef * D.PageSize, D.PageSize), orphanSpec, D);
        MapPages.Initialize(img.AsSpan((int)pMap * D.PageSize, D.PageSize), [[2u, pOwnedData, pOtherOrphanData, pFreePage], []], D);

        DataPages.Initialize(img.AsSpan((int)pOwnedData * D.PageSize, D.PageSize), owner: pTdef, D);
        Assert.True(DataPages.TryAppendRow(img.AsSpan((int)pOwnedData * D.PageSize, D.PageSize), [0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF], D, out _, out _));

        DataPages.Initialize(img.AsSpan((int)pOtherOrphanData * D.PageSize, D.PageSize), owner: 777, D);
        Assert.True(DataPages.TryAppendRow(img.AsSpan((int)pOtherOrphanData * D.PageSize, D.PageSize), [0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF], D, out _, out _));

        DataPages.Initialize(img.AsSpan((int)pFreePage * D.PageSize, D.PageSize), owner: pTdef, D);
        Assert.True(DataPages.TryAppendRow(img.AsSpan((int)pFreePage * D.PageSize, D.PageSize), [0x01, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF], D, out _, out _));

        DamageAuditReport audit = DamageClassifier.Audit(img, RepairPolicy.Default, D);
        SalvageEntry tdefEntry = audit.Entries.Single(e => e.DestinationAssociation == $"candidate-orphan-tdef-page:{pTdef}");
        Assert.Contains(pTdef, tdefEntry.PageNumbers);
        Assert.Contains(pMap, tdefEntry.PageNumbers);
        Assert.Contains(pOwnedData, tdefEntry.PageNumbers);
        Assert.DoesNotContain(2u, tdefEntry.PageNumbers);
        Assert.DoesNotContain(pOtherOrphanData, tdefEntry.PageNumbers);
        Assert.DoesNotContain(pFreePage, tdefEntry.PageNumbers);

        // Because pOtherOrphanData (Owner=777) was NOT swallowed by pTdef, it is independently reported!
        Assert.Contains(audit.Entries, e =>
            e.DamageClass == DamageClass.BrokenCatalogLink
            && e.DestinationAssociation == $"candidate-orphan-data-page:{pOtherOrphanData};declared-owner:777");
    }

    [Fact]
    public void BUG_CRB_069_missing_MSysComplexColumns_suppresses_both_complex_user_table_and_hidden_flat_table()
    {
        byte[] img = LoadFrozenFixture("r-cplx-rebuild-cx-mv-text");
        byte[] damaged = (byte[])img.Clone();

        // Corrupt MSysComplexColumns TableDef page (page 18) so page 18 cannot be recovered.
        damaged[18 * D.PageSize] = 0xFF;

        ConservativeRepairResult salvaged = ConservativeRepairer.Salvage(damaged, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.SalvagedWithManifest, salvaged.Manifest.Status);
        Assert.NotNull(salvaged.DestinationImage);
        Assert.Empty(Inspector.Inspect(salvaged.DestinationImage!, D).Problems);

        // Both the conceptual user table (with NativeTypes.Complex column) AND the hidden f_<32hex>_* flat table must be suppressed!
        Assert.Contains(salvaged.Manifest.Entries, e => e.RecoveryAction == "SuppressComplexConceptualTableWithMissingBacking");
        Assert.Contains(salvaged.Manifest.Entries, e => e.RecoveryAction == "SuppressOrphanedComplexFlatTableWithoutComplexCatalog");

        using var dstMem = new MemoryDatabaseFile(salvaged.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
        Assert.DoesNotContain(dstCat.Entries, e => CatalogObjectClassifier.IsHiddenComplexFlatTableName(e.Name));
        Assert.DoesNotContain(dstCat.Entries, e => e.Name == "T");
    }

    [Fact]
    public void BUG_CRB_069_VersionHistory_dynamic_complex_type_table_is_suppressed_atomically_on_missing_catalog_or_damaged_type_table()
    {
        // Gate 4 Major #4 regression: dynamic MSysComplexTypeVH_* tables must be suppressed atomically alongside
        // conceptual table and f_*_VersionHistory_* flat table when either page 18 or MSysComplexTypeVH_* is damaged.
        byte[] histImg = LoadFrozenFixture("r-fix-cat-txn-cx-history-accdb");
        CatalogEntry vhTypeEntry;
        using (var mem = new MemoryDatabaseFile(histImg, D.PageSize))
        {
            var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out _, readProperties: false)!;
            vhTypeEntry = cat.Entries.Single(e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
        }

        // Case 1: Page 18 (MSysComplexColumns) corrupted -> conceptual table, f_*_VersionHistory_*, AND MSysComplexTypeVH_* all suppressed.
        byte[] badPage18 = (byte[])histImg.Clone();
        badPage18[18 * D.PageSize] = 0xFF;
        ConservativeRepairResult salvaged1 = ConservativeRepairer.Salvage(badPage18, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.SalvagedWithManifest, salvaged1.Manifest.Status);
        Assert.NotNull(salvaged1.DestinationImage);
        Assert.Empty(Inspector.Inspect(salvaged1.DestinationImage!, D).Problems);
        using (var dst1 = new MemoryDatabaseFile(salvaged1.DestinationImage!, D.PageSize))
        {
            var c1 = new PageCache(dst1, dst1.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat1 = CatalogBootstrap.Open(c1, D, dst1.PageCount, out _, readProperties: false)!;
            Assert.DoesNotContain(cat1.Entries, e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
            Assert.DoesNotContain(cat1.Entries, e => CatalogObjectClassifier.IsHiddenComplexFlatTableName(e.Name));
        }

        // Case 2: MSysComplexTypeVH_* TDEF corrupted -> conceptual table, f_*_VersionHistory_*, MSysComplexTypeVH_*, and MSysComplexColumns row all suppressed.
        byte[] badVhType = (byte[])histImg.Clone();
        badVhType[vhTypeEntry.Id * D.PageSize] = 0xFF;
        ConservativeRepairResult salvaged2 = ConservativeRepairer.Salvage(badVhType, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.SalvagedWithManifest, salvaged2.Manifest.Status);
        Assert.NotNull(salvaged2.DestinationImage);
        Assert.Empty(Inspector.Inspect(salvaged2.DestinationImage!, D).Problems);
        DamageAuditReport postAudit2 = DamageClassifier.Audit(salvaged2.DestinationImage!, RepairPolicy.Default, D);
        Assert.False(postAudit2.HasAnyDamage, string.Join("; ", postAudit2.Entries.Select(e => $"{e.DamageClass}:{e.DefectEvidence}")));
        using (var dst2 = new MemoryDatabaseFile(salvaged2.DestinationImage!, D.PageSize))
        {
            var c2 = new PageCache(dst2, dst2.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat2 = CatalogBootstrap.Open(c2, D, dst2.PageCount, out _, readProperties: false)!;
            Assert.DoesNotContain(cat2.Entries, e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
            Assert.DoesNotContain(cat2.Entries, e => CatalogObjectClassifier.IsHiddenComplexFlatTableName(e.Name));
            Assert.Empty(SystemTables.Read(c2, D, cat2, dst2.PageCount, "MSysComplexColumns", [("ComplexID", NativeTypes.Long)], out _)!);
        }
    }

    [Fact]
    public void BUG_CRB_069_NormalizeLinkedConnectPayload_spilling_past_inline_limit_writes_uncompressed_UTF16LE_readable_by_CatalogBootstrap()
    {
        // Gate 4 Major #2 regression: an inline-compressed relative Connect path that expands past 64 bytes
        // becomes a SingleRow LVAL on uncompressed MSysObjects.Connect (ExtendedFlags=0x00), so it must encode
        // verbatim UTF-16LE rather than compressed FF FE bytes so CatalogBootstrap.Open decodes it cleanly.
        string longWorkDir = Path.Combine(Path.GetTempPath(), "calcdb-w115-very-long-working-directory-exceeding-inline-64b-limit");
        string expectedFull = Path.GetFullPath(Path.Combine(longWorkDir, @"sub\back.accdb"));

        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        Assert.True(TextCodec.TryEncode(@"DATABASE=sub\back.accdb", TextCompressionPolicy.CompressIfShorter, out byte[]? compPayload, out _));
        Assert.True(compPayload!.Length <= LongValuePlan.InlinePayloadMax);
        byte[] inlineComp = LongValuePlan.EncodeInline(compPayload);

        byte[] withLink = AppendSystemRow(baseDb, tdefPage: 2, def =>
            BuildEncodedRow(def, new Dictionary<string, EncodedField>
            {
                ["Id"] = EncodedField.OfBytes(EncodeInt32LE(0x0030_0001)),
                ["ParentId"] = EncodedField.OfBytes(EncodeInt32LE(0x0F00_0001)),
                ["Name"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("LnkLong")),
                ["Type"] = EncodedField.OfBytes([0x06, 0x00]),
                ["DateCreate"] = EncodedField.OfBytes(new byte[8]),
                ["DateUpdate"] = EncodedField.OfBytes(new byte[8]),
                ["Flags"] = EncodedField.OfBytes(EncodeInt32LE(0)),
                ["Connect"] = EncodedField.OfBytes(inlineComp),
                ["ForeignName"] = EncodedField.OfBytes(Encoding.Unicode.GetBytes("Remote")),
            }));

        CompactResult compacted = DatabaseCompactor.Compact(
            withLink,
            new CompactRequest(FileFormat.Ace2007, WorkingDirectory: longWorkDir),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

        using var dstMem = new MemoryDatabaseFile(compacted.Image!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot? dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out CatalogFailure? catFail, readProperties: false);
        Assert.Null(catFail);
        Assert.NotNull(dstCat);
        CatalogEntry lnk = dstCat!.Entries.Single(e => e.Name == "LnkLong");
        Assert.Equal($"DATABASE={expectedFull}", lnk.Connect);
    }

    [Fact]
    public void BUG_CRB_125_compactor_preserves_hidden_complex_index_ExtendedFlags_and_handles_long_accented_composite_keys()
    {
        // 1. ACCDB -> ACCDB compaction preserves ExtendedFlags (0x02) on hidden complex physical index.
        byte[] cxFixture = LoadFrozenFixture("r-cplx-rebuild-cx-mv-text");
        CompactResult compactedCx = DatabaseCompactor.Compact(cxFixture, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(compactedCx.Succeeded, $"{compactedCx.FailureKind}: {compactedCx.Detail}");
        Assert.Empty(Inspector.Inspect(compactedCx.Image!, D).Problems);

        using (var dstMem = new MemoryDatabaseFile(compactedCx.Image!, D.PageSize))
        {
            var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
            CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
            CatalogEntry tEntry = dstCat.Entries.Single(e => e.Name == "T");
            TableDefinition dstT = DecodeTableDef(compactedCx.Image!, (uint)tEntry.Id);
            Assert.Contains(dstT.PhysicalIndexes, p => (p.ExtendedFlags & 0x02) != 0);
        }

        // 2. Composite index on two 255-char accented Text(255) columns compacts cleanly without buffer overflow
        //    and matches IndexKeys.FinishComposite bit-for-bit.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong ts = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        string aVal = new string('é', 255);
        string bVal = new string('ä', 255);
        byte[] db;
        using (var s = new MemorySession(empty))
        {
            SchemaOutcome create = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest(
                    "WideAccent",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("A", NewFieldType.Text, Size: 255),
                        new NewField("B", NewFieldType.Text, Size: 255),
                    ],
                    SchemaRoute.Sql,
                    [
                        new NewIndex("PK_Wide", ["ID"], PrimaryKey: true),
                    ]),
                ts,
                ts);
            Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
            s.Close();

            SchemaOutcome createIx = s.Writer().CreateIndex(
                s.Workspace,
                new CreateIndexRequest("WideAccent", new NewIndex("IX_AB", ["A", "B"], PrimaryKey: false), SchemaRoute.Sql),
                ts);
            Assert.True(createIx.Succeeded, createIx.Refused?.NotWritten ?? createIx.Accepted.Detail);
            s.Close();

            (TableDefinition wideDef, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("WideAccent");
            var cleanup = new List<OwnedVariant>();
            try
            {
                using (sem)
                using (var cursor = TableCursor.Open(s.Cache, D, wideDef, s.Pages, 1, out _)!)
                {
                    var frame = new EditFrame(ctx, cursor, s.Workspace);
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(wideDef.Columns.Single(c => c.Name == "ID"), I4(1)).Succeeded);
                    Assert.True(frame.Assign(wideDef.Columns.Single(c => c.Name == "A"), Bstr(aVal, cleanup)).Succeeded);
                    Assert.True(frame.Assign(wideDef.Columns.Single(c => c.Name == "B"), Bstr(bVal, cleanup)).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
            }
            finally
            {
                foreach (OwnedVariant ov in cleanup) ov.Dispose();
            }
            s.Close();
            db = s.Snapshot();
        }

        CompactResult compactedWide = DatabaseCompactor.Compact(db, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(compactedWide.Succeeded, $"{compactedWide.FailureKind}: {compactedWide.Detail}");
        Assert.Empty(Inspector.Inspect(compactedWide.Image!, D).Problems);

        // Verify compacted IX_AB stored key matches IndexKeys.FinishComposite on the concatenated field keys.
        using (var dstMem = new MemoryDatabaseFile(compactedWide.Image!, D.PageSize))
        {
            var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
            CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
            TableDefinition dstWide = DecodeTableDef(compactedWide.Image!, (uint)dstCat.Entries.Single(e => e.Name == "WideAccent").Id);
            LogicalIndex ixAb = dstWide.LogicalIndexes.Single(li => li.Name == "IX_AB");
            PhysicalIndex physAb = dstWide.PhysicalIndexes[ixAb.PhysicalNumber];
            var nav = new IndexNavigator(new PageSource(dstCache), D, physAb, dstWide.FirstPage);
            byte[] storedKey = nav.KeyBytes(nav.First()!.Value)!;

            SortDescriptor dstSort = SortDescriptors.For(dstWide.Columns.Single(c => c.Name == "A").TextSort!.Value, out _)!;
            var textCodec = new FieldKeyCodec(NativeTypes.Text, dstSort);
            byte[] expectedRaw = new byte[textCodec.MaxFieldBytes * 2];
            Assert.True(IndexKeys.TryWriteField(expectedRaw, textCodec, ascending: true, KeyValue.OfText(aVal.AsMemory()), out int lenA));
            Assert.True(IndexKeys.TryWriteField(expectedRaw.AsSpan(lenA), textCodec, ascending: true, KeyValue.OfText(bVal.AsMemory()), out int lenB));
            int expectedLen = IndexKeys.FinishComposite(expectedRaw, lenA + lenB);
            Assert.Equal(expectedRaw[..expectedLen], storedKey);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers for injecting dangling system-table rows in BUG-CRB-069 tests
    // -------------------------------------------------------------------------

    private static EncodedField[] BuildEncodedRow(TableDefinition def, Dictionary<string, EncodedField> valuesByName)
    {
        var encoded = new EncodedField[def.Columns.Count];
        for (int i = 0; i < def.Columns.Count; i++)
        {
            encoded[i] = valuesByName.TryGetValue(def.Columns[i].Name, out EncodedField f) ? f : EncodedField.Null;
        }
        return encoded;
    }

    private static byte[] AppendSystemRow(byte[] dbImage, uint tdefPage, Func<TableDefinition, EncodedField[]> buildFields)
    {
        TableDefinition def = DecodeTableDef(dbImage, tdefPage);
        EncodedField[] fields = buildFields(def);
        Assert.True(RowEncoder.TryEncode(def, fields, D, out byte[]? rowBytes, out string? encFail), encFail);

        // Append row to a newly allocated data page owned by tdefPage, and register it in tdefPage's OwnedMap.
        uint newPage = (uint)(dbImage.Length / D.PageSize);
        byte[] grown = new byte[(newPage + 1) * D.PageSize];
        dbImage.CopyTo(grown, 0);

        Span<byte> dp = grown.AsSpan((int)newPage * D.PageSize, D.PageSize);
        DataPages.Initialize(dp, owner: tdefPage, D);
        Assert.True(DataPages.TryAppendRow(dp, rowBytes!, D, out _, out string? appFail), appFail);

        // Set bit for newPage in OwnedMap inline declaration.
        Assert.True(MapPages.TryInlineBit(grown.AsSpan((int)def.OwnedMap.Page * D.PageSize, D.PageSize), def.OwnedMap.Row, newPage, D, out int bitOff, out byte bitMask, out string? mapFail), mapFail);
        grown[((int)def.OwnedMap.Page * D.PageSize) + bitOff] |= bitMask;

        return grown;
    }
}
