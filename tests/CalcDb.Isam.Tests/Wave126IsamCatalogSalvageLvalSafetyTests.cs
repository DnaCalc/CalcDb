using System.Buffers.Binary;
using System.Text;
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
/// Wave 126 Track 2 regression tests (<c>BUG-CRB-094</c>, <c>BUG-CRB-108</c>; <c>T-PLAT-49</c>, <c>T-LOCK-35</c>,
/// <c>T-LOCK-36</c>, <c>R-CURSOR-1</c>, <c>R-FMT-2</c>):
/// <list type="bullet">
///   <item>Hermetic <see cref="ConservativeRepairer.Salvage"/> preserving relative <c>Type = 6</c> linked payloads
///   independent of host CWD across both clean and damaged salvage paths.</item>
///   <item>Brace-aware &amp; embedded-NUL-safe <see cref="DatabaseCompactor.Compact"/> linked-path normalization
///   returning <see cref="CompactFailureKind.Malformed"/> instead of throwing unhandled path exceptions.</item>
///   <item><see cref="IsamExternalReferenceValidator"/> per-target <see cref="ExternalLongValueExpectation"/> propagation
///   across multi-hop LVAL chains and multi-LVAL-column rows with <c>expectedLongValue == null</c>.</item>
///   <item><see cref="PopulationFamily.Requery"/> overlay extent inclusion for unpublished transaction pages and
///   <see cref="TableCursor.SetPercentPosition"/> post-delete 0-row <see cref="CursorFailure.OutOfRange"/> refusal.</item>
///   <item><see cref="SameWidthWriter.Compile"/> deferred <see cref="PageAllocator.TryReserveExtent"/> excluding live
///   index-split pages from <see cref="PhysicalChange.ReleasedAtClose"/> with zero duplicates, and <c>IgnoreNulls</c>
///   <c>Null -&gt; non-Null</c> <c>UPDATE</c> counter handling.</item>
/// </list>
/// </summary>
public sealed class Wave126IsamCatalogSalvageLvalSafetyTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Unspecified);
    private static readonly ulong FixedDateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-094: ConservativeRepairer.Salvage hermetic determinism (T-PLAT-49)
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_094_ConservativeRepairer_Salvage_preserves_relative_links_hermetically_on_clean_and_damaged_paths()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        const string relDb = @"rel\backend.accdb";
        const string relConnect = @";DATABASE=rel\backend.accdb";

        byte[] withLink = AppendLinkedTableRow(baseDb, 0x0030_0001, "LnkRel", relDb, relConnect, "Remote");

        // 1. Clean salvage path (DatabaseCompactor.Compact with ResolveRelativeLinks: false) MUST NOT resolve relative paths against CWD.
        ConservativeRepairResult cleanSalvage = ConservativeRepairer.Salvage(withLink, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, cleanSalvage.Manifest.Status);
        Assert.NotNull(cleanSalvage.DestinationImage);
        Assert.Empty(Inspector.Inspect(cleanSalvage.DestinationImage!, D).Problems);

        CatalogEntry cleanEntry = ReadCatalogEntry(cleanSalvage.DestinationImage!, "LnkRel");
        Assert.Equal(relDb, cleanEntry.Database);
        Assert.Equal(relConnect, cleanEntry.Connect);

        // 2. CompactRequest(ResolveRelativeLinks: false) is completely insensitive to WorkingDirectory.
        CompactResult hermA = DatabaseCompactor.Compact(withLink, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits, WorkingDirectory: @"C:\dirA", ResolveRelativeLinks: false), D);
        CompactResult hermB = DatabaseCompactor.Compact(withLink, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits, WorkingDirectory: @"D:\dirB\sub", ResolveRelativeLinks: false), D);
        Assert.True(hermA.Succeeded, hermA.Detail);
        Assert.True(hermB.Succeeded, hermB.Detail);
        Assert.Equal(hermA.Image!, hermB.Image!);

        // 3. Default CompactRequest(ResolveRelativeLinks: true) still resolves relative links per rb-compact-linked-database.
        string workDir = Path.Combine(Path.GetPathRoot(Path.GetTempPath()) ?? Path.DirectorySeparatorChar.ToString(), "w126_work");
        string expectedFull = Path.GetFullPath(Path.Combine(workDir, relDb));
        CompactResult compactResolved = DatabaseCompactor.Compact(withLink, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits, WorkingDirectory: workDir), D);
        Assert.True(compactResolved.Succeeded, compactResolved.Detail);
        CatalogEntry resolvedEntry = ReadCatalogEntry(compactResolved.Image!, "LnkRel");
        Assert.Equal(expectedFull, resolvedEntry.Database);
        Assert.Equal($";DATABASE={expectedFull}", resolvedEntry.Connect);

        // 4. Damaged salvage path (BuildImageFromModel with resolveRelativeLinks: false) MUST also preserve relative links hermetically.
        byte[] withTableAndLink = CreateUserTableAndInsertRow(withLink, "TGood");
        byte[] withTwoTables = CreateUserTableAndInsertRow(withTableAndLink, "TBad");
        uint tBadPage = (uint)ReadCatalogEntry(withTwoTables, "TBad").Id;
        withTwoTables[(int)tBadPage * D.PageSize] = 0xFF; // corrupt TBad TableDef page kind -> damaged salvage!

        ConservativeRepairResult damagedSalvage = ConservativeRepairer.Salvage(withTwoTables, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.SalvagedWithManifest, damagedSalvage.Manifest.Status);
        Assert.NotNull(damagedSalvage.DestinationImage);
        Assert.Empty(Inspector.Inspect(damagedSalvage.DestinationImage!, D).Problems);

        CatalogEntry damagedLinkEntry = ReadCatalogEntry(damagedSalvage.DestinationImage!, "LnkRel");
        Assert.Equal(relDb, damagedLinkEntry.Database);
        Assert.Equal(relConnect, damagedLinkEntry.Connect);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-094: Brace-aware & NUL-safe linked-path normalization
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_094_DatabaseCompactor_linked_path_normalization_is_brace_aware_and_handles_embedded_NUL_without_throwing()
    {
        string rootDir = Path.GetPathRoot(Path.GetTempPath()) ?? Path.DirectorySeparatorChar.ToString();
        string workDir = Path.Combine(rootDir, "w126_b");
        string expectedReal = Path.GetFullPath(Path.Combine(workDir, @"sub\real.accdb"));
        string expectedSemi = Path.GetFullPath(Path.Combine(workDir, @"dir;sub\db.accdb"));
        string expectedBrace = Path.GetFullPath(Path.Combine(workDir, @"dir}sub\db.accdb"));

        // 1. Braced PWD containing ';DATABASE=rel', escaped '}}' in PWD, braced relative path with ';',
        //    and braced relative path with escaped '}}' all normalize cleanly in DatabaseCompactor.Compact.
        byte[] db = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        db = AppendLinkedTableRow(db, 0x0030_0001, "LnkPwdFake", @"sub\real.accdb", @"MS Access;PWD={a;DATABASE=rel};DATABASE=sub\real.accdb", "R1");
        db = AppendLinkedTableRow(db, 0x0030_0002, "LnkPwdEsc", @"sub\real.accdb", @"MS Access;PWD={a}};DATABASE=fake};DATABASE=sub\real.accdb", "R2");
        db = AppendLinkedTableRow(db, 0x0030_0003, "LnkSemi", @"dir;sub\db.accdb", @";DATABASE={dir;sub\db.accdb};PWD=secret", "R3");
        db = AppendLinkedTableRow(db, 0x0030_0004, "LnkBraceEsc", @"dir}sub\db.accdb", @";DATABASE={dir}}sub\db.accdb}", "R4");
        db = AppendLinkedTableRow(db, 0x0030_0006, "LnkLeadWsAbs", @"C:\abs\db.accdb", @";DATABASE= C:\abs\db.accdb;PWD=ok", "R6");
        db = AppendLinkedTableRow(db, 0x0030_0007, "LnkLeadWsRel", @"sub\real.accdb", @";DATABASE= sub\real.accdb;PWD=ok", "R7");

        CompactResult compacted = DatabaseCompactor.Compact(db, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits, WorkingDirectory: workDir), D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind}: {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

        Assert.Equal($@"MS Access;PWD={{a;DATABASE=rel}};DATABASE={expectedReal}", ReadCatalogEntry(compacted.Image!, "LnkPwdFake").Connect);
        Assert.Equal($@"MS Access;PWD={{a}}}};DATABASE=fake}};DATABASE={expectedReal}", ReadCatalogEntry(compacted.Image!, "LnkPwdEsc").Connect);
        Assert.Equal($@";DATABASE={{{expectedSemi}}};PWD=secret", ReadCatalogEntry(compacted.Image!, "LnkSemi").Connect);
        Assert.Equal($@";DATABASE={{{expectedBrace.Replace("}", "}}", StringComparison.Ordinal)}}}", ReadCatalogEntry(compacted.Image!, "LnkBraceEsc").Connect);
        Assert.Equal(@";DATABASE= C:\abs\db.accdb;PWD=ok", ReadCatalogEntry(compacted.Image!, "LnkLeadWsAbs").Connect);
        Assert.Equal($@";DATABASE= {expectedReal};PWD=ok", ReadCatalogEntry(compacted.Image!, "LnkLeadWsRel").Connect);

        // 2. Unbraced relative path resolved against a working directory containing ';' is automatically braced.
        string semiWorkDir = Path.Combine(rootDir, "w126;semi");
        string expectedSemiWork = Path.GetFullPath(Path.Combine(semiWorkDir, @"sub\real.accdb"));
        byte[] unbracedDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        unbracedDb = AppendLinkedTableRow(unbracedDb, 0x0030_0005, "LnkAutoBrace", @"sub\real.accdb", @";DATABASE=sub\real.accdb;PWD=ok", "R5");
        CompactResult compactedSemi = DatabaseCompactor.Compact(unbracedDb, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits, WorkingDirectory: semiWorkDir), D);
        Assert.True(compactedSemi.Succeeded, $"{compactedSemi.FailureKind}: {compactedSemi.Detail}");
        Assert.Equal($@";DATABASE={{{expectedSemiWork}}};PWD=ok", ReadCatalogEntry(compactedSemi.Image!, "LnkAutoBrace").Connect);

        // 3. Embedded NUL in Database, embedded NUL in Connect (relative and rooted), and unterminated '{' in Connect
        //    MUST return CompactFailureKind.Malformed instead of throwing ArgumentException / NotSupportedException.
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);

        byte[] nulDb = AppendLinkedTableRow(baseDb, 0x0030_0010, "LnkNulDb", "child.accdb\0garbage", ";DATABASE=good.accdb", "R");
        CompactResult resNulDb = DatabaseCompactor.Compact(nulDb, new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir), D);
        Assert.False(resNulDb.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, resNulDb.FailureKind);

        byte[] nulConn = AppendLinkedTableRow(baseDb, 0x0030_0011, "LnkNulConn", "good.accdb", ";DATABASE=child.accdb\0garbage", "R");
        CompactResult resNulConn = DatabaseCompactor.Compact(nulConn, new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir), D);
        Assert.False(resNulConn.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, resNulConn.FailureKind);

        byte[] rootedNulConn = AppendLinkedTableRow(baseDb, 0x0030_0012, "LnkRootedNul", "good.accdb", ";DATABASE=C:\\bad\0path.accdb", "R");
        CompactResult resRootedNul = DatabaseCompactor.Compact(rootedNulConn, new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir), D);
        Assert.False(resRootedNul.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, resRootedNul.FailureKind);

        byte[] untermBrace = AppendLinkedTableRow(baseDb, 0x0030_0013, "LnkUnterm", "good.accdb", @";DATABASE={dir;sub\unterminated", "R");
        CompactResult resUnterm = DatabaseCompactor.Compact(untermBrace, new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir), D);
        Assert.False(resUnterm.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, resUnterm.FailureKind);

        // Gate 4 Major #1 & Minor #2 regressions: embedded NUL immediately before ';' (unbraced and braced), and
        // unterminated '{' in a preceding parameter before DATABASE=, MUST fail Malformed instead of passing silently.
        byte[] nulBeforeSemi = AppendLinkedTableRow(baseDb, 0x0030_0014, "LnkNulSemi", "good.accdb", ";DATABASE=child.accdb\0;PWD=secret", "R");
        CompactResult resNulSemi = DatabaseCompactor.Compact(nulBeforeSemi, new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir), D);
        Assert.False(resNulSemi.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, resNulSemi.FailureKind);

        byte[] bracedNulBeforeSemi = AppendLinkedTableRow(baseDb, 0x0030_0015, "LnkBracedNulSemi", "good.accdb", ";DATABASE={child.accdb}\0;PWD=secret", "R");
        CompactResult resBracedNulSemi = DatabaseCompactor.Compact(bracedNulBeforeSemi, new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir), D);
        Assert.False(resBracedNulSemi.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, resBracedNulSemi.FailureKind);

        byte[] untermEarlier = AppendLinkedTableRow(baseDb, 0x0030_0016, "LnkUntermEarlier", "good.accdb", @"MS Access;PWD={oops;DATABASE=sub\real.accdb", "R");
        CompactResult resUntermEarlier = DatabaseCompactor.Compact(untermEarlier, new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir), D);
        Assert.False(resUntermEarlier.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, resUntermEarlier.FailureKind);

        // 4. ConservativeRepairer.Salvage on the same embedded-NUL database succeeds hermetically without throwing!
        ConservativeRepairResult salvageNul = ConservativeRepairer.Salvage(nulDb, RepairPolicy.Default, D);
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, salvageNul.Manifest.Status);
        Assert.NotNull(salvageNul.DestinationImage);
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-108: IsamExternalReferenceValidator per-target LongValuePlan propagation
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_108_IsamExternalReferenceValidator_propagates_per_target_LongValuePlan_across_chains_and_multi_LVAL_columns()
    {
        const uint tdefPage = 1;
        const uint mapPage = 2;
        const uint chain1Head = 3;
        const uint chain1Mid = 4;
        const uint chain1Tail = 5;
        const uint chain2Head = 6;
        const uint chain2Tail = 7;
        const uint singlePage = 8;
        const int pageCount = 9;
        const uint stamp1 = 0x11223344u;
        const uint stamp2 = 0x55667788u;

        byte[] image = new byte[pageCount * D.PageSize];
        image[(int)tdefPage * D.PageSize] = 0x02;
        WriteMinimalDataPage(image.AsSpan((int)mapPage * D.PageSize, D.PageSize), tdefPage, MapDeclaration.EncodeInlineRange(0, 2, 8, D));

        // Chain 1 (3 pages: 3 -> 4 -> 5, stamp1).
        byte slot1Head = WriteChainChunk(image, chain1Head, stamp1, nextPage: chain1Mid, nextSlot: 0, LongValuePlan.ChainChunkPayloadMax, (byte)'A');
        WriteChainChunk(image, chain1Mid, 0, nextPage: chain1Tail, nextSlot: 0, LongValuePlan.ChainChunkPayloadMax, (byte)'B');
        WriteChainChunk(image, chain1Tail, 0, nextPage: 0, nextSlot: 0, 120, (byte)'C');

        // Chain 2 (2 pages: 6 -> 7, stamp2).
        byte slot2Head = WriteChainChunk(image, chain2Head, stamp2, nextPage: chain2Tail, nextSlot: 0, LongValuePlan.ChainChunkPayloadMax, (byte)'D');
        WriteChainChunk(image, chain2Tail, 0, nextPage: 0, nextSlot: 0, 80, (byte)'E');

        // SingleRow LVAL on page 8 whose first 4 bytes look like a non-zero locator (must NOT be chased as a chain!).
        byte[] singlePayload = new byte[120];
        new RowLocator(chain1Head, 0).Encode(singlePayload.AsSpan(0, 4));
        singlePayload.AsSpan(4).Fill((byte)'S');
        DataPages.InitializeLval(image.AsSpan((int)singlePage * D.PageSize, D.PageSize), 0, D);
        Assert.True(DataPages.TryAppendRow(image.AsSpan((int)singlePage * D.PageSize, D.PageSize), singlePayload, D, out byte singleSlot, out string? sErr, lval: true), sErr);

        byte[] fieldChain1 = LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)(2 * LongValuePlan.ChainChunkPayloadMax + 120), new RowLocator(chain1Head, slot1Head), stamp1);
        byte[] fieldChain2 = LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)(LongValuePlan.ChainChunkPayloadMax + 80), new RowLocator(chain2Head, slot2Head), stamp2);
        byte[] fieldSingle = LongValuePlan.EncodeReference(LongValueForm.SingleRow, 120u, new RowLocator(singlePage, singleSlot), 0);

        Assert.True(IsamExternalReferenceValidator.TryCreateLongValueTarget(fieldChain1, 2, 0, tdefPage, out _, out ExternalResourceTarget? t1, out string? e1), e1);
        Assert.True(IsamExternalReferenceValidator.TryCreateLongValueTarget(fieldChain2, 2, 0, tdefPage, out _, out ExternalResourceTarget? t2, out string? e2), e2);
        Assert.True(IsamExternalReferenceValidator.TryCreateLongValueTarget(fieldSingle, 2, 0, tdefPage, out _, out ExternalResourceTarget? t3, out string? e3), e3);

        Assert.True(t1!.Value.LongValueExpectation is { IsChain: true, ExpectedStamp: stamp1 });
        Assert.True(t2!.Value.LongValueExpectation is { IsChain: true, ExpectedStamp: stamp2 });
        Assert.True(t3!.Value.LongValueExpectation is { IsChain: false, ExpectedLength: 120u });

        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(new FilePageSource(file, (uint)D.PageSize, pageCount, (ulong)image.Length), file.Incarnation, D.PageSize, 16);
        var adapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = QualifiedIsamProfile();

        // Validator constructed with expectedLongValue == null (the default!) MUST discover & validate all 3 LVAL columns!
        var validator = new IsamExternalReferenceValidator(D, tdefPage, pageCount);

        ExternalCaptureResult ok = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(100), 1, tdefPage, mapPage, [], [t1.Value, t2.Value, t3.Value], pageCount - 1, (ulong)image.Length),
            cache, profile, adapter, validator, new ExternalCaptureBudget(16, 16L * D.PageSize, 32));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, ok.Kind);
        Assert.True(ok.OwnedInput!.OwnedPages.ContainsKey(chain1Head));
        Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(chain1Mid));
        Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(chain1Tail));
        Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(chain2Head));
        Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(chain2Tail));
        Assert.True(ok.OwnedInput.OwnedPages.ContainsKey(singlePage));
        Assert.Contains(ok.OwnedInput.ValidatedLinks, l => l.Kind == ExternalReferenceKind.LongValueContinuation && l.SourcePage == chain1Head && l.TargetPage == chain1Mid);
        Assert.Contains(ok.OwnedInput.ValidatedLinks, l => l.Kind == ExternalReferenceKind.LongValueContinuation && l.SourcePage == chain1Mid && l.TargetPage == chain1Tail);
        Assert.Contains(ok.OwnedInput.ValidatedLinks, l => l.Kind == ExternalReferenceKind.LongValueContinuation && l.SourcePage == chain2Head && l.TargetPage == chain2Tail);
        Assert.DoesNotContain(ok.OwnedInput.ValidatedLinks, l => l.SourcePage == singlePage);
        Assert.Empty(adapter.ActiveGrants);

        // Per-target stamp mismatch on column 2 fails cleanly even when expectedLongValue == null.
        byte[] badStampField2 = LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)(LongValuePlan.ChainChunkPayloadMax + 80), new RowLocator(chain2Head, slot2Head), stamp2 + 1);
        Assert.True(IsamExternalReferenceValidator.TryCreateLongValueTarget(badStampField2, 2, 0, tdefPage, out _, out ExternalResourceTarget? t2Bad, out _));
        ExternalCaptureResult stampFail = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(101), 2, tdefPage, mapPage, [], [t1.Value, t2Bad!.Value], pageCount - 1, (ulong)image.Length),
            cache, profile, adapter, validator, new ExternalCaptureBudget(16, 16L * D.PageSize, 32));
        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, stampFail.Kind);
        Assert.Contains("stamp", stampFail.FailureReason, StringComparison.OrdinalIgnoreCase);

        // Per-target SingleRow length mismatch fails cleanly even when expectedLongValue == null.
        byte[] tooLongSingleField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, 200u, new RowLocator(singlePage, singleSlot), 0);
        Assert.True(IsamExternalReferenceValidator.TryCreateLongValueTarget(tooLongSingleField, 2, 0, tdefPage, out _, out ExternalResourceTarget? t3TooLong, out _));
        ExternalCaptureResult lenFail = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(102), 3, tdefPage, mapPage, [], [t3TooLong!.Value], pageCount - 1, (ulong)image.Length),
            cache, profile, adapter, validator, new ExternalCaptureBudget(16, 16L * D.PageSize, 32));
        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, lenFail.Kind);
        Assert.Contains("shorter than expected", lenFail.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-108: PopulationFamily.Requery overlay extent & TableCursor.SetPercentPosition 0-row refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_108_PopulationFamily_Requery_sees_unpublished_overlay_pages_beyond_committed_extent()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        var cleanup = new List<OwnedVariant>();
        byte[] seededBytes;
        try
        {
            using (var session = new MemorySession(baseDb))
            {
                SchemaOutcome created = session.Writer().CreateTable(
                    session.Workspace,
                    new CreateTableRequest(
                        "T",
                        [new NewField("ID", NewFieldType.Long, Required: true), new NewField("Pad", NewFieldType.Text, Size: 255)],
                        SchemaRoute.Sql,
                        Indexes: [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)]),
                    FixedDateBits, FixedDateBits);
                Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
                session.SyncPages();

                (TableDefinition table0, TableEditContext ctx0, MutationSemantics sem0) = session.OpenTable("T");
                using (sem0)
                using (TableCursor seedCursor = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, table0, session.Pages, 1, out _)!)
                using (var seedFrame = new EditFrame(ctx0, seedCursor, session.Workspace))
                {
                    Assert.True(seedFrame.AddNew().Succeeded);
                    Assert.True(seedFrame.Assign(table0.FindColumn("ID")!, I4(1)).Succeeded);
                    Assert.True(seedFrame.Assign(table0.FindColumn("Pad")!, Bstr(new string('x', 240), cleanup)).Succeeded);
                    Assert.True(seedFrame.Update().Succeeded);
                }
                session.Close();
                seededBytes = session.Snapshot();
            }

            // Reopen in a clean session (no pending DDL reserved extent) before BeginTrans.
            using var session2 = new MemorySession(seededBytes);
            (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session2.OpenTable("T");
            using (sem)
            {
                ulong committedExtent = Math.Max(session2.Pages, session2.Cache.KnownExtentPages);

                // Begin explicit transaction, open a dynaset on the transaction's dynamic PageSource, and insert
                // enough wide rows inside the uncommitted transaction to allocate a new data page beyond committedExtent!
                session2.Workspace.BeginTrans();
                var txnSource = new PageSource(session2.Cache, session2.Workspace);

                using PopulationCursor dynaset = PopulationCursor.Open(txnSource, D, table, committedExtent, forwardOnly: false, out TraversalFailure? openFail)!;
                Assert.Null(openFail);
                dynaset.MoveLast();
                Assert.Equal(1, dynaset.RecordCount);

                using (TableCursor writerCursor = TableCursor.Open(txnSource, D, table, committedExtent, 1, out _)!)
                using (var editFrame = new EditFrame(ctx, writerCursor, session2.Workspace))
                {
                    for (int id = 2; id <= 25; id++)
                    {
                        Assert.True(editFrame.AddNew().Succeeded);
                        Assert.True(editFrame.Assign(table.FindColumn("ID")!, I4(id)).Succeeded);
                        Assert.True(editFrame.Assign(table.FindColumn("Pad")!, Bstr(new string('y', 240), cleanup)).Succeeded);
                        UpdateOutcome upd = editFrame.Update();
                        Assert.True(upd.Succeeded, upd.Detail ?? upd.Change?.NotWritten);
                    }
                }

                PrivateOverlay? overlay = session2.Workspace.OverlayOf(session2.Cache);
                Assert.NotNull(overlay);
                ulong overlayExtent = PageAllocator.ExtentOf(session2.Cache, committedExtent, overlay);
                Assert.True(overlayExtent > committedExtent, $"Expected overlay extent ({overlayExtent}) > committed extent ({committedExtent})");

                // Requery MUST use PageAllocator.ExtentOf(..., pages.Overlay) and see all 25 rows!
                Assert.True(dynaset.Requery(out TraversalFailure? reqFail, txnSource, committedExtent), reqFail?.Predicate);
                dynaset.MoveLast();
                Assert.Equal(25, dynaset.RecordCount);
                Assert.Equal(25L, dynaset.Read(table.FindColumn("ID")!).Value.Integer);

                session2.Workspace.Rollback();
            }
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
    }

    [Fact]
    public void BUG_CRB_108_TableCursor_SetPercentPosition_returns_OutOfRange_after_deleting_all_rows_and_on_empty_IgnoreNulls_index()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(baseDb);

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long, Required: true), new NewField("K", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)]),
            FixedDateBits, FixedDateBits);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.SyncPages();

        SchemaOutcome ixCreated = session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("T", new NewIndex("IX_K_Ign", ["K"], PrimaryKey: false, IgnoreNull: true), SchemaRoute.Sql),
            FixedDateBits);
        Assert.True(ixCreated.Succeeded, $"{ixCreated.Refused} {ixCreated.Accepted}");
        session.SyncPages();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("T");
        using (sem)
        {
            var source = new PageSource(session.Cache, session.Workspace);

            // Insert 2 rows with K = Null so IX_K_Ign has 0 entries while RecordCount == 2.
            using (TableCursor tc = TableCursor.Open(source, D, table, session.Pages, 1, out _)!)
            using (var frame = new EditFrame(ctx, tc, session.Workspace))
            {
                for (int id = 1; id <= 2; id++)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(table.FindColumn("ID")!, I4(id)).Succeeded);
                    Assert.True(frame.Assign(table.FindColumn("K")!, NullVar()).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
            }
            session.SyncPages();

            // 1. IgnoreNulls index with 0 index entries (RecordCount == 2) -> SetPercentPosition returns OutOfRange, never Storage.
            using (TableCursor ignCursor = TableCursor.Open(source, D, table, session.Pages, 1, out _)!)
            {
                Assert.Equal(IndexRefusal.None, ignCursor.SetIndex("IX_K_Ign"));
                Assert.Equal(CursorFailure.OutOfRange, ignCursor.SetPercentPosition(0f));
                Assert.Equal(CursorFailure.OutOfRange, ignCursor.SetPercentPosition(50f));
                Assert.Equal(CursorFailure.OutOfRange, ignCursor.SetPercentPosition(100f));
            }

            // 2. Delete ALL rows on an indexed TableCursor so PositionTag is Deleted/Bof/Eof (not Empty) and RecordCount == 0.
            using (TableCursor indexed = TableCursor.Open(source, D, table, session.Pages, 1, out _)!)
            using (var frame = new EditFrame(ctx, indexed, session.Workspace))
            {
                Assert.Equal(IndexRefusal.None, indexed.SetIndex("PrimaryKey"));
                Assert.True(frame.Delete().Succeeded);
                indexed.MoveNext();
                Assert.True(frame.Delete().Succeeded);
                Assert.Equal(0L, indexed.RecordCount);
                Assert.NotEqual(PositionTag.Empty, indexed.PositionTag);

                // Every finite percent on a post-delete 0-row indexed cursor MUST return OutOfRange (DAO 3001), never Storage!
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(0f));
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(50f));
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(100f));
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(-10f));
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(150f));

                // Also verify storage-order cursor on the same post-delete 0-row table returns OutOfRange, never Storage!
                Assert.Equal(IndexRefusal.None, indexed.SetIndex(null));
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(50f));
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(0f));
                Assert.Equal(CursorFailure.OutOfRange, indexed.SetPercentPosition(100f));
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. BUG-CRB-108: SameWidthWriter.Compile deferred TryReserveExtent & IgnoreNulls Null -> non-Null counters
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_108_SameWidthWriter_Compile_deferred_TryReserveExtent_excludes_live_index_split_pages_from_ReleasedAtClose()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        var cleanup = new List<OwnedVariant>();
        byte[] seededBytes;
        try
        {
            using var session = new MemorySession(baseDb);
            SchemaOutcome created = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    "T",
                    [new NewField("ID", NewFieldType.Long, Required: true), new NewField("K", NewFieldType.Text, Size: 255), new NewField("Pad", NewFieldType.Text, Size: 255), new NewField("M", NewFieldType.Memo)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)]),
                FixedDateBits, FixedDateBits);
            Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
            session.SyncPages();

            SchemaOutcome ixCreated = session.Writer().CreateIndex(
                session.Workspace,
                new CreateIndexRequest("T", new NewIndex("IX_K", ["K"], PrimaryKey: false), SchemaRoute.Sql),
                FixedDateBits);
            Assert.True(ixCreated.Succeeded, $"{ixCreated.Refused} {ixCreated.Accepted}");
            session.SyncPages();

            (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("T");
            using (sem)
            using (TableCursor tc = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, table, session.Pages, 1, out _)!)
            using (var frame = new EditFrame(ctx, tc, session.Workspace))
            {
                // Row 1 holds a chained Memo (> 4076 bytes UTF-16LE), short key 'a', and 250-char Pad (so clearing Pad
                // while growing K keeps the data row shorter and never overflows the data page!).
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(table.FindColumn("ID")!, I4(1)).Succeeded);
                Assert.True(frame.Assign(table.FindColumn("K")!, Bstr("a", cleanup)).Succeeded);
                Assert.True(frame.Assign(table.FindColumn("Pad")!, Bstr(new string('p', 250), cleanup)).Succeeded);
                Assert.True(frame.Assign(table.FindColumn("M")!, Bstr(new string('m', 3000), cleanup)).Succeeded);
                Assert.True(frame.Update().Succeeded);

                // Pack IX_K's single root leaf until FreeCount < 230 so replacing row 1's key 'a' with a 243-char
                // key forces IX_K to split its root leaf and allocate new index leaf pages.
                PhysicalIndex ixKSeed = table.PhysicalOf(table.FindIndex("IX_K")!)!;
                for (int id = 2; id <= 30; id++)
                {
                    using (PagePin rPin = session.Cache.Pin(ixKSeed.RootPage).Pin!)
                    {
                        IndexPage rIdx = IndexPages.Decode(rPin.Bytes, D, out _)!;
                        if (rIdx.FreeCount < 230)
                        {
                            break;
                        }
                    }
                    string key = $"{(char)('b' + ((id - 2) % 24))}{id:D2}" + new string((char)('a' + (id % 26)), 180);
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(table.FindColumn("ID")!, I4(id)).Succeeded);
                    Assert.True(frame.Assign(table.FindColumn("K")!, Bstr(key, cleanup)).Succeeded);
                    Assert.True(frame.Assign(table.FindColumn("Pad")!, NullVar()).Succeeded);
                    Assert.True(frame.Assign(table.FindColumn("M")!, NullVar()).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
            }
            session.Close();
            seededBytes = session.Snapshot();
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }

        // Reopen in a fresh session (no prior global-map activity, so SQL UPDATE freeing chained Memo triggers TryReserveExtent).
        using var session2 = new MemorySession(seededBytes);
        (TableDefinition t2, _, MutationSemantics sem2) = session2.OpenTable("T");
        using (sem2)
        {
            PhysicalIndex ixKPhys = t2.PhysicalOf(t2.FindIndex("IX_K")!)!;
            using (PagePin rootPin = session2.Cache.Pin(ixKPhys.RootPage).Pin!)
            {
                IndexPage rootIdx = IndexPages.Decode(rootPin.Bytes, D, out _)!;
                Assert.True(rootIdx.IsLeaf, "Expected IX_K to still be a single leaf right before the split test");
            }

            // Locate row 1 and compile a SQL UPDATE (inStatement: true) that BOTH frees the chained Memo (M = Null)
            // AND updates K from 'a' to a 243-char key that forces IX_K to split and allocate new index leaf pages!
            RowId row1;
            using (TableCursor tc2 = TableCursor.Open(new PageSource(session2.Cache, session2.Workspace), D, t2, session2.Pages, 1, out _)!)
            {
                Assert.Equal(IndexRefusal.None, tc2.SetIndex("PrimaryKey"));
                Assert.Equal(IndexRefusal.None, tc2.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1))], out bool found));
                Assert.True(found);
                row1 = tc2.CurrentRow!.Value;
            }

            var writer = new SameWidthWriter(new TableFootprints(session2.Cache, D, t2, session2.Pages));
            string bigKey = "z99" + new string('z', 240);
            NativeValue[] newRowVals = [new NativeValue(NativeKind.Long) { Integer = 1 }, new NativeValue(NativeKind.Text) { Text = bigKey }, NativeValue.Null, NativeValue.Null];
            CompiledChange compiled = writer.Compile(
                sem2,
                row1,
                newRowVals,
                inStatement: true);
            Assert.True(compiled.Change is not null, compiled.NotWritten);
            PhysicalChange phys = compiled.Change!;

            // Index split MUST have allocated at least 2 new pages (the split leaves), and TryReserveExtent ran.
            Assert.True(phys.HasReservedExtent);
            Assert.True(phys.AllocatedGlobalMapPages.Count >= 2, $"Expected index split allocations, got {phys.AllocatedGlobalMapPages.Count}");

            // ZERO live allocated pages may appear in ReleasedAtClose, and ReleasedAtClose must have ZERO duplicates!
            Assert.Equal(phys.ReleasedAtClose.Count, phys.ReleasedAtClose.Distinct().Count());
            foreach (uint allocated in phys.AllocatedGlobalMapPages)
            {
                Assert.DoesNotContain(allocated, phys.ReleasedAtClose);
            }

            // Publish the change + Close commit and verify Inspector reports zero problems (no live index page freed in Page 1!).
            var acceptedRow = new AcceptedRowChange(
                sem2,
                RowChangeKind.Modify,
                row1,
                newRowVals,
                [true, true, true, true],
                null,
                compiled);
            AcceptOutcome accepted = session2.Workspace.Accept(acceptedRow);
            Assert.True(accepted.Accepted, accepted.Detail);
            session2.Close();

            byte[] afterClose = session2.Snapshot();
            Assert.Empty(Inspector.Inspect(afterClose, D).Problems);
        }
    }

    [Fact]
    public void BUG_CRB_108_SameWidthWriter_Compile_IgnoreNulls_Null_to_nonNull_updates_counters_without_decrementing_word0()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(baseDb);

        // Create T(ID LONG PK, K LONG) with empty-built IgnoreNulls index IX_Empty.
        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long, Required: true), new NewField("K", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)]),
            FixedDateBits, FixedDateBits);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.SyncPages();

        SchemaOutcome emptyIx = session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("T", new NewIndex("IX_Empty", ["K"], PrimaryKey: false, IgnoreNull: true), SchemaRoute.Sql),
            FixedDateBits);
        Assert.True(emptyIx.Succeeded, $"{emptyIx.Refused} {emptyIx.Accepted}");
        session.SyncPages();

        // Seed 4 rows: (1, 10), (2, 20), (3, Null), (4, Null).
        (TableDefinition table, TableEditContext ctx, MutationSemantics sem1) = session.OpenTable("T");
        using (sem1)
        using (TableCursor tc = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, table, session.Pages, 1, out _)!)
        using (var frame = new EditFrame(ctx, tc, session.Workspace))
        {
            foreach ((int id, int? k) in new (int, int?)[] { (1, 10), (2, 20), (3, null), (4, null) })
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(table.FindColumn("ID")!, I4(id)).Succeeded);
                Assert.True(frame.Assign(table.FindColumn("K")!, k is int kv ? I4(kv) : NullVar()).Succeeded);
                Assert.True(frame.Update().Succeeded);
            }
        }
        session.SyncPages();

        // Now create a BULK-BUILT IgnoreNulls index IX_Bulk over the populated 4 rows (2 non-Null entries: 10, 20 -> word0=2, word1=2).
        SchemaOutcome bulkCreated = session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("T", new NewIndex("IX_Bulk", ["K"], PrimaryKey: false, IgnoreNull: true), SchemaRoute.Sql),
            FixedDateBits);
        Assert.True(bulkCreated.Succeeded, $"{bulkCreated.Refused} {bulkCreated.Accepted}");
        session.SyncPages();

        (TableDefinition tPop, TableEditContext ctxPop, MutationSemantics semPop) = session.OpenTable("T");
        using (semPop)
        {
            PhysicalIndex emptyBefore = tPop.PhysicalOf(tPop.FindIndex("IX_Empty")!)!;
            PhysicalIndex bulkBefore = tPop.PhysicalOf(tPop.FindIndex("IX_Bulk")!)!;
            Assert.Equal(0u, emptyBefore.EntryCount);
            Assert.Equal(2u, emptyBefore.UniqueEntryCount);
            Assert.Equal(2u, bulkBefore.EntryCount);
            Assert.Equal(2u, bulkBefore.UniqueEntryCount);

            using TableCursor cur = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, tPop, session.Pages, 1, out _)!;
            Assert.Equal(IndexRefusal.None, cur.SetIndex("PrimaryKey"));
            using var edit = new EditFrame(ctxPop, cur, session.Workspace);

            // 1. UPDATE row 3: K = Null -> 30 (brand-new distinct key!).
            //    evidence/r-q79-ready-gate/ignorenulls-update-null-to-nonnull-word1 (ae1379f896.a1):
            //    ACE 16 leaves BOTH word0 (EntryCount) AND word1 (UniqueEntryCount) unchanged on IgnoreNulls
            //    UPDATE Null -> non-Null (IX_Empty stays (0, 2), IX_Bulk stays (2, 2); zero TDEF page edits).
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 3))], out bool f3));
            Assert.True(f3);
            Assert.True(edit.Edit().Succeeded);
            Assert.True(edit.Assign(tPop.FindColumn("K")!, I4(30)).Succeeded);
            UpdateOutcome upd3 = edit.Update();
            Assert.True(upd3.Succeeded, upd3.Detail ?? upd3.Change?.NotWritten);

            TableDefinition afterDistinct = DecodeTableDef(session.Snapshot(), tPop.FirstPage);
            PhysicalIndex emptyAfterDistinct = afterDistinct.PhysicalOf(afterDistinct.FindIndex("IX_Empty")!)!;
            PhysicalIndex bulkAfterDistinct = afterDistinct.PhysicalOf(afterDistinct.FindIndex("IX_Bulk")!)!;
            Assert.Equal(0u, emptyAfterDistinct.EntryCount);
            Assert.Equal(2u, emptyAfterDistinct.UniqueEntryCount);
            Assert.Equal(2u, bulkAfterDistinct.EntryCount);
            Assert.Equal(2u, bulkAfterDistinct.UniqueEntryCount);

            // 2. UPDATE row 4: K = Null -> 10 (already-existing key!).
            //    word0 unchanged (0 / 2), word1 unchanged (2 / 2).
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 4))], out bool f4));
            Assert.True(f4);
            Assert.True(edit.Edit().Succeeded);
            Assert.True(edit.Assign(tPop.FindColumn("K")!, I4(10)).Succeeded);
            UpdateOutcome upd4 = edit.Update();
            Assert.True(upd4.Succeeded, upd4.Detail ?? upd4.Change?.NotWritten);

            TableDefinition afterDup = DecodeTableDef(session.Snapshot(), tPop.FirstPage);
            PhysicalIndex emptyAfterDup = afterDup.PhysicalOf(afterDup.FindIndex("IX_Empty")!)!;
            PhysicalIndex bulkAfterDup = afterDup.PhysicalOf(afterDup.FindIndex("IX_Bulk")!)!;
            Assert.Equal(0u, emptyAfterDup.EntryCount);
            Assert.Equal(2u, emptyAfterDup.UniqueEntryCount);
            Assert.Equal(2u, bulkAfterDup.EntryCount);
            Assert.Equal(2u, bulkAfterDup.UniqueEntryCount);

            // 3. UPDATE row 1: K = 10 -> Null (removes existing entry).
            //    Empty-built stays (0, 2); bulk-built decrements word0 (2 -> 1) and clamps word1 (2 -> 1).
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1))], out bool f1));
            Assert.True(f1);
            Assert.True(edit.Edit().Succeeded);
            Assert.True(edit.Assign(tPop.FindColumn("K")!, NullVar()).Succeeded);
            UpdateOutcome upd1 = edit.Update();
            Assert.True(upd1.Succeeded, upd1.Detail ?? upd1.Change?.NotWritten);

            TableDefinition afterToNull = DecodeTableDef(session.Snapshot(), tPop.FirstPage);
            PhysicalIndex emptyAfterNull = afterToNull.PhysicalOf(afterToNull.FindIndex("IX_Empty")!)!;
            PhysicalIndex bulkAfterNull = afterToNull.PhysicalOf(afterToNull.FindIndex("IX_Bulk")!)!;
            Assert.Equal(0u, emptyAfterNull.EntryCount);
            Assert.Equal(2u, emptyAfterNull.UniqueEntryCount);
            Assert.Equal(1u, bulkAfterNull.EntryCount);
            Assert.Equal(1u, bulkAfterNull.UniqueEntryCount);

            Assert.Empty(Inspector.Inspect(session.Snapshot(), D).Problems);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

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

        public void SyncPages() => Pages = Math.Max(Pages, Cache.KnownExtentPages);

        public byte[] Snapshot() => File.Snapshot();

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public SchemaWriter Writer()
        {
            SyncPages();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            SyncPages();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefinition raw = DecodeTableDef(File.Snapshot(), (uint)entry.Id);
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

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static NativeVariant NullVar() => new() { Vt = (ushort)VarType.Null };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private static TableDefinition DecodeTableDef(byte[] image, uint tdefPage)
    {
        TableDefSegmentView seg = TableDefSegmentView.Open(
            tdefPage,
            p => image.AsMemory((int)(p * D.PageSize), D.PageSize),
            D,
            16,
            out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition? def = TableDefDecoder.Decode(seg!, tdefPage, D, out string? defFail);
        Assert.True(def is not null, defFail);
        return def!;
    }

    private static CatalogEntry ReadCatalogEntry(byte[] image, string name)
    {
        using var mem = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 64);
        CatalogSnapshot? cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out CatalogFailure? fail, readProperties: false);
        Assert.Null(fail);
        Assert.NotNull(cat);
        return cat!.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] AppendLinkedTableRow(byte[] image, int id, string name, string database, string connect, string foreignName)
    {
        byte[] copy = [.. image];
        TableDefinition objDef = DecodeTableDef(copy, 2);
        using var mem = new MemoryDatabaseFile(copy, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 64);
        uint dataPage = UsageMaps.Pages(cache, D, objDef.OwnedMap, mem.PageCount, out _)![0];

        var fields = new EncodedField[objDef.Columns.Count];
        for (int i = 0; i < objDef.Columns.Count; i++)
        {
            ColumnDescriptor col = objDef.Columns[i];
            fields[i] = col.Name switch
            {
                "Id" => EncodedField.OfBytes(EncodeInt32LE(id)),
                "ParentId" => EncodedField.OfBytes(EncodeInt32LE(0x0F000001)),
                "Name" => EncodedField.OfBytes(Encoding.Unicode.GetBytes(name)),
                "Type" => EncodedField.OfBytes([0x06, 0x00]),
                "DateCreate" => EncodedField.OfBytes(new byte[8]),
                "DateUpdate" => EncodedField.OfBytes(new byte[8]),
                "Flags" => EncodedField.OfBytes(EncodeInt32LE(0)),
                "Database" => EncodedField.OfBytes(LongValuePlan.EncodeInline(Encoding.Unicode.GetBytes(database))),
                "Connect" => EncodedField.OfBytes(LongValuePlan.EncodeInline(Encoding.Unicode.GetBytes(connect))),
                "ForeignName" => EncodedField.OfBytes(Encoding.Unicode.GetBytes(foreignName)),
                _ => col.IsMaskBoolean ? EncodedField.OfBoolean(false) : EncodedField.Null,
            };
        }
        Assert.True(RowEncoder.TryEncode(objDef, fields, D, out byte[]? rowBytes, out string? encFail), encFail);
        Span<byte> dp = copy.AsSpan((int)dataPage * D.PageSize, D.PageSize);
        Assert.True(DataPages.TryAppendRow(dp, rowBytes!, D, out byte slot, out string? appFail), appFail);
        var rowId = new RowId(dataPage, slot);

        Assert.True(TableDefUpdater.TryUpdateCounts(copy.AsSpan(2 * D.PageSize, D.PageSize), +1, null, [], [], D, out string? cntFail), cntFail);
        foreach (PhysicalIndex pi in objDef.PhysicalIndexes)
        {
            byte[] keyBuf = new byte[512];
            int keyLen;
            if (pi.Columns.Count == 1 && objDef.Columns.Single(c => c.PhysicalNumber == pi.Columns[0].PhysicalNumber).Name == "Id")
            {
                Assert.True(IndexKeys.TryWriteField(keyBuf, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: id), out keyLen));
            }
            else
            {
                ColumnDescriptor nameCol = objDef.Columns.Single(c => c.Name == "Name");
                FieldKeyCodec nameCodec = IndexKeys.CodecFor(nameCol, out _)!.Value;
                Assert.True(IndexKeys.TryWriteField(keyBuf, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: 0x0F000001), out int w0));
                Assert.True(IndexKeys.TryWriteField(keyBuf.AsSpan(w0), nameCodec, ascending: true, KeyValue.OfText(name.AsMemory()), out int w1));
                keyLen = w0 + w1;
            }
            byte[] entry = new byte[keyLen + 4];
            keyBuf.AsSpan(0, keyLen).CopyTo(entry);
            entry[keyLen] = (byte)(rowId.Page >> 16);
            entry[keyLen + 1] = (byte)(rowId.Page >> 8);
            entry[keyLen + 2] = (byte)rowId.Page;
            entry[keyLen + 3] = rowId.Row;
            Assert.True(IndexEntryInsert.TryApply(copy.AsSpan((int)pi.RootPage * D.PageSize, D.PageSize), entry, D, out string? ixFail), ixFail);
        }
        return copy;
    }

    private static byte[] CreateUserTableAndInsertRow(byte[] image, string tableName)
    {
        using var session = new MemorySession(image);
        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                tableName,
                [new NewField("ID", NewFieldType.Long, Required: true)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PrimaryKey", ["ID"], PrimaryKey: true)]),
            FixedDateBits, FixedDateBits);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.SyncPages();
        (TableDefinition td, TableEditContext ctx, MutationSemantics sem) = session.OpenTable(tableName);
        using (sem)
        using (TableCursor tc = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, td, session.Pages, 1, out _)!)
        using (var frame = new EditFrame(ctx, tc, session.Workspace))
        {
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(td.FindColumn("ID")!, I4(1)).Succeeded);
            Assert.True(frame.Update().Succeeded);
        }
        session.Close();
        return session.Snapshot();
    }

    private static byte[] EncodeInt32LE(int value)
    {
        byte[] buf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        return buf;
    }

    private static void WriteMinimalDataPage(Span<byte> page, uint ownerPage, byte[] payload)
    {
        DataPages.Initialize(page, ownerPage, D);
        Assert.True(DataPages.TryAppendRow(page, payload, D, out _, out string? err), err);
    }

    private static byte WriteChainChunk(byte[] image, uint pageNumber, uint stamp, uint nextPage, byte nextSlot, int payloadLen, byte fill)
    {
        byte[] chunk = new byte[4 + payloadLen];
        if (nextPage != 0)
        {
            new RowLocator(nextPage, nextSlot).Encode(chunk.AsSpan(0, 4));
        }
        chunk.AsSpan(4).Fill(fill);
        Span<byte> page = image.AsSpan((int)pageNumber * D.PageSize, D.PageSize);
        DataPages.InitializeLval(page, stamp, D);
        Assert.True(DataPages.TryAppendRow(page, chunk, D, out byte slot, out string? err, lval: true), err);
        return slot;
    }

    private static NativeSharingProfile QualifiedIsamProfile() => new()
    {
        EngineAndFileContext = new("ACE16", "ACCDB", "PageMode"),
        ActiveOpenMode = NativeOpenMode.SharedReadWrite,
        ProfileGeneration = 1,
        RequestedPublicSetting = "Default",
        EffectiveObservedSetting = "PageMode",
        ResourceRecipes =
        [
            new NativeResourceRecipe
            {
                Role = NativeIntentRole.ReadTopology,
                CanonicalAliasGroup = "read-topology",
                NativeHandleRole = NativeResourceNamespace.LockFile,
                OrderRank = 1,
                OffsetAndLengthRuleDescription = "Per-page 4B read slot",
                OffsetAndLengthRule = t => (0x200000UL + (t.PageNumber * 4UL), 4UL),
                Mode = NativeLockMode.Shared,
                SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
            },
        ],
        ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
        SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
        IdentityRecipe = new("READ-ID", true, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"]),
        EditAndUpdateRecipes = new("READ-ROLE", true, ["r-lock-3-4-txn/read-role-edit-existing-readers"]),
        StructuralAndAllocationRecipes = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
        PublicationAndRollbackRecipes = new("READ-LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
        FailureAndClosePolicy = new("READ-LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
    };
}
