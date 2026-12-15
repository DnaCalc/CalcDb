using System.IO.Compression;
using CalcDb.Catalog;
using CalcDb.Catalog.Browser;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Browser;
using CalcDb.Isam.Portable;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values;
using CalcDb.Values.Portable;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Acceptance and parity tests for <c>W-10/browser-readers-only</c> (<c>mdjx</c>, <c>II-16 §24</c> F-221 line 698,
/// <c>II-14 §§5, 8, 9</c>, <c>F-164</c>, <c>T-PLAT-18/19</c>, <c>T-LOCK-19..24/66</c>):
/// verifies concrete cooperating multi-reader admission (<see cref="CooperatingBrowserReaderAdmissionPolicy"/>,
/// <see cref="CooperatingBrowserReaderLease"/>, <see cref="CooperatingBrowserRouteProvider"/>) over
/// <see cref="CooperatingWebLockCoordinator"/> and shared <see cref="BrowserReadCacheSession"/>/<see cref="PageCache"/>,
/// <c>WASM-READERS</c> &amp; <c>F-164</c> profile selection, <c>WASM-IDENTITY</c> canonical/alias/incarnation/generation
/// binding and stale-source detection, <c>R-CURSOR-1: VIEW-ADMIT</c> (<c>T-LOCK-19..24/66</c>) shared-source invariants,
/// and <c>WASM-BROKER-LOSS</c> deterministic cohort fault propagation and clean recovery over real frozen <c>.accdb</c>
/// and <c>.mdb</c> fixtures (<c>IsObservedBrowserRuntime = false</c>).
/// </summary>
public sealed class BrowserReadersOnlyTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    // Retained frozen fixtures in evidence/artifacts (probes/fixtures.json).
    private const string RichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95"; // r-dao-1b-rich.accdb
    private const string RichMdb = "c0c012762114c7d6a0ab6369e1ffac46cea8718f22c86152dce1f8ba3c3a7c75";   // r-dao-1b-rich-mdb.mdb
    private const string NavAccdb = "49288e9c099e3b28218a88a1c5a28a0053476f2e6d078898dd091510bc93be7d";  // PK_C / IX_AA Seek
    private const string BigAccdb = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";  // 2048 rows, PK + bookmarks
    private const string LvalMdb = "4e2bc707070cff64d5e7fd2a35a90a08be178a398dcaf68bd5089af3e5017bf5";   // r-q43-lval-mdb.mdb

    private static readonly AllocatorDomainDescriptor WasmAllocators = new(
        "wasm-bstr-alloc",
        "wasm-safearray-alloc",
        "wasm-taskmem-alloc",
        "wasm-internal-alloc");

    private static byte[] LoadFrozenFixtureBytes(string sha256)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, "evidence", "artifacts", sha256 + ".gz");
            if (File.Exists(candidate))
            {
                using FileStream fs = File.OpenRead(candidate);
                using GZipStream gz = new(fs, CompressionMode.Decompress);
                using MemoryStream ms = new();
                gz.CopyTo(ms);
                return ms.ToArray();
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException($"Frozen fixture '{sha256}.gz' not found in evidence/artifacts.");
    }

    private static ActiveDeploymentBinding CreateBrowserBinding(
        StorageRouteKind route = StorageRouteKind.DirectPreparedHandle,
        ulong generation = 1,
        string memoryDomain = "wasm-mem-A",
        string callDomain = "wasm-table-A",
        bool prestagedOnly = false)
    {
        StorageRouteKind effectiveRoute = prestagedOnly ? StorageRouteKind.PrestagedDirectOnly : route;
        return new ActiveDeploymentBinding
        {
            HostBinding = new HostBindingId(201),
            ProgramGeneration = new ProgramGenerationId(generation),
            TargetKind = DeploymentTargetKind.Wasm32Browser,
            TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
            MemoryDomain = new MemoryDomainId(memoryDomain),
            CallDomain = new CallDomainId(callDomain),
            Allocators = WasmAllocators,
            RuntimeOwner = new RuntimeOwnerId("calcvba-wasm32-readers-worker"),
            ExecutionProfile = new BrowserExecutionProfile
            {
                CallerWorkerId = "caller-worker-1",
                LifecycleSupervisorId = "window-supervisor",
                StorageBrokerId = prestagedOnly ? null : "storage-broker-1",
                StorageBrokerCanInvokeRuntime = false,
                SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
                IsPrestagedOnly = prestagedOnly,
                DefaultDatabaseRoute = effectiveRoute,
            },
            StorageProfile = new StorageProfileDescriptor
            {
                RouteKind = effectiveRoute,
                ByteTransfers = ByteTransferSemantics.PositionedReadOnly,
                LockAdmission = LockAdmissionSemantics.CooperatingHostWebLockOnly,
                IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
                Enumeration = prestagedOnly
                    ? NamespaceEnumerationSemantics.FixedPrestagedSetOnly
                    : NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
                Updates = UpdateMutationSemantics.ReadOnly,
                TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
                ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
                SupportsTruncate = false,
                EvidenceProvenance = "ConstructedModel:W-10/browser-readers-only",
            },
            RetainedOwners = ["wasm-linear-mem", "opfs-cooperating-readers"],
        };
    }

    private sealed class DirectFixtureHarness : IDisposable
    {
        public required InMemoryBrowserBackend Backend { get; init; }
        public required BrowserFileSession FileSession { get; init; }
        public required BrowserPositionedFile PositionedFile { get; init; }
        public required BrowserReadCacheSession CacheSession { get; init; }
        public BrowserMemoryBudget? MemoryBudget { get; init; }

        public void Dispose()
        {
            CacheSession.Dispose();
            PositionedFile.Dispose();
            Backend.Dispose();
        }
    }

    private static DirectFixtureHarness CreateDirectSession(
        byte[] imageBytes,
        string canonicalKey,
        string requestedPath,
        ulong incarnation = 1,
        int frameCount = 64,
        bool prestaged = false,
        bool isSameEntryLocatorOnly = false,
        BrowserMemoryBudget? budget = null,
        ISpillStore? spill = null,
        BrowserAdmissionProfile admissionProfile = BrowserAdmissionProfile.CooperatingReaderFallback)
    {
        BrowserFaultProfile faultProfile = BrowserFaultProfile.ConservativeConstructedModel("W-10.ConstructedModel");
        InMemoryBrowserBackend backend = new($"handle:{canonicalKey}:{incarnation}", imageBytes, modeRequested: "read-only");
        EntryBinding binding = new(
            canonicalEntryKey: canonicalKey,
            originalRequestedPath: requestedPath,
            entryIncarnation: incarnation,
            route: prestaged ? BrowserRouteKind.PrestagedDirectOnly : BrowserRouteKind.DirectPreparedHandle,
            effectiveRights: BrowserAccessRights.ReadOnly,
            admissionProfile: admissionProfile,
            isSameEntryLocatorOnly: isSameEntryLocatorOnly,
            handleModeRequested: "read-only",
            handleModeEffective: "cooperating-file-reader-sync");
        BrowserFileSession fileSession = new(incarnation, binding, faultProfile, (ulong)imageBytes.Length);
        BrowserPositionedFile positioned = BrowserPositionedFile.CreateDirect(fileSession, backend);
        BrowserReadCacheSession cacheSession = budget is not null
            ? BrowserReadCacheSession.TryCreateWithBudget(positioned, PageSize, frameCount, budget, spill: spill).Session!
            : new BrowserReadCacheSession(positioned, PageSize, frameCount, spill: spill);
        return new DirectFixtureHarness
        {
            Backend = backend,
            FileSession = fileSession,
            PositionedFile = positioned,
            CacheSession = cacheSession,
            MemoryBudget = budget,
        };
    }

    private sealed class BrokerFixtureHarness : IDisposable
    {
        public required InMemoryBrowserBackend Backend { get; init; }
        public required BrowserMailbox Mailbox { get; init; }
        public required BrowserLifecycleSupervisor Supervisor { get; init; }
        public required BrowserStorageBroker Broker { get; init; }
        public required BrowserMailboxTransferClient Client { get; init; }
        public required BrowserFileSession FileSession { get; init; }
        public required BrowserPositionedFile PositionedFile { get; init; }
        public required BrowserReadCacheSession CacheSession { get; init; }
        public BrowserMemoryBudget? MemoryBudget { get; init; }

        public void Dispose()
        {
            CacheSession.Dispose();
            PositionedFile.Dispose();
            Backend.Dispose();
        }
    }

    private static BrokerFixtureHarness CreateBrokerSession(
        byte[] imageBytes,
        string canonicalKey,
        string requestedPath,
        ulong incarnation = 1,
        ulong sessionNonce = 1001,
        uint sessionGeneration = 1,
        int frameCount = 64,
        bool supportsReturnError = false,
        BrowserMemoryBudget? budget = null)
    {
        BrowserFaultProfile faultProfile = BrowserFaultProfile.ConservativeConstructedModel("W-10.Broker.ConstructedModel") with
        {
            SupportsReturnErrorExit = supportsReturnError,
            WaitObservationInterval = TimeSpan.FromMilliseconds(2),
        };
        InMemoryBrowserBackend backend = new($"broker-handle:{canonicalKey}:{incarnation}", imageBytes, modeRequested: "read-only");
        EntryBinding binding = new(
            canonicalEntryKey: canonicalKey,
            originalRequestedPath: requestedPath,
            entryIncarnation: incarnation,
            route: BrowserRouteKind.BrokerOwnedHandle,
            effectiveRights: BrowserAccessRights.ReadOnly,
            admissionProfile: BrowserAdmissionProfile.CooperatingReaderFallback,
            handleModeRequested: "read-only",
            handleModeEffective: "cooperating-file-reader-sync");

        int arenaCapacity = PageSize;
        BrowserMailbox mailbox = new(
            sessionGeneration: sessionGeneration,
            sessionNonce: sessionNonce,
            arenaCapacity: arenaCapacity);
        BrowserMount brokerMount = new("opfs-broker-internal", "https://calcdb.local", "/opfs", mountIncarnation: 1);
        brokerMount.AdmitEntry(requestedPath, BrowserAccessRights.ReadOnly);
        BrowserLifecycleSupervisor supervisor = new("caller-worker-1", $"broker-worker-{sessionNonce}", mailbox, faultProfile);
        BrokerHandleTable handleTable = new(sessionNonce: sessionNonce, maxSlots: 16);
        BrowserStorageBroker broker = new(mailbox, brokerMount, handleTable, faultProfile, supervisor: supervisor);

        Assert.True(handleTable.TryReserveSlot(1, out BrokerHandleReservation? reservation, out _));
        BrokerHandle handle = handleTable.BindReservedSlot(reservation!, binding, backend);
        BrowserFileSession fileSession = new(incarnation, binding, faultProfile, (ulong)imageBytes.Length);
        supervisor.RegisterSession(fileSession);

        BrowserMailboxTransferClient client = new(
            mailbox,
            supervisor,
            sendWakeHint: (sessGen, reqGen) =>
            {
                _ = Task.Run(() => broker.OnBrokerWake(mailbox, sessGen, reqGen));
                return true;
            },
            autoPollSupervisorInCaller: true);

        BrowserPositionedFile positioned = BrowserPositionedFile.CreateBrokered(fileSession, client, handle, arenaCapacity);
        BrowserReadCacheSession cacheSession = budget is not null
            ? BrowserReadCacheSession.TryCreateWithBudget(
                positioned,
                PageSize,
                frameCount,
                budget,
                brokerMailbox: mailbox,
                supervisor: supervisor).Session!
            : new BrowserReadCacheSession(
                positioned,
                PageSize,
                frameCount,
                brokerMailbox: mailbox,
                supervisor: supervisor);

        return new BrokerFixtureHarness
        {
            Backend = backend,
            Mailbox = mailbox,
            Supervisor = supervisor,
            Broker = broker,
            Client = client,
            FileSession = fileSession,
            PositionedFile = positioned,
            CacheSession = cacheSession,
            MemoryBudget = budget,
        };
    }

    private static PortableObjectHandle OpenReadOnlyViaDispatch(
        BrowserPortableCallerRuntime runtime,
        PortableObjectHandle engineHandle,
        DomainParticipantContext caller,
        string path,
        bool exclusive = false)
    {
        using OwnedVariant nameVar = OwnedVariant.FromText(path);
        using OwnedVariant exclVar = OwnedVariant.FromBoolean(exclusive);
        using OwnedVariant roVar = OwnedVariant.FromBoolean(true);
        using PortableDispatchInvokeResult res = runtime.InvokeDispatchByName(
            engineHandle,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(nameVar),
                PortableDispatchArgument.FromValue(exclVar),
                PortableDispatchArgument.FromValue(roVar),
            ]));
        Assert.True(res.Succeeded, res.Failure?.Message);
        return runtime.TryGetHandleFromVariant(res.ReturnValue!, caller).Value;
    }

    private static PortableDispatchInvokeResult TryOpenReadOnlyViaDispatch(
        BrowserPortableCallerRuntime runtime,
        PortableObjectHandle engineHandle,
        DomainParticipantContext caller,
        string path,
        bool exclusive = false)
    {
        using OwnedVariant nameVar = OwnedVariant.FromText(path);
        using OwnedVariant exclVar = OwnedVariant.FromBoolean(exclusive);
        using OwnedVariant roVar = OwnedVariant.FromBoolean(true);
        return runtime.InvokeDispatchByName(
            engineHandle,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(nameVar),
                PortableDispatchArgument.FromValue(exclVar),
                PortableDispatchArgument.FromValue(roVar),
            ]));
    }

    private static byte[] CreateSyntheticPages(int pageCount)
    {
        byte[] bytes = new byte[pageCount * PageSize];
        for (int p = 0; p < pageCount; p++)
        {
            bytes.AsSpan(p * PageSize, PageSize).Fill((byte)(0x10 + (p & 0x7F)));
            bytes[p * PageSize] = (byte)p;
        }
        return bytes;
    }

    [Fact]
    public void F164_ReaderAdmissionProfiles_And_HonestProvenance_EnforceMeasuredCapabilityGates()
    {
        // W-10/browser-readers-only (mdjx), II-14 §9, F-164, T-PLAT-18/22.
        CooperatingWebLockCoordinator lockCoord = new("partition:origin-a");

        // 1. Default constructed profile selects CooperatingReaderFallback with honest provenance.
        BrowserFaultProfile conservative = BrowserFaultProfile.ConservativeConstructedModel("W-10.Default");
        using CooperatingBrowserReaderAdmissionPolicy fallbackPolicy = new(lockCoord, conservative);
        Assert.True(fallbackPolicy.ProfileDecision.IsAdmitted);
        Assert.Equal(BrowserAdmissionProfile.CooperatingReaderFallback, fallbackPolicy.ProfileDecision.SelectedProfile);
        Assert.False(fallbackPolicy.IsObservedBrowserRuntime);
        Assert.False(fallbackPolicy.ClaimsNativeAceLockInterop);
        Assert.False(fallbackPolicy.ExcludesNonParticipatingCode);

        // 2. Requested native read-only that was NOT verified effective MUST NOT promote to QualifiedNativeReaders.
        BrowserFaultProfile nativeCapable = conservative with { SupportsNativeReadOnlyAccessHandle = true };
        using CooperatingBrowserReaderAdmissionPolicy unverifiedNative = new(
            lockCoord,
            nativeCapable,
            new CooperatingBrowserReaderPolicyOptions
            {
                NativeReadOnlyRequested = true,
                NativeReadOnlyEffectiveVerified = false,
                WriterDenialVerified = true,
            });
        Assert.Equal(BrowserAdmissionProfile.CooperatingReaderFallback, unverifiedNative.ProfileDecision.SelectedProfile);

        // 3. Verified native read-only + verified continuous writer denial qualifies QualifiedNativeReaders.
        using CooperatingBrowserReaderAdmissionPolicy verifiedNative = new(
            lockCoord,
            nativeCapable,
            new CooperatingBrowserReaderPolicyOptions
            {
                NativeReadOnlyRequested = true,
                NativeReadOnlyEffectiveVerified = true,
                WriterDenialVerified = true,
            });
        Assert.Equal(BrowserAdmissionProfile.QualifiedNativeReaders, verifiedNative.ProfileDecision.SelectedProfile);
        Assert.False(verifiedNative.IsObservedBrowserRuntime);

        // 4. Unqualified profile (SAB=true, no native RO, no cooperating Web Locks) refuses shared readers explicitly.
        BrowserFaultProfile unqualified = conservative with
        {
            SupportsNativeReadOnlyAccessHandle = false,
            SupportsCooperatingWebLocks = false,
            SupportsSharedArrayBuffer = true,
        };
        using CooperatingBrowserReaderAdmissionPolicy refusedPolicy = new(lockCoord, unqualified);
        Assert.False(refusedPolicy.ProfileDecision.IsAdmitted);
        Assert.Equal("NotModelled.BrowserSharedReadersUnqualified", refusedPolicy.ProfileDecision.RefusalReason);

        // 5. PrestagedFallbackNoSab admits 1 prestaged direct reader, refuses non-prestaged/broker routes (F8),
        //    and enforces single-reader exclusivity even across separate policy instances sharing LockCoordinator!
        byte[] richBytes = LoadFrozenFixtureBytes(RichAccdb);
        using DirectFixtureHarness preFix = CreateDirectSession(
            richBytes,
            canonicalKey: "opfs-pre:1/work/rich.accdb",
            requestedPath: "work/rich.accdb",
            prestaged: true,
            admissionProfile: BrowserAdmissionProfile.PrestagedFallbackNoSab);
        using BrokerFixtureHarness nonPreBroker = CreateBrokerSession(
            richBytes,
            canonicalKey: "opfs-pre:1/work/rich.accdb",
            requestedPath: "work/rich.accdb",
            sessionNonce: 1555);
        BrowserFaultProfile noSab = conservative with
        {
            SupportsSharedArrayBuffer = false,
            SupportsCooperatingWebLocks = false,
            SupportsNativeReadOnlyAccessHandle = false,
        };
        using CooperatingBrowserReaderAdmissionPolicy noSabPolicy = new(lockCoord, noSab);
        using CooperatingBrowserReaderAdmissionPolicy secondNoSabPolicy = new(lockCoord, noSab);
        Assert.Equal(BrowserAdmissionProfile.PrestagedFallbackNoSab, noSabPolicy.ProfileDecision.SelectedProfile);

        ActiveDeploymentBinding preBinding = CreateBrowserBinding(prestagedOnly: true);
        BrowserOpenRouteRequest req = new("work/rich.accdb", ReadOnly: true, Exclusive: false, "", preBinding, preBinding.CallDomain);

        // Non-prestaged BrokerOwnedHandle route MUST be refused under PrestagedFallbackNoSab!
        BrowserReaderAdmissionResult brokerUnderNoSab = noSabPolicy.TryAcquireReader("opfs-pre:1/work/rich.accdb", req, nonPreBroker.CacheSession);
        Assert.False(brokerUnderNoSab.IsAdmitted);
        Assert.Equal("NotModelled.BrowserDynamicOpenWithoutSharedMemory", brokerUnderNoSab.Failure!.Code);

        BrowserReaderAdmissionResult firstPre = noSabPolicy.TryAcquireReader("opfs-pre:1/work/rich.accdb", req, preFix.CacheSession);
        Assert.True(firstPre.IsAdmitted);
        using (firstPre.Lease!)
        {
            BrowserReaderAdmissionResult secondPre = noSabPolicy.TryAcquireReader("opfs-pre:1/work/rich.accdb", req, preFix.CacheSession);
            Assert.False(secondPre.IsAdmitted);
            Assert.Equal("NotModelled.BrowserSharedReadersUnqualified", secondPre.Failure!.Code);

            // Second independent policy sharing LockCoordinator MUST also be refused!
            BrowserReaderAdmissionResult crossPolicyPre = secondNoSabPolicy.TryAcquireReader("opfs-pre:1/work/rich.accdb", req, preFix.CacheSession);
            Assert.False(crossPolicyPre.IsAdmitted);
            Assert.Equal("NotModelled.BrowserSharedReadersUnqualified", crossPolicyPre.Failure!.Code);
        }

        // 6. Web Locks steal and non-exclusive mutators are unconditionally refused (II-14 §9).
        CooperatingLockGrantResult stealDenied = fallbackPolicy.TryAcquireHostMutator(
            "opfs-pre:1/work/rich.accdb",
            "writer-1",
            CooperatingHostOperation.WriterSession,
            CooperatingLockMode.Exclusive,
            steal: true);
        Assert.False(stealDenied.Granted);
        Assert.Equal("NotModelled.WebLockStealProhibited", stealDenied.RefusalReason);

        CooperatingLockGrantResult sharedWriterDenied = fallbackPolicy.TryAcquireHostMutator(
            "opfs-pre:1/work/rich.accdb",
            "writer-1",
            CooperatingHostOperation.WriterSession,
            CooperatingLockMode.Shared);
        Assert.False(sharedWriterDenied.Granted);
        Assert.Equal("BrowserLock.MutatorRequiresExclusiveLock", sharedWriterDenied.RefusalReason);
    }

    [Theory]
    [InlineData(RichAccdb, "Typed", "work/rich.accdb")]
    [InlineData(RichMdb, "Typed", "work/rich.mdb")]
    public void WASM_READERS_T_PLAT_18_ConcurrentCooperatingReadersSharePageCache_DrainCleanly_AndExcludeWriters(
        string fixtureSha,
        string tableName,
        string relativePath)
    {
        // W-10/browser-readers-only (mdjx), R-WASM-1: WASM-READERS, T-PLAT-18, T-LOCK-19..24/66 lock invariants.
        byte[] bytes = LoadFrozenFixtureBytes(fixtureSha);
        BrowserMount mount = new("opfs-main", "https://calcdb.local", "/opfs", mountIncarnation: 1);
        mount.AdmitEntry(relativePath, BrowserAccessRights.ReadOnly);
        string canonicalKey = mount.ResolvePath(relativePath).CanonicalEntryKey!;

        BrowserMemoryBudget budget = new(new BrowserMemoryLimits
        {
            MaxLinearBytes = 8 * 1024 * 1024,
            MaxHostBytes = 2 * 1024 * 1024,
            MaxJointBytes = 10 * 1024 * 1024,
            PageSize = PageSize,
        });
        using DirectFixtureHarness sharedFix = CreateDirectSession(bytes, canonicalKey, relativePath, incarnation: 1, frameCount: 64, budget: budget);
        using CooperatingBrowserRouteProvider routeProvider = new(mount);
        routeProvider.RegisterCanonicalSession(relativePath, sharedFix.CacheSession, snapshotGenerationTag: 10);

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-main");
        using CooperatingBrowserReaderAdmissionPolicy policy = new(
            lockCoord,
            BrowserFaultProfile.ConservativeConstructedModel("W-10.SharedReaders"),
            new CooperatingBrowserReaderPolicyOptions
            {
                SnapshotGenerationTagProvider = routeProvider.GetSnapshotGenerationTag,
            });

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(),
            routeProvider,
            readerAdmissionPolicy: policy).Value!;

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engineHandle = runtime.ActivateDbEngine(caller).Value;

        // 1. Reader 1 opens and warms PageCache; Reader 2 opens the SAME canonical route and hits warm PageCache.
        PortableObjectHandle db1Handle = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, relativePath);
        long missesAfterReader1 = sharedFix.CacheSession.Crossings.PageMisses;
        Assert.True(missesAfterReader1 > 0);
        Assert.Equal(1, policy.ActiveReaderCount(canonicalKey));
        Assert.Equal(1, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(1, runtime.FileRoutes.ActiveCount);

        PortableObjectHandle db2Handle = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, relativePath);
        Assert.Equal(missesAfterReader1, sharedFix.CacheSession.Crossings.PageMisses); // Warm PageCache hit!
        Assert.True(sharedFix.CacheSession.Cache.Counters.Hits > 0);
        Assert.Equal(2, policy.ActiveReaderCount(canonicalKey));
        Assert.Equal(2, lockCoord.ActiveSharedCount(canonicalKey));

        // 2. While 2 cooperating readers hold leases: exclusive open & EVERY host mutator operation MUST fail cleanly.
        using (PortableDispatchInvokeResult exclSameRuntime = TryOpenReadOnlyViaDispatch(runtime, engineHandle, caller, relativePath, exclusive: true))
        {
            Assert.False(exclSameRuntime.Succeeded);
            Assert.Equal("FileRoute.CompetingRouteActive", exclSameRuntime.Failure!.Code);
        }

        foreach (CooperatingHostOperation mutOp in new[]
        {
            CooperatingHostOperation.WriterSession,
            CooperatingHostOperation.Replacement,
            CooperatingHostOperation.ImportPublication,
            CooperatingHostOperation.Removal,
            CooperatingHostOperation.RebuildPublication,
        })
        {
            CooperatingLockGrantResult denied = policy.TryAcquireHostMutator(canonicalKey, $"mut-{mutOp}", mutOp);
            Assert.False(denied.Granted);
            Assert.Equal(BrowserLockRefusal.IncompatibleLockHeldByAnotherOwner, denied.Refusal);
            Assert.Equal("BrowserLock.IncompatibleLockHeld", denied.RefusalReason);
        }

        // Cross-runtime exclusive open sharing the same CooperatingWebLockCoordinator ALSO fails cleanly!
        using (BrowserPortableCallerRuntime otherRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(memoryDomain: "wasm-mem-B", callDomain: "wasm-table-B"),
            routeProvider,
            readerAdmissionPolicy: policy).Value!)
        {
            PortableObjectHandle otherEngine = otherRuntime.ActivateDbEngine(otherRuntime.RuntimeDomain).Value;
            using PortableDispatchInvokeResult exclOther = TryOpenReadOnlyViaDispatch(otherRuntime, otherEngine, otherRuntime.RuntimeDomain, relativePath, exclusive: true);
            Assert.False(exclOther.Succeeded);
            Assert.Equal("BrowserLock.IncompatibleLockHeld", exclOther.Failure!.Code);
            Assert.Equal(0, otherRuntime.FileRoutes.ActiveCount); // Rolled back cleanly!
            Assert.True(otherRuntime.ReleaseHandle(otherEngine, otherRuntime.RuntimeDomain).Succeeded);
        }

        // 3. Both readers scan table rows concurrently via PortableDaoDatabase + BrowserTableCursor.
        PortableDaoDatabase db1 = runtime.ResolveHandle<PortableDaoDatabase>(db1Handle, caller).Value!;
        PortableDaoDatabase db2 = runtime.ResolveHandle<PortableDaoDatabase>(db2Handle, caller).Value!;
        Assert.Same(sharedFix.CacheSession, db1.Reader.CacheSession);
        Assert.Same(sharedFix.CacheSession, db2.Reader.CacheSession);

        int count1 = 0;
        int count2 = 0;
        using (BrowserTableCursor c1 = db1.Reader.TryOpenTableCursor(tableName, ignoreCase: true).Cursor!)
        using (BrowserTableCursor c2 = db2.Reader.TryOpenTableCursor(tableName, ignoreCase: true).Cursor!)
        {
            for (; !c1.Eof; c1.MoveNext())
            {
                count1++;
            }
            for (; !c2.Eof; c2.MoveNext())
            {
                count2++;
            }
        }
        Assert.True(count1 > 0);
        Assert.Equal(count1, count2);

        // 4. Close Reader 1 (2 -> 1): Reader 2 MUST stay live and keep reading; writer MUST remain excluded!
        using (PortableDispatchInvokeResult close1 = runtime.InvokeDispatchByName(db1Handle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(close1.Succeeded);
        }
        Assert.True(db1.IsClosed);
        Assert.False(db2.IsClosed);
        Assert.False(sharedFix.CacheSession.IsClosed);
        Assert.False(sharedFix.FileSession.IsClosed);
        Assert.Equal(1, policy.ActiveReaderCount(canonicalKey));
        Assert.Equal(1, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(1, runtime.FileRoutes.ActiveCount);

        // Writer still blocked while Reader 2 holds its shared lease!
        Assert.False(policy.TryAcquireHostMutator(canonicalKey, "writer-between").Granted);

        // Reader 2 still reads cleanly after Reader 1 closed!
        using (BrowserTableCursor c2After = db2.Reader.TryOpenTableCursor(tableName, ignoreCase: true).Cursor!)
        {
            int recount = 0;
            for (; !c2After.Eof; c2After.MoveNext())
            {
                recount++;
            }
            Assert.Equal(count1, recount);
        }

        // 5. Close Reader 2 (1 -> 0): leases & FileRoutes drain cleanly, allowing Exclusive/Writer acquisition!
        using (PortableDispatchInvokeResult close2 = runtime.InvokeDispatchByName(db2Handle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(close2.Succeeded);
        }
        Assert.Equal(0, policy.ActiveReaderCount(canonicalKey));
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);

        // 6. Reverse exclusion: while a host writer holds Exclusive, cooperating reader open AND exclusive open fail cleanly!
        CooperatingLockGrantResult writerRes = policy.TryAcquireHostMutator(canonicalKey, "writer-active");
        Assert.True(writerRes.Granted);
        Assert.True(policy.HasExclusiveHolder(canonicalKey));
        using (writerRes.Grant!)
        {
            using PortableDispatchInvokeResult blockedReader = TryOpenReadOnlyViaDispatch(runtime, engineHandle, caller, relativePath, exclusive: false);
            Assert.False(blockedReader.Succeeded);
            Assert.Equal("BrowserLock.IncompatibleLockHeld", blockedReader.Failure!.Code);
            Assert.Equal(0, runtime.FileRoutes.ActiveCount);

            using PortableDispatchInvokeResult blockedExcl = TryOpenReadOnlyViaDispatch(runtime, engineHandle, caller, relativePath, exclusive: true);
            Assert.False(blockedExcl.Succeeded);
            Assert.Equal("BrowserLock.IncompatibleLockHeld", blockedExcl.Failure!.Code);
            Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        }

        // 7. After writer releases Exclusive (1 -> 0): an exclusive: true open -> read -> close MUST NOT tear down
        //    the shared BrowserReadCacheSession (F1), and a subsequent cooperating reader open MUST succeed cleanly!
        Assert.False(policy.HasExclusiveHolder(canonicalKey));
        PortableObjectHandle exclDbHandle = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, relativePath, exclusive: true);
        Assert.True(policy.HasExclusiveHolder(canonicalKey));
        Assert.Equal(1, runtime.FileRoutes.ActiveCount);
        PortableDaoDatabase exclDb = runtime.ResolveHandle<PortableDaoDatabase>(exclDbHandle, caller).Value!;
        using (BrowserTableCursor exclCur = exclDb.Reader.TryOpenTableCursor(tableName, ignoreCase: true).Cursor!)
        {
            Assert.False(exclCur.Eof);
        }
        using (PortableDispatchInvokeResult closeExcl = runtime.InvokeDispatchByName(exclDbHandle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(closeExcl.Succeeded);
        }
        Assert.False(policy.HasExclusiveHolder(canonicalKey));
        Assert.False(sharedFix.CacheSession.IsClosed);
        Assert.False(sharedFix.FileSession.IsClosed);

        PortableObjectHandle db3Handle = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, relativePath);
        Assert.Equal(1, lockCoord.ActiveSharedCount(canonicalKey));
        using (PortableDispatchInvokeResult close3 = runtime.InvokeDispatchByName(db3Handle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(close3.Succeeded);
        }

        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Empty(sharedFix.CacheSession.Cache.CheckConservation().Violations);
        Assert.Equal(0, budget.Snapshot().QueryStateBytes);
        Assert.Equal(0, budget.Snapshot().OwnedValuesBytes);

        Assert.True(runtime.ReleaseHandle(db1Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db2Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(exclDbHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db3Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engineHandle, caller).Succeeded);
        Assert.Equal(0, runtime.Handles.LiveHandleCount);

        // 8. F2: RegisterCanonicalSession with ownsCacheSession: true keeps ownership in CooperatingBrowserRouteProvider.Dispose()
        //    rather than letting Reader 1's Close() dispose the shared cache out from under Reader 2!
        DirectFixtureHarness ownedSharedFix = CreateDirectSession(bytes, canonicalKey, relativePath, incarnation: 1, frameCount: 32);
        using (CooperatingBrowserRouteProvider ownedProvider = new(mount))
        {
            ownedProvider.RegisterCanonicalSession(relativePath, ownedSharedFix.CacheSession, snapshotGenerationTag: 77, ownsCacheSession: true);
            using CooperatingBrowserReaderAdmissionPolicy ownedPolicy = new(
                new CooperatingWebLockCoordinator("partition:owned-shared"),
                BrowserFaultProfile.ConservativeConstructedModel("W-10.OwnedShared"));
            using BrowserPortableCallerRuntime ownedRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(
                CreateBrowserBinding(),
                ownedProvider,
                readerAdmissionPolicy: ownedPolicy).Value!;
            DomainParticipantContext ownedCaller = ownedRuntime.RuntimeDomain;
            PortableObjectHandle ownedEng = ownedRuntime.ActivateDbEngine(ownedCaller).Value;
            PortableObjectHandle or1 = OpenReadOnlyViaDispatch(ownedRuntime, ownedEng, ownedCaller, relativePath);
            PortableObjectHandle or2 = OpenReadOnlyViaDispatch(ownedRuntime, ownedEng, ownedCaller, relativePath);
            // SnapshotGenerationTag from route lease (77) flows automatically without SnapshotGenerationTagProvider (F9)!
            Assert.Equal(77UL, ownedPolicy.ActiveSnapshotGenerationTag(canonicalKey));

            using (PortableDispatchInvokeResult closeOr1 = ownedRuntime.InvokeDispatchByName(or1, ownedCaller, "Close", PortableInvokeKind.Method))
            {
                Assert.True(closeOr1.Succeeded);
            }
            Assert.False(ownedSharedFix.CacheSession.IsClosed);
            PortableDaoDatabase ownedDb2 = ownedRuntime.ResolveHandle<PortableDaoDatabase>(or2, ownedCaller).Value!;
            using (BrowserTableCursor c = ownedDb2.Reader.TryOpenTableCursor(tableName, ignoreCase: true).Cursor!)
            {
                Assert.False(c.Eof);
            }
            using (PortableDispatchInvokeResult closeOr2 = ownedRuntime.InvokeDispatchByName(or2, ownedCaller, "Close", PortableInvokeKind.Method))
            {
                Assert.True(closeOr2.Succeeded);
            }
            Assert.True(ownedRuntime.ReleaseHandle(or1, ownedCaller).Succeeded);
            Assert.True(ownedRuntime.ReleaseHandle(or2, ownedCaller).Succeeded);
            Assert.True(ownedRuntime.ReleaseHandle(ownedEng, ownedCaller).Succeeded);
        }
        // Now that ownedProvider has been disposed, the owned shared CacheSession is closed!
        Assert.True(ownedSharedFix.CacheSession.IsClosed);
        ownedSharedFix.PositionedFile.Dispose();
        ownedSharedFix.Backend.Dispose();
    }

    [Fact]
    public async Task WASM_READERS_ParallelMultiReaderScansAndIndexedSeeks_MatchNativeParityOverRealFrozenFixtures()
    {
        // W-10/browser-readers-only (mdjx): parallel multi-reader table scans, indexed seeks, and LVAL reads
        // sharing one BrowserReadCacheSession/PageCache over real frozen .accdb and .mdb fixtures.
        byte[] navBytes = LoadFrozenFixtureBytes(NavAccdb);
        byte[] bigBytes = LoadFrozenFixtureBytes(BigAccdb);
        byte[] lvalMdbBytes = LoadFrozenFixtureBytes(LvalMdb);

        // Compute native oracle reference values from CalcDb.Isam/Catalog over the exact same frozen bytes.
        List<int> expectedBigIds = ReadNativeColumnIds(bigBytes, "Big", "ID");
        Assert.Equal(2048, expectedBigIds.Count);

        BrowserMount mount = new("opfs-par", "https://calcdb.local", "/opfs", mountIncarnation: 1);
        mount.AdmitEntry("work/nav.accdb", BrowserAccessRights.ReadOnly);
        mount.AdmitEntry("work/big.accdb", BrowserAccessRights.ReadOnly);
        mount.AdmitEntry("work/lval.mdb", BrowserAccessRights.ReadOnly);

        using DirectFixtureHarness navFix = CreateDirectSession(navBytes, mount.ResolvePath("work/nav.accdb").CanonicalEntryKey!, "work/nav.accdb", frameCount: 64);
        using DirectFixtureHarness bigFix = CreateDirectSession(bigBytes, mount.ResolvePath("work/big.accdb").CanonicalEntryKey!, "work/big.accdb", frameCount: 64);
        using DirectFixtureHarness lvalFix = CreateDirectSession(lvalMdbBytes, mount.ResolvePath("work/lval.mdb").CanonicalEntryKey!, "work/lval.mdb", frameCount: 64);

        using CooperatingBrowserRouteProvider routeProvider = new(mount);
        routeProvider.RegisterCanonicalSession("work/nav.accdb", navFix.CacheSession, snapshotGenerationTag: 1);
        routeProvider.RegisterCanonicalSession("work/big.accdb", bigFix.CacheSession, snapshotGenerationTag: 1);
        routeProvider.RegisterCanonicalSession("work/lval.mdb", lvalFix.CacheSession, snapshotGenerationTag: 1);

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-parallel");
        using CooperatingBrowserReaderAdmissionPolicy policy = new(
            lockCoord,
            BrowserFaultProfile.ConservativeConstructedModel("W-10.Parallel"),
            new CooperatingBrowserReaderPolicyOptions
            {
                SnapshotGenerationTagProvider = routeProvider.GetSnapshotGenerationTag,
            });

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(),
            routeProvider,
            readerAdmissionPolicy: policy).Value!;

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engineHandle = runtime.ActivateDbEngine(caller).Value;

        // Open 4 cooperating readers on BigAccdb + 2 on NavAccdb + 2 on LvalMdb concurrently!
        PortableObjectHandle[] bigHandles = new PortableObjectHandle[4];
        for (int i = 0; i < bigHandles.Length; i++)
        {
            bigHandles[i] = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, "work/big.accdb");
        }
        PortableObjectHandle nav1 = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, "work/nav.accdb");
        PortableObjectHandle nav2 = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, "work/nav.accdb");
        PortableObjectHandle lval1 = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, "work/lval.mdb");
        PortableObjectHandle lval2 = OpenReadOnlyViaDispatch(runtime, engineHandle, caller, "work/lval.mdb");

        Assert.Equal(4, policy.ActiveReaderCount(mount.ResolvePath("work/big.accdb").CanonicalEntryKey!));
        Assert.Equal(2, policy.ActiveReaderCount(mount.ResolvePath("work/nav.accdb").CanonicalEntryKey!));
        Assert.Equal(2, policy.ActiveReaderCount(mount.ResolvePath("work/lval.mdb").CanonicalEntryKey!));

        // Run parallel scans on BigAccdb (all 4 cooperating readers simultaneously) + parallel indexed seeks on NavAccdb + parallel LVAL reads on LvalMdb!
        Task<List<int>>[] bigScanTasks = bigHandles.Select(h => Task.Run(() =>
        {
            PortableDaoDatabase db = runtime.ResolveHandle<PortableDaoDatabase>(h, caller).Value!;
            using BrowserTableCursor cur = db.Reader.TryOpenTableCursor("Big", ignoreCase: true).Cursor!;
            List<int> ids = new(2048);
            for (; !cur.Eof; cur.MoveNext())
            {
                BrowserFieldReadResult idVal = cur.Read("ID");
                Assert.True(idVal.Succeeded);
                ids.Add((int)idVal.Value.Integer);
            }
            return ids;
        })).ToArray();

        Task<int>[] navSeekTasks = new[] { nav1, nav2 }.Select((h, idx) => Task.Run(() =>
        {
            PortableDaoDatabase db = runtime.ResolveHandle<PortableDaoDatabase>(h, caller).Value!;
            using BrowserTableCursor cur = db.Reader.TryOpenTableCursor("C", ignoreCase: true).Cursor!;
            Assert.True(cur.SetIndex("PK_C").Succeeded);
            int hits = 0;
            for (int k = 1; k <= 5; k++)
            {
                BrowserSeekResult seek = cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: k))]);
                Assert.True(seek.Succeeded);
                if (seek.Found)
                {
                    BrowserFieldReadResult idField = cur.Read(cur.Table.Columns[0]);
                    Assert.True(idField.Succeeded);
                    Assert.Equal(k, (int)idField.Value.Integer);
                    hits++;
                }
            }
            return hits + (idx * 0);
        })).ToArray();

        Task<int>[] lvalTasks = new[] { lval1, lval2 }.Select(h => Task.Run(() =>
        {
            PortableDaoDatabase db = runtime.ResolveHandle<PortableDaoDatabase>(h, caller).Value!;
            CatalogEntry userTable = db.VisibleTableEntries().First(e => (e.Flags & unchecked((int)0x8000_0000)) == 0);
            using BrowserPopulationCursor cur = db.Reader.TryOpenPopulationCursor(userTable.Name, BrowserPopulationCursorMode.Snapshot, ignoreCase: true).Cursor!;
            int rows = 0;
            for (; !cur.Eof; cur.MoveNext())
            {
                foreach (ColumnDescriptor col in cur.Table.Columns)
                {
                    BrowserFieldReadResult val = cur.Read(col);
                    Assert.True(val.Succeeded);
                }
                rows++;
            }
            return rows;
        })).ToArray();

        List<int>[] bigResults = await Task.WhenAll(bigScanTasks);
        int[] navResults = await Task.WhenAll(navSeekTasks);
        int[] lvalResults = await Task.WhenAll(lvalTasks);

        foreach (List<int> ids in bigResults)
        {
            Assert.Equal(expectedBigIds, ids);
        }
        Assert.All(navResults, hits => Assert.True(hits > 0));
        Assert.Equal(navResults[0], navResults[1]);
        Assert.All(lvalResults, rows => Assert.True(rows > 0));
        Assert.Equal(lvalResults[0], lvalResults[1]);

        // Clean close + conservation verification.
        foreach (PortableObjectHandle h in bigHandles.Concat([nav1, nav2, lval1, lval2]))
        {
            using PortableDispatchInvokeResult c = runtime.InvokeDispatchByName(h, caller, "Close", PortableInvokeKind.Method);
            Assert.True(c.Succeeded);
            Assert.True(runtime.ReleaseHandle(h, caller).Succeeded);
        }
        Assert.True(runtime.ReleaseHandle(engineHandle, caller).Succeeded);

        Assert.Equal(0, policy.TotalActiveReaderCount);
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Empty(bigFix.CacheSession.Cache.CheckConservation().Violations);
        Assert.Empty(navFix.CacheSession.Cache.CheckConservation().Violations);
        Assert.Empty(lvalFix.CacheSession.Cache.CheckConservation().Violations);
    }

    [Fact]
    public void WASM_IDENTITY_T_PLAT_19_AliasUnification_PathBoundaries_IncarnationAndGenerationChecks_AndBypassWriter()
    {
        // W-10/browser-readers-only (mdjx), R-WASM-1: WASM-IDENTITY, T-PLAT-19, II-14 §§5, 9.
        byte[] richBytes = LoadFrozenFixtureBytes(RichAccdb);
        BrowserMount mount = new("opfs-id", "https://calcdb.local", "/opfs", mountIncarnation: 1);
        mount.AdmitEntry("work/rich.accdb", BrowserAccessRights.ReadOnly);
        mount.RegisterAlias("aliases/rich-ro.accdb", "work/rich.accdb", BrowserAccessRights.ReadOnly);
        string canonicalKey = mount.ResolvePath("work/rich.accdb").CanonicalEntryKey!;
        Assert.Equal(canonicalKey, mount.ResolvePath("aliases/rich-ro.accdb").CanonicalEntryKey);

        using DirectFixtureHarness inc1Fix = CreateDirectSession(richBytes, canonicalKey, "work/rich.accdb", incarnation: 1);
        using DirectFixtureHarness inc2Fix = CreateDirectSession(richBytes, canonicalKey, "work/rich.accdb", incarnation: 2);
        using DirectFixtureHarness inc1Tag2Fix = CreateDirectSession(richBytes, canonicalKey, "work/rich.accdb", incarnation: 1);
        using DirectFixtureHarness locatorOnlyFix = CreateDirectSession(richBytes, canonicalKey, "work/rich.accdb", incarnation: 1, isSameEntryLocatorOnly: true);

        using CooperatingBrowserRouteProvider routeProvider = new(mount);
        routeProvider.RegisterCanonicalSession("work/rich.accdb", inc1Fix.CacheSession, snapshotGenerationTag: 100);

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-id");
        ulong currentLiveIncarnation = 1;
        using CooperatingBrowserReaderAdmissionPolicy strictPolicy = new(
            lockCoord,
            BrowserFaultProfile.ConservativeConstructedModel("W-10.Identity.Strict"),
            new CooperatingBrowserReaderPolicyOptions
            {
                IdentityMismatchPolicy = BrowserReaderIdentityMismatchPolicy.RefuseOnMismatch,
                LiveIncarnationProvider = _ => Volatile.Read(ref currentLiveIncarnation),
                SnapshotGenerationTagProvider = routeProvider.GetSnapshotGenerationTag,
            });

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(),
            routeProvider,
            readerAdmissionPolicy: strictPolicy).Value!;

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;

        // 1. Disallowed native Windows paths, UNC paths, traversal, and unadmitted paths refused before storage!
        foreach ((string badPath, string expectedCode) in new[]
        {
            (@"C:\Temp\rich.accdb", "NotModelled.UnadmittedBrowserPath"),
            (@"\\server\share\rich.accdb", "NotModelled.UnadmittedBrowserPath"),
            ("work/../secret.accdb", "NotModelled.BrowserPathTraversal"),
            ("work/unadmitted.accdb", "NotModelled.UnadmittedBrowserPath"),
        })
        {
            using PortableDispatchInvokeResult badRes = TryOpenReadOnlyViaDispatch(runtime, engine, caller, badPath);
            Assert.False(badRes.Succeeded);
            Assert.Equal(expectedCode, badRes.Failure!.Code);
        }

        // 2. Two readers opening via primary path and host alias resolve to ONE canonical key & shared PageCache!
        PortableObjectHandle dbPrimary = OpenReadOnlyViaDispatch(runtime, engine, caller, "work/rich.accdb");
        PortableObjectHandle dbAlias = OpenReadOnlyViaDispatch(runtime, engine, caller, "aliases/rich-ro.accdb");
        Assert.Equal(2, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(2, strictPolicy.ActiveReaderCount(canonicalKey));
        Assert.Equal(100UL, strictPolicy.ActiveSnapshotGenerationTag(canonicalKey));
        Assert.Equal(1UL, strictPolicy.ActiveIncarnation(canonicalKey));

        // Exclusive open via alias MUST be refused while primary/alias readers hold shared locks!
        using (PortableDispatchInvokeResult exclAlias = TryOpenReadOnlyViaDispatch(runtime, engine, caller, "aliases/rich-ro.accdb", exclusive: true))
        {
            Assert.False(exclAlias.Succeeded);
            Assert.Equal("FileRoute.CompetingRouteActive", exclAlias.Failure!.Code);
        }

        // 3. Replaced backing snapshot (different snapshot generation tag) refused under RefuseOnMismatch!
        routeProvider.ReplaceCanonicalSession("work/rich.accdb", inc1Tag2Fix.CacheSession, newSnapshotGenerationTag: 200);
        using (PortableDispatchInvokeResult genMismatch = TryOpenReadOnlyViaDispatch(runtime, engine, caller, "work/rich.accdb"))
        {
            Assert.False(genMismatch.Succeeded);
            Assert.Equal("BrowserIdentity.SnapshotGenerationMismatch", genMismatch.Failure!.Code);
        }

        // 4. Replaced backing incarnation (incarnation 1 -> 2) refused under RefuseOnMismatch!
        Volatile.Write(ref currentLiveIncarnation, 2UL);
        routeProvider.ReplaceCanonicalSession("work/rich.accdb", inc2Fix.CacheSession, newSnapshotGenerationTag: 200);
        using (PortableDispatchInvokeResult incMismatch = TryOpenReadOnlyViaDispatch(runtime, engine, caller, "work/rich.accdb"))
        {
            Assert.False(incMismatch.Succeeded);
            Assert.Equal("BrowserIdentity.CompetingIncarnationMismatch", incMismatch.Failure!.Code);
        }

        // Restore live incarnation = 1 and close initial readers cleanly.
        Volatile.Write(ref currentLiveIncarnation, 1UL);
        using (PortableDispatchInvokeResult c1 = runtime.InvokeDispatchByName(dbPrimary, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(c1.Succeeded);
        }
        using (PortableDispatchInvokeResult c2 = runtime.InvokeDispatchByName(dbAlias, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(c2.Succeeded);
        }
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));

        // 5. Locator-only (isSameEntry) evidence is ALWAYS refused (T-PLAT-19).
        ActiveDeploymentBinding binding = CreateBrowserBinding();
        BrowserOpenRouteRequest req = new("work/rich.accdb", ReadOnly: true, Exclusive: false, "", binding, binding.CallDomain);
        BrowserReaderAdmissionResult locRefused = strictPolicy.TryAcquireReader(canonicalKey, req, locatorOnlyFix.CacheSession);
        Assert.False(locRefused.IsAdmitted);
        Assert.Equal("BrowserIdentity.LocatorOnlyInsufficient", locRefused.Failure!.Code);

        // 6. Stale incarnation rejected against LiveIncarnationProvider before acquiring lock.
        Volatile.Write(ref currentLiveIncarnation, 2UL);
        BrowserReaderAdmissionResult staleRefused = strictPolicy.TryAcquireReader(canonicalKey, req, inc1Fix.CacheSession);
        Assert.False(staleRefused.IsAdmitted);
        Assert.Equal("BrowserIdentity.StaleIncarnation", staleRefused.Failure!.Code);
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));

        // 7. SeparateIsolatedView policy: admits distinct PageCache for new incarnation, still refuses sharing old PageCache!
        using CooperatingBrowserReaderAdmissionPolicy isolatedPolicy = new(
            lockCoord,
            BrowserFaultProfile.ConservativeConstructedModel("W-10.Identity.Isolated"),
            new CooperatingBrowserReaderPolicyOptions
            {
                IdentityMismatchPolicy = BrowserReaderIdentityMismatchPolicy.SeparateIsolatedView,
                SnapshotGenerationTagProvider = (_, sess) => ReferenceEquals(sess, inc1Fix.CacheSession) ? 1UL : 2UL,
            });
        BrowserReaderAdmissionResult iso1 = isolatedPolicy.TryAcquireReader(canonicalKey, req, inc1Fix.CacheSession);
        Assert.True(iso1.IsAdmitted);
        using (iso1.Lease!)
        {
            // Distinct cache session for incarnation 2 admitted as separate isolated view.
            BrowserReaderAdmissionResult iso2 = isolatedPolicy.TryAcquireReader(canonicalKey, req, inc2Fix.CacheSession);
            Assert.True(iso2.IsAdmitted);
            Assert.NotSame(inc1Fix.CacheSession, inc2Fix.CacheSession);
            iso2.Lease!.Dispose();

            // Attempting to reuse inc1Fix.CacheSession with a differing generation tag is STILL refused!
            using CooperatingBrowserReaderAdmissionPolicy badReuse = new(
                new CooperatingWebLockCoordinator("partition:reuse-check"),
                BrowserFaultProfile.ConservativeConstructedModel("W-10.ReuseCheck"),
                new CooperatingBrowserReaderPolicyOptions
                {
                    IdentityMismatchPolicy = BrowserReaderIdentityMismatchPolicy.SeparateIsolatedView,
                    SnapshotGenerationTagProvider = (_, _) => (ulong)Interlocked.Increment(ref currentLiveIncarnation),
                });
            BrowserReaderAdmissionResult firstReuse = badReuse.TryAcquireReader(canonicalKey, req, inc1Fix.CacheSession);
            Assert.True(firstReuse.IsAdmitted);
            using (firstReuse.Lease!)
            {
                BrowserReaderAdmissionResult conflictReuse = badReuse.TryAcquireReader(canonicalKey, req, inc1Fix.CacheSession);
                Assert.False(conflictReuse.IsAdmitted);
                Assert.Equal("BrowserIdentity.SharedCacheIncarnationConflict", conflictReuse.Failure!.Code);
            }
        }

        // 8. Unauthorized same-origin bypass writer mutating backing entry triggers NotReadableError / StaleFileSource (T-PLAT-19)!
        InMemoryBrowserBackend bypassBackend = new("bypass-backend", richBytes, modeRequested: "read-only");
        RetainedReaderSource retained = new(
            canonicalKey,
            capturedIncarnation: bypassBackend.CurrentIncarnation,
            currentIncarnationProvider: () => bypassBackend.CurrentIncarnation,
            sliceReader: (offset, dest) => bypassBackend.Read(offset, dest));
        CooperatingLockGrantResult readerGrantRes = lockCoord.TryAcquire(
            "partition:origin-id",
            canonicalKey,
            "cooperating-reader-bypass-test",
            CooperatingLockMode.Shared,
            CooperatingHostOperation.ReaderSession,
            readerSource: retained);
        Assert.True(readerGrantRes.Granted);
        using (readerGrantRes.Grant!)
        using (CooperatingReaderHandleBackend readerHandle = new(
            "coop-handle-1",
            readerGrantRes.Grant!,
            retained,
            () => (ulong)richBytes.Length,
            () => bypassBackend.CurrentIncarnation))
        {
            EntryBinding coopBinding = new(
                canonicalKey,
                "work/rich.accdb",
                entryIncarnation: bypassBackend.CurrentIncarnation,
                route: BrowserRouteKind.DirectPreparedHandle,
                effectiveRights: BrowserAccessRights.ReadOnly,
                admissionProfile: BrowserAdmissionProfile.CooperatingReaderFallback,
                handleModeRequested: "read-only",
                handleModeEffective: "cooperating-file-reader-sync");
            BrowserFileSession coopSession = new(
                bypassBackend.CurrentIncarnation,
                coopBinding,
                BrowserFaultProfile.ConservativeConstructedModel("W-10.Bypass"),
                (ulong)richBytes.Length,
                lease: readerGrantRes.Grant);
            using BrowserPositionedFile pos = BrowserPositionedFile.CreateDirect(coopSession, readerHandle);
            using BrowserReadCacheSession cache = new(pos, PageSize, frameCount: 8);

            // Page 0 loads cleanly before bypass writer interferes.
            PinResult p0 = cache.Pin(0);
            Assert.True(p0.Succeeded);
            p0.Pin!.Dispose();

            // Non-participating same-origin bypass writer replaces backing file without acquiring Web Lock!
            byte[] replacement = (byte[])richBytes.Clone();
            replacement[PageSize] ^= 0xFF;
            ulong newInc = bypassBackend.SimulateRemoveAndRecreate(replacement);
            Assert.Equal(2UL, newInc);

            // Subsequent cold reload on page 1 fails with StaleFileSource / NotReadableError; never mixes old/new pages!
            PinResult staleLoad = cache.Pin(1);
            Assert.False(staleLoad.Succeeded);
            Assert.Equal(BrowserLoadFailureKind.StaleFileSource, cache.Source.LastFailureDetail!.FailureKind);
            Assert.Equal("BrowserRead.StaleFileSource", cache.Source.LastFailureDetail.RefusalReason);
            Assert.False(retained.IsLive);
            Assert.Empty(cache.Cache.CheckConservation().Violations);
        }

        Assert.True(runtime.ReleaseHandle(dbPrimary, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(dbAlias, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engine, caller).Succeeded);
    }

    [Fact]
    public void WASM_READERS_CompetingRouteKind_AncestorReentry_PartitionMismatch_And_MaxReadersCeiling()
    {
        // W-10/browser-readers-only (mdjx), II-14 §§4, 9: route-kind agreement, ancestor reentry refusal, partition mismatch, max ceiling.
        byte[] richBytes = LoadFrozenFixtureBytes(RichAccdb);
        string canonicalKey = "opfs-edge:1/work/rich.accdb";
        using DirectFixtureHarness directFix = CreateDirectSession(richBytes, canonicalKey, "work/rich.accdb", incarnation: 1);
        using BrokerFixtureHarness brokerFix = CreateBrokerSession(richBytes, canonicalKey, "work/rich.accdb", incarnation: 1, sessionNonce: 2020);

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-edge");
        ActiveDeploymentBinding binding = CreateBrowserBinding();
        BrowserOpenRouteRequest req = new("work/rich.accdb", ReadOnly: true, Exclusive: false, "", binding, binding.CallDomain);

        // 1. Storage partition mismatch is refused cleanly.
        using (CooperatingBrowserReaderAdmissionPolicy wrongPartition = new(
            lockCoord,
            BrowserFaultProfile.ConservativeConstructedModel("W-10.WrongPartition"),
            new CooperatingBrowserReaderPolicyOptions { StoragePartitionId = "partition:other-origin" }))
        {
            BrowserReaderAdmissionResult partRes = wrongPartition.TryAcquireReader(canonicalKey, req, directFix.CacheSession);
            Assert.False(partRes.IsAdmitted);
            Assert.Equal("BrowserLock.StoragePartitionMismatch", partRes.Failure!.Code);
        }

        // 2. Competing StorageRouteKind (DirectPreparedHandle vs BrokerOwnedHandle) on same canonical file refused (II-14 §4).
        using CooperatingBrowserReaderAdmissionPolicy policy = new(
            lockCoord,
            BrowserFaultProfile.ConservativeConstructedModel("W-10.EdgeChecks"),
            new CooperatingBrowserReaderPolicyOptions { MaxConcurrentReaders = 2 });

        BrowserReaderAdmissionResult r1 = policy.TryAcquireReader(canonicalKey, req, directFix.CacheSession);
        Assert.True(r1.IsAdmitted);
        using (r1.Lease!)
        {
            BrowserReaderAdmissionResult mixedRoute = policy.TryAcquireReader(canonicalKey, req, brokerFix.CacheSession);
            Assert.False(mixedRoute.IsAdmitted);
            Assert.Equal("FileRoute.CompetingRouteKindMismatch", mixedRoute.Failure!.Code);
            Assert.Equal(1, lockCoord.ActiveSharedCount(canonicalKey));

            // 3. MaxConcurrentReaders ceiling (2) enforced and drained on release.
            BrowserReaderAdmissionResult r2 = policy.TryAcquireReader(canonicalKey, req, directFix.CacheSession);
            Assert.True(r2.IsAdmitted);
            using (r2.Lease!)
            {
                BrowserReaderAdmissionResult r3 = policy.TryAcquireReader(canonicalKey, req, directFix.CacheSession);
                Assert.False(r3.IsAdmitted);
                Assert.Equal("BrowserReaderAdmission.MaxReadersReached", r3.Failure!.Code);
            }
            Assert.Equal(1, lockCoord.ActiveSharedCount(canonicalKey));

            // 4. Ancestor incompatible reentry (exclusive requested by descendant of active shared reader) refused before deadlock!
            string holderOwnerId = ((CooperatingBrowserReaderLease)r1.Lease!).OwnerId;
            CooperatingLockGrantResult reentry = policy.TryAcquireHostMutator(
                canonicalKey,
                "nested-callback-writer",
                CooperatingHostOperation.WriterSession,
                CooperatingLockMode.Exclusive,
                ancestorOwnerIds: new HashSet<string>(StringComparer.Ordinal) { holderOwnerId });
            Assert.False(reentry.Granted);
            Assert.Equal(BrowserLockRefusal.AncestorIncompatibleLockReentry, reentry.Refusal);
            Assert.Equal("BrowserLock.AncestorIncompatibleLockReentry", reentry.RefusalReason);
        }

        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
    }

    [Fact]
    public async Task VIEW_ADMIT_T_LOCK_19_To_24_And_66_SharedSourceInvariantsOverCooperatingBrowserCache()
    {
        // W-10/browser-readers-only (mdjx), R-CURSOR-1: VIEW-ADMIT, T-LOCK-19, T-LOCK-20, T-LOCK-21, T-LOCK-22, T-LOCK-23, T-LOCK-24, T-LOCK-66.
        byte[] pages = CreateSyntheticPages(24);
        string canonicalKey = "opfs-view:1/work/views.accdb";
        // Writable spill backing for PositionedSpillStore (T-LOCK-23 eviction handoff).
        using InMemoryBrowserBackend spillBackend = new("spill-backend", [], modeRequested: "readwrite");
        EntryBinding spillBinding = new("opfs-view:1/spill/tmp.bin", "spill/tmp.bin", 99, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect, handleModeRequested: "readwrite", handleModeEffective: "readwrite");
        BrowserFileSession spillSession = new(99, spillBinding, BrowserFaultProfile.ConservativeConstructedModel("W-10.Spill"), 0);
        using BrowserPositionedFile spillFile = BrowserPositionedFile.CreateDirect(spillSession, spillBackend);
        using PositionedSpillStore spill = new(spillFile, PageSize);
        // Writable direct backing for the VIEW-ADMIT publication tests (T-LOCK-19..24/66).
        using InMemoryBrowserBackend dataBackend = new("view-data-backend", pages, modeRequested: "readwrite");
        EntryBinding dataBinding = new(canonicalKey, "work/views.accdb", 7, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.CooperatingReaderFallback, handleModeRequested: "readwrite", handleModeEffective: "readwrite");
        BrowserFileSession dataSession = new(7, dataBinding, BrowserFaultProfile.ConservativeConstructedModel("W-10.ViewData"), (ulong)pages.Length);
        using BrowserPositionedFile dataPositioned = BrowserPositionedFile.CreateDirect(dataSession, dataBackend);
        using BrowserReadCacheSession dataCache = new(dataPositioned, PageSize, frameCount: 4, spill: spill);
        DirectFixtureHarness harness = new()
        {
            Backend = dataBackend,
            FileSession = dataSession,
            PositionedFile = dataPositioned,
            CacheSession = dataCache,
        };

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-view");
        using CooperatingBrowserReaderAdmissionPolicy policy = new(
            lockCoord,
            BrowserFaultProfile.ConservativeConstructedModel("W-10.ViewAdmit"));

        ActiveDeploymentBinding binding = CreateBrowserBinding();
        BrowserOpenRouteRequest req = new("work/views.accdb", ReadOnly: true, Exclusive: false, "", binding, binding.CallDomain);
        CooperatingBrowserReaderLease lease1 = (CooperatingBrowserReaderLease)policy.TryAcquireReader(canonicalKey, req, harness.CacheSession).Lease!;
        CooperatingBrowserReaderLease lease2 = (CooperatingBrowserReaderLease)policy.TryAcquireReader(canonicalKey, req, harness.CacheSession).Lease!;

        try
        {
            // --- T-LOCK-19, T-LOCK-21, T-LOCK-66: Reader 1 registers view BEFORE page 17 is ever requested; ---
            // --- Clone retains registered view while ViewAdmissionHold is held; fresh Reader 2 waits.       ---
            ViewResult preViewRes = lease1.TryRegisterView();
            Assert.True(preViewRes.Succeeded);
            ReadView preView = preViewRes.View!;

            using PrivateOverlay ov1 = harness.CacheSession.Cache.CreateOverlay(new LockerId(1));
            Assert.True(ov1.Edit(17, new BytePatch(0, [0xAA])).Succeeded);
            PublicationStart pub1Start = harness.CacheSession.Cache.BeginPublication(ov1);
            Assert.True(pub1Start.Succeeded);
            using (PublicationAttempt pub1 = pub1Start.Attempt!)
            {
                Assert.True(pub1.ClaimAdmission().Succeeded);

                // T-LOCK-19: Fresh registration arriving AFTER ClaimAdmission MUST wait.
                Task<ViewResult> waitingFresh = Task.Run(() => lease2.TryRegisterView());
                Assert.True(SpinWait.SpinUntil(() => harness.CacheSession.Cache.Counters.AdmissionWaits >= 1, 5000));
                Assert.False(waitingFresh.IsCompleted);

                // T-LOCK-21: Clone/child retains existing registered view while fresh admission is held!
                using ReadView clonedView = preView.Clone();

                // Close original preView while hold is active; clonedView preserves reference conservation!
                lease1.ReleaseTrackedView(preView);

                // Run publication (preserves unread page 17 before overwriting native backing; T-LOCK-66).
                Assert.True(pub1.Run(harness.PositionedFile).Succeeded);

                ViewResult freshRes = await waitingFresh.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(freshRes.Succeeded);
                using ReadView freshView = freshRes.View!;

                // T-LOCK-66 & T-LOCK-21: Cloned view of pre-hold reader sees preserved BEFORE-image of page 17 (0x11 = 17)!
                using (PagePin oldPin = clonedView.Pin(17).Pin!)
                {
                    Assert.Equal((byte)17, oldPin.Bytes[0]);
                }
                // T-LOCK-19: Post-hold fresh view sees NEW image of page 17 (0xAA)!
                using (PagePin newPin = freshView.Pin(17).Pin!)
                {
                    Assert.Equal((byte)0xAA, newPin.Bytes[0]);
                }
                lease2.ReleaseTrackedView(freshView);
            }

            // --- T-LOCK-20: No reader registered at preservation selection -> fresh view waits and sees ONLY new image. ---
            using PrivateOverlay ov2 = harness.CacheSession.Cache.CreateOverlay(new LockerId(2));
            Assert.True(ov2.Edit(5, new BytePatch(0, [0xBB])).Succeeded);
            PublicationStart pub2Start = harness.CacheSession.Cache.BeginPublication(ov2);
            Assert.True(pub2Start.Succeeded);
            using (PublicationAttempt pub2 = pub2Start.Attempt!)
            {
                Assert.True(pub2.ClaimAdmission().Succeeded);
                Task<ViewResult> lateViewTask = Task.Run(() => lease1.TryRegisterView());
                Assert.True(SpinWait.SpinUntil(() => !lateViewTask.IsCompleted && harness.CacheSession.Cache.Counters.AdmissionWaits >= 2, 5000));

                Assert.True(pub2.Run(harness.PositionedFile).Succeeded);

                ViewResult lateRes = await lateViewTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(lateRes.Succeeded);
                using ReadView lateView = lateRes.View!;
                using (PagePin pin = lateView.Pin(5).Pin!)
                {
                    Assert.Equal((byte)0xBB, pin.Bytes[0]);
                }
                lease1.ReleaseTrackedView(lateView);
            }

            // --- T-LOCK-22: Target resolved BEFORE Freeze() without native-read permit -> parked & adopted by Preserve(), no deadlock! ---
            {
                byte[] replacementPage10 = new byte[PageSize];
                replacementPage10.AsSpan().Fill(0xDD);
                using PrivateOverlay ov22 = harness.CacheSession.Cache.CreateOverlay(new LockerId(22));
                Assert.True(ov22.Edit(10, new WholePage(replacementPage10)).Succeeded);
                PublicationStart pub22Start = harness.CacheSession.Cache.BeginPublication(ov22);
                Assert.True(pub22Start.Succeeded);
                using PublicationAttempt pub22 = pub22Start.Attempt!;
                Assert.True(pub22.ClaimAdmission().Succeeded);
                Assert.True(pub22.SelectAndReserve().Succeeded);
                Assert.True(pub22.Prepare().Succeeded);

                // Resolve ImageId BEFORE Freeze(), before acquiring a native-read permit!
                ImageId pendingTarget10 = harness.CacheSession.Cache.CurrentImage(10);
                long parkedBefore = harness.CacheSession.Cache.Counters.ParkedTargets;
                Assert.True(pub22.Freeze().Succeeded);

                PinResult parkedPin = default;
                Task pendingReader = Task.Run(() => parkedPin = harness.CacheSession.Pin(pendingTarget10));
                Assert.True(SpinWait.SpinUntil(() => harness.CacheSession.Cache.Counters.ParkedTargets > parkedBefore, 5000));
                Assert.False(pendingReader.IsCompleted);

                // Drain -> Preserve adopts pending target and unblocks reader with preserved old bytes!
                Assert.True(pub22.Drain().Succeeded);
                Assert.True(pub22.Preserve().Succeeded);
                await pendingReader.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(parkedPin.Succeeded);
                Assert.Equal((byte)10, parkedPin.Pin!.Bytes[0]);

                Assert.True(pub22.Detach().Succeeded);
                Assert.True(pub22.Write(harness.PositionedFile).Succeeded);
                Assert.True(pub22.Publish().Succeeded);
                parkedPin.Pin.Dispose();

                using PagePin post22 = harness.CacheSession.Pin(10).Pin!;
                Assert.Equal((byte)0xDD, post22.Bytes[0]);
            }

            // --- T-LOCK-23: (a) Without spill, last old resident frame CANNOT be evicted during preservation handoff; ---
            // ---            (b) With spill, old frame evicted ONLY after spill backing succeeds and reloads via SpillLoads! ---
            {
                // (a) No-spill 3-frame cache: Prepare() releases writer input pin leaving old frame unpinned,
                //     yet attempting to evict it with Pin(1) returns NoFrame and keeps old frame resident!
                using InMemoryBrowserBackend noSpillBackend = new("tlock23-nospill", CreateSyntheticPages(24), modeRequested: "readwrite");
                EntryBinding noSpillBind = new("opfs-view:1/work/tlock23-a.accdb", "work/tlock23-a.accdb", 8, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.CooperatingReaderFallback, handleModeRequested: "readwrite", handleModeEffective: "readwrite");
                BrowserFileSession noSpillSess = new(8, noSpillBind, BrowserFaultProfile.ConservativeConstructedModel("W-10.T23A"), 24UL * PageSize);
                using BrowserPositionedFile noSpillFile = BrowserPositionedFile.CreateDirect(noSpillSess, noSpillBackend);
                using BrowserReadCacheSession noSpillCache = new(noSpillFile, PageSize, frameCount: 3);
                using ReadView v23a = noSpillCache.RegisterView().View!;
                using PrivateOverlay ov23a = noSpillCache.Cache.CreateOverlay(new LockerId(231));
                Assert.True(ov23a.Edit(17, new BytePatch(0, [0xE1])).Succeeded);
                ImageId old17a = noSpillCache.Cache.CurrentImage(17);
                using (PublicationAttempt pub23a = noSpillCache.Cache.BeginPublication(ov23a).Attempt!)
                {
                    Assert.True(pub23a.ClaimAdmission().Succeeded);
                    Assert.True(pub23a.SelectAndReserve().Succeeded);
                    Assert.True(pub23a.Prepare().Succeeded);
                    Assert.Equal(PinFailureKind.NoFrame, noSpillCache.Pin(1).Failure);
                    Assert.True(noSpillCache.Cache.IsResident(old17a));
                    Assert.True(pub23a.Run(noSpillFile).Succeeded);
                }
                using (PagePin pOld17a = v23a.Pin(17).Pin!)
                {
                    Assert.Equal((byte)17, pOld17a.Bytes[0]);
                }
                Assert.Empty(noSpillCache.Cache.CheckConservation().Violations);

                // (b) Spill-backed 3-frame cache: spill old frame to PositionedSpillStore first, THEN evict it,
                //     complete publication, and verify reload from spill (Counters.SpillLoads == 1)!
                using InMemoryBrowserBackend spDataBackend = new("tlock23-spill-data", CreateSyntheticPages(24), modeRequested: "readwrite");
                EntryBinding spDataBind = new("opfs-view:1/work/tlock23-b.accdb", "work/tlock23-b.accdb", 9, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.CooperatingReaderFallback, handleModeRequested: "readwrite", handleModeEffective: "readwrite");
                BrowserFileSession spDataSess = new(9, spDataBind, BrowserFaultProfile.ConservativeConstructedModel("W-10.T23B"), 24UL * PageSize);
                using BrowserPositionedFile spDataFile = BrowserPositionedFile.CreateDirect(spDataSess, spDataBackend);
                using BrowserReadCacheSession spCache = new(spDataFile, PageSize, frameCount: 3, spill: spill);
                using ReadView v23b = spCache.RegisterView().View!;
                using PrivateOverlay ov23b = spCache.Cache.CreateOverlay(new LockerId(232));
                Assert.True(ov23b.Edit(17, new BytePatch(0, [0xE2])).Succeeded);
                ImageId old17b = spCache.Cache.CurrentImage(17);
                using (PublicationAttempt pub23b = spCache.Cache.BeginPublication(ov23b).Attempt!)
                {
                    Assert.True(pub23b.ClaimAdmission().Succeeded);
                    Assert.True(pub23b.SelectAndReserve().Succeeded);
                    Assert.True(pub23b.Prepare().Succeeded);
                    Assert.True(spCache.Cache.Spill(old17b).Succeeded);
                    PagePin evictor = spCache.Pin(1).Pin!;
                    Assert.False(spCache.Cache.IsResident(old17b));
                    Assert.True(spCache.Cache.IsSpilled(old17b));
                    Assert.True(pub23b.Run(spDataFile).Succeeded);
                    evictor.Dispose();
                }
                using (PagePin reloadedFromSpill = v23b.Pin(17).Pin!)
                {
                    Assert.Equal((byte)17, reloadedFromSpill.Bytes[0]);
                }
                Assert.Equal(1, spCache.Cache.Counters.SpillLoads);
                Assert.Empty(spCache.Cache.CheckConservation().Violations);
            }

            // --- T-LOCK-24: Preservation read fails in PublicationStep.Preserving BEFORE any native write -> ---
            // ---            unchanged public state, no partial detachment, and subsequent clean publication works! ---
            ViewResult failPresViewRes = lease2.TryRegisterView();
            Assert.True(failPresViewRes.Succeeded);
            ReadView failPresView = failPresViewRes.View!;

            byte[] wholePage19 = new byte[PageSize];
            wholePage19.AsSpan().Fill(0xEE);
            using PrivateOverlay ov4 = harness.CacheSession.Cache.CreateOverlay(new LockerId(4));
            Assert.True(ov4.Edit(19, new WholePage(wholePage19)).Succeeded);

            // Inject read failure on unread page 19 so Prepare() (WholePage: NeedsBase=false) succeeds and
            // Preserve() fails in PublicationStep.Preserving BEFORE Detach()/Write()!
            harness.Backend.ReadFaultHook = (offset, _) =>
                offset == 19UL * PageSize
                    ? BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, "NotReadableError", "Injected preservation read failure (T-LOCK-24).")
                    : null;

            PublicationStart pub4Start = harness.CacheSession.Cache.BeginPublication(ov4);
            Assert.True(pub4Start.Succeeded);
            using (PublicationAttempt pub4 = pub4Start.Attempt!)
            {
                Assert.True(pub4.ClaimAdmission().Succeeded);
                Assert.True(pub4.SelectAndReserve().Succeeded);
                Assert.True(pub4.Prepare().Succeeded);
                Assert.True(pub4.Freeze().Succeeded);
                Assert.True(pub4.Drain().Succeeded);
                PublicationOutcome failedPreserve = pub4.Preserve();
                Assert.False(failedPreserve.Succeeded);
                Assert.Equal(PublicationStep.Abandoned, pub4.Step);
            }

            // Clear fault hook and verify native backing & reader view are completely unchanged (0x13 = 19),
            // AND verify a subsequent clean publication succeeds cleanly (no stuck admission hold or partial detachment)!
            harness.Backend.ReadFaultHook = null;
            Assert.Equal((byte)19, harness.Backend.SnapshotBytes()[19 * PageSize]);
            using (PagePin unchanged19 = failPresView.Pin(19).Pin!)
            {
                Assert.Equal((byte)19, unchanged19.Bytes[0]);
            }

            using PrivateOverlay ov4Retry = harness.CacheSession.Cache.CreateOverlay(new LockerId(5));
            Assert.True(ov4Retry.Edit(19, new WholePage(wholePage19)).Succeeded);
            using (PublicationAttempt pub4Retry = harness.CacheSession.Cache.BeginPublication(ov4Retry).Attempt!)
            {
                Assert.True(pub4Retry.Run(harness.PositionedFile).Succeeded);
            }
            using (PagePin old19StillPreserved = failPresView.Pin(19).Pin!)
            {
                Assert.Equal((byte)19, old19StillPreserved.Bytes[0]);
            }
            using (PagePin new19Published = harness.CacheSession.Pin(19).Pin!)
            {
                Assert.Equal((byte)0xEE, new19Published.Bytes[0]);
            }
            lease2.ReleaseTrackedView(failPresView);
        }
        finally
        {
            lease1.Dispose();
            lease2.Dispose();
        }

        // II-14 §9: After lease release, TryRegisterView is refused and cache conservation is clean!
        ViewResult afterRelease = lease1.TryRegisterView();
        Assert.False(afterRelease.Succeeded);
        Assert.Equal(ViewFailureKind.SessionClosed, afterRelease.Failure);
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Empty(harness.CacheSession.Cache.CheckConservation().Violations);
    }

    [Theory]
    [InlineData(false, "BrowserRead.BrokerCohortAbandoned")]
    [InlineData(true, "BrowserRead.BrokerLossReturnError")]
    public void WASM_BROKER_LOSS_T_PLAT_13_DeterministicPropagationAcrossCooperatingReaders_ReleasesLocks_AndRecovers(
        bool useQualifiedReturnError,
        string expectedFailureCode)
    {
        // W-10/browser-readers-only (mdjx), R-WASM-1: WASM-BROKER-LOSS, II-14 §8, T-PLAT-13.
        byte[] richBytes = LoadFrozenFixtureBytes(RichAccdb);
        BrowserMount mount = new("opfs-broker", "https://calcdb.local", "/opfs", mountIncarnation: 1);
        mount.AdmitEntry("work/rich.accdb", BrowserAccessRights.ReadOnly);
        string canonicalKey = mount.ResolvePath("work/rich.accdb").CanonicalEntryKey!;

        BrowserMemoryBudget budget = new(new BrowserMemoryLimits
        {
            MaxLinearBytes = 8 * 1024 * 1024,
            MaxHostBytes = 2 * 1024 * 1024,
            MaxJointBytes = 10 * 1024 * 1024,
            PageSize = PageSize,
        });
        using BrokerFixtureHarness broker1 = CreateBrokerSession(
            richBytes,
            canonicalKey,
            "work/rich.accdb",
            incarnation: 1,
            sessionNonce: 5001,
            sessionGeneration: 1,
            supportsReturnError: useQualifiedReturnError,
            budget: budget);

        using CooperatingBrowserRouteProvider routeProvider = new(mount);
        routeProvider.RegisterCanonicalSession("work/rich.accdb", broker1.CacheSession, snapshotGenerationTag: 1);

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-broker");
        using CooperatingBrowserReaderAdmissionPolicy policy = new(
            lockCoord,
            broker1.FileSession.FaultProfile,
            new CooperatingBrowserReaderPolicyOptions
            {
                SnapshotGenerationTagProvider = routeProvider.GetSnapshotGenerationTag,
            });
        policy.AttachSupervisor(canonicalKey, broker1.Supervisor);

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(route: StorageRouteKind.BrokerOwnedHandle),
            routeProvider,
            readerAdmissionPolicy: policy).Value!;

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;

        // 1. Open TWO cooperating readers sharing the broker-backed BrowserReadCacheSession + open live Recordsets/cursors!
        PortableObjectHandle db1Handle = OpenReadOnlyViaDispatch(runtime, engine, caller, "work/rich.accdb");
        PortableObjectHandle db2Handle = OpenReadOnlyViaDispatch(runtime, engine, caller, "work/rich.accdb");
        PortableDaoDatabase db1 = runtime.ResolveHandle<PortableDaoDatabase>(db1Handle, caller).Value!;
        PortableDaoDatabase db2 = runtime.ResolveHandle<PortableDaoDatabase>(db2Handle, caller).Value!;

        PortableDaoRecordset rs1 = db1.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenTable).Value!;
        PortableDaoRecordset rs2 = db2.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
        BrowserTableCursor directCursor1 = db1.Reader.TryOpenTableCursor("Typed", ignoreCase: true).Cursor!;
        BrowserPopulationCursor directCursor2 = db2.Reader.TryOpenPopulationCursor("Typed", BrowserPopulationCursorMode.Dynaset, ignoreCase: true).Cursor!;

        // Warm first row on both readers before broker loss!
        Assert.True(directCursor1.MoveFirst().Succeeded);
        Assert.True(directCursor2.MoveFirst().Succeeded);
        using (PortableDispatchInvokeResult m1 = runtime.InvokeDispatchByName(rs1.Handle, caller, "MoveFirst", PortableInvokeKind.Method))
        {
            Assert.True(m1.Succeeded);
        }
        using (PortableDispatchInvokeResult m2 = runtime.InvokeDispatchByName(rs2.Handle, caller, "MoveFirst", PortableInvokeKind.Method))
        {
            Assert.True(m2.Succeeded);
        }

        // Retain a live Field handle AND a live _NewEnum enumerator before broker loss to verify neither guesses DAO 3420!
        PortableObjectHandle fieldsHandle = runtime.TryGetHandleFromVariant(
            runtime.InvokeDispatchByName(rs1.Handle, caller, "Fields", PortableInvokeKind.PropertyGet).ReturnValue!,
            caller).Value;
        using OwnedVariant idx0 = OwnedVariant.FromInt32(0);
        PortableObjectHandle field0Handle = runtime.TryGetHandleFromVariant(
            runtime.InvokeDispatchByName(fieldsHandle, caller, "Item", PortableInvokeKind.PropertyGet,
                PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idx0)])).ReturnValue!,
            caller).Value;
        using PortableDispatchInvokeResult enumInvoke = runtime.InvokeDispatch(
            fieldsHandle, caller, PortableDaoTypeCatalog.DispIdCollectionNewEnum, PortableInvokeKind.Method);
        Assert.True(enumInvoke.Succeeded, enumInvoke.Failure?.Message);
        PortableDaoEnumeratorObject fieldsEnum = runtime.ResolveHandleFromVariant<PortableDaoEnumeratorObject>(
            enumInvoke.ReturnValue!, caller).Value!;
        PortableObjectHandle fieldsEnumHandle = fieldsEnum.Handle;

        // Exercise BrowserCursorSession.RegisterView while live (F9).
        using (ReadView liveCursorView = db1.Reader.Cursors.RegisterView().View!)
        {
            Assert.NotNull(liveCursorView);
        }

        Assert.Equal(2, policy.ActiveReaderCount(canonicalKey));
        Assert.Equal(2, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(1, runtime.FileRoutes.ActiveCount);

        // 2. Simulate unexpected broker/worker loss (browser-level kill with no script error event; T-PLAT-13)!
        HostInvocationRecord outerInvocation = broker1.Supervisor.BeginHostInvocation("CooperatingReaderScan");
        ResidualOwnerTransferProof? proof = useQualifiedReturnError
            ? new ResidualOwnerTransferProof(true, true, true, true, true)
            : null;
        SupervisorFailureRecord failureRecord = broker1.Supervisor.DeclareFailure(
            FailureObservationKind.TerminateDecision,
            "Simulated storage broker worker kill mid-read (WASM-BROKER-LOSS, T-PLAT-13).",
            requestedExit: useQualifiedReturnError ? BrowserFailureExitKind.ReturnError : BrowserFailureExitKind.EndSession,
            transferProof: proof);

        Assert.Equal(HostResultGateState.ClosedByFailure, outerInvocation.GateState);
        Assert.False(failureRecord.ProvesWorkerDeath);
        Assert.False(failureRecord.ProvesIoSettled);
        Assert.False(failureRecord.ProvesRollback);

        // 3. Verify EVERY active cooperating reader, recordset, and cursor transitioned deterministically to faulted/terminated!
        Assert.True(db1.IsFaulted);
        Assert.True(db1.IsClosed);
        Assert.True(db2.IsFaulted);
        Assert.True(db2.IsClosed);
        Assert.True(rs1.IsFaulted);
        Assert.True(rs1.IsClosed);
        Assert.True(rs2.IsFaulted);
        Assert.True(rs2.IsClosed);
        Assert.True(directCursor1.IsFaulted);
        Assert.True(directCursor1.IsClosed);
        Assert.True(directCursor2.IsFaulted);
        Assert.True(directCursor2.IsClosed);

        // 4. Web Locks, FileRoutes, and QueryState memory reservations MUST be cleanly drained (zero wedging)!
        Assert.Equal(0, policy.ActiveReaderCount(canonicalKey));
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Equal(0, budget.Snapshot().QueryStateBytes);
        Assert.Equal(0, budget.Snapshot().OwnedValuesBytes);
        Assert.Empty(broker1.CacheSession.Cache.CheckConservation().Violations);

        // 5. Subsequent reads on faulted databases, recordsets, retained fields, and cursors refuse cleanly by name!
        using (PortableDispatchInvokeResult postDb1 = runtime.InvokeDispatchByName(db1Handle, caller, "Name", PortableInvokeKind.PropertyGet))
        {
            Assert.False(postDb1.Succeeded);
            Assert.Equal(expectedFailureCode, postDb1.Failure!.Code);
            Assert.Null(PortableDaoErrorBridge.ExtractDaoErrorNumber(postDb1.Failure.HResult)); // Never invents a guessed ACE error number!
        }
        using (PortableDispatchInvokeResult postRs1 = runtime.InvokeDispatchByName(rs1.Handle, caller, "MoveNext", PortableInvokeKind.Method))
        {
            Assert.False(postRs1.Succeeded);
            Assert.Equal(expectedFailureCode, postRs1.Failure!.Code);
        }
        using (PortableDispatchInvokeResult postRs2 = runtime.InvokeDispatchByName(rs2.Handle, caller, "MoveNext", PortableInvokeKind.Method))
        {
            Assert.False(postRs2.Succeeded);
            Assert.Equal(expectedFailureCode, postRs2.Failure!.Code);
        }
        using (PortableDispatchInvokeResult postField = runtime.InvokeDispatchByName(field0Handle, caller, "Value", PortableInvokeKind.PropertyGet))
        {
            Assert.False(postField.Succeeded);
            Assert.Equal(expectedFailureCode, postField.Failure!.Code);
        }

        BrowserMoveResult postCur1 = directCursor1.MoveNext();
        Assert.False(postCur1.Succeeded);
        Assert.Equal(expectedFailureCode, postCur1.Failure!.Code);

        BrowserMoveResult postCur2 = directCursor2.MoveNext();
        Assert.False(postCur2.Succeeded);
        Assert.Equal(expectedFailureCode, postCur2.Failure!.Code);

        // F4 & F5 & F9: BrowserDatabaseReader.TryOpenTableCursor, BrowserCursorSession.RegisterView, and live _NewEnum
        // enumerators MUST all surface the named broker-loss failure (never DAO 3420 or generic SessionClosed)!
        BrowserTableCursorOpenResult postDbReaderOpen = db1.Reader.TryOpenTableCursor("Typed", ignoreCase: true);
        Assert.False(postDbReaderOpen.Succeeded);
        Assert.Equal(expectedFailureCode, postDbReaderOpen.Failure!.Code);

        ViewResult postCursorView = db1.Reader.Cursors.RegisterView();
        Assert.False(postCursorView.Succeeded);
        Assert.Contains(expectedFailureCode, postCursorView.Detail);

        using (PortableEnumNextResult enumNextAfterLoss = fieldsEnum.Next(1))
        {
            Assert.False(enumNextAfterLoss.Succeeded);
            Assert.Equal(expectedFailureCode, enumNextAfterLoss.Failure!.Code);
            Assert.Null(PortableDaoErrorBridge.ExtractDaoErrorNumber(enumNextAfterLoss.HResult));
        }
        Assert.Equal(PortableHResults.E_FAIL, fieldsEnum.Skip(1));
        Assert.Equal(PortableHResults.E_FAIL, fieldsEnum.Reset());
        PortableServiceResult<PortableDaoEnumeratorObject> enumCloneAfterLoss = fieldsEnum.Clone();
        Assert.False(enumCloneAfterLoss.Succeeded);
        Assert.Equal(expectedFailureCode, enumCloneAfterLoss.Failure!.Code);

        // Close remains idempotent for cleanup after broker loss.
        using (PortableDispatchInvokeResult idempotentClose = runtime.InvokeDispatchByName(db1Handle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(idempotentClose.Succeeded);
        }

        // 6. Opening against the DEAD supervisor cohort MUST be refused cleanly with exact BrowserBrokerLoss.CohortFailed (F5)!
        using (PortableDispatchInvokeResult deadCohortOpen = TryOpenReadOnlyViaDispatch(runtime, engine, caller, "work/rich.accdb"))
        {
            Assert.False(deadCohortOpen.Succeeded);
            Assert.Equal("BrowserBrokerLoss.CohortFailed", deadCohortOpen.Failure!.Code);
        }

        // 7. Clean recovery on a FRESH broker cohort (fresh nonce + mailbox + supervisor + cache) succeeds without wedging!
        using BrokerFixtureHarness broker2 = CreateBrokerSession(
            richBytes,
            canonicalKey,
            "work/rich.accdb",
            incarnation: 1,
            sessionNonce: 6002,
            sessionGeneration: 2,
            supportsReturnError: useQualifiedReturnError);

        routeProvider.ReplaceCanonicalSession("work/rich.accdb", broker2.CacheSession, newSnapshotGenerationTag: 2);
        policy.AttachSupervisor(canonicalKey, broker2.Supervisor);

        // A host writer can acquire Exclusive cleanly first, then release it, then new cooperating readers open & read!
        CooperatingLockGrantResult recoveryWriter = policy.TryAcquireHostMutator(canonicalKey, "post-recovery-writer");
        Assert.True(recoveryWriter.Granted);
        recoveryWriter.Grant!.Release();

        PortableObjectHandle recoveredDbHandle = OpenReadOnlyViaDispatch(runtime, engine, caller, "work/rich.accdb");
        PortableDaoDatabase recoveredDb = runtime.ResolveHandle<PortableDaoDatabase>(recoveredDbHandle, caller).Value!;
        using (BrowserTableCursor recCur = recoveredDb.Reader.TryOpenTableCursor("Typed", ignoreCase: true).Cursor!)
        {
            Assert.True(recCur.MoveFirst().Succeeded);
            Assert.False(recCur.Eof);
        }

        using (PortableDispatchInvokeResult closeRec = runtime.InvokeDispatchByName(recoveredDbHandle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(closeRec.Succeeded);
        }

        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Empty(broker2.CacheSession.Cache.CheckConservation().Violations);

        // Release all handles cleanly.
        directCursor1.Dispose();
        directCursor2.Dispose();
        Assert.True(runtime.ReleaseHandle(fieldsEnumHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(field0Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(fieldsHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(rs1.Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(rs2.Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db1Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db2Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(recoveredDbHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engine, caller).Succeeded);
        Assert.Equal(0, runtime.Handles.LiveHandleCount);
    }

    [Fact]
    public void WASM_BROKER_LOSS_IncompleteReturnErrorProof_DowngradesToEndSession_AndMidReadThrowsCohortAbandoned()
    {
        // W-10/browser-readers-only (mdjx), II-14 §8, T-PLAT-13: incomplete ReturnError proof downgrades to EndSession;
        // mid-read storage kill throws BrowserCohortAbandonedException while faulting sibling cooperating readers cleanly.
        byte[] bigBytes = LoadFrozenFixtureBytes(BigAccdb);
        BrowserMount mount = new("opfs-mid", "https://calcdb.local", "/opfs", mountIncarnation: 1);
        mount.AdmitEntry("work/big.accdb", BrowserAccessRights.ReadOnly);
        string canonicalKey = mount.ResolvePath("work/big.accdb").CanonicalEntryKey!;

        using BrokerFixtureHarness broker = CreateBrokerSession(
            bigBytes,
            canonicalKey,
            "work/big.accdb",
            incarnation: 1,
            sessionNonce: 7001,
            supportsReturnError: true,
            frameCount: 8);

        using CooperatingBrowserRouteProvider routeProvider = new(mount);
        routeProvider.RegisterCanonicalSession("work/big.accdb", broker.CacheSession, snapshotGenerationTag: 1);

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-mid");
        using CooperatingBrowserReaderAdmissionPolicy policy = new(lockCoord, broker.FileSession.FaultProfile);
        policy.AttachSupervisor(canonicalKey, broker.Supervisor);

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(route: StorageRouteKind.BrokerOwnedHandle),
            routeProvider,
            readerAdmissionPolicy: policy).Value!;

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;

        PortableObjectHandle db1Handle = OpenReadOnlyViaDispatch(runtime, engine, caller, "work/big.accdb");
        PortableObjectHandle db2Handle = OpenReadOnlyViaDispatch(runtime, engine, caller, "work/big.accdb");
        PortableDaoDatabase db1 = runtime.ResolveHandle<PortableDaoDatabase>(db1Handle, caller).Value!;
        PortableDaoDatabase db2 = runtime.ResolveHandle<PortableDaoDatabase>(db2Handle, caller).Value!;

        // Inject broker kill mid-read on a cold page load!
        broker.Broker.OnAfterClaimForTest = claimed =>
        {
            if (claimed.Operation == BrowserMailboxOp.Read)
            {
                broker.Broker.KillCut = BrokerKillCut.AfterPrimitiveBeforePublishDone;
                _ = Task.Run(() =>
                {
                    SpinWait.SpinUntil(() => broker.Broker.IsKilled, 2000);
                    // Incomplete transfer proof (PublicErrorBoundaryDemonstrated = false) MUST downgrade ReturnError -> EndSession!
                    ResidualOwnerTransferProof incompleteProof = new(
                        HasSurvivingResidualOwner: true,
                        AllLiveOwnersTransferred: true,
                        AffectedBindingsRevoked: true,
                        SafeCleanupDemonstrated: true,
                        PublicErrorBoundaryDemonstrated: false);
                    broker.Supervisor.DeclareFailure(
                        FailureObservationKind.WorkerError,
                        "Broker killed with no error event during cold page load (T-PLAT-13).",
                        requestedExit: BrowserFailureExitKind.ReturnError,
                        transferProof: incompleteProof);
                });
            }
        };

        // Cold page load triggers mid-read broker kill -> EndSession throws BrowserCohortAbandonedException!
        Assert.Throws<BrowserCohortAbandonedException>(() => broker.CacheSession.Pin(15));

        Assert.True(broker.Supervisor.FailureRecord!.RequestedReturnErrorDowngradedToEndSession);
        Assert.Equal(BrowserFailureExitKind.EndSession, broker.Supervisor.FailureRecord.SelectedExit);

        // Both cooperating readers transitioned to faulted/terminated and released Web Locks + FileRoutes!
        Assert.True(db1.IsFaulted);
        Assert.True(db2.IsFaulted);
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Empty(broker.CacheSession.Cache.CheckConservation().Violations);

        using (PortableDispatchInvokeResult postDb2 = runtime.InvokeDispatchByName(db2Handle, caller, "Name", PortableInvokeKind.PropertyGet))
        {
            Assert.False(postDb2.Succeeded);
            Assert.Equal("BrowserRead.BrokerCohortAbandoned", postDb2.Failure!.Code);
        }

        Assert.True(runtime.ReleaseHandle(db1Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db2Handle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engine, caller).Succeeded);
        Assert.Equal(0, runtime.Handles.LiveHandleCount);
    }

    [Fact]
    public void WASM_BROKER_LOSS_ThrowingObserverOrCallback_DoesNotWedgeSiblingWebLocksOrSkipTerminationHooks()
    {
        // W-10/browser-readers-only (mdjx), Gate 4 F6: exception isolation during broker-loss propagation.
        byte[] richBytes = LoadFrozenFixtureBytes(RichAccdb);
        string canonicalKey = "opfs-iso:1/work/rich.accdb";
        using BrokerFixtureHarness broker = CreateBrokerSession(richBytes, canonicalKey, "work/rich.accdb", sessionNonce: 8001);

        CooperatingWebLockCoordinator lockCoord = new("partition:origin-iso");
        using CooperatingBrowserReaderAdmissionPolicy policy = new(lockCoord, broker.FileSession.FaultProfile);
        policy.AttachSupervisor(canonicalKey, broker.Supervisor);

        bool callerTermCalled = false;
        bool brokerTermCalled = false;
        broker.Supervisor.OnRequestCallerTermination = () => callerTermCalled = true;
        broker.Supervisor.OnRequestBrokerTermination = () => brokerTermCalled = true;

        ActiveDeploymentBinding binding = CreateBrowserBinding(route: StorageRouteKind.BrokerOwnedHandle);
        BrowserOpenRouteRequest req = new("work/rich.accdb", ReadOnly: true, Exclusive: false, "", binding, binding.CallDomain);
        CooperatingBrowserReaderLease lease1 = (CooperatingBrowserReaderLease)policy.TryAcquireReader(canonicalKey, req, broker.CacheSession).Lease!;
        CooperatingBrowserReaderLease lease2 = (CooperatingBrowserReaderLease)policy.TryAcquireReader(canonicalKey, req, broker.CacheSession).Lease!;

        bool lease2Notified = false;
        using IDisposable sub1 = lease1.RegisterBrokerLossCallback(_ => throw new InvalidOperationException("Simulated reader-1 fault callback failure."));
        using IDisposable sub2 = lease2.RegisterBrokerLossCallback(_ => lease2Notified = true);

        Assert.Equal(2, lockCoord.ActiveSharedCount(canonicalKey));
        AggregateException agg = Assert.Throws<AggregateException>(() =>
            broker.Supervisor.DeclareFailure(FailureObservationKind.WorkerError, "Broker loss with throwing reader callback."));
        Assert.NotEmpty(agg.InnerExceptions);

        // Sibling reader 2 MUST still be faulted, ALL Web Locks MUST be released, and BOTH termination hooks MUST have run!
        Assert.True(lease1.IsFaulted);
        Assert.True(lease2.IsFaulted);
        Assert.True(lease2Notified);
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.True(callerTermCalled);
        Assert.True(brokerTermCalled);
    }

    private static List<int> ReadNativeColumnIds(byte[] imageBytes, string tableName, string columnName)
    {
        using MemoryDatabaseFile memFile = new([.. imageBytes], PageSize);
        PageCache cache = new(new FilePageSource(memFile, PageSize, memFile.PageCount, (ulong)imageBytes.Length), memFile.Incarnation, PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, memFile.PageCount, out _)!;
        CatalogEntry entry = cat.LocalTables(D).First(t => string.Equals(t.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin?.Bytes.ToArray();
        }, D, 64, out _)!;
        TableDefinition table = TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
        ColumnDescriptor col = table.Columns.First(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));
        using TableCursor cur = TableCursor.Open(cache, D, table, memFile.PageCount, (ulong)entry.Id, out _)!;
        List<int> ids = [];
        for (; !cur.Eof; cur.MoveNext())
        {
            FieldResult fr = cur.Read(col);
            Assert.True(fr.Succeeded);
            ids.Add((int)fr.Value.Integer);
        }
        cache.Close();
        return ids;
    }
}
