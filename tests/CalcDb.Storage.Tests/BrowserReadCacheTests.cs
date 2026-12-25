using System.Text;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Acceptance tests for W-03/browser-read-cache (II-14 §§10–12, §38; II-16 §§16, 23; II-03 §§3–5):
/// T-PAGER-04/05/09/10/15 over real <see cref="BrowserPositionedFile"/> (direct, broker, and cooperating-reader routes),
/// T-PLAT-04/08/15/16, F-165, WASM-DIRECT, WASM-MAILBOX, WASM-MEMORY, WASM-BROKER-LOSS, VIEW-ADMIT, and II-14 §12 metrics.
/// Explicitly marked <see cref="BrowserVerificationOrigin.ConstructedModel"/> (<c>IsObservedBrowserRuntime = false</c>).
/// </summary>
public sealed class BrowserReadCacheTests
{
    private const int PageSize = 4096;
    private const int WaitTimeoutMs = 30_000;
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromMilliseconds(WaitTimeoutMs);

    private static Task StartLongRunning(Action work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task<T> StartLongRunning<T>(Func<T> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Deterministic backend wrapper to pause/observe real BrowserPositionedFile reads for T-PAGER-04/05 schedules.</summary>
    private sealed class GatedBrowserBackend(IBrowserSyncHandleBackend inner) : IBrowserSyncHandleBackend
    {
        public ManualResetEventSlim ReadEntered { get; } = new(false);
        public ManualResetEventSlim? Gate { get; set; }
        public ulong? GatePageOffset { get; set; }
        public int ReadCount { get; private set; }

        public string BackendHandleId => inner.BackendHandleId;
        public BrowserVerificationOrigin VerificationOrigin => inner.VerificationOrigin;
        public string ModeRequested => inner.ModeRequested;
        public string ModeEffective => inner.ModeEffective;
        public bool IsClosed => inner.IsClosed;

        public BrowserPrimitiveResult Read(ulong offset, Span<byte> destination)
        {
            ReadCount++;
            if (Gate is not null && (GatePageOffset is null || GatePageOffset.Value == offset))
            {
                ReadEntered.Set();
                Gate.Wait(WaitTimeout);
            }
            return inner.Read(offset, destination);
        }

        public BrowserPrimitiveResult Write(ulong offset, ReadOnlySpan<byte> source) => inner.Write(offset, source);
        public BrowserPrimitiveResult Flush() => inner.Flush();
        public BrowserPrimitiveResult GetSize() => inner.GetSize();
        public BrowserPrimitiveResult Truncate(ulong newSize) => inner.Truncate(newSize);
        public BrowserPrimitiveResult Close() => inner.Close();
        public void Dispose() => inner.Dispose();
    }

    private sealed class BrokerHarness : IDisposable
    {
        public required BrowserMailbox Mailbox { get; init; }
        public required BrowserMount Mount { get; init; }
        public required BrokerHandleTable HandleTable { get; init; }
        public required BrowserLifecycleSupervisor Supervisor { get; init; }
        public required BrowserStorageBroker Broker { get; init; }
        public required BrowserMailboxTransferClient Client { get; init; }
        public required BrowserFileSession Session { get; init; }
        public required BrowserPositionedFile File { get; init; }
        public required InMemoryBrowserBackend RawBackend { get; init; }
        public required BrokerHandle Handle { get; init; }

        public void Dispose()
        {
            File.Dispose();
            RawBackend.Dispose();
        }
    }

    private static byte[] CreatePatternPages(int pageCount, int trailingPartialBytes = 0)
    {
        byte[] bytes = new byte[(pageCount * PageSize) + trailingPartialBytes];
        for (int p = 0; p < pageCount; p++)
        {
            Span<byte> page = bytes.AsSpan(p * PageSize, PageSize);
            page.Fill((byte)((p * 17 + 3) & 0xFF));
            page[0] = (byte)(p & 0xFF);
            page[1] = (byte)((p >> 8) & 0xFF);
            page[PageSize - 1] = (byte)((p + 0x5A) & 0xFF);
        }
        if (trailingPartialBytes > 0)
        {
            bytes.AsSpan(pageCount * PageSize, trailingPartialBytes).Fill(0xEE);
        }
        return bytes;
    }

    private static (BrowserFileSession Session, BrowserPositionedFile File, InMemoryBrowserBackend Backend) CreateDirectFile(
        byte[] image,
        ulong incarnation = 11,
        BrowserAccessRights rights = BrowserAccessRights.ReadWrite,
        IBrowserSyncHandleBackend? wrappedBackend = null)
    {
        InMemoryBrowserBackend raw = new("direct-handle-1", image, modeRequested: rights == BrowserAccessRights.ReadOnly ? "read-only" : "readwrite");
        IBrowserSyncHandleBackend backend = wrappedBackend ?? raw;
        EntryBinding binding = new(
            "opfs-main:1/work/sample.accdb",
            "work/sample.accdb",
            incarnation,
            BrowserRouteKind.DirectPreparedHandle,
            rights,
            BrowserAdmissionProfile.ExclusiveDirect,
            handleModeRequested: rights == BrowserAccessRights.ReadOnly ? "read-only" : "readwrite",
            handleModeEffective: rights == BrowserAccessRights.ReadOnly ? "read-only" : "readwrite");
        BrowserFileSession session = new(incarnation, binding, BrowserFaultProfile.ConservativeConstructedModel(), (ulong)image.Length);
        BrowserPositionedFile file = BrowserPositionedFile.CreateDirect(session, backend);
        return (session, file, raw);
    }

    private static BrokerHarness CreateBrokerFile(
        byte[] image,
        int arenaCapacity = PageSize,
        ulong incarnation = 22,
        bool supportsReturnError = false,
        bool dispatchBrokerAsync = true,
        Func<IBrowserSyncHandleBackend, IBrowserSyncHandleBackend>? wrapBackend = null)
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel() with
        {
            SupportsReturnErrorExit = supportsReturnError,
            WaitObservationInterval = TimeSpan.FromMilliseconds(2),
        };

        BrowserMailbox mailbox = new(sessionGeneration: 1, sessionNonce: 9001, arenaCapacity: arenaCapacity);
        BrowserMount mount = new("opfs-main", "https://app.dnacalc.local", "/opfs/root", mountIncarnation: 1);
        mount.AdmitEntry("work/sample.accdb", BrowserAccessRights.ReadWrite);
        BrokerHandleTable table = new(sessionNonce: 9001, maxSlots: 16);
        BrowserLifecycleSupervisor supervisor = new("caller-w1", "broker-w1", mailbox, profile);
        BrowserStorageBroker broker = new(mailbox, mount, table, profile, supervisor: supervisor);

        InMemoryBrowserBackend rawBackend = new("broker-handle-1", image, modeRequested: "readwrite");
        IBrowserSyncHandleBackend effectiveBackend = wrapBackend is not null ? wrapBackend(rawBackend) : rawBackend;

        EntryBinding binding = new(
            "opfs-main:1/work/sample.accdb",
            "work/sample.accdb",
            incarnation,
            BrowserRouteKind.BrokerOwnedHandle,
            BrowserAccessRights.ReadWrite,
            BrowserAdmissionProfile.ExclusiveBroker,
            handleModeRequested: "readwrite",
            handleModeEffective: "readwrite");

        Assert.True(table.TryReserveSlot(1, out BrokerHandleReservation? res, out _));
        BrokerHandle handle = table.BindReservedSlot(res!, binding, effectiveBackend);

        BrowserFileSession session = new(incarnation, binding, profile, (ulong)image.Length);
        supervisor.RegisterSession(session);

        BrowserMailboxTransferClient client = new(
            mailbox,
            supervisor,
            sendWakeHint: (sessGen, reqGen) =>
            {
                if (dispatchBrokerAsync)
                {
                    _ = StartLongRunning(() => broker.OnBrokerWake(mailbox, sessGen, reqGen));
                }
                else
                {
                    broker.OnBrokerWake(mailbox, sessGen, reqGen);
                }
                return true;
            },
            autoPollSupervisorInCaller: true);

        BrowserPositionedFile file = BrowserPositionedFile.CreateBrokered(session, client, handle, arenaCapacity);
        return new BrokerHarness
        {
            Mailbox = mailbox,
            Mount = mount,
            HandleTable = table,
            Supervisor = supervisor,
            Broker = broker,
            Client = client,
            Session = session,
            File = file,
            RawBackend = rawBackend,
            Handle = handle,
        };
    }

    [Fact]
    public void T_PLAT_04_WASM_DIRECT_DirectReadCacheReadsHeaderWithCodecAndDataPage_WarmHitsAvoidCrossings()
    {
        byte[] image = CreatePatternPages(20);
        // Page 0 masked header witness (XOR mask over [0x18, 0x20)).
        byte[] mask = [0x86, 0xFB, 0xEC, 0x37, 0x5D, 0x44, 0x9C, 0xFA];
        byte[] headerPlain = Encoding.ASCII.GetBytes("ACE-HDR!");
        for (int i = 0; i < mask.Length; i++)
        {
            image[0x18 + i] = (byte)(headerPlain[i] ^ mask[i]);
        }
        // Page 17 witness byte at offset 0xFFB.
        image[(17 * PageSize) + 0xFFB] = 0x2A;

        var (_, file, backend) = CreateDirectFile(image, incarnation: 7);
        using (file)
        using (backend)
        using (BrowserReadCacheSession session = new(
            file,
            PageSize,
            frameCount: 4,
            codec: new MaskedRangeCodec(pageNumber: 0, start: 0x18, mask)))
        {
            Assert.Equal(BrowserVerificationOrigin.ConstructedModel, session.VerificationOrigin);
            Assert.False(session.IsObservedBrowserRuntime);
            Assert.Equal(file.Identity, session.Cache.Identity);

            // Cold load page 0 + decode into separate buffer without altering shared frame.
            using (PagePin p0 = session.Pin(0).Pin!)
            {
                byte[] decoded = new byte[PageSize];
                Assert.True(session.TryDecode(p0, decoded, out _));
                Assert.Equal("ACE-HDR!", Encoding.ASCII.GetString(decoded, 0x18, 8));
                // Pinned shared frame still holds stored masked bytes (II-03 §1.2).
                Assert.NotEqual(headerPlain[0], p0.Bytes[0x18]);
            }

            // Cold load page 17 without reading pages 1..16.
            using (PagePin p17 = session.Pin(17).Pin!)
            {
                Assert.Equal(0x2A, p17.Bytes[0xFFB]);
            }

            Assert.Equal(2, backend.ReadCalls);

            // Warm loop via PageHold and direct Cache.Pin: zero extra storage crossings, zero mailbox copies (II-14 §12).
            using (PageHold hold = session.CreatePageHold())
            {
                for (int i = 0; i < 25; i++)
                {
                    PinResult held = hold.Get(17);
                    Assert.True(held.Succeeded);
                    Assert.Equal(0x2A, held.Pin!.Bytes[0xFFB]);
                }
                Assert.Equal(1, hold.Pins);
            }
            for (int i = 0; i < 10; i++)
            {
                using PagePin hit = session.Pin(0).Pin!;
                Assert.Equal(image[0x18], hit.Bytes[0x18]);
            }

            Assert.Equal(2, backend.ReadCalls);
            BrowserStorageCrossingSnapshot metrics = session.SnapshotMetrics();
            Assert.Equal(BrowserVerificationOrigin.ConstructedModel, metrics.VerificationOrigin);
            Assert.False(metrics.IsObservedBrowserRuntime);
            Assert.Equal(2, metrics.PageMisses);
            Assert.Equal(2, metrics.SuccessfulLoads);
            Assert.Equal(2, metrics.DirectReadCrossings);
            Assert.Equal(0, metrics.BrokerCrossings);
            Assert.Equal(0, metrics.ExplicitMailboxBytesCopied);
            Assert.Equal(11, metrics.WarmCacheHits); // 1 PageHold pin + 10 page-0 pins
            Assert.Empty(session.Cache.CheckConservation().Violations);
            Assert.True(session.Cache.CheckConservation().Quiescent);
        }
    }

    [Fact]
    public void DirectReadCache_ShortRead_TruncatedLastPage_WrongIncarnation_NeverPublishFrame()
    {
        byte[] image = CreatePatternPages(4, trailingPartialBytes: 1200);
        var (_, file, backend) = CreateDirectFile(image, incarnation: 31);
        using (file)
        using (backend)
        using (BrowserReadCacheSession session = new(file, PageSize, frameCount: 4))
        {
            // 1. Final partial page (page 4 has only 1200 bytes) fails without publishing.
            PinResult partial = session.Pin(4);
            Assert.Equal(PinFailureKind.LoadFailed, partial.Failure);
            Assert.False(session.Cache.IsResident(session.Cache.CurrentImage(4)));
            Assert.Equal(BrowserLoadFailureKind.BeyondExtent, session.Source.LastFailureDetail?.FailureKind);

            // 2. Short read fault on an in-extent page (page 2 returns 1536 bytes) fails without publishing.
            backend.ReadFaultHook = (offset, _) => offset == 2UL * PageSize
                ? BrowserPrimitiveResult.OkTransfer(1536, (ulong)image.Length)
                : null;

            PinResult shortRead = session.Pin(2);
            Assert.Equal(PinFailureKind.LoadFailed, shortRead.Failure);
            Assert.False(session.Cache.IsResident(session.Cache.CurrentImage(2)));
            Assert.Equal(BrowserLoadFailureKind.ShortRead, session.Source.LastFailureDetail?.FailureKind);

            // 3. Wrong file incarnation refused before any backend read (both at PageCache and directly at BrowserPageSource).
            int readsBeforeWrongInc = backend.ReadCalls;
            ImageId wrongInc = new(new PageObject(FileIncarnation: 999, PageNumber: 1, AllocationIncarnation: 0), 0);
            PinResult cacheIncRes = session.Pin(wrongInc);
            Assert.Equal(PinFailureKind.NoSource, cacheIncRes.Failure);

            PageCache mismatchedCache = new(session.Source, fileIncarnation: file.Incarnation + 1000, PageSize, 2);
            PinResult sourceIncRes = mismatchedCache.Pin(1);
            Assert.Equal(PinFailureKind.LoadFailed, sourceIncRes.Failure);
            Assert.Equal(BrowserLoadFailureKind.IncarnationMismatch, session.Source.LastFailureDetail?.FailureKind);
            Assert.Equal(readsBeforeWrongInc, backend.ReadCalls);

            // 4. Subsequent valid page still loads cleanly into rebound frame.
            backend.ReadFaultHook = null;
            using (PagePin ok = session.Pin(1).Pin!)
            {
                Assert.Equal(1, ok.Bytes[0]);
            }

            BrowserStorageCrossingSnapshot m = session.SnapshotMetrics();
            Assert.Equal(1, m.ShortReadCalls);
            Assert.Equal(3, m.FailedCalls);
            Assert.Equal(1, m.SuccessfulLoads);
            Assert.Empty(session.Cache.CheckConservation().Violations);
            Assert.True(session.Cache.CheckConservation().Quiescent);
        }
    }

    [Fact]
    public async Task WASM_MAILBOX_BrokerReadCache_MeasuresExactMailboxBytes_ChunkSplitting_AndQueueOccupancy()
    {
        byte[] image = CreatePatternPages(10);

        // Part A: 4096-byte arena: m page misses copy exactly m * P bytes; warm hits incur 0 broker crossings (II-14 §12).
        using (BrokerHarness harness = CreateBrokerFile(image, arenaCapacity: PageSize, incarnation: 44))
        using (BrowserReadCacheSession session = new(
            harness.File,
            PageSize,
            frameCount: 8,
            brokerMailbox: harness.Mailbox,
            supervisor: harness.Supervisor))
        {
            const int m = 4;
            for (ulong p = 0; p < m; p++)
            {
                using PagePin pin = session.Pin(p).Pin!;
                Assert.Equal((byte)p, pin.Bytes[0]);
            }

            BrowserStorageCrossingSnapshot afterMisses = session.SnapshotMetrics();
            Assert.Equal(m, afterMisses.PageMisses);
            Assert.Equal(m, afterMisses.SuccessfulLoads);
            Assert.Equal(m, afterMisses.BrokerReadCrossings);
            Assert.Equal(m, afterMisses.BrokerExtentCrossings);
            Assert.Equal(m * 2, afterMisses.BrokerCrossings);
            Assert.Equal((long)m * PageSize, afterMisses.ExplicitMailboxBytesCopied);

            // 20 warm cache hits: ZERO additional broker crossings or mailbox copy bytes.
            for (int r = 0; r < 5; r++)
            {
                for (ulong p = 0; p < m; p++)
                {
                    using PagePin hit = session.Pin(p).Pin!;
                    Assert.Equal((byte)p, hit.Bytes[0]);
                }
            }

            BrowserStorageCrossingSnapshot afterHits = session.SnapshotMetrics();
            Assert.Equal(20, afterHits.WarmCacheHits);
            Assert.Equal(afterMisses.BrokerCrossings, afterHits.BrokerCrossings);
            Assert.Equal(afterMisses.ExplicitMailboxBytesCopied, afterHits.ExplicitMailboxBytesCopied);
            Assert.Empty(session.Cache.CheckConservation().Violations);
        }

        // Part B: 1024-byte mailbox arena splits a 4096-byte page into 4 sequential chunks cleanly.
        using (BrokerHarness smallArena = CreateBrokerFile(image, arenaCapacity: 1024, incarnation: 45))
        using (BrowserReadCacheSession session = new(
            smallArena.File,
            PageSize,
            frameCount: 4,
            brokerMailbox: smallArena.Mailbox,
            supervisor: smallArena.Supervisor))
        {
            using (PagePin pin = session.Pin(6).Pin!)
            {
                Assert.Equal(6, pin.Bytes[0]);
                Assert.Equal((byte)((6 + 0x5A) & 0xFF), pin.Bytes[PageSize - 1]);
            }
            BrowserStorageCrossingSnapshot m = session.SnapshotMetrics();
            Assert.Equal(1, m.PageMisses);
            Assert.Equal(PageSize, m.ExplicitMailboxBytesCopied);
            Assert.Equal(1, m.BrokerExtentCrossings);
            Assert.Equal(4, m.BrokerReadCrossings); // 4 sequential 1024-byte mailbox round-trips for a 4096-byte page (II-14 §12)
            Assert.Equal(4, smallArena.RawBackend.ReadCalls); // 4 sequential 1024-byte chunks at the backend
        }

        // Part C: Concurrent misses on DIFFERENT pages queue on the single-slot broker mailbox without PreSubmissionRejected.
        ManualResetEventSlim releaseFirst = new(false);
        ManualResetEventSlim enteredFirst = new(false);
        using (BrokerHarness concurrent = CreateBrokerFile(
            image,
            arenaCapacity: PageSize,
            incarnation: 46,
            wrapBackend: raw => new GatedBrowserBackend(raw) { Gate = releaseFirst, GatePageOffset = 0 }))
        using (BrowserReadCacheSession session = new(
            concurrent.File,
            PageSize,
            frameCount: 8,
            brokerMailbox: concurrent.Mailbox,
            supervisor: concurrent.Supervisor))
        {
            concurrent.Broker.OnAfterClaimForTest = claimed =>
            {
                if (claimed.Operation == BrowserMailboxOp.Read && claimed.FileOffset == 0)
                {
                    enteredFirst.Set();
                }
            };

            Task<PinResult> t0 = StartLongRunning(() => session.Pin(0));
            Assert.True(enteredFirst.Wait(WaitTimeoutMs));

            Task<PinResult> t1 = StartLongRunning(() => session.Pin(1));
            Task<PinResult> t2 = StartLongRunning(() => session.Pin(2));
            Assert.True(SpinWait.SpinUntil(() => session.Crossings.CurrentBrokerQueueOccupancy >= 3, WaitTimeoutMs));

            releaseFirst.Set();
            PinResult[] results = await Task.WhenAll(t0, t1, t2).WaitAsync(WaitTimeout);
            Assert.All(results, r => Assert.True(r.Succeeded, r.Detail));
            foreach (PinResult r in results)
            {
                r.Pin!.Dispose();
            }

            BrowserStorageCrossingSnapshot metrics = session.SnapshotMetrics();
            Assert.True(metrics.PeakBrokerQueueOccupancy >= 3);
            Assert.Equal(0, metrics.CurrentBrokerQueueOccupancy);
            Assert.Equal(3, metrics.SuccessfulLoads);
            Assert.Equal(0, metrics.FailedCalls);
            Assert.Empty(session.Cache.CheckConservation().Violations);
        }
    }

    [Fact]
    public void CooperatingReaderFallback_ChargesArrayBufferCopies_RefusesReloadAfterGrantReleaseOrIncarnationChange()
    {
        byte[] image = CreatePatternPages(6);
        using InMemoryBrowserBackend backing = new("opfs-backing", image, modeRequested: "readwrite");
        CooperatingWebLockCoordinator lockCoord = new("opfs:partition-1");

        RetainedReaderSource retained = new(
            "opfs-main:1/work/readonly.accdb",
            capturedIncarnation: backing.CurrentIncarnation,
            currentIncarnationProvider: () => backing.CurrentIncarnation,
            sliceReader: (off, dest) => backing.Read(off, dest));

        CooperatingLockGrantResult grantRes = lockCoord.TryAcquire(
            "opfs:partition-1",
            "opfs-main:1/work/readonly.accdb",
            ownerId: "reader-1",
            CooperatingLockMode.Shared,
            CooperatingHostOperation.ReaderSession,
            readerSource: retained);
        Assert.True(grantRes.Granted);
        using CooperatingLockGrant grant = grantRes.Grant!;

        using CooperatingReaderHandleBackend readerBackend = new(
            "coop-reader-1",
            grant,
            retained,
            extentProvider: () => (ulong)backing.SnapshotBytes().Length,
            liveIncarnationProvider: () => backing.CurrentIncarnation);

        EntryBinding binding = new(
            "opfs-main:1/work/readonly.accdb",
            "work/readonly.accdb",
            entryIncarnation: 1,
            BrowserRouteKind.DirectPreparedHandle,
            BrowserAccessRights.ReadOnly,
            BrowserAdmissionProfile.CooperatingReaderFallback,
            handleModeRequested: "read-only",
            handleModeEffective: "cooperating-file-reader-sync");

        BrowserFileSession fileSession = new(
            fileIncarnation: 1,
            binding,
            BrowserFaultProfile.ConservativeConstructedModel(),
            (ulong)image.Length,
            lease: grant);

        BrowserMemoryBudget budget = new(new BrowserMemoryLimits
        {
            MaxLinearBytes = 1024 * 1024,
            MaxHostBytes = 64 * 1024,
            PageSize = PageSize,
        });

        using BrowserPositionedFile positioned = BrowserPositionedFile.CreateDirect(fileSession, readerBackend);
        using BrowserReadCacheSession cacheSession = new(positioned, PageSize, frameCount: 4, memoryBudget: budget);

        // Read page 0 and page 1: charges extra FileReaderSync ArrayBuffer allocation/copy in crossings and host peak.
        using (PagePin p0 = cacheSession.Pin(0).Pin!)
        {
            Assert.Equal(0, p0.Bytes[0]);
        }
        using (PagePin p1 = cacheSession.Pin(1).Pin!)
        {
            Assert.Equal(1, p1.Bytes[0]);
        }

        BrowserStorageCrossingSnapshot snap = cacheSession.SnapshotMetrics();
        Assert.Equal(2, snap.CooperatingReaderCrossings);
        Assert.Equal(2, snap.FileReaderSyncArrayBufferCopies);
        Assert.Equal(2 * PageSize, snap.FileReaderSyncArrayBufferBytesCopied);
        Assert.Equal(2, readerBackend.ArrayBufferAllocationCount);
        Assert.Equal(PageSize, snap.PeakHostMemoryBytes); // Transient BrowserApiTemporaries charged & released per load
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);

        // Remove/recreate entry (incarnation advances): 1st AND 2nd cold reloads both fail with StaleFileSource / NotReadableError (T-PLAT-19).
        backing.SimulateRemoveAndRecreate(CreatePatternPages(6));
        PinResult staleReload = cacheSession.Pin(2);
        Assert.Equal(PinFailureKind.LoadFailed, staleReload.Failure);
        Assert.Equal(BrowserLoadFailureKind.StaleFileSource, cacheSession.Source.LastFailureDetail?.FailureKind);
        Assert.False(cacheSession.Cache.IsResident(cacheSession.Cache.CurrentImage(2)));

        PinResult secondStaleReload = cacheSession.Pin(4);
        Assert.Equal(PinFailureKind.LoadFailed, secondStaleReload.Failure);
        Assert.Equal(BrowserLoadFailureKind.StaleFileSource, cacheSession.Source.LastFailureDetail?.FailureKind);
        Assert.False(cacheSession.Cache.IsResident(cacheSession.Cache.CurrentImage(4)));

        // Releasing the cooperating Web Lock grant prevents any reload even though pages 0 & 1 are hot in cache (II-14 §9).
        grant.Release();
        PinResult afterRelease = cacheSession.Pin(3);
        Assert.Equal(PinFailureKind.LoadFailed, afterRelease.Failure);
        Assert.Equal(BrowserLoadFailureKind.LeaseExpiredOrReleased, cacheSession.Source.LastFailureDetail?.FailureKind);
        Assert.False(cacheSession.Cache.IsResident(cacheSession.Cache.CurrentImage(3)));

        // Registering a new ReadView after lease release is also refused cleanly.
        ViewResult viewAfterRelease = cacheSession.RegisterView();
        Assert.Equal(ViewFailureKind.SessionClosed, viewAfterRelease.Failure);
        Assert.Empty(cacheSession.Cache.CheckConservation().Violations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T_PAGER_04_TwoConcurrentMissesShareOneLoadWithIndependentPins_OverDirectAndBroker(bool useBroker)
    {
        byte[] image = CreatePatternPages(8);
        using ManualResetEventSlim gate = new(false);
        GatedBrowserBackend? gated = null;

        BrowserReadCacheSession session;
        IDisposable owner;
        if (!useBroker)
        {
            InMemoryBrowserBackend raw = new("direct-p04", image);
            gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 5UL * PageSize };
            var (_, file, _) = CreateDirectFile(image, incarnation: 101, wrappedBackend: gated);
            session = new BrowserReadCacheSession(file, PageSize, frameCount: 4, ownsFile: true);
            owner = raw;
        }
        else
        {
            BrokerHarness harness = CreateBrokerFile(
                image,
                incarnation: 102,
                wrapBackend: raw =>
                {
                    gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 5UL * PageSize };
                    return gated;
                });
            session = new BrowserReadCacheSession(
                harness.File,
                PageSize,
                frameCount: 4,
                brokerMailbox: harness.Mailbox,
                supervisor: harness.Supervisor);
            owner = harness;
        }

        using (owner)
        using (session)
        {
            Task<PinResult> leader = StartLongRunning(() => session.Pin(5));
            Assert.True(gated!.ReadEntered.Wait(WaitTimeoutMs));

            Task<PinResult> waiter = StartLongRunning(() => session.Pin(5));
            Assert.True(SpinWait.SpinUntil(() => session.Cache.Counters.CoalescedWaits == 1, WaitTimeoutMs));

            gate.Set();
            PinResult[] both = await Task.WhenAll(leader, waiter).WaitAsync(WaitTimeout);
            Assert.True(both[0].Succeeded);
            Assert.True(both[1].Succeeded);
            Assert.Equal(1, gated.ReadCount);
            Assert.Equal(1, session.Cache.Counters.Loads);
            Assert.Equal(1, session.Crossings.PageMisses);
            Assert.NotSame(both[0].Pin, both[1].Pin);
            Assert.Equal(both[0].Pin!.Frame, both[1].Pin!.Frame);
            Assert.Equal(5, both[0].Pin!.Bytes[0]);
            Assert.Equal(2, session.Cache.Counters.TotalPins);

            both[0].Pin!.Dispose();
            Assert.Equal(1, session.Cache.Counters.TotalPins);
            Assert.Equal((byte)((5 + 0x5A) & 0xFF), both[1].Pin!.Bytes[PageSize - 1]);
            both[1].Pin!.Dispose();

            Assert.Empty(session.Cache.CheckConservation().Violations);
            Assert.True(session.Cache.CheckConservation().Quiescent);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T_PAGER_05_FirstWaiterCancelDoesNotCancelSecondWaiter_AllCancelSettlesBeforeFrameReuse(bool useBroker)
    {
        byte[] image = CreatePatternPages(8);

        // Run 1: Leader cancels while second waiter still wants page 3 -> read succeeds for waiter, Cancelled for leader.
        {
            using ManualResetEventSlim gate = new(false);
            GatedBrowserBackend? gated = null;
            IDisposable owner;
            BrowserReadCacheSession session;

            if (!useBroker)
            {
                InMemoryBrowserBackend raw = new("direct-p05-a", image);
                gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 3UL * PageSize };
                var (_, file, _) = CreateDirectFile(image, incarnation: 201, wrappedBackend: gated);
                session = new BrowserReadCacheSession(file, PageSize, frameCount: 4, ownsFile: true);
                owner = raw;
            }
            else
            {
                BrokerHarness harness = CreateBrokerFile(
                    image,
                    incarnation: 202,
                    wrapBackend: raw =>
                    {
                        gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 3UL * PageSize };
                        return gated;
                    });
                session = new BrowserReadCacheSession(harness.File, PageSize, frameCount: 4, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor);
                owner = harness;
            }

            using (owner)
            using (session)
            {
                using CancellationTokenSource leaderCts = new();
                Task<PinResult> leader = StartLongRunning(() => session.Pin(3, cancellation: leaderCts.Token));
                Assert.True(gated!.ReadEntered.Wait(WaitTimeoutMs));

                Task<PinResult> waiter = StartLongRunning(() => session.Pin(3));
                Assert.True(SpinWait.SpinUntil(() => session.Cache.Counters.CoalescedWaits == 1, WaitTimeoutMs));

                leaderCts.Cancel();
                gate.Set();

                PinResult[] results = await Task.WhenAll(leader, waiter).WaitAsync(WaitTimeout);
                Assert.Equal(PinFailureKind.Cancelled, results[0].Failure);
                Assert.True(results[1].Succeeded);
                Assert.Equal(3, results[1].Pin!.Bytes[0]);
                results[1].Pin!.Dispose();
                Assert.Empty(session.Cache.CheckConservation().Violations);
            }
        }

        // Run 2: Both owners cancel on a 1-frame cache -> frame stays owned until I/O settles (NoFrame), then reclaimable.
        {
            using ManualResetEventSlim gate = new(false);
            GatedBrowserBackend? gated = null;
            BrokerHarness? brokerHarness = null;
            IDisposable owner;
            BrowserReadCacheSession session;

            if (!useBroker)
            {
                InMemoryBrowserBackend raw = new("direct-p05-b", image);
                gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 4UL * PageSize };
                var (_, file, _) = CreateDirectFile(image, incarnation: 203, wrappedBackend: gated);
                session = new BrowserReadCacheSession(file, PageSize, frameCount: 1, ownsFile: true);
                owner = raw;
            }
            else
            {
                brokerHarness = CreateBrokerFile(
                    image,
                    incarnation: 204,
                    wrapBackend: raw =>
                    {
                        gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 4UL * PageSize };
                        return gated;
                    });
                session = new BrowserReadCacheSession(brokerHarness.File, PageSize, frameCount: 1, brokerMailbox: brokerHarness.Mailbox, supervisor: brokerHarness.Supervisor);
                owner = brokerHarness;
            }

            using (owner)
            using (session)
            {
                using CancellationTokenSource a = new();
                using CancellationTokenSource b = new();
                Task<PinResult> leader = StartLongRunning(() => session.Pin(4, cancellation: a.Token));
                Assert.True(gated!.ReadEntered.Wait(WaitTimeoutMs));

                Task<PinResult> waiter = StartLongRunning(() => session.Pin(4, cancellation: b.Token));
                Assert.True(SpinWait.SpinUntil(() => session.Cache.Counters.CoalescedWaits == 1, WaitTimeoutMs));

                b.Cancel();
                PinResult rb = await waiter.WaitAsync(WaitTimeout);
                Assert.Equal(PinFailureKind.Cancelled, rb.Failure);

                a.Cancel();
                // While I/O is still in flight, the single frame cannot be stolen by page 5.
                Assert.Equal(PinFailureKind.NoFrame, session.Pin(5).Failure);

                gate.Set();
                PinResult ra = await leader.WaitAsync(WaitTimeout);
                Assert.Equal(PinFailureKind.Cancelled, ra.Failure);

                // Advance the broker's acknowledged cancellation baseline before starting a new outer admitted call
                // (II-14 §8): if the broker transfer wait loop ticked during the cancelled read above, it incremented
                // CancellationGeneration, which would otherwise pre-submission-cancel the fresh Pin(5) call.
                brokerHarness?.Broker.AcknowledgeCancellationBaseline(brokerHarness.Mailbox.LoadCancellationGeneration());

                // After settlement, frame is reclaimable and page 5 succeeds.
                PinResult nextRes = session.Pin(5);
                Assert.True(nextRes.Succeeded, nextRes.Detail);
                using (PagePin next = nextRes.Pin!)
                {
                    Assert.Equal(5, next.Bytes[0]);
                }
                Assert.Empty(session.Cache.CheckConservation().Violations);
                Assert.True(session.Cache.CheckConservation().Quiescent);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T_PAGER_09_10_15_ReuseNonPublicationAfterClose_AllPinnedTermination_AndScanProtection(bool useBroker)
    {
        byte[] image = CreatePatternPages(40);

        // T-PAGER-10 (all frames pinned terminates in bounded probes) + T-PAGER-15 (long scan protects hot page 0)
        {
            IDisposable owner;
            BrowserReadCacheSession session;
            if (!useBroker)
            {
                var (_, file, raw) = CreateDirectFile(image, incarnation: 301);
                session = new BrowserReadCacheSession(file, PageSize, frameCount: 2, ownsFile: true);
                owner = raw;
            }
            else
            {
                BrokerHarness harness = CreateBrokerFile(image, incarnation: 302);
                session = new BrowserReadCacheSession(harness.File, PageSize, frameCount: 2, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor);
                owner = harness;
            }

            using (owner)
            using (session)
            {
                PagePin p1 = session.Pin(1).Pin!;
                PagePin p2 = session.Pin(2).Pin!;
                PinResult p3 = session.Pin(3);
                Assert.Equal(PinFailureKind.NoFrame, p3.Failure);
                Assert.Equal(0, session.Cache.Counters.Evictions);
                Assert.True(session.Cache.Counters.Probes <= 4);

                p1.Dispose();
                using (PagePin ok3 = session.Pin(3).Pin!)
                {
                    Assert.Equal(3, ok3.Bytes[0]);
                }
                p2.Dispose();
                Assert.Empty(session.Cache.CheckConservation().Violations);
            }
        }

        // T-PAGER-15: Long Scan does not displace hot ReuseCandidate page 0.
        {
            IDisposable owner;
            BrowserReadCacheSession session;
            if (!useBroker)
            {
                var (_, file, raw) = CreateDirectFile(image, incarnation: 303);
                session = new BrowserReadCacheSession(file, PageSize, frameCount: 6, scanAllowance: 2, ownsFile: true);
                owner = raw;
            }
            else
            {
                BrokerHarness harness = CreateBrokerFile(image, incarnation: 304);
                session = new BrowserReadCacheSession(harness.File, PageSize, frameCount: 6, scanAllowance: 2, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor);
                owner = harness;
            }

            using (owner)
            using (session)
            {
                for (int i = 0; i < 3; i++)
                {
                    session.Pin(0, AdmissionClass.ReuseCandidate).Pin!.Dispose();
                }

                for (ulong p = 5; p < 35; p++)
                {
                    session.Pin(p, AdmissionClass.Scan).Pin!.Dispose();
                    if (p % 10 == 0)
                    {
                        session.Pin(0, AdmissionClass.ReuseCandidate).Pin!.Dispose();
                    }
                }

                Assert.True(session.Cache.IsResident(session.Cache.CurrentImage(0)));
                Assert.True(session.Cache.Counters.ScanEvictions > 0);
                Assert.Empty(session.Cache.CheckConservation().Violations);
            }
        }

        // T-PAGER-09: Old pin keeps its image across PublishReuse; a load settling after Close does not publish.
        {
            using ManualResetEventSlim gate = new(false);
            GatedBrowserBackend? gated = null;
            IDisposable owner;
            BrowserReadCacheSession session;

            if (!useBroker)
            {
                InMemoryBrowserBackend raw = new("direct-p09", image);
                gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 7UL * PageSize };
                var (_, file, _) = CreateDirectFile(image, incarnation: 305, wrappedBackend: gated);
                session = new BrowserReadCacheSession(file, PageSize, frameCount: 4, ownsFile: true);
                owner = raw;
            }
            else
            {
                BrokerHarness harness = CreateBrokerFile(
                    image,
                    incarnation: 306,
                    wrapBackend: raw =>
                    {
                        gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 7UL * PageSize };
                        return gated;
                    });
                session = new BrowserReadCacheSession(harness.File, PageSize, frameCount: 4, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor);
                owner = harness;
            }

            using (owner)
            using (session)
            {
                // Reuse preserves old pin's image identity.
                PagePin oldPin = session.Pin(2).Pin!;
                session.Cache.PublishReuse(2);
                PagePin freshPin = session.Pin(2).Pin!;
                Assert.NotEqual(oldPin.Image, freshPin.Image);
                Assert.Equal(1UL, freshPin.Image.Page.AllocationIncarnation);
                oldPin.Dispose();
                freshPin.Dispose();

                // Stale completion after Close never publishes into PageCache.
                Task<PinResult> inFlight = StartLongRunning(() => session.Pin(7));
                Assert.True(gated!.ReadEntered.Wait(WaitTimeoutMs));
                session.Close();
                gate.Set();

                PinResult settled = await inFlight.WaitAsync(WaitTimeout);
                Assert.Equal(PinFailureKind.SessionClosed, settled.Failure);
                Assert.False(session.Cache.IsResident(session.Cache.CurrentImage(7)));
                Assert.Equal(PinFailureKind.SessionClosed, session.Pin(8).Failure);
                Assert.Empty(session.Cache.CheckConservation().Violations);
            }
        }
    }

    [Fact]
    public async Task VIEW_ADMIT_ReadViewPreservesUnpinnedBeforeImageAndBlocksFreshAdmissionAcrossBrowserPublication()
    {
        byte[] image = CreatePatternPages(6);
        using BrokerHarness harness = CreateBrokerFile(image, incarnation: 401);
        using BrowserReadCacheSession session = new(
            harness.File,
            PageSize,
            frameCount: 6,
            brokerMailbox: harness.Mailbox,
            supervisor: harness.Supervisor);

        // Register an old ReadView BEFORE page 2 is ever pinned or modified (T-PAGER-18, VIEW-ADMIT).
        ViewResult oldViewRes = session.RegisterView();
        Assert.True(oldViewRes.Succeeded);
        using ReadView oldView = oldViewRes.View!;

        // Prepare a publication that overwrites page 2's byte 0 from 0x02 to 0xFE.
        using PrivateOverlay overlay = session.Cache.CreateOverlay(new LockerId(1));
        Assert.True(overlay.Edit(2, new BytePatch(0, [0xFE])).Succeeded);

        PublicationStart start = session.Cache.BeginPublication(overlay);
        Assert.True(start.Succeeded);
        using PublicationAttempt attempt = start.Attempt!;
        Assert.True(attempt.ClaimAdmission().Succeeded);

        // While ViewAdmissionHold is held, a fresh RegisterView waits rather than bypassing preservation.
        Task<ViewResult> waitingFreshView = StartLongRunning(() => session.RegisterView());
        Assert.True(SpinWait.SpinUntil(() => session.Cache.Counters.AdmissionWaits >= 1, WaitTimeoutMs));
        Assert.False(waitingFreshView.IsCompleted);

        // Complete publication over real brokered BrowserPositionedFile.
        Assert.True(attempt.Run(harness.File).Succeeded);

        ViewResult freshViewRes = await waitingFreshView.WaitAsync(WaitTimeout);
        Assert.True(freshViewRes.Succeeded);
        using ReadView freshView = freshViewRes.View!;

        // Old view resolves and pins preserved before-image (0x02), fresh view resolves new image (0xFE).
        using (PagePin oldPin = oldView.Pin(2).Pin!)
        {
            Assert.Equal(0x02, oldPin.Bytes[0]);
        }
        using (PagePin newPin = freshView.Pin(2).Pin!)
        {
            Assert.Equal(0xFE, newPin.Bytes[0]);
        }
        Assert.Equal(0xFE, harness.RawBackend.SnapshotBytes()[2 * PageSize]);

        // Revoking the browser session refuses subsequent pins and view registrations.
        harness.Session.Revoke("TestRevocation");
        Assert.Equal(PinFailureKind.SessionClosed, session.Pin(0).Failure);
        Assert.Equal(ViewFailureKind.SessionClosed, session.RegisterView().Failure);
        Assert.Empty(session.Cache.CheckConservation().Violations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T_PLAT_08_StaleDoneProtocolFailure_NeverConsumesDoneOrPublishesFrame(bool returnErrorExit)
    {
        byte[] image = CreatePatternPages(4);
        using BrokerHarness harness = CreateBrokerFile(image, incarnation: 501, supportsReturnError: returnErrorExit);

        ResidualOwnerTransferProof proof = new(true, true, true, true, true);
        using BrowserReadCacheSession session = new(
            harness.File,
            PageSize,
            frameCount: 4,
            brokerMailbox: harness.Mailbox,
            supervisor: harness.Supervisor);

        // Let GetExtent succeed, then inject a stale/mismatched Done (wrong RequestGeneration) on Read!
        harness.Broker.OnBeforePublishDoneForTest = claimed =>
        {
            if (claimed.Operation == BrowserMailboxOp.Read)
            {
                BrowserMailboxResponseFields staleDone = new(
                    EchoedRequestGeneration: claimed.RequestGeneration + 99,
                    EchoedSessionGeneration: claimed.SessionGeneration,
                    EchoedHandleSlot: claimed.HandleSlot,
                    EchoedHandleGeneration: claimed.HandleGeneration,
                    TerminalStatus: BrowserMailboxTerminalStatus.Complete,
                    NativeCauseCode: 0,
                    RawBackendByteCount: PageSize,
                    ProvedPrefixBytes: PageSize,
                    ResponseFlags: BrowserMailboxResponseIndicators.HasRawCount | BrowserMailboxResponseIndicators.HasProvedPrefix,
                    PossibleEffect: null,
                    OperationResultOrHandlePacked: 0UL);
                byte[] poisoned = new byte[PageSize];
                Array.Fill(poisoned, (byte)0xDE);
                harness.Mailbox.InjectConstructedDoneForTest(in staleDone, poisoned);
                if (returnErrorExit)
                {
                    // Supervisor polls with ReturnError + complete transfer proof once Protocol is requested.
                    _ = StartLongRunning(() =>
                    {
                        SpinWait.SpinUntil(() => harness.Mailbox.LoadFailureRequest() == BrowserFailureRequestReason.Protocol, WaitTimeoutMs);
                        harness.Supervisor.PollControlState(BrowserFailureExitKind.ReturnError, proof);
                    });
                }
            }
        };

        // Disable auto-poll when testing explicit ReturnError proof so our supervisor poll selects ReturnError cleanly.
        BrowserMailboxTransferClient client = returnErrorExit
            ? new BrowserMailboxTransferClient(
                harness.Mailbox,
                harness.Supervisor,
                (sg, rg) =>
                {
                    _ = StartLongRunning(() => harness.Broker.OnBrokerWake(harness.Mailbox, sg, rg));
                    return true;
                },
                autoPollSupervisorInCaller: false)
            : harness.Client;

        using BrowserPositionedFile testFile = returnErrorExit
            ? BrowserPositionedFile.CreateBrokered(harness.Session, client, harness.Handle, PageSize)
            : harness.File;

        using BrowserReadCacheSession testSession = returnErrorExit
            ? new BrowserReadCacheSession(testFile, PageSize, frameCount: 4, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor)
            : session;

        if (!returnErrorExit)
        {
            Assert.Throws<BrowserCohortAbandonedException>(() => testSession.Pin(1));
        }
        else
        {
            PinResult res = testSession.Pin(1);
            Assert.Equal(PinFailureKind.LoadFailed, res.Failure);
            Assert.Equal(BrowserLoadFailureKind.BrokerProtocolFailure, testSession.Source.LastFailureDetail?.FailureKind);
        }

        // Stale Done MUST request Protocol failure, MUST NEVER clear Done to Idle, and MUST NEVER publish a frame (T-PLAT-08).
        Assert.Equal(BrowserFailureRequestReason.Protocol, harness.Mailbox.LoadFailureRequest());
        Assert.Equal(BrowserMailboxState.Done, harness.Mailbox.LoadState());
        Assert.Equal(BrowserSessionFailureState.Failed, harness.Mailbox.LoadSessionFailure());
        Assert.False(testSession.Cache.IsResident(testSession.Cache.CurrentImage(1)));
        Assert.True(testSession.Crossings.ProtocolRejectionCalls >= 1);
        Assert.Empty(testSession.Cache.CheckConservation().Violations);
        Assert.True(testSession.Cache.CheckConservation().Quiescent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WASM_BROKER_LOSS_T_PLAT_13_BrokerKillDuringRead_NeverPublishesFrame(bool returnErrorExit)
    {
        byte[] image = CreatePatternPages(4);
        using BrokerHarness harness = CreateBrokerFile(image, incarnation: 601, supportsReturnError: returnErrorExit);
        ResidualOwnerTransferProof proof = new(true, true, true, true, true);

        // Kill broker right after Read primitive completes, before Done can be published!
        harness.Broker.OnAfterClaimForTest = claimed =>
        {
            if (claimed.Operation == BrowserMailboxOp.Read)
            {
                harness.Broker.KillCut = BrokerKillCut.AfterPrimitiveBeforePublishDone;
                _ = StartLongRunning(() =>
                {
                    SpinWait.SpinUntil(() => harness.Broker.IsKilled, WaitTimeoutMs);
                    harness.Supervisor.DeclareFailure(
                        FailureObservationKind.WorkerError,
                        "Broker terminated before publishing Read Done (T-PLAT-13).",
                        returnErrorExit ? BrowserFailureExitKind.ReturnError : BrowserFailureExitKind.EndSession,
                        returnErrorExit ? proof : null);
                });
            }
        };

        using BrowserReadCacheSession session = new(
            harness.File,
            PageSize,
            frameCount: 4,
            brokerMailbox: harness.Mailbox,
            supervisor: harness.Supervisor);

        if (!returnErrorExit)
        {
            BrowserCohortAbandonedException ex = Assert.Throws<BrowserCohortAbandonedException>(() => session.Pin(2));
            Assert.NotNull(ex.FailureRecord);
            Assert.Equal(BrowserFailureExitKind.EndSession, ex.FailureRecord!.SelectedExit);
            Assert.Equal(BrowserLoadFailureKind.BrokerCohortAbandoned, session.Source.LastFailureDetail?.FailureKind);
        }
        else
        {
            PinResult res = session.Pin(2);
            Assert.Equal(PinFailureKind.LoadFailed, res.Failure);
            Assert.Equal(BrowserLoadFailureKind.BrokerLossReturnError, session.Source.LastFailureDetail?.FailureKind);
        }

        Assert.True(harness.Broker.IsKilled);
        Assert.True(harness.Supervisor.IsSessionFailed);
        Assert.False(session.Cache.IsResident(session.Cache.CurrentImage(2)));
        Assert.True(session.Crossings.UncertainOrBrokerLossCalls >= 1);
        Assert.Empty(session.Cache.CheckConservation().Violations);
        Assert.True(session.Cache.CheckConservation().Quiescent);
    }

    [Fact]
    public void F_165_T_PLAT_16_WASM_MEMORY_JointLinearAndHostBudget_NonDoubleCounting_AndTransitionOverlap()
    {
        // Construct Figure F-165 exact example numbers (II-14 §10).
        const long f165ImagesBytes = (256L + 64L + 128L) * PageSize; // 448 * 4,096 = 1,835,008
        const long f165TransitionBytes = 1L * PageSize;               // 4,096
        const long f165MailboxBytes = BrowserMailbox.HeaderSize + PageSize; // 128 + 4,096 = 4,224

        BrowserMemoryBudget budget = new(new BrowserMemoryLimits
        {
            MaxLinearBytes = 4L * 1024 * 1024,
            MaxHostBytes = 64L * 1024,
            MaxJointBytes = (4L * 1024 * 1024) + (64L * 1024),
            PageSize = PageSize,
        });

        List<IDisposable> leases = [];
        try
        {
            // 256 clean/loading frames = 1,048,576
            for (ulong i = 0; i < 256; i++)
            {
                ImageId id = new(new PageObject(1, i, 0), 0);
                BrowserResidentImageAdmissionResult r = budget.TryAdmitResidentImage(id, BrowserResidentImageCategory.CleanFrame);
                Assert.True(r.Admitted);
                leases.Add(r.Lease!);
            }

            // Duplicate charging of an already-resident ImageId is refused (single-category non-double-counting).
            ImageId clean0 = new(new PageObject(1, 0, 0), 0);
            BrowserResidentImageAdmissionResult dup = budget.TryAdmitResidentImage(clean0, BrowserResidentImageCategory.HistoricalImage);
            Assert.False(dup.Admitted);
            Assert.Equal("BrowserMemory.DuplicateResidentImageCharge", dup.RefusalReason);

            // Pins on resident image charge ZERO additional page bytes (II-14 §10).
            long linearBeforePins = budget.Snapshot().CurrentLinearBytes;
            using (BrowserPinRetentionGuard pinA = budget.TryRetainPin(clean0).Guard!)
            using (BrowserPinRetentionGuard pinB = budget.TryRetainPin(clean0).Guard!)
            {
                BrowserMemorySnapshot pinnedSnap = budget.Snapshot();
                Assert.Equal(linearBeforePins, pinnedSnap.CurrentLinearBytes);
                Assert.Equal(2, pinnedSnap.ActivePinCount);
            }
            Assert.Equal(0, budget.Snapshot().ActivePinCount);

            // 64 private dirty images (distinct ImageId serial 1) = 262,144
            for (ulong i = 0; i < 64; i++)
            {
                ImageId dirtyId = new(new PageObject(1, i, 0), 1);
                BrowserResidentImageAdmissionResult r = budget.TryAdmitResidentImage(dirtyId, BrowserResidentImageCategory.DirtyImage);
                Assert.True(r.Admitted);
                leases.Add(r.Lease!);
            }

            // 128 required historical images (distinct ImageId serial 2) = 524,288
            for (ulong i = 0; i < 128; i++)
            {
                ImageId histId = new(new PageObject(1, i + 500, 0), 2);
                BrowserResidentImageAdmissionResult r = budget.TryAdmitResidentImage(histId, BrowserResidentImageCategory.HistoricalImage);
                Assert.True(r.Admitted);
                leases.Add(r.Lease!);
            }

            // 1 mailbox header + page arena outside linear memory = 4,224 host bytes.
            using BrowserMemoryReservation mailboxRes = budget.TryReserveHost(BrowserHostMemoryCategory.MailboxArenas, f165MailboxBytes, "Mailbox#1").Reservation!;

            BrowserMemorySnapshot f165Base = budget.Snapshot();
            Assert.Equal(1_048_576, f165Base.CleanFramesBytes);
            Assert.Equal(262_144, f165Base.DirtyImagesBytes);
            Assert.Equal(524_288, f165Base.HistoricalImagesBytes);
            Assert.Equal(448, f165Base.TotalResidentImageCount);
            Assert.Equal(f165ImagesBytes, f165Base.TotalResidentPageImageBytes);
            Assert.Equal(f165ImagesBytes, f165Base.CurrentLinearBytes);
            Assert.Equal(f165MailboxBytes, f165Base.MailboxArenasBytes);
            Assert.Equal(f165MailboxBytes, f165Base.CurrentHostBytes);

            // Reserve 1 extra page for prepared transition overlap BEFORE releasing predecessor.
            using (BrowserMemoryReservation overlap = budget.TryBeginPreparedTransition(f165TransitionBytes, "Transition#1").Reservation!)
            {
                BrowserMemorySnapshot peak = budget.Snapshot();
                Assert.Equal(f165ImagesBytes + f165TransitionBytes, peak.CurrentLinearBytes); // 1,839,104
                Assert.Equal(f165ImagesBytes + f165TransitionBytes, peak.PeakLinearBytes);
                Assert.Equal(f165MailboxBytes, peak.PeakHostBytes);
                Assert.Equal(f165ImagesBytes + f165TransitionBytes + f165MailboxBytes, peak.PeakJointBytes); // 1,843,328
            }

            // Reclassify CleanFrame -> HistoricalImage changes category without double-counting bytes.
            Assert.True(budget.TryReclassifyResidentImage(clean0, BrowserResidentImageCategory.HistoricalImage));
            BrowserMemorySnapshot reclass = budget.Snapshot();
            Assert.Equal(255, reclass.CleanFrameCount);
            Assert.Equal(129, reclass.HistoricalImageCount);
            Assert.Equal(f165ImagesBytes, reclass.CurrentLinearBytes);

            // Joint pressure across all remaining II-14 §10 categories (VBA strings, query state, codec, stored phase buffers, etc.).
            using var r1 = budget.TryReserveLinear(BrowserLinearMemoryCategory.RuntimeAndFoundation, 256 * 1024, "Runtime").Reservation!;
            using var r2 = budget.TryReserveLinear(BrowserLinearMemoryCategory.StackReserve, 64 * 1024, "Stack").Reservation!;
            using var r3 = budget.TryReserveLinear(BrowserLinearMemoryCategory.OwnedValues, 128 * 1024, "BSTR/SAFEARRAY").Reservation!;
            using var r4 = budget.TryReserveLinear(BrowserLinearMemoryCategory.QueryState, 128 * 1024, "HashJoin").Reservation!;
            using var r5 = budget.TryReserveLinear(BrowserLinearMemoryCategory.LongValueWorkspace, 32 * 1024, "MemoScratch").Reservation!;
            using var r6 = budget.TryReserveLinear(BrowserLinearMemoryCategory.CodecWorkspace, PageSize, "CodecScratch").Reservation!;
            using var r7 = budget.TryReserveLinear(BrowserLinearMemoryCategory.StoredPhaseBuffers, 4 * PageSize, "CiphertextPhase").Reservation!;
            using var r8 = budget.TryReserveLinear(BrowserLinearMemoryCategory.FailureReserve, 16 * 1024, "FailReserve").Reservation!;
            using var r9 = budget.TryReserveLinear(BrowserLinearMemoryCategory.AllocatorOverhead, 32 * 1024, "AllocOverhead").Reservation!;
            using var h1 = budget.TryReserveHost(BrowserHostMemoryCategory.ImportExportChunkBuffers, 16 * 1024, "ExportChunk").Reservation!;
            using var h2 = budget.TryReserveHost(BrowserHostMemoryCategory.BrokerHandleAndAttemptTables, 8 * 1024, "BrokerTables").Reservation!;
            using var h3 = budget.TryReserveHost(BrowserHostMemoryCategory.BrowserApiTemporaries, 8 * 1024, "AttachmentTmp").Reservation!;

            BrowserMemorySnapshot jointSnap = budget.Snapshot();
            Assert.Equal(
                jointSnap.RuntimeAndFoundationBytes + jointSnap.StackReserveBytes + jointSnap.OwnedValuesBytes +
                jointSnap.CleanFramesBytes + jointSnap.DirtyImagesBytes + jointSnap.HistoricalImagesBytes +
                jointSnap.QueryStateBytes + jointSnap.LongValueWorkspaceBytes + jointSnap.CodecWorkspaceBytes +
                jointSnap.StoredPhaseBuffersBytes + jointSnap.PreparedTransitionOverlapBytes +
                jointSnap.FailureReserveBytes + jointSnap.AllocatorOverheadBytes,
                jointSnap.CurrentLinearBytes);
            Assert.Equal(
                jointSnap.MailboxArenasBytes + jointSnap.ImportExportChunkBuffersBytes +
                jointSnap.BrokerHandleAndAttemptTablesBytes + jointSnap.BrowserApiTemporariesBytes,
                jointSnap.CurrentHostBytes);
        }
        finally
        {
            foreach (IDisposable d in leases)
            {
                d.Dispose();
            }
        }

        // Everything released cleanly; peaks remain recorded.
        BrowserMemorySnapshot finalSnap = budget.Snapshot();
        Assert.Equal(0, finalSnap.CurrentLinearBytes);
        Assert.Equal(0, finalSnap.CurrentHostBytes);
        Assert.True(finalSnap.PeakJointBytes > f165ImagesBytes);
    }

    [Fact]
    public void T_PLAT_16_TightBudgetExhaustion_RefusesTransitionOverlapAndCacheCreationWithoutLeaking()
    {
        BrowserMemoryBudget tight = new(new BrowserMemoryLimits
        {
            MaxLinearBytes = 4 * PageSize,
            MaxHostBytes = 8192,
            MaxJointBytes = (4 * PageSize) + 4224,
            PageSize = PageSize,
        });

        // Reserve 4 frames in linear memory -> full.
        using BrowserResidentImageLease img0 = tight.TryAdmitResidentImage(new ImageId(new PageObject(1, 0, 0), 0), BrowserResidentImageCategory.CleanFrame).Lease!;
        using BrowserResidentImageLease img1 = tight.TryAdmitResidentImage(new ImageId(new PageObject(1, 1, 0), 0), BrowserResidentImageCategory.CleanFrame).Lease!;
        using BrowserResidentImageLease img2 = tight.TryAdmitResidentImage(new ImageId(new PageObject(1, 2, 0), 0), BrowserResidentImageCategory.CleanFrame).Lease!;
        using BrowserResidentImageLease img3 = tight.TryAdmitResidentImage(new ImageId(new PageObject(1, 3, 0), 0), BrowserResidentImageCategory.CleanFrame).Lease!;

        // Prepared transition overlap refuses BEFORE releasing predecessor, keeping all 4 images intact.
        BrowserMemoryReservationResult overlapRefused = tight.TryBeginPreparedTransition(PageSize);
        Assert.False(overlapRefused.Admitted);
        Assert.Equal("BrowserMemory.TransitionOverlapExhausted", overlapRefused.RefusalReason);
        Assert.Equal(4, tight.Snapshot().TotalResidentImageCount);

        // Joint cap refusal (mailbox is 4224; adding another 1024 host bytes hits MaxJointBytes even though MaxHostBytes=8192).
        using BrowserMemoryReservation mailboxRes = tight.TryReserveHost(BrowserHostMemoryCategory.MailboxArenas, 4224).Reservation!;
        BrowserMemoryReservationResult jointRefused = tight.TryReserveHost(BrowserHostMemoryCategory.BrowserApiTemporaries, 1024);
        Assert.False(jointRefused.Admitted);
        Assert.Equal("BrowserMemory.JointBudgetExhausted", jointRefused.RefusalReason);

        // TryCreateWithBudget refuses cleanly when joint budget is exhausted, and succeeds once released.
        byte[] image = CreatePatternPages(4);
        using BrokerHarness harness = CreateBrokerFile(image, incarnation: 701);
        BrowserReadCacheCreationResult refusedCreate = BrowserReadCacheSession.TryCreateWithBudget(
            harness.File,
            PageSize,
            frameCount: 2,
            tight,
            brokerMailbox: harness.Mailbox,
            supervisor: harness.Supervisor);
        Assert.False(refusedCreate.Succeeded);
        Assert.Equal("BrowserMemory.LinearBudgetExhausted", refusedCreate.RefusalReason);

        img0.Dispose();
        img1.Dispose();
        img2.Dispose();
        img3.Dispose();
        mailboxRes.Dispose();

        BrowserReadCacheCreationResult admitted = BrowserReadCacheSession.TryCreateWithBudget(
            harness.File,
            PageSize,
            frameCount: 2,
            tight,
            codec: new MaskedRangeCodec(0, 0x18, [0xAA, 0xBB]),
            brokerMailbox: harness.Mailbox,
            supervisor: harness.Supervisor);
        Assert.True(admitted.Succeeded);
        using (BrowserReadCacheSession session = admitted.Session!)
        {
            Assert.Equal(2 * PageSize, tight.Snapshot().CleanFramesBytes);
            Assert.Equal(4224, tight.Snapshot().MailboxArenasBytes);

            // TryDecode transiently reserves CodecWorkspace (4096 bytes) and releases it; if budget is full, refuses cleanly.
            using PagePin p0 = session.Pin(0).Pin!;
            byte[] decoded = new byte[PageSize];
            using (BrowserMemoryReservation filler = tight.TryReserveLinear(BrowserLinearMemoryCategory.OwnedValues, 2 * PageSize).Reservation!)
            {
                Assert.False(session.TryDecode(p0, decoded, out string? decodeRefusal));
                Assert.Equal("BrowserMemory.LinearBudgetExhausted", decodeRefusal);
            }
            Assert.True(session.TryDecode(p0, decoded, out _));
            Assert.Equal(0, tight.Snapshot().CodecWorkspaceBytes);
        }
        Assert.Equal(0, tight.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, tight.Snapshot().CurrentHostBytes);
    }

    [Fact]
    public void T_PLAT_15_WasmLinearMemoryGrowth_StaleViewDetachment_SpanOverflow_AsyncBoundary_And64BitFileOffsets()
    {
        // 1. FixedLength growth detaches stale views; Resizable requires reacquisition; growth can fail below 4 GiB ceiling.
        VersionedLinearMemoryBuffer fixedMem = new(initialPages: 2, declaredMaxPages: 8, mode: WasmMemoryBufferMode.FixedLength, hostAllocationLimitPages: 4);
        Assert.True(fixedMem.TryAcquireView(0, PageSize, out LinearMemoryViewGuard? oldView, out _));
        using (oldView!)
        {
            oldView.GetLiveSpan()[0] = 0x55;
            Assert.Equal(1, fixedMem.ActiveViewCount);

            // Async boundary forbidden while any live JS view is held (II-14 §10).
            Assert.False(fixedMem.CanCrossAsyncBoundary(out string? asyncRefusal));
            Assert.Equal("WasmMemory.LiveViewHeldAcrossAsyncBoundary", asyncRefusal);
            Assert.Throws<InvalidOperationException>(() => fixedMem.AssertNoLiveViewsBeforeAsyncBoundary("BrokerAcquire"));

            // Grow 2 -> 4 pages: old FixedLength view immediately detaches!
            WasmMemoryGrowthResult grown = fixedMem.TryGrow(2);
            Assert.True(grown.Succeeded);
            Assert.Equal(4u, grown.CurrentPages);
            Assert.Equal(2UL, grown.MemoryGeneration);
            Assert.True(oldView.IsDetached);
            Assert.True(oldView.NeedsReacquisition);
            Assert.False(oldView.TryGetSpan(out _, out string? staleRefusal));
            Assert.Equal("WasmMemory.StaleDetachedView", staleRefusal);

            // Growth beyond hostAllocationLimitPages (4) fails even though DeclaredMaxPages=8 <= 65,536!
            WasmMemoryGrowthResult hostFail = fixedMem.TryGrow(1);
            Assert.False(hostFail.Succeeded);
            Assert.Equal("WasmMemory.AllocationGrowthFailed", hostFail.RefusalReason);
            Assert.Equal(4u, fixedMem.CurrentPages);
            Assert.Equal(2UL, fixedMem.MemoryGeneration);
        }
        Assert.Equal(0, fixedMem.ActiveViewCount);
        Assert.True(fixedMem.CanCrossAsyncBoundary(out _));

        // Reacquire fresh view at generation 2 -> prior byte preserved!
        Assert.True(fixedMem.TryAcquireView(0, PageSize, out LinearMemoryViewGuard? freshView, out _));
        using (freshView!)
        {
            Assert.False(freshView.IsDetached);
            Assert.Equal(0x55, freshView.GetLiveSpan()[0]);
        }

        // Resizable mode still requires reacquisition across growth boundaries.
        VersionedLinearMemoryBuffer resizableMem = new(initialPages: 1, declaredMaxPages: 4, mode: WasmMemoryBufferMode.Resizable);
        Assert.True(resizableMem.TryAcquireView(0, 64, out LinearMemoryViewGuard? resView, out _));
        using (resView!)
        {
            Assert.True(resizableMem.TryGrow(1).Succeeded);
            Assert.False(resView.IsDetached);
            Assert.True(resView.NeedsReacquisition);
            Assert.False(resView.TryGetSpan(out _, out string? reacquireRefusal));
            Assert.Equal("WasmMemory.ViewRequiresReacquisition", reacquireRefusal);
        }

        // 2. 4 GiB validation ceiling (65,536 * 65,536) and 32-bit pointer+length overflow arithmetic without touching storage.
        VersionedLinearMemoryBuffer logical4GiB = new(
            initialPages: VersionedLinearMemoryBuffer.MaxWasm32Pages,
            declaredMaxPages: VersionedLinearMemoryBuffer.MaxWasm32Pages,
            allocateBacking: false);
        Assert.Equal(VersionedLinearMemoryBuffer.MaxWasm32ValidationCeilingBytes, logical4GiB.CurrentByteLength);
        WasmMemoryGrowthResult overCeiling = logical4GiB.TryGrow(1);
        Assert.False(overCeiling.Succeeded);
        Assert.Equal("WasmMemory.ExceedsValidationCeiling", overCeiling.RefusalReason);

        WasmSpanValidationResult overflowSpan = logical4GiB.ValidateSpan(0xFFFF_F000u, 0x2000u);
        Assert.False(overflowSpan.IsValid);
        Assert.Equal("WasmMemory.PointerLengthOverflow", overflowSpan.RefusalReason);

        WasmSpanValidationResult exactEndSpan = logical4GiB.ValidateSpan(0xFFFF_F000u, 0x1000u);
        Assert.True(exactEndSpan.IsValid);
        Assert.Equal(0x1_0000_0000UL, exactEndSpan.EndOffset);

        WasmSpanValidationResult oobSpan = fixedMem.ValidateSpan(0x3_F800u, 0x1000u);
        Assert.False(oobSpan.IsValid);
        Assert.Equal("WasmMemory.SpanOutOfBounds", oobSpan.RefusalReason);

        // 3. Direct and Broker view-guarded transfers into linear memory (including growth during broker wait -> reacquire!).
        byte[] image = CreatePatternPages(4);
        var (_, directFile, directRaw) = CreateDirectFile(image, incarnation: 801);
        using (directFile)
        using (directRaw)
        {
            // Invalid pointer+length overflow (0xFFFF_F001 + 0x1000 > 4 GiB) rejected BEFORE touching storage.
            LinearMemoryTransferOutcome badDirect = fixedMem.ExecuteDirectReadIntoLinearMemory(directFile, 0, 0xFFFF_F001u, PageSize);
            Assert.False(badDirect.Succeeded);
            Assert.Equal("WasmMemory.PointerLengthOverflow", badDirect.RefusalReason);
            Assert.Equal(0, directRaw.ReadCalls);

            // Valid direct read copies page 2 into wasm pointer 0x1000 and drops view before returning.
            LinearMemoryTransferOutcome okDirect = fixedMem.ExecuteDirectReadIntoLinearMemory(directFile, 2UL * PageSize, 0x1000u, PageSize);
            Assert.True(okDirect.Succeeded);
            Assert.Equal(0, fixedMem.ActiveViewCount);
            Assert.True(fixedMem.TryAcquireView(0x1000u, PageSize, out LinearMemoryViewGuard? checkDirect, out _));
            using (checkDirect!)
            {
                Assert.Equal(2, checkDirect.GetLiveSpan()[0]);
            }
        }

        // Broker read with memory growth during broker wait: refuses if live view held, succeeds with reacquisition when none held.
        VersionedLinearMemoryBuffer brokerMem = new(initialPages: 2, declaredMaxPages: 8, mode: WasmMemoryBufferMode.FixedLength);
        using (BrokerHarness harness = CreateBrokerFile(image, incarnation: 802))
        {
            // Holding a live view blocks broker read both in ExecuteBrokerReadIntoLinearMemory and in BrowserPageSource!
            Assert.True(brokerMem.TryAcquireView(0, 64, out LinearMemoryViewGuard? held, out _));
            using (held!)
            {
                LinearMemoryTransferOutcome refusedTransfer = brokerMem.ExecuteBrokerReadIntoLinearMemory(harness.File, PageSize, 0x2000u, PageSize);
                Assert.False(refusedTransfer.Succeeded);
                Assert.Equal("WasmMemory.LiveViewHeldAcrossAsyncBoundary", refusedTransfer.RefusalReason);

                using BrowserReadCacheSession guardedCache = new(harness.File, PageSize, frameCount: 2, linearMemory: brokerMem, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor);
                PinResult refusedPin = guardedCache.Pin(1);
                Assert.Equal(PinFailureKind.LoadFailed, refusedPin.Failure);
                Assert.Equal(BrowserLoadFailureKind.LinearMemoryViewInvalid, guardedCache.Source.LastFailureDetail?.FailureKind);
                Assert.Equal("WasmMemory.LiveViewHeldAcrossAsyncBoundary", guardedCache.Source.LastFailureDetail?.RefusalReason);
            }

            // Without held view, memory grows during broker wait and fresh view is reacquired after terminal read result!
            LinearMemoryTransferOutcome okBroker = brokerMem.ExecuteBrokerReadIntoLinearMemory(
                harness.File,
                fileOffset: 3UL * PageSize,
                wasmPointer: 0x2000u,
                length: PageSize,
                onAfterBrokerTransferBeforeReacquire: () => Assert.True(brokerMem.TryGrow(2).Succeeded));

            Assert.True(okBroker.Succeeded);
            Assert.True(okBroker.ReacquiredAfterGrowth);
            Assert.Equal(2UL, okBroker.MemoryGenerationAtCopy);
            Assert.Equal(0, brokerMem.ActiveViewCount);

            Assert.True(brokerMem.TryAcquireView(0x2000u, PageSize, out LinearMemoryViewGuard? verifyBroker, out _));
            using (verifyBroker!)
            {
                Assert.Equal(3, verifyBroker.GetLiveSpan()[0]);
                Assert.Equal((byte)((3 + 0x5A) & 0xFF), verifyBroker.GetLiveSpan()[PageSize - 1]);
            }
        }

        // 4. Checked 64-bit file offsets independent of wasm32 pointers (0x1_0000_0000 high-word witness; II-14 §10).
        ulong highWordOffset = BrowserFileOffsetValidation.CombineUnsignedFileOffsetWords(0x0000_0000u, 0x0000_0001u);
        Assert.Equal(BrowserFileOffsetValidation.HighWordWitnessOffset, highWordOffset);

        // Page 0x10_0000 * 0x1000 = 0x1_0000_0000: succeeds when arithmetic fixture permits > 4 GiB...
        BrowserRangeValidation highWordFixture = BrowserFileOffsetValidation.ValidatePageRange(
            pageNumber: 0x10_0000UL,
            pageSize: PageSize,
            maximumPageNumber: 0x20_0000UL,
            maximumFileExtent: 0x2_0000_0000UL);
        Assert.True(highWordFixture.IsValid);
        Assert.Equal(new ByteRange(0x1_0000_0000UL, 0x1_0000_1000UL), highWordFixture.Range);

        // ...but is STILL rejected by the Jet/ACE 2 GiB native format extent limit!
        BrowserRangeValidation jet2GiBCheck = BrowserFileOffsetValidation.ValidatePageRange(
            pageNumber: 0x10_0000UL,
            pageSize: PageSize,
            maximumPageNumber: 0x20_0000UL,
            maximumFileExtent: BrowserReceiptTranslator.DefaultFormatExtentLimit);
        Assert.False(jet2GiBCheck.IsValid);
        Assert.Equal("BrowserRange.ExceedsFormatExtentLimit", jet2GiBCheck.RefusalReason);

        // Near-limit overflow, JS safe integer limit, and final partial page each have distinct refusals.
        BrowserRangeValidation overflowFile = BrowserFileOffsetValidation.ValidatePageRange(
            pageNumber: ulong.MaxValue,
            pageSize: PageSize,
            maximumPageNumber: ulong.MaxValue,
            maximumFileExtent: ulong.MaxValue);
        Assert.False(overflowFile.IsValid);
        Assert.Equal("BrowserRange.OffsetCountOverflow", overflowFile.RefusalReason);

        BrowserRangeValidation beyondSafeJs = BrowserFileOffsetValidation.ValidatePageRange(
            pageNumber: (BrowserReceiptTranslator.MaxSafeJsInteger / PageSize) + 1,
            pageSize: PageSize,
            maximumPageNumber: ulong.MaxValue,
            maximumFileExtent: ulong.MaxValue);
        Assert.False(beyondSafeJs.IsValid);
        Assert.Equal("BrowserRange.ExceedsSafeJsInteger", beyondSafeJs.RefusalReason);

        BrowserRangeValidation finalPartial = BrowserFileOffsetValidation.ValidatePageRange(
            pageNumber: 2,
            pageSize: PageSize,
            maximumPageNumber: 100,
            maximumFileExtent: BrowserReceiptTranslator.DefaultFormatExtentLimit,
            observedFileExtent: (2UL * PageSize) + 512UL);
        Assert.False(finalPartial.IsValid);
        Assert.Equal("BrowserRange.FinalPartialPageBeyondExtent", finalPartial.RefusalReason);

        // Zero page size refused cleanly (Gate 4 Finding 9).
        BrowserRangeValidation zeroPageSize = BrowserFileOffsetValidation.ValidatePageRange(0, 0, 100, BrowserReceiptTranslator.DefaultFormatExtentLimit);
        Assert.False(zeroPageSize.IsValid);
        Assert.Equal("BrowserRange.InvalidPageSize", zeroPageSize.RefusalReason);

        // hostAllocationLimitPages < initialPages rejected cleanly (Gate 4 Finding 9).
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new VersionedLinearMemoryBuffer(initialPages: 4, declaredMaxPages: 8, hostAllocationLimitPages: 2));
    }

    [Fact]
    public async Task Gate4Regressions_ConcurrentDispose_QueuedEndSession_RouteValidation_SharedMailboxNoDoubleCount_AndClosingGuard()
    {
        byte[] image = CreatePatternPages(6);

        // 1. Concurrent Dispose() while a broker load is in flight never throws ObjectDisposedException or leaks queue occupancy (Finding 1).
        {
            using ManualResetEventSlim gate = new(false);
            GatedBrowserBackend? gated = null;
            using BrokerHarness harness = CreateBrokerFile(
                image,
                incarnation: 901,
                wrapBackend: raw =>
                {
                    gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 0 };
                    return gated;
                });

            BrowserReadCacheSession session = new(harness.File, PageSize, frameCount: 4, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor);
            Task<PinResult> inFlight = StartLongRunning(() => session.Pin(0));
            Assert.True(gated!.ReadEntered.Wait(WaitTimeoutMs));

            // Dispose session while load is still holding _brokerSlotGate!
            session.Dispose();
            gate.Set();

            PinResult settled = await inFlight.WaitAsync(WaitTimeout);
            Assert.Equal(PinFailureKind.SessionClosed, settled.Failure);
            Assert.Equal(0, session.Crossings.CurrentBrokerQueueOccupancy);
        }

        // 2. Queued broker waiter waking after EndSession failure throws BrowserCohortAbandonedException (Finding 2).
        {
            using ManualResetEventSlim gate = new(false);
            GatedBrowserBackend? gated = null;
            using BrokerHarness harness = CreateBrokerFile(
                image,
                incarnation: 902,
                supportsReturnError: false,
                wrapBackend: raw =>
                {
                    gated = new GatedBrowserBackend(raw) { Gate = gate, GatePageOffset = 0 };
                    return gated;
                });

            using BrowserReadCacheSession session = new(harness.File, PageSize, frameCount: 4, brokerMailbox: harness.Mailbox, supervisor: harness.Supervisor);
            Task<PinResult> leader = StartLongRunning(() => session.Pin(0));
            Assert.True(gated!.ReadEntered.Wait(WaitTimeoutMs));

            Task<Exception?> queuedWaiter = StartLongRunning<Exception?>(() =>
            {
                try
                {
                    _ = session.Pin(1);
                    return null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            });
            Assert.True(SpinWait.SpinUntil(() => session.Crossings.CurrentBrokerQueueOccupancy >= 2, WaitTimeoutMs));

            harness.Supervisor.DeclareFailure(FailureObservationKind.WorkerError, "Broker died while waiter queued (T-PLAT-13).", BrowserFailureExitKind.EndSession);
            gate.Set();

            await Assert.ThrowsAsync<BrowserCohortAbandonedException>(() => leader).WaitAsync(WaitTimeout);
            Exception? waiterEx = await queuedWaiter.WaitAsync(WaitTimeout);
            Assert.IsType<BrowserCohortAbandonedException>(waiterEx);
            Assert.False(session.Cache.IsResident(session.Cache.CurrentImage(1)));
            Assert.Equal(0, session.Crossings.CurrentBrokerQueueOccupancy);
        }

        // 3. Direct vs Broker route enforcement & logical-only backing check before touching storage (Finding 3).
        {
            VersionedLinearMemoryBuffer mem = new(initialPages: 2, declaredMaxPages: 4);
            using BrokerHarness harness = CreateBrokerFile(image, incarnation: 903);
            LinearMemoryTransferOutcome wrongDirect = mem.ExecuteDirectReadIntoLinearMemory(harness.File, 0, 0, PageSize);
            Assert.False(wrongDirect.Succeeded);
            Assert.Equal("WasmMemory.DirectReadRequiresDirectRoute", wrongDirect.RefusalReason);
            Assert.Equal(0, harness.RawBackend.ReadCalls);

            var (_, directFile, directRaw) = CreateDirectFile(image, incarnation: 904);
            using (directFile)
            using (directRaw)
            {
                LinearMemoryTransferOutcome wrongBroker = mem.ExecuteBrokerReadIntoLinearMemory(directFile, 0, 0, PageSize);
                Assert.False(wrongBroker.Succeeded);
                Assert.Equal("WasmMemory.BrokerReadRequiresBrokerRoute", wrongBroker.RefusalReason);
                Assert.Equal(0, directRaw.ReadCalls);
            }

            VersionedLinearMemoryBuffer logicalOnly = new(initialPages: 2, declaredMaxPages: 4, allocateBacking: false);
            LinearMemoryTransferOutcome noBacking = logicalOnly.ExecuteBrokerReadIntoLinearMemory(harness.File, 0, 0, PageSize);
            Assert.False(noBacking.Succeeded);
            Assert.Equal("WasmMemory.NoMaterializedBacking", noBacking.RefusalReason);
            Assert.Equal(0, harness.RawBackend.ReadCalls);
        }

        // 4. Invalid enum in TryReserveJoint throws without leaking linear bytes (Finding 4).
        {
            BrowserMemoryBudget budget = new(new BrowserMemoryLimits { MaxLinearBytes = 65536, MaxHostBytes = 65536, PageSize = PageSize });
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                budget.TryReserveJoint(BrowserLinearMemoryCategory.OwnedValues, 4096, (BrowserHostMemoryCategory)99, 1024));
            Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
            Assert.Equal(0, budget.Snapshot().CurrentHostBytes);
        }

        // 5. Two sessions sharing one BrowserMailbox charge MailboxArenas ONCE and maintain exact CleanFrameCount (Finding 5).
        {
            BrowserMemoryBudget budget = new(new BrowserMemoryLimits { MaxLinearBytes = 10 * PageSize, MaxHostBytes = 4224, PageSize = PageSize });
            using BrokerHarness h1 = CreateBrokerFile(image, incarnation: 905);

            BrowserReadCacheCreationResult s1 = BrowserReadCacheSession.TryCreateWithBudget(h1.File, PageSize, frameCount: 2, budget, brokerMailbox: h1.Mailbox, supervisor: h1.Supervisor);
            Assert.True(s1.Succeeded);
            BrowserReadCacheCreationResult s2 = BrowserReadCacheSession.TryCreateWithBudget(h1.File, PageSize, frameCount: 3, budget, brokerMailbox: h1.Mailbox, supervisor: h1.Supervisor);
            Assert.True(s2.Succeeded);

            BrowserMemorySnapshot bothSnap = budget.Snapshot();
            Assert.Equal(5, bothSnap.CleanFrameCount);
            Assert.Equal(5 * PageSize, bothSnap.CleanFramesBytes);
            Assert.Equal(4224, bothSnap.MailboxArenasBytes); // Charged ONCE despite 2 sessions sharing h1.Mailbox!

            s1.Session!.Dispose();
            BrowserMemorySnapshot afterFirst = budget.Snapshot();
            Assert.Equal(3, afterFirst.CleanFrameCount);
            Assert.Equal(3 * PageSize, afterFirst.CleanFramesBytes);
            Assert.Equal(4224, afterFirst.MailboxArenasBytes); // Still retained by s2!

            s2.Session!.Dispose();
            BrowserMemorySnapshot afterBoth = budget.Snapshot();
            Assert.Equal(0, afterBoth.CleanFrameCount);
            Assert.Equal(0, afterBoth.CurrentLinearBytes);
            Assert.Equal(0, afterBoth.CurrentHostBytes);
        }

        // 6. File.Session.BeginClose() stops new Pin and RegisterView admission on BrowserReadCacheSession (Finding 8).
        {
            var (fileSession, file, raw) = CreateDirectFile(image, incarnation: 906);
            using (file)
            using (raw)
            using (BrowserReadCacheSession session = new(file, PageSize, frameCount: 4))
            {
                using (PagePin warm = session.Pin(0).Pin!)
                {
                    Assert.Equal(0, warm.Bytes[0]);
                }
                fileSession.BeginClose();
                Assert.Equal(PinFailureKind.SessionClosed, session.Pin(0).Failure);
                Assert.Equal(ViewFailureKind.SessionClosed, session.RegisterView().Failure);
            }
        }
    }
}
