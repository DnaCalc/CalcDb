using System.Buffers.Binary;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Catalog.Browser;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Browser;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Acceptance and parity tests for <c>W-04/browser-reader-cursor</c> (<c>II-16 §24</c>, <c>II-14</c>, <c>II-04</c>,
/// <c>II-06</c>, <c>II-07</c>):
/// covers <c>T-FMT-02..14/23</c>, <c>T-CAT-01..08/11/13/14</c>, <c>T-ISAM-01..05/08..12/17/18/43</c>, and
/// <c>T-PLAT-01/04/15/16</c> over real retained ACCDB and Jet 4 MDB fixtures across <c>DirectPreparedHandle</c>,
/// <c>PrestagedDirectOnly</c>, <c>BrokerOwnedHandle</c>, and <c>CooperatingReaderFallback</c> routes against native
/// <see cref="FilePageSource"/>. Explicitly verifies <see cref="BrowserVerificationOrigin.ConstructedModel"/>
/// (<c>IsObservedBrowserRuntime = false</c>) provenance.
/// </summary>
public sealed class BrowserReaderCursorTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    // Retained oracle fixtures from evidence/artifacts (probes/fixtures.json).
    private const string T1Accdb = "486e67a3af61f4fedf267d3345b50d0b3dc6e10db7dea76bc93a2aad8fc57b32";         // R-ORACLE-1
    private const string RichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";       // r-dao-1b-rich.accdb
    private const string RichMdb = "c0c012762114c7d6a0ab6369e1ffac46cea8718f22c86152dce1f8ba3c3a7c75";         // r-dao-1b-rich-mdb.mdb
    private const string BigAccdb = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";        // 2048 rows, PK + bookmarks
    private const string NavAccdb = "49288e9c099e3b28218a88a1c5a28a0053476f2e6d078898dd091510bc93be7d";        // PK_C / IX_AA Seek
    private const string PagesAccdb = "640b1893caaa6a8450731932e84ffa0e2a8be91a00a0be188bae767d7a31db34";      // r-cursor-1-pages.accdb (empty pages)
    private const string QueriesAccdb = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";    // r-cat-1-accdb-queries (28 QueryDefs)
    private const string LvalAccdb = "52e5b58aebdf37d88325330a998618b814cb6faa1b3e7dcc57affca4a07b740c";       // r-q43-lval-accdb.accdb
    private const string LvalMdb = "4e2bc707070cff64d5e7fd2a35a90a08be178a398dcaf68bd5089af3e5017bf5";         // r-q43-lval-mdb.mdb

    public enum TestBrowserRoute
    {
        DirectPreparedHandle,
        PrestagedDirectOnly,
        BrokerOwnedHandle,
        CooperatingReaderFallback,
    }

    private sealed class BrowserTestRig : IDisposable
    {
        public required BrowserReadCacheSession CacheSession { get; init; }
        public required BrowserFileSession FileSession { get; init; }
        public required BrowserPositionedFile PositionedFile { get; init; }
        public InMemoryBrowserBackend? RawBackend { get; init; }
        public CooperatingReaderHandleBackend? CooperatingBackend { get; init; }
        public CooperatingLockGrant? CooperatingGrant { get; init; }
        public RetainedReaderSource? CooperatingSource { get; init; }
        public BrowserMailbox? BrokerMailbox { get; init; }
        public BrowserLifecycleSupervisor? Supervisor { get; init; }
        public BrowserMemoryBudget? MemoryBudget { get; init; }
        public VersionedLinearMemoryBuffer? LinearMemory { get; init; }
        public Action? ExtraDispose { get; init; }

        public int BackendReadCalls =>
            RawBackend?.ReadCalls ?? (int)(CooperatingBackend?.ArrayBufferAllocationCount ?? 0);

        public void Dispose()
        {
            CacheSession.Dispose();
            PositionedFile.Dispose();
            CooperatingBackend?.Dispose();
            CooperatingGrant?.Release();
            RawBackend?.Dispose();
            ExtraDispose?.Invoke();
        }
    }

    private static BrowserTestRig CreateBrowserRig(
        byte[] imageBytes,
        TestBrowserRoute route,
        int frameCount = 64,
        BrowserMemoryBudget? memoryBudget = null,
        VersionedLinearMemoryBuffer? linearMemory = null,
        ulong incarnation = 17,
        Func<ulong>? liveIncarnationProvider = null,
        bool useBudgetFactory = false)
    {
        byte[] copy = [.. imageBytes];

        switch (route)
        {
            case TestBrowserRoute.DirectPreparedHandle:
            case TestBrowserRoute.PrestagedDirectOnly:
            {
                bool prestaged = route == TestBrowserRoute.PrestagedDirectOnly;
                BrowserRouteKind routeKind = prestaged ? BrowserRouteKind.PrestagedDirectOnly : BrowserRouteKind.DirectPreparedHandle;
                BrowserAdmissionProfile admission = prestaged ? BrowserAdmissionProfile.PrestagedFallbackNoSab : BrowserAdmissionProfile.ExclusiveDirect;
                BrowserFaultProfile fault = BrowserFaultProfile.ConservativeConstructedModel() with
                {
                    SupportsSharedArrayBuffer = !prestaged,
                };
                InMemoryBrowserBackend raw = new("direct-handle-1", copy, modeRequested: "read-only");
                EntryBinding binding = new(
                    "opfs-main:1/work/db.accdb",
                    "work/db.accdb",
                    incarnation,
                    routeKind,
                    BrowserAccessRights.ReadOnly,
                    admission,
                    handleModeRequested: "read-only",
                    handleModeEffective: "read-only");
                BrowserFileSession fileSession = new(incarnation, binding, fault, (ulong)copy.Length);
                BrowserPositionedFile file = BrowserPositionedFile.CreateDirect(fileSession, raw);
                BrowserReadCacheSession cacheSession = CreateCacheSession(file, frameCount, memoryBudget, linearMemory, brokerMailbox: null, supervisor: null, useBudgetFactory);
                return new BrowserTestRig
                {
                    CacheSession = cacheSession,
                    FileSession = fileSession,
                    PositionedFile = file,
                    RawBackend = raw,
                    MemoryBudget = memoryBudget,
                    LinearMemory = linearMemory,
                };
            }

            case TestBrowserRoute.BrokerOwnedHandle:
            {
                BrowserFaultProfile fault = BrowserFaultProfile.ConservativeConstructedModel() with
                {
                    WaitObservationInterval = TimeSpan.FromMilliseconds(2),
                };
                BrowserMailbox mailbox = new(sessionGeneration: 1, sessionNonce: 7001, arenaCapacity: PageSize);
                BrowserMount mount = new("opfs-main", "https://app.dnacalc.local", "/opfs/root", mountIncarnation: 1);
                mount.AdmitEntry("work/db.accdb", BrowserAccessRights.ReadOnly);
                BrokerHandleTable table = new(sessionNonce: 7001, maxSlots: 16);
                BrowserLifecycleSupervisor supervisor = new("caller-worker-1", "storage-broker-1", mailbox, fault);
                BrowserStorageBroker broker = new(mailbox, mount, table, fault, supervisor: supervisor);
                InMemoryBrowserBackend raw = new("broker-handle-1", copy, modeRequested: "read-only");

                EntryBinding binding = new(
                    "opfs-main:1/work/db.accdb",
                    "work/db.accdb",
                    incarnation,
                    BrowserRouteKind.BrokerOwnedHandle,
                    BrowserAccessRights.ReadOnly,
                    BrowserAdmissionProfile.ExclusiveBroker,
                    handleModeRequested: "read-only",
                    handleModeEffective: "read-only");
                Assert.True(table.TryReserveSlot(1, out BrokerHandleReservation? slotRes, out _));
                BrokerHandle handle = table.BindReservedSlot(slotRes!, binding, raw);

                BrowserFileSession fileSession = new(incarnation, binding, fault, (ulong)copy.Length);
                supervisor.RegisterSession(fileSession);

                BrowserMailboxTransferClient client = new(
                    mailbox,
                    supervisor,
                    sendWakeHint: (sessGen, reqGen) =>
                    {
                        broker.OnBrokerWake(mailbox, sessGen, reqGen);
                        return true;
                    },
                    autoPollSupervisorInCaller: true);

                BrowserPositionedFile file = BrowserPositionedFile.CreateBrokered(fileSession, client, handle, PageSize);
                BrowserReadCacheSession cacheSession = CreateCacheSession(file, frameCount, memoryBudget, linearMemory, mailbox, supervisor, useBudgetFactory);
                return new BrowserTestRig
                {
                    CacheSession = cacheSession,
                    FileSession = fileSession,
                    PositionedFile = file,
                    RawBackend = raw,
                    BrokerMailbox = mailbox,
                    Supervisor = supervisor,
                    MemoryBudget = memoryBudget,
                    LinearMemory = linearMemory,
                };
            }

            case TestBrowserRoute.CooperatingReaderFallback:
            {
                BrowserFaultProfile fault = BrowserFaultProfile.ConservativeConstructedModel() with
                {
                    SupportsCooperatingWebLocks = true,
                };
                RetainedReaderSource readerSource = new(
                    "opfs-main:1/work/db.accdb",
                    incarnation,
                    liveIncarnationProvider ?? (() => incarnation),
                    (offset, dest) =>
                    {
                        if (offset >= (ulong)copy.Length)
                        {
                            return BrowserPrimitiveResult.OkTransfer(0, (ulong)copy.Length);
                        }
                        int available = (int)Math.Min((ulong)dest.Length, (ulong)copy.Length - offset);
                        copy.AsSpan((int)offset, available).CopyTo(dest[..available]);
                        return BrowserPrimitiveResult.OkTransfer((ulong)available, (ulong)copy.Length);
                    });

                CooperatingWebLockCoordinator lockCoord = new("opfs:partition-1");
                CooperatingLockGrantResult lockRes = lockCoord.TryAcquire(
                    "opfs:partition-1",
                    "opfs-main:1/work/db.accdb",
                    ownerId: "reader-ctx-1",
                    CooperatingLockMode.Shared,
                    CooperatingHostOperation.ReaderSession,
                    readerSource: readerSource);
                Assert.True(lockRes.Granted);
                CooperatingLockGrant grant = lockRes.Grant!;

                CooperatingReaderHandleBackend backend = new(
                    "coop-reader-1",
                    grant,
                    readerSource,
                    extentProvider: () => (ulong)copy.Length,
                    liveIncarnationProvider: liveIncarnationProvider);

                EntryBinding binding = new(
                    "opfs-main:1/work/db.accdb",
                    "work/db.accdb",
                    incarnation,
                    BrowserRouteKind.DirectPreparedHandle,
                    BrowserAccessRights.ReadOnly,
                    BrowserAdmissionProfile.CooperatingReaderFallback,
                    handleModeRequested: "read-only",
                    handleModeEffective: "cooperating-file-reader-sync");

                BrowserFileSession fileSession = new(incarnation, binding, fault, (ulong)copy.Length, lease: grant);
                BrowserPositionedFile file = BrowserPositionedFile.CreateDirect(fileSession, backend);
                BrowserReadCacheSession cacheSession = CreateCacheSession(file, frameCount, memoryBudget, linearMemory, brokerMailbox: null, supervisor: null, useBudgetFactory);
                return new BrowserTestRig
                {
                    CacheSession = cacheSession,
                    FileSession = fileSession,
                    PositionedFile = file,
                    CooperatingBackend = backend,
                    CooperatingGrant = grant,
                    CooperatingSource = readerSource,
                    MemoryBudget = memoryBudget,
                    LinearMemory = linearMemory,
                };
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(route), route, null);
        }
    }

    private static BrowserReadCacheSession CreateCacheSession(
        BrowserPositionedFile file,
        int frameCount,
        BrowserMemoryBudget? memoryBudget,
        VersionedLinearMemoryBuffer? linearMemory,
        BrowserMailbox? brokerMailbox,
        BrowserLifecycleSupervisor? supervisor,
        bool useBudgetFactory)
    {
        if (useBudgetFactory && memoryBudget is not null)
        {
            BrowserReadCacheCreationResult created = BrowserReadCacheSession.TryCreateWithBudget(
                file,
                PageSize,
                frameCount,
                memoryBudget,
                linearMemory: linearMemory,
                brokerMailbox: brokerMailbox,
                supervisor: supervisor);
            Assert.True(created.Succeeded, created.Detail);
            return created.Session!;
        }

        return new BrowserReadCacheSession(
            file,
            PageSize,
            frameCount,
            memoryBudget: memoryBudget,
            linearMemory: linearMemory,
            brokerMailbox: brokerMailbox,
            supervisor: supervisor);
    }

    private static (PageCache Cache, ulong PageCount, FileProfile Profile, DatabaseHeader Header, CatalogSnapshot Catalog) OpenNative(
        byte[] bytes,
        bool readProperties = true)
    {
        var file = new MemoryDatabaseFile([.. bytes], PageSize);
        var source = new FilePageSource(file, PageSize, file.PageCount, (ulong)bytes.Length);
        var cache = new PageCache(source, file.Incarnation, PageSize, 64);
        using PagePin p0 = cache.Pin(0).Pin!;
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(p0.Bytes, out FileProfile? profile, D));
        Assert.True(DatabaseHeader.TryDecode(p0.Bytes, D, out DatabaseHeader? header, out _));
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? failure, readProperties: readProperties);
        Assert.True(catalog is not null, failure?.ToString());
        return (cache, file.PageCount, profile!, header!, catalog!);
    }

    private static TableDefinition DecodeNativeTable(PageCache cache, CatalogSnapshot catalog, string tableName)
    {
        CatalogEntry entry = catalog.LocalTables(D).Single(e => e.Name == tableName);
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin?.Bytes.ToArray();
        }, D, 64, out string? vf);
        Assert.True(view is not null, vf);
        TableDefinition? def = TableDefDecoder.Decode(view!, (uint)entry.Id, D, out string? df);
        Assert.True(def is not null, df);
        if (entry.Properties is { Length: > 0 } raw)
        {
            PropertyBlob? blob = PropertyBlob.Read(raw, out _);
            def = ScalarCodecs.BindCalculatedResults(def!, blob, D.Payload);
        }
        return def!;
    }

    private static ActiveDeploymentBinding CreateValidWasmBinding(StorageRouteKind route = StorageRouteKind.DirectPreparedHandle) => new()
    {
        HostBinding = new HostBindingId(1),
        ProgramGeneration = new ProgramGenerationId(1),
        TargetKind = DeploymentTargetKind.Wasm32Browser,
        TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
        MemoryDomain = new MemoryDomainId("wasm-mem-0"),
        CallDomain = new CallDomainId("wasm-funcref-0"),
        Allocators = new AllocatorDomainDescriptor("bstr-wasm", "sa-wasm", "task-wasm", "internal-wasm"),
        RuntimeOwner = new RuntimeOwnerId("calcvba-worker-1"),
        ExecutionProfile = new BrowserExecutionProfile
        {
            CallerWorkerId = "caller-worker-1",
            LifecycleSupervisorId = "window-supervisor",
            StorageBrokerId = route == StorageRouteKind.PrestagedDirectOnly ? null : "storage-broker-1",
            StorageBrokerCanInvokeRuntime = false,
            SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
            IsPrestagedOnly = route == StorageRouteKind.PrestagedDirectOnly,
            DefaultDatabaseRoute = route,
        },
        StorageProfile = new StorageProfileDescriptor
        {
            RouteKind = route,
            ByteTransfers = ByteTransferSemantics.PositionedReadOnly,
            LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
            IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
            Enumeration = route == StorageRouteKind.PrestagedDirectOnly
                ? NamespaceEnumerationSemantics.FixedPrestagedSetOnly
                : NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
            Updates = UpdateMutationSemantics.ReadOnly,
            TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
            ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
            SupportsTruncate = false,
            EvidenceProvenance = "ConstructedModel.II-14.W-04",
        },
        RetainedOwners = ["host-services", "wasm-runtime", "storage-routes"],
    };

    [Fact]
    public void T_PLAT_01_DomainBinding_ValidatesWasm32Ilp32_ExecutionProfile_And_DomainPointerGuard()
    {
        byte[] bytes = NativeFixtures.Read(T1Accdb);
        using BrowserTestRig rig = CreateBrowserRig(bytes, TestBrowserRoute.DirectPreparedHandle);
        ActiveDeploymentBinding validBinding = CreateValidWasmBinding(StorageRouteKind.DirectPreparedHandle);

        // 1. Valid wasm32-ilp32 ActiveDeploymentBinding opens cleanly with honest ConstructedModel provenance.
        BrowserDatabaseOpenResult ok = BrowserDatabaseReader.TryOpen(
            rig.CacheSession,
            new BrowserDatabaseOpenOptions
            {
                DomainOptions = BrowserReaderDomainOptions.ForSession(rig.CacheSession, activeBinding: validBinding),
            });
        Assert.True(ok.Succeeded, ok.Failure?.ToString());
        using (BrowserDatabaseReader reader = ok.Reader!)
        {
            Assert.Equal(BrowserVerificationOrigin.ConstructedModel, reader.VerificationOrigin);
            Assert.False(reader.IsObservedBrowserRuntime);
            Assert.False(reader.Catalog.IsObservedBrowserRuntime);
            Assert.False(reader.Cursors.IsObservedBrowserRuntime);
            Assert.False(reader.SnapshotMetrics().IsObservedBrowserRuntime);
        }

        // 2. Mismatched TargetDeclaration (Windows x64 instead of wasm32-ilp32) is refused.
        BrowserReaderDomainOptions wrongAbi = BrowserReaderDomainOptions.ForSession(rig.CacheSession) with
        {
            TargetDeclaration = TargetDeclarations.WindowsX64,
        };
        BrowserDatabaseOpenResult abiFail = BrowserDatabaseReader.TryOpen(rig.CacheSession, new BrowserDatabaseOpenOptions { DomainOptions = wrongAbi });
        Assert.False(abiFail.Succeeded);
        Assert.Equal(BrowserReaderFailureKind.DomainValidationFailed, abiFail.Failure?.Kind);
        Assert.Equal("BrowserDomain.TargetAbiMismatch", abiFail.Failure?.Code);

        // 3. Unqualified JSPI suspension policy is refused.
        BrowserReaderDomainOptions baseOpts = BrowserReaderDomainOptions.ForSession(rig.CacheSession);
        BrowserReaderDomainOptions jspiOpts = baseOpts with
        {
            ExecutionProfile = baseOpts.ExecutionProfile with { SuspensionPolicy = SuspensionPolicy.JspiUnqualifiedRefused },
        };
        BrowserDatabaseOpenResult jspiFail = BrowserDatabaseReader.TryOpen(rig.CacheSession, new BrowserDatabaseOpenOptions { DomainOptions = jspiOpts });
        Assert.False(jspiFail.Succeeded);
        Assert.Equal(BrowserReaderFailureKind.DomainValidationFailed, jspiFail.Failure?.Kind);
        Assert.Equal("NotModelled.JspiSuspension", jspiFail.Failure?.Code);

        // 4. Broker invoking runtime owner is refused.
        BrowserReaderDomainOptions brokerRuntimeOpts = baseOpts with
        {
            ExecutionProfile = baseOpts.ExecutionProfile with { StorageBrokerCanInvokeRuntime = true },
        };
        BrowserDatabaseOpenResult brokerRuntimeFail = BrowserDatabaseReader.TryOpen(rig.CacheSession, new BrowserDatabaseOpenOptions { DomainOptions = brokerRuntimeOpts });
        Assert.False(brokerRuntimeFail.Succeeded);
        Assert.Equal("ExecutionPolicy.BrokerCannotInvokeRuntime", brokerRuntimeFail.Failure?.Code);

        // 5. Mismatched live route (DirectPreparedHandle session vs BrokerOwnedHandle profile) is refused.
        BrowserReaderDomainOptions routeMismatchOpts = baseOpts with
        {
            ExecutionProfile = baseOpts.ExecutionProfile with { DefaultDatabaseRoute = StorageRouteKind.BrokerOwnedHandle },
            StorageProfile = baseOpts.StorageProfile with { RouteKind = StorageRouteKind.BrokerOwnedHandle },
        };
        BrowserDatabaseOpenResult routeFail = BrowserDatabaseReader.TryOpen(rig.CacheSession, new BrowserDatabaseOpenOptions { DomainOptions = routeMismatchOpts });
        Assert.False(routeFail.Succeeded);
        Assert.Equal("BrowserDomain.SessionRouteMismatch", routeFail.Failure?.Code);

        // 6. Mismatched MemoryDomain in DomainParticipantContext vs ActiveDeploymentBinding is refused by DomainPointerGuard.
        DomainParticipantContext foreignParticipant = DomainParticipantContext.FromBinding(validBinding) with
        {
            MemoryDomain = new MemoryDomainId("wasm-mem-foreign"),
        };
        BrowserDatabaseOpenResult memFail = BrowserDatabaseReader.TryOpen(
            rig.CacheSession,
            new BrowserDatabaseOpenOptions
            {
                DomainOptions = BrowserReaderDomainOptions.ForSession(rig.CacheSession, activeBinding: validBinding, participantContext: foreignParticipant),
            });
        Assert.False(memFail.Succeeded);
        Assert.Equal(BrowserReaderFailureKind.DomainValidationFailed, memFail.Failure?.Kind);
        Assert.Equal("DomainTransfer.MemoryDomainMismatch", memFail.Failure?.Code);

        // 7. Non-Wasm32Browser ActiveDeploymentBinding is refused.
        ActiveDeploymentBinding winBinding = validBinding with { TargetKind = DeploymentTargetKind.WindowsX64 };
        BrowserDatabaseOpenResult targetKindFail = BrowserDatabaseReader.TryOpen(
            rig.CacheSession,
            new BrowserDatabaseOpenOptions
            {
                DomainOptions = BrowserReaderDomainOptions.ForSession(rig.CacheSession, activeBinding: winBinding),
            });
        Assert.False(targetKindFail.Succeeded);
        Assert.Equal("BrowserDomain.DeploymentTargetMismatch", targetKindFail.Failure?.Code);
    }

    [Theory]
    [InlineData(TestBrowserRoute.DirectPreparedHandle)]
    [InlineData(TestBrowserRoute.PrestagedDirectOnly)]
    [InlineData(TestBrowserRoute.BrokerOwnedHandle)]
    [InlineData(TestBrowserRoute.CooperatingReaderFallback)]
    public void T_PLAT_04_LazyPageReads_NeverLoadsWholeFileUpfront_WarmHitsAvoidCrossings(TestBrowserRoute route)
    {
        byte[] bytes = NativeFixtures.Read(BigAccdb);
        int totalPages = bytes.Length / PageSize;
        Assert.True(totalPages > 100, $"Expected multi-hundred-page fixture, got {totalPages} pages.");

        using BrowserTestRig rig = CreateBrowserRig(bytes, route, frameCount: 64);
        BrowserDatabaseOpenResult open = BrowserDatabaseReader.TryOpen(rig.CacheSession);
        Assert.True(open.Succeeded, open.Failure?.ToString());

        using BrowserDatabaseReader reader = open.Reader!;
        Assert.False(reader.IsObservedBrowserRuntime);
        if (route == TestBrowserRoute.PrestagedDirectOnly)
        {
            Assert.False(reader.DomainOptions.ExecutionProfile.IsCompleteRuntimeAcquisition);
        }

        // Open reads ONLY page 0 + MSysObjects pages — never loads the entire file upfront (T-PLAT-04).
        int readsAfterOpen = rig.BackendReadCalls;
        Assert.InRange(readsAfterOpen, 2, 16);
        Assert.True(readsAfterOpen < totalPages / 4, $"Open read {readsAfterOpen}/{totalPages} pages; expected lazy bootstrap.");

        // Open table cursor on Big (2048 rows) + indexed Seek(1500): reads TableDef + B-tree root/leaf + target data page only.
        BrowserTableCursorOpenResult curOpen = reader.TryOpenTableCursor("Big");
        Assert.True(curOpen.Succeeded, curOpen.Failure?.ToString());
        using BrowserTableCursor cursor = curOpen.Cursor!;
        string pkName = cursor.Table.LogicalIndexes.Single(i => i.IndexType == D.IndexDescriptor.PrimaryKeyType).Name;
        Assert.True(cursor.SetIndex(pkName).Succeeded);

        BrowserSeekResult seek = cursor.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1500))]);
        Assert.True(seek.Succeeded && seek.Found);
        BrowserFieldReadResult idRead = cursor.Read("ID");
        Assert.True(idRead.Succeeded);
        Assert.Equal(1500, idRead.Value.Integer);

        // Also touch row 1 so both pages are resident before measuring warm cache hits across page switches.
        Assert.True(cursor.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1))]).Found);
        Assert.Equal(1, cursor.Read("ID").Value.Integer);

        int readsAfterSeek = rig.BackendReadCalls;
        Assert.True(readsAfterSeek < totalPages / 2, $"Seek read {readsAfterSeek}/{totalPages} pages; expected lazy page loads.");

        // Warm re-reads alternating between already-resident rows incur ZERO extra storage crossings (II-14 §12).
        BrowserStorageCrossingSnapshot beforeWarm = reader.SnapshotMetrics();
        for (int i = 0; i < 10; i++)
        {
            Assert.True(cursor.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1500))]).Found);
            Assert.Equal(1500, cursor.Read("ID").Value.Integer);
            Assert.True(cursor.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1))]).Found);
            Assert.Equal(1, cursor.Read("ID").Value.Integer);
        }
        BrowserStorageCrossingSnapshot afterWarm = reader.SnapshotMetrics();

        Assert.Equal(readsAfterSeek, rig.BackendReadCalls);
        Assert.Equal(beforeWarm.PageMisses, afterWarm.PageMisses);
        Assert.Equal(beforeWarm.DirectReadCrossings, afterWarm.DirectReadCrossings);
        Assert.Equal(beforeWarm.BrokerReadCrossings, afterWarm.BrokerReadCrossings);
        Assert.Equal(beforeWarm.CooperatingReaderCrossings, afterWarm.CooperatingReaderCrossings);
        Assert.True(afterWarm.WarmCacheHits > beforeWarm.WarmCacheHits);

        if (route == TestBrowserRoute.BrokerOwnedHandle)
        {
            Assert.True(afterWarm.BrokerReadCrossings >= readsAfterSeek);
            Assert.Equal(afterWarm.PageMisses * PageSize, afterWarm.ExplicitMailboxBytesCopied);
            Assert.Equal(0, afterWarm.CurrentBrokerQueueOccupancy);
        }
        else if (route == TestBrowserRoute.CooperatingReaderFallback)
        {
            Assert.True(afterWarm.CooperatingReaderCrossings >= readsAfterSeek);
            Assert.Equal(afterWarm.PageMisses * PageSize, afterWarm.FileReaderSyncArrayBufferBytesCopied);
            Assert.Equal(0, afterWarm.ExplicitMailboxBytesCopied);
        }
        else
        {
            Assert.True(afterWarm.DirectReadCrossings >= readsAfterSeek);
            Assert.Equal(0, afterWarm.BrokerCrossings);
            Assert.Equal(0, afterWarm.ExplicitMailboxBytesCopied);
        }
    }

    public static TheoryData<string, FileFormat, TestBrowserRoute> RichFixtureRoutes => new()
    {
        { RichAccdb, FileFormat.Ace2007, TestBrowserRoute.DirectPreparedHandle },
        { RichAccdb, FileFormat.Ace2007, TestBrowserRoute.BrokerOwnedHandle },
        { RichAccdb, FileFormat.Ace2007, TestBrowserRoute.CooperatingReaderFallback },
        { RichAccdb, FileFormat.Ace2007, TestBrowserRoute.PrestagedDirectOnly },
        { RichMdb, FileFormat.Jet4, TestBrowserRoute.DirectPreparedHandle },
        { RichMdb, FileFormat.Jet4, TestBrowserRoute.BrokerOwnedHandle },
        { RichMdb, FileFormat.Jet4, TestBrowserRoute.CooperatingReaderFallback },
    };

    [Theory]
    [MemberData(nameof(RichFixtureRoutes))]
    public void Parity_AccdbAndJet4Mdb_CatalogPropertiesRelationshipsAndAllTableRows_MatchNativeFilePageSource(
        string fixtureSha,
        FileFormat expectedMinFormat,
        TestBrowserRoute route)
    {
        byte[] bytes = NativeFixtures.Read(fixtureSha);
        (PageCache nativeCache, ulong nativePages, FileProfile nativeProfile, DatabaseHeader nativeHeader, CatalogSnapshot nativeCatalog) = OpenNative(bytes, readProperties: true);

        using BrowserTestRig rig = CreateBrowserRig(bytes, route, frameCount: 64);
        BrowserDatabaseOpenResult open = BrowserDatabaseReader.TryOpen(rig.CacheSession, new BrowserDatabaseOpenOptions { ReadCatalogProperties = false });
        Assert.True(open.Succeeded, open.Failure?.ToString());

        using BrowserDatabaseReader browser = open.Reader!;
        if (expectedMinFormat == FileFormat.Jet4)
        {
            Assert.Equal(FileFormat.Jet4, browser.Profile.Format);
        }
        else
        {
            Assert.True(browser.Profile.IsAce);
        }

        // 1. Header & catalog identity parity (T-CAT-01..05).
        Assert.Equal(nativeProfile.Format, browser.Profile.Format);
        Assert.Equal(nativeProfile.VersionCode, browser.Profile.VersionCode);
        Assert.Equal(nativeHeader.SortOrder, browser.Header.SortOrder);
        Assert.Equal(nativePages, browser.PageCount);
        Assert.Equal(nativeCatalog.TablesContainer, browser.Catalog.Snapshot.TablesContainer);
        Assert.Equal(
            nativeCatalog.Entries.Select(e => (e.Id, e.ParentId, e.Name, e.Type, e.Flags, e.Root)),
            browser.Catalog.Snapshot.Entries.Select(e => (e.Id, e.ParentId, e.Name, e.Type, e.Flags, e.Root)));

        // 2. Lazy MR2 property blob parity on MSysDb, Parent, Typed, QSel (T-CAT-06..08).
        foreach (string objName in new[] { "MSysDb", "Parent", "Typed", "QSel" })
        {
            CatalogEntry nativeEntry = nativeCatalog.Entries.Single(e => e.Name == objName);
            PropertyBlob nativeBlob = PropertyBlob.Read(nativeEntry.Properties!, out string? npf)!;
            Assert.Null(npf);

            Assert.True(browser.Catalog.TryReadPropertyBlob(objName, out PropertyBlob? browserBlob, out BrowserReaderFailure? bpf), bpf?.ToString());
            Assert.NotNull(browserBlob);
            Assert.Equal(
                nativeBlob.Maps.Select(m => (m.Kind, m.MapName, m.Properties.Select(p => (p.Name, p.NativeType, p.Flags, Convert.ToHexString(p.Payload))).ToArray())),
                browserBlob!.Maps.Select(m => (m.Kind, m.MapName, m.Properties.Select(p => (p.Name, p.NativeType, p.Flags, Convert.ToHexString(p.Payload))).ToArray())));
        }

        // 3. MSysRelationships parity.
        IReadOnlyList<Relationship> nativeRels = RelationshipCatalog.Read(nativeCache, D, nativeCatalog, nativePages, out string? nrf)!;
        Assert.Null(nrf);
        Assert.True(browser.Catalog.TryReadRelationships(out IReadOnlyList<Relationship>? browserRels, out BrowserReaderFailure? brf), brf?.ToString());
        Assert.Equal(nativeRels.Count, browserRels!.Count);
        for (int i = 0; i < nativeRels.Count; i++)
        {
            Assert.Equal(nativeRels[i].Name, browserRels[i].Name);
            Assert.Equal(nativeRels[i].Table, browserRels[i].Table);
            Assert.Equal(nativeRels[i].ForeignTable, browserRels[i].ForeignTable);
            Assert.Equal(nativeRels[i].Attributes, browserRels[i].Attributes);
            Assert.Equal(nativeRels[i].Columns, browserRels[i].Columns);
        }

        // 4. Exact row & field value parity on every user table (Parent, Child, Grand, Typed).
        foreach (string tableName in new[] { "Parent", "Child", "Grand", "Typed" })
        {
            TableDefinition nativeDef = DecodeNativeTable(nativeCache, nativeCatalog, tableName);
            using TableCursor nativeCur = TableCursor.Open(nativeCache, D, nativeDef, nativePages, 1, out _)!;

            BrowserTableCursorOpenResult bOpen = browser.TryOpenTableCursor(tableName);
            Assert.True(bOpen.Succeeded, bOpen.Failure?.ToString());
            using BrowserTableCursor browserCur = bOpen.Cursor!;

            Assert.Equal(nativeCur.RecordCount, browserCur.RecordCount);
            Assert.Equal(nativeCur.Table.Columns.Select(c => (c.Name, c.TypeCode, c.Length)), browserCur.Table.Columns.Select(c => (c.Name, c.TypeCode, c.Length)));

            while (!nativeCur.Eof)
            {
                Assert.False(browserCur.Eof);
                Assert.Equal(nativeCur.CurrentRow, browserCur.CurrentRow);
                Assert.Equal(nativeCur.GetBookmark(out _), browserCur.GetBookmark().Bookmark);

                foreach (ColumnDescriptor col in browserCur.Table.Columns)
                {
                    FieldResult nf = nativeCur.Read(col);
                    BrowserFieldReadResult bf = browserCur.Read(col);
                    Assert.Equal(nf.Succeeded, bf.Succeeded);
                    Assert.True(NativeValue.SameStored(nf.Value, bf.Value), $"Mismatch on {tableName}.{col.Name}: native={nf.Value}, browser={bf.Value}");

                    if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo && nf.Succeeded)
                    {
                        Assert.True(browserCur.TryReadText(col, out string? txt, out BrowserReaderFailure? tf), tf?.ToString());
                        Assert.Equal(nf.Value.Kind == NativeKind.Null ? null : nf.Value.Text, txt);
                    }
                }

                MoveOutcome nm = nativeCur.MoveNext();
                BrowserMoveResult bm = browserCur.MoveNext();
                Assert.True(bm.Succeeded, bm.Failure?.ToString());
                Assert.Equal(nm, bm.Outcome);
            }
            Assert.True(browserCur.Eof);
        }
    }

    [Theory]
    [InlineData(TestBrowserRoute.DirectPreparedHandle)]
    [InlineData(TestBrowserRoute.BrokerOwnedHandle)]
    public void Parity_SavedQueries_28QueryDefs_MatchNativeFilePageSource(TestBrowserRoute route)
    {
        byte[] bytes = NativeFixtures.Read(QueriesAccdb);
        (PageCache nativeCache, ulong nativePages, _, _, CatalogSnapshot nativeCatalog) = OpenNative(bytes, readProperties: false);
        QueryCatalog nativeQueries = QueryCatalog.Read(nativeCache, D, nativeCatalog, nativePages, out string? nf)!;
        Assert.Null(nf);

        using BrowserTestRig rig = CreateBrowserRig(bytes, route, frameCount: 64);
        using BrowserDatabaseReader browser = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!;

        Assert.True(browser.Catalog.TryReadSavedQueries(out QueryCatalog? browserQueries, out BrowserReaderFailure? bf), bf?.ToString());
        Assert.Equal(28, browserQueries!.Queries.Count);
        Assert.Equal(nativeQueries.Orphans.Count, browserQueries.Orphans.Count);

        for (int i = 0; i < nativeQueries.Queries.Count; i++)
        {
            SavedQuery nq = nativeQueries.Queries[i];
            SavedQuery bq = browserQueries.Queries[i];
            Assert.Equal(nq.Name, bq.Name);
            Assert.Equal(nq.Family, bq.Family);
            Assert.Equal(nq.DeclaredParameters, bq.DeclaredParameters);
            Assert.Equal(QuerySql.Render(nq).Text, QuerySql.Render(bq).Text);
        }
    }

    public static TheoryData<string, TestBrowserRoute> LvalFixtureRoutes => new()
    {
        { LvalAccdb, TestBrowserRoute.DirectPreparedHandle },
        { LvalAccdb, TestBrowserRoute.BrokerOwnedHandle },
        { LvalAccdb, TestBrowserRoute.CooperatingReaderFallback },
        { LvalMdb, TestBrowserRoute.DirectPreparedHandle },
        { LvalMdb, TestBrowserRoute.BrokerOwnedHandle },
    };

    [Theory]
    [MemberData(nameof(LvalFixtureRoutes))]
    public void Parity_LongValues_MemoAndOleChains_AccdbAndJet4Mdb_MatchNativeFilePageSource(string sha, TestBrowserRoute route)
    {
        byte[] bytes = NativeFixtures.Read(sha);
        (PageCache nativeCache, ulong nativePages, _, _, CatalogSnapshot nativeCatalog) = OpenNative(bytes, readProperties: false);

        using BrowserTestRig rig = CreateBrowserRig(bytes, route, frameCount: 64);
        using BrowserDatabaseReader browser = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!;

        CatalogEntry[] userTables = [.. browser.Catalog.LocalTables.Where(t => !t.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase))];
        Assert.NotEmpty(userTables);

        int lvalFieldsChecked = 0;
        foreach (CatalogEntry entry in userTables)
        {
            TableDefinition nativeDef = DecodeNativeTable(nativeCache, nativeCatalog, entry.Name);
            using TableCursor nativeCur = TableCursor.Open(nativeCache, D, nativeDef, nativePages, 1, out _)!;
            using BrowserTableCursor browserCur = browser.TryOpenTableCursor(entry.Name).Cursor!;

            while (!nativeCur.Eof)
            {
                foreach (ColumnDescriptor col in browserCur.Table.Columns)
                {
                    FieldResult nf = nativeCur.Read(col);
                    BrowserFieldReadResult bf = browserCur.Read(col);
                    Assert.Equal(nf.Succeeded, bf.Succeeded);
                    Assert.True(NativeValue.SameStored(nf.Value, bf.Value));
                    if (col.UsesLongValueStorage && nf.Value.Kind != NativeKind.Null)
                    {
                        lvalFieldsChecked++;
                    }
                }
                nativeCur.MoveNext();
                Assert.True(browserCur.MoveNext().Succeeded);
            }
        }
        Assert.True(lvalFieldsChecked > 0, "Expected at least one non-null Memo/OLE long value in LVAL fixture.");
    }

    [Theory]
    [InlineData(TestBrowserRoute.DirectPreparedHandle)]
    [InlineData(TestBrowserRoute.BrokerOwnedHandle)]
    [InlineData(TestBrowserRoute.CooperatingReaderFallback)]
    public void Parity_TableCursor_Bookmarks_PercentPosition_IndexOrder_Seek_And_Clone_MatchNativeFilePageSource(TestBrowserRoute route)
    {
        // 1. BigAccdb: 2048 rows, ACE bookmarks, multi-level index walk, PercentPosition, Clone.
        byte[] bigBytes = NativeFixtures.Read(BigAccdb);
        (PageCache nBigCache, ulong nBigPages, _, _, CatalogSnapshot nBigCat) = OpenNative(bigBytes, readProperties: false);
        TableDefinition nBigDef = DecodeNativeTable(nBigCache, nBigCat, "Big");
        using TableCursor nBig = TableCursor.Open(nBigCache, D, nBigDef, nBigPages, 1, out _)!;

        using BrowserTestRig bigRig = CreateBrowserRig(bigBytes, route, frameCount: 64);
        using BrowserDatabaseReader bBigDb = BrowserDatabaseReader.TryOpen(bigRig.CacheSession).Reader!;
        using BrowserTableCursor bBig = bBigDb.TryOpenTableCursor("Big").Cursor!;

        Assert.Equal(2048, bBig.RecordCount);
        (Action<TableCursor>? NMove, Func<BrowserTableCursor, BrowserMoveResult>? BMove, string ExpectedBookmark, long ExpectedId)[] steps =
        [
            (null, null, "003e0000", 1),
            (c => c.Move(254), c => c.Move(254), "024c0000", 255),
            (c => c.Move(1), c => c.Move(1), "034c0000", 256),
            (c => c.Move(1), c => c.Move(1), "044c0000", 257),
            (c => c.Move(743), c => c.Move(743), "09770000", 1000),
            (c => c.MoveLast(), c => c.MoveLast(), "0db50000", 2048),
        ];

        byte[]? bm1000 = null;
        foreach (var step in steps)
        {
            step.NMove?.Invoke(nBig);
            if (step.BMove is not null)
            {
                Assert.True(step.BMove(bBig).Succeeded);
            }
            byte[] nBm = nBig.GetBookmark(out _)!;
            byte[] bBm = bBig.GetBookmark().Bookmark!;
            Assert.Equal(step.ExpectedBookmark, Convert.ToHexStringLower(bBm));
            Assert.Equal(nBm, bBm);
            Assert.Equal(step.ExpectedId, bBig.Read("ID").Value.Integer);
            Assert.Equal(nBig.PercentPosition(out _), bBig.GetPercentPosition().Percent);
            if (step.ExpectedId == 1000)
            {
                bm1000 = bBm;
            }
        }

        // SetBookmark back to row 1000 + invalid bookmark refusal.
        Assert.True(bBig.SetBookmark(bm1000!).Succeeded);
        Assert.Equal(1000, bBig.Read("ID").Value.Integer);
        BrowserOperationOutcome badBm = bBig.SetBookmark([0, 0, 0, 0]);
        Assert.False(badBm.Succeeded);
        Assert.Equal(CursorFailure.InvalidBookmark, badBm.Failure?.CursorFailure);

        // Clone starts independently at row 1 and preserves owned value after close.
        using (BrowserTableCursor clone = bBig.Clone().Cursor!)
        {
            Assert.Equal(1, clone.Read("ID").Value.Integer);
            Assert.Equal(1000, bBig.Read("ID").Value.Integer);
            Assert.Equal(2, bBigDb.Cursors.ActiveCursorCount);
        }
        Assert.Equal(1, bBigDb.Cursors.ActiveCursorCount);

        // Multi-level PK index Seek + PercentPosition parity.
        string pkName = bBig.Table.LogicalIndexes.Single(i => i.IndexType == D.IndexDescriptor.PrimaryKeyType).Name;
        Assert.Equal(IndexRefusal.None, nBig.SetIndex(pkName));
        Assert.True(bBig.SetIndex(pkName).Succeeded);
        Assert.Equal(IndexRefusal.None, nBig.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1500))], out bool nFound));
        BrowserSeekResult bSeek = bBig.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1500))]);
        Assert.True(bSeek.Succeeded);
        Assert.Equal(nFound, bSeek.Found);
        Assert.Equal(nBig.Read("ID").Value.Integer, bBig.Read("ID").Value.Integer);
        Assert.Equal(nBig.PercentPosition(out _), bBig.GetPercentPosition().Percent);

        // 2. NavAccdb: mixed-direction index PK_C (A ASC, B DESC) Seek parity + unknown index refusal.
        byte[] navBytes = NativeFixtures.Read(NavAccdb);
        (PageCache nNavCache, ulong nNavPages, _, _, CatalogSnapshot nNavCat) = OpenNative(navBytes, readProperties: false);
        using TableCursor nNav = TableCursor.Open(nNavCache, D, DecodeNativeTable(nNavCache, nNavCat, "C"), nNavPages, 1, out _)!;

        using BrowserTestRig navRig = CreateBrowserRig(navBytes, route, frameCount: 32);
        using BrowserDatabaseReader bNavDb = BrowserDatabaseReader.TryOpen(navRig.CacheSession).Reader!;
        using BrowserTableCursor bNav = bNavDb.TryOpenTableCursor("C").Cursor!;

        BrowserIndexResult unknownIdx = bNav.SetIndex("NO_SUCH_INDEX");
        Assert.False(unknownIdx.Succeeded);
        Assert.Equal(IndexRefusal.UnknownIndex, unknownIdx.Refusal);

        Assert.Equal(IndexRefusal.None, nNav.SetIndex("PK_C"));
        Assert.True(bNav.SetIndex("PK_C").Succeeded);

        static SeekKey K(long v) => new(new KeyValue(KeyValueKind.Integer, Integer: v));
        (SeekOperator Op, SeekKey[] Keys)[] seekCases =
        [
            (SeekOperator.Equal, [K(1), K(20)]),
            (SeekOperator.Greater, [K(1), K(20)]),
            (SeekOperator.Less, [K(1), K(20)]),
            (SeekOperator.GreaterOrEqual, [K(1)]),
            (SeekOperator.LessOrEqual, [K(1)]),
            (SeekOperator.Less, [K(2)]),
            (SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 1), InexactAbove: true), K(20)]),
            (SeekOperator.Equal, [K(1), new SeekKey(KeyValue.Null)]),
        ];
        foreach ((SeekOperator op, SeekKey[] keys) in seekCases)
        {
            IndexRefusal nr = nNav.Seek(op, keys, out bool nf);
            BrowserSeekResult br = bNav.Seek(op, keys);
            Assert.Equal(nr, br.Refusal);
            Assert.Equal(nf, br.Found);
            Assert.Equal(nNav.NoMatch, bNav.NoMatch);
            if (nf)
            {
                Assert.Equal(nNav.Read("A").Value.Integer, bNav.Read("A").Value.Integer);
                Assert.Equal(nNav.Read("B").Value.Integer, bNav.Read("B").Value.Integer);
            }
        }
    }

    private sealed class LongColumnEqualsPredicate(string columnName, long target) : IRowPredicate
    {
        public RowTest Test(IRecordCursor cursor)
        {
            ColumnDescriptor col = cursor.Table.Columns.Single(c => c.Name == columnName);
            FieldResult res = cursor.Read(col);
            if (!res.Succeeded)
            {
                return RowTest.Failed;
            }
            return res.Value.Kind == NativeKind.Long && res.Value.Integer == target
                ? RowTest.Match
                : RowTest.NoMatch;
        }
    }

    [Theory]
    [InlineData(TestBrowserRoute.DirectPreparedHandle)]
    [InlineData(TestBrowserRoute.BrokerOwnedHandle)]
    public void Parity_PopulationCursor_AbsolutePosition_PercentPosition_Bookmarks_And_Find_MatchNativeFilePageSource(TestBrowserRoute route)
    {
        byte[] bytes = NativeFixtures.Read(BigAccdb);
        (PageCache nCache, ulong nPages, _, _, CatalogSnapshot nCat) = OpenNative(bytes, readProperties: false);
        TableDefinition nDef = DecodeNativeTable(nCache, nCat, "Big");

        using BrowserTestRig rig = CreateBrowserRig(bytes, route, frameCount: 64);
        using BrowserDatabaseReader browser = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!;

        foreach (BrowserPopulationCursorMode mode in new[] { BrowserPopulationCursorMode.Dynaset, BrowserPopulationCursorMode.Snapshot })
        {
            bool isSnap = mode == BrowserPopulationCursorMode.Snapshot;
            using PopulationCursor nPop = PopulationCursor.Open(nCache, D, nDef, nPages, forwardOnly: false, out _, snapshot: isSnap)!;
            using BrowserPopulationCursor bPop = browser.TryOpenPopulationCursor("Big", mode).Cursor!;

            // Population frontier: 1 at open -> 501 after first MoveNext -> 2048 after MoveLast.
            Assert.Equal(nPop.RecordCount, bPop.RecordCount);
            Assert.Equal(1, bPop.RecordCount);
            Assert.Equal(0, bPop.AbsolutePosition);

            nPop.MoveNext();
            Assert.True(bPop.MoveNext().Succeeded);
            Assert.Equal(nPop.RecordCount, bPop.RecordCount);
            Assert.Equal(501, bPop.RecordCount);
            Assert.Equal(nPop.PercentPosition(out _), bPop.GetPercentPosition().Percent);

            // AbsolutePosition positioning and out-of-range refusal.
            Assert.Null(nPop.SetAbsolutePosition(250));
            Assert.True(bPop.SetAbsolutePosition(250).Succeeded);
            Assert.Equal(nPop.Ordinal, bPop.AbsolutePosition);
            Assert.Equal(nPop.Read(nDef.Columns.Single(c => c.Name == "ID")).Value.Integer, bPop.Read("ID").Value.Integer);
            Assert.Equal(nPop.GetBookmark(out _), bPop.GetBookmark().Bookmark);

            BrowserOperationOutcome negAbs = bPop.SetAbsolutePosition(-1);
            Assert.False(negAbs.Succeeded);
            Assert.Equal(CursorFailure.OutOfRange, negAbs.Failure?.CursorFailure);

            // FindFirst / FindNext / FindLast / miss parity.
            FindResult nf1 = nPop.Find(FindDirection.First, new LongColumnEqualsPredicate("ID", 1024));
            BrowserFindResult bf1 = bPop.Find(FindDirection.First, new LongColumnEqualsPredicate("ID", 1024));
            Assert.True(bf1.Succeeded);
            Assert.Equal(nf1, bf1.Result);
            Assert.Equal(FindOutcome.Found, bf1.Result.Outcome);
            Assert.Equal(1024, bPop.Read("ID").Value.Integer);
            Assert.Equal(nPop.Ordinal, bPop.AbsolutePosition);

            FindResult nfMiss = nPop.Find(FindDirection.Next, new LongColumnEqualsPredicate("ID", 999999));
            BrowserFindResult bfMiss = bPop.Find(FindDirection.Next, new LongColumnEqualsPredicate("ID", 999999));
            Assert.True(bfMiss.Succeeded);
            Assert.Equal(nfMiss, bfMiss.Result);
            Assert.Equal(FindOutcome.NotFound, bfMiss.Result.Outcome);
            Assert.True(bPop.NoMatch);

            // Clone shares population frontier and keeps independent position.
            using BrowserPopulationCursor bClone = bPop.Clone().Cursor!;
            Assert.Equal(bPop.RecordCount, bClone.RecordCount);
            Assert.Equal(0, bClone.AbsolutePosition);
        }

        // ForwardOnly subset refusals.
        using BrowserPopulationCursor fo = browser.TryOpenPopulationCursor("Big", BrowserPopulationCursorMode.ForwardOnly).Cursor!;
        Assert.True(fo.ForwardOnly);
        Assert.Equal(MoveOutcome.NotSupported, fo.MovePrevious().Outcome);
        Assert.False(fo.Clone().Succeeded);
        Assert.False(fo.Find(FindDirection.First, new LongColumnEqualsPredicate("ID", 1)).Succeeded);
    }

    [Theory]
    [InlineData(TestBrowserRoute.DirectPreparedHandle)]
    [InlineData(TestBrowserRoute.BrokerOwnedHandle)]
    public void T_ISAM_43_EmptyOwnedPages_RealFixtureAndConstructed_SkipCleanlyInBothDirections(TestBrowserRoute route)
    {
        // 1. Real retained fixture r-cursor-1-pages.accdb: table M has 28 owned pages with page 0 empty.
        byte[] bytes = NativeFixtures.Read(PagesAccdb);
        (PageCache nCache, ulong nPages, _, _, CatalogSnapshot nCat) = OpenNative(bytes, readProperties: false);
        TableDefinition nDef = DecodeNativeTable(nCache, nCat, "M");
        using TableCursor nCur = TableCursor.Open(nCache, D, nDef, nPages, 1, out _)!;

        using BrowserTestRig rig = CreateBrowserRig(bytes, route, frameCount: 64);
        using BrowserDatabaseReader browser = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!;
        using BrowserTableCursor bCur = browser.TryOpenTableCursor("M").Cursor!;

        List<(long Id, float Pct)> forwardNative = [];
        List<(long Id, float Pct)> forwardBrowser = [];
        while (!nCur.Eof)
        {
            forwardNative.Add((nCur.Read("ID").Value.Integer, nCur.PercentPosition(out _)!.Value));
            forwardBrowser.Add((bCur.Read("ID").Value.Integer, bCur.GetPercentPosition().Percent!.Value));
            nCur.MoveNext();
            Assert.True(bCur.MoveNext().Succeeded);
        }
        Assert.True(bCur.Eof);
        Assert.Equal(forwardNative, forwardBrowser);
        Assert.Equal(100f, bCur.GetPercentPosition().Percent);

        // Backward walk through empty pages matches reversed forward walk.
        Assert.True(bCur.MoveLast().Succeeded);
        List<long> backwardBrowser = [];
        while (!bCur.Bof)
        {
            backwardBrowser.Add(bCur.Read("ID").Value.Integer);
            Assert.True(bCur.MovePrevious().Succeeded);
        }
        Assert.True(bCur.Bof);
        Assert.Equal(0f, bCur.GetPercentPosition().Percent);
        Assert.Equal(forwardNative.Select(x => x.Id).Reverse().ToList(), backwardBrowser);

        // 2. Constructed browser-backed pages: leading (17), consecutive (18), intervening (20), trailing (22) zero-slot pages.
        byte[] constructedImage = new byte[24 * PageSize];
        static void WriteDataPage(byte[] img, int pageNum, params byte[][] rows)
        {
            Span<byte> page = img.AsSpan(pageNum * PageSize, PageSize);
            page[0] = 0x01;
            page[1] = 0x01;
            BinaryPrimitives.WriteUInt32LittleEndian(page[4..8], 9u);
            BinaryPrimitives.WriteUInt16LittleEndian(page[12..14], (ushort)rows.Length);
            int end = PageSize;
            for (int i = 0; i < rows.Length; i++)
            {
                int start = end - rows[i].Length;
                rows[i].CopyTo(page[start..]);
                BinaryPrimitives.WriteUInt16LittleEndian(page.Slice(14 + (2 * i), 2), (ushort)start);
                end = start;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(page[2..4], (ushort)(end - 14 - (2 * rows.Length)));
        }

        // Owned map at page 3 row 0 listing pages 17 (empty), 18 (empty), 19 (2 rows), 20 (empty), 21 (1 row), 22 (empty).
        byte[] bitmap = new byte[16];
        foreach (int p in new[] { 17, 18, 19, 20, 21, 22 })
        {
            bitmap[p / 8] |= (byte)(1 << (p % 8));
        }
        WriteDataPage(constructedImage, 3, [0x00, 0, 0, 0, 0, .. bitmap]);
        WriteDataPage(constructedImage, 17);
        WriteDataPage(constructedImage, 18);
        byte[] rowA = Convert.FromHexString("01002A00000001"); // 1 fixed Long column = 42
        byte[] rowB = Convert.FromHexString("01002B00000001"); // 43
        byte[] rowC = Convert.FromHexString("01002C00000001"); // 44
        WriteDataPage(constructedImage, 19, rowA, rowB);
        WriteDataPage(constructedImage, 20);
        WriteDataPage(constructedImage, 21, rowC);
        WriteDataPage(constructedImage, 22);

        TableDefinition syntheticTable = new()
        {
            FirstPage = 9,
            Segments = [],
            RowCount = 3,
            TableType = 0x4E,
            MaxColumns = 1,
            VariableColumns = 0,
            ColumnCount = 1,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = new RowLocator(3, 0),
            FreeMap = new RowLocator(3, 0),
            Columns =
            [
                new ColumnDescriptor
                {
                    Name = "ID",
                    Ordinal = 0,
                    PhysicalNumber = 0,
                    ColumnId = 0,
                    TypeInfo = 0,
                    TypeCode = NativeTypes.Long,
                    Length = 4,
                    IsFixed = true,
                    FixedOffset = 0,
                    VariableIndex = 0,
                    Flags = 0x01,
                    ExtendedFlags = 0,
                    IsAutoNumber = false,
                    NumericPrecision = 0,
                    NumericScale = 0,
                },
            ],
        };

        using BrowserTestRig synthRig = CreateBrowserRig(constructedImage, route, frameCount: 16);
        BrowserCursorSessionCreateResult sessRes = BrowserCursorSession.TryCreate(synthRig.CacheSession, D, 24);
        Assert.True(sessRes.Succeeded, sessRes.Failure?.ToString());
        using BrowserCursorSession sess = sessRes.Session!;
        using BrowserTableCursor sc = sess.TryOpenTableCursor(syntheticTable).Cursor!;

        List<long> synthFwd = [];
        while (!sc.Eof)
        {
            synthFwd.Add(sc.Read("ID").Value.Integer);
            Assert.True(sc.MoveNext().Succeeded);
        }
        Assert.Equal([42L, 43L, 44L], synthFwd);

        Assert.True(sc.MoveLast().Succeeded);
        List<long> synthRev = [];
        while (!sc.Bof)
        {
            synthRev.Add(sc.Read("ID").Value.Integer);
            Assert.True(sc.MovePrevious().Succeeded);
        }
        Assert.Equal([44L, 43L, 42L], synthRev);
    }

    [Fact]
    public void T_PLAT_15_LinearMemoryViewReacquisition_LiveViewBrokerGuard_And_4GiBOffsetRejection()
    {
        byte[] bytes = NativeFixtures.Read(T1Accdb);
        VersionedLinearMemoryBuffer linear = new(initialPages: 2, declaredMaxPages: 8, mode: WasmMemoryBufferMode.FixedLength);

        using BrowserTestRig brokerRig = CreateBrowserRig(bytes, TestBrowserRoute.BrokerOwnedHandle, frameCount: 16, linearMemory: linear);
        using BrowserDatabaseReader reader = BrowserDatabaseReader.TryOpen(brokerRig.CacheSession).Reader!;
        using BrowserTableCursor cursor = reader.TryOpenTableCursor("T1").Cursor!;

        // 1. 64-bit 0x1_0000_0000 (4 GiB) file offset and page number rejected BEFORE touching storage.
        int readsBefore = brokerRig.BackendReadCalls;
        BrowserRangeValidation offset4GiB = reader.Cursors.ValidateFileOffset(BrowserFileOffsetValidation.HighWordWitnessOffset, PageSize);
        Assert.False(offset4GiB.IsValid);
        Assert.Equal("BrowserRange.ExceedsFormatExtentLimit", offset4GiB.RefusalReason);

        ulong pageAt4GiB = BrowserFileOffsetValidation.HighWordWitnessOffset / PageSize;
        Assert.False(reader.Cursors.TryReadPageIntoLinearMemory(pageAt4GiB, 0x1000, out _, out _, out BrowserReaderFailure? p4Fail));
        Assert.Equal(BrowserReaderFailureKind.OffsetOutOfRange, p4Fail?.Kind);
        Assert.Equal(readsBefore, brokerRig.BackendReadCalls);

        // 2. 32-bit wasm pointer + length overflow rejected before storage.
        ColumnDescriptor textCol = cursor.Table.Columns.Single(c => c.Name == "S");
        Assert.False(cursor.TryCopyFieldToLinearMemory(textCol, 0xFFFF_F000u, 0x2000u, out _, out _, out _, out BrowserReaderFailure? ovfFail));
        Assert.Equal(BrowserReaderFailureKind.LinearMemoryViewInvalid, ovfFail?.Kind);
        Assert.Equal("WasmMemory.PointerLengthOverflow", ovfFail?.Code);

        // 3. Stale/detached LinearMemoryViewGuard after linear memory growth is refused on TryCopyFieldToExistingView.
        Assert.True(linear.TryAcquireView(0x2000, 64, out LinearMemoryViewGuard? staleView, out _));
        using (staleView)
        {
            // While live view is held, broker cursor movement/reads are refused BEFORE crossing broker!
            BrowserMoveResult heldMove = cursor.MoveNext();
            Assert.False(heldMove.Succeeded);
            Assert.Equal(BrowserReaderFailureKind.LinearMemoryViewInvalid, heldMove.Failure?.Kind);
            Assert.Equal("WasmMemory.LiveViewHeldAcrossAsyncBoundary", heldMove.Failure?.Code);

            // Grow linear memory -> FixedLength view detaches immediately.
            WasmMemoryGrowthResult grow = linear.TryGrow(1);
            Assert.True(grow.Succeeded);
            Assert.True(staleView!.IsDetached);

            Assert.False(cursor.TryCopyFieldToExistingView(textCol, staleView, out _, out BrowserReaderFailure? staleFail));
            Assert.Equal(BrowserReaderFailureKind.LinearMemoryViewInvalid, staleFail?.Kind);
            Assert.Equal("WasmMemory.StaleDetachedView", staleFail?.Code);
        }

        // 4. Fresh view reacquisition after growth during TryCopyFieldToLinearMemory and TryReadPageIntoLinearMemory succeeds!
        Assert.True(cursor.TryCopyFieldToLinearMemory(
            textCol,
            wasmPointer: 0x3000,
            capacity: 64,
            out uint written,
            out ulong genAfterField,
            out bool fieldReacquired,
            out BrowserReaderFailure? copyFail,
            onBeforeViewReacquire: () => Assert.True(linear.TryGrow(1).Succeeded)), copyFail?.ToString());
        Assert.True(fieldReacquired);
        Assert.Equal(linear.MemoryGeneration, genAfterField);
        Assert.True(linear.TryAcquireView(0x3000, written, out LinearMemoryViewGuard? verifyFieldView, out _));
        using (verifyFieldView)
        {
            Assert.Equal("alpha", Encoding.Unicode.GetString(verifyFieldView!.GetLiveSpan()));
        }

        Assert.True(reader.Cursors.TryReadPageIntoLinearMemory(
            pageNumber: 0,
            wasmPointer: 0x4000,
            out ulong genAfterPage,
            out bool pageReacquired,
            out BrowserReaderFailure? pageFail,
            onAfterBrokerTransferBeforeReacquire: () => Assert.True(linear.TryGrow(1).Succeeded)), pageFail?.ToString());
        Assert.True(pageReacquired);
        Assert.Equal(linear.MemoryGeneration, genAfterPage);
        Assert.True(linear.TryAcquireView(0x4000, PageSize, out LinearMemoryViewGuard? verifyPageView, out _));
        using (verifyPageView)
        {
            Assert.True(bytes.AsSpan(0, PageSize).SequenceEqual(verifyPageView!.GetLiveSpan()));
        }

        // 5. Simulated 4 GiB (0x1_0000_0000) file extent rejected at TryOpen BEFORE pinning page 0.
        FixedExtentBackend giantBackend = new("giant-4gib", BrowserFileOffsetValidation.HighWordWitnessOffset);
        EntryBinding giantBinding = new(
            "opfs-main:1/work/giant.accdb",
            "work/giant.accdb",
            99,
            BrowserRouteKind.DirectPreparedHandle,
            BrowserAccessRights.ReadOnly,
            BrowserAdmissionProfile.ExclusiveDirect);
        BrowserFileSession giantSession = new(99, giantBinding, BrowserFaultProfile.ConservativeConstructedModel(), BrowserFileOffsetValidation.HighWordWitnessOffset);
        using BrowserPositionedFile giantFile = BrowserPositionedFile.CreateDirect(giantSession, giantBackend);
        using BrowserReadCacheSession giantCache = new(giantFile, PageSize, frameCount: 2);

        BrowserDatabaseOpenResult giantOpen = BrowserDatabaseReader.TryOpen(giantCache);
        Assert.False(giantOpen.Succeeded);
        Assert.Equal(BrowserReaderFailureKind.OffsetOutOfRange, giantOpen.Failure?.Kind);
        Assert.Equal(0, giantBackend.ReadCalls);
    }

    private sealed class FixedExtentBackend(string backendHandleId, ulong extent) : IBrowserSyncHandleBackend
    {
        public string BackendHandleId => backendHandleId;
        public BrowserVerificationOrigin VerificationOrigin => BrowserVerificationOrigin.ConstructedModel;
        public string ModeRequested => "read-only";
        public string ModeEffective => "read-only";
        public bool IsClosed { get; private set; }
        public int ReadCalls { get; private set; }
        public BrowserPrimitiveResult Read(ulong offset, Span<byte> destination) { ReadCalls++; return BrowserPrimitiveResult.OkTransfer(0, extent); }
        public BrowserPrimitiveResult Write(ulong offset, ReadOnlySpan<byte> source) => BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CausePermissionDenied, "NoModificationAllowedError", "ReadOnly");
        public BrowserPrimitiveResult Flush() => BrowserPrimitiveResult.OkOperation();
        public BrowserPrimitiveResult GetSize() => BrowserPrimitiveResult.OkOperation(extent);
        public BrowserPrimitiveResult Truncate(ulong newSize) => BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CausePermissionDenied, "NoModificationAllowedError", "ReadOnly");
        public BrowserPrimitiveResult Close() { IsClosed = true; return BrowserPrimitiveResult.OkOperation(); }
        public void Dispose() => Close();
    }

    [Fact]
    public void T_PLAT_16_JointMemoryBudgetExhaustion_RefusesCleanlyWithoutLeakingReservations()
    {
        // 1. Joint budget with CleanFrames + MailboxArenas + QueryState + LongValueWorkspace + OwnedValues on real LVAL fixture.
        byte[] lvalBytes = NativeFixtures.Read(LvalAccdb);
        const int frames = 12; // 49,152 linear bytes
        long framePoolBytes = frames * PageSize;
        long mailboxBytes = BrowserMailbox.HeaderSize + PageSize; // 4,224 host bytes

        // Tight linear cap: enough for frames + catalog (4096) + 1 cursor (4096) + 96 bytes headroom
        // (fits 32-byte scalar read buffer & inline LVAL, NOT 2nd cursor OR external >96B LVAL!).
        BrowserMemoryBudget budget = new(new BrowserMemoryLimits
        {
            MaxLinearBytes = framePoolBytes + 4096 + 4096 + 96,
            MaxHostBytes = mailboxBytes + 4096,
            MaxJointBytes = framePoolBytes + mailboxBytes + 4096 + 4096 + 96,
            PageSize = PageSize,
        });

        using (BrowserTestRig rig = CreateBrowserRig(lvalBytes, TestBrowserRoute.BrokerOwnedHandle, frameCount: frames, memoryBudget: budget, useBudgetFactory: true))
        {
            Assert.Equal(framePoolBytes, budget.Snapshot().CleanFramesBytes);
            Assert.Equal(mailboxBytes, budget.Snapshot().MailboxArenasBytes);

            BrowserReaderDomainOptions tightDomain = BrowserReaderDomainOptions.ForSession(rig.CacheSession) with
            {
                ReadBufferReservationBytes = 32,
            };

            // Header codec workspace (4096) fits transiently, catalog (4096) fits.
            BrowserDatabaseOpenResult open = BrowserDatabaseReader.TryOpen(
                rig.CacheSession,
                new BrowserDatabaseOpenOptions
                {
                    DomainOptions = tightDomain,
                    CatalogReservationBytes = 4096,
                });
            Assert.True(open.Succeeded, open.Failure?.ToString());

            using (BrowserDatabaseReader reader = open.Reader!)
            {
                Assert.Equal(4096, budget.Snapshot().QueryStateBytes);

                CatalogEntry[] userTables = [.. reader.Catalog.LocalTables.Where(t => !t.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase))];
                Assert.NotEmpty(userTables);

                // First cursor (4096 QueryState) fits; second cursor exceeds MaxLinearBytes -> refused with ZERO leaked bytes!
                BrowserTableCursorOpenResult c1Res = reader.TryOpenTableCursor(userTables[0].Name);
                Assert.True(c1Res.Succeeded, c1Res.Failure?.ToString());
                using (BrowserTableCursor c1 = c1Res.Cursor!)
                {
                    Assert.Equal(8192, budget.Snapshot().QueryStateBytes);

                    BrowserMemorySnapshot snapBeforeFail = budget.Snapshot();
                    BrowserTableCursorOpenResult c2Res = reader.TryOpenTableCursor(userTables[0].Name);
                    Assert.False(c2Res.Succeeded);
                    Assert.Equal(BrowserReaderFailureKind.MemoryBudgetExhausted, c2Res.Failure?.Kind);
                    Assert.Equal(snapBeforeFail.CurrentLinearBytes, budget.Snapshot().CurrentLinearBytes);
                    Assert.Equal(snapBeforeFail.CurrentHostBytes, budget.Snapshot().CurrentHostBytes);

                    // Joint pressure from retained OwnedValues leases exhausts budget and releases cleanly on Dispose.
                    ColumnDescriptor scalarCol = c1.Table.Columns.First(c => !c.UsesLongValueStorage);
                    List<BrowserOwnedValueLease> heldLeases = [];
                    bool hitOwnedExhaustion = false;
                    try
                    {
                        for (int i = 0; i < 200; i++)
                        {
                            BrowserOwnedValueReadResult owned = c1.ReadOwnedValue(scalarCol);
                            if (!owned.Succeeded)
                            {
                                Assert.Equal(BrowserReaderFailureKind.MemoryBudgetExhausted, owned.Failure?.Kind);
                                hitOwnedExhaustion = true;
                                break;
                            }
                            heldLeases.Add(owned.Lease!);
                        }
                        Assert.True(hitOwnedExhaustion, "Expected retained OwnedValues leases to exhaust tight joint budget.");
                        Assert.True(budget.Snapshot().OwnedValuesBytes > 0);
                    }
                    finally
                    {
                        foreach (BrowserOwnedValueLease lease in heldLeases)
                        {
                            lease.Dispose();
                        }
                    }
                    Assert.Equal(0, budget.Snapshot().OwnedValuesBytes);
                }

                // After closing c1, QueryState drops back to catalog-only (4096).
                Assert.Equal(4096, budget.Snapshot().QueryStateBytes);

                // Scan user tables for a Memo/OLE LVAL exceeding remaining 96 bytes -> refused cleanly via LongValueWorkspace without leaking!
                bool sawBudgetRefusalOnLargeLv = false;
                foreach (CatalogEntry tbl in userTables)
                {
                    using BrowserTableCursor lvCur = reader.TryOpenTableCursor(tbl.Name).Cursor!;
                    ColumnDescriptor[] lvCols = [.. lvCur.Table.Columns.Where(c => c.UsesLongValueStorage)];
                    while (!lvCur.Eof && !sawBudgetRefusalOnLargeLv)
                    {
                        foreach (ColumnDescriptor lvCol in lvCols)
                        {
                            BrowserMemorySnapshot beforeLv = budget.Snapshot();
                            BrowserFieldReadResult lvRead = lvCur.Read(lvCol);
                            Assert.Equal(beforeLv.CurrentLinearBytes, budget.Snapshot().CurrentLinearBytes);
                            if (!lvRead.Succeeded && lvRead.Failure?.Kind == BrowserReaderFailureKind.MemoryBudgetExhausted)
                            {
                                sawBudgetRefusalOnLargeLv = true;
                                break;
                            }
                        }
                        lvCur.MoveNext();
                    }
                    if (sawBudgetRefusalOnLargeLv)
                    {
                        break;
                    }
                }
                Assert.True(sawBudgetRefusalOnLargeLv, "Expected tight LongValueWorkspace budget to refuse large LVAL cleanly.");

                // Reopening another cursor still succeeds after all prior cursors disposed.
                using BrowserTableCursor c3 = reader.TryOpenTableCursor(userTables[0].Name).Cursor!;
                Assert.Equal(8192, budget.Snapshot().QueryStateBytes);
            }

            Assert.Equal(0, budget.Snapshot().QueryStateBytes);
        }

        // Everything disposed -> ZERO leaked linear or host reservations!
        BrowserMemorySnapshot finalSnap = budget.Snapshot();
        Assert.Equal(0, finalSnap.CurrentLinearBytes);
        Assert.Equal(0, finalSnap.CurrentHostBytes);
        Assert.Equal(0, finalSnap.CurrentJointBytes);
        Assert.True(finalSnap.PeakJointBytes > framePoolBytes + mailboxBytes);
        Assert.True(finalSnap.RefusedReservationCount >= 2);
    }

    [Fact]
    public void T_FMT_01_To_14_MalformedHeadersAndPages_RefusedCleanlyWithoutExceptions()
    {
        // 1. Truncated file (< 4096 bytes) -> HeaderRefused(TooShort).
        using (BrowserTestRig shortRig = CreateBrowserRig(new byte[512], TestBrowserRoute.DirectPreparedHandle, frameCount: 2))
        {
            BrowserDatabaseOpenResult r = BrowserDatabaseReader.TryOpen(shortRig.CacheSession);
            Assert.False(r.Succeeded);
            Assert.Equal(BrowserReaderFailureKind.HeaderRefused, r.Failure?.Kind);
            Assert.Equal(ProfileRefusal.TooShort, r.Failure?.ProfileRefusal);
        }

        // 2. Bad magic bytes -> HeaderRefused(BadMagic).
        byte[] badMagic = new byte[4 * PageSize];
        badMagic[0] = 0xDE;
        using (BrowserTestRig magicRig = CreateBrowserRig(badMagic, TestBrowserRoute.DirectPreparedHandle, frameCount: 4))
        {
            BrowserDatabaseOpenResult r = BrowserDatabaseReader.TryOpen(magicRig.CacheSession);
            Assert.False(r.Succeeded);
            Assert.Equal(BrowserReaderFailureKind.HeaderRefused, r.Failure?.Kind);
            Assert.Equal(ProfileRefusal.BadMagic, r.Failure?.ProfileRefusal);
        }

        // 3. Jet 3 header (version code 0) -> HeaderRefused(Jet3Excluded).
        byte[] jet3 = [.. NativeFixtures.Read(RichMdb)];
        jet3[20] = 0; // Version code 0 = Jet 3
        using (BrowserTestRig jet3Rig = CreateBrowserRig(jet3, TestBrowserRoute.DirectPreparedHandle, frameCount: 4))
        {
            BrowserDatabaseOpenResult r = BrowserDatabaseReader.TryOpen(jet3Rig.CacheSession);
            Assert.False(r.Succeeded);
            Assert.Equal(BrowserReaderFailureKind.HeaderRefused, r.Failure?.Kind);
            Assert.Equal(ProfileRefusal.Jet3Excluded, r.Failure?.ProfileRefusal);
        }

        // 4. Signature/version mismatch (ACE signature with Jet 4 version code 1).
        byte[] mismatch = [.. NativeFixtures.Read(T1Accdb)];
        mismatch[20] = 1;
        using (BrowserTestRig mmRig = CreateBrowserRig(mismatch, TestBrowserRoute.DirectPreparedHandle, frameCount: 4))
        {
            BrowserDatabaseOpenResult r = BrowserDatabaseReader.TryOpen(mmRig.CacheSession);
            Assert.False(r.Succeeded);
            Assert.Equal(BrowserReaderFailureKind.HeaderRefused, r.Failure?.Kind);
            Assert.Equal(ProfileRefusal.SignatureVersionMismatch, r.Failure?.ProfileRefusal);
        }

        // 5. Non-plaintext page 2 (encrypted/scrambled catalog root) -> NotPlaintext.
        byte[] nonPlain = [.. NativeFixtures.Read(T1Accdb)];
        nonPlain[2 * PageSize] = 0x99; // Not TableDef page kind 0x02
        using (BrowserTestRig npRig = CreateBrowserRig(nonPlain, TestBrowserRoute.DirectPreparedHandle, frameCount: 8))
        {
            BrowserDatabaseOpenResult r = BrowserDatabaseReader.TryOpen(npRig.CacheSession);
            Assert.False(r.Succeeded);
            Assert.Equal(BrowserReaderFailureKind.NotPlaintext, r.Failure?.Kind);
        }

        // 6. Corrupted user TableDef page -> FormatMalformed on TryOpenTableCursor.
        byte[] badTdef = [.. NativeFixtures.Read(T1Accdb)];
        int t1Page;
        using (BrowserTestRig probeRig = CreateBrowserRig(badTdef, TestBrowserRoute.DirectPreparedHandle, frameCount: 16))
        using (BrowserDatabaseReader probeReader = BrowserDatabaseReader.TryOpen(probeRig.CacheSession).Reader!)
        {
            t1Page = probeReader.Catalog.FindLocalTable("T1")!.Id;
        }
        badTdef[t1Page * PageSize] = 0xFF; // Corrupt TableDef page kind
        using (BrowserTestRig badTdefRig = CreateBrowserRig(badTdef, TestBrowserRoute.DirectPreparedHandle, frameCount: 16))
        using (BrowserDatabaseReader badTdefReader = BrowserDatabaseReader.TryOpen(badTdefRig.CacheSession).Reader!)
        {
            BrowserTableCursorOpenResult badOpen = badTdefReader.TryOpenTableCursor("T1");
            Assert.False(badOpen.Succeeded);
            Assert.Equal(BrowserReaderFailureKind.FormatMalformed, badOpen.Failure?.Kind);
        }
    }

    [Fact]
    public void ControlledClose_BrowserCloseCoordinator_Drain_ReloadSourceGuard_AncestorRefusal_And_PostCloseRefusal()
    {
        byte[] bytes = NativeFixtures.Read(T1Accdb);
        BrowserMemoryBudget budget = new(new BrowserMemoryLimits
        {
            MaxLinearBytes = 1024 * 1024,
            MaxHostBytes = 256 * 1024,
            PageSize = PageSize,
        });

        using BrowserTestRig rig = CreateBrowserRig(bytes, TestBrowserRoute.DirectPreparedHandle, frameCount: 16, memoryBudget: budget, useBudgetFactory: true);
        BrowserDatabaseReader reader = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!;
        BrowserTableCursor c1 = reader.TryOpenTableCursor("T1").Cursor!;
        BrowserPopulationCursor c2 = reader.TryOpenPopulationCursor("T1", BrowserPopulationCursorMode.Snapshot).Cursor!;

        Assert.Equal(2, reader.Cursors.ActiveCursorCount);
        Assert.Equal(2, rig.FileSession.RetainedReloadSourceCount);

        // 1. Ancestor/self-wait callback refusal leaves session and cursors intact (II-09, II-14 §8).
        BrowserCloseObservation selfWait = reader.Close(
            drainOpenCursors: true,
            currentCallbackOwner: "vba-callback-1",
            suspendedAncestorOwners: new HashSet<string>(StringComparer.Ordinal) { "vba-callback-1" });
        Assert.False(selfWait.Succeeded);
        Assert.Equal(BrowserCloseRefusal.AncestorSelfWaitRefused, selfWait.Refusal);
        Assert.False(reader.IsClosed);
        Assert.Equal(2, reader.Cursors.ActiveCursorCount);

        // 2. Close without draining open cursors refuses lease release while reload sources remain active.
        BrowserCloseObservation activeSources = reader.Close(drainOpenCursors: false);
        Assert.False(activeSources.Succeeded);
        Assert.Equal(BrowserCloseRefusal.ReloadSourcesStillActive, activeSources.Refusal);
        Assert.False(activeSources.ReloadSourcesEnded);
        Assert.False(activeSources.LeaseReleaseObserved);

        // 3. Controlled close with drain closes all cursors, releases reload sources, closes handle & releases lease.
        bool leaseReleased = false;
        BrowserCloseObservation closed = reader.Close(
            drainOpenCursors: true,
            closeBackendHandle: () => rig.RawBackend!.Close(),
            releaseLease: () => leaseReleased = true);
        Assert.True(closed.Succeeded);
        Assert.True(closed.AcceptedRequestsDrained);
        Assert.True(closed.ReloadSourcesEnded);
        Assert.True(closed.HandleCloseObserved);
        Assert.True(closed.LeaseReleaseObserved);
        Assert.True(leaseReleased);
        Assert.True(reader.IsClosed);
        Assert.True(c1.IsClosed);
        Assert.True(c2.IsClosed);
        Assert.Equal(0, reader.Cursors.ActiveCursorCount);
        Assert.Equal(0, rig.FileSession.RetainedReloadSourceCount);
        Assert.Equal(0, rig.CacheSession.Cache.Counters.TotalPins);
        Assert.Equal(0, budget.Snapshot().QueryStateBytes);

        // 4. Every post-close operation refuses cleanly with SessionClosed.
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, reader.TryOpenTableCursor("T1").Failure?.Kind);
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, reader.TryOpenPopulationCursor("T1").Failure?.Kind);
        Assert.False(reader.Catalog.TryReadSavedQueries(out _, out BrowserReaderFailure? qFail));
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, qFail?.Kind);
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, c1.MoveNext().Failure?.Kind);
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, c1.Read("ID").Failure?.Kind);
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, c1.GetBookmark().Failure?.Kind);
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, c2.MoveNext().Failure?.Kind);
        Assert.Equal(BrowserReaderFailureKind.SessionClosed, c2.Read("ID").Failure?.Kind);

        // 5. Repeat close returns SessionAlreadyClosed cleanly.
        BrowserCloseObservation again = reader.Close();
        Assert.False(again.Succeeded);
        Assert.Equal(BrowserCloseRefusal.SessionAlreadyClosed, again.Refusal);
    }

    [Fact]
    public void CooperatingReaderFallback_StaleEntryIncarnation_And_LeaseRelease_RefuseColdReadsCleanly()
    {
        byte[] bytes = NativeFixtures.Read(BigAccdb);
        ulong liveIncarnation = 42;

        using BrowserTestRig rig = CreateBrowserRig(
            bytes,
            TestBrowserRoute.CooperatingReaderFallback,
            frameCount: 4,
            incarnation: 42,
            liveIncarnationProvider: () => liveIncarnation);

        using BrowserDatabaseReader reader = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!;
        using BrowserTableCursor cursor = reader.TryOpenTableCursor("Big").Cursor!;
        Assert.Equal(1, cursor.Read("ID").Value.Integer);

        // Entry is removed/recreated under the cooperating reader -> incarnation bumps -> cold page read fails with NotReadableError / SessionRevoked!
        liveIncarnation = 43;
        BrowserMoveResult staleMove = cursor.MoveLast();
        Assert.False(staleMove.Succeeded);
        Assert.Equal(BrowserReaderFailureKind.SessionRevoked, staleMove.Failure?.Kind);
        Assert.Equal(BrowserLoadFailureKind.StaleFileSource, staleMove.Failure?.StorageFailure);
    }

    [Fact]
    public void Regression_Gate4_StaleTraversalFailure_UniqueReloadSourceIds_And_LinearReadTransferFailureClassification()
    {
        // 1. Finding #1: Stale _scan.LastFailure does NOT poison subsequent Move(0) or SetIndex + indexed moves.
        byte[] bigBytes = NativeFixtures.Read(BigAccdb);
        using (BrowserTestRig rig = CreateBrowserRig(bigBytes, TestBrowserRoute.DirectPreparedHandle, frameCount: 4))
        using (BrowserDatabaseReader reader = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!)
        using (BrowserTableCursor cursor = reader.TryOpenTableCursor("Big").Cursor!)
        {
            // Inject a short-read fault on Big's last owned data page (0xB5 from ACE bookmark 0db50000) so MoveLast fails in storage order.
            rig.RawBackend!.ReadFaultHook = (offset, _) => offset == 0xB5UL * PageSize
                ? BrowserPrimitiveResult.OkTransfer(128, (ulong)bigBytes.Length)
                : null;

            BrowserMoveResult failedLast = cursor.MoveLast();
            Assert.False(failedLast.Succeeded);

            // Clear fault: switching to PK index and navigating must NOT be poisoned by prior _scan.LastFailure!
            rig.RawBackend.ReadFaultHook = null;
            string pkName = cursor.Table.LogicalIndexes.Single(i => i.IndexType == D.IndexDescriptor.PrimaryKeyType).Name;
            Assert.True(cursor.SetIndex(pkName).Succeeded);
            Assert.True(cursor.MoveNext().Succeeded);
            Assert.Equal(2, cursor.Read("ID").Value.Integer);
            Assert.False(cursor.SetIndex("NO_SUCH_INDEX").Succeeded);
            Assert.DoesNotContain("truncated", cursor.SetIndex("NO_SUCH_INDEX").Failure!.Detail, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Finding #3: Two BrowserCursorSession instances sharing one BrowserFileSession get distinct reload source IDs.
        byte[] t1Bytes = NativeFixtures.Read(T1Accdb);
        using (BrowserTestRig rig = CreateBrowserRig(t1Bytes, TestBrowserRoute.DirectPreparedHandle, frameCount: 16))
        using (BrowserDatabaseReader r1 = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!)
        using (BrowserDatabaseReader r2 = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!)
        {
            BrowserTableCursor c1 = r1.TryOpenTableCursor("T1").Cursor!;
            BrowserTableCursor c2 = r2.TryOpenTableCursor("T1").Cursor!;
            Assert.Equal(2, rig.FileSession.RetainedReloadSourceCount);

            c1.Dispose();
            Assert.Equal(1, rig.FileSession.RetainedReloadSourceCount);

            c2.Dispose();
            Assert.Equal(0, rig.FileSession.RetainedReloadSourceCount);
        }

        // 3. Finding #5: TryReadPageIntoLinearMemory classifies BrowserRead.* transfer failures as storage/format (not LinearMemoryViewInvalid).
        VersionedLinearMemoryBuffer linear = new(initialPages: 2, declaredMaxPages: 4, mode: WasmMemoryBufferMode.FixedLength);
        using (BrowserTestRig rig = CreateBrowserRig(t1Bytes, TestBrowserRoute.DirectPreparedHandle, frameCount: 8, linearMemory: linear))
        using (BrowserDatabaseReader reader = BrowserDatabaseReader.TryOpen(rig.CacheSession).Reader!)
        {
            rig.RawBackend!.ReadFaultHook = (_, _) => BrowserPrimitiveResult.OkTransfer(100, (ulong)t1Bytes.Length);
            bool ok = reader.Cursors.TryReadPageIntoLinearMemory(1, 0x1000, out _, out _, out BrowserReaderFailure? readFail);
            Assert.False(ok);
            Assert.NotNull(readFail);
            Assert.NotEqual(BrowserReaderFailureKind.LinearMemoryViewInvalid, readFail!.Kind);
            Assert.StartsWith("BrowserRead.", readFail.Code, StringComparison.Ordinal);
        }
    }
}
