using System.Buffers.Binary;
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
/// Wave 130 Track 2 regression tests covering 6 ISAM/Catalog safety items:
/// <list type="bullet">
///   <item><c>BUG-REV-018</c> item 1 (<c>II-04 §8</c>): <see cref="IsamExternalReferenceValidator"/> accepting genuine
///   <c>0x8000</c> relocated overflow bodies (<see cref="DataPages.MarkOverflowTarget"/>) while rejecting <c>0xC000</c>
///   deleted slots, chained overflow, zero-length relocated bodies, and deleted root slots.</item>
///   <item><c>BUG-REV-018</c> item 2a (<c>II-05 §3.1</c>): <see cref="SharedWriteCoordinator.PreparePublicationProgram"/>
///   resolving an empty index root/target leaf cleanly when <c>TraverseFromRoot</c> is set.</item>
///   <item><c>BUG-REV-019</c> items 1–2 (<c>W-05/growth-structural-closure</c>): <see cref="SameWidthWriter.CompileDelete"/>
///   propagating <c>AllocatedGlobalMapPages</c> and <c>BaseExtentPages</c> on both deferred and immediate returns, and
///   <c>TryApplyMapBit</c>/<c>TryPromoteObjectMapToReference</c> dry-running <see cref="DataPages.TryReplaceRow"/> before
///   allocating bitmap pages on a full map container page.</item>
///   <item><c>BUG-REV-022</c> items 2–3 &amp; <c>BUG-REV-025</c> items 1–2 (<c>R-CAT-1</c>, <c>R-COMPLEX-1</c>):
///   <see cref="SchemaWriter"/> rebasing non-empty inline maps on <c>page &gt;= 512</c> databases, and checking
///   single-page <c>TableDef</c> capacity before encoding wide parent FKs and wide empty <c>AppendOnly</c>/complex tables.</item>
///   <item><c>BUG-REV-022</c> item 1 (<c>R-COMPLEX-1</c>): repeated <see cref="SchemaWriter.SetFieldAppendOnly"/>
///   (<c>true</c>) refusing cleanly with <c>NotModelled.RepeatAppendOnlyTrue</c> instead of appending duplicate columns
///   into <c>MSysComplexTypeVH_*</c> and <c>f_*_VersionHistory_*</c>.</item>
///   <item><c>BUG-REV-023</c> items 1–2 (<c>R-REBUILD-1</c>): <see cref="DamageClassifier"/> accounting complete retained
///   LVAL payloads against remaining <c>totalSalvageBudget</c> and validating all 5 required unique columns of
///   <c>MSysComplexColumns</c> with non-empty defect evidence.</item>
/// </list>
/// </summary>
public sealed class Wave130IsamCatalogRevSafetyTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Unspecified);
    private static readonly ulong FixedTimestampBits = (ulong)BitConverter.DoubleToInt64Bits(FixedTimestamp.ToOADate());

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; set; }

        public MemorySession(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 512);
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
            Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, MutationSemantics Semantics) OpenTable(string name)
        {
            Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefinition raw = DecodeTableDef(entry.Id);
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            MutationSemantics sem = MutationSemantics.Compile(name, raw, props, binder, D.IndexDescriptor);
            return (raw, sem);
        }

        public TableDefinition DecodeTableDef(int objectId)
        {
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)objectId, page =>
            {
                using PagePin pin = Cache.Pin(page).Pin!;
                return pin.Bytes.ToArray();
            }, D, 16, out string? segFail)!;
            Assert.Null(segFail);
            TableDefinition def = TableDefDecoder.Decode(seg, (uint)objectId, D, out string? decFail)!;
            Assert.Null(decFail);
            return def;
        }

        public CatalogSnapshot OpenCatalog(bool readProperties = true)
        {
            Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));
            return CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: readProperties)!;
        }

        public byte[] Snapshot() => File.Snapshot();

        public void Dispose() => File.Dispose();
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private static byte[] CreateEmptyAccdb() =>
        NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedTimestampBits), D);

    private static byte[] EncodeInt32IndexEntry(int value, uint dataPage, byte slot)
    {
        byte[] key = new byte[5];
        Assert.True(IndexKeys.TryWriteField(key, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: value), out int keyLen));
        return IndexEntryInsert.EncodeEntry(key[..keyLen], new RowId(dataPage, slot));
    }

    // -------------------------------------------------------------------------
    // Item 1 (BUG-REV-018 item 1): IsamExternalReferenceValidator relocated body 0x8000
    // -------------------------------------------------------------------------

    [Fact]
    public void Item1_ExternalReferenceValidator_AcceptsRelocatedBody0x8000_Rejects0xC000AndRootDeleted()
    {
        const uint tdefPage = 2;
        const uint rootPage = 3;
        const uint bodyPage = 4;
        const uint pageCount = 6;

        byte[] rootBytes = new byte[D.PageSize];
        DataPages.Initialize(rootBytes, tdefPage, D);

        // Slot 0: overflow pointer to (bodyPage, 0).
        byte[] overflowPtr = new byte[4];
        new RowLocator(bodyPage, 0).Encode(overflowPtr);
        Assert.True(DataPages.TryAppendRow(rootBytes, overflowPtr, D, out byte rootSlot0, out string? f0), f0);
        Assert.Equal(0, rootSlot0);
        int slot0Off = D.DataPage.SlotBase;
        ushort rawSlot0 = BinaryPrimitives.ReadUInt16LittleEndian(rootBytes.AsSpan(slot0Off, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(rootBytes.AsSpan(slot0Off, 2), (ushort)(rawSlot0 | D.DataPage.OverflowFlag));

        // Slot 1: root slot marked deleted (0x8000) — must still be rejected on root targets.
        Assert.True(DataPages.TryAppendRow(rootBytes, [0x01, 0x00, 0x11, 0x22], D, out byte rootSlot1, out string? f1), f1);
        DataPages.MarkOverflowTarget(rootBytes, rootSlot1, D);

        // Relocated body page:
        //   slot 0: genuine relocated body marked 0x8000 via DataPages.MarkOverflowTarget (!Overflow, Length > 0)
        //   slot 1: truly deleted slot via DataPages.TryDeleteSlot (0xC000, Deleted && Overflow, Length == 0)
        //   slot 2: chained overflow slot (0x4000)
        byte[] bodyBytes = new byte[D.PageSize];
        DataPages.Initialize(bodyBytes, tdefPage, D);
        Assert.True(DataPages.TryAppendRow(bodyBytes, [0x01, 0x00, 0xAA, 0xBB, 0xCC, 0xDD], D, out byte bodySlot0, out string? b0), b0);
        Assert.True(DataPages.TryAppendRow(bodyBytes, [0x01, 0x00, 0x10, 0x20], D, out byte bodySlot1, out string? b1), b1);
        Assert.True(DataPages.TryAppendRow(bodyBytes, overflowPtr, D, out byte bodySlot2, out string? b2), b2);
        DataPages.MarkOverflowTarget(bodyBytes, bodySlot0, D);
        Assert.True(DataPages.TryDeleteSlot(bodyBytes, bodySlot1, D, out string? delFail), delFail);
        int bodySlot2Off = D.DataPage.SlotBase + (bodySlot2 * D.DataPage.SlotEntryBytes);
        ushort rawBodySlot2 = BinaryPrimitives.ReadUInt16LittleEndian(bodyBytes.AsSpan(bodySlot2Off, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(bodyBytes.AsSpan(bodySlot2Off, 2), (ushort)(rawBodySlot2 | D.DataPage.OverflowFlag));

        var validator = new IsamExternalReferenceValidator(D, tdefPage, pageCount);
        var ctx = new ExternalCaptureContext(pageCount - 1, (ulong)pageCount * (ulong)D.PageSize, D.PageSize, 16, 64, 16L * D.PageSize);

        // 1. Root overflow slot discovers RootToRelocatedBody(bodyPage, 0).
        var rootTarget = new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, rootPage, rootSlot0, tdefPage, NativeIntentRole.ReadTopology);
        ExternalValidationOutcome rootOut = validator.ValidateAndDiscover(rootTarget, rootBytes, ctx);
        Assert.True(rootOut.IsValid, rootOut.FailureReason);
        ExternalResourceTarget discovered = Assert.Single(rootOut.DiscoveredReferences!);
        Assert.Equal(ExternalReferenceKind.RootToRelocatedBody, discovered.Kind);
        Assert.Equal(bodyPage, discovered.PageNumber);
        Assert.Equal(bodySlot0, discovered.Slot);

        // 2. Genuine 0x8000 relocated body slot is accepted.
        ExternalValidationOutcome bodyOk = validator.ValidateAndDiscover(discovered, bodyBytes, ctx);
        Assert.True(bodyOk.IsValid, bodyOk.FailureReason);

        // 3. Truly deleted 0xC000 slot at RootToRelocatedBody is rejected.
        var deletedBodyTarget = discovered with { Slot = bodySlot1 };
        ExternalValidationOutcome bodyDeleted = validator.ValidateAndDiscover(deletedBodyTarget, bodyBytes, ctx);
        Assert.False(bodyDeleted.IsValid);
        Assert.Contains("deleted", bodyDeleted.FailureReason!, StringComparison.OrdinalIgnoreCase);

        // 4. Chained overflow 0x4000 slot at RootToRelocatedBody is rejected.
        var chainedBodyTarget = discovered with { Slot = bodySlot2 };
        ExternalValidationOutcome bodyChained = validator.ValidateAndDiscover(chainedBodyTarget, bodyBytes, ctx);
        Assert.False(bodyChained.IsValid);
        Assert.Contains("overflow", bodyChained.FailureReason!, StringComparison.OrdinalIgnoreCase);

        // 5. Root target marked 0x8000 is still rejected.
        var deletedRootTarget = new ExternalResourceTarget(ExternalReferenceKind.IndexEntryToRoot, rootPage, rootSlot1, tdefPage, NativeIntentRole.ReadTopology);
        ExternalValidationOutcome rootDeleted = validator.ValidateAndDiscover(deletedRootTarget, rootBytes, ctx);
        Assert.False(rootDeleted.IsValid);
        Assert.Contains("deleted", rootDeleted.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Item 2 (BUG-REV-018 item 2a): SharedWriteCoordinator empty-index TraverseFromRoot
    // -------------------------------------------------------------------------

    [Fact]
    public void Item2_SharedWriteCoordinator_PreparePublicationProgram_ResolvesEmptyIndexRootAndMultiLevelLeaf()
    {
        const uint tdefPage = 2;
        const uint emptyRootLeaf = 3;
        const uint dataPage = 4;
        const uint interiorRoot = 5;
        const uint emptyLeftLeaf = 6;
        const uint emptyRightLeaf = 7;
        const int pageCount = 8;

        byte[] image = new byte[pageCount * D.PageSize];
        image[(int)tdefPage * D.PageSize] = 0x02;

        // Single-page empty root leaf (page 3).
        IndexPages.InitializeLeaf(image.AsSpan((int)emptyRootLeaf * D.PageSize, D.PageSize), tdefPage, D);

        // Data page 4.
        DataPages.Initialize(image.AsSpan((int)dataPage * D.PageSize, D.PageSize), tdefPage, D);

        // Two-level empty tree: interior page 5 -> emptyLeftLeaf (6) and emptyRightLeaf (7).
        IndexPages.InitializeLeaf(image.AsSpan((int)emptyLeftLeaf * D.PageSize, D.PageSize), tdefPage, D);
        IndexPages.InitializeLeaf(image.AsSpan((int)emptyRightLeaf * D.PageSize, D.PageSize), tdefPage, D);
        IndexPages.SetPeers(image.AsSpan((int)emptyLeftLeaf * D.PageSize, D.PageSize), 0, emptyRightLeaf, D);
        IndexPages.SetPeers(image.AsSpan((int)emptyRightLeaf * D.PageSize, D.PageSize), emptyLeftLeaf, 0, D);

        byte[] fenceKey = EncodeInt32IndexEntry(50, dataPage, 0);
        byte[] interiorEntry = IndexPages.InteriorEntry(fenceKey, emptyLeftLeaf);
        Span<byte> interiorSpan = image.AsSpan((int)interiorRoot * D.PageSize, D.PageSize);
        IndexPages.InitializeLeaf(interiorSpan, tdefPage, D);
        Assert.True(IndexPages.TryMakeInterior(interiorSpan, [interiorEntry], tailChild: emptyRightLeaf, level: 1, D, out string? iErr), iErr);

        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 32);
        var locker = new LockerId(10);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();

        byte[] newEntry = EncodeInt32IndexEntry(100, dataPage, 0);
        byte[] newKey = newEntry[..^4];

        // Case A: Single-page empty root leaf with TraverseFromRoot = true and TargetLeafPage = 0.
        using (PrivateOverlay overlay = cache.CreateOverlay(locker))
        {
            var patch = new BytePatch(D.DataPage.FreeCount.Offset, [0x10, 0x0F]);
            Assert.True(overlay.Edit(dataPage, patch).Succeeded);

            var phys = new PhysicalIndex(0, [new IndexColumn(0, Ascending: true, Flags: 0)], new RowLocator(0, 0), emptyRootLeaf, 0x01, 0);
            PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
            {
                AttemptSerial = 1,
                LockerId = locker,
                OwnerIncarnation = 1,
                Cache = cache,
                Overlay = overlay,
                Format = D,
                Mode = SharedWriteMode.Local,
                LocalLocks = localLocks,
                PublicationGate = gate,
                LockBudget = budget,
                Scheduler = new ImmediateScheduler(),
                Receipts = receipts,
                AcceptedDeltas =
                [
                    new AcceptedMutationDelta
                    {
                        RowRoot = new RowId(dataPage, 0),
                        DataPage = dataPage,
                        PageDeltas = [patch],
                        IndexDeltas =
                        [
                            new IndexClosureDelta
                            {
                                PhysicalIndex = phys,
                                TableDefPage = tdefPage,
                                TargetLeafPage = 0,
                                OldEntry = null,
                                NewEntry = newEntry,
                                NewKeyBytes = newKey,
                                IsUnique = true,
                                TraverseFromRoot = true,
                            },
                        ],
                    },
                ],
            });

            Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
            using PreparedParticipantProgram prepared = prep.Prepared!;
            Assert.True(prepared.RebasedPageImages.TryGetValue(emptyRootLeaf, out byte[]? updatedLeaf));
            IndexPage decoded = IndexPages.Decode(updatedLeaf!, D, out string? decFail)!;
            Assert.Null(decFail);
            Assert.Equal(1, decoded.Count);
            Assert.Equal(newEntry, IndexPages.Entries(decoded)[0]);
            gate.Release(prepared.GateLease);
        }

        // Case B: Multi-level tree whose leaves are empty — key 100 > fence 50 descends to emptyRightLeaf (7).
        using (PrivateOverlay overlay2 = cache.CreateOverlay(locker))
        {
            var patch = new BytePatch(D.DataPage.FreeCount.Offset, [0x10, 0x0F]);
            Assert.True(overlay2.Edit(dataPage, patch).Succeeded);

            var phys2 = new PhysicalIndex(1, [new IndexColumn(0, Ascending: true, Flags: 0)], new RowLocator(0, 0), interiorRoot, 0x01, 0);
            PrepareProgramResult prep2 = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
            {
                AttemptSerial = 2,
                LockerId = locker,
                OwnerIncarnation = 1,
                Cache = cache,
                Overlay = overlay2,
                Format = D,
                Mode = SharedWriteMode.Local,
                LocalLocks = localLocks,
                PublicationGate = gate,
                LockBudget = budget,
                Scheduler = new ImmediateScheduler(),
                Receipts = receipts,
                AcceptedDeltas =
                [
                    new AcceptedMutationDelta
                    {
                        RowRoot = new RowId(dataPage, 0),
                        DataPage = dataPage,
                        PageDeltas = [patch],
                        IndexDeltas =
                        [
                            new IndexClosureDelta
                            {
                                PhysicalIndex = phys2,
                                TableDefPage = tdefPage,
                                TargetLeafPage = 0,
                                OldEntry = null,
                                NewEntry = newEntry,
                                NewKeyBytes = newKey,
                                IsUnique = true,
                                TraverseFromRoot = true,
                            },
                        ],
                    },
                ],
            });

            Assert.Equal(PrepareProgramStatus.Prepared, prep2.Status);
            using PreparedParticipantProgram prepared2 = prep2.Prepared!;
            Assert.True(prepared2.RebasedPageImages.TryGetValue(emptyRightLeaf, out byte[]? updatedRightLeaf));
            IndexPage decodedRight = IndexPages.Decode(updatedRightLeaf!, D, out string? decFail2)!;
            Assert.Null(decFail2);
            Assert.Equal(1, decodedRight.Count);
            Assert.Equal(newEntry, IndexPages.Entries(decodedRight)[0]);
            gate.Release(prepared2.GateLease);
        }
    }

    // -------------------------------------------------------------------------
    // Item 3 (BUG-REV-019 items 1–2): CompileDelete allocator propagation & full-map dry-run
    // -------------------------------------------------------------------------

    private static (byte[] Image, TableDefinition Table, MutationSemantics Semantics, RowId HighRow, uint PageCount)
        BuildDeleteMapPromotionImage(bool fillMapContainerPage, bool referenceFreeMapBeyondFirstBlock)
    {
        // Minimal self-contained Jet4 image:
        //   page 0: header
        //   page 1: global map (reference map covering pageCount pages, with free pages at top)
        //   page 2: TableDef (single LONG column N, no indexes)
        //   page 3: table map page (slot 0 = OwnedMap reference, slot 1 = FreeMap)
        //   page 4/5: OwnedMap bitmap page(s) (holds lowDataPage=10 and highDataPage)
        //   page 10: low data page (in FreeMap, holds a live row)
        //   highDataPage: data page with 2 live rows, NOT in FreeMap (so deleting 1 row rejoins FreeMap!)
        uint highDataPage = referenceFreeMapBeyondFirstBlock ? 33000u : 600u;
        uint pageCount = highDataPage + 4u;
        const uint tdefPage = 2;
        const uint mapPage = 3;
        const uint ownBmp0 = 4;
        const uint ownBmp1 = 5;
        const uint freeBmp0 = 6;
        const uint lowDataPage = 10;

        byte[] image = new byte[(long)pageCount * D.PageSize];
        // Global map on page 1: reference form covering all pages, leaving top 2 pages free (bit=1 in global map = free).
        DataPages.Initialize(image.AsSpan(D.PageSize, D.PageSize), owner: 0, D);
        int perBitmap = (D.PageSize - D.Map.BitmapPageBodyOffset) * 8;
        int globalBlocks = (int)((pageCount + (uint)perBitmap - 1) / (uint)perBitmap);
        int globalPtrCount = Math.Max(17, globalBlocks);
        byte[] globalRef = new byte[D.Map.ReferencePointersOffset + (globalPtrCount * D.Map.ReferencePointerBytes)];
        D.Map.Type.Write(globalRef, 1);
        for (int b = 0; b < globalBlocks; b++)
        {
            uint gBmpPage = 20u + (uint)b;
            BinaryPrimitives.WriteUInt32LittleEndian(globalRef.AsSpan(D.Map.ReferencePointersOffset + (b * 4), 4), gBmpPage);
            Span<byte> gb = image.AsSpan((int)gBmpPage * D.PageSize, D.PageSize);
            gb[0] = 0x05;
            gb[1] = 0x01;
            // Mark the last 2 pages of the file as free (bit = 1) in Page 1 global map.
            for (uint p = highDataPage + 1; p < pageCount; p++)
            {
                if ((int)(p / (uint)perBitmap) == b)
                {
                    int within = (int)(p % (uint)perBitmap);
                    gb[D.Map.BitmapPageBodyOffset + (within / 8)] |= (byte)(1 << (within % 8));
                }
            }
        }
        Assert.True(DataPages.TryAppendRow(image.AsSpan(D.PageSize, D.PageSize), globalRef, D, out _, out string? gmFail), gmFail);

        // TableDef on page 2.
        var spec = new TableDefSpec(
            TableType: 0x4E,
            RowCount: 3,
            AutoNumber: 0,
            MaxColumns: 1,
            VariableColumns: 0,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns: [new ColumnSpec("N", NativeTypes.Long, 0, 0, 0, 0, 0x01, 0x00, 0, 4)],
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: []);
        TableDefEncoder.Encode(image.AsSpan((int)tdefPage * D.PageSize, D.PageSize), spec, D);

        // OwnedMap bitmap(s): contains lowDataPage and highDataPage.
        Span<byte> ownB0 = image.AsSpan((int)ownBmp0 * D.PageSize, D.PageSize);
        ownB0[0] = 0x05;
        ownB0[1] = 0x01;
        ownB0[D.Map.BitmapPageBodyOffset + ((int)lowDataPage / 8)] |= (byte)(1 << ((int)lowDataPage % 8));
        byte[] ownRef = new byte[D.Map.ReferencePointersOffset + (17 * 4)];
        D.Map.Type.Write(ownRef, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ownRef.AsSpan(D.Map.ReferencePointersOffset, 4), ownBmp0);
        if (referenceFreeMapBeyondFirstBlock)
        {
            Span<byte> ownB1 = image.AsSpan((int)ownBmp1 * D.PageSize, D.PageSize);
            ownB1[0] = 0x05;
            ownB1[1] = 0x01;
            int within = (int)(highDataPage % (uint)perBitmap);
            ownB1[D.Map.BitmapPageBodyOffset + (within / 8)] |= (byte)(1 << (within % 8));
            BinaryPrimitives.WriteUInt32LittleEndian(ownRef.AsSpan(D.Map.ReferencePointersOffset + 4, 4), ownBmp1);
        }
        else
        {
            ownB0[D.Map.BitmapPageBodyOffset + ((int)highDataPage / 8)] |= (byte)(1 << ((int)highDataPage % 8));
        }

        // FreeMap slot 1:
        //   - Inline mode: inline map holding [lowDataPage=10] (69 bytes). Adding highDataPage=600 (> 512 span) promotes to 73-byte reference map!
        //   - Reference mode: short 1-pointer reference map (9 bytes) holding [freeBmp0] for block 0 (lowDataPage=10). Adding highDataPage=33000 (block 1) grows slot 1 to 73-byte reference map!
        byte[] freeDecl;
        if (referenceFreeMapBeyondFirstBlock)
        {
            Span<byte> fb0 = image.AsSpan((int)freeBmp0 * D.PageSize, D.PageSize);
            fb0[0] = 0x05;
            fb0[1] = 0x01;
            fb0[D.Map.BitmapPageBodyOffset + ((int)lowDataPage / 8)] |= (byte)(1 << ((int)lowDataPage % 8));
            freeDecl = new byte[D.Map.ReferencePointersOffset + 4];
            D.Map.Type.Write(freeDecl, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(freeDecl.AsSpan(D.Map.ReferencePointersOffset, 4), freeBmp0);
        }
        else
        {
            // Use an 8-byte inline bitmap (13 bytes total) so promoting to a 17-pointer reference declaration
            // (69 bytes) grows slot 1 by 56 bytes and fails DataPages.TryReplaceRow when mapPage is full.
            freeDecl = MapDeclaration.EncodeInline(0, [lowDataPage], D, bitmapBytes: 8);
        }

        // Table map page 3.
        Span<byte> mp = image.AsSpan((int)mapPage * D.PageSize, D.PageSize);
        DataPages.Initialize(mp, owner: 0, D);
        Assert.True(DataPages.TryAppendRow(mp, ownRef, D, out byte s0, out string? ms0) && s0 == 0, ms0);
        Assert.True(DataPages.TryAppendRow(mp, freeDecl, D, out byte s1, out string? ms1) && s1 == 1, ms1);

        if (fillMapContainerPage)
        {
            // Fill the remaining free space on mapPage so growing slot 1 by >= 4 bytes cannot fit!
            int freeBytes = (int)D.DataPage.FreeCount.Read(mp);
            // Each appended row uses (len + 2) bytes. Leave 2 bytes free (less than the >= 4 byte growth!).
            int fillerLen = freeBytes - 4;
            Assert.True(fillerLen > 0);
            Assert.True(DataPages.TryAppendRow(mp, new byte[fillerLen], D, out _, out string? fillErr), fillErr);
            Assert.True((int)D.DataPage.FreeCount.Read(mp) < 4);
        }

        // Decode TableDef & build valid encoded rows for lowDataPage and highDataPage.
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 4, out _)!;
        TableDefinition table = TableDefDecoder.Decode(seg, tdefPage, D, out _)!;

        byte[] EncodeRow(int n)
        {
            byte[] nBytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(nBytes, n);
            Assert.True(RowEncoder.TryEncode(table, [EncodedField.OfBytes(nBytes)], D, out byte[]? body, out string? rFail), rFail);
            return body!;
        }

        Span<byte> lowPage = image.AsSpan((int)lowDataPage * D.PageSize, D.PageSize);
        DataPages.Initialize(lowPage, tdefPage, D);
        Assert.True(DataPages.TryAppendRow(lowPage, EncodeRow(1), D, out _, out _));

        Span<byte> highPage = image.AsSpan((int)highDataPage * D.PageSize, D.PageSize);
        DataPages.Initialize(highPage, tdefPage, D);
        Assert.True(DataPages.TryAppendRow(highPage, EncodeRow(2), D, out byte highRow0, out _));
        Assert.True(DataPages.TryAppendRow(highPage, EncodeRow(3), D, out _, out _));

        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
        MutationSemantics sem = MutationSemantics.Compile("T", table, null, binder, D.IndexDescriptor);
        return (image, table, sem, new RowId(highDataPage, highRow0), pageCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Item3a_SameWidthWriter_CompileDelete_PropagatesAllocatedGlobalMapPagesAndBaseExtent(bool deferTableDefCounts)
    {
        (byte[] image, TableDefinition table, MutationSemantics sem, RowId highRow, uint pageCount) =
            BuildDeleteMapPromotionImage(fillMapContainerPage: false, referenceFreeMapBeyondFirstBlock: false);

        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        var writer = new SameWidthWriter(new TableFootprints(cache, D, table, pageCount));

        CompiledChange compiled = writer.CompileDelete(sem, highRow, seen: null, deferTableDefCounts: deferTableDefCounts);
        Assert.Null(compiled.NotWritten);
        Assert.NotNull(compiled.Change);
        Assert.NotEmpty(compiled.Change!.AllocatedGlobalMapPages);
        Assert.True(compiled.Change.BaseExtentPages >= pageCount);
    }

    [Theory]
    [InlineData(false)] // Inline -> Reference promotion (TryPromoteObjectMapToReference)
    [InlineData(true)]  // Reference extension (TryApplyMapBit)
    public void Item3b_SameWidthWriter_FullMapPage_ReturnsCleanNotWrittenInsteadOfFormatViolation(bool referenceFreeMapBeyondFirstBlock)
    {
        (byte[] image, TableDefinition table, MutationSemantics sem, RowId highRow, uint pageCount) =
            BuildDeleteMapPromotionImage(fillMapContainerPage: true, referenceFreeMapBeyondFirstBlock: referenceFreeMapBeyondFirstBlock);

        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        var writer = new SameWidthWriter(new TableFootprints(cache, D, table, pageCount));

        CompiledChange compiled = writer.CompileDelete(sem, highRow);
        Assert.Null(compiled.Change);
        Assert.False(string.IsNullOrWhiteSpace(compiled.NotWritten));
        Assert.Contains("FreeMap", compiled.NotWritten!, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Item 4 (BUG-REV-022 items 2–3 & BUG-REV-025 items 1–2): page >= 512 inline maps & wide TableDefs
    // -------------------------------------------------------------------------

    private static byte[] ExtendAccdbPastPage512(byte[] baseImage, uint firstFreePage, uint freeCount = 64)
    {
        // Extend file to (firstFreePage + freeCount) pages and rewrite Page 1's global usage map as a reference map
        // marking [0..firstFreePage-1] allocated (bit=0) and [firstFreePage..firstFreePage+freeCount-1] free (bit=1)
        // so PageAllocator allocates pages starting cleanly at firstFreePage (>= 512).
        uint oldPages = (uint)(baseImage.Length / D.PageSize);
        uint bmpPage = oldPages;
        uint totalPages = Math.Max(firstFreePage + freeCount, bmpPage + 1);
        byte[] extended = new byte[(long)totalPages * D.PageSize];
        baseImage.CopyTo(extended, 0);

        Span<byte> bmp = extended.AsSpan((int)bmpPage * D.PageSize, D.PageSize);
        bmp[0] = 0x05;
        bmp[1] = 0x01;
        for (uint p = firstFreePage; p < firstFreePage + freeCount; p++)
        {
            bmp[D.Map.BitmapPageBodyOffset + ((int)p / 8)] |= (byte)(1 << ((int)p % 8));
        }

        // Replace Page 1 slot 0 with a reference declaration pointing block 0 to bmpPage.
        Span<byte> page1 = extended.AsSpan(D.PageSize, D.PageSize);
        DataPages.Initialize(page1, owner: 0, D);
        byte[] refDecl = new byte[D.Map.ReferencePointersOffset + (17 * D.Map.ReferencePointerBytes)];
        D.Map.Type.Write(refDecl, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(D.Map.ReferencePointersOffset, 4), bmpPage);
        Assert.True(DataPages.TryAppendRow(page1, refDecl, D, out byte s0, out string? rFail) && s0 == 0, rFail);
        Assert.True(DataPages.TryAppendRow(page1, MapDeclaration.EncodeInline(0, [], D), D, out byte s1, out string? s1Fail) && s1 == 1, s1Fail);
        return extended;
    }

    [Fact]
    public void Item4a_SchemaWriter_PageGe512_CreateTable_ComplexField_And_AppendOnly_SucceedWithoutArgumentOutOfRange()
    {
        // Pre-seed one DAO table so MSysObjects.LvProp already has a low shared LVAL page (< 512),
        // then extend the database past page 512 so every new table/index/VH page allocates at >= 520.
        byte[] seededAccdb;
        using (var seedSession = new MemorySession(CreateEmptyAccdb()))
        {
            SchemaOutcome seedOut = seedSession.Writer().CreateTable(
                seedSession.Workspace,
                new CreateTableRequest(
                    "SeedT",
                    [new NewField("ID", NewFieldType.Counter), new NewField("Title", NewFieldType.Text, Size: 20)],
                    SchemaRoute.Dao),
                FixedTimestampBits,
                FixedTimestampBits);
            Assert.True(seedOut.Succeeded, seedOut.Refused?.NotWritten ?? seedOut.Accepted.Detail);
            if (seedSession.Workspace.NeedsCloseCommit(seedSession.Cache))
            {
                Assert.Equal(MutationOpen.None, seedSession.Workspace.PublishCloseCommit(seedSession.Cache).Open);
            }
            seededAccdb = seedSession.Snapshot();
        }
        byte[] bigAccdb = ExtendAccdbPastPage512(seededAccdb, firstFreePage: 520, freeCount: 64);
        using var session = new MemorySession(bigAccdb);

        // 1. CreateTable (SQL route) with PK index (CompileCreateTable -> leaf page >= 520).
        SchemaOutcome createOut = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "BigT",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("Notes", NewFieldType.Memo),
                ],
                SchemaRoute.Sql,
                [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)]),
            FixedTimestampBits,
            FixedTimestampBits);
        Assert.True(createOut.Succeeded, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
        session.Pages = createOut.ExtentPages;

        CatalogSnapshot cat1 = session.OpenCatalog(readProperties: false);
        CatalogEntry bigTEntry = cat1.Entries.Single(e => e.Name == "BigT");
        Assert.True(bigTEntry.Id >= 520);
        TableDefinition bigTDef = session.DecodeTableDef(bigTEntry.Id);
        Assert.Single(bigTDef.PhysicalIndexes);
        uint pkLeaf = bigTDef.PhysicalIndexes[0].RootPage;
        Assert.True(pkLeaf >= 520);
        IReadOnlyList<uint>? pkOwned = UsageMaps.Pages(new PageSource(session.Cache), D, bigTDef.PhysicalIndexes[0].OwnedMap, session.Pages, out TraversalFailure? pkMapFail);
        Assert.Null(pkMapFail);
        Assert.Equal([pkLeaf], pkOwned);

        // 2. Append ComplexText field (CompileAppendComplexField + TryBuildComplexFlatTable -> leaves >= 520).
        SchemaOutcome cxOut = session.Writer().AddField(
            session.Workspace,
            new AddFieldRequest("BigT", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
            FixedTimestampBits);
        Assert.True(cxOut.Succeeded, cxOut.Refused?.NotWritten ?? cxOut.Accepted.Detail);
        session.Pages = cxOut.ExtentPages;

        // 3. Enable AppendOnly on Memo column (CompileMemoAppendOnly + CreateVersionHistoryFlatTable -> leaves >= 520).
        SchemaOutcome aoOut = session.Writer().SetFieldAppendOnly(
            session.Workspace,
            "BigT",
            "Notes",
            appendOnly: true,
            FixedTimestampBits);
        Assert.True(aoOut.Succeeded, aoOut.Refused?.NotWritten ?? aoOut.Accepted.Detail);
        session.Pages = aoOut.ExtentPages;

        // Verify all index usage maps on BigT and its generated flat tables decode cleanly past page 512.
        TableDefinition finalBigT = session.DecodeTableDef(bigTEntry.Id);
        Assert.Equal(3, finalBigT.PhysicalIndexes.Count);
        foreach (PhysicalIndex pi in finalBigT.PhysicalIndexes)
        {
            Assert.True(pi.RootPage >= 520);
            IReadOnlyList<uint>? owned = UsageMaps.Pages(new PageSource(session.Cache), D, pi.OwnedMap, session.Pages, out TraversalFailure? fail);
            Assert.Null(fail);
            Assert.Equal([pi.RootPage], owned);
        }
    }

    [Fact]
    public void Item4b_SchemaWriter_WideTableDef_AttachForeignKeyParent_And_WideEmptyAppendOnly_ReturnCleanNotWritten()
    {
        using var session = new MemorySession(CreateEmptyAccdb());

        // Build a wide parent table P whose single-page TableDef is packed right up to the 4088-byte limit,
        // so adding a parent relationship logical index in CompileAttachForeignKey overflows maxSinglePage.
        List<NewField> wideParentFields = [new NewField("ID", NewFieldType.Long)];
        // Each 60-char column adds 25 (block) + 2 + 120 = 147 bytes; 27 padding columns => 4023 bytes (right near 4088).
        for (int i = 0; i < 27; i++)
        {
            wideParentFields.Add(new NewField($"ParentWideColumnNamePadding_{i:D2}_ABCDEFGHIJKLMNOPQRSTUVWXYZ", NewFieldType.Long));
        }
        wideParentFields.Add(new NewField("ParentTailPadCol", NewFieldType.Long));

        SchemaOutcome pOut = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "WideParent",
                wideParentFields,
                SchemaRoute.Sql,
                [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)]),
            FixedTimestampBits,
            FixedTimestampBits);
        Assert.True(pOut.Succeeded, pOut.Refused?.NotWritten ?? pOut.Accepted.Detail);
        session.Pages = pOut.ExtentPages;

        // Verify WideParent is a single-page TableDef near capacity.
        CatalogEntry pEntry = session.OpenCatalog(readProperties: false).Entries.Single(e => e.Name == "WideParent");
        TableDefinition pDef = session.DecodeTableDef(pEntry.Id);
        TableDefSpec pSpec = TableDefEncoder.SpecOf(pDef, out _)!;
        int pLen = TableDefEncoder.EncodedLength(pSpec, D);
        int maxSinglePage = D.PageSize - D.TableDef.ContinuationDataOffset;
        Assert.InRange(pLen, maxSinglePage - 60, maxSinglePage);

        // Creating Child with an enforced FK to WideParent must fail cleanly (NOT throw InvalidOperationException).
        SchemaOutcome cOut = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "WideChild",
                [new NewField("ID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)],
                ForeignKey: new NewForeignKey("FK_WideChild_WideParent_LongConstraintName", ["PID"], "WideParent", ["ID"])),
            FixedTimestampBits,
            FixedTimestampBits);
        Assert.False(cOut.Succeeded);
        string fkDetail = cOut.Refused?.NotWritten ?? cOut.Accepted.Detail ?? "";
        Assert.Contains("single-page TableDef", fkDetail, StringComparison.OrdinalIgnoreCase);

        // Wide empty table W with a Memo column near capacity:
        //   - SetFieldAppendOnly(..., true) (empty-table branch in CompileMemoAppendOnly) must fail cleanly.
        //   - AddField ComplexText (WriteTableDefAndUpdateDate) must fail cleanly.
        List<NewField> wideMemoFields = [new NewField("Notes", NewFieldType.Memo)];
        for (int i = 0; i < 27; i++)
        {
            wideMemoFields.Add(new NewField($"EmptyWideMemoColumnPadding_{i:D2}_ABCDEFGHIJKLMNOPQRSTUVWXYZ", NewFieldType.Long));
        }
        wideMemoFields.Add(new NewField("MemoTailPadColumn1234567890", NewFieldType.Long));

        SchemaOutcome wOut = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest("WideEmptyMemo", wideMemoFields, SchemaRoute.Sql),
            FixedTimestampBits,
            FixedTimestampBits);
        Assert.True(wOut.Succeeded, wOut.Refused?.NotWritten ?? wOut.Accepted.Detail);
        session.Pages = wOut.ExtentPages;

        SchemaOutcome aoOverflow = session.Writer().SetFieldAppendOnly(
            session.Workspace,
            "WideEmptyMemo",
            "Notes",
            appendOnly: true,
            FixedTimestampBits);
        Assert.False(aoOverflow.Succeeded);
        string aoDetail = aoOverflow.Refused?.NotWritten ?? aoOverflow.Accepted.Detail ?? "";
        Assert.Contains("single-page TableDef", aoDetail, StringComparison.OrdinalIgnoreCase);

        SchemaOutcome cxOverflow = session.Writer().AddField(
            session.Workspace,
            new AddFieldRequest("WideEmptyMemo", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
            FixedTimestampBits);
        Assert.False(cxOverflow.Succeeded);
        string cxDetail = cxOverflow.Refused?.NotWritten ?? cxOverflow.Accepted.Detail ?? "";
        Assert.Contains("single-page TableDef", cxDetail, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Item 5 (BUG-REV-022 item 1): Repeat AppendOnly = True refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void Item5_SchemaWriter_RepeatAppendOnlyTrue_RefusesCleanlyWithoutDuplicatingVhColumns()
    {
        using var session = new MemorySession(CreateEmptyAccdb());

        SchemaOutcome createOut = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "HistT",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("Notes", NewFieldType.Memo),
                    new NewField("Notes2", NewFieldType.Memo),
                ],
                SchemaRoute.Dao,
                [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true, Unique: true)]),
            FixedTimestampBits,
            FixedTimestampBits);
        Assert.True(createOut.Succeeded, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
        session.Pages = createOut.ExtentPages;

        // First AppendOnly = True on Notes succeeds.
        SchemaOutcome firstAo = session.Writer().SetFieldAppendOnly(session.Workspace, "HistT", "Notes", appendOnly: true, FixedTimestampBits);
        Assert.True(firstAo.Succeeded, firstAo.Refused?.NotWritten ?? firstAo.Accepted.Detail);
        session.Pages = firstAo.ExtentPages;

        CatalogSnapshot catAfterFirst = session.OpenCatalog(readProperties: false);
        CatalogEntry vhTypeEntry = catAfterFirst.Entries.Single(e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
        CatalogEntry vhFlatEntry = catAfterFirst.Entries.Single(e => e.Name.Contains("_VersionHistory_", StringComparison.Ordinal));
        Assert.Equal(2, session.DecodeTableDef(vhTypeEntry.Id).Columns.Count);
        Assert.Equal(4, session.DecodeTableDef(vhFlatEntry.Id).Columns.Count);

        // Second AppendOnly = True on the SAME column (including different casing) must refuse cleanly!
        SchemaOutcome repeatAo = session.Writer().SetFieldAppendOnly(session.Workspace, "HistT", "notes", appendOnly: true, FixedTimestampBits);
        Assert.False(repeatAo.Succeeded);
        Assert.NotNull(repeatAo.Refused);
        Assert.Contains("NotModelled.RepeatAppendOnlyTrue", repeatAo.Refused!.Value.NotWritten!, StringComparison.Ordinal);

        // Verify neither backing table gained duplicate columns.
        Assert.Equal(2, session.DecodeTableDef(vhTypeEntry.Id).Columns.Count);
        Assert.Equal(4, session.DecodeTableDef(vhFlatEntry.Id).Columns.Count);

        // Enabling AppendOnly = True on a SECOND distinct Memo column (Notes2) still succeeds cleanly!
        SchemaOutcome secondColAo = session.Writer().SetFieldAppendOnly(session.Workspace, "HistT", "Notes2", appendOnly: true, FixedTimestampBits);
        Assert.True(secondColAo.Succeeded, secondColAo.Refused?.NotWritten ?? secondColAo.Accepted.Detail);
        session.Pages = secondColAo.ExtentPages;
        Assert.Equal(3, session.DecodeTableDef(vhTypeEntry.Id).Columns.Count);
        Assert.Equal(5, session.DecodeTableDef(vhFlatEntry.Id).Columns.Count);
    }

    // -------------------------------------------------------------------------
    // Item 6 (BUG-REV-023 items 1–2): DamageClassifier LVAL salvage budget & MSysComplexColumns schema
    // -------------------------------------------------------------------------

    [Fact]
    public void Item6a_DamageClassifier_AuditLongValue_BoundsAliasedCompletePayloadsToMaxTotalSalvageBytes()
    {
        using var session = new MemorySession(CreateEmptyAccdb());
        SchemaOutcome createOut = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "MemoAliased",
                [new NewField("ID", NewFieldType.Long), new NewField("M", NewFieldType.Memo)],
                SchemaRoute.Sql),
            FixedTimestampBits,
            FixedTimestampBits);
        Assert.True(createOut.Succeeded, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
        if (session.Workspace.NeedsCloseCommit(session.Cache))
        {
            Assert.Equal(MutationOpen.None, session.Workspace.PublishCloseCommit(session.Cache).Open);
        }
        session.Pages = Math.Max(createOut.ExtentPages, Math.Max(session.File.PageCount, session.Cache.KnownExtentPages));

        (TableDefinition table, MutationSemantics sem) = session.OpenTable("MemoAliased");
        // Insert 4 rows with a 200-byte Memo payload (100 UTF-16 chars => 200 bytes > 64-byte inline threshold => single-row LVAL).
        string memoText = new('A', 100);
        for (int i = 1; i <= 4; i++)
        {
            (TableDefinition curTable, MutationSemantics curSem) = session.OpenTable("MemoAliased");
            var rowWriter = new SameWidthWriter(new TableFootprints(session.Cache, D, curTable, session.Pages));
            CompiledChange ins = rowWriter.CompileInsert(
                curSem,
                [new NativeValue(NativeKind.Long) { Integer = i }, new NativeValue(NativeKind.Text) { Text = memoText }],
                autoNumberFloor: null);
            Assert.Null(ins.NotWritten);
            using PrivateOverlay ov = session.Cache.CreateOverlay(new LockerId(1));
            foreach (PageEdit pe in ins.Change!.Edits)
            {
                Assert.True(ov.Edit(pe.Page, pe.Delta).Succeeded);
            }
            PublicationOutcome pub = session.Cache.Publish(ov, session.File);
            Assert.True(pub.Succeeded, pub.Failure);
            session.Pages = Math.Max(session.Pages, Math.Max(session.File.PageCount, session.Cache.KnownExtentPages));
        }

        byte[] image = session.Snapshot();
        // Rewrite rows 1..3 on the table's data page to alias row 0's exact 12-byte LVAL descriptor (simulating LVAL aliasing amplification).
        TableDefinition freshDef = session.DecodeTableDef((int)table.FirstPage);
        IReadOnlyList<uint> ownedPages = UsageMaps.Pages(new PageSource(session.Cache), D, freshDef.OwnedMap, session.Pages, out _)!;
        uint dp = Assert.Single(ownedPages);
        Span<byte> dataPage = image.AsSpan((int)dp * D.PageSize, D.PageSize);
        SlotView s0 = DataPages.CheckedSlot(dataPage, 0, D, out _)!.Value;
        byte[] row0Body = dataPage.Slice(s0.Start, s0.Length).ToArray();
        // Copy row 0's body (containing the same LVAL descriptor) into slots 1..3 so all 4 rows alias the same 200-byte LVAL slot.
        for (int slot = 1; slot < 4; slot++)
        {
            byte[] clone = (byte[])row0Body.Clone();
            Assert.True(DataPages.TryReplaceRow(dataPage, slot, clone, D, out string? repFail), repFail);
        }

        // Budget of 500 bytes allows 2 complete 200-byte payloads (400 bytes), then rows 3 & 4 exceed remaining budget (100 bytes)!
        var policy = new RepairPolicy { MaxTotalSalvageBytes = 500 };
        DamageAuditReport report = DamageClassifier.Audit(image, policy, D);

        SalvageEntry[] lvalFailures =
        [
            .. report.Entries.Where(e =>
                e.ObjectName == "MemoAliased"
                && e.DamageClass == DamageClass.TruncatedLongValueChain
                && e.DefectEvidence.Contains("remaining salvage budget", StringComparison.Ordinal)),
        ];
        Assert.Equal(2, lvalFailures.Length);
    }

    [Theory]
    [InlineData(false)] // Missing required column "ColumnName"
    [InlineData(true)]  // Duplicate column "ComplexID"
    public void Item6b_DamageClassifier_Audit_MSysComplexColumns_FlagsMissingAndDuplicateRequiredColumns(bool duplicateInsteadOfMissing)
    {
        byte[] image = CreateEmptyAccdb();
        TableDefSegmentView seg = TableDefSegmentView.Open(18, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 4, out string? segFail)!;
        Assert.Null(segFail);
        TableDefinition orig = TableDefDecoder.Decode(seg, 18, D, out string? decFail)!;
        Assert.Null(decFail);
        TableDefSpec spec = TableDefEncoder.SpecOf(orig, out string? specFail)!;
        Assert.Null(specFail);

        List<ColumnSpec> mutatedCols = [.. spec.Columns];
        int colNameIdx = mutatedCols.FindIndex(c => c.Name == "ColumnName");
        Assert.True(colNameIdx >= 0);
        mutatedCols[colNameIdx] = mutatedCols[colNameIdx] with
        {
            Name = duplicateInsteadOfMissing ? "ComplexID" : "RenamedCol",
        };
        TableDefSpec mutatedSpec = spec with { Columns = mutatedCols };
        TableDefEncoder.Encode(image.AsSpan(18 * D.PageSize, D.PageSize), mutatedSpec, D);

        DamageAuditReport report = DamageClassifier.Audit(image, RepairPolicy.Default, D);
        SalvageEntry entry = Assert.Single(
            report.Entries,
            e => e.NativeObjectId == 18
                && e.ObjectName == "MSysComplexColumns"
                && e.RecoveryAction == "RecordDamagedComplexSystemTable");

        Assert.DoesNotContain("decode failed: .", entry.DefectEvidence, StringComparison.Ordinal);
        if (duplicateInsteadOfMissing)
        {
            Assert.Contains("duplicate column 'ComplexID'", entry.DefectEvidence, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("missing required column 'ColumnName'", entry.DefectEvidence, StringComparison.Ordinal);
        }
    }
}
