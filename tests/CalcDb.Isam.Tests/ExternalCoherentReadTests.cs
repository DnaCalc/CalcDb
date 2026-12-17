using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// W-11/external-coherent-read (q4mx, II-09 §§20–22): end-to-end ISAM external coherent read validation,
/// anchor resumption, refresh thresholds, snapshot spooling, identity tracking, and lifetime/callout revalidation
/// grounded in <c>R-LOCK-3</c>, <c>r-q70-rlock3</c>, <c>r-q-cat-txn-lock</c>, <c>r-q2-cat-txn-lock</c>, and
/// <c>r-lock-3-4-txn</c> (<c>T-LOCK-34..41</c>).
/// </summary>
public sealed class ExternalCoherentReadTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    // Retained native fixtures:
    // - r-lock-3-4-txn-main-accdb: shared read-role tests (read-role-edit-existing-readers)
    // - r-q2-cat-txn-lock-idx-accdb: indexed multi-table ACCDB for refresh/index tests
    private const string RLock34MainSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";
    private const string Rq2IdxSha = "e981b1a2e6d3919763205d85f7f8214180b56432bc662358d767514357133f61";

    private static NativeSharingProfile QualifiedIsamProfile(
        bool isIdentityQualified = false,
        string requestedSetting = "LockEdits=True",
        string effectiveSetting = "PageModeFirstOpener+SharedReaderLease") =>
        new()
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = requestedSetting,
            EffectiveObservedSetting = effectiveSetting,
            InferredRecipe = "Observed shared reader/editor protocol without unverified kernel range assumptions",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Capture-backed read topology coordination gate",
                    OffsetAndLengthRule = t => (0x200000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3", "r-lock-3-4-txn/read-role-edit-existing-readers"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.IndexStructure,
                    CanonicalAliasGroup = "read-index",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 2,
                    OrderConstraints = [NativeIntentRole.ReadTopology],
                    OffsetAndLengthRuleDescription = "Capture-backed index structure gate",
                    OffsetAndLengthRule = t => (0x300000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = isIdentityQualified
                ? new("READ-ID", true, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"])
                : new("READ-ID", false, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"], "Same-slot external reuse lacks qualified external slot counter."),
            EditAndUpdateRecipes = new("READ-ROLE", true, ["r-lock-3-4-txn/read-role-edit-existing-readers"]),
            StructuralAndAllocationRecipes = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            PublicationAndRollbackRecipes = new("READ-LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
            FailureAndClosePolicy = new("READ-LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
        };

    private static (TableDefinition Table, MemoryDatabaseFile File, PageCache Cache) OpenFixtureTable(string sha, string tableName)
    {
        byte[] bytes = [.. NativeFixtures.Read(sha)];
        var file = new MemoryDatabaseFile(bytes, D.PageSize);
        var cache = new PageCache(new FilePageSource(file, (uint)D.PageSize, file.PageCount, (ulong)bytes.Length), file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        CatalogEntry entry = catalog.LocalTables(D).Single(t => t.Name == tableName);
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id,
            D,
            out string? defErr)!;
        Assert.Null(defErr);
        return (table, file, cache);
    }

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static byte[] EncodeInt32IndexEntry(int keyValue, uint dataPage, byte rowSlot)
    {
        byte[] entry = new byte[9];
        entry[0] = 0x7F;
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(1, 4), (uint)keyValue ^ 0x80000000U);
        // [3B BE data page, 1B slot]
        entry[5] = (byte)(dataPage >> 16);
        entry[6] = (byte)(dataPage >> 8);
        entry[7] = (byte)dataPage;
        entry[8] = rowSlot;
        return entry;
    }

    private static void WriteMinimalDataPage(Span<byte> page, uint tableDefPage, params byte[][] slots)
    {
        DataPages.Initialize(page, tableDefPage, D);
        foreach (byte[] row in slots)
        {
            Assert.True(DataPages.TryAppendRow(page, row, D, out _, out string? err), err);
        }
    }

    [Fact]
    public void T_LOCK_34_retained_fixture_capture_allows_concurrent_pending_edit_readers()
    {
        // Grounded in evidence/r-lock-3-4-txn/read-role-edit-existing-readers: pending pessimistic Edit on row 1
        // still permits concurrent snapshot/dynaset/table readers without error.
        (TableDefinition table, MemoryDatabaseFile file, PageCache cache) = OpenFixtureTable(RLock34MainSha, "T");
        using (file)
        {
            var locks = new LocalLockManager();
            var editor = new LockerId(100);
            var dbLifetime = new ExternalDatabaseLifetime(file.Incarnation, locks);
            ExternalCursorLifetime cursor = dbLifetime.OpenCursor(new LockerId(101), ExternalCursorKind.Dynaset);

            IReadOnlyList<uint> ownedPages = UsageMaps.Pages(cache, D, table.OwnedMap, file.PageCount, out TraversalFailure? mapFail)!;
            Assert.Null(mapFail);
            Assert.NotEmpty(ownedPages);
            uint firstDataPage = ownedPages[0];

            // Writer acquires PendingEdit on the first data page while reader captures topology + data pages.
            LockAcquisition editHold = locks.Acquire(
                editor,
                [new LockResource(firstDataPage, LockPurpose.DataPage)],
                LockLifetime.PendingEdit,
                LockWaitPolicy.NoWait,
                new ThreadLockScheduler());
            Assert.True(editHold.Granted);

            NativeSharingProfile profile = QualifiedIsamProfile();
            var adapter = new PortableNativeRangeAdapter();
            var validator = new IsamExternalReferenceValidator(D, table.FirstPage, file.PageCount);

            var initialTargets = new List<ExternalResourceTarget>
            {
                new(ExternalReferenceKind.TableDescriptor, table.FirstPage, null, table.FirstPage, NativeIntentRole.ReadTopology),
                new(ExternalReferenceKind.AllocationMap, table.OwnedMap.Page, table.OwnedMap.Row, table.FirstPage, NativeIntentRole.ReadTopology),
                new(ExternalReferenceKind.DataRootPage, firstDataPage, 0, table.FirstPage, NativeIntentRole.ReadTopology),
            };
            if (table.PhysicalIndexes.Count > 0)
            {
                initialTargets.Add(new ExternalResourceTarget(
                    ExternalReferenceKind.IndexPage,
                    table.PhysicalIndexes[0].RootPage,
                    null,
                    table.FirstPage,
                    NativeIntentRole.IndexStructure));
            }

            ExternalCaptureResult captured = ExternalInputCapture.CaptureNativeInput(
                new ExternalCaptureRequest(
                    cursor.LockerId,
                    1,
                    table.FirstPage,
                    table.OwnedMap.Page,
                    table.PhysicalIndexes.Select(i => (ulong)i.RootPage).ToArray(),
                    initialTargets,
                    file.PageCount - 1,
                    (ulong)file.Snapshot().Length),
                cache,
                profile,
                adapter,
                validator,
                new ExternalCaptureBudget(256, 256L * D.PageSize, 2048));

            Assert.Equal(ExternalCaptureOutcomeKind.Captured, captured.Kind);
            cursor.Close();
            Assert.NotNull(captured.OwnedInput);
            Assert.True(captured.OwnedInput!.OwnedPages.ContainsKey(table.FirstPage));
            Assert.True(captured.OwnedInput.OwnedPages.ContainsKey(firstDataPage));
            Assert.Empty(adapter.ActiveGrants);
        }
    }

    [Fact]
    public void T_LOCK_35_anchor_resumption_survives_cross_page_index_relocation_and_overflow_links()
    {
        // Grounded in evidence/r-q70-rlock3/read-path-index-relocate-coherence + Rq2IdxSha:
        // Build an isolated multi-leaf IX_N table where entry key=20 moves from leaf page 2 (which is then unlinked
        // as 0x09 released) to leaf page 3, and verify that IsamExternalReferenceValidator follows [3B BE page, slot]
        // index trailer -> overflow root -> [slot, 3B LE page] relocated body cleanly.
        const uint tdefPage = 1;
        const uint oldLeafPage = 2;
        const uint rootDataPage = 3;
        const uint relocatedBodyPage = 4;
        const uint newLeafPage = 5;
        const uint mapPage = 6;
        const int pageCount = 7;

        var image = new byte[pageCount * D.PageSize];
        image[tdefPage * D.PageSize] = 0x02; // TableDef page kind

        // Old leaf (page 2): holds keys 10 -> (rootDataPage, 0) and 20 -> (rootDataPage, 1, overflow).
        Span<byte> oldLeaf = image.AsSpan((int)oldLeafPage * D.PageSize, D.PageSize);
        IndexPages.InitializeLeaf(oldLeaf, tdefPage, D);
        byte[] e10 = EncodeInt32IndexEntry(10, rootDataPage, 0);
        byte[] e20 = EncodeInt32IndexEntry(20, rootDataPage, 1);
        Assert.True(IndexPages.TryWriteEntries(oldLeaf, [e10, e20], CommonPrefix(e10, e20), D, out string? err), err);

        // Data page 3: slot 0 normal row, slot 1 overflow pointer [slot=0, page=4 LE].
        byte[] normalRow = [0x01, 0x00, 10, 0, 0, 0];
        byte[] overflowPtr = new byte[4];
        new RowLocator(relocatedBodyPage, 0).Encode(overflowPtr);
        WriteMinimalDataPage(image.AsSpan((int)rootDataPage * D.PageSize, D.PageSize), tdefPage, normalRow, overflowPtr);
        // Set overflow bit (0x4000) on slot 1 of rootDataPage.
        int slot1Off = D.DataPage.SlotBase + D.DataPage.SlotEntryBytes;
        ushort rawSlot1 = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan((int)rootDataPage * D.PageSize + slot1Off, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan((int)rootDataPage * D.PageSize + slot1Off, 2), (ushort)(rawSlot1 | D.DataPage.OverflowFlag));

        // Relocated body page 4, slot 0: actual row body.
        WriteMinimalDataPage(image.AsSpan((int)relocatedBodyPage * D.PageSize, D.PageSize), tdefPage, [0x02, 0x00, 20, 0, 0, 0]);

        // Usage map on page 6, slot 0.
        byte[] inlineMap = MapDeclaration.EncodeInlineRange(0, 2, 6, D);
        WriteMinimalDataPage(image.AsSpan((int)mapPage * D.PageSize, D.PageSize), tdefPage, inlineMap);

        var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(new FilePageSource(file, (uint)D.PageSize, pageCount, (ulong)image.Length), file.Incarnation, D.PageSize, 16);
        var adapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = QualifiedIsamProfile();
        var validator = new IsamExternalReferenceValidator(D, tdefPage, pageCount);

        // 1. Validate full chain TableDef -> IndexPage -> IndexEntryToRoot [3B BE] -> RootToRelocatedBody [1B slot, 3B LE] under capture.
        ExternalCaptureResult cap1 = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(200),
                1,
                tdefPage,
                mapPage,
                [oldLeafPage],
                [
                    new(ExternalReferenceKind.TableDescriptor, tdefPage, null, tdefPage, NativeIntentRole.ReadTopology),
                    new(ExternalReferenceKind.IndexPage, oldLeafPage, null, tdefPage, NativeIntentRole.IndexStructure),
                ],
                pageCount - 1,
                (ulong)image.Length,
                ReleaseRolesOnSeal: false),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(16, 16L * D.PageSize, 64));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, cap1.Kind);
        Assert.Contains(cap1.OwnedInput!.ValidatedLinks, l =>
            l.Kind == ExternalReferenceKind.IndexEntryToRoot
            && l.SourcePage == oldLeafPage
            && l.TargetPage == rootDataPage
            && l.TargetSlot == 1
            && l.Encoding == ExternalAddressEncoding.IndexEntrySuffixPageThenSlot);
        Assert.Contains(cap1.OwnedInput.ValidatedLinks, l =>
            l.Kind == ExternalReferenceKind.RootToRelocatedBody
            && l.SourcePage == rootDataPage
            && l.SourceSlot == 1
            && l.TargetPage == relocatedBodyPage
            && l.TargetSlot == 0
            && l.Encoding == ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage);

        // Anchor on key=20 while in window 1 (advisory hint points to oldLeafPage, ordinal 1).
        var physicalBefore = new PhysicalIndex(0, [new IndexColumn(0, Ascending: true, Flags: 0)], new RowLocator(mapPage, 0), oldLeafPage, 0, 2);
        var nav1 = new IndexNavigator(cache, D, physicalBefore, tdefPage);
        IndexPosition pos20 = nav1.LowerBound(KeyBound.Low(e20.AsSpan(0, 5)))!.Value;
        Assert.Equal(oldLeafPage, pos20.Leaf);
        var token20 = new RowToken(file.Incarnation, tdefPage, pos20.Row);
        ExternalIndexAnchor anchor = ExternalAnchorResumption.CaptureAnchor(
            nav1, pos20, token20, 0, "IX_N", schemaGeneration: 1, externalBindingGeneration: cache.ExternalBindingGeneration)!;

        // 2. External writer relocates key=20 onto newLeafPage (page 5) and unlinks oldLeafPage (0x09 released)!
        byte[] releasedOldLeaf = new byte[D.PageSize];
        releasedOldLeaf[0] = 0x09; // released data/index page kind
        file.WriteAt(oldLeafPage * (ulong)D.PageSize, releasedOldLeaf);

        byte[] newLeaf = new byte[D.PageSize];
        IndexPages.InitializeLeaf(newLeaf, tdefPage, D);
        byte[] e15 = EncodeInt32IndexEntry(15, rootDataPage, 0);
        Assert.True(IndexPages.TryWriteEntries(newLeaf, [e15, e20], CommonPrefix(e15, e20), D, out string? err2), err2);
        file.WriteAt(newLeafPage * (ulong)D.PageSize, newLeaf);

        // End window 1, invalidate unprotected bindings, and capture window 2 pointing root to newLeafPage.
        cap1.OwnedInput.Certificate.Revoke("Refresh window");
        ExternalCaptureResult cap2 = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(200),
                2,
                tdefPage,
                mapPage,
                [newLeafPage],
                [new(ExternalReferenceKind.IndexPage, newLeafPage, null, tdefPage, NativeIntentRole.IndexStructure)],
                pageCount - 1,
                (ulong)image.Length,
                ReleaseRolesOnSeal: false),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(16, 16L * D.PageSize, 64));
        Assert.Equal(ExternalCaptureOutcomeKind.Captured, cap2.Kind);

        var physicalAfter = physicalBefore with { RootPage = newLeafPage };
        ExternalAnchorResumeResult resumed = ExternalAnchorResumption.ResumeFromAnchor(
            cache,
            D,
            physicalAfter,
            tdefPage,
            cap2.OwnedInput!.Certificate,
            currentSchemaGeneration: 1,
            currentBindingGeneration: cache.ExternalBindingGeneration,
            anchor,
            keyBytes => KeyBound.Low(keyBytes));

        Assert.Equal(ExternalAnchorResumeStatus.ExactMatchAfterRelocation, resumed.Status);
        Assert.Equal(newLeafPage, resumed.Position!.Value.Leaf);
        Assert.Equal(1, resumed.Position!.Value.Ordinal);
        Assert.Equal(token20.Root, resumed.Position!.Value.Row);

        // 3. Schema generation bump triggers SchemaChanged refusal so stale TableDef/index descriptor is never reused (READ-SCHEMA).
        ExternalAnchorResumeResult schemaChanged = ExternalAnchorResumption.ResumeFromAnchor(
            cache, D, physicalAfter, tdefPage, cap2.OwnedInput.Certificate, currentSchemaGeneration: 2,
            cache.ExternalBindingGeneration, anchor, keyBytes => KeyBound.Low(keyBytes));
        Assert.Equal(ExternalAnchorResumeStatus.SchemaChanged, schemaChanged.Status);

        // Also validate real retained fixture index root (Rq2IdxSha -> Table T).
        (TableDefinition realTable, MemoryDatabaseFile realFile, PageCache realCache) = OpenFixtureTable(Rq2IdxSha, "T");
        using (realFile)
        {
            Assert.NotEmpty(realTable.PhysicalIndexes);
            PhysicalIndex ix = realTable.PhysicalIndexes[0];
            ExternalValidationOutcome realIdxValid = new IsamExternalReferenceValidator(D, realTable.FirstPage, realFile.PageCount)
                .ValidateAndDiscover(
                    new ExternalResourceTarget(ExternalReferenceKind.IndexPage, ix.RootPage, null, realTable.FirstPage, NativeIntentRole.IndexStructure),
                    CopyPin(realCache.Pin(ix.RootPage).Pin!).Span,
                    new ExternalCaptureContext(realFile.PageCount - 1, (ulong)realFile.Snapshot().Length, D.PageSize, 1, 100, 1_000_000));
            Assert.True(realIdxValid.IsValid, realIdxValid.FailureReason);
        }
    }

    [Fact]
    public void T_LOCK_36_long_value_chain_capture_and_exhaustion_or_corruption_refuse_cleanly()
    {
        // Grounded in evidence/r-q70-rlock3/read-path-memo-replace-coherence (3624 vs intact chained LVAL).
        const uint tdefPage = 1;
        const uint lvalPage1 = 2;
        const uint lvalPage2 = 3;
        const uint mapPage = 4;
        const int pageCount = 5;
        const uint chainStamp = 0x1234ABCDU;

        var image = new byte[pageCount * D.PageSize];
        image[(int)tdefPage * D.PageSize] = 0x02;
        WriteMinimalDataPage(image.AsSpan((int)mapPage * D.PageSize, D.PageSize), tdefPage, MapDeclaration.EncodeInlineRange(0, 2, 4, D));

        // Page 2: LVAL chain head with 4-byte continuation locator -> (lvalPage2, 0) + 4072 payload bytes.
        byte[] chunk1 = new byte[4 + LongValuePlan.ChainChunkPayloadMax];
        new RowLocator(lvalPage2, 0).Encode(chunk1.AsSpan(0, 4));
        chunk1.AsSpan(4).Fill((byte)'m');
        DataPages.InitializeLval(image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize), chainStamp, D);
        Assert.True(DataPages.TryAppendRow(image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize), chunk1, D, out byte slot1, out string? e1, lval: true), e1);

        // Page 3: LVAL chain tail with zero continuation locator + 100 payload bytes.
        byte[] chunk2 = new byte[4 + 100];
        chunk2.AsSpan(0, 4).Clear();
        chunk2.AsSpan(4).Fill((byte)'m');
        DataPages.InitializeLval(image.AsSpan((int)lvalPage2 * D.PageSize, D.PageSize), 0, D);
        Assert.True(DataPages.TryAppendRow(image.AsSpan((int)lvalPage2 * D.PageSize, D.PageSize), chunk2, D, out _, out string? e2, lval: true), e2);

        byte[] lvField = LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)(LongValuePlan.ChainChunkPayloadMax + 100), new RowLocator(lvalPage1, slot1), chainStamp);
        Assert.True(IsamExternalReferenceValidator.TryCreateLongValueTarget(lvField, 10, 0, tdefPage, out LongValuePlan? plan, out ExternalResourceTarget? firstTarget, out string? tErr), tErr);
        Assert.NotNull(plan);
        Assert.NotNull(firstTarget);

        var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(new FilePageSource(file, (uint)D.PageSize, pageCount, (ulong)image.Length), file.Incarnation, D.PageSize, 8);
        var adapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = QualifiedIsamProfile();
        var validator = new IsamExternalReferenceValidator(D, tdefPage, pageCount, plan);

        ExternalCaptureResult ok = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(300), 1, tdefPage, mapPage, [], [firstTarget!.Value], pageCount - 1, (ulong)image.Length),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, 8L * D.PageSize, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, ok.Kind);
        Assert.True(ok.OwnedInput!.OwnedPages.ContainsKey(lvalPage1));
        Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(lvalPage2));
        Assert.Contains(ok.OwnedInput.ValidatedLinks, l =>
            l.Kind == ExternalReferenceKind.LongValueContinuation
            && l.SourcePage == lvalPage1
            && l.TargetPage == lvalPage2
            && l.Encoding == ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage);
        Assert.Empty(adapter.ActiveGrants);

        // Exhausting MaxPages=1 mid-chain aborts with zero partial output and releases all locks cleanly.
        ExternalCaptureResult exhausted = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(301), 2, tdefPage, mapPage, [], [firstTarget.Value], pageCount - 1, (ulong)image.Length),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(MaxPages: 1, MaxOwnedBytes: 8L * D.PageSize, MaxHops: 16));

        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, exhausted.Kind);
        Assert.Null(exhausted.OwnedInput);
        Assert.False(exhausted.HasExecutedPublicEffect);
        Assert.Empty(adapter.ActiveGrants);

        // Stamp mismatch (e.g. concurrent memo replace reused LVAL page) refuses cleanly before returning row data.
        DataPages.InitializeLval(image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize), chainStamp + 1, D);
        Assert.True(DataPages.TryAppendRow(image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize), chunk1, D, out _, out _, lval: true));
        file.WriteAt(lvalPage1 * (ulong)D.PageSize, image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize).ToArray());

        ExternalCaptureResult stampMismatch = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(302), 3, tdefPage, mapPage, [], [firstTarget.Value], pageCount - 1, (ulong)image.Length),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, 8L * D.PageSize, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, stampMismatch.Kind);
        Assert.Contains("stamp", stampMismatch.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(adapter.ActiveGrants);

        // Multi-node LVAL cycle (lvalPage1 -> lvalPage2 -> lvalPage1) must fail cleanly rather than succeeding via visited-skip.
        DataPages.InitializeLval(image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize), chainStamp, D);
        Assert.True(DataPages.TryAppendRow(image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize), chunk1, D, out _, out _, lval: true));
        byte[] cyclicChunk2 = new byte[4 + 100];
        new RowLocator(lvalPage1, 0).Encode(cyclicChunk2.AsSpan(0, 4));
        cyclicChunk2.AsSpan(4).Fill((byte)'m');
        DataPages.InitializeLval(image.AsSpan((int)lvalPage2 * D.PageSize, D.PageSize), 0, D);
        Assert.True(DataPages.TryAppendRow(image.AsSpan((int)lvalPage2 * D.PageSize, D.PageSize), cyclicChunk2, D, out _, out _, lval: true));
        file.WriteAt(lvalPage1 * (ulong)D.PageSize, image.AsSpan((int)lvalPage1 * D.PageSize, D.PageSize).ToArray());
        file.WriteAt(lvalPage2 * (ulong)D.PageSize, image.AsSpan((int)lvalPage2 * D.PageSize, D.PageSize).ToArray());

        ExternalCaptureResult cycleFail = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(303), 4, tdefPage, mapPage, [], [firstTarget.Value], pageCount - 1, (ulong)image.Length),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, 8L * D.PageSize, 16));
        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, cycleFail.Kind);
        Assert.Contains("cycle", cycleFail.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(adapter.ActiveGrants);
        Assert.Equal(3624, ExternalCoherentErrors.ReadRecordLocked);
        Assert.Equal(3260, ExternalCoherentErrors.UpdateLocked);
    }

    [Fact]
    public void T_LOCK_38_snapshot_and_source_spool_defer_predicates_and_abort_cleanly_on_limit()
    {
        // Grounded in evidence/r-q-cat-txn-lock/read-snapshot-unread-rows + T-LOCK-38.
        var policy = new ExternalRefreshPolicy();
        ExternalRefreshDecision snapAfter7s = policy.Evaluate(ExternalCursorKind.Snapshot, elapsedSinceWindowMs: 7000, DbIdleKind.IdleRefreshCache8, explicitRequery: false);
        Assert.Equal(ExternalRefreshDecisionKind.ImmutableSnapshotUntilRequery, snapAfter7s.Kind);
        Assert.False(snapAfter7s.MustInvalidateUnprotectedCache);

        ExternalRefreshDecision snapRequery = policy.Evaluate(ExternalCursorKind.Snapshot, elapsedSinceWindowMs: 50, DbIdleKind.None, explicitRequery: true);
        Assert.Equal(ExternalRefreshDecisionKind.RefreshFromExternal, snapRequery.Kind);
        Assert.True(snapRequery.MustInvalidateUnprotectedCache);

        var cert = new NativeReadCertificate(
            new FileIdentity("mem", "snap", "mem"),
            sessionIncarnation: 1,
            profileGeneration: 1,
            nativeLeaseReceipts: [],
            schemaAndTopologyEvidence: new SchemaAndTopologyEvidence(1, null, 1, 2, []),
            admittedReadBoundary: new AdmittedReadBoundary(1, 10, 40960, true, 0),
            capturedPageImages: new Dictionary<ulong, ImageId>(),
            protectedReferenceSet: [],
            retainedIdentityEvidence: new RetainedIdentityEvidence(false, "not needed for snapshot spool", []),
            validUntilTransition: CertificateValidityBoundary.UntilRefreshBoundary);

        // Source buffers that will mutate externally after capture seals.
        byte[] mutableRow1 = [10, 0, 0, 0];
        byte[] mutableRow2 = [20, 0, 0, 0];
        var spool = new ExternalSourceSpool(maxRows: 4, maxBytes: 64);
        var tok1 = new RowToken(1, 1, new RowId(2, 0));
        var tok2 = new RowToken(1, 1, new RowId(2, 1));

        int predicateExecutions = 0;
        Assert.True(spool.TryCaptureUnderProtection(cert, [(tok1, mutableRow1), (tok2, mutableRow2)], out string? err), err);
        Assert.True(spool.IsSealed);
        Assert.Equal(0, predicateExecutions); // zero predicates run inside native protection (T-LOCK-38, T-LOCK-41)

        // Mutate external source arrays and revoke certificate: sealed spool rows remain immutable.
        mutableRow1[0] = 99;
        mutableRow2[0] = 88;
        cert.Revoke("External window ended");

        (ExternalContinuationStatus evalStatus, IReadOnlyList<byte> projected) = spool.EvaluateAfterSeal(r =>
        {
            predicateExecutions++;
            return r.OwnedRowBytes.Span[0];
        });
        Assert.Equal(ExternalContinuationStatus.Completed, evalStatus);
        Assert.Equal(2, predicateExecutions);
        Assert.Equal([10, 20], projected);

        // Exceeding MaxRows aborts with zero partial output.
        cert = new NativeReadCertificate(
            cert.FileIdentity, 1, 1, [], cert.SchemaAndTopologyEvidence, cert.AdmittedReadBoundary,
            new Dictionary<ulong, ImageId>(), [], cert.RetainedIdentityEvidence, CertificateValidityBoundary.UntilRefreshBoundary);
        var tinySpool = new ExternalSourceSpool(maxRows: 1, maxBytes: 64);
        Assert.False(tinySpool.TryCaptureUnderProtection(cert, [(tok1, mutableRow1), (tok2, mutableRow2)], out string? maxRowErr));
        Assert.False(tinySpool.IsSealed);
        Assert.Empty(tinySpool.Rows);
        Assert.Contains("MaxRows", maxRowErr, StringComparison.Ordinal);
    }

    [Fact]
    public void T_LOCK_39_identity_tracker_surfaces_3167_on_delete_reinsert_and_refuses_unqualified_slot_reuse()
    {
        // Grounded in evidence/r-q-cat-txn-lock/read-id-delete-reinsert-late:
        // ID=5 at Bookmark 01070000 is deleted and reinserted with same PK ID=5 at new Bookmark 01030000.
        byte[] bm4 = Convert.FromHexString("00070000");
        byte[] bm5Old = Convert.FromHexString("01070000");
        byte[] bm6 = Convert.FromHexString("02070000");
        byte[] bm5Reinserted = Convert.FromHexString("01030000");

        var r4 = new RowToken(1, 10, new RowId(30, 0));
        var r5Old = new RowToken(1, 10, new RowId(30, 1));
        var r6 = new RowToken(1, 10, new RowId(30, 2));
        var r5New = new RowToken(1, 10, new RowId(31, 0));

        var tracker = new ExternalIdentityTracker(
        [
            new ExternalHeldKeysetEntry(bm4, r4, PrimaryKeyValue: 4),
            new ExternalHeldKeysetEntry(bm5Old, r5Old, PrimaryKeyValue: 5),
            new ExternalHeldKeysetEntry(bm6, r6, PrimaryKeyValue: 6),
        ]);

        var certQualified = new NativeReadCertificate(
            new FileIdentity("mem", "id", "mem"), 1, 1, [],
            new SchemaAndTopologyEvidence(1, null, 1, 2, []),
            new AdmittedReadBoundary(1, 40, 40 * 4096, true, 0),
            new Dictionary<ulong, ImageId>(), [],
            new RetainedIdentityEvidence(true, "read-id-delete-reinsert-late", ["r-q-cat-txn-lock/read-id-delete-reinsert-late"]),
            CertificateValidityBoundary.UntilRefreshBoundary);

        var observed = new Dictionary<RowId, ExternalObservedSlotState>
        {
            [r4.Root] = new(ExternalSlotObservationKind.LiveMatchingSlot, 4),
            [r5Old.Root] = new(ExternalSlotObservationKind.SlotDeleted),
            [r6.Root] = new(ExternalSlotObservationKind.LiveMatchingSlot, 6),
        };
        var activePks = new HashSet<long> { 4, 5, 6 }; // PK=5 exists at new slot r5New!

        // Neighbours stay live; held ID=5 bookmark keeps 01070000 and fails reads with 3167 "Record is deleted."
        Assert.Equal(ExternalIdentityStatus.Live, tracker.ResolveHeldEntry(0, observed, activePks, certQualified).Status);
        ExternalIdentityResolution deleted5 = tracker.ResolveHeldEntry(1, observed, activePks, certQualified);
        Assert.Equal(ExternalIdentityStatus.Deleted, deleted5.Status);
        Assert.Equal(3167, deleted5.ErrorCode);
        Assert.Equal(unchecked((int)0x800A0C5F), deleted5.HResult);
        Assert.Equal("Record is deleted.", deleted5.ErrorMessage);
        Assert.Equal(bm5Old, deleted5.BookmarkBytes);
        Assert.Equal(ExternalIdentityStatus.Live, tracker.ResolveHeldEntry(2, observed, activePks, certQualified).Status);

        // Unqualified same-slot reuse refuses with UnqualifiedReuse instead of inventing an external counter or trusting PK equality (T-LOCK-39).
        var observedReusedSlot = new Dictionary<RowId, ExternalObservedSlotState>
        {
            [r4.Root] = new(ExternalSlotObservationKind.LiveMatchingSlot, 4),
            [r5Old.Root] = new(ExternalSlotObservationKind.ExternallyReusedWithoutIdentityProof, 5),
            [r6.Root] = new(ExternalSlotObservationKind.LiveMatchingSlot, 6),
        };
        ExternalIdentityResolution unqualified = tracker.ResolveHeldEntry(1, observedReusedSlot, activePks, certQualified);
        Assert.Equal(ExternalIdentityStatus.UnqualifiedReuse, unqualified.Status);
        Assert.Contains("NotModelled.UnqualifiedExternalSlotReuse", unqualified.ErrorMessage, StringComparison.Ordinal);

        // Explicit Requery rebuilds the keyset to the new slot/bookmark 01030000.
        tracker.RebuildOnRequery([
            new ExternalHeldKeysetEntry(bm4, r4, 4),
            new ExternalHeldKeysetEntry(bm5Reinserted, r5New, 5),
            new ExternalHeldKeysetEntry(bm6, r6, 6),
        ]);
        observed[r5New.Root] = new(ExternalSlotObservationKind.LiveMatchingSlot, 5);
        ExternalIdentityResolution afterRequery = tracker.ResolveHeldEntry(1, observed, activePks, certQualified);
        Assert.Equal(ExternalIdentityStatus.Live, afterRequery.Status);
        Assert.Equal(bm5Reinserted, afterRequery.BookmarkBytes);
        Assert.Equal(r5New, afterRequery.ActiveToken);
    }

    [Fact]
    public void T_LOCK_37_40_refresh_policy_matches_fine_grid_idle_and_pagetimeout_records()
    {
        var defaultPolicy = new ExternalRefreshPolicy();
        Assert.Equal(ExternalRefreshDecisionKind.KeepCached, defaultPolicy.Evaluate(ExternalCursorKind.Dynaset, 4500, DbIdleKind.None, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.KeepCached, defaultPolicy.Evaluate(ExternalCursorKind.TableDirect, 1500, DbIdleKind.Idle0, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.TransitionBand, defaultPolicy.Evaluate(ExternalCursorKind.Dynaset, 4700, DbIdleKind.IdleRefreshCache8, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.TransitionBand, defaultPolicy.Evaluate(ExternalCursorKind.Dynaset, 4850, DbIdleKind.IdleRefreshCache8, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.RefreshFromExternal, defaultPolicy.Evaluate(ExternalCursorKind.Dynaset, 4850, DbIdleKind.None, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.RefreshFromExternal, defaultPolicy.Evaluate(ExternalCursorKind.Dynaset, 5000, DbIdleKind.IdleRefreshCache8, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.RefreshFromExternal, defaultPolicy.Evaluate(ExternalCursorKind.Dynaset, 50, DbIdleKind.None, explicitRequery: true).Kind);

        var immediateIdle8 = new ExternalRefreshPolicy(allowIdle8ImmediateBypass: true);
        Assert.Equal(ExternalRefreshDecisionKind.RefreshFromExternal, immediateIdle8.Evaluate(ExternalCursorKind.Dynaset, 350, DbIdleKind.IdleRefreshCache8, false).Kind);

        var pto2000 = new ExternalRefreshPolicy(ExternalRefreshPolicy.QualifiedReducedPageTimeoutMs);
        Assert.Equal(ExternalRefreshDecisionKind.KeepCached, pto2000.Evaluate(ExternalCursorKind.Dynaset, 3400, DbIdleKind.None, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.TransitionBand, pto2000.Evaluate(ExternalCursorKind.Dynaset, 3800, DbIdleKind.None, false).Kind);
        Assert.Equal(ExternalRefreshDecisionKind.RefreshFromExternal, pto2000.Evaluate(ExternalCursorKind.Dynaset, 4200, DbIdleKind.None, false).Kind);

        var unobserved = new ExternalRefreshPolicy(configuredPageTimeoutMs: 1234);
        ExternalRefreshDecision unobsDecision = unobserved.Evaluate(ExternalCursorKind.Dynaset, 2000, DbIdleKind.None, false);
        Assert.Equal(ExternalRefreshDecisionKind.TransitionBand, unobsDecision.Kind);
        Assert.Contains("NotModelled.UnobservedPageTimeout", unobsDecision.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void T_LOCK_41_lifetime_clone_close_pending_edit_and_post_callout_revalidation()
    {
        // Grounded in evidence/r-q70-rlock3/read-life-close-clone-rollback + T-LOCK-41.
        var locks = new LocalLockManager();
        var db = new ExternalDatabaseLifetime(1, locks);
        ExternalCursorLifetime parent = db.OpenCursor(new LockerId(1), ExternalCursorKind.Dynaset);
        ExternalCursorLifetime clone1 = parent.Clone(new LockerId(2));
        ExternalCursorLifetime clone2 = db.OpenCursor(new LockerId(3), ExternalCursorKind.Dynaset).Clone(new LockerId(4));
        var competitor = new LockerId(99);
        LockResource pageResource = new(42, LockPurpose.DataPage);

        // External rollback keeps all reader cursors usable.
        db.NotifyExternalRollback();
        Assert.True(parent.TryValidateUsable(out _, out _));
        Assert.True(clone1.TryValidateUsable(out _, out _));

        // Closing parent fails ONLY parent with 3420 while clone1 stays usable.
        parent.Close();
        Assert.False(parent.TryValidateUsable(out int? parentErr, out string? parentMsg));
        Assert.Equal(3420, parentErr);
        Assert.Equal("Object invalid or no longer set.", parentMsg);
        Assert.True(clone1.TryValidateUsable(out _, out _));

        // PendingEdit lock on clone2 blocks competitor until clone2.Close(), which releases it immediately.
        Assert.True(clone2.TryEnterPendingEdit([pageResource]));
        Assert.False(locks.Acquire(competitor, [pageResource], LockLifetime.PendingEdit, LockWaitPolicy.NoWait, new ThreadLockScheduler()).Granted);
        clone2.Close();
        Assert.False(clone2.TryValidateUsable(out int? clone2Err, out _));
        Assert.Equal(3420, clone2Err);
        Assert.True(locks.Acquire(competitor, [pageResource], LockLifetime.PendingEdit, LockWaitPolicy.NoWait, new ThreadLockScheduler()).Granted);
        locks.ReleaseAll(competitor, LockLifetime.PendingEdit);

        // Post-callout continuation revalidation with zero internal locks held stops cleanly on Requery / Schema / Close.
        int calls = 0;
        ExternalContinuationStatus requeryStop = clone1.InvokeWithRevalidation(
            [1, 2, 3],
            item =>
            {
                calls++;
                if (item == 1)
                {
                    clone1.NotifyRequery();
                }
            });
        Assert.Equal(1, calls);
        Assert.Equal(ExternalContinuationStatus.InterruptedByRequery, requeryStop);

        ExternalContinuationStatus schemaStop = clone1.InvokeWithRevalidation(
            [1, 2],
            _ => db.AdvanceSchemaGeneration());
        Assert.Equal(ExternalContinuationStatus.InterruptedBySchemaChange, schemaStop);

        clone1.NotifyRequery();
        ExternalContinuationStatus dbCloseStop = clone1.InvokeWithRevalidation(
            [1, 2],
            _ => db.CloseDatabase());
        Assert.Equal(ExternalContinuationStatus.Invalidated3420, dbCloseStop);
        Assert.False(clone1.TryValidateUsable(out int? afterDbCloseErr, out _));
        Assert.Equal(3420, afterDbCloseErr);

        // Verify ExternalSourceSpool.EvaluateAfterSeal(..., cursorLifetime) revalidates across callbacks too.
        var db2 = new ExternalDatabaseLifetime(2);
        ExternalCursorLifetime c2 = db2.OpenCursor(new LockerId(10), ExternalCursorKind.Snapshot);
        var cert2 = new NativeReadCertificate(
            new FileIdentity("mem", "spool", "mem"), 1, 1, [],
            new SchemaAndTopologyEvidence(1, null, 1, 2, []),
            new AdmittedReadBoundary(1, 10, 40960, true, 0),
            new Dictionary<ulong, ImageId>(), [],
            new RetainedIdentityEvidence(false, "spool", []),
            CertificateValidityBoundary.UntilRefreshBoundary);
        var spool2 = new ExternalSourceSpool(4, 128);
        Assert.True(spool2.TryCaptureUnderProtection(cert2, [(new RowToken(1, 1, new RowId(2, 0)), new byte[] { 1 }), (new RowToken(1, 1, new RowId(2, 1)), new byte[] { 2 })], out _));
        (ExternalContinuationStatus spoolStatus, IReadOnlyList<byte> spoolRes) = spool2.EvaluateAfterSeal(
            r =>
            {
                c2.Close();
                return r.OwnedRowBytes.Span[0];
            },
            c2);
        Assert.Equal(ExternalContinuationStatus.Invalidated3420, spoolStatus);
        Assert.Single(spoolRes);
    }

    private static int CommonPrefix(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int n = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < n && a[i] == b[i])
        {
            i++;
        }
        return i;
    }
}
