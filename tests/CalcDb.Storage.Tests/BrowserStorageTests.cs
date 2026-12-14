using System.Buffers.Binary;
using System.Text;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Acceptance tests for W-03/browser-storage (II-14 §§4–9, Figures F-160..F-164, T-PLAT-03..14, 18, 19, 22,
/// and R-WASM-1 constructed-model/controlled-backend branches).
/// Explicitly marked ConstructedModel (not observed live browser OPFS/Web Locks/Worker/SAB runtime qualification).
/// </summary>
public sealed class BrowserStorageTests
{
    private sealed class ControlledNamespaceBackend : IBrowserNamespaceBackend
    {
        private readonly Dictionary<string, (InMemoryBrowserBackend Backend, ulong Incarnation, bool Existed)> _entries = new(StringComparer.Ordinal);
        public Func<string, AcquisitionAttempt, Task>? BeforeCompleteAsync { get; set; }

        public BrowserVerificationOrigin VerificationOrigin => BrowserVerificationOrigin.ConstructedModel;

        public void SeedEntry(string canonicalKey, byte[] bytes, ulong incarnation = 1) =>
            _entries[canonicalKey] = (new InMemoryBrowserBackend($"h-{canonicalKey}", bytes), incarnation, true);

        public InMemoryBrowserBackend? GetBackend(string canonicalKey) =>
            _entries.TryGetValue(canonicalKey, out var entry) ? entry.Backend : null;

        public async Task<BrowserNamespaceOpenResult> AcquireEntryAsync(
            string canonicalEntryKey,
            string originalRequestedPath,
            BrowserAccessRights requestedRights,
            bool createIfAbsent,
            bool exclusiveCreate,
            AcquisitionAttempt attempt,
            CancellationToken cancellation)
        {
            if (BeforeCompleteAsync is not null)
            {
                await BeforeCompleteAsync(canonicalEntryKey, attempt);
            }

            bool existed = _entries.TryGetValue(canonicalEntryKey, out var existing);
            if (existed && exclusiveCreate)
            {
                return new BrowserNamespaceOpenResult(false, null, null, ExistedBefore: true, BrowserReceiptTranslator.CausePermissionDenied, "InvalidModificationError", "Entry already exists for exclusive create.");
            }
            if (!existed && !createIfAbsent)
            {
                return new BrowserNamespaceOpenResult(false, null, null, ExistedBefore: false, BrowserReceiptTranslator.CauseNotReadable, "NotFoundError", "Entry does not exist.");
            }

            InMemoryBrowserBackend backend;
            ulong incarnation;
            if (existed)
            {
                backend = existing.Backend;
                incarnation = existing.Incarnation;
            }
            else
            {
                backend = new InMemoryBrowserBackend($"created-{canonicalEntryKey}");
                incarnation = 100;
                _entries[canonicalEntryKey] = (backend, incarnation, false);
            }

            EntryBinding binding = new(
                canonicalEntryKey,
                originalRequestedPath,
                incarnation,
                BrowserRouteKind.BrokerOwnedHandle,
                requestedRights,
                BrowserAdmissionProfile.ExclusiveBroker,
                handleModeRequested: requestedRights == BrowserAccessRights.ReadOnly ? "read-only" : "readwrite",
                handleModeEffective: requestedRights == BrowserAccessRights.ReadOnly ? "read-only" : "readwrite");

            return new BrowserNamespaceOpenResult(true, binding, backend, ExistedBefore: existed);
        }
    }

    private static BrowserMount CreateDefaultMount()
    {
        BrowserMount mount = new(
            mountId: "opfs-main",
            hostAuthority: "https://app.dnacalc.local",
            rootLocator: "/opfs/root",
            mountIncarnation: 1,
            casePolicy: BrowserPathCasePolicy.CaseInsensitiveOrdinal,
            allowsDynamicAcquisition: true,
            allowsCreate: true);
        mount.AdmitEntry("work/sample.accdb", BrowserAccessRights.ReadWrite);
        mount.AdmitEntry("work/readonly.accdb", BrowserAccessRights.ReadOnly);
        mount.AdmitEntry("work/newdb.accdb", BrowserAccessRights.CreateAndReadWrite);
        return mount;
    }

    [Fact]
    public void T_PLAT_03_FaultProfileHonestyBoundary_NoSilentStrengthening_AndMountPathAdmission()
    {
        BrowserFaultProfile conservative = BrowserFaultProfile.ConservativeConstructedModel();
        Assert.Equal(BrowserVerificationOrigin.ConstructedModel, conservative.VerificationOrigin);
        Assert.False(conservative.IsObservedBrowserRuntime);
        Assert.False(conservative.QualifiedExactWritePrefix);
        Assert.False(conservative.SupportsReturnErrorExit);
        Assert.False(conservative.CloseImpliesFlush);
        Assert.False(conservative.IsSameEntryProvesIncarnation);

        // Silent strengthening during recovery is refused by name (II-14 §5).
        BrowserFaultProfile strongerPrefix = conservative with { QualifiedExactWritePrefix = true };
        BrowserProfileStrengthenResult prefixRes = conservative.TryStrengthenDuringRecovery(strongerPrefix);
        Assert.False(prefixRes.IsAllowed);
        Assert.Equal("NotModelled.BrowserFaultProfileSilentStrengthening", prefixRes.RefusalReason);

        BrowserFaultProfile strongerOrigin = conservative with { VerificationOrigin = BrowserVerificationOrigin.ObservedBrowserRuntime };
        BrowserProfileStrengthenResult originRes = conservative.TryStrengthenDuringRecovery(strongerOrigin);
        Assert.False(originRes.IsAllowed);
        Assert.Equal("NotModelled.BrowserFaultProfileSilentStrengthening", originRes.RefusalReason);

        BrowserFaultProfile sameOrWeaker = conservative with { SupportsSharedArrayBuffer = false };
        Assert.True(conservative.TryStrengthenDuringRecovery(sameOrWeaker).IsAllowed);

        // Mount namespace rejects arbitrary Windows paths and parent traversal without storage effects (II-14 §5).
        BrowserMount mount = CreateDefaultMount();
        BrowserPathResolutionResult winPath = mount.ResolvePath(@"C:\Users\alice\finance.accdb");
        Assert.False(winPath.IsAdmitted);
        Assert.Equal("NotModelled.UnadmittedBrowserPath", winPath.RefusalReason);
        Assert.Equal(@"C:\Users\alice\finance.accdb", winPath.OriginalRequestedPath);

        BrowserPathResolutionResult uncPath = mount.ResolvePath(@"\\fileserver\share\db.mdb");
        Assert.False(uncPath.IsAdmitted);
        Assert.Equal("NotModelled.UnadmittedBrowserPath", uncPath.RefusalReason);

        BrowserPathResolutionResult traversal = mount.ResolvePath("work/../secret.accdb");
        Assert.False(traversal.IsAdmitted);
        Assert.Equal("NotModelled.BrowserPathTraversal", traversal.RefusalReason);

        BrowserPathResolutionResult ok = mount.ResolvePath("/opfs/root/WORK/Sample.accdb");
        Assert.True(ok.IsAdmitted);
        Assert.Equal("opfs-main:1/work/sample.accdb", ok.CanonicalEntryKey);
        Assert.Equal("/opfs/root/WORK/Sample.accdb", ok.OriginalRequestedPath);
        Assert.Equal(BrowserAccessRights.ReadWrite, ok.AdmittedRights);
    }

    [Fact]
    public void T_PLAT_04_DirectPreparedHandle_ReadsNativeHeaderAndPage17WithCodec_NoFullFileLoad_NoZeroFill()
    {
        const int pageSize = 4096;
        byte[] image = new byte[18 * pageSize];

        // Page 0 masked header witness (XOR mask over [0x18, 0x20)).
        byte[] mask = [0x86, 0xFB, 0xEC, 0x37, 0x5D, 0x44, 0x9C, 0xFA];
        byte[] decodedHeaderSlice = Encoding.ASCII.GetBytes("ACE-HDR!");
        for (int i = 0; i < mask.Length; i++)
        {
            image[0x18 + i] = (byte)(decodedHeaderSlice[i] ^ mask[i]);
        }

        // Page 17 witness at [0x11000, 0x12000), including marker byte 42 at 0x11FFB (II-14 §7, CRASH-PARTIAL).
        image[0x11000] = 0x01;
        image[0x11001] = 0x01;
        image[0x11FFB] = 42;

        using InMemoryBrowserBackend backend = new("direct-1", image, modeRequested: "readwrite");
        EntryBinding binding = new(
            "opfs-main:1/work/sample.accdb",
            "work/sample.accdb",
            entryIncarnation: 7,
            BrowserRouteKind.DirectPreparedHandle,
            BrowserAccessRights.ReadWrite,
            BrowserAdmissionProfile.ExclusiveDirect,
            handleModeRequested: "readwrite",
            handleModeEffective: "readwrite");
        BrowserFileSession session = new(7, binding, BrowserFaultProfile.ConservativeConstructedModel(), (ulong)image.Length);
        using BrowserPositionedFile file = BrowserPositionedFile.CreateDirect(session, backend);

        Assert.False(file.IsObservedBrowserRuntime);
        Assert.Equal(BrowserVerificationOrigin.ConstructedModel, file.VerificationOrigin);

        FilePageSource source = new(file, pageSize, maximumPageNumber: 1024, maximumFileExtent: 1024UL * pageSize);

        // Read page 0 (stored bytes) then apply MaskedRangeCodec into a separate decoded buffer.
        byte[] storedPage0 = new byte[pageSize];
        PageLoad load0 = source.Load(new ImageId(new PageObject(7, 0, 0), 1), storedPage0, CancellationToken.None);
        Assert.True(load0.Succeeded);
        byte[] decodedPage0 = new byte[pageSize];
        MaskedRangeCodec codec = new(pageNumber: 0, start: 0x18, mask);
        codec.Decode(0, storedPage0, decodedPage0);
        Assert.Equal("ACE-HDR!", Encoding.ASCII.GetString(decodedPage0, 0x18, 8));

        // Read page 17 directly without loading pages 1..16.
        byte[] page17 = new byte[pageSize];
        PageLoad load17 = source.Load(new ImageId(new PageObject(7, 17, 0), 1), page17, CancellationToken.None);
        Assert.True(load17.Succeeded);
        Assert.Equal(42, page17[0xFFB]);
        Assert.Equal(2, backend.ReadCalls); // Only the 2 targeted pages were read (no full-file load).

        // Short read (1,536 bytes then zero progress) never zero-fills missing trailing bytes (Figure F-162).
        byte[] sentinelFrame = new byte[pageSize];
        Array.Fill(sentinelFrame, (byte)0xCD);
        backend.ReadFaultHook = (offset, len) =>
        {
            if (offset == 0x11000)
            {
                return BrowserPrimitiveResult.OkTransfer(1536, (ulong)image.Length);
            }
            return BrowserPrimitiveResult.OkTransfer(0, (ulong)image.Length);
        };

        PageReadResult shortRead = PageReads.ReadFullPage(file, new ByteRange(0x11000, 0x12000), sentinelFrame);
        Assert.Equal(PageReadOutcome.Truncated, shortRead.Outcome);
        Assert.Equal(1536UL, shortRead.BytesReceived);
        // Trailing bytes beyond 1536 retain original sentinel 0xCD (NOT zero-filled!).
        Assert.Equal(0xCD, sentinelFrame[1536]);
        Assert.Equal(0xCD, sentinelFrame[pageSize - 1]);
    }

    [Fact]
    public async Task T_PLAT_05_BrokerAsyncOpen_AndAcquisitionAttempt_CancellationAndCreateUncertainty()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserMount mount = CreateDefaultMount();
        BrowserMailbox mailbox = new(sessionGeneration: 7, sessionNonce: 0xABCD_1234UL);
        BrokerHandleTable table = new(sessionNonce: 0xABCD_1234UL, maxSlots: 8);
        BrowserLifecycleSupervisor supervisor = new("caller-1", "broker-1", mailbox, profile);
        ControlledNamespaceBackend nsBackend = new();
        byte[] seedBytes = new byte[4096];
        seedBytes[0] = 0x5A;
        nsBackend.SeedEntry("opfs-main:1/work/sample.accdb", seedBytes, incarnation: 42);

        BrowserStorageBroker broker = new(mailbox, mount, table, profile, nsBackend, supervisor);
        BrowserMailboxTransferClient client = new(
            mailbox,
            supervisor,
            sendWakeHint: (sessGen, reqGen) => broker.OnBrokerWake(mailbox, sessGen, reqGen));

        // 1. Blocking caller opens previously unprepared admitted file asynchronously on broker (T-PLAT-05).
        byte[] pathUtf8 = Encoding.UTF8.GetBytes("work/sample.accdb");
        BrowserTransferResult openResult = client.ExecuteSingleRequest(
            BrowserMailboxOp.AcquireHandle,
            BrokerHandle.Absent,
            fileIncarnation: 0,
            canonicalEntryKey: "opfs-main:1/work/sample.accdb",
            fileOffset: 0,
            requestedByteCount: 0,
            writeOrPathPayload: pathUtf8,
            readDestination: Span<byte>.Empty);

        Assert.Equal(BrowserTransferOutcomeKind.Completed, openResult.OutcomeKind);
        Assert.NotNull(openResult.Response);
        Assert.Equal(0u, openResult.Response.Value.EchoedHandleSlot);
        Assert.Equal(0u, openResult.Response.Value.EchoedHandleGeneration);
        Assert.NotNull(openResult.AcquiredHandle);
        Assert.False(openResult.AcquiredHandle.Value.IsAbsent);
        Assert.Equal(1u, openResult.AcquiredHandle.Value.Slot);
        Assert.Equal(1u, openResult.AcquiredHandle.Value.Generation);
        Assert.Equal(1, table.ActiveCount);

        // 2. Cancellation racing after create=true retains CreationUnknown, never deletes by name match, and closes late handle (II-14 §5, WASM-OPEN).
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        nsBackend.BeforeCompleteAsync = async (_, attempt) =>
        {
            Assert.Equal(AcquisitionPhase.CreationRequested, attempt.Phase);
            Assert.Equal(CreationKnowledge.CreationUnknown, attempt.CreationKnowledge);
            Assert.False(attempt.CanDeleteByNameMatch);
            // Cancel via atomic mailbox cell while broker awaits create=true.
            mailbox.IncrementCancellationGeneration();
            await gate.Task;
        };

        byte[] newPathUtf8 = Encoding.UTF8.GetBytes("work/newdb.accdb");
        Task<BrowserTransferResult> pendingCreate = Task.Run(() => client.ExecuteSingleRequest(
            BrowserMailboxOp.AcquireHandle,
            BrokerHandle.Absent,
            fileIncarnation: 0,
            canonicalEntryKey: "opfs-main:1/work/newdb.accdb",
            fileOffset: 0,
            requestedByteCount: 0,
            writeOrPathPayload: newPathUtf8,
            readDestination: Span<byte>.Empty,
            flags: BrowserMailboxRequestOptions.CreateIfAbsent | BrowserMailboxRequestOptions.ExclusiveCreate));

        gate.SetResult();
        BrowserTransferResult cancelCreateResult = await pendingCreate;
        Assert.Equal(BrowserTransferOutcomeKind.Completed, cancelCreateResult.OutcomeKind);
        Assert.Equal(BrowserMailboxTerminalStatus.Cancelled, cancelCreateResult.Response!.Value.TerminalStatus);
        Assert.Null(cancelCreateResult.AcquiredHandle);

        AcquisitionAttempt cancelledAttempt = broker.RecordedAcquisitions[^1];
        Assert.True(cancelledAttempt.LateHandleCaptured);
        Assert.True(cancelledAttempt.CleanupCompleted);
        Assert.Equal(AcquisitionPhase.Settled, cancelledAttempt.Phase);
        Assert.False(cancelledAttempt.CanDeleteByNameMatch);
        // Late backend handle was explicitly closed (never leaked!).
        Assert.True(nsBackend.GetBackend("opfs-main:1/work/newdb.accdb")!.IsClosed);
        // Slot reservation was released cleanly (only the first open handle remains active).
        Assert.Equal(1, table.ActiveCount);

        // 3. CreationAttempt (II-14 §5.1, WASM-CREATE) refuses publishing a zero-length placeholder before image writes complete.
        Assert.True(table.TryReserveSlot(999, out BrokerHandleReservation? res, out _));
        AcquisitionAttempt createAcq = new(999, "work/newdb2.accdb", BrowserAccessRights.CreateAndReadWrite, createRequested: true, res!);
        createAcq.BeginLookup();
        createAcq.RecordCreationRequested();
        createAcq.RequestCancel("Cancel during create=true.");
        Assert.Equal(CreationKnowledge.CreationUnknown, createAcq.CreationKnowledge);
        Assert.False(createAcq.CanDeleteByNameMatch);
        Assert.False(createAcq.CanRemoveProvedOwnedEntry);
        table.ReleaseReservation(res!);

        Assert.True(table.TryReserveSlot(1000, out BrokerHandleReservation? res2, out _));
        AcquisitionAttempt createAcq2 = new(1000, "work/newdb3.accdb", BrowserAccessRights.CreateAndReadWrite, createRequested: true, res2!);
        EntryBinding createdBinding = new("opfs-main:1/work/newdb3.accdb", "work/newdb3.accdb", 101, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.CreateAndReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
        createAcq2.RecordEntryObserved(createdBinding, existedBefore: false);
        CreationAttempt creationAttempt = new(createAcq2, pageSize: 4096, preparedPageCount: 16, hasExclusiveNamespaceAdmission: true);
        Assert.False(creationAttempt.TryPublishPublicBinding(out string? placeholderRefusal));
        Assert.Equal("BrowserCreate.ZeroLengthOrIncompletePlaceholderNotPublishable", placeholderRefusal);

        creationAttempt.RecordImageCompleted(flushCompleted: false);
        Assert.True(creationAttempt.TryPublishPublicBinding(out _));
        creationAttempt.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, "Reply lost after complete file accepted.");
        Assert.True(creationAttempt.MustNotReplayOrDeleteAcceptedDatabase);
        table.ReleaseReservation(res2!);
    }

    [Fact]
    public void T_PLAT_06_SpillBackingPool_BoundedPreparedThenBrokerGrowthAndTruthfulRefusal()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserPositionedFile MakeSpillFile(ulong inc, string name)
        {
            InMemoryBrowserBackend b = new(name);
            EntryBinding eb = new($"opfs-spill:1/{name}", name, inc, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
            BrowserFileSession s = new(inc, eb, profile, 0);
            return BrowserPositionedFile.CreateDirect(s, b);
        }

        using BrowserPositionedFile prepared1 = MakeSpillFile(1, "spill-prep-1");
        int brokerGrowthCalls = 0;
        List<BrowserPositionedFile> grownFiles = [];
        try
        {
            BrowserSpillBackingPool pool = new(
                preparedBacking: [prepared1],
                maxTotalBackings: 2,
                brokerGrowthAllocator: idx =>
                {
                    brokerGrowthCalls++;
                    BrowserPositionedFile f = MakeSpillFile((ulong)(10 + idx), $"spill-broker-{idx}");
                    grownFiles.Add(f);
                    return f;
                });

            BrowserSpillBackingResult r1 = pool.AcquireBacking();
            Assert.True(r1.Succeeded);
            Assert.False(r1.GrewDynamicallyViaBroker);
            Assert.Same(prepared1, r1.BackingFile);

            // Verify PositionedSpillStore works directly over BrowserPositionedFile.
            using PositionedSpillStore store = new(r1.BackingFile!, payloadSize: 4096);
            byte[] pageBytes = new byte[4096];
            pageBytes[0] = 0x7E;
            SpillRecordIdentity id = new(Owner: 1, new ImageId(new PageObject(7, 17, 1), 3), SpillRecordIdentity.StoredPage);
            SpillWriteResult sw = store.Write(id, pageBytes);
            Assert.True(sw.Succeeded);
            byte[] readBack = new byte[4096];
            Assert.Equal(SpillReadStatus.Valid, store.Read(sw.Locator!.Value, id, readBack).Status);
            Assert.Equal(0x7E, readBack[0]);

            // Second acquisition grows via broker.
            BrowserSpillBackingResult r2 = pool.AcquireBacking();
            Assert.True(r2.Succeeded);
            Assert.True(r2.GrewDynamicallyViaBroker);
            Assert.Equal(1, brokerGrowthCalls);

            // Third acquisition exceeds bounded pool limit -> truthful refusal, no uncommitted main-file spill.
            BrowserSpillBackingResult r3 = pool.AcquireBacking();
            Assert.False(r3.Succeeded);
            Assert.Equal("BrowserSpill.PoolLimitExhausted", r3.RefusalReason);

            // No-broker pool refuses growth honestly.
            BrowserSpillBackingPool noBrokerPool = new([], maxTotalBackings: 2, brokerGrowthAllocator: null);
            BrowserSpillBackingResult r4 = noBrokerPool.AcquireBacking();
            Assert.False(r4.Succeeded);
            Assert.Equal("NotModelled.BrowserSpillGrowthWithoutBroker", r4.RefusalReason);
        }
        finally
        {
            foreach (BrowserPositionedFile f in grownFiles)
            {
                f.Dispose();
            }
        }
    }

    [Fact]
    public void T_PLAT_07_Mailbox128ByteLayout_Page17Witness_HighWordOffset_AndPreSubmissionRejections()
    {
        // Bootstrap layout validation rejects malformed buffer lengths and protocol versions.
        Assert.False(BrowserMailbox.ValidateBootstrapLayout(128, 1).IsValid);
        Assert.Equal("BrowserMailbox.MalformedLength", BrowserMailbox.ValidateBootstrapLayout(128, 1).RefusalReason);
        Assert.False(BrowserMailbox.ValidateBootstrapLayout(4224, 99).IsValid);
        Assert.Equal("BrowserMailbox.UnsupportedProtocolVersion", BrowserMailbox.ValidateBootstrapLayout(4224, 99).RefusalReason);
        Assert.True(BrowserMailbox.ValidateBootstrapLayout(4224, 1).IsValid);

        // Exact 4,224-byte illustrative 4-KiB mailbox (128 header + 4096 arena; II-14 §6).
        BrowserMailbox mailbox = new(sessionGeneration: 7, sessionNonce: 77, arenaCapacity: 4096);
        Assert.Equal(128, BrowserMailbox.HeaderSize);
        Assert.Equal(4224, mailbox.TotalByteLength);

        // Verify exact Figure F-161 byte offsets for Page 17 witness [0x11000, 0x12000) (II-14 §7).
        BrowserMailboxRequestFields page17Req = new(
            RequestGeneration: 41,
            SessionGeneration: 7,
            HandleSlot: 3,
            HandleGeneration: 9,
            Operation: BrowserMailboxOp.Read,
            Flags: BrowserMailboxRequestOptions.None,
            FileOffset: 0x11000UL,
            RequestedByteCount: 4096,
            PayloadDescriptor: 0,
            ProtocolVersion: 1,
            ReservedContext: 0);
        Assert.True(mailbox.TryPublishRequest(in page17Req, ReadOnlySpan<byte>.Empty));

        byte[] hdr = mailbox.SnapshotHeaderBytes();
        Assert.Equal(128, hdr.Length);
        Assert.Equal((int)BrowserMailboxState.Requested, BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(4, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(8, 4)));
        Assert.Equal((int)BrowserSessionFailureState.Live, BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(12, 4)));
        Assert.Equal(41u, BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(16, 4)));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(20, 4)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(24, 4)));
        Assert.Equal(9u, BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(28, 4)));
        Assert.Equal((uint)BrowserMailboxOp.Read, BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(32, 4)));
        // Exact II-14 §7 page-17 witness bytes: offset-low = 00 10 01 00, offset-high = 00 00 00 00, count = 00 10 00 00.
        Assert.Equal([0x00, 0x10, 0x01, 0x00], hdr[40..44]);
        Assert.Equal([0x00, 0x00, 0x00, 0x00], hdr[44..48]);
        Assert.Equal([0x00, 0x10, 0x00, 0x00], hdr[48..52]);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(56, 4)));

        // High-word 64-bit offset 0x1_0000_0000 reconstructs without signed 32-bit shift (II-14 §10).
        Assert.Equal(0x1_0000_0000UL, BrowserMailbox.CombineUnsignedWords(0x0000_0000u, 0x0000_0001u));
        Assert.Equal(0x8000_0000_8000_0000UL, BrowserMailbox.CombineUnsignedWords(0x8000_0000u, 0x8000_0000u));

        // Pre-submission rejections on broker: overflow, stale handle, read-only write, unsupported op — zero backend I/O.
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserMount mount = CreateDefaultMount();
        BrowserMailbox mb2 = new(sessionGeneration: 7, sessionNonce: 88, arenaCapacity: 4096);
        BrokerHandleTable table = new(sessionNonce: 88, maxSlots: 4);
        BrowserLifecycleSupervisor supervisor = new("caller-7", "broker-7", mb2, profile);
        using InMemoryBrowserBackend roBackend = new("ro-1", new byte[4096], modeRequested: "read-only", modeEffective: "read-only");
        Assert.True(table.TryReserveSlot(1, out BrokerHandleReservation? res, out _));
        EntryBinding roBinding = new("opfs-main:1/work/readonly.accdb", "work/readonly.accdb", 10, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadOnly, BrowserAdmissionProfile.ExclusiveBroker, handleModeRequested: "read-only", handleModeEffective: "read-only");
        BrokerHandle roHandle = table.BindReservedSlot(res!, roBinding, roBackend);

        BrowserStorageBroker broker = new(mb2, mount, table, profile, null, supervisor);
        BrowserMailboxTransferClient client = new(mb2, supervisor, (s, r) => broker.OnBrokerWake(mb2, s, r));

        // 1. Offset overflow rejected before backend Read.
        BrowserTransferResult overflow = client.ExecuteSingleRequest(
            BrowserMailboxOp.Read, roHandle, 10, roBinding.CanonicalEntryKey, ulong.MaxValue - 4, 16, ReadOnlySpan<byte>.Empty, new byte[16]);
        Assert.Equal(BrowserTransferOutcomeKind.PreSubmissionRejected, overflow.OutcomeKind);
        Assert.Equal(BrowserReceiptTranslator.CauseRangeOverflow, overflow.Response!.Value.NativeCauseCode);
        Assert.Equal(roHandle.Slot, overflow.Response.Value.EchoedHandleSlot);
        Assert.Equal(roHandle.Generation, overflow.Response.Value.EchoedHandleGeneration);

        // 2. Write on read-only handle rejected before backend Write.
        BrowserTransferResult roWrite = client.ExecuteSingleRequest(
            BrowserMailboxOp.Write, roHandle, 10, roBinding.CanonicalEntryKey, 0, 4, new byte[4], Span<byte>.Empty);
        Assert.Equal(BrowserTransferOutcomeKind.PreSubmissionRejected, roWrite.OutcomeKind);
        Assert.Equal(BrowserReceiptTranslator.CausePermissionDenied, roWrite.Response!.Value.NativeCauseCode);

        // 3. Stale input handle generation rejected before backend Read.
        BrokerHandle staleHandle = new(88, roHandle.Slot, roHandle.Generation + 1);
        BrowserTransferResult staleRes = client.ExecuteSingleRequest(
            BrowserMailboxOp.Read, staleHandle, 10, roBinding.CanonicalEntryKey, 0, 4, ReadOnlySpan<byte>.Empty, new byte[4]);
        Assert.Equal(BrowserTransferOutcomeKind.PreSubmissionRejected, staleRes.OutcomeKind);
        Assert.Equal(staleHandle.Generation, staleRes.Response!.Value.EchoedHandleGeneration);

        // 4. Unsupported opcode rejected before backend I/O.
        BrowserTransferResult badOp = client.ExecuteSingleRequest(
            (BrowserMailboxOp)999, roHandle, 10, roBinding.CanonicalEntryKey, 0, 0, ReadOnlySpan<byte>.Empty, Span<byte>.Empty);
        Assert.Equal(BrowserTransferOutcomeKind.PreSubmissionRejected, badOp.OutcomeKind);
        Assert.Equal(0, roBackend.ReadCalls);
        Assert.Equal(0, roBackend.WriteCalls);
    }

    [Fact]
    public void T_PLAT_08_DuplicateWake_StaleDoneEchoes_GenerationAndHandleExhaustion_AndOversizedChunking()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserMount mount = CreateDefaultMount();

        // Part A: Duplicate wake never executes twice; oversized request splits before publication without reordering.
        BrowserMailbox mb = new(sessionGeneration: 7, sessionNonce: 99, arenaCapacity: 4096);
        BrokerHandleTable table = new(sessionNonce: 99, maxSlots: 2, maxGeneration: 2);
        BrowserLifecycleSupervisor sup = new("c", "b", mb, profile);
        using InMemoryBrowserBackend backend = new("rw-1", new byte[16384]);
        Assert.True(table.TryReserveSlot(1, out BrokerHandleReservation? res, out _));
        EntryBinding binding = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 11, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
        BrokerHandle handle = table.BindReservedSlot(res!, binding, backend);
        BrowserStorageBroker broker = new(mb, mount, table, profile, null, sup);

        BrowserMailboxTransferClient dupClient = new(mb, sup, (s, r) =>
        {
            // Deliver TWO duplicate wake hints for the exact same (sessionGen, reqGen)!
            bool first = broker.OnBrokerWake(mb, s, r);
            bool second = broker.OnBrokerWake(mb, s, r);
            Assert.True(first);
            Assert.False(second);
            return true;
        });

        byte[] payload = new byte[10000];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        BrowserFileSession session = new(11, binding, profile, 16384);
        using BrowserPositionedFile brokerFile = BrowserPositionedFile.CreateBrokered(session, dupClient, handle, mb.ArenaCapacity);
        TransferReceipt writeReceipt = brokerFile.WriteAt(0, payload);
        Assert.Equal(TransferStatus.Complete, writeReceipt.Status);
        Assert.Equal(10000UL, writeReceipt.ProvenPrefixBytes);
        // 10,000 bytes split across 4096 + 4096 + 1808 = exactly 3 backend writes (duplicate wakes ignored!).
        Assert.Equal(3, backend.WriteCalls);
        Assert.Equal(3, broker.DuplicateWakesIgnored);
        Assert.Equal(payload, backend.SnapshotBytes()[..10000]);

        // Part B: Stale/mismatched Done echoes (F-162 witnesses: req 40 vs 41, sess 6 vs 7, handle gen 8 vs 9).
        static void AssertMismatchedDoneTriggersProtocolFailureAndPublishesNothing(
            uint echoedSess, uint echoedReq, uint echoedSlot, uint echoedHandleGen)
        {
            BrowserFaultProfile fp = BrowserFaultProfile.ConservativeConstructedModel();
            BrowserMailbox m = new(sessionGeneration: 7, sessionNonce: 55, arenaCapacity: 4096);
            BrowserLifecycleSupervisor s = new("c-stale", "b-stale", m, fp);
            HostInvocationRecord inv = s.BeginHostInvocation("ReadPage17");

            // Advance request generation to 41 so live request is exactly 41 (matching F-162 witness!).
            for (int i = 0; i < 40; i++)
            {
                Assert.True(m.TryAllocateNextRequestGeneration(out _));
            }

            BrokerHandle liveHandle = new(55, Slot: 3, Generation: 9);
            byte[] craftedBytes = new byte[4096];
            Array.Fill(craftedBytes, (byte)0xEE);

            BrowserMailboxTransferClient c = new(m, s, (_, _) =>
            {
                BrowserMailboxResponseFields staleDone = new(
                    EchoedRequestGeneration: echoedReq,
                    EchoedSessionGeneration: echoedSess,
                    EchoedHandleSlot: echoedSlot,
                    EchoedHandleGeneration: echoedHandleGen,
                    TerminalStatus: BrowserMailboxTerminalStatus.Complete,
                    NativeCauseCode: 0,
                    RawBackendByteCount: 4096,
                    ProvedPrefixBytes: 4096,
                    ResponseFlags: BrowserMailboxResponseIndicators.HasRawCount | BrowserMailboxResponseIndicators.HasProvedPrefix,
                    PossibleEffect: null,
                    OperationResultOrHandlePacked: 0);
                m.InjectConstructedDoneForTest(in staleDone, craftedBytes);
                return true;
            });

            byte[] callerFrame = new byte[4096];
            Array.Fill(callerFrame, (byte)0xAA);
            BrowserTransferResult result = c.ExecuteSingleRequest(
                BrowserMailboxOp.Read, liveHandle, 11, "opfs-main:1/work/sample.accdb", 0x11000, 4096, ReadOnlySpan<byte>.Empty, callerFrame);

            Assert.Equal(BrowserTransferOutcomeKind.AbandonedSession, result.OutcomeKind);
            // Protocol failure requested in bytes 4–7; Failed stored in bytes 12–15; Done NEVER cleared to Idle!
            Assert.Equal(BrowserFailureRequestReason.Protocol, m.LoadFailureRequest());
            Assert.Equal(BrowserSessionFailureState.Failed, m.LoadSessionFailure());
            Assert.Equal(BrowserMailboxState.Done, m.LoadState());
            // Read payload NEVER published to caller's frame (still 0xAA).
            Assert.All(callerFrame, b => Assert.Equal(0xAA, b));
            Assert.Equal(HostResultGateState.ClosedByFailure, inv.GateState);
            Assert.True(inv.HasUncertainEffects);
            Assert.True(m.IsRetired);
        }

        // Exact Figure F-162 witnesses:
        AssertMismatchedDoneTriggersProtocolFailureAndPublishesNothing(echoedSess: 7, echoedReq: 40, echoedSlot: 3, echoedHandleGen: 9);
        AssertMismatchedDoneTriggersProtocolFailureAndPublishesNothing(echoedSess: 6, echoedReq: 41, echoedSlot: 3, echoedHandleGen: 9);
        AssertMismatchedDoneTriggersProtocolFailureAndPublishesNothing(echoedSess: 7, echoedReq: 41, echoedSlot: 3, echoedHandleGen: 8);

        // Part C: Mailbox request-generation exhaustion retires mailbox without wraparound; fresh session gets fresh mailbox.
        BrowserMailbox limitedMb = new(sessionGeneration: 1, sessionNonce: 101, maxRequestGeneration: 2);
        Assert.True(limitedMb.TryAllocateNextRequestGeneration(out uint g1) && g1 == 1);
        Assert.True(limitedMb.TryAllocateNextRequestGeneration(out uint g2) && g2 == 2);
        Assert.False(limitedMb.TryAllocateNextRequestGeneration(out _));
        Assert.True(limitedMb.IsRetired);

        BrowserMailbox freshMb = new(sessionGeneration: 2, sessionNonce: 102, maxRequestGeneration: 2);
        Assert.NotEqual(limitedMb.MailboxIncarnationId, freshMb.MailboxIncarnationId);
        Assert.True(freshMb.TryAllocateNextRequestGeneration(out uint fg1) && fg1 == 1);

        // Part D: BrokerHandleTable never reuses while referenced, and retires on generation exhaustion without wraparound.
        BrokerHandleTable smallTable = new(sessionNonce: 202, maxSlots: 1, maxGeneration: 2);
        Assert.True(smallTable.TryReserveSlot(1, out BrokerHandleReservation? s1, out _));
        BrokerHandle h1 = smallTable.BindReservedSlot(s1!, binding, backend);
        Assert.True(smallTable.TryAcquireReference(h1, out BrokerHandleEntry? h1Ref));
        Assert.True(smallTable.TryRetireHandle(h1, out _));
        // Still referenced -> cannot reuse slot 1 yet!
        Assert.False(smallTable.TryReserveSlot(2, out _, out _));
        smallTable.ReleaseReference(h1Ref!);
        // Now slot 1 can issue generation 2 (its maxGeneration).
        Assert.True(smallTable.TryReserveSlot(2, out BrokerHandleReservation? s2, out _));
        BrokerHandle h2 = smallTable.BindReservedSlot(s2!, binding, backend);
        Assert.Equal(2u, h2.Generation);
        Assert.True(smallTable.TryRetireHandle(h2, out _));
        // Exhausted -> requires quiescent session replacement, NEVER wraps around to generation 1!
        Assert.False(smallTable.TryReserveSlot(3, out _, out string? exhaustReason));
        Assert.Equal("BrowserHandleTable.GenerationExhaustedRequiresSessionReplacement", exhaustReason);
        Assert.True(smallTable.RequiresQuiescentSessionReplacement);
    }

    [Fact]
    public void T_PLAT_09_CompletionBeforeWait_OmittedNotify_CancellationRace_AndFailurePriorityOverDone()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel() with
        {
            WaitObservationInterval = TimeSpan.FromMilliseconds(2),
        };
        BrowserMount mount = CreateDefaultMount();

        // 1. Completion before wait + omitted Atomics.notify still completes via bounded predicate recheck (no lost wakeup).
        BrowserMailbox mb1 = new(sessionGeneration: 1, sessionNonce: 301) { SuppressNotificationsForTest = true };
        BrokerHandleTable t1 = new(sessionNonce: 301, maxSlots: 2);
        BrowserLifecycleSupervisor sup1 = new("c1", "b1", mb1, profile);
        byte[] data = new byte[4096];
        Array.Fill(data, (byte)0x5C);
        using InMemoryBrowserBackend b1 = new("b1", data);
        Assert.True(t1.TryReserveSlot(1, out BrokerHandleReservation? r1, out _));
        EntryBinding eb1 = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 1, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
        BrokerHandle h1 = t1.BindReservedSlot(r1!, eb1, b1);
        BrowserStorageBroker broker1 = new(mb1, mount, t1, profile, null, sup1);

        // Async completion with suppressed notify: caller enters wait loop and catches Done via bounded observation interval.
        BrowserMailboxTransferClient client1 = new(mb1, sup1, (s, r) =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(5);
                broker1.OnBrokerWake(mb1, s, r);
            });
            return true;
        });

        byte[] readOut = new byte[4096];
        BrowserTransferResult omittedNotifyRes = client1.ExecuteSingleRequest(
            BrowserMailboxOp.Read, h1, 1, eb1.CanonicalEntryKey, 0, 4096, ReadOnlySpan<byte>.Empty, readOut);
        Assert.Equal(BrowserTransferOutcomeKind.Completed, omittedNotifyRes.OutcomeKind);
        Assert.Equal(0x5C, readOut[0]);
        Assert.Equal(0x5C, readOut[4095]);

        // 2. Cancellation before primitive executes returns Cancelled with zero write effect.
        mb1.IncrementCancellationGeneration();
        BrowserTransferResult cancelRes = client1.ExecuteSingleRequest(
            BrowserMailboxOp.Write, h1, 1, eb1.CanonicalEntryKey, 0, 4, new byte[] { 1, 2, 3, 4 }, Span<byte>.Empty);
        Assert.Equal(BrowserTransferOutcomeKind.Completed, cancelRes.OutcomeKind);
        Assert.Equal(TransferStatus.Cancelled, cancelRes.TransferReceipt!.Status);
        Assert.Equal(0, b1.WriteCalls);

        // 3. Matching valid Done racing supervisor Failed: Failed wins BEFORE frame adoption; late receipt serves residual cleanup ONLY!
        BrowserMailbox mb2 = new(sessionGeneration: 2, sessionNonce: 302);
        BrokerHandleTable t2 = new(sessionNonce: 302, maxSlots: 2);
        BrowserLifecycleSupervisor sup2 = new("c2", "b2", mb2, profile);
        HostInvocationRecord inv2 = sup2.BeginHostInvocation("ReadRacingFailure");
        using InMemoryBrowserBackend b2 = new("b2", data);
        Assert.True(t2.TryReserveSlot(1, out BrokerHandleReservation? r2, out _));
        EntryBinding eb2 = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 2, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
        BrokerHandle h2 = t2.BindReservedSlot(r2!, eb2, b2);
        BrowserStorageBroker broker2 = new(mb2, mount, t2, profile, null, sup2);
        BrowserMailboxTransferClient client2 = new(mb2, sup2, (s, r) => broker2.OnBrokerWake(mb2, s, r));

        // Supervisor declares failure right after caller copies into unpublished frame, BEFORE frame adoption!
        client2.OnBeforeFinalAdoptCheckForTest = () =>
            sup2.DeclareFailure(FailureObservationKind.TerminateDecision, "Host revoked cohort racing matching Done.");

        byte[] raceDest = new byte[4096];
        Array.Fill(raceDest, (byte)0xBB);
        BrowserTransferResult raceRes = client2.ExecuteSingleRequest(
            BrowserMailboxOp.Read, h2, 2, eb2.CanonicalEntryKey, 0, 4096, ReadOnlySpan<byte>.Empty, raceDest);

        Assert.Equal(BrowserTransferOutcomeKind.AbandonedSession, raceRes.OutcomeKind);
        Assert.Equal(HostResultGateState.ClosedByFailure, inv2.GateState);
        // Unpublished read bytes were NEVER copied to caller's output frame!
        Assert.All(raceDest, b => Assert.Equal(0xBB, b));
        // Mailbox Done state & echoes were NOT overwritten by supervisor Failed store.
        Assert.Equal(BrowserMailboxState.Done, mb2.LoadState());
        Assert.Equal(BrowserSessionFailureState.Failed, mb2.LoadSessionFailure());

        // Late valid receipt can settle residual bookkeeping ONLY — host result gate stays ClosedByFailure!
        TransferReceipt lateValid = new()
        {
            FileIncarnation = 2,
            RequestId = 99,
            RequestGeneration = 1,
            Attempted = new ByteRange(0, 4096),
            Status = TransferStatus.Complete,
            BackendReportedCount = 4096,
            ProvenPrefixBytes = 4096,
        };
        Assert.True(sup2.TryRecordLateReceiptForResidualCleanup(mb2.MailboxIncarnationId, 2, 1, h2, lateValid));
        Assert.True(raceRes.Attempt!.LateReceiptAppliedForCleanupOnly);
        Assert.Equal(HostResultGateState.ClosedByFailure, inv2.GateState);
        Assert.False(inv2.TryDeliverSuccess("late-success-must-fail"));
        Assert.Equal(1, inv2.RejectedLateSuccessCount);
    }

    [Fact]
    public void T_PLAT_10_ConservativeShortWrite_Vs_QualifiedExactPrefixSuffixContinuation_DirectAndBrokered()
    {
        const int pageSize = 4096;
        byte[] targetPage17 = new byte[pageSize];
        for (int i = 0; i < pageSize; i++)
        {
            targetPage17[i] = (byte)((i * 7 + 13) & 0xFF);
        }
        targetPage17[0xFFB] = 43; // Page-17 42->43 witness (II-14 §7, CRASH-PARTIAL).

        void RunCase(bool qualifiedExactPrefix, bool viaBroker)
        {
            BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel() with
            {
                QualifiedExactWritePrefix = qualifiedExactPrefix,
            };
            byte[] initial = new byte[18 * pageSize];
            initial[0x11FFB] = 42;

            using InMemoryBrowserBackend backend = new($"short-{qualifiedExactPrefix}-{viaBroker}", initial);
            bool injectedOnce = false;
            backend.WriteFaultHook = (offset, source) =>
            {
                if (!injectedOnce && offset == 0x11000 && source.Length == pageSize)
                {
                    injectedOnce = true;
                    // Short write reporting raw native count 1,536 (exact Figure F-162 witness!).
                    return BrowserPrimitiveResult.OkTransfer(1536, (ulong)initial.Length);
                }
                return null;
            };

            BrowserPositionedFile file;
            if (!viaBroker)
            {
                EntryBinding eb = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 17, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
                BrowserFileSession session = new(17, eb, profile, (ulong)initial.Length);
                file = BrowserPositionedFile.CreateDirect(session, backend);
            }
            else
            {
                BrowserMount mount = CreateDefaultMount();
                BrowserMailbox mb = new(sessionGeneration: 1, sessionNonce: 404, arenaCapacity: 4096);
                BrokerHandleTable table = new(sessionNonce: 404, maxSlots: 2);
                BrowserLifecycleSupervisor sup = new("c", "b", mb, profile);
                Assert.True(table.TryReserveSlot(1, out BrokerHandleReservation? res, out _));
                EntryBinding eb = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 17, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
                BrokerHandle handle = table.BindReservedSlot(res!, eb, backend);
                BrowserStorageBroker broker = new(mb, mount, table, profile, null, sup);
                BrowserMailboxTransferClient client = new(mb, sup, (s, r) => broker.OnBrokerWake(mb, s, r));
                BrowserFileSession session = new(17, eb, profile, (ulong)initial.Length);
                file = BrowserPositionedFile.CreateBrokered(session, client, handle, mb.ArenaCapacity);
            }

            using (file)
            {
                PreparedUnit unit = new(pageSize, [new PreparedRevision(1, PageNumber: 17, targetPage17) { Role = PageRole.Data }]);
                ProgramCompilation compiled = NativeProgram.Compile(unit, ProgramPolicy.CrashOrderData, fileIncarnation: 17, extent: (ulong)initial.Length);
                Assert.True(compiled.Succeeded);

                NativeOutcome outcome = NativeProgramExecutor.Run(compiled.Program!, file);
                EffectReceipt stepReceipt = compiled.Program!.Progress[0];

                if (!qualifiedExactPrefix)
                {
                    // Conservative profile: raw count 1536 kept distinct from proved prefix 0; stops with NO suffix loop!
                    Assert.Equal(NativeOutcomeKind.Uncertain, outcome.Kind);
                    Assert.Equal(1, backend.WriteCalls);
                    Assert.Equal(0UL, stepReceipt.ProvenBytes);
                    Assert.Equal(new ByteRange(0x11000, 0x12000), stepReceipt.PossibleEffect);
                    TransferReceipt captured = compiled.Program.Progress.Capture[0];
                    Assert.Equal(1536UL, captured.BackendReportedCount);
                    Assert.Equal(0UL, captured.ProvenPrefixBytes);
                    Assert.Equal(new ByteRange(0x11000, 0x12000), captured.PossibleEffect);
                }
                else
                {
                    // Qualified exact-prefix profile: proves 1536 and continues ONLY the authorized remaining 2,560 bytes at 0x11600!
                    Assert.Equal(NativeOutcomeKind.Completed, outcome.Kind);
                    Assert.Equal(2, backend.WriteCalls);
                    Assert.Equal(4096UL, stepReceipt.ProvenBytes);
                    Assert.Null(stepReceipt.PossibleEffect);
                    Assert.Equal(2, compiled.Program.Progress.Capture.Count);
                    Assert.Equal(new ByteRange(0x11000, 0x12000), compiled.Program.Progress.Capture[0].Attempted);
                    Assert.Equal(1536UL, compiled.Program.Progress.Capture[0].ProvenPrefixBytes);
                    Assert.Equal(new ByteRange(0x11600, 0x12000), compiled.Program.Progress.Capture[1].Attempted);
                    Assert.Equal(2560UL, compiled.Program.Progress.Capture[1].ProvenPrefixBytes);
                    Assert.Equal(targetPage17, backend.SnapshotBytes()[0x11000..0x12000]);
                }
            }
        }

        RunCase(qualifiedExactPrefix: false, viaBroker: false);
        RunCase(qualifiedExactPrefix: true, viaBroker: false);
        RunCase(qualifiedExactPrefix: false, viaBroker: true);
        RunCase(qualifiedExactPrefix: true, viaBroker: true);
    }

    [Fact]
    public void T_PLAT_11_WriteTruncateFlushExceptions_IncludingQuotaExhaustion_RetainPossibleEffectAndExtent()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        using InMemoryBrowserBackend backend = new("quota-1", new byte[8192]);
        EntryBinding binding = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 21, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
        BrowserFileSession session = new(21, binding, profile, 8192);
        using BrowserPositionedFile file = BrowserPositionedFile.CreateDirect(session, backend);

        // 1. QuotaExceededError during write retains attempted PossibleEffect and native cause.
        backend.WriteFaultHook = (_, _) => BrowserPrimitiveResult.Failure(
            BrowserReceiptTranslator.CauseQuotaExceeded, "QuotaExceededError", "Origin quota exhausted during write.", threwException: true, observedExtent: 8192);
        TransferReceipt writeFail = file.WriteAt(4096, new byte[4096]);
        Assert.Equal(TransferStatus.Failed, writeFail.Status);
        Assert.Equal(0UL, writeFail.ProvenPrefixBytes);
        Assert.Equal(new ByteRange(4096, 8192), writeFail.PossibleEffect);
        Assert.Equal(BrowserReceiptTranslator.CauseQuotaExceeded, writeFail.NativeError);

        // 2. QuotaExceededError during truncate/extend retains extent before, requested extent, observed extent, and PossibleEffect.
        backend.TruncateFaultHook = _ => BrowserPrimitiveResult.Failure(
            BrowserReceiptTranslator.CauseQuotaExceeded, "QuotaExceededError", "Quota exhausted during truncate.", threwException: true, observedExtent: 8192);
        BrowserOperationReceipt truncFail = file.SetExtentDetailed(16384);
        Assert.False(truncFail.Succeeded);
        Assert.Equal(8192UL, truncFail.ExtentBefore);
        Assert.Equal(16384UL, truncFail.RequestedExtent);
        Assert.Equal(8192UL, truncFail.ObservedExtentAfter);
        Assert.Equal(new ByteRange(8192, 16384), truncFail.PossibleEffect);
        Assert.Equal("QuotaExceededError", truncFail.ExceptionName);
        Assert.Equal(BrowserReceiptTranslator.CauseQuotaExceeded, truncFail.NativeError);

        // 3. Flush exception retains failure cause without inventing durability or erasing prior writes.
        backend.FlushFaultHook = () => BrowserPrimitiveResult.Failure(
            BrowserReceiptTranslator.CauseBackendException, "UnknownError", "Flush device transfer failed.", threwException: true);
        BrowserOperationReceipt flushFail = file.FlushDetailed();
        Assert.False(flushFail.Succeeded);
        Assert.Null(flushFail.PossibleEffect);
        Assert.Equal("UnknownError", flushFail.ExceptionName);
        Assert.Same(flushFail, file.LastOperationReceipt);
    }

    [Fact]
    public void T_PLAT_12_CallerLossWhileBrokerActive_RetainsAttemptEffectsAndQuarantinesArena()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserMount mount = CreateDefaultMount();
        BrowserMailbox mailbox = new(sessionGeneration: 5, sessionNonce: 505);
        BrokerHandleTable table = new(sessionNonce: 505, maxSlots: 2);
        BrowserLifecycleSupervisor supervisor = new("caller-5", "broker-5", mailbox, profile);
        HostInvocationRecord invocation = supervisor.BeginHostInvocation("ActionWrite");
        using InMemoryBrowserBackend backend = new("b-caller-loss", new byte[8192]);
        Assert.True(table.TryReserveSlot(1, out BrokerHandleReservation? res, out _));
        EntryBinding binding = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 50, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
        BrokerHandle handle = table.BindReservedSlot(res!, binding, backend);
        BrowserFileSession session = new(50, binding, profile, 8192);
        supervisor.RegisterSession(session);
        BrowserStorageBroker broker = new(mailbox, mount, table, profile, null, supervisor);

        // Caller pre-registers attempt before publishing, then dies mid-broker execution (after claim, before Done).
        broker.OnBeforePublishDoneForTest = _ =>
        {
            supervisor.DeclareFailure(FailureObservationKind.WorkerError, "Caller worker crashed while broker executed write.");
        };

        BrowserMailboxTransferClient client = new(mailbox, supervisor, (s, r) => broker.OnBrokerWake(mailbox, s, r));
        BrowserTransferResult result = client.ExecuteSingleRequest(
            BrowserMailboxOp.Write, handle, 50, binding.CanonicalEntryKey, 4096, 4096, new byte[4096], Span<byte>.Empty);

        Assert.Equal(BrowserTransferOutcomeKind.AbandonedSession, result.OutcomeKind);
        Assert.True(result.Attempt!.ArenaQuarantined);
        Assert.Equal(RequestOwnershipState.AbandonedSession, result.Attempt.OwnershipState);
        // Broker retained exact late write receipt for residual cleanup even though caller died!
        Assert.True(result.Attempt.LateReceiptAppliedForCleanupOnly);
        Assert.NotNull(result.Attempt.SettledReceipt);
        Assert.Equal(4096UL, result.Attempt.SettledReceipt!.ProvenPrefixBytes);
        Assert.Equal(HostResultGateState.ClosedByFailure, invocation.GateState);
        Assert.False(invocation.AutomaticReplayPermitted);
        Assert.True(session.IsRevoked);
        Assert.True(mailbox.IsRetired);
    }

    [Fact]
    public void T_PLAT_13_BrokerLossCuts_NoProgressWatchdog_AndEndSessionVsGatedReturnError()
    {
        // Part A: Every broker kill cut + NoProgressExpiry + supervisor suspension control.
        foreach (BrokerKillCut cut in new[] { BrokerKillCut.BeforeClaim, BrokerKillCut.AfterClaimBeforePrimitive, BrokerKillCut.AfterPrimitiveBeforePublishDone, BrokerKillCut.NoErrorEventKill })
        {
            BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel() with
            {
                NoProgressAllowance = TimeSpan.FromMilliseconds(50),
                WaitObservationInterval = TimeSpan.FromMilliseconds(1),
            };
            BrowserMount mount = CreateDefaultMount();
            BrowserMailbox mb = new(sessionGeneration: 1, sessionNonce: 600);
            BrokerHandleTable table = new(sessionNonce: 600, maxSlots: 2);
            BrowserLifecycleSupervisor sup = new("c", "b", mb, profile);
            HostInvocationRecord inv = sup.BeginHostInvocation($"Write-{cut}");
            bool callerTermRequested = false;
            bool brokerTermRequested = false;
            sup.OnRequestCallerTermination = () => callerTermRequested = true;
            sup.OnRequestBrokerTermination = () => brokerTermRequested = true;

            using InMemoryBrowserBackend backend = new($"kill-{cut}", new byte[8192]);
            Assert.True(table.TryReserveSlot(1, out BrokerHandleReservation? res, out _));
            EntryBinding eb = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 60, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
            BrokerHandle handle = table.BindReservedSlot(res!, eb, backend);
            BrowserFileSession session = new(60, eb, profile, 8192);
            sup.RegisterSession(session);

            BrowserStorageBroker broker = new(mb, mount, table, profile, null, sup) { KillCut = cut };
            int ticks = 0;
            BrowserMailboxTransferClient client = new(
                mb,
                sup,
                sendWakeHint: (s, r) =>
                {
                    broker.OnBrokerWake(mb, s, r);
                    return true; // postMessage can succeed even when broker is dead (II-14 §8)!
                },
                onWaitLoopTick: () =>
                {
                    ticks++;
                    if (ticks == 1)
                    {
                        // While supervisor is suspended, no wall-clock detection bound is promised (II-14 §8).
                        sup.IsSupervisorSuspended = true;
                        Assert.Equal(NoProgressEvaluationOutcome.SuspendedNoBound, sup.EvaluateNoProgress(TimeSpan.FromSeconds(30)));
                        sup.IsSupervisorSuspended = false;
                    }
                    else if (ticks == 2)
                    {
                        Assert.Equal(NoProgressEvaluationOutcome.FailureDeclared, sup.EvaluateNoProgress(TimeSpan.FromMilliseconds(60)));
                    }
                });

            using BrowserPositionedFile posFile = BrowserPositionedFile.CreateBrokered(session, client, handle, mb.ArenaCapacity);
            // Initial EndSession profile: caller has no inner DAO/ADO return (throws BrowserCohortAbandonedException).
            BrowserCohortAbandonedException abandoned = Assert.Throws<BrowserCohortAbandonedException>(() => posFile.WriteAt(0, new byte[4096]));
            Assert.NotNull(abandoned.FailureRecord);
            Assert.Equal(FailureObservationKind.NoProgressExpiry, abandoned.FailureRecord!.ObservationKind);
            Assert.Equal(BrowserFailureExitKind.EndSession, abandoned.FailureRecord.SelectedExit);
            Assert.False(abandoned.FailureRecord.ProvesWorkerDeath);
            Assert.False(abandoned.FailureRecord.ProvesIoSettled);
            Assert.False(abandoned.FailureRecord.ProvesRollback);
            Assert.True(callerTermRequested);
            Assert.True(brokerTermRequested);
            Assert.True(abandoned.Attempt!.CallerParkedForTermination);
            Assert.Equal(HostResultGateState.ClosedByFailure, inv.GateState);
            Assert.True(inv.HasUncertainEffects);
            Assert.True(session.IsRevoked);
        }

        // Part B: Failed wake send records Transport failure in bytes 4–7 and transitions via EndSession.
        {
            BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
            BrowserMailbox mb = new(sessionGeneration: 2, sessionNonce: 601);
            BrowserLifecycleSupervisor sup = new("c-tr", "b-tr", mb, profile);
            BrowserMailboxTransferClient client = new(mb, sup, (_, _) => false);
            BrowserTransferResult tr = client.ExecuteSingleRequest(
                BrowserMailboxOp.GetExtent, new BrokerHandle(601, 1, 1), 61, "opfs-main:1/work/sample.accdb", 0, 0, ReadOnlySpan<byte>.Empty, Span<byte>.Empty);
            Assert.Equal(BrowserTransferOutcomeKind.AbandonedSession, tr.OutcomeKind);
            Assert.Equal(BrowserFailureRequestReason.Transport, mb.LoadFailureRequest());
            Assert.Equal(FailureObservationKind.FailureRequest, tr.FailureRecord!.ObservationKind);
        }

        // Part C: ReturnError alternative gated on demonstrated residual owner transfer; unmet preconditions downgrade to EndSession!
        {
            BrowserFaultProfile profileWithReturnError = BrowserFaultProfile.ConservativeConstructedModel() with
            {
                SupportsReturnErrorExit = true,
            };

            // Incomplete transfer proof -> downgrades to EndSession!
            BrowserMailbox mbDown = new(sessionGeneration: 3, sessionNonce: 602);
            BrowserLifecycleSupervisor supDown = new("c", "b", mbDown, profileWithReturnError);
            ResidualAttemptRecord attDown = supDown.RegisterAttemptBeforePublication(1, new BrokerHandle(602, 1, 1), 62, "k", BrowserMailboxOp.Write, new ByteRange(0, 4096));
            attDown.TransitionTo(RequestOwnershipState.Requested);
            ResidualOwnerTransferProof incomplete = new(true, true, AffectedBindingsRevoked: false, true, true);
            SupervisorFailureRecord recDown = supDown.DeclareFailure(FailureObservationKind.WorkerError, "Broker error", BrowserFailureExitKind.ReturnError, incomplete);
            Assert.Equal(BrowserFailureExitKind.EndSession, recDown.SelectedExit);
            Assert.True(recDown.RequestedReturnErrorDowngradedToEndSession);
            Assert.Equal(RequestOwnershipState.AbandonedSession, attDown.OwnershipState);

            // Complete transfer proof + qualified profile -> selects ReturnError and transitions Residual -> FailedCall!
            BrowserMailbox mbOk = new(sessionGeneration: 4, sessionNonce: 603);
            BrowserLifecycleSupervisor supOk = new("c", "b", mbOk, profileWithReturnError);
            ResidualAttemptRecord attOk = supOk.RegisterAttemptBeforePublication(1, new BrokerHandle(603, 1, 1), 63, "k", BrowserMailboxOp.Write, new ByteRange(0, 4096));
            attOk.TransitionTo(RequestOwnershipState.Requested);
            attOk.TransitionTo(RequestOwnershipState.Accepted);
            ResidualOwnerTransferProof complete = new(true, true, true, true, true);
            SupervisorFailureRecord recOk = supOk.DeclareFailure(FailureObservationKind.WorkerError, "Broker error", BrowserFailureExitKind.ReturnError, complete);
            Assert.Equal(BrowserFailureExitKind.ReturnError, recOk.SelectedExit);
            Assert.False(recOk.RequestedReturnErrorDowngradedToEndSession);
            Assert.False(recOk.CallerTerminationRequested);
            Assert.Equal(RequestOwnershipState.FailedCall, attOk.OwnershipState);
            Assert.Equal([RequestOwnershipState.Idle, RequestOwnershipState.Requested, RequestOwnershipState.Accepted, RequestOwnershipState.Residual, RequestOwnershipState.FailedCall], attOk.StateHistory);
        }
    }

    [Fact]
    public void T_PLAT_14_HostResultGate_DeliveryBeforeRevocation_RejectsLateSuccess_AndMismatchedLateReceipts()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserMailbox mb = new(sessionGeneration: 1, sessionNonce: 707);
        BrowserLifecycleSupervisor sup = new("c", "b", mb, profile);

        // Invocation 1 delivers BEFORE revocation: later failure does NOT retroactively erase it (II-14 §6).
        HostInvocationRecord invDelivered = sup.BeginHostInvocation("CompletedQuery");
        Assert.True(invDelivered.TryDeliverSuccess("OK-42"));
        Assert.Equal(HostResultGateState.DeliveredBeforeRevocation, invDelivered.GateState);

        // Invocation 2 is still open when failure is declared.
        HostInvocationRecord invPending = sup.BeginHostInvocation("ActionUpdate");
        ResidualAttemptRecord attempt = sup.RegisterAttemptBeforePublication(1, new BrokerHandle(707, 1, 1), 70, "k", BrowserMailboxOp.Write, new ByteRange(0, 4096));
        attempt.TransitionTo(RequestOwnershipState.Requested);
        attempt.TransitionTo(RequestOwnershipState.Accepted);

        sup.DeclareFailure(FailureObservationKind.TerminateDecision, "UI timeout revoked session.");
        Assert.Equal(HostResultGateState.DeliveredBeforeRevocation, invDelivered.GateState);
        Assert.Equal("OK-42", invDelivered.DeliveredResult);
        Assert.Equal(HostResultGateState.ClosedByFailure, invPending.GateState);
        Assert.False(invPending.TryDeliverSuccess("delayed-old-result"));
        Assert.Equal(1, invPending.RejectedLateSuccessCount);
        Assert.False(invPending.AutomaticReplayPermitted);

        // Mismatched late receipt cannot settle this attempt's residual owners (II-14 §8).
        TransferReceipt wrongReqReceipt = new()
        {
            FileIncarnation = 70,
            RequestId = 1,
            RequestGeneration = 99,
            Attempted = new ByteRange(0, 4096),
            Status = TransferStatus.Complete,
            ProvenPrefixBytes = 4096,
        };
        Assert.False(sup.TryRecordLateReceiptForResidualCleanup(mb.MailboxIncarnationId, 1, requestGeneration: 99, new BrokerHandle(707, 1, 1), wrongReqReceipt));
        Assert.Single(attempt.RejectedReceipts);
        Assert.False(attempt.LateReceiptAppliedForCleanupOnly);
    }

    [Fact]
    public void T_PLAT_18_ReaderProfiles_ReadWriteUnsafeBanned_CooperatingWebLocks_AndQuiescentRouteMigration()
    {
        // 1. readwrite-unsafe is unconditionally prohibited (II-14 §9).
        BrowserAdmissionDecision unsafeCheck = BrowserAdmissionPolicy.ValidateRequestedHandleMode("readwrite-unsafe", "readwrite-unsafe");
        Assert.False(unsafeCheck.IsAdmitted);
        Assert.Equal("NotModelled.ReadWriteUnsafeSelection", unsafeCheck.RefusalReason);
        Assert.False(unsafeCheck.ClaimsNativeAceLockInterop);
        Assert.Throws<InvalidOperationException>(() => new EntryBinding(
            "opfs-main:1/work/sample.accdb", "work/sample.accdb", 1, BrowserRouteKind.DirectPreparedHandle,
            BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect, handleModeRequested: "readwrite-unsafe"));

        // 2. Ignored native read-only option does NOT qualify QualifiedNativeReaders; falls back to CooperatingReaderFallback.
        BrowserFaultProfile profileWithNativeFlag = BrowserFaultProfile.ConservativeConstructedModel() with
        {
            SupportsNativeReadOnlyAccessHandle = true,
            SupportsCooperatingWebLocks = true,
        };
        BrowserAdmissionDecision ignoredOpt = BrowserAdmissionPolicy.SelectReaderProfile(
            profileWithNativeFlag, nativeReadOnlyRequested: true, nativeReadOnlyEffectiveVerified: false, writerDenialVerified: false);
        Assert.True(ignoredOpt.IsAdmitted);
        Assert.Equal(BrowserAdmissionProfile.CooperatingReaderFallback, ignoredOpt.SelectedProfile);

        BrowserAdmissionDecision verifiedNative = BrowserAdmissionPolicy.SelectReaderProfile(
            profileWithNativeFlag, nativeReadOnlyRequested: true, nativeReadOnlyEffectiveVerified: true, writerDenialVerified: true);
        Assert.True(verifiedNative.IsAdmitted);
        Assert.Equal(BrowserAdmissionProfile.QualifiedNativeReaders, verifiedNative.SelectedProfile);

        // 3. Cooperating Web Lock coordinator: overlapping shared readers + continuous writer exclusion + no steal + reentry check.
        CooperatingWebLockCoordinator locks = new("partition:origin-1");
        Assert.False(locks.ExcludesNonParticipatingCode);
        Assert.False(locks.ParticipatesInNativeAceLockProtocol);

        using InMemoryBrowserBackend backing = new("shared-db", new byte[4096]);
        RetainedReaderSource reader1Source = new("opfs-main:1/work/sample.accdb", backing.CurrentIncarnation, () => backing.CurrentIncarnation, (off, dst) => backing.Read(off, dst));
        RetainedReaderSource reader2Source = new("opfs-main:1/work/sample.accdb", backing.CurrentIncarnation, () => backing.CurrentIncarnation, (off, dst) => backing.Read(off, dst));

        CooperatingLockGrantResult r1 = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "reader-1", CooperatingLockMode.Shared, CooperatingHostOperation.ReaderSession, readerSource: reader1Source);
        CooperatingLockGrantResult r2 = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "reader-2", CooperatingLockMode.Shared, CooperatingHostOperation.ReaderSession, readerSource: reader2Source);
        Assert.True(r1.Granted);
        Assert.True(r2.Granted);
        Assert.Equal(2, locks.ActiveSharedCount("opfs-main:1/work/sample.accdb"));

        // Writer / Replacement / Removal / ImportPublication / RebuildPublication all continuously denied while readers live!
        foreach (CooperatingHostOperation mutOp in new[]
        {
            CooperatingHostOperation.WriterSession,
            CooperatingHostOperation.Replacement,
            CooperatingHostOperation.ImportPublication,
            CooperatingHostOperation.Removal,
            CooperatingHostOperation.RebuildPublication,
        })
        {
            CooperatingLockGrantResult denied = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "writer-1", CooperatingLockMode.Exclusive, mutOp);
            Assert.False(denied.Granted);
            Assert.Equal(BrowserLockRefusal.IncompatibleLockHeldByAnotherOwner, denied.Refusal);

            // Mutator requesting Shared is refused too!
            CooperatingLockGrantResult badMode = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "writer-1", CooperatingLockMode.Shared, mutOp);
            Assert.False(badMode.Granted);
            Assert.Equal(BrowserLockRefusal.MutatorRequiresExclusiveLock, badMode.Refusal);
        }

        // steal=true is strictly prohibited!
        CooperatingLockGrantResult stealDenied = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "writer-1", CooperatingLockMode.Exclusive, CooperatingHostOperation.WriterSession, steal: true);
        Assert.False(stealDenied.Granted);
        Assert.Equal(BrowserLockRefusal.StealProhibited, stealDenied.Refusal);
        Assert.Equal("NotModelled.WebLockStealProhibited", stealDenied.RefusalReason);

        // Incompatible ancestor reentry refused before deadlock!
        CooperatingLockGrantResult reentry = locks.TryAcquire(
            "partition:origin-1", "opfs-main:1/work/sample.accdb", "child-cb", CooperatingLockMode.Exclusive,
            CooperatingHostOperation.WriterSession, ancestorOwnerIds: new HashSet<string>(["reader-1"]));
        Assert.False(reentry.Granted);
        Assert.Equal(BrowserLockRefusal.AncestorIncompatibleLockReentry, reentry.Refusal);

        // Release reader-1: reader-2 STILL excludes writer, and reader-1's RetainedReaderSource immediately stops reloading!
        r1.Grant!.Release();
        Assert.False(reader1Source.IsLive);
        BrowserPrimitiveResult reloadAfterRelease = reader1Source.ReadSlice(0, new byte[64]);
        Assert.False(reloadAfterRelease.Succeeded);
        Assert.Equal("InvalidStateError", reloadAfterRelease.ExceptionName);
        Assert.False(locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "writer-1", CooperatingLockMode.Exclusive, CooperatingHostOperation.WriterSession).Granted);

        // Release reader-2: writer is now admitted!
        r2.Grant!.Release();
        CooperatingLockGrantResult writerGranted = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "writer-1", CooperatingLockMode.Exclusive, CooperatingHostOperation.WriterSession);
        Assert.True(writerGranted.Granted);
        writerGranted.Grant!.Release();

        // 4. Quiescent Direct <-> Broker route migration (II-14 §5).
        EntryBinding directBinding = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 88, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
        BrowserFileSession migSession = new(88, directBinding, BrowserFaultProfile.ConservativeConstructedModel(), 8192);

        // Refused while request in flight.
        Assert.True(migSession.TryBeginRequest(out _));
        RouteMigrationResult busyMig = migSession.MigrateRoute(BrowserRouteKind.BrokerOwnedHandle, () => { }, _ => new RouteReacquisitionOutcome(true, null, 8192, true));
        Assert.False(busyMig.Succeeded);
        Assert.Equal("BrowserMigration.ActiveRequestsInFlight", busyMig.RefusalReason);
        migSession.EndRequest();

        // Refused while reload source or active transaction still depends on old lease.
        migSession.RegisterReloadSource(1);
        RouteMigrationResult reloadMig = migSession.MigrateRoute(BrowserRouteKind.BrokerOwnedHandle, () => { }, _ => new RouteReacquisitionOutcome(true, null, 8192, true));
        Assert.False(reloadMig.Succeeded);
        Assert.Equal("BrowserMigration.ActiveReloadOrTransactionDependsOnLease", reloadMig.RefusalReason);
        migSession.ReleaseReloadSource(1);

        migSession.RegisterActiveTransaction(5);
        RouteMigrationResult txnMig = migSession.MigrateRoute(BrowserRouteKind.BrokerOwnedHandle, () => { }, _ => new RouteReacquisitionOutcome(true, null, 8192, true));
        Assert.False(txnMig.Succeeded);
        Assert.Equal("BrowserMigration.ActiveReloadOrTransactionDependsOnLease", txnMig.RefusalReason);
        migSession.ReleaseActiveTransaction(5);

        // Succeeds quiescently when identity, incarnation, rights, extent, and view continuity verify.
        bool oldClosed = false;
        EntryBinding brokerBinding = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 88, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
        RouteMigrationResult okMig = migSession.MigrateRoute(
            BrowserRouteKind.BrokerOwnedHandle,
            closeOldRoute: () => oldClosed = true,
            reacquire: _ => new RouteReacquisitionOutcome(true, brokerBinding, ObservedExtent: 8192, ViewContinuityVerified: true));
        Assert.True(okMig.Succeeded);
        Assert.True(oldClosed);
        Assert.Equal(BrowserRouteKind.BrokerOwnedHandle, migSession.Route);

        // Unproved continuity gap (changed incarnation) revokes session and fails migration!
        EntryBinding wrongIncarnation = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 89, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
        RouteMigrationResult badMig = migSession.MigrateRoute(
            BrowserRouteKind.DirectPreparedHandle,
            closeOldRoute: () => { },
            reacquire: _ => new RouteReacquisitionOutcome(true, wrongIncarnation, ObservedExtent: 8192, ViewContinuityVerified: true));
        Assert.False(badMig.Succeeded);
        Assert.Equal("BrowserMigration.IdentityContinuityLost", badMig.RefusalReason);
        Assert.True(migSession.IsRevoked);
    }

    [Fact]
    public void T_PLAT_19_AliasRightsNeverEscalate_RemovalRecreationFailsStaleSnapshot_AndBypassWriterHonesty()
    {
        // Alias path maps to canonical entry key without escalating narrower rights (II-14 §5, T-PLAT-19).
        BrowserMount mount = CreateDefaultMount();
        mount.RegisterAlias("alias/ro-link.accdb", "work/sample.accdb", BrowserAccessRights.ReadOnly);
        BrowserPathResolutionResult aliasRes = mount.ResolvePath("alias/ro-link.accdb");
        Assert.True(aliasRes.IsAdmitted);
        Assert.Equal("opfs-main:1/work/sample.accdb", aliasRes.CanonicalEntryKey);
        Assert.Equal(BrowserAccessRights.ReadOnly, aliasRes.AdmittedRights); // Narrower rights preserved!

        // Locator-only EntryBinding marks its FileIdentity limitation honestly (isSameEntry != persistent incarnation).
        EntryBinding locatorOnly = new(
            "opfs-main:1/work/sample.accdb", "alias/ro-link.accdb", 1, BrowserRouteKind.DirectPreparedHandle,
            BrowserAccessRights.ReadOnly, BrowserAdmissionProfile.CooperatingReaderFallback,
            aliasEvidence: "isSameEntry", isSameEntryLocatorOnly: true);
        FileIdentity ident = locatorOnly.ToFileIdentity("partition:origin-1");
        Assert.Equal("BrowserLocatorOnly", ident.IdentityKind);
        Assert.Contains("isSameEntry", ident.Limitation);

        // Removal + recreation advances incarnation -> stale File snapshot fails with NotReadableError (never mixes views!).
        using InMemoryBrowserBackend backing = new("recreate-1", new byte[] { 1, 2, 3, 4 });
        RetainedReaderSource source = new(
            "opfs-main:1/work/sample.accdb",
            backing.CurrentIncarnation,
            () => backing.CurrentIncarnation,
            (off, dst) => backing.Read(off, dst));

        byte[] firstSlice = new byte[4];
        Assert.True(source.ReadSlice(0, firstSlice).Succeeded);
        Assert.Equal([1, 2, 3, 4], firstSlice);
        Assert.Equal(1, source.SliceCopyCount);
        Assert.Equal(4, source.SliceCopyBytes);

        // Entry removed and recreated at same path with new bytes.
        backing.SimulateRemoveAndRecreate(new byte[] { 9, 9, 9, 9 });
        byte[] staleSlice = new byte[4];
        BrowserPrimitiveResult staleRead = source.ReadSlice(0, staleSlice);
        Assert.False(staleRead.Succeeded);
        Assert.Equal("NotReadableError", staleRead.ExceptionName);
        Assert.False(source.IsLive);

        // Unauthorized bypass writer (not participating in Web Locks) mutates bytes; coordinator honestly declares limit.
        CooperatingWebLockCoordinator locks = new("partition:origin-1");
        Assert.False(locks.ExcludesNonParticipatingCode);
        backing.SimulateUnauthorizedBypassWrite(0, new byte[] { 0xFF });
        Assert.Equal(0xFF, backing.SnapshotBytes()[0]);
    }

    [Fact]
    public void T_PLAT_22_NoSabPrestagedRefusal_JspiReopeningGate_AndControlledCloseReentryAndDrain()
    {
        // 1. PrestagedFallbackNoSab: admits prestaged paths, refuses unprepared dynamic opens explicitly (WASM-ALT, T-PLAT-22).
        HashSet<string> prestaged = ["opfs-main:1/work/sample.accdb"];
        BrowserAdmissionDecision prestagedOk = BrowserAdmissionPolicy.EvaluatePrestagedOpen("opfs-main:1/work/sample.accdb", prestaged);
        Assert.True(prestagedOk.IsAdmitted);
        Assert.Equal(BrowserAdmissionProfile.PrestagedFallbackNoSab, prestagedOk.SelectedProfile);

        BrowserAdmissionDecision unprepared = BrowserAdmissionPolicy.EvaluatePrestagedOpen("opfs-main:1/work/other.accdb", prestaged);
        Assert.False(unprepared.IsAdmitted);
        Assert.Equal("NotModelled.BrowserDynamicOpenWithoutSharedMemory", unprepared.RefusalReason);

        // 2. JSPI reopening gate requires complete stack/reentry/callback/Close/target evidence (II-14 §2, T-PLAT-22).
        BrowserAdmissionDecision jspiPartial = BrowserAdmissionPolicy.EvaluateJspiReopening(
            new JspiReopeningEvidence(true, true, true, true, ProvesCloseAndCancellationInteraction: false, true));
        Assert.False(jspiPartial.IsAdmitted);
        Assert.Equal("NotModelled.BrowserJspiUnqualified", jspiPartial.RefusalReason);

        BrowserAdmissionDecision jspiComplete = BrowserAdmissionPolicy.EvaluateJspiReopening(
            new JspiReopeningEvidence(true, true, true, true, true, true));
        Assert.True(jspiComplete.IsAdmitted);

        // 3. Controlled Close honors II-09 ancestor/self-wait refusal, reload-source retention, accepted drain, and distinct observations (WASM-CLOSE).
        CooperatingWebLockCoordinator locks = new("partition:origin-1");
        CooperatingLockGrantResult grantRes = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "owner-1", CooperatingLockMode.Exclusive, CooperatingHostOperation.WriterSession);
        Assert.True(grantRes.Granted);

        using InMemoryBrowserBackend backend = new("close-1", new byte[4096]);
        EntryBinding eb = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 33, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
        BrowserFileSession session = new(33, eb, BrowserFaultProfile.ConservativeConstructedModel(), 4096, lease: grantRes.Grant);

        // Callback waiting on suspended ancestor refused immediately (no self-wait deadlock).
        BrowserCloseObservation reentryClose = BrowserCloseCoordinator.ExecuteControlledClose(
            session,
            currentCallbackOwner: "vba-frame-1",
            suspendedAncestorOwners: new HashSet<string>(["vba-frame-1"]));
        Assert.False(reentryClose.Succeeded);
        Assert.Equal(BrowserCloseRefusal.AncestorSelfWaitRefused, reentryClose.Refusal);
        Assert.False(session.IsClosed);
        Assert.True(grantRes.Grant!.IsHeld);

        // Active reload source prevents premature lease release!
        session.RegisterReloadSource(10);
        BrowserCloseObservation activeReloadClose = BrowserCloseCoordinator.ExecuteControlledClose(session);
        Assert.False(activeReloadClose.Succeeded);
        Assert.Equal(BrowserCloseRefusal.ReloadSourcesStillActive, activeReloadClose.Refusal);
        Assert.True(activeReloadClose.NewAdmissionStopped);
        Assert.True(grantRes.Grant.IsHeld);
        Assert.False(backend.IsClosed);

        // End reload source, then controlled Close drains accepted work -> optional flush -> handle close -> lease release in order!
        session.ReleaseReloadSource(10);
        List<string> order = [];
        BrowserCloseObservation cleanClose = BrowserCloseCoordinator.ExecuteControlledClose(
            session,
            drainAcceptedRequests: () => order.Add("drain"),
            settleLateAcquisitions: () => order.Add("late-acq"),
            optionalExplicitFlush: () =>
            {
                order.Add("flush");
                return BrowserReceiptTranslator.TranslateFlush(backend.Flush());
            },
            closeBackendHandle: () =>
            {
                order.Add("close-handle");
                return backend.Close();
            },
            releaseLease: () =>
            {
                order.Add("release-lease");
                grantRes.Grant.Release();
            },
            uiReplyDiscarded: true);

        Assert.True(cleanClose.Succeeded);
        Assert.Equal(["drain", "late-acq", "flush", "close-handle", "release-lease"], order);
        Assert.True(cleanClose.FlushRequested);
        Assert.True(cleanClose.FlushObserved);
        Assert.True(cleanClose.HandleCloseObserved);
        Assert.True(cleanClose.LeaseReleaseObserved);
        Assert.True(cleanClose.DiscardedUiReplyObserved);
        Assert.True(session.IsClosed);
        Assert.False(grantRes.Grant.IsHeld);
        Assert.True(backend.IsClosed);
    }

    [Fact]
    public void Gate4Review_HardeningRegressions_LeaseCleanup_ReentryScan_CloseAfterCancel_AndExternalSupervisorReturnError()
    {
        // 1. Finding 4: MigrateRoute releases NewLease on locator-only or identity rejection, and revokes on exception.
        CooperatingWebLockCoordinator locks = new("partition:origin-1");
        EntryBinding directBinding = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 88, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
        BrowserFileSession migSession = new(88, directBinding, BrowserFaultProfile.ConservativeConstructedModel(), 4096);
        CooperatingLockGrantResult newGrantRes = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "mig-target", CooperatingLockMode.Exclusive, CooperatingHostOperation.WriterSession);
        Assert.True(newGrantRes.Granted);

        EntryBinding locatorOnlyCandidate = new(
            "opfs-main:1/work/sample.accdb", "work/sample.accdb", 88, BrowserRouteKind.BrokerOwnedHandle,
            BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker, isSameEntryLocatorOnly: true);
        RouteMigrationResult locRejected = migSession.MigrateRoute(
            BrowserRouteKind.BrokerOwnedHandle,
            () => { },
            _ => new RouteReacquisitionOutcome(true, locatorOnlyCandidate, 4096, true, NewLease: newGrantRes.Grant));
        Assert.False(locRejected.Succeeded);
        Assert.Equal("BrowserMigration.LocatorOnlyIdentityInsufficient", locRejected.RefusalReason);
        Assert.False(newGrantRes.Grant!.IsHeld); // NewLease was NOT leaked!
        Assert.True(migSession.IsRevoked);

        BrowserFileSession throwSession = new(89, directBinding, BrowserFaultProfile.ConservativeConstructedModel(), 4096);
        Assert.Throws<InvalidOperationException>(() => throwSession.MigrateRoute(
            BrowserRouteKind.BrokerOwnedHandle,
            closeOldRoute: () => throw new InvalidOperationException("close failed"),
            reacquire: _ => new RouteReacquisitionOutcome(true, null, 4096, true)));
        Assert.True(throwSession.IsRevoked);
        Assert.False(throwSession.CanAdmitNewOperation);

        // 2. Finding 9: Sibling reader-1 before ancestor reader-2 still reports AncestorIncompatibleLockReentry.
        CooperatingLockGrantResult r1 = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "reader-1", CooperatingLockMode.Shared, CooperatingHostOperation.ReaderSession);
        CooperatingLockGrantResult r2 = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "reader-2", CooperatingLockMode.Shared, CooperatingHostOperation.ReaderSession);
        Assert.True(r1.Granted && r2.Granted);
        CooperatingLockGrantResult childReentry = locks.TryAcquire(
            "partition:origin-1", "opfs-main:1/work/sample.accdb", "child-cb", CooperatingLockMode.Exclusive,
            CooperatingHostOperation.WriterSession, ancestorOwnerIds: new HashSet<string>(["reader-2"]));
        Assert.False(childReentry.Granted);
        Assert.Equal(BrowserLockRefusal.AncestorIncompatibleLockReentry, childReentry.Refusal);
        r1.Grant!.Release();
        r2.Grant!.Release();

        // 3. Finding 10: Distinct child callback closing session whose lease owner is in suspendedAncestorOwners is refused.
        CooperatingLockGrantResult ownGrant = locks.TryAcquire("partition:origin-1", "opfs-main:1/work/sample.accdb", "ancestor-owner", CooperatingLockMode.Exclusive, CooperatingHostOperation.WriterSession);
        BrowserFileSession childCloseSession = new(90, directBinding, BrowserFaultProfile.ConservativeConstructedModel(), 4096, lease: ownGrant.Grant);
        BrowserCloseObservation distinctChildRefusal = BrowserCloseCoordinator.ExecuteControlledClose(
            childCloseSession,
            currentCallbackOwner: "nested-child-callback",
            suspendedAncestorOwners: new HashSet<string>(["ancestor-owner"]));
        Assert.False(distinctChildRefusal.Succeeded);
        Assert.Equal(BrowserCloseRefusal.AncestorSelfWaitRefused, distinctChildRefusal.Refusal);
        ownGrant.Grant!.Release();

        // 4. Finding 6: External supervisor polling FailureRequest can select ReturnError with full ResidualOwnerTransferProof.
        BrowserFaultProfile returnErrProfile = BrowserFaultProfile.ConservativeConstructedModel() with
        {
            SupportsReturnErrorExit = true,
            WaitObservationInterval = TimeSpan.FromMilliseconds(1),
        };
        BrowserMailbox mbRet = new(sessionGeneration: 1, sessionNonce: 901);
        BrowserLifecycleSupervisor supRet = new("c", "b", mbRet, returnErrProfile);
        ResidualOwnerTransferProof fullProof = new(true, true, true, true, true);
        BrowserMailboxTransferClient extClient = new(
            mbRet,
            supRet,
            sendWakeHint: (_, _) => false, // triggers Transport failure request
            onWaitLoopTick: () => supRet.PollControlState(BrowserFailureExitKind.ReturnError, fullProof),
            autoPollSupervisorInCaller: false);
        BrowserTransferResult extRes = extClient.ExecuteSingleRequest(
            BrowserMailboxOp.GetExtent, new BrokerHandle(901, 1, 1), 91, "k", 0, 0, ReadOnlySpan<byte>.Empty, Span<byte>.Empty);
        Assert.Equal(BrowserTransferOutcomeKind.FailedCall, extRes.OutcomeKind);
        Assert.Equal(BrowserFailureExitKind.ReturnError, extRes.FailureRecord!.SelectedExit);

        // 5. Finding 8 & 11: CloseHandle succeeds even after prior cancellation; exhausted mailbox produces null PossibleEffect.
        BrowserMount mount = CreateDefaultMount();
        BrowserMailbox mbEx = new(sessionGeneration: 1, sessionNonce: 902, arenaCapacity: 4096, maxRequestGeneration: 1);
        BrokerHandleTable tableEx = new(sessionNonce: 902, maxSlots: 2);
        BrowserLifecycleSupervisor supEx = new("c", "b", mbEx, BrowserFaultProfile.ConservativeConstructedModel());
        using InMemoryBrowserBackend bEx = new("b-ex", new byte[8192]);
        Assert.True(tableEx.TryReserveSlot(1, out BrokerHandleReservation? resEx, out _));
        EntryBinding ebEx = new("opfs-main:1/work/sample.accdb", "work/sample.accdb", 92, BrowserRouteKind.BrokerOwnedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveBroker);
        BrokerHandle hEx = tableEx.BindReservedSlot(resEx!, ebEx, bEx);
        BrowserStorageBroker brokerEx = new(mbEx, mount, tableEx, BrowserFaultProfile.ConservativeConstructedModel(), null, supEx);
        BrowserMailboxTransferClient clientEx = new(mbEx, supEx, (s, r) => brokerEx.OnBrokerWake(mbEx, s, r));
        BrowserFileSession sessEx = new(92, ebEx, BrowserFaultProfile.ConservativeConstructedModel(), 8192);
        using BrowserPositionedFile pfEx = BrowserPositionedFile.CreateBrokered(sessEx, clientEx, hEx, 4096);

        // 8192 bytes needs 2 chunks; maxRequestGeneration=1 means chunk 0 completes (4096 proven) and chunk 1 hits exhaustion BEFORE publication!
        TransferReceipt exWrite = pfEx.WriteAt(0, new byte[8192]);
        Assert.Equal(TransferStatus.Failed, exWrite.Status);
        Assert.Equal(4096UL, exWrite.ProvenPrefixBytes);
        Assert.Null(exWrite.PossibleEffect); // Chunk 1 was never submitted!

        // Separate fresh mailbox verifying CloseHandle succeeds even when cancellation generation was incremented!
        BrowserMailbox mbClose = new(sessionGeneration: 2, sessionNonce: 903);
        BrokerHandleTable tableClose = new(sessionNonce: 903, maxSlots: 2);
        BrowserLifecycleSupervisor supClose = new("c", "b", mbClose, BrowserFaultProfile.ConservativeConstructedModel());
        using InMemoryBrowserBackend bClose = new("b-close", new byte[4096]);
        Assert.True(tableClose.TryReserveSlot(1, out BrokerHandleReservation? resClose, out _));
        BrokerHandle hClose = tableClose.BindReservedSlot(resClose!, ebEx, bClose);
        BrowserStorageBroker brokerClose = new(mbClose, mount, tableClose, BrowserFaultProfile.ConservativeConstructedModel(), null, supClose);
        BrowserMailboxTransferClient clientClose = new(mbClose, supClose, (s, r) => brokerClose.OnBrokerWake(mbClose, s, r));
        mbClose.IncrementCancellationGeneration();
        BrowserTransferResult closeRes = clientClose.ExecuteSingleRequest(
            BrowserMailboxOp.CloseHandle, hClose, 92, ebEx.CanonicalEntryKey, 0, 0, ReadOnlySpan<byte>.Empty, Span<byte>.Empty);
        Assert.Equal(BrowserTransferOutcomeKind.Completed, closeRes.OutcomeKind);
        Assert.Equal(BrowserMailboxTerminalStatus.Complete, closeRes.Response!.Value.TerminalStatus);
        Assert.True(bClose.IsClosed);
    }
}
