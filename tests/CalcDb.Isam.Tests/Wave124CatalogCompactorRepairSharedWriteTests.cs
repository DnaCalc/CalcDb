using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Corpus;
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
/// Wave 124 Track 2 (<c>BUG-CRB-080</c>, <c>BUG-CRB-085</c>, Wave 123 Gate 4 <see cref="PageAllocator.CanFree"/>)
/// regression tests for <see cref="SharedWriteCoordinator"/>, <see cref="DatabaseCompactor"/>,
/// <see cref="DamageClassifier"/>, <see cref="ConservativeRepairer"/>, and <see cref="SchemaWriter"/>.
/// </summary>
public sealed class Wave124CatalogCompactorRepairSharedWriteTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedDateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
    private static readonly LockerId LockerA = new(301);

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1: SharedWriteCoordinator pre-growth extent -> ResizeExtent + Append
    // -------------------------------------------------------------------------

    [Fact]
    public void SharedWriteCoordinator_PreparePublicationProgram_passes_preGrowth_extent_and_emits_ResizeExtent_for_appended_pages()
    {
        byte[] image = BuildBaseDatabaseImage(pageCount: 4);
        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 4, (ulong)image.Length), file.Incarnation, PageSize, 16);
        cache.NoteExtent(4);

        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        var patchPage1 = new BytePatch(64, [0xAA, 0xBB, 0xCC, 0xDD]);
        Assert.True(overlay.Edit(1, patchPage1).Succeeded);

        byte[] newPage4 = new byte[PageSize];
        newPage4[0] = 0x01;
        newPage4[1] = 0x01;
        Assert.True(overlay.Edit(4, new WholePage(newPage4)).Succeeded);

        PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 12401,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlay,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = new LocalLockManager(),
            PublicationGate = new ExternalPublicationGate(),
            LockBudget = new LockBudgetPolicy(),
            Scheduler = new ImmediateScheduler(),
            Receipts = new AcceptedSemanticReceipts(),
            ProgramPolicy = ProgramPolicy.CrashOrderData,
            PageRoles = new Dictionary<ulong, PageRole>
            {
                [1] = PageRole.Data,
                [4] = PageRole.Data,
            },
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(1, 0),
                    DataPage = 1,
                    PageDeltas = [patchPage1],
                },
            ],
        });

        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        using PreparedParticipantProgram prepared = prep.Prepared!;

        // Post-growth extent is 5 pages; pre-growth extent passed to NativeProgram.Compile was 4 pages so
        // page 4 compiles as PageOrigin.Append with EffectKind.ResizeExtent BEFORE page 4 and page 4 BEFORE existing page 1!
        Assert.Equal(5UL * PageSize, prepared.FileExtent);
        Assert.Equal(5UL * PageSize, prepared.Program.ExtentAfter);

        IReadOnlyList<NativeEffect> effects = prepared.Program.Effects;
        int resizeIdx = -1;
        int page4Idx = -1;
        int page1Idx = -1;
        for (int i = 0; i < effects.Count; i++)
        {
            if (effects[i].Kind == EffectKind.ResizeExtent)
            {
                resizeIdx = i;
            }
            else if (effects[i].Kind == EffectKind.Transfer)
            {
                if (effects[i].PageNumber == 4)
                {
                    page4Idx = i;
                    Assert.Equal(PageOrigin.Append, effects[i].Origin);
                }
                else if (effects[i].PageNumber == 1)
                {
                    page1Idx = i;
                    Assert.Equal(PageOrigin.Existing, effects[i].Origin);
                }
            }
        }

        Assert.True(resizeIdx >= 0, "Expected EffectKind.ResizeExtent for newly appended page 4.");
        Assert.True(page4Idx > resizeIdx, "Append transfer for page 4 must follow ResizeExtent.");
        Assert.True(page1Idx > page4Idx, "NewTargetsFirst must schedule appended page 4 before existing page 1.");

        // Gate 4 M3: On a fresh PageCache where NoteExtent was NEVER called (KnownExtentPages == 0),
        // a WholePage rewrite of existing page 2 must still resolve source extent (4 pages) and compile as
        // PageOrigin.Existing with ZERO spurious EffectKind.ResizeExtent!
        var freshCache = new PageCache(new FilePageSource(file, PageSize, 4, (ulong)image.Length), file.Incarnation, PageSize, 16);
        Assert.Equal(0UL, freshCache.KnownExtentPages);
        using PrivateOverlay freshOverlay = freshCache.CreateOverlay(new LockerId(302));
        byte[] rewritePage2 = new byte[PageSize];
        rewritePage2[0] = 0x02;
        rewritePage2[1] = 0x01;
        Assert.True(freshOverlay.Edit(2, new WholePage(rewritePage2)).Succeeded);

        PrepareProgramResult existingPrep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 124011,
            LockerId = new LockerId(302),
            OwnerIncarnation = 1,
            Cache = freshCache,
            Overlay = freshOverlay,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = new LocalLockManager(),
            PublicationGate = new ExternalPublicationGate(),
            LockBudget = new LockBudgetPolicy(),
            Scheduler = new ImmediateScheduler(),
            Receipts = new AcceptedSemanticReceipts(),
            ProgramPolicy = ProgramPolicy.CrashOrderData,
            PageRoles = new Dictionary<ulong, PageRole> { [2] = PageRole.Catalog },
            AcceptedDeltas = [],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, existingPrep.Status);
        using PreparedParticipantProgram existingProgram = existingPrep.Prepared!;
        Assert.Equal(4UL * PageSize, existingProgram.FileExtent);
        Assert.DoesNotContain(existingProgram.Program.Effects, e => e.Kind == EffectKind.ResizeExtent);
        NativeEffect page2Transfer = Assert.Single(existingProgram.Program.Effects, e => e.Kind == EffectKind.Transfer && e.PageNumber == 2);
        Assert.Equal(PageOrigin.Existing, page2Transfer.Origin);
    }

    // -------------------------------------------------------------------------
    // Bundle 1.2: SharedWriteCoordinator decodes PageCache.Codec & re-encodes PreparedUnit
    // -------------------------------------------------------------------------

    [Fact]
    public void SharedWriteCoordinator_decodes_cache_Codec_for_optimistic_check_deltas_btree_and_reencodes_PreparedUnit()
    {
        const uint tdefPage = 1;
        const uint leafPage = 2;
        const uint dataPage = 3;

        byte[] plainImage = BuildBaseDatabaseImage(pageCount: 4);
        WriteTableDefPage(plainImage.AsSpan((int)tdefPage * PageSize, PageSize), nextPage: 0);
        WriteLeafIndexPage(plainImage.AsSpan((int)leafPage * PageSize, PageSize), tdefPage, [(10, dataPage, 0)]);
        byte[] initialRow = [0x01, 0x00, 10, 0, 0, 0];
        WriteMinimalDataPage(plainImage.AsSpan((int)dataPage * PageSize, PageSize), tdefPage, initialRow);
        SlotView row0Slot = DataPages.CheckedSlot(plainImage.AsSpan((int)dataPage * PageSize, PageSize), 0, D, out _)!.Value;

        // Encrypt pages 1..3 with Jet 4 RC4 cipher wired ONLY into PageCache.Codec (request.PageCodec == null!).
        var jet4Cipher = new Jet4Rc4PageCipher([0x12, 0x34, 0x56, 0x78]);
        var codec = new FormatCipherPageCodecAdapter(jet4Cipher);
        byte[] storedImage = plainImage.ToArray();
        for (ulong p = 1; p < 4; p++)
        {
            codec.Encode(p, plainImage.AsSpan((int)p * PageSize, PageSize), storedImage.AsSpan((int)p * PageSize, PageSize));
        }

        // Verify stored ciphertext differs from decoded plaintext on disk.
        Assert.False(storedImage.AsSpan((int)dataPage * PageSize, PageSize).SequenceEqual(plainImage.AsSpan((int)dataPage * PageSize, PageSize)));

        using var file = new MemoryDatabaseFile(storedImage, PageSize);
        var cache = new PageCache(
            new FilePageSource(file, PageSize, 4, (ulong)storedImage.Length),
            file.Incarnation,
            PageSize,
            16,
            codec: codec);
        cache.NoteExtent(4);

        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        var rowPatch = new BytePatch(row0Slot.Start + 2, [20, 0, 0, 0]);
        Assert.True(overlay.Edit(dataPage, rowPatch).Succeeded);

        byte[] newEntry = EncodeInt32LeafEntry(20, dataPage, 1);
        byte[] newKey = newEntry[..5];
        var physIdx = new PhysicalIndex(0, [new IndexColumn(0, Ascending: true, Flags: 0)], new RowLocator(1, 0), leafPage, Flags: 0x01, UniqueEntryCount: 1);

        // 1. Wrong decoded optimistic original must trigger 3197 keeping EditMode = 1.
        var badOriginal = new OptimisticOriginalState
        {
            RowRoot = new RowId(dataPage, 0),
            RowOffset = row0Slot.Start,
            OriginalRowBytes = [0x01, 0x00, 99, 0, 0, 0],
            IsOptimistic = true,
        };
        PrepareProgramResult conflict = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 12402,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlay,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = new LocalLockManager(),
            PublicationGate = new ExternalPublicationGate(),
            LockBudget = new LockBudgetPolicy(),
            Scheduler = new ImmediateScheduler(),
            Receipts = new AcceptedSemanticReceipts(),
            PageCodec = null, // Exercises request.Cache.Codec directly!
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(dataPage, 0),
                    DataPage = dataPage,
                    OptimisticOriginal = badOriginal,
                    PageDeltas = [rowPatch],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Failure, conflict.Status);
        Assert.Equal(MutationError.WriteConflict, conflict.Error?.Number);
        Assert.Equal(1, badOriginal.EditMode);

        // 2. Matching decoded optimistic original + decoded BytePatch + TraverseFromRoot B-tree leaf update succeeds,
        //    leaving RebasedPageImages decoded and PreparedUnit revisions re-encoded as stored ciphertext!
        var goodOriginal = new OptimisticOriginalState
        {
            RowRoot = new RowId(dataPage, 0),
            RowOffset = row0Slot.Start,
            OriginalRowBytes = initialRow,
            IsOptimistic = true,
        };
        PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 12403,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlay,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = new LocalLockManager(),
            PublicationGate = new ExternalPublicationGate(),
            LockBudget = new LockBudgetPolicy(),
            Scheduler = new ImmediateScheduler(),
            Receipts = new AcceptedSemanticReceipts(),
            PageCodec = null,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(dataPage, 0),
                    DataPage = dataPage,
                    OptimisticOriginal = goodOriginal,
                    PageDeltas = [rowPatch],
                    IndexDeltas =
                    [
                        new IndexClosureDelta
                        {
                            PhysicalIndex = physIdx,
                            TableDefPage = tdefPage,
                            TargetLeafPage = 0,
                            TraverseFromRoot = true,
                            IsUnique = true,
                            NewKeyBytes = newKey,
                            NewEntry = newEntry,
                        },
                    ],
                },
            ],
        });

        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        using PreparedParticipantProgram prepared = prep.Prepared!;
        Assert.Equal(0, goodOriginal.EditMode);

        // RebasedPageImages holds decoded plaintext; PreparedUnit holds re-encoded ciphertext.
        Assert.Equal(20, BinaryPrimitives.ReadInt32LittleEndian(prepared.RebasedPageImages[dataPage].AsSpan(row0Slot.Start + 2, 4)));

        PreparedRevision dataRev = prepared.Unit.Revisions.Single(r => r.PageNumber == dataPage);
        PreparedRevision leafRev = prepared.Unit.Revisions.Single(r => r.PageNumber == leafPage);
        Assert.False(dataRev.StoredImage.Span.SequenceEqual(prepared.RebasedPageImages[dataPage]));
        Assert.False(leafRev.StoredImage.Span.SequenceEqual(prepared.RebasedPageImages[leafPage]));

        byte[] roundTrippedData = new byte[PageSize];
        codec.Decode(dataPage, dataRev.StoredImage.Span, roundTrippedData);
        Assert.True(roundTrippedData.AsSpan().SequenceEqual(prepared.RebasedPageImages[dataPage]));

        byte[] roundTrippedLeaf = new byte[PageSize];
        codec.Decode(leafPage, leafRev.StoredImage.Span, roundTrippedLeaf);
        Assert.True(roundTrippedLeaf.AsSpan().SequenceEqual(prepared.RebasedPageImages[leafPage]));
        IndexPage? decodedLeaf = IndexPages.Decode(roundTrippedLeaf, D, out string? leafErr);
        Assert.NotNull(decodedLeaf);
        Assert.Null(leafErr);
        Assert.Equal(2, decodedLeaf!.Count);
    }

    // -------------------------------------------------------------------------
    // Bundle 2.1: DatabaseCompactor ACE-compliant 69-byte Type-1 usage maps (>= 512 pages)
    // -------------------------------------------------------------------------

    [Fact]
    public void DatabaseCompactor_promotes_512Plus_page_database_and_wide_table_map_to_69byte_Type1_and_passes_VerifyStandalone()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(empty);
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "BigPages",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("P1", NewFieldType.Text, Size: 255),
                    new NewField("P2", NewFieldType.Text, Size: 255),
                    new NewField("P3", NewFieldType.Text, Size: 255),
                    new NewField("P4", NewFieldType.Text, Size: 255),
                ],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_BigPages", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        session.Close();

        // Insert 1,100 rows x ~1,040 bytes/row (ASCII compressed ~255*4 = 1020 B + overhead -> 2 rows/page -> ~550 data pages -> ~600 total pages!).
        // Using non-ASCII char '\u0100' prevents Jet compression so 4x255 UTF-16 chars = 2,040 B/row -> 1 row/page -> 530 rows = 530+ data pages!
        string wideText = new('\u0100', 255);
        InsertWideRows(session, "BigPages", rowCount: 530, [wideText, wideText, wideText, wideText]);
        session.Close();

        byte[] wideImage = session.Snapshot();
        Assert.True(wideImage.Length / PageSize >= 530, $"Expected >= 530 source pages, got {wideImage.Length / PageSize}");

        // Compact the >= 512-page ACCDB and verify ACE-compliant 69-byte Type-1 maps!
        CompactResult compacted = DatabaseCompactor.Compact(
            wideImage,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
            D);
        Assert.True(compacted.Succeeded, compacted.Detail);
        Assert.NotNull(compacted.Image);
        byte[] dst = compacted.Image!;
        int dstPageCount = dst.Length / PageSize;
        Assert.True(dstPageCount >= 530, $"Expected compacted image >= 530 pages, got {dstPageCount}");

        // 1. Page 1 slot 0: ACE 69-byte Type-1 (0x01) reference declaration backed by 0x05 0x01 bitmap page.
        ReadOnlySpan<byte> page1 = dst.AsSpan(1 * PageSize, PageSize);
        SlotView p1Slot0 = DataPages.CheckedSlot(page1, 0, D, out string? p1SlotErr)!.Value;
        Assert.Null(p1SlotErr);
        Assert.Equal(69, p1Slot0.Length);
        MapDeclaration p1Decl = MapDeclaration.Decode(page1.Slice(p1Slot0.Start, p1Slot0.Length), D, out string? p1DeclErr)!;
        Assert.Null(p1DeclErr);
        Assert.Equal((byte)0x01, p1Decl.Type);
        Assert.Equal(17, p1Decl.BitmapPages.Count);
        uint globalBmpPage = p1Decl.BitmapPages[0];
        Assert.InRange(globalBmpPage, 2u, (uint)(dstPageCount - 1));
        ReadOnlySpan<byte> globalBmp = dst.AsSpan((int)globalBmpPage * PageSize, PageSize);
        Assert.Equal((byte)0x05, globalBmp[0]);
        Assert.Equal((byte)0x01, globalBmp[1]);
        // Polarity: 0 = allocated for [0, dstPageCount), 1 = free for [dstPageCount, 32736).
        for (int p = 0; p < dstPageCount; p++)
        {
            Assert.Equal(0, (globalBmp[4 + (p / 8)] >> (p % 8)) & 1);
        }
        Assert.Equal(1, (globalBmp[4 + (dstPageCount / 8)] >> (dstPageCount % 8)) & 1);

        // 2. BigPages OwnedMap: promoted to 69-byte Type-1 (0x01) reference declaration with 1 = owned polarity.
        using var dstMem = new MemoryDatabaseFile(dst, PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, PageSize, 256);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
        CatalogEntry dstBig = dstCat.LocalTables(D).Single(t => t.Name == "BigPages");
        TableDefinition dstBigDef = DecodeTableDef(dst, (uint)dstBig.Id);
        ReadOnlySpan<byte> bigMapPage = dst.AsSpan((int)dstBigDef.OwnedMap.Page * PageSize, PageSize);
        SlotView ownedSlot = DataPages.CheckedSlot(bigMapPage, dstBigDef.OwnedMap.Row, D, out _)!.Value;
        Assert.Equal(69, ownedSlot.Length);
        MapDeclaration ownedDecl = MapDeclaration.Decode(bigMapPage.Slice(ownedSlot.Start, ownedSlot.Length), D, out _)!.ValueOrThrow();
        Assert.Equal((byte)0x01, ownedDecl.Type);
        Assert.Equal(17, ownedDecl.BitmapPages.Count);

        // 3. NativeImageInspector.VerifyStandalone must report ZERO findings on the >= 512-page compacted database!
        NativeImageReport standalone = NativeImageInspector.VerifyStandalone(dst, D);
        Assert.Empty(standalone.Findings);
    }

    // -------------------------------------------------------------------------
    // Bundle 2.2: ConservativeRepairer Pass 2 FK-index suppression -> FilterRelationships
    // -------------------------------------------------------------------------

    [Fact]
    public void ConservativeRepairer_Pass2_FK_suppression_strips_MSysRelationships_even_when_both_tables_survive()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(empty);
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Parent",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Parent", ["ID"], PrimaryKey: true)]),
            FixedDateBits, FixedDateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Child",
                [new NewField("CID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Child", ["CID"], PrimaryKey: true)],
                ForeignKey: new NewForeignKey("FK_Child_Parent", ["PID"], "Parent", ["ID"])),
            FixedDateBits, FixedDateBits).Succeeded);
        session.Close();

        byte[] clean = session.Snapshot();

        // Corrupt Parent's PK index page owner so with AllowIndexRebuildOnVerifiedRows=false:
        // - BOTH Parent and Child tables survive (suppressedNames is empty!),
        // - Parent's PK index is suppressed in Pass 1,
        // - Child's FK LogicalIndex "FK_Child_Parent" is suppressed in Pass 2,
        // - FilterRelationships MUST strip the MSysRelationships row for "FK_Child_Parent"!
        using var cleanMem = new MemoryDatabaseFile(clean, PageSize);
        var cleanCache = new PageCache(cleanMem, cleanMem.Incarnation, PageSize, 64);
        CatalogSnapshot cleanCat = CatalogBootstrap.Open(cleanCache, D, cleanMem.PageCount, out _, readProperties: false)!;
        CatalogEntry parentEntry = cleanCat.LocalTables(D).Single(t => t.Name == "Parent");
        TableDefinition parentDef = DecodeTableDef(clean, (uint)parentEntry.Id);
        uint parentPkRoot = parentDef.PhysicalIndexes[0].RootPage;

        byte[] damaged = [.. clean];
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan((int)(parentPkRoot * PageSize) + D.IndexPage.Owner.Offset), 9999u);

        ConservativeRepairResult salvaged = ConservativeRepairer.Salvage(
            damaged,
            new RepairPolicy { AllowIndexRebuildOnVerifiedRows = false },
            D);

        Assert.Equal(RepairStatus.SalvagedWithManifest, salvaged.Manifest.Status);
        Assert.NotNull(salvaged.DestinationImage);
        Assert.Contains(salvaged.Manifest.Entries, e => e.RecoveryAction == "SuppressBrokenForeignKeyConstraint" && e.DestinationAssociation == "table:Child;fk:FK_Child_Parent");
        Assert.Contains(salvaged.Manifest.Entries, e => e.RecoveryAction == "SuppressRelationshipWithSuppressedForeignKey" && e.ObjectName == "FK_Child_Parent");

        byte[] dst = salvaged.DestinationImage!;
        using var dstMem = new MemoryDatabaseFile(dst, PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;

        // Both Parent and Child survived.
        Assert.Contains(dstCat.LocalTables(D), t => t.Name == "Parent");
        CatalogEntry dstChild = dstCat.LocalTables(D).Single(t => t.Name == "Child");
        TableDefinition dstChildDef = DecodeTableDef(dst, (uint)dstChild.Id);
        Assert.DoesNotContain(dstChildDef.LogicalIndexes, l => l.Name == "FK_Child_Parent");

        // Zero dangling MSysRelationships rows AND zero orphaned MSysObjects Type = 8 rows remain!
        IReadOnlyList<Relationship>? dstRels = RelationshipCatalog.Read(dstCache, D, dstCat, dstMem.PageCount, out string? relFail);
        Assert.Null(relFail);
        Assert.NotNull(dstRels);
        Assert.DoesNotContain(dstRels!, r => r.Name == "FK_Child_Parent");
        Assert.DoesNotContain(dstCat.Entries, e => e.Type == 8 && string.Equals(e.Name, "FK_Child_Parent", StringComparison.OrdinalIgnoreCase));

        NativeImageReport report = NativeImageInspector.VerifyStandalone(dst, D);
        Assert.Empty(report.Findings);
    }

    // -------------------------------------------------------------------------
    // Bundle 2.3: Modern ACCDB (Ace2010/Ace2016/Ace2019) & per-index (ixPages, ixFail)
    // -------------------------------------------------------------------------

    [Fact]
    public void DamageClassifier_Audit_admits_clean_Ace2010_Ace2016_Ace2019_and_ConservativeRepairer_never_misclassifies_as_corrupt()
    {
        // 1a. Clean plaintext Ace2010 (03 01 00 00, GeneralLegacySort) -> Audit clean AND Salvage returns CleanNoRepairNeeded.
        byte[] ace2010Legacy = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ace2010Legacy[D.Header.Version.Offset] = 0x03;
        ace2010Legacy[D.Header.Version.Offset + 1] = 0x01;
        DamageAuditReport audit2010Legacy = DamageClassifier.Audit(ace2010Legacy, descriptor: D);
        Assert.Equal(FileFormat.Ace2010, audit2010Legacy.Format);
        Assert.False(audit2010Legacy.IsUnrecoverable);
        Assert.False(audit2010Legacy.HasAnyDamage);
        Assert.Empty(audit2010Legacy.Entries);

        ConservativeRepairResult salvage2010Legacy = ConservativeRepairer.Salvage(ace2010Legacy, descriptor: D);
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, salvage2010Legacy.Manifest.Status);
        Assert.True(salvage2010Legacy.Manifest.IsLossless);
        Assert.NotNull(salvage2010Legacy.DestinationImage);

        // 1b. Clean plaintext Ace2010 v256 (03 01 00 00, GeneralSort 1033/1) -> Audit clean; Salvage returns UnsupportedCapability (NotModelled.SortOrder), never CorruptHeaderOrPageBounds!
        byte[] ace2010V256 = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2010, NewDatabaseRequest.GeneralSort, NewDatabaseRequest.WesternCodePage, FixedDateBits),
            D);
        DamageAuditReport audit2010V256 = DamageClassifier.Audit(ace2010V256, descriptor: D);
        Assert.Equal(FileFormat.Ace2010, audit2010V256.Format);
        Assert.False(audit2010V256.IsUnrecoverable);
        Assert.False(audit2010V256.HasAnyDamage);
        Assert.Empty(audit2010V256.Entries);

        ConservativeRepairResult salvage2010V256 = ConservativeRepairer.Salvage(ace2010V256, descriptor: D);
        Assert.Equal(RepairStatus.UnsupportedCapability, salvage2010V256.Manifest.Status);
        Assert.Equal("NotModelled.SortOrder", salvage2010V256.Manifest.NotModelledTag);
        Assert.Null(salvage2010V256.DestinationImage);
        Assert.Empty(salvage2010V256.Manifest.Entries);

        // Gate 4 M1: Damaged Ace2010 v256 (GeneralSort 1033/1) must ALSO refuse as UnsupportedCapability
        // (NotModelled.SortOrder), preserving real audit damage without silently synthesizing an unrecorded destination!
        byte[] damaged2010V256 = [.. ace2010V256];
        BinaryPrimitives.WriteUInt32LittleEndian(damaged2010V256.AsSpan((7 * PageSize) + D.IndexPage.Owner.Offset), 9999u);
        ConservativeRepairResult damagedSalvage2010V256 = ConservativeRepairer.Salvage(damaged2010V256, descriptor: D);
        Assert.Equal(RepairStatus.UnsupportedCapability, damagedSalvage2010V256.Manifest.Status);
        Assert.Equal("NotModelled.SortOrder", damagedSalvage2010V256.Manifest.NotModelledTag);
        Assert.Null(damagedSalvage2010V256.DestinationImage);
        Assert.Contains(damagedSalvage2010V256.Manifest.Entries, e => e.DamageClass == DamageClass.DamagedIndexWithVerifiedRows);
        Assert.DoesNotContain(damagedSalvage2010V256.Manifest.Entries, e => e.DamageClass == DamageClass.CorruptHeaderOrPageBounds);

        // 2. Clean plaintext Ace2016 (BigInt table) & Ace2019 (DateTime2 table) -> Audit clean;
        //    Salvage returns explicit UnsupportedCapability (never CorruptHeaderOrPageBounds!).
        foreach ((NewFieldType modernType, FileFormat expectedFormat) in new[]
        {
            (NewFieldType.BigInt, FileFormat.Ace2016),
            (NewFieldType.DateTime2, FileFormat.Ace2019),
        })
        {
            byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
            using var session = new MemorySession(empty);
            Assert.True(session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    "ModernT",
                    [new NewField("ID", NewFieldType.Long), new NewField("M", modernType)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_ModernT", ["ID"], PrimaryKey: true)]),
                FixedDateBits, FixedDateBits).Succeeded);
            session.Close();
            byte[] modernDb = session.Snapshot();

            DamageAuditReport modernAudit = DamageClassifier.Audit(modernDb, descriptor: D);
            Assert.Equal(expectedFormat, modernAudit.Format);
            Assert.False(modernAudit.IsUnrecoverable);
            Assert.False(modernAudit.HasAnyDamage);
            Assert.Empty(modernAudit.Entries);

            ConservativeRepairResult cleanRefusal = ConservativeRepairer.Salvage(modernDb, descriptor: D);
            Assert.Equal(RepairStatus.UnsupportedCapability, cleanRefusal.Manifest.Status);
            Assert.Null(cleanRefusal.DestinationImage);
            Assert.False(string.IsNullOrEmpty(cleanRefusal.Manifest.NotModelledTag));
            Assert.Empty(cleanRefusal.Manifest.Entries);

            // Damaged Ace2016/Ace2019 -> Salvage returns UnsupportedCapability (NotModelled.SalvageTargetFormat)
            // without throwing NotSupportedException or claiming CorruptHeaderOrPageBounds!
            using var mMem = new MemoryDatabaseFile(modernDb, PageSize);
            var mCache = new PageCache(mMem, mMem.Incarnation, PageSize, 64);
            CatalogSnapshot mCat = CatalogBootstrap.Open(mCache, D, mMem.PageCount, out _, readProperties: false)!;
            CatalogEntry mEntry = mCat.LocalTables(D).Single(t => t.Name == "ModernT");
            TableDefinition mDef = DecodeTableDef(modernDb, (uint)mEntry.Id);
            byte[] damagedModern = [.. modernDb];
            BinaryPrimitives.WriteUInt32LittleEndian(
                damagedModern.AsSpan((int)(mDef.PhysicalIndexes[0].RootPage * PageSize) + D.IndexPage.Owner.Offset),
                9999u);

            ConservativeRepairResult damagedRefusal = ConservativeRepairer.Salvage(damagedModern, descriptor: D);
            Assert.Equal(RepairStatus.UnsupportedCapability, damagedRefusal.Manifest.Status);
            Assert.Null(damagedRefusal.DestinationImage);
            Assert.Equal("NotModelled.SalvageTargetFormat", damagedRefusal.Manifest.NotModelledTag);
            Assert.Contains(damagedRefusal.Manifest.Entries, e => e.DamageClass == DamageClass.DamagedIndexWithVerifiedRows);
            Assert.DoesNotContain(damagedRefusal.Manifest.Entries, e => e.DamageClass == DamageClass.CorruptHeaderOrPageBounds);
        }
    }

    [Fact]
    public void DamageClassifier_retains_per_index_nonRoot_damaged_pages_and_failure_predicate_in_SalvageManifest()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(empty);
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "MultiLeaf",
                [new NewField("ID", NewFieldType.Long), new NewField("Tag", NewFieldType.Text, Size: 80)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_MultiLeaf", ["ID"], PrimaryKey: true)]),
            FixedDateBits, FixedDateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("MultiLeaf", new NewIndex("IX_Tag", ["Tag"], PrimaryKey: false), SchemaRoute.Sql),
            FixedDateBits).Succeeded);
        session.Close();

        // Populate 140 rows with unique 75-char keys so IX_Tag splits into a multi-page (height >= 2) B-tree!
        InsertUniqueTagRows(session, "MultiLeaf", rowCount: 140);
        session.Close();

        byte[] populated = session.Snapshot();
        using var popMem = new MemoryDatabaseFile(populated, PageSize);
        var popCache = new PageCache(popMem, popMem.Incarnation, PageSize, 128);
        CatalogSnapshot popCat = CatalogBootstrap.Open(popCache, D, popMem.PageCount, out _, readProperties: false)!;
        CatalogEntry popEntry = popCat.LocalTables(D).Single(t => t.Name == "MultiLeaf");
        TableDefinition popDef = DecodeTableDef(populated, (uint)popEntry.Id);

        LogicalIndex tagLogical = popDef.LogicalIndexes.Single(l => l.Name == "IX_Tag");
        PhysicalIndex tagPhys = popDef.PhysicalIndexes.Single(p => p.Number == tagLogical.PhysicalNumber);
        IndexPage rootDecoded = IndexPages.Decode(populated.AsSpan((int)tagPhys.RootPage * PageSize, PageSize), D, out _)!.ValueOrThrow();
        Assert.False(rootDecoded.IsLeaf, "Expected multi-page height >= 2 B-tree for IX_Tag.");

        // Pick the first non-root child leaf page from the interior root and corrupt its Owner field.
        uint firstNonRootLeaf = rootDecoded.Entry(0).ChildPage!.Value;
        Assert.NotEqual(tagPhys.RootPage, firstNonRootLeaf);

        byte[] damaged = [.. populated];
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan((int)(firstNonRootLeaf * PageSize) + D.IndexPage.Owner.Offset), 8888u);

        DamageAuditReport audit = DamageClassifier.Audit(damaged, descriptor: D);
        SalvageEntry ixEntry = Assert.Single(audit.Entries, e => e.DamageClass == DamageClass.DamagedIndexWithVerifiedRows);

        // SalvageEntry must attribute the exact damaged non-root leaf page AND include the failure predicate!
        Assert.Contains(firstNonRootLeaf, ixEntry.PageNumbers);
        Assert.Equal((long)firstNonRootLeaf * PageSize, ixEntry.StartOffset);
        Assert.Contains($"index page {firstNonRootLeaf}", ixEntry.DefectEvidence, StringComparison.Ordinal);
        Assert.Contains("owner 8888", ixEntry.DefectEvidence, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Bundle 2.4: SchemaWriter deferred-release validation uses PageAllocator.CanFree
    // -------------------------------------------------------------------------

    [Fact]
    public void SchemaWriter_DeferredRelease_validation_uses_CanFree_without_mutating_page1_before_Close()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(empty);
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "T_Drop",
                [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_T_Drop", ["ID"], PrimaryKey: true)]),
            FixedDateBits, FixedDateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("T_Drop", new NewIndex("IX_V", ["V"], PrimaryKey: false), SchemaRoute.Sql),
            FixedDateBits).Succeeded);
        session.Close();

        byte[] beforeDropIndex = session.Snapshot();
        byte[] page1BeforeDropIndex = beforeDropIndex.AsSpan(PageSize, PageSize).ToArray();

        // DropIndex validates rootPage with PageAllocator.CanFree (deferred release at Close) -> Page 1 untouched live!
        Assert.True(session.Writer().DropIndex(
            session.Workspace,
            new DropIndexRequest("T_Drop", "IX_V", SchemaRoute.Sql),
            FixedDateBits).Succeeded);
        byte[] afterDropIndexLive = session.Snapshot();
        Assert.True(afterDropIndexLive.AsSpan(PageSize, PageSize).SequenceEqual(page1BeforeDropIndex));

        // DropTable validates all owned pages with PageAllocator.CanFree -> Page 1 stays untouched live until Close!
        Assert.True(session.Writer().DropTable(
            session.Workspace,
            new DropTableRequest("T_Drop", SchemaRoute.Sql)).Succeeded);
        byte[] afterDropTableLive = session.Snapshot();
        Assert.True(afterDropTableLive.AsSpan(PageSize, PageSize).SequenceEqual(page1BeforeDropIndex));

        // Closing the database flushes all deferred page-1 releases cleanly.
        session.Close();
        byte[] afterClose = session.Snapshot();
        Assert.False(afterClose.AsSpan(PageSize, PageSize).SequenceEqual(page1BeforeDropIndex));

        NativeImageReport report = NativeImageInspector.VerifyStandalone(afterClose, D);
        Assert.Empty(report.Findings);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static unsafe void InsertWideRows(MemorySession session, string tableName, int rowCount, string[] texts)
    {
        (TableDefinition def, TableEditContext ctx, MutationSemantics sem) = session.OpenTable(tableName);
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, def, session.Pages, 1, out _)!)
        {
            var frame = new EditFrame(ctx, cursor, session.Workspace);
            var ownedTexts = texts.Select(t => OwnedVariant.FromText(t)).ToArray();
            try
            {
                for (int i = 1; i <= rowCount; i++)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(def.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)i }).Succeeded);
                    for (int t = 0; t < ownedTexts.Length; t++)
                    {
                        Assert.True(frame.Assign(def.Columns[t + 1], *ownedTexts[t].Pointer).Succeeded);
                    }
                    UpdateOutcome upd = frame.Update();
                    Assert.True(upd.Succeeded, $"{upd.Error} {upd.Open} {upd.Detail}");
                }
            }
            finally
            {
                foreach (OwnedVariant ov in ownedTexts)
                {
                    ov.Dispose();
                }
            }
        }
    }

    private static unsafe void InsertUniqueTagRows(MemorySession session, string tableName, int rowCount)
    {
        (TableDefinition def, TableEditContext ctx, MutationSemantics sem) = session.OpenTable(tableName);
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, def, session.Pages, 1, out _)!)
        {
            var frame = new EditFrame(ctx, cursor, session.Workspace);
            for (int i = 1; i <= rowCount; i++)
            {
                using OwnedVariant tag = OwnedVariant.FromText($"TAG-{i:D6}-" + new string((char)('A' + (i % 26)), 64));
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(def.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)i }).Succeeded);
                Assert.True(frame.Assign(def.Columns[1], *tag.Pointer).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"{upd.Error} {upd.Open} {upd.Detail}");
            }
        }
    }

    private static TableDefinition DecodeTableDef(byte[] image, uint page)
    {
        using var mem = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(mem, mem.Incarnation, PageSize, 64);
        TableDefSegmentView? seg = TableDefSegmentView.Open(page, p =>
        {
            using PagePin pin = cache.Pin(p).Pin!;
            return pin.Bytes.ToArray();
        }, D, 16, out string? segFail);
        Assert.Null(segFail);
        TableDefinition? tdef = TableDefDecoder.Decode(seg!, page, D, out string? fail);
        Assert.Null(fail);
        return tdef!;
    }

    private static byte[] BuildBaseDatabaseImage(int pageCount)
    {
        byte[] image = new byte[pageCount * PageSize];
        for (int p = 1; p < pageCount; p++)
        {
            image[p * PageSize] = 0x01;
            image[p * PageSize + 1] = 0x01;
        }
        return image;
    }

    private static void WriteTableDefPage(Span<byte> page, uint nextPage)
    {
        page.Clear();
        page[0] = 0x02;
        page[1] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(page.Slice(4, 4), nextPage);
    }

    private static void WriteMinimalDataPage(Span<byte> page, uint owner, byte[] rowBytes)
    {
        DataPages.Initialize(page, owner, D);
        Assert.True(DataPages.TryAppendRow(page, rowBytes, D, out _, out string? err), err);
    }

    private static byte[] EncodeInt32LeafEntry(int value, uint dataPage, byte rowSlot)
    {
        byte[] entry = new byte[9];
        entry[0] = 0x7F;
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(1, 4), unchecked((uint)value) ^ 0x80000000u);
        entry[5] = (byte)(dataPage >> 16);
        entry[6] = (byte)(dataPage >> 8);
        entry[7] = (byte)dataPage;
        entry[8] = rowSlot;
        return entry;
    }

    private static void WriteLeafIndexPage(Span<byte> page, uint owner, (int Key, uint DataPage, byte Slot)[] entries)
    {
        IndexPages.InitializeLeaf(page, owner, D);
        byte[][] encoded = [.. entries.Select(e => EncodeInt32LeafEntry(e.Key, e.DataPage, e.Slot))];
        Assert.True(IndexPages.TryWriteEntries(page, encoded, 0, D, out string? err), err);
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
}

file static class TestOptionExtensions
{
    public static T ValueOrThrow<T>(this T? value) where T : class =>
        value ?? throw new InvalidOperationException("Expected non-null value.");
}
