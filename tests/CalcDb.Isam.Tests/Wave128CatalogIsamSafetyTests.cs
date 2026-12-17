using System.Buffers.Binary;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 128 Track 1 regression tests (<c>BUG-CRB-002</c>, <c>BUG-CRB-003</c>, <c>BUG-CRB-007</c>;
/// <c>FMT1-INDEX-ENUM</c>, <c>R-PRESERVE-1</c>, <c>R-CAT-1</c>, <c>R-TXN-1</c>, <c>II-06</c>, <c>II-08</c>,
/// <c>II-11 §28</c>):
/// <list type="bullet">
///   <item>Bundle A1 (<c>BUG-CRB-002</c>): <c>CompileAppendComplexField</c> and <c>CompileMemoAppendOnly</c> assign
///   <c>LogicalNumber</c> via <c>LowestUnusedLogicalIndexId</c> (no collision after non-last <c>DROP INDEX</c>),
///   insert logical indexes in <c>CompareLogicalIndexNames</c> (<c>FMT1-INDEX-ENUM</c>) order, locate
///   <c>VersionHistory</c> logical index by physical-index match in <c>ClearMemoAppendOnly</c>, allow subsequent
///   <c>CreateIndex</c>, and preserve <c>R-PRESERVE-1</c> vacated tail bytes across <c>AddField</c>,
///   <c>CompileCreateAliasedIndex</c>, <c>CompileMemoAppendOnly</c>, and <c>WriteTableDefAndUpdateDate</c>.</item>
///   <item>Bundle A2 (<c>BUG-CRB-003</c>): Unified overlay-aware <c>MSysObjects.LvProp</c> readers across
///   <c>TryReadTableLvProp</c>, <c>AddField</c>, <c>TryLoadEditableTableLvProp</c>, <c>MutateUserProperty</c>,
///   <c>PrepareCheckConstraintState</c>, and <c>TryReadTableLvPropRaw</c>, with consistent
///   <c>env.ColumnCount != objects.MaxColumns</c> validation.</item>
///   <item>Bundle B (<c>BUG-CRB-007</c>): <see cref="PooledCloseObligations"/>,
///   <see cref="TransactionCoordinator.TransferCloseObligationsTo"/>,
///   <see cref="TransactionCoordinator.AdoptCloseObligations"/>, and
///   <see cref="TransactionCoordinator.PublishCloseCommit"/> completeness for <c>_splitDeferredCloseEdits</c>,
///   <c>_pendingReservedGap</c>, <c>_pendingDdlRollbackRowCountDeltas</c>,
///   <c>_pendingDdlRollbackUniqueEntryCounts</c>, and post-deferred-flush cleanup.</item>
/// </list>
/// </summary>
public sealed class Wave128CatalogIsamSafetyTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly TextSortOrder Sort = NewDatabaseRequest.GeneralLegacySort;
    private const ulong FixedDateBits = 0x40E6A0E0F2520000UL;

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class SimpleTarget(IPositionedFile file, bool exclusive = false) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }

        public bool IsExclusiveSession(PageCache cache) => exclusive;
    }

    private sealed class TestSession : IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public TestSession(byte[] image, bool exclusive = false, ulong lockerId = 1)
        {
            File = new MemoryDatabaseFile([.. image], PageSize);
            Pages = File.PageCount;
            Cache = new PageCache(File, File.Incarnation, PageSize, 256);
            Workspace = new TransactionCoordinator(new LockerId(lockerId))
            {
                Publisher = new SimpleTarget(File, exclusive),
                Scheduler = new ImmediateScheduler(),
                Clock = static () => TimeSpan.Zero,
            };
        }

        public ulong EffectivePages => PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), Workspace.OverlayOf(Cache));

        public CatalogSnapshot OpenCatalog(PrivateOverlay? explicitOverlay = null)
        {
            PrivateOverlay? ov = explicitOverlay ?? Workspace.OverlayOf(Cache);
            ulong extent = PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), ov);
            return CatalogBootstrap.Open(Cache, D, extent, out CatalogFailure? fail, readProperties: true, overlay: ov)
                ?? throw new InvalidOperationException($"Catalog open failed: {fail}");
        }

        public SchemaWriter OpenWriter(PrivateOverlay? explicitOverlay = null, bool useWorkspaceOverlay = true)
        {
            PrivateOverlay? ov = explicitOverlay ?? (useWorkspaceOverlay ? Workspace.OverlayOf(Cache) : null);
            ulong extent = PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), ov);
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, extent, out CatalogFailure? fail, readProperties: true, overlay: ov)
                ?? throw new InvalidOperationException($"Catalog open failed: {fail}");
            return new SchemaWriter(Cache, D, cat, extent, Sort, ov);
        }

        public void SyncPages()
        {
            if (Workspace.OverlayOf(Cache) is null)
            {
                Cache.NoteExtent(File.PageCount);
                Pages = File.PageCount;
            }
        }

        public TableDefinition DecodeTable(string name, PrivateOverlay? explicitOverlay = null)
        {
            CatalogSnapshot cat = OpenCatalog(explicitOverlay);
            CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            PrivateOverlay? ov = explicitOverlay ?? Workspace.OverlayOf(Cache);
            var source = new PageSource(Cache, ov);
            uint tdefPage = (uint)entry.Id;
            TableDefSegmentView seg = TableDefSegmentView.Open(
                tdefPage,
                p =>
                {
                    using PagePin? pin = source.Pin(p).Pin;
                    return pin is null ? null : pin.Bytes.ToArray();
                },
                D,
                16,
                out string? segFail) ?? throw new InvalidOperationException($"TableDefSegmentView failed for {name}: {segFail}");
            return TableDefDecoder.Decode(seg, tdefPage, D, out string? fail)
                ?? throw new InvalidOperationException($"TableDef decode failed for {name}: {fail}");
        }

        public byte[] ReadCommittedPage(uint page)
        {
            using PagePin? pin = new PageSource(Cache).Pin(page).Pin;
            Assert.NotNull(pin);
            return pin!.Bytes.ToArray();
        }

        public ushort SharedCommitCounter() => BinaryPrimitives.ReadUInt16LittleEndian(ReadCommittedPage(0).AsSpan(0x0E02, 2));

        public void Dispose() => Workspace.Dispose();
    }

    private static byte[] FreshAccdb() =>
        NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            D);

    private static string Describe(SchemaOutcome outcome) =>
        $"Refused={outcome.Refused}, Accepted={outcome.Accepted}";

    private static byte[] WithTailSentinel(byte[] image, uint tdefPage, ReadOnlySpan<byte> sentinel)
    {
        byte[] copy = [.. image];
        int offset = checked((int)tdefPage * PageSize + PageSize - sentinel.Length);
        sentinel.CopyTo(copy.AsSpan(offset));
        return copy;
    }

    // -------------------------------------------------------------------------
    // Bundle A1 (BUG-CRB-002): Complex & VersionHistory logical index ordering,
    // LogicalNumber uniqueness after non-last DROP INDEX, and R-PRESERVE-1 tail bytes
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_002_AppendComplexField_OrdersLogicalIndex_ReusesLowestLogicalNumber_AndAllowsSubsequentCreateIndex()
    {
        using var s = new TestSession(FreshAccdb());
        SchemaOutcome created = s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("Id", NewFieldType.Long), new NewField("A", NewFieldType.Long), new NewField("Z", NewFieldType.Long)],
                SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits);
        Assert.True(created.Succeeded, Describe(created));
        s.SyncPages();

        // Create IX_A (LogicalNumber=0) and Z_Idx (LogicalNumber=1), then drop IX_A so Z_Idx keeps LogicalNumber=1 (gap at 0).
        Assert.True(s.OpenWriter().CreateIndex(s.Workspace, new CreateIndexRequest("T", new NewIndex("IX_A", ["A"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().CreateIndex(s.Workspace, new CreateIndexRequest("T", new NewIndex("Z_Idx", ["Z"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().DropIndex(s.Workspace, new DropIndexRequest("T", "IX_A", SchemaRoute.Dao), FixedDateBits).Succeeded);
        s.SyncPages();

        TableDefinition afterDrop = s.DecodeTable("T");
        Assert.Single(afterDrop.LogicalIndexes);
        Assert.Equal("Z_Idx", afterDrop.LogicalIndexes[0].Name);
        Assert.Equal(1, afterDrop.LogicalIndexes[0].Number);
        Assert.Equal(0, afterDrop.LogicalIndexes[0].PhysicalNumber);

        // Append complex field "Tags" (sorts before "Z_Idx" under FMT1-INDEX-ENUM): must claim LogicalNumber=0 and insert before "Z_Idx".
        Guid flatGuid = Guid.Parse("11223344-5566-7788-99AA-BBCCDDEEFF00");
        SchemaOutcome added = s.OpenWriter().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao, ComplexFlatGuid: flatGuid),
            FixedDateBits);
        Assert.True(added.Succeeded, Describe(added));
        s.SyncPages();

        TableDefinition afterComplex = s.DecodeTable("T");
        Assert.Equal(2, afterComplex.LogicalIndexes.Count);
        Assert.Equal("Tags_112233445566778899AABBCCDDEEFF00", afterComplex.LogicalIndexes[0].Name);
        Assert.Equal(0, afterComplex.LogicalIndexes[0].Number);
        Assert.Equal(1, afterComplex.LogicalIndexes[0].PhysicalNumber);
        Assert.Equal("Z_Idx", afterComplex.LogicalIndexes[1].Name);
        Assert.Equal(1, afterComplex.LogicalIndexes[1].Number);
        Assert.Equal(0, afterComplex.LogicalIndexes[1].PhysicalNumber);

        // Subsequent CREATE INDEX must succeed now that logical index ordering and contiguous numbering are intact.
        SchemaOutcome afterIdx = s.OpenWriter().CreateIndex(
            s.Workspace,
            new CreateIndexRequest("T", new NewIndex("B_Idx", ["A"], PrimaryKey: false), SchemaRoute.Sql),
            FixedDateBits);
        Assert.True(afterIdx.Succeeded, Describe(afterIdx));
        s.SyncPages();

        TableDefinition finalDef = s.DecodeTable("T");
        Assert.Equal(["B_Idx", "Tags_112233445566778899AABBCCDDEEFF00", "Z_Idx"], finalDef.LogicalIndexes.Select(li => li.Name).ToArray());
        Assert.Equal([0, 1, 2], finalDef.LogicalIndexes.Select(li => li.Number).Order().ToArray());
    }

    [Fact]
    public void BUG_CRB_002_SetFieldAppendOnly_OrdersLogicalIndex_ReusesLowestLogicalNumber_SupportsClearAndSubsequentCreateIndex()
    {
        Guid vhGuid = Guid.Parse("22334455-6677-8899-AABB-CCDDEEFF0011");
        Guid vhTypeGuid = Guid.Parse("33445566-7788-99AA-BBCC-DDEEFF001122");
        Guid vhModGuid = Guid.Parse("44556677-8899-AABB-CCDD-EEFF00112233");
        Guid flatGuid = Guid.Parse("55667788-99AA-BBCC-DDEE-FF0011223344");

        using var s = new TestSession(FreshAccdb());
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "H",
                [
                    new NewField("Id", NewFieldType.Long),
                    new NewField("A", NewFieldType.Long),
                    new NewField("Z", NewFieldType.Long),
                    new NewField("Notes", NewFieldType.Memo),
                ],
                SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();

        Assert.True(s.OpenWriter().CreateIndex(s.Workspace, new CreateIndexRequest("H", new NewIndex("IX_A", ["A"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().CreateIndex(s.Workspace, new CreateIndexRequest("H", new NewIndex("Z_Idx", ["Z"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().DropIndex(s.Workspace, new DropIndexRequest("H", "IX_A", SchemaRoute.Dao), FixedDateBits).Succeeded);
        s.SyncPages();

        SchemaOutcome setAo = s.OpenWriter().SetFieldAppendOnly(
            s.Workspace,
            "H",
            "Notes",
            appendOnly: true,
            FixedDateBits,
            vhGuidOverride: vhGuid,
            vhTypeGuidOverride: vhTypeGuid,
            vhModifiedGuidOverride: vhModGuid,
            flatGuidOverride: flatGuid);
        Assert.True(setAo.Succeeded, Describe(setAo));
        s.SyncPages();

        TableDefinition afterAo = s.DecodeTable("H");
        Assert.Equal(2, afterAo.LogicalIndexes.Count);
        Assert.StartsWith("VersionHistory_", afterAo.LogicalIndexes[0].Name, StringComparison.Ordinal);
        Assert.Equal(0, afterAo.LogicalIndexes[0].Number);
        Assert.Equal(1, afterAo.LogicalIndexes[0].PhysicalNumber);
        Assert.Equal("Z_Idx", afterAo.LogicalIndexes[1].Name);
        Assert.Equal(1, afterAo.LogicalIndexes[1].Number);
        Assert.Equal(0, afterAo.LogicalIndexes[1].PhysicalNumber);

        // ClearMemoAppendOnly must locate VersionHistory logical index at slot 0 (not assume Count - 1).
        SchemaOutcome clearAo = s.OpenWriter().SetFieldAppendOnly(s.Workspace, "H", "Notes", appendOnly: false, FixedDateBits);
        Assert.True(clearAo.Succeeded, Describe(clearAo));
        s.SyncPages();
        TableDefinition afterClear = s.DecodeTable("H");
        Assert.Single(afterClear.LogicalIndexes);
        Assert.Equal("Z_Idx", afterClear.LogicalIndexes[0].Name);

        // On a second table H2 (with IX_A dropped so Z_Idx keeps LogicalNumber=1), enable AppendOnly and verify
        // a subsequent CREATE INDEX succeeds over the sorted VersionHistory_ + Z_Idx logical indexes.
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "H2",
                [
                    new NewField("Id", NewFieldType.Long),
                    new NewField("A", NewFieldType.Long),
                    new NewField("Z", NewFieldType.Long),
                    new NewField("Notes", NewFieldType.Memo),
                ],
                SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().CreateIndex(s.Workspace, new CreateIndexRequest("H2", new NewIndex("IX_A", ["A"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().CreateIndex(s.Workspace, new CreateIndexRequest("H2", new NewIndex("Z_Idx", ["Z"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().DropIndex(s.Workspace, new DropIndexRequest("H2", "IX_A", SchemaRoute.Dao), FixedDateBits).Succeeded);
        s.SyncPages();

        SchemaOutcome setAoH2 = s.OpenWriter().SetFieldAppendOnly(
            s.Workspace,
            "H2",
            "Notes",
            appendOnly: true,
            FixedDateBits,
            vhGuidOverride: vhGuid,
            vhTypeGuidOverride: vhTypeGuid,
            vhModifiedGuidOverride: vhModGuid,
            flatGuidOverride: flatGuid);
        Assert.True(setAoH2.Succeeded, Describe(setAoH2));
        s.SyncPages();

        SchemaOutcome createB = s.OpenWriter().CreateIndex(
            s.Workspace,
            new CreateIndexRequest("H2", new NewIndex("B_Idx", ["A"], PrimaryKey: false), SchemaRoute.Sql),
            FixedDateBits);
        Assert.True(createB.Succeeded, Describe(createB));
        s.SyncPages();

        TableDefinition finalH2 = s.DecodeTable("H2");
        Assert.Equal(3, finalH2.LogicalIndexes.Count);
        Assert.Equal("B_Idx", finalH2.LogicalIndexes[0].Name);
        Assert.StartsWith("VersionHistory_", finalH2.LogicalIndexes[1].Name, StringComparison.Ordinal);
        Assert.Equal("Z_Idx", finalH2.LogicalIndexes[2].Name);
        Assert.Equal([0, 1, 2], finalH2.LogicalIndexes.Select(li => li.Number).Order().ToArray());

        // W128-F1 regression: parent table with a DAO .r* relationship logical index must admit SetFieldAppendOnly(true)
        // AND subsequent DAO CreateIndex without false hyphen-separation refusal against ".r*".
        using var sRel = new TestSession(FreshAccdb());
        Assert.True(sRel.OpenWriter().CreateTable(
            sRel.Workspace,
            new CreateTableRequest(
                "Parent",
                [new NewField("Id", NewFieldType.Long), new NewField("Code", NewFieldType.Long), new NewField("Notes", NewFieldType.Memo)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Parent", ["Id"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        sRel.SyncPages();
        Assert.True(sRel.OpenWriter().CreateTable(
            sRel.Workspace,
            new CreateTableRequest("Child", [new NewField("Id", NewFieldType.Long), new NewField("ParentId", NewFieldType.Long)], SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        sRel.SyncPages();
        SchemaOutcome relAdded = sRel.OpenWriter().AddForeignKey(
            sRel.Workspace,
            new AddForeignKeyRequest("Child", new NewForeignKey("Rel_P_C", ["ParentId"], "Parent", ["Id"]), SchemaRoute.Dao),
            FixedDateBits,
            FixedDateBits);
        Assert.True(relAdded.Succeeded, Describe(relAdded));
        sRel.SyncPages();
        Assert.Contains(sRel.DecodeTable("Parent").LogicalIndexes, li => li.Name.StartsWith(".r", StringComparison.Ordinal));

        SchemaOutcome parentAo = sRel.OpenWriter().SetFieldAppendOnly(
            sRel.Workspace,
            "Parent",
            "Notes",
            appendOnly: true,
            FixedDateBits,
            vhGuidOverride: vhGuid,
            vhTypeGuidOverride: vhTypeGuid,
            vhModifiedGuidOverride: vhModGuid,
            flatGuidOverride: flatGuid);
        Assert.True(parentAo.Succeeded, Describe(parentAo));
        sRel.SyncPages();

        SchemaOutcome parentDaoIdx = sRel.OpenWriter().CreateIndex(
            sRel.Workspace,
            new CreateIndexRequest("Parent", new NewIndex("IX_Code", ["Code"], PrimaryKey: false), SchemaRoute.Dao),
            FixedDateBits);
        Assert.True(parentDaoIdx.Succeeded, Describe(parentDaoIdx));
        sRel.SyncPages();
        TableDefinition finalParent = sRel.DecodeTable("Parent");
        Assert.Equal(4, finalParent.LogicalIndexes.Count);
        Assert.StartsWith(".r", finalParent.LogicalIndexes[0].Name, StringComparison.Ordinal);
        Assert.Equal("IX_Code", finalParent.LogicalIndexes[1].Name);
        Assert.Equal("PK_Parent", finalParent.LogicalIndexes[2].Name);
        Assert.StartsWith("VersionHistory_", finalParent.LogicalIndexes[3].Name, StringComparison.Ordinal);
    }

    [Fact]
    public void BUG_CRB_002_PreservesVacatedTailBytes_AcrossAddField_AliasedIndex_ComplexField_AndMemoAppendOnly()
    {
        byte[] sentinel = [0xDE, 0xAD, 0xBE, 0xEF, 0x13, 0x37, 0xCA, 0xFE, 0x42, 0x99, 0x55, 0xAA, 0x01, 0x23, 0x45, 0x67];

        byte[] baseImage;
        uint tdefPage;
        using (var setup = new TestSession(FreshAccdb()))
        {
            Assert.True(setup.OpenWriter().CreateTable(
                setup.Workspace,
                new CreateTableRequest(
                    "T",
                    [new NewField("Id", NewFieldType.Long), new NewField("K", NewFieldType.Long), new NewField("Notes", NewFieldType.Memo)],
                    SchemaRoute.Sql),
                FixedDateBits,
                FixedDateBits).Succeeded);
            setup.SyncPages();
            Assert.True(setup.OpenWriter().CreateIndex(setup.Workspace, new CreateIndexRequest("T", new NewIndex("IX_K", ["K"], PrimaryKey: false), SchemaRoute.Sql), FixedDateBits).Succeeded);
            setup.SyncPages();
            if (setup.Workspace.NeedsCloseCommit(setup.Cache))
            {
                Assert.Equal(MutationOpen.None, setup.Workspace.PublishCloseCommit(setup.Cache).Open);
            }
            tdefPage = setup.DecodeTable("T").FirstPage;
            baseImage = WithTailSentinel(setup.File.Snapshot(), tdefPage, sentinel);
        }

        using var s = new TestSession(baseImage);

        // 1. AddField (DAO) must accept preserved tail bytes (LiveTableDefMatchesStored) and preserve them.
        SchemaOutcome addScalar = s.OpenWriter().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Extra", NewFieldType.Long), SchemaRoute.Dao),
            FixedDateBits);
        Assert.True(addScalar.Succeeded, Describe(addScalar));
        s.SyncPages();
        Assert.Equal(sentinel, s.ReadCommittedPage(tdefPage).AsSpan(PageSize - sentinel.Length).ToArray());

        // 2. CompileCreateAliasedIndex (DAO alias sharing IX_K) must preserve tail bytes.
        SchemaOutcome addAlias = s.OpenWriter().CreateIndex(
            s.Workspace,
            new CreateIndexRequest("T", new NewIndex("IX_K_Alias", ["K"], PrimaryKey: false), SchemaRoute.Dao),
            FixedDateBits);
        Assert.True(addAlias.Succeeded, Describe(addAlias));
        s.SyncPages();
        Assert.Equal(sentinel, s.ReadCommittedPage(tdefPage).AsSpan(PageSize - sentinel.Length).ToArray());

        // 3. CompileAppendComplexField -> WriteTableDefAndUpdateDate must preserve tail bytes.
        SchemaOutcome addComplex = s.OpenWriter().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao, ComplexFlatGuid: Guid.Parse("A1B2C3D4-E5F6-4789-ABCD-0123456789AB")),
            FixedDateBits);
        Assert.True(addComplex.Succeeded, Describe(addComplex));
        s.SyncPages();
        Assert.Equal(sentinel, s.ReadCommittedPage(tdefPage).AsSpan(PageSize - sentinel.Length).ToArray());

        // 4. CompileMemoAppendOnly must preserve tail bytes.
        SchemaOutcome addAo = s.OpenWriter().SetFieldAppendOnly(
            s.Workspace,
            "T",
            "Notes",
            appendOnly: true,
            FixedDateBits,
            vhGuidOverride: Guid.Parse("11111111-2222-3333-4444-555555555555"),
            vhTypeGuidOverride: Guid.Parse("66666666-7777-8888-9999-AAAAAAAAAAAA"),
            vhModifiedGuidOverride: Guid.Parse("BBBBBBBB-CCCC-DDDD-EEEE-FFFFFFFFFFFF"),
            flatGuidOverride: Guid.Parse("01234567-89AB-CDEF-0123-456789ABCDEF"));
        Assert.True(addAo.Succeeded, Describe(addAo));
        s.SyncPages();
        Assert.Equal(sentinel, s.ReadCommittedPage(tdefPage).AsSpan(PageSize - sentinel.Length).ToArray());
    }

    // -------------------------------------------------------------------------
    // Bundle A2 (BUG-CRB-003): Unified overlay-aware MSysObjects.LvProp reading
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_003_OverlayAwareLvPropReaders_SeeUncommittedOverlay_AcrossMutateLoadAddFieldAndCheck()
    {
        using var s = new TestSession(FreshAccdb());
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("Id", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();
        if (s.Workspace.NeedsCloseCommit(s.Cache))
        {
            Assert.Equal(MutationOpen.None, s.Workspace.PublishCloseCommit(s.Cache).Open);
        }

        CatalogEntry tEntry = s.OpenCatalog().LocalTables(D).Single(e => e.Name == "T");

        // 1. Inside BeginTrans, append user property "PropA" into the transaction's uncommitted PrivateOverlay.
        s.Workspace.BeginTrans();
        var propA = new StoredProperty("PropA", 0x00, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes("ValA"));
        SchemaOutcome appendA = s.OpenWriter().MutateUserProperty(
            s.Workspace,
            tEntry.Root,
            "table 'T'",
            PropertySectionKind.ObjectValues,
            "",
            "PropA",
            propA,
            isAppend: true);
        Assert.True(appendA.Succeeded, Describe(appendA));

        // 2. Construct SchemaWriter with the uncommitted PrivateOverlay explicitly (even against a fresh coordinator
        // whose OverlayOf(cache) is null!) and verify MutateUserProperty reads PropA from _overlay instead of bypassing it.
        PrivateOverlay txnOverlay = s.Workspace.OverlayOf(s.Cache)!;
        using var peerWs = new TransactionCoordinator(new LockerId(99))
        {
            Publisher = new SimpleTarget(s.File),
            Scheduler = new ImmediateScheduler(),
            Clock = static () => TimeSpan.Zero,
        };
        SchemaWriter explicitOverlayWriter = s.OpenWriter(explicitOverlay: txnOverlay);
        SchemaOutcome dupInExplicitOverlay = explicitOverlayWriter.MutateUserProperty(
            peerWs,
            tEntry.Root,
            "table 'T'",
            PropertySectionKind.ObjectValues,
            "",
            "PropA",
            propA,
            isAppend: true);
        // Must detect PropA from _overlay and return DAO duplicate error 3367 instead of ignoring _overlay!
        Assert.Equal(3367, dupInExplicitOverlay.Refused?.Error);

        // 3. AddField inside BeginTrans with overlay: null on SchemaWriter must still see PropA via EffectiveOverlay(workspace)
        // and preserve it when appending column Extra's ColumnValues section.
        SchemaOutcome addInTxn = s.OpenWriter(useWorkspaceOverlay: false).AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Extra", NewFieldType.Long), SchemaRoute.Dao),
            FixedDateBits);
        Assert.True(addInTxn.Succeeded, Describe(addInTxn));

        CatalogEntry tAfterAddInTxn = s.OpenCatalog().LocalTables(D).Single(e => e.Name == "T");
        Assert.NotNull(tAfterAddInTxn.Properties);
        PropertyBlob? blobInTxn = PropertyBlob.Read(tAfterAddInTxn.Properties!, out _);
        Assert.NotNull(blobInTxn);
        Assert.Contains(blobInTxn!.Maps, m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => p.Name == "PropA"));
        Assert.Contains(blobInTxn.Maps, m => m.Kind == PropertySectionKind.ColumnValues && m.MapName == "Extra");

        // 4. Stage an uncommitted ValidationRule on a fresh table TChk inside an explicit overlay (disk has Null LvProp),
        // then verify TryLoadEditableTableLvProp (via SetTableValidationProperty) and PrepareCheckConstraintState
        // (via AddCheckConstraint) both read through the overlay.
        using var s2 = new TestSession(FreshAccdb());
        Assert.True(s2.OpenWriter().CreateTable(
            s2.Workspace,
            new CreateTableRequest("TChk", [new NewField("Id", NewFieldType.Long), new NewField("V", NewFieldType.Long)], SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s2.SyncPages();
        if (s2.Workspace.NeedsCloseCommit(s2.Cache))
        {
            Assert.Equal(MutationOpen.None, s2.Workspace.PublishCloseCommit(s2.Cache).Open);
        }
        CatalogEntry chkEntry = s2.OpenCatalog().LocalTables(D).Single(e => e.Name == "TChk");

        using PrivateOverlay customOverlay = s2.Cache.CreateOverlay(new LockerId(77));
        byte[] objPage = s2.ReadCommittedPage(chkEntry.Root.Page);
        TableDefinition objects = s2.OpenCatalog().ObjectTable;
        int lvOrd = objects.Columns.Select((c, i) => (c, i)).Single(x => x.c.Name == "LvProp").i;
        byte[] inlineValRule = PropertyBlob.Encode(
            ["ValidationRule"],
            [new PropertyMap(PropertySectionKind.ObjectValues, "", [new StoredProperty("ValidationRule", 0x00, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes("[V]>0"))])]);
        byte[] lvInlineField = new byte[12 + inlineValRule.Length];
        BinaryPrimitives.WriteInt32LittleEndian(lvInlineField.AsSpan(0, 4), inlineValRule.Length);
        lvInlineField[3] = 0x80; // Inline flag
        inlineValRule.CopyTo(lvInlineField.AsSpan(12));
        SlotView sv = DataPages.CheckedSlot(objPage, chkEntry.Root.Row, D, out _)!.Value;
        Assert.True(RowEnvelope.TryOpen(objPage.AsSpan(sv.Start, sv.End - sv.Start), D, out RowEnvelope env, out _));
        int knownFixed = objects.KnownFixedEnd(env.ColumnCount, D);
        var fields = new EncodedField[objects.Columns.Count];
        for (int i = 0; i < objects.Columns.Count; i++)
        {
            if (i == lvOrd)
            {
                fields[i] = EncodedField.OfBytes(lvInlineField);
            }
            else
            {
                FieldRead fr = env.ReadField(objects.Columns[i], knownFixed);
                fields[i] = fr.Outcome == FieldOutcome.Bytes
                    ? EncodedField.OfBytes(objPage.AsSpan(sv.Start + fr.Start, fr.End - fr.Start).ToArray())
                    : EncodedField.Null;
            }
        }
        Assert.True(RowEncoder.TryEncode(objects, fields, D, out byte[]? encodedRow, out _));
        Assert.True(DataPages.TryReplaceRow(objPage, chkEntry.Root.Row, encodedRow!, D, out _));
        Assert.True(customOverlay.Edit(chkEntry.Root.Page, new WholePage(objPage)).Succeeded);

        // 4a. TryLoadEditableTableLvProp (called by SetTableValidationProperty): adding ValidationText with customOverlay
        // must preserve ValidationRule from customOverlay alongside ValidationText!
        SchemaWriter loadOverlayWriter = s2.OpenWriter(explicitOverlay: customOverlay);
        SchemaOutcome setValText = loadOverlayWriter.SetTableValidationProperty(
            s2.Workspace,
            "TChk",
            FieldValidationProperty.ValidationText,
            "V must be positive",
            FixedDateBits);
        Assert.True(setValText.Succeeded, Describe(setValText));
        s2.SyncPages();

        CatalogEntry afterValText = s2.OpenCatalog().LocalTables(D).Single(e => e.Name == "TChk");
        PropertyBlob? valTextBlob = PropertyBlob.Read(afterValText.Properties!, out _);
        Assert.NotNull(valTextBlob);
        Assert.Contains(valTextBlob!.Maps, m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => p.Name == "ValidationRule"));
        Assert.Contains(valTextBlob.Maps, m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => p.Name == "ValidationText"));

        // 4b. PrepareCheckConstraintState (called by AddCheckConstraint): on a fresh DB + table TChk2 whose committed disk
        // LvProp is Null while customOverlay2 carries ValidationRule, AddCheckConstraint must read ValidationRule from
        // customOverlay2 and merge it alongside CheckConstraints!
        using var s3 = new TestSession(FreshAccdb());
        Assert.True(s3.OpenWriter().CreateTable(
            s3.Workspace,
            new CreateTableRequest("TChk2", [new NewField("Id", NewFieldType.Long), new NewField("V", NewFieldType.Long)], SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s3.SyncPages();
        if (s3.Workspace.NeedsCloseCommit(s3.Cache))
        {
            Assert.Equal(MutationOpen.None, s3.Workspace.PublishCloseCommit(s3.Cache).Open);
        }
        CatalogEntry chk2Entry = s3.OpenCatalog().LocalTables(D).Single(e => e.Name == "TChk2");
        TableDefinition objects3 = s3.OpenCatalog().ObjectTable;
        using PrivateOverlay customOverlay2 = s3.Cache.CreateOverlay(new LockerId(78));
        byte[] objPage2 = s3.ReadCommittedPage(chk2Entry.Root.Page);
        SlotView sv2 = DataPages.CheckedSlot(objPage2, chk2Entry.Root.Row, D, out _)!.Value;
        Assert.True(RowEnvelope.TryOpen(objPage2.AsSpan(sv2.Start, sv2.End - sv2.Start), D, out RowEnvelope env2, out _));
        int knownFixed2 = objects3.KnownFixedEnd(env2.ColumnCount, D);
        var fields2 = new EncodedField[objects3.Columns.Count];
        for (int i = 0; i < objects3.Columns.Count; i++)
        {
            if (i == lvOrd)
            {
                fields2[i] = EncodedField.OfBytes(lvInlineField);
            }
            else
            {
                FieldRead fr = env2.ReadField(objects3.Columns[i], knownFixed2);
                fields2[i] = fr.Outcome == FieldOutcome.Bytes
                    ? EncodedField.OfBytes(objPage2.AsSpan(sv2.Start + fr.Start, fr.End - fr.Start).ToArray())
                    : EncodedField.Null;
            }
        }
        Assert.True(RowEncoder.TryEncode(objects3, fields2, D, out byte[]? encodedRow2, out _));
        Assert.True(DataPages.TryReplaceRow(objPage2, chk2Entry.Root.Row, encodedRow2!, D, out _));
        Assert.True(customOverlay2.Edit(chk2Entry.Root.Page, new WholePage(objPage2)).Succeeded);

        SchemaWriter chkOverlayWriter = s3.OpenWriter(explicitOverlay: customOverlay2);
        SchemaOutcome addCheck = chkOverlayWriter.AddCheckConstraint(
            s3.Workspace,
            new AddCheckConstraintRequest("TChk2", "CK_V_POS", "V", "V > 0", SchemaRoute.Ado),
            FixedDateBits,
            FixedDateBits);
        Assert.True(addCheck.Succeeded, Describe(addCheck));
        s3.SyncPages();

        CatalogEntry chk2After = s3.OpenCatalog().LocalTables(D).Single(e => e.Name == "TChk2");
        PropertyBlob? chk2Blob = PropertyBlob.Read(chk2After.Properties!, out _);
        Assert.NotNull(chk2Blob);
        Assert.Contains(chk2Blob!.Maps, m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => p.Name == "ValidationRule"));
        Assert.Contains(chk2Blob.Maps, m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => p.Name == "CheckConstraints"));

        // 5. Consistent env.ColumnCount != objects.MaxColumns validation across TryReadTableLvProp / AddField /
        // TryLoadEditableTableLvProp / MutateUserProperty / PrepareCheckConstraintState: a truncated MSysObjects row
        // header (ColumnCount = MaxColumns - 1) in an overlay must be refused consistently by all LvProp readers.
        using PrivateOverlay truncatedOverlay = s2.Cache.CreateOverlay(new LockerId(79));
        byte[] truncPage = s2.ReadCommittedPage(chkEntry.Root.Page);
        SlotView truncSlot = DataPages.CheckedSlot(truncPage, chkEntry.Root.Row, D, out _)!.Value;
        ushort origCols = BinaryPrimitives.ReadUInt16LittleEndian(truncPage.AsSpan(truncSlot.Start, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(truncPage.AsSpan(truncSlot.Start, 2), (ushort)(origCols - 1));
        Assert.True(truncatedOverlay.Edit(chkEntry.Root.Page, new WholePage(truncPage)).Succeeded);

        CatalogSnapshot truncCat = s2.OpenCatalog();
        var truncWriter = new SchemaWriter(s2.Cache, D, truncCat, s2.EffectivePages, Sort, truncatedOverlay);
        SchemaOutcome truncAdd = truncWriter.AddField(
            s2.Workspace,
            new AddFieldRequest("TChk", new NewField("More", NewFieldType.Long), SchemaRoute.Dao),
            FixedDateBits);
        Assert.False(truncAdd.Succeeded);
        Assert.Contains($"records {origCols - 1} of {objects.MaxColumns} columns", truncAdd.Refused?.NotWritten, StringComparison.Ordinal);

        SchemaOutcome truncVal = truncWriter.SetTableValidationProperty(
            s2.Workspace,
            "TChk",
            FieldValidationProperty.ValidationText,
            "Bad",
            FixedDateBits);
        Assert.False(truncVal.Succeeded);
        Assert.Contains($"records {origCols - 1} of {objects.MaxColumns} columns", truncVal.Refused?.NotWritten, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Bundle B (BUG-CRB-007): PooledCloseObligations completeness & PublishCloseCommit cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_007_TransferAndAdoptCloseObligations_PreservesSplitDeferredCloseEdits_TwoCommitsAtClose()
    {
        using var s = new TestSession(FreshAccdb());
        using var survivor = new TransactionCoordinator(new LockerId(2))
        {
            Publisher = new SimpleTarget(s.File),
            Scheduler = new ImmediateScheduler(),
            Clock = static () => TimeSpan.Zero,
        };

        // Two rolled-back catalog-creating DDL operations inside BeginTrans produce _deferredCloseEdits,
        // _releaseAtClose, AND _splitDeferredCloseEdits (r-q53/txnddl-commit-rollback-accdb: +2 commits at Close).
        s.Workspace.BeginTrans();
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("RB1", [new NewField("Id", NewFieldType.Long)], SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("RB2", [new NewField("Id", NewFieldType.Long)], SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits).Succeeded);
        ResolutionOutcome rolledBack = s.Workspace.Rollback();
        Assert.True(rolledBack.Succeeded, rolledBack.Detail);

        var pooled = new PooledCloseObligations();
        s.Workspace.TransferCloseObligationsTo(s.Cache, pooled);
        Assert.True(pooled.HasWork);
        Assert.True(pooled.SplitDeferredCloseEdits);
        Assert.NotEmpty(pooled.DeferredCloseEdits);
        Assert.NotEmpty(pooled.ReleaseAtClose);

        survivor.AdoptCloseObligations(s.Cache, pooled);
        Assert.False(pooled.HasWork);
        Assert.False(pooled.SplitDeferredCloseEdits);

        ushort counterBefore = s.SharedCommitCounter();
        int pubsBefore = survivor.Publications.Count;
        (MutationOpen closeOpen, string? closeDetail) = survivor.PublishCloseCommit(s.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        Assert.Equal(pubsBefore + 2, survivor.Publications.Count);
        Assert.Equal((ushort)(counterBefore + 2), s.SharedCommitCounter());
        Assert.False(survivor.NeedsCloseCommit(s.Cache));
    }

    [Fact]
    public void BUG_CRB_007_TransferAndAdoptCloseObligations_PreservesReservedGap_AndAccumulatesRollbackDeltas_WithCacheIsolation()
    {
        using var s1 = new TestSession(FreshAccdb(), lockerId: 1);
        using var s2 = new TestSession(FreshAccdb(), lockerId: 2);
        using var survivor = new TransactionCoordinator(new LockerId(3))
        {
            Publisher = new SimpleTarget(s1.File),
            Scheduler = new ImmediateScheduler(),
            Clock = static () => TimeSpan.Zero,
        };

        // Record reserved-page rollback on s1.Workspace for BOTH s1.Cache and s2.Cache (testing cache isolation).
        s1.Workspace.RecordReservedPageRollback(s1.Cache, [40], [(2u, [0])]);
        s1.Workspace.RecordReservedPageRollback(s2.Cache, [41], [(2u, [1])]);
        Assert.True(s1.Workspace.AllowNonContiguousReserved(s1.Cache));
        Assert.True(s1.Workspace.AllowNonContiguousReserved(s2.Cache));

        // Seed survivor with an existing UniqueEntryCount rollback carry on page 2 (physical index 1 = ParentIdName) as well so we verify accumulation!
        survivor.RecordReservedPageRollback(s1.Cache, [], [(2u, [1])]);

        var pooled = new PooledCloseObligations();
        s1.Workspace.TransferCloseObligationsTo(s1.Cache, pooled);

        // s1.Cache transferred cleanly; s2.Cache must remain untouched on s1.Workspace!
        Assert.False(s1.Workspace.AllowNonContiguousReserved(s1.Cache));
        Assert.True(s1.Workspace.AllowNonContiguousReserved(s2.Cache));
        Assert.True(pooled.PendingReservedGap);
        Assert.True(pooled.PendingDdlRollbackUniqueEntryCounts.TryGetValue(2u, out List<int>? uq) && uq.SequenceEqual([0]));

        // Simulate a second closing coordinator also transferring a row-count + unique-count delta for page 2 into the same pooled bag.
        pooled.PendingDdlRollbackRowCountDeltas[2u] = 1;
        pooled.PendingDdlRollbackUniqueEntryCounts[2u].Add(0);

        survivor.AdoptCloseObligations(s1.Cache, pooled);
        Assert.False(pooled.HasWork);
        Assert.Empty(pooled.PendingDdlRollbackRowCountDeltas);
        Assert.Empty(pooled.PendingDdlRollbackUniqueEntryCounts);
        Assert.True(survivor.AllowNonContiguousReserved(s1.Cache));
        Assert.True(survivor.NeedsCloseCommit(s1.Cache));

        // Verify survivor's adopted rollback deltas actually apply onto page 2 (MSysObjects TableDef) on the next depth-0 edit!
        uint objectsPage = s1.OpenCatalog().ObjectTable.FirstPage;
        Assert.Equal(2u, objectsPage);
        uint rowCountBefore = s1.OpenCatalog().ObjectTable.RowCount;
        uint idx0UqBefore = s1.OpenCatalog().ObjectTable.PhysicalIndexes[0].UniqueEntryCount;
        uint idx1UqBefore = s1.OpenCatalog().ObjectTable.PhysicalIndexes[1].UniqueEntryCount;

        // Clear synthetic pending rolled-back page 40 first so CreateTable doesn't reject unallocated page 40;
        // row-count and unique-entry-count carry deltas remain active on survivor.
        survivor.SetPendingRolledBackPages(s1.Cache, []);
        SchemaWriter survWriter = new(s1.Cache, D, s1.OpenCatalog(), s1.EffectivePages, Sort);
        SchemaOutcome ct = survWriter.CreateTable(
            survivor,
            new CreateTableRequest("Carried", [new NewField("Id", NewFieldType.Long)], SchemaRoute.Sql),
            FixedDateBits,
            FixedDateBits);
        Assert.True(ct.Succeeded, Describe(ct));
        s1.SyncPages();

        TableDefinition objectsAfter = s1.OpenCatalog().ObjectTable;
        // CreateTable adds +1 row to MSysObjects PLUS our carried +1 row-count delta = +2!
        Assert.Equal(rowCountBefore + 2, objectsAfter.RowCount);
        // UniqueEntryCount on physical index 0 got +1 from CreateTable + 2 carried increments = +3; index 1 got +1 from CreateTable + 1 carried = +2.
        Assert.Equal(idx0UqBefore + 3, objectsAfter.PhysicalIndexes[0].UniqueEntryCount);
        Assert.Equal(idx1UqBefore + 2, objectsAfter.PhysicalIndexes[1].UniqueEntryCount);
    }

    [Fact]
    public void BUG_CRB_007_PublishCloseCommit_AfterFlushDeferredCatalogCommit_DoesNotSkipReservedExtent_AndClearsCloseState()
    {
        // Case A: DeferredCatalogCommit + non-commit session state (_pendingReservedGap) -> flushes deferred commit (+1),
        // takes early return (no extra commit), AND calls ClearCloseState so _pendingReservedGap is cleared.
        using (var s = new TestSession(FreshAccdb()))
        {
            uint tdefPage = 2;
            s.Workspace.SetDeferredCatalogCommit(
                s.Cache,
                new DeferredCatalogCommit(
                    [new PageEdit(tdefPage, NoOpPageDelta.Instance, PageRole.Catalog)],
                    [new LockResource(tdefPage, LockPurpose.TableDef)],
                    Kind: DeferredCatalogCommitKind.TableDefAppend,
                    QueuedAt: TimeSpan.Zero,
                    PendingTableDefPage: tdefPage));
            // Add non-commit state (_pendingReservedGap via RecordReservedPageRollback then clearing pending pages).
            s.Workspace.RecordReservedPageRollback(s.Cache, [40], []);
            s.Workspace.SetPendingRolledBackPages(s.Cache, []);
            Assert.True(s.Workspace.AllowNonContiguousReserved(s.Cache));

            ushort counterBefore = s.SharedCommitCounter();
            (MutationOpen open, string? detail) = s.Workspace.PublishCloseCommit(s.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            Assert.Equal((ushort)(counterBefore + 1), s.SharedCommitCounter());
            Assert.False(s.Workspace.NeedsCloseCommit(s.Cache));
            Assert.False(s.Workspace.AllowNonContiguousReserved(s.Cache));
        }

        // Case B: DeferredCatalogCommit + _reservedExtent (with empty _releaseAtClose) -> must NOT early-return before
        // emitting the reserved-extent close commit and clearing _reservedExtent!
        using (var s = new TestSession(FreshAccdb()))
        {
            // Trigger _reservedExtent via AdoptCloseObligations + queue a DeferredCatalogCommit.
            var obligations = new PooledCloseObligations { ReservedExtent = true };
            s.Workspace.AdoptCloseObligations(s.Cache, obligations);
            uint tdefPage = 2;
            s.Workspace.SetDeferredCatalogCommit(
                s.Cache,
                new DeferredCatalogCommit(
                    [new PageEdit(tdefPage, NoOpPageDelta.Instance, PageRole.Catalog)],
                    [new LockResource(tdefPage, LockPurpose.TableDef)],
                    Kind: DeferredCatalogCommitKind.TableDefAppend,
                    QueuedAt: TimeSpan.Zero,
                    PendingTableDefPage: tdefPage));

            ushort counterBefore = s.SharedCommitCounter();
            (MutationOpen open, string? detail) = s.Workspace.PublishCloseCommit(s.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            // +1 for flushing DeferredCatalogCommit, +1 for the reserved-extent closing commit.
            Assert.Equal((ushort)(counterBefore + 2), s.SharedCommitCounter());
            Assert.False(s.Workspace.NeedsCloseCommit(s.Cache));
        }
    }
}
