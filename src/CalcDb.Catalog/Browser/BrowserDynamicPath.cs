using System.Text;
using CalcDb.Foundation;
using CalcDb.Isam.Browser;
using CalcDb.Isam.Portable;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values.Portable;

namespace CalcDb.Catalog.Browser;

/// <summary>
/// Configuration for a <see cref="BrowserDynamicBrokerCohort"/> (<c>W-08/browser-dynamic-path</c>, <c>pr9k</c>,
/// <c>II-14 §§4–8</c>, <c>F-160..F-163</c>, <c>T-PLAT-05..14/19</c>).
/// Always declares honest constructed-model provenance (<c>IsObservedBrowserRuntime = false</c>).
/// </summary>
public sealed record BrowserDynamicCohortOptions
{
    public int PageSize { get; init; } = 4096;

    public int DefaultFrameCount { get; init; } = 64;

    /// <summary>
    /// Bounded payload arena capacity in bytes starting at byte 128 of <see cref="BrowserMailbox"/> (<c>F-161</c>).
    /// May be smaller than <see cref="PageSize"/> (e.g. 512 or 1024 bytes) to exercise bounded multi-chunk page transfers.
    /// </summary>
    public int MailboxArenaCapacity { get; init; } = BrowserMailbox.DefaultPageArenaCapacity;

    public int MaxHandleSlots { get; init; } = 64;

    public uint MaxHandleGeneration { get; init; } = uint.MaxValue - 1;

    public uint MaxRequestGeneration { get; init; } = uint.MaxValue - 1;

    public string StoragePartitionId { get; init; } = "opfs:default";

    public string CallerWorkerId { get; init; } = "caller-worker-1";

    public string BrokerWorkerId { get; init; } = "storage-broker-1";

    /// <summary>Fault profile bound to the cohort; defaults to conservative constructed-model (<c>EndSession</c> exit).</summary>
    public BrowserFaultProfile? FaultProfile { get; init; }

    /// <summary>Optional joint linear+host memory budget (<c>II-14 §10</c>, <c>T-PLAT-16</c>).</summary>
    public BrowserMemoryBudget? MemoryBudget { get; init; }

    /// <summary>Optional versioned linear-memory view guard (<c>II-14 §10</c>, <c>T-PLAT-15</c>).</summary>
    public VersionedLinearMemoryBuffer? LinearMemory { get; init; }

    /// <summary>Optional cooperating Web Lock coordinator for cohort-level reader/exclusive leases (<c>II-14 §9</c>).</summary>
    public CooperatingWebLockCoordinator? LockCoordinator { get; init; }

    /// <summary>
    /// When <c>true</c> (default) and <see cref="LockCoordinator"/> is provided, dynamic opens acquire a shared or
    /// exclusive cooperating Web Lock on the canonical entry key and release it deterministically on close or loss.
    /// Set to <c>false</c> when an external <see cref="CooperatingBrowserReaderAdmissionPolicy"/> owns Web Locks.
    /// </summary>
    public bool AcquireCohortWebLock { get; init; } = true;

    /// <summary>
    /// Enforce <c>WASM-IDENTITY</c> (<c>T-PLAT-19</c>): refuse dynamic acquisition of entries whose host binding only
    /// reports <c>isSameEntry</c> locator equality without persistent incarnation proof.
    /// </summary>
    public bool RejectLocatorOnlyIdentity { get; init; } = true;

    /// <summary>Whether the caller-side mailbox loop automatically polls supervisor control state on pending failure requests.</summary>
    public bool AutoPollSupervisorInCaller { get; init; } = true;

    /// <summary>
    /// Optional custom wake-hint dispatcher <c>(mailbox, sessionGen, reqGen) =&gt; wakeSent</c>.
    /// When null, wakes dispatch through <see cref="WorkDispatcher"/> (defaulting to single-thread-safe
    /// <see cref="InlineBrowserWorkDispatcher.Instance"/> with zero background threads; <c>T-PLAT-05</c>).
    /// </summary>
    public Func<BrowserMailbox, uint, uint, bool>? CustomWakeDispatcher { get; init; }

    /// <summary>Optional diagnostic hook invoked on each caller wait-loop tick.</summary>
    public Action? OnWaitLoopTick { get; init; }

    /// <summary>Optional custom <see cref="BrowserDatabaseOpenOptions"/> template applied to dynamically acquired databases.</summary>
    public BrowserDatabaseOpenOptions? DatabaseOpenOptionsTemplate { get; init; }

    /// <summary>
    /// Explicit execution dispatcher for broker wakes and async acquisitions (<c>II-14 §§4, 6</c>).
    /// Defaults to <see cref="InlineBrowserWorkDispatcher.Instance"/> (single-thread-safe, zero <c>ThreadPool</c>
    /// spawning, suitable for <c>wasm32</c>). Multi-threaded hosts may explicitly provide a
    /// <see cref="DelegateBrowserWorkDispatcher"/>.
    /// </summary>
    public IBrowserWorkDispatcher? WorkDispatcher { get; init; }
}

/// <summary>
/// Deterministic caller-worker loss report (<c>WASM-CALLER-LOSS</c>, <c>T-PLAT-12</c>, <c>II-14 §8</c>):
/// separates supervisor cohort revocation, residual attempts, broker handle reclamation, and Web Lock release
/// without wedging sibling cohorts or recycling the quarantined mailbox.
/// </summary>
public sealed record BrowserCallerLossReport
{
    public required SupervisorFailureRecord SupervisorFailure { get; init; }
    public required BrowserCallerLossReclamationReport Reclamation { get; init; }
    public required int ReleasedDynamicLeasesCount { get; init; }
    public required bool MailboxQuarantined { get; init; }
    public required int RemainingActiveHandles { get; init; }
    public required int RemainingReservedSlots { get; init; }
}

/// <summary>
/// Controlled cohort shutdown report (<c>WASM-CLOSE</c>, <c>T-PLAT-14</c>, <c>II-14 §8</c>):
/// records accepted-work drain, explicit per-session close observations, and zero remaining handle/slot leaks.
/// </summary>
public sealed record BrowserCohortShutdownReport
{
    public required bool Succeeded { get; init; }
    public required int ClosedSessionsCount { get; init; }
    public required int RemainingActiveHandles { get; init; }
    public required int RemainingReservedSlots { get; init; }
    public required int RemainingTrackedLeases { get; init; }
    public required IReadOnlyList<BrowserCloseObservation> SessionObservations { get; init; }
}

/// <summary>
/// One live browser dynamic-path failure cohort (<c>W-08/browser-dynamic-path</c>, <c>pr9k</c>, <c>II-14 §§4–8</c>,
/// <c>F-160..F-163</c>): binds a fixed 128-byte LE <see cref="BrowserMailbox"/> + bounded arena,
/// <see cref="BrokerHandleTable"/>, <see cref="BrowserLifecycleSupervisor"/>, <see cref="BrowserStorageBroker"/>,
/// <see cref="BrowserMailboxTransferClient"/>, and single-slot serialization gate.
/// A failed or retired cohort is never recycled; <see cref="CreateFreshReplacementCohort"/> provisions a brand-new
/// session generation, nonce, and mailbox incarnation (<c>T-PLAT-08</c>, <c>T-PLAT-13</c>).
/// </summary>
public sealed class BrowserDynamicBrokerCohort : IDisposable
{
    private static int s_nextSessionGeneration;
    private static long s_nextSessionNonce = 1000;

    private readonly Lock _gate = new();
    private readonly List<TrackedDynamicLease> _trackedLeases = [];
    private int _shuttingDown;
    private int _disposed;

    internal sealed class TrackedDynamicLease(
        string canonicalFileKey,
        BrokerHandle handle,
        BrowserReadCacheSession cacheSession,
        CooperatingLockGrant? cohortLockGrant,
        Func<BrowserPrimitiveResult> closeHandleAction)
    {
        private int _released;

        public string CanonicalFileKey { get; } = canonicalFileKey;
        public BrokerHandle Handle { get; } = handle;
        public BrowserReadCacheSession CacheSession { get; } = cacheSession;
        public CooperatingLockGrant? CohortLockGrant { get; } = cohortLockGrant;
        public Func<BrowserPrimitiveResult> CloseHandleAction { get; } = closeHandleAction;

        public bool TryMarkReleased() => Interlocked.Exchange(ref _released, 1) == 0;
    }

    public BrowserDynamicBrokerCohort(
        BrowserMount mount,
        IBrowserNamespaceBackend namespaceBackend,
        BrowserDynamicCohortOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(namespaceBackend);

        Options = options ?? new BrowserDynamicCohortOptions();
        Mount = mount;
        NamespaceBackend = namespaceBackend;

        FaultProfile = Options.FaultProfile ?? BrowserFaultProfile.ConservativeConstructedModel("W-08.BrowserDynamicPath.ConstructedModel");
        SessionGeneration = unchecked((uint)Interlocked.Increment(ref s_nextSessionGeneration));
        if (SessionGeneration == 0)
        {
            SessionGeneration = unchecked((uint)Interlocked.Increment(ref s_nextSessionGeneration));
        }

        SessionNonce = unchecked((ulong)Interlocked.Increment(ref s_nextSessionNonce));
        if (SessionNonce == 0)
        {
            SessionNonce = unchecked((ulong)Interlocked.Increment(ref s_nextSessionNonce));
        }

        Mailbox = new BrowserMailbox(
            sessionGeneration: SessionGeneration,
            sessionNonce: SessionNonce,
            arenaCapacity: Options.MailboxArenaCapacity,
            maxRequestGeneration: Options.MaxRequestGeneration);

        HandleTable = new BrokerHandleTable(
            sessionNonce: SessionNonce,
            maxSlots: Options.MaxHandleSlots,
            maxGeneration: Options.MaxHandleGeneration);

        Supervisor = new BrowserLifecycleSupervisor(
            Options.CallerWorkerId,
            Options.BrokerWorkerId,
            Mailbox,
            FaultProfile);

        WorkDispatcher = Options.WorkDispatcher ?? InlineBrowserWorkDispatcher.Instance;

        Broker = new BrowserStorageBroker(
            Mailbox,
            Mount,
            HandleTable,
            FaultProfile,
            NamespaceBackend,
            Supervisor,
            workDispatcher: WorkDispatcher);

        Func<uint, uint, bool> wakeDispatcher = Options.CustomWakeDispatcher is { } custom
            ? (sessGen, reqGen) => custom(Mailbox, sessGen, reqGen)
            : (sessGen, reqGen) =>
            {
                if (Broker.IsKilled)
                {
                    return true; // postMessage does not prove broker liveness (II-14 §8).
                }
                WorkDispatcher.Dispatch(() => Broker.OnBrokerWake(Mailbox, sessGen, reqGen));
                return true;
            };

        TransferClient = new BrowserMailboxTransferClient(
            Mailbox,
            Supervisor,
            wakeDispatcher,
            Options.OnWaitLoopTick,
            Options.AutoPollSupervisorInCaller);

        SharedMailboxGate = new SemaphoreSlim(1, 1);
    }

    public BrowserDynamicCohortOptions Options { get; }

    public BrowserMount Mount { get; }

    public IBrowserNamespaceBackend NamespaceBackend { get; }

    public BrowserFaultProfile FaultProfile { get; }

    public uint SessionGeneration { get; }

    public ulong SessionNonce { get; }

    public BrowserMailbox Mailbox { get; }

    public BrokerHandleTable HandleTable { get; }

    public BrowserLifecycleSupervisor Supervisor { get; }

    public BrowserStorageBroker Broker { get; }

    public BrowserMailboxTransferClient TransferClient { get; }

    public SemaphoreSlim SharedMailboxGate { get; }

    public BrowserMemoryBudget? MemoryBudget => Options.MemoryBudget;

    public BrowserVerificationOrigin VerificationOrigin => FaultProfile.VerificationOrigin;

    /// <summary>Honest runtime provenance marker: always <c>false</c> for constructed-model runs (<c>R-WASM-1</c>).</summary>
    public bool IsObservedBrowserRuntime => FaultProfile.IsObservedBrowserRuntime;

    public bool IsFailed => Supervisor.IsSessionFailed;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool IsShuttingDown => Volatile.Read(ref _shuttingDown) != 0;

    public int TrackedLeaseCount
    {
        get
        {
            lock (_gate)
            {
                return _trackedLeases.Count;
            }
        }
    }

    /// <summary>
    /// Provision a brand-new replacement broker cohort with a fresh <see cref="SessionGeneration"/>,
    /// <see cref="SessionNonce"/>, and <see cref="BrowserMailbox"/> incarnation after broker loss, caller loss,
    /// or mailbox/handle generation exhaustion (<c>II-14 §§6, 8</c>, <c>T-PLAT-08</c>, <c>T-PLAT-13</c>).
    /// Never resets or recycles a retired or failed mailbox.
    /// </summary>
    public BrowserDynamicBrokerCohort CreateFreshReplacementCohort(BrowserDynamicCohortOptions? overrideOptions = null) =>
        new(Mount, NamespaceBackend, overrideOptions ?? Options);

    /// <summary>
    /// Execute a caller-side mailbox operation while holding this cohort's single-slot <see cref="SharedMailboxGate"/>.
    /// </summary>
    public T ExecuteMailboxExclusive<T>(Func<T> action, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        SharedMailboxGate.Wait(cancellation);
        try
        {
            return action();
        }
        finally
        {
            try
            {
                SharedMailboxGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if cohort was concurrently disposed while unwinding.
            }
        }
    }

    /// <summary>
    /// Deterministically model <c>WASM-CALLER-LOSS</c> (<c>T-PLAT-12</c>, <c>II-14 §8</c>):
    /// declares supervisor cohort failure (<c>EndSession</c>, quarantining the fixed mailbox and transitioning
    /// in-flight attempts to <c>Residual -&gt; AbandonedSession</c>), propagates fault observers to any open
    /// databases/recordsets/cursors/routes, releases cohort Web Lock grants without wedging sibling cohorts, and
    /// reclaims orphaned <see cref="BrokerHandleTable"/> handles and late async acquisitions on the broker.
    /// </summary>
    public BrowserCallerLossReport SimulateCallerWorkerLoss(
        string reason = "Caller worker lost or disconnected mid-operation (WASM-CALLER-LOSS, T-PLAT-12).",
        TimeSpan? drainTimeout = null)
    {
        // 1. Supervisor declares cohort failure (sets sticky Failed cell, quarantines mailbox, revokes sessions,
        //    marks attempts Residual -> AbandonedSession, notifies database/lease observers).
        SupervisorFailureRecord supervisorFailure = Supervisor.DeclareFailure(
            FailureObservationKind.WorkerError,
            reason,
            BrowserFailureExitKind.EndSession);

        // 2. Release any remaining cohort-tracked leases / Web Locks without touching sibling cohorts.
        TrackedDynamicLease[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _trackedLeases];
            _trackedLeases.Clear();
        }

        int releasedLeases = 0;
        foreach (TrackedDynamicLease tracked in snapshot)
        {
            if (tracked.TryMarkReleased())
            {
                releasedLeases++;
                tracked.CohortLockGrant?.Release();
                tracked.CacheSession.Dispose();
            }
        }

        // 3. Broker drains late async acquisitions (closing late handles) and reclaims orphaned BrokerHandleTable handles.
        BrowserCallerLossReclamationReport reclamation = Broker.ReclaimOrphanedHandlesAfterCallerLoss(drainTimeout);

        return new BrowserCallerLossReport
        {
            SupervisorFailure = supervisorFailure,
            Reclamation = reclamation,
            ReleasedDynamicLeasesCount = releasedLeases,
            MailboxQuarantined = Mailbox.IsRetired && Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed,
            RemainingActiveHandles = HandleTable.ActiveCount,
            RemainingReservedSlots = HandleTable.ReservedCount,
        };
    }

    /// <summary>
    /// Deterministically model <c>WASM-BROKER-LOSS</c> (<c>T-PLAT-13</c>, <c>II-14 §8</c>):
    /// kills the broker worker and has the independent lifecycle supervisor declare failure (<c>EndSession</c> or
    /// gated <c>ReturnError</c>), faulting all open dynamic databases/recordsets/cursors/leases without wedging
    /// sibling cohorts or fabricating worker-death/settlement/rollback proof.
    /// </summary>
    public SupervisorFailureRecord SimulateBrokerLoss(
        FailureObservationKind observationKind = FailureObservationKind.TerminateDecision,
        string reason = "Storage broker worker lost (WASM-BROKER-LOSS, T-PLAT-13).",
        BrowserFailureExitKind requestedExit = BrowserFailureExitKind.EndSession,
        ResidualOwnerTransferProof? transferProof = null)
    {
        Broker.KillBroker();
        SupervisorFailureRecord record = Supervisor.DeclareFailure(observationKind, reason, requestedExit, transferProof);

        // Release any tracked cohort Web Locks that were not owned by a PortableDaoDatabase observer.
        TrackedDynamicLease[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _trackedLeases];
            _trackedLeases.Clear();
        }

        foreach (TrackedDynamicLease tracked in snapshot)
        {
            if (tracked.TryMarkReleased())
            {
                tracked.CohortLockGrant?.Release();
            }
        }

        return record;
    }

    /// <summary>
    /// Controlled cohort shutdown (<c>WASM-CLOSE</c>, <c>T-PLAT-14</c>, <c>II-14 §8</c>):
    /// stops new admission, drains accepted broker work and late acquisitions, executes controlled close on any
    /// remaining dynamic sessions (sending <c>CloseHandle</c> over the F-161 mailbox and releasing Web Locks),
    /// and verifies zero remaining handle/slot/lease leaks.
    /// </summary>
    public BrowserCohortShutdownReport ExecuteControlledShutdown(TimeSpan? drainTimeout = null)
    {
        Interlocked.Exchange(ref _shuttingDown, 1);

        Broker.DrainAsyncContinuations(drainTimeout ?? TimeSpan.FromSeconds(5));

        TrackedDynamicLease[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _trackedLeases];
            _trackedLeases.Clear();
        }

        List<BrowserCloseObservation> observations = [];
        bool allOk = true;
        foreach (TrackedDynamicLease tracked in snapshot)
        {
            if (!tracked.TryMarkReleased())
            {
                continue;
            }

            BrowserCloseObservation obs = BrowserCloseCoordinator.ExecuteControlledClose(
                tracked.CacheSession.File.Session,
                closeBackendHandle: tracked.CloseHandleAction,
                releaseLease: () => tracked.CohortLockGrant?.Release());
            observations.Add(obs);
            if (!obs.Succeeded)
            {
                allOk = false;
            }
            tracked.CacheSession.Dispose();
        }

        int activeHandles = HandleTable.ActiveCount;
        int reservedSlots = HandleTable.ReservedCount;
        return new BrowserCohortShutdownReport
        {
            Succeeded = allOk && activeHandles == 0 && reservedSlots == 0,
            ClosedSessionsCount = observations.Count,
            RemainingActiveHandles = activeHandles,
            RemainingReservedSlots = reservedSlots,
            RemainingTrackedLeases = TrackedLeaseCount,
            SessionObservations = observations,
        };
    }

    /// <summary>
    /// Allocates one dynamically grown temporary spill backing file through this cohort's storage broker over the
    /// F-161 mailbox (<c>WASM-SPILL</c>, <c>T-PLAT-06</c>, <c>II-14 §§4, 10</c>). Returns <c>null</c> cleanly if the
    /// cohort is failed, retired, shutting down, or if mount/broker quota refuses creation.
    /// </summary>
    public IPositionedFile? TryAllocateBrokerSpillBacking(int spillSlotIndex, CancellationToken cancellation = default)
    {
        if (IsDisposed || IsShuttingDown || IsFailed || Mailbox.IsRetired || !Mount.AllowsCreate)
        {
            return null;
        }

        string spillPath = $"__calcdb_spill_{SessionNonce}_{spillSlotIndex}_{Interlocked.Increment(ref _nextSpillSeq)}.tmp";
        BrowserPathResolutionResult resolved = Mount.ResolvePath(spillPath, forCreate: true);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            return null;
        }

        byte[] pathUtf8 = Encoding.UTF8.GetBytes(spillPath);
        if (pathUtf8.Length == 0 || pathUtf8.Length > Mailbox.ArenaCapacity)
        {
            return null;
        }

        BrokerHandle handle;
        EntryBinding? binding;
        try
        {
            (handle, binding) = ExecuteMailboxExclusive(() =>
            {
                if (IsDisposed || IsShuttingDown || IsFailed || Mailbox.IsRetired)
                {
                    return (BrokerHandle.Absent, (EntryBinding?)null);
                }
                Broker.AcknowledgeCancellationBaseline(Mailbox.LoadCancellationGeneration());
                BrowserTransferResult acq = TransferClient.ExecuteSingleRequest(
                    BrowserMailboxOp.AcquireHandle,
                    inputHandle: BrokerHandle.Absent,
                    fileIncarnation: Mount.MountIncarnation,
                    canonicalEntryKey: resolved.CanonicalEntryKey,
                    fileOffset: 0,
                    requestedByteCount: 0,
                    writeOrPathPayload: pathUtf8,
                    readDestination: Span<byte>.Empty,
                    flags: BrowserMailboxRequestOptions.CreateIfAbsent | BrowserMailboxRequestOptions.ExclusiveCreate,
                    cancellation: cancellation);

                if (acq.OutcomeKind != BrowserTransferOutcomeKind.Completed ||
                    acq.Response?.TerminalStatus != BrowserMailboxTerminalStatus.Complete ||
                    acq.AcquiredHandle is not { IsAbsent: false } acquired)
                {
                    return (BrokerHandle.Absent, (EntryBinding?)null);
                }

                if (!HandleTable.TryGetEntryBinding(acquired, out EntryBinding? b) || b is null)
                {
                    _ = TransferClient.ExecuteSingleRequest(
                        BrowserMailboxOp.CloseHandle,
                        inputHandle: acquired,
                        fileIncarnation: Mount.MountIncarnation,
                        canonicalEntryKey: resolved.CanonicalEntryKey,
                        fileOffset: 0,
                        requestedByteCount: 0,
                        writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                        readDestination: Span<byte>.Empty);
                    return (BrokerHandle.Absent, (EntryBinding?)null);
                }

                return (acquired, b);
            }, cancellation);
        }
        catch
        {
            return null;
        }

        if (handle.IsAbsent || binding is null)
        {
            return null;
        }

        BrowserFileSession spillSession = new(
            binding.EntryIncarnation,
            binding,
            FaultProfile,
            observedExtent: 0);
        Supervisor.RegisterSession(spillSession);

        BrowserPositionedFile positioned = BrowserPositionedFile.CreateBrokered(
            spillSession,
            TransferClient,
            handle,
            Mailbox.ArenaCapacity,
            Options.StoragePartitionId,
            sharedMailboxGate: SharedMailboxGate,
            serializeReadsWithGate: true);

        return new BrokerSpillPositionedFile(this, positioned, binding.CanonicalEntryKey, binding.EntryIncarnation);
    }

    private long _nextSpillSeq;

    /// <summary>
    /// Disposes a broker-backed temporary spill file by closing its broker handle, unregistering its short-lived
    /// session from <see cref="BrowserLifecycleSupervisor"/>, and removing its owned temporary namespace entry
    /// (matching exact canonical key + incarnation; <c>WASM-SPILL</c>, <c>T-PLAT-06/16</c>).
    /// </summary>
    private sealed class BrokerSpillPositionedFile(
        BrowserDynamicBrokerCohort cohort,
        BrowserPositionedFile inner,
        string canonicalEntryKey,
        ulong incarnation) : IPositionedFile
    {
        private int _disposed;

        public ulong Incarnation => inner.Incarnation;
        public FileIdentity Identity => inner.Identity;
        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);
        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            inner.WriteAt(offset, buffer, cancellation);
        public FileOperationResult Flush() => inner.Flush();
        public ulong GetExtent() => inner.GetExtent();
        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    inner.Dispose();
                }
                finally
                {
                    cohort.Supervisor.UnregisterSession(inner.Session);
                    if (cohort.NamespaceBackend is InMemoryBrowserNamespaceBackend memNs)
                    {
                        memNs.RemoveEntryIfIncarnationMatches(canonicalEntryKey, incarnation);
                    }
                }
            }
        }
    }

    internal bool TryTrackLease(TrackedDynamicLease lease)
    {
        lock (_gate)
        {
            if (IsFailed || IsShuttingDown || IsDisposed)
            {
                return false;
            }
            _trackedLeases.Add(lease);
            return true;
        }
    }

    internal void UntrackLease(TrackedDynamicLease lease)
    {
        lock (_gate)
        {
            _trackedLeases.Remove(lease);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!IsFailed)
        {
            try
            {
                ExecuteControlledShutdown(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Best-effort drain during Dispose.
            }
        }
        else
        {
            TrackedDynamicLease[] remaining;
            lock (_gate)
            {
                remaining = [.. _trackedLeases];
                _trackedLeases.Clear();
            }
            foreach (TrackedDynamicLease tracked in remaining)
            {
                if (tracked.TryMarkReleased())
                {
                    tracked.CohortLockGrant?.Release();
                    tracked.CacheSession.Dispose();
                }
            }
        }

        SharedMailboxGate.Dispose();
    }

    /// <summary>Execution dispatcher bound to this cohort's broker wakes and async continuations.</summary>
    public IBrowserWorkDispatcher WorkDispatcher { get; }

    /// <summary>
    /// Single-thread-safe async variant of <see cref="SimulateCallerWorkerLoss"/> (<c>WASM-CALLER-LOSS</c>,
    /// <c>T-PLAT-12</c>, <c>II-14 §8</c>) that awaits broker continuation reclamation cooperatively without blocking.
    /// </summary>
    public async Task<BrowserCallerLossReport> SimulateCallerWorkerLossAsync(
        string reason = "Caller worker lost or disconnected mid-operation (WASM-CALLER-LOSS, T-PLAT-12).",
        CancellationToken cancellation = default)
    {
        SupervisorFailureRecord supervisorFailure = Supervisor.DeclareFailure(
            FailureObservationKind.WorkerError,
            reason,
            BrowserFailureExitKind.EndSession);

        TrackedDynamicLease[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _trackedLeases];
            _trackedLeases.Clear();
        }

        int releasedLeases = 0;
        foreach (TrackedDynamicLease tracked in snapshot)
        {
            if (tracked.TryMarkReleased())
            {
                releasedLeases++;
                tracked.CohortLockGrant?.Release();
                tracked.CacheSession.Dispose();
            }
        }

        BrowserCallerLossReclamationReport reclamation = await Broker
            .ReclaimOrphanedHandlesAfterCallerLossAsync(cancellation)
            .ConfigureAwait(false);

        return new BrowserCallerLossReport
        {
            SupervisorFailure = supervisorFailure,
            Reclamation = reclamation,
            ReleasedDynamicLeasesCount = releasedLeases,
            MailboxQuarantined = Mailbox.IsRetired && Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed,
            RemainingActiveHandles = HandleTable.ActiveCount,
            RemainingReservedSlots = HandleTable.ReservedCount,
        };
    }

    /// <summary>
    /// Single-thread-safe async variant of <see cref="ExecuteControlledShutdown"/> (<c>WASM-CLOSE</c>,
    /// <c>T-PLAT-14</c>, <c>II-14 §8</c>) that drains broker continuations cooperatively without blocking.
    /// </summary>
    public async Task<BrowserCohortShutdownReport> ExecuteControlledShutdownAsync(CancellationToken cancellation = default)
    {
        Interlocked.Exchange(ref _shuttingDown, 1);

        await Broker.DrainAsyncContinuationsAsync(cancellation).ConfigureAwait(false);

        TrackedDynamicLease[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _trackedLeases];
            _trackedLeases.Clear();
        }

        List<BrowserCloseObservation> observations = [];
        bool allOk = true;
        foreach (TrackedDynamicLease tracked in snapshot)
        {
            if (!tracked.TryMarkReleased())
            {
                continue;
            }

            BrowserCloseObservation obs = BrowserCloseCoordinator.ExecuteControlledClose(
                tracked.CacheSession.File.Session,
                closeBackendHandle: tracked.CloseHandleAction,
                releaseLease: () => tracked.CohortLockGrant?.Release());
            observations.Add(obs);
            if (!obs.Succeeded)
            {
                allOk = false;
            }
            tracked.CacheSession.Dispose();
        }

        int activeHandles = HandleTable.ActiveCount;
        int reservedSlots = HandleTable.ReservedCount;
        return new BrowserCohortShutdownReport
        {
            Succeeded = allOk && activeHandles == 0 && reservedSlots == 0 && TrackedLeaseCount == 0,
            ClosedSessionsCount = observations.Count,
            RemainingActiveHandles = activeHandles,
            RemainingReservedSlots = reservedSlots,
            RemainingTrackedLeases = TrackedLeaseCount,
            SessionObservations = observations,
        };
    }
}

/// <summary>
/// Concrete <see cref="IBrowserDynamicRouteAcquirer"/> for <c>W-08/browser-dynamic-path</c> (<c>pr9k</c>,
/// <c>II-14 §§4–8</c>, <c>F-160..F-163</c>, <c>R-WASM-1: WASM-OPEN, WASM-MAILBOX, WASM-CANCEL, WASM-CALLER-LOSS,
/// WASM-BROKER-LOSS, WASM-CLOSE, WASM-IDENTITY</c>, <c>T-PLAT-05..14/19</c>, <c>T-INT-57/59</c>):
/// acquires unprepared mounted browser databases dynamically over a <see cref="BrowserDynamicBrokerCohort"/>
/// using the fixed 128-byte LE <see cref="BrowserMailbox"/> and bounded arena, returning an owned
/// <see cref="BrowserOpenRouteLease"/> backed by <see cref="BrowserPositionedFile"/> and
/// <see cref="BrowserReadCacheSession"/>.
/// </summary>
public sealed class BrowserDynamicRouteAcquirer : IBrowserDynamicRouteAcquirer, IBrowserDynamicCreateAcquirer, IDisposable
{
    private const string WorkspaceErrorSource = "DAO.Workspace";

    private readonly Lock _gate = new();
    private readonly bool _ownsCohort;
    private BrowserDynamicBrokerCohort _cohort;
    private int _disposed;

    public BrowserDynamicRouteAcquirer(BrowserDynamicBrokerCohort cohort, bool ownsCohort = false)
    {
        ArgumentNullException.ThrowIfNull(cohort);
        _cohort = cohort;
        _ownsCohort = ownsCohort;
    }

    public BrowserDynamicBrokerCohort Cohort
    {
        get
        {
            lock (_gate)
            {
                return _cohort;
            }
        }
    }

    public bool IsObservedBrowserRuntime => Cohort.IsObservedBrowserRuntime;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Replace a failed, retired, or shut-down cohort with a fresh <see cref="BrowserDynamicBrokerCohort"/>
    /// carrying a new session generation, nonce, and mailbox incarnation (<c>II-14 §§6, 8</c>, <c>T-PLAT-08/13</c>).
    /// </summary>
    public void AttachFreshCohort(BrowserDynamicBrokerCohort freshCohort)
    {
        ArgumentNullException.ThrowIfNull(freshCohort);
        if (freshCohort.IsFailed || freshCohort.Mailbox.IsRetired)
        {
            throw new ArgumentException("Replacement cohort must be live with a fresh unretired mailbox (II-14 §§6, 8).", nameof(freshCohort));
        }

        BrowserDynamicBrokerCohort previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            previous = _cohort;
            _cohort = freshCohort;
        }

        if (_ownsCohort && !ReferenceEquals(previous, freshCohort))
        {
            previous.Dispose();
        }
    }

    public BrowserRouteAcquireResult TryAcquireDynamic(BrowserOpenRouteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (IsDisposed)
        {
            return Fail(PortableHResults.E_FAIL, "BrowserDynamicOpen.AcquirerDisposed", "BrowserDynamicRouteAcquirer has been disposed.");
        }

        // 1. Validate execution/storage profile before touching any storage boundary (II-14 §§2, 4; T-PLAT-05, T-INT-57).
        BrowserExecutionProfile exec = request.ActiveBinding.ExecutionProfile;
        if (exec.SuspensionPolicy == SuspensionPolicy.JspiUnqualifiedRefused)
        {
            return Refuse("NotModelled.JspiSuspension", "JSPI stack suspension is unqualified; dynamic browser opens require synchronous BlockedCallerLocal mailbox wait (II-14 §§2, 4).");
        }
        if (exec.IsPrestagedOnly || request.ActiveBinding.StorageProfile.Enumeration == NamespaceEnumerationSemantics.FixedPrestagedSetOnly)
        {
            return Refuse("NotImplemented.DynamicAcquisitionPrestagedOnly", $"Database '{request.RequestedName}' cannot be acquired dynamically on a prestaged-only session (II-14 §4).");
        }
        if (string.IsNullOrWhiteSpace(exec.StorageBrokerId))
        {
            return Fail(PortableHResults.E_FAIL, "ExecutionPolicy.MissingStorageBroker", "Dynamic browser database acquisition requires a dedicated storage broker (II-14 §4, F-160).");
        }
        if (exec.StorageBrokerCanInvokeRuntime)
        {
            return Fail(PortableHResults.E_FAIL, "ExecutionPolicy.BrokerCannotInvokeRuntime", "Storage broker is VFS-only and cannot invoke CalcVBA or the runtime owner (II-14 §4).");
        }
        if (!request.ReadOnly && !request.AllowWritable)
        {
            return Refuse("NotImplemented.BrowserWritableOpen", "W-08/browser-dynamic-path admits ReadOnly=true dynamic opens only; writable browser mutation belongs to W-08/browser-query-write.");
        }

        BrowserDynamicBrokerCohort cohort = Cohort;
        if (cohort.IsDisposed || cohort.IsShuttingDown)
        {
            return Fail(PortableHResults.E_FAIL, "BrowserDynamicOpen.CohortClosed", "Browser dynamic broker cohort is shutting down or disposed.");
        }
        if (!cohort.Mount.AllowsDynamicAcquisition)
        {
            return Refuse("NotModelled.BrowserDynamicAcquisitionDisabled", $"Browser mount '{cohort.Mount.MountId}' does not permit dynamic runtime acquisition.");
        }

        // 2. Refuse failed cohort / retired mailbox BEFORE attempting any mailbox publication (II-14 §§6, 8; T-PLAT-08/13).
        if (cohort.Supervisor.IsSessionFailed)
        {
            return Fail(
                PortableHResults.E_FAIL,
                "BrowserBrokerLoss.CohortFailed",
                $"Storage broker cohort failed ({cohort.Supervisor.FailureRecord?.ObservationKind}); dynamic open requires a fresh replacement cohort (II-14 §8).");
        }
        if (cohort.Mailbox.IsRetired)
        {
            return Fail(
                PortableHResults.E_FAIL,
                "BrowserMailbox.RetiredRequiresFreshSession",
                "Shared mailbox is retired (generation exhausted or failed); dynamic open requires a fresh cohort and mailbox (II-14 §6, T-PLAT-08).");
        }

        // 3. Enforce WASM-IDENTITY / BrowserMount path admission BEFORE any mailbox or backend traffic (II-14 §5, T-PLAT-19).
        BrowserPathResolutionResult resolved = cohort.Mount.ResolvePath(request.RequestedName, forCreate: false);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            return Refuse(resolved.RefusalReason ?? "NotModelled.UnadmittedBrowserPath", resolved.Detail);
        }

        byte[] pathUtf8 = Encoding.UTF8.GetBytes(request.RequestedName);
        if (pathUtf8.Length == 0 || pathUtf8.Length > cohort.Mailbox.ArenaCapacity)
        {
            return Fail(
                PortableHResults.E_INVALIDARG,
                "BrowserMailbox.PathExceedsArenaCapacity",
                $"Requested path UTF-8 byte length ({pathUtf8.Length}) exceeds fixed mailbox arena capacity ({cohort.Mailbox.ArenaCapacity} bytes; II-14 §6, T-PLAT-07).");
        }

        if (request.Cancellation.IsCancellationRequested)
        {
            return Fail(
                PortableHResults.E_FAIL,
                "BrowserDynamicOpen.Cancelled",
                $"Dynamic open for '{request.RequestedName}' was cancelled before mailbox publication (WASM-CANCEL).");
        }

        // 4. Acquire broker handle & query extent synchronously over the F-161 mailbox (zero JSPI; T-PLAT-05..11).
        BrokerHandle acquiredHandle = BrokerHandle.Absent;
        EntryBinding? binding = null;
        CooperatingLockGrant? cohortLockGrant = null;
        ulong observedExtent = 0;
        HostInvocationRecord outerInvocation = cohort.Supervisor.BeginHostInvocation($"DynamicOpen:{resolved.CanonicalEntryKey}");

        try
        {
            cohort.SharedMailboxGate.Wait(request.Cancellation);
        }
        catch (OperationCanceledException)
        {
            outerInvocation.CloseByFailure("Cancelled while awaiting broker mailbox slot.", hasUncertainEffects: false);
            return Fail(
                PortableHResults.E_FAIL,
                "BrowserDynamicOpen.Cancelled",
                $"Dynamic open for '{request.RequestedName}' was cancelled while waiting for the single-slot mailbox (WASM-CANCEL).");
        }
        catch (ObjectDisposedException)
        {
            outerInvocation.CloseByFailure("Cohort disposed while awaiting broker mailbox slot.", hasUncertainEffects: false);
            return Fail(
                PortableHResults.E_FAIL,
                "BrowserDynamicOpen.CohortClosed",
                "Browser dynamic broker cohort was disposed while awaiting the single-slot mailbox.");
        }

        bool acquiredHandleLiveOnBroker = false;
        try
        {
            // Re-check lifecycle state inside the single-slot gate in case failure/shutdown raced while waiting.
            if (cohort.IsDisposed || cohort.IsShuttingDown)
            {
                outerInvocation.CloseByFailure("Cohort closed before mailbox publication.", hasUncertainEffects: false);
                return Fail(PortableHResults.E_FAIL, "BrowserDynamicOpen.CohortClosed", "Browser dynamic broker cohort is shutting down or disposed.");
            }
            if (cohort.Supervisor.IsSessionFailed)
            {
                outerInvocation.CloseByFailure("Cohort failed before mailbox publication.", hasUncertainEffects: false);
                return Fail(
                    PortableHResults.E_FAIL,
                    "BrowserBrokerLoss.CohortFailed",
                    $"Storage broker cohort failed ({cohort.Supervisor.FailureRecord?.ObservationKind}); dynamic open requires a fresh replacement cohort (II-14 §8).");
            }
            if (cohort.Mailbox.IsRetired)
            {
                outerInvocation.CloseByFailure("Mailbox retired before publication.", hasUncertainEffects: false);
                return Fail(
                    PortableHResults.E_FAIL,
                    "BrowserMailbox.RetiredRequiresFreshSession",
                    "Shared mailbox is retired (generation exhausted or failed); dynamic open requires a fresh cohort and mailbox (II-14 §6, T-PLAT-08).");
            }
            // Advance broker cancellation baseline for this fresh outer admitted call so a previously cancelled
            // operation never poisons subsequent clean opens (II-14 §8, WASM-CANCEL).
            cohort.Broker.AcknowledgeCancellationBaseline(cohort.Mailbox.LoadCancellationGeneration());

            BrowserMailboxRequestOptions acqFlags = request.ReadOnly
                ? BrowserMailboxRequestOptions.ReadOnly
                : BrowserMailboxRequestOptions.None;

            BrowserTransferResult acqResult = cohort.TransferClient.ExecuteSingleRequest(
                BrowserMailboxOp.AcquireHandle,
                inputHandle: BrokerHandle.Absent,
                fileIncarnation: cohort.Mount.MountIncarnation,
                canonicalEntryKey: resolved.CanonicalEntryKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: pathUtf8,
                readDestination: Span<byte>.Empty,
                flags: acqFlags,
                cancellation: request.Cancellation);

            if (acqResult.OutcomeKind == BrowserTransferOutcomeKind.AbandonedSession)
            {
                outerInvocation.CloseByFailure(acqResult.Detail ?? "Broker cohort abandoned during AcquireHandle.", hasUncertainEffects: true);
                throw new BrowserCohortAbandonedException(
                    acqResult.FailureRecord,
                    acqResult.Attempt,
                    acqResult.Detail ?? "Browser storage cohort ended via EndSession during dynamic open (II-14 §8, T-PLAT-13).");
            }

            if (acqResult.OutcomeKind == BrowserTransferOutcomeKind.FailedCall)
            {
                outerInvocation.CloseByFailure(acqResult.Detail ?? "Broker loss ReturnError during AcquireHandle.", hasUncertainEffects: true);
                return Fail(
                    PortableHResults.E_FAIL,
                    "BrowserRead.BrokerLossReturnError",
                    acqResult.FailureRecord?.Detail ?? acqResult.Detail ?? "Storage broker failed during dynamic open (ReturnError exit).");
            }

            if (acqResult.OutcomeKind == BrowserTransferOutcomeKind.MailboxRetiredOrExhausted)
            {
                outerInvocation.CloseByFailure(acqResult.Detail ?? "Mailbox retired during AcquireHandle.", hasUncertainEffects: false);
                return Fail(
                    PortableHResults.E_FAIL,
                    "BrowserMailbox.RetiredRequiresFreshSession",
                    acqResult.Detail ?? "Shared mailbox retired or generation exhausted (II-14 §6, T-PLAT-08).");
            }

            if (acqResult.Response is not { } resp)
            {
                outerInvocation.CloseByFailure(acqResult.Detail ?? "No mailbox response for AcquireHandle.", hasUncertainEffects: false);
                return Fail(PortableHResults.E_FAIL, "BrowserDynamicOpen.AcquisitionFailed", acqResult.Detail ?? "AcquireHandle produced no response.");
            }

            if (resp.TerminalStatus == BrowserMailboxTerminalStatus.Cancelled)
            {
                outerInvocation.CloseByFailure("Dynamic open cancelled in flight.", hasUncertainEffects: false);
                return Fail(
                    PortableHResults.E_FAIL,
                    "BrowserDynamicOpen.Cancelled",
                    $"Dynamic open for '{request.RequestedName}' was cancelled in flight (WASM-CANCEL, T-PLAT-11).");
            }

            if (resp.TerminalStatus != BrowserMailboxTerminalStatus.Complete || acqResult.AcquiredHandle is not { IsAbsent: false } handle)
            {
                outerInvocation.CloseByFailure(acqResult.Detail ?? "AcquireHandle failed.", hasUncertainEffects: false);
                return MapAcquisitionFailure(request.RequestedName, resp, acqResult.Detail);
            }

            acquiredHandle = handle;
            acquiredHandleLiveOnBroker = true;

            // 5. Validate WASM-IDENTITY metadata (never transfer backend handle; reject canonical mismatch / locator-only / readwrite-unsafe).
            if (!cohort.HandleTable.TryGetEntryBinding(acquiredHandle, out binding) || binding is null)
            {
                CloseHandleQuietlyLocked(cohort, acquiredHandle, cohort.Mount.MountIncarnation, resolved.CanonicalEntryKey);
                acquiredHandleLiveOnBroker = false;
                outerInvocation.CloseByFailure("Acquired handle binding unavailable.", hasUncertainEffects: false);
                return Fail(PortableHResults.E_FAIL, "BrowserIdentity.BindingUnavailable", $"Handle {acquiredHandle} binding was not found in BrokerHandleTable.");
            }

            if (!string.Equals(binding.CanonicalEntryKey, resolved.CanonicalEntryKey, StringComparison.Ordinal))
            {
                CloseHandleQuietlyLocked(cohort, acquiredHandle, binding.EntryIncarnation, binding.CanonicalEntryKey);
                acquiredHandleLiveOnBroker = false;
                outerInvocation.CloseByFailure("Canonical entry key mismatch.", hasUncertainEffects: false);
                return Fail(
                    PortableHResults.E_FAIL,
                    "BrowserIdentity.CanonicalKeyMismatch",
                    $"Acquired binding canonical key '{binding.CanonicalEntryKey}' disagrees with mount key '{resolved.CanonicalEntryKey}' (WASM-IDENTITY, T-PLAT-19).");
            }

            if (cohort.Options.RejectLocatorOnlyIdentity && binding.IsSameEntryLocatorOnly)
            {
                CloseHandleQuietlyLocked(cohort, acquiredHandle, binding.EntryIncarnation, binding.CanonicalEntryKey);
                acquiredHandleLiveOnBroker = false;
                outerInvocation.CloseByFailure("Locator-only isSameEntry rejected.", hasUncertainEffects: false);
                return Fail(
                    PortableHResults.E_FAIL,
                    "BrowserIdentity.LocatorOnlyInsufficient",
                    $"Entry '{binding.CanonicalEntryKey}' carries locator-only isSameEntry evidence without persistent incarnation proof (WASM-IDENTITY, T-PLAT-19).");
            }

            // 6. Optional cohort cooperating Web Lock acquisition (released on close, error, cancel, or caller/broker loss).
            if (cohort.Options.AcquireCohortWebLock && cohort.Options.LockCoordinator is { } lockCoord)
            {
                bool requireExclusive = request.Exclusive || !request.ReadOnly;
                CooperatingLockMode lockMode = requireExclusive ? CooperatingLockMode.Exclusive : CooperatingLockMode.Shared;
                CooperatingHostOperation lockOp = !request.ReadOnly
                    ? CooperatingHostOperation.WriterSession
                    : CooperatingHostOperation.ReaderSession;
                string lockOwner = $"{cohort.Options.CallerWorkerId}:{cohort.SessionNonce}:{acquiredHandle.Slot}:{acquiredHandle.Generation}";
                CooperatingLockGrantResult lockRes = lockCoord.TryAcquire(
                    cohort.Options.StoragePartitionId,
                    binding.CanonicalEntryKey,
                    lockOwner,
                    lockMode,
                    lockOp);
                if (!lockRes.Granted || lockRes.Grant is null)
                {
                    CloseHandleQuietlyLocked(cohort, acquiredHandle, binding.EntryIncarnation, binding.CanonicalEntryKey);
                    acquiredHandleLiveOnBroker = false;
                    outerInvocation.CloseByFailure(lockRes.Detail, hasUncertainEffects: false);
                    string lockCode = lockRes.RefusalReason ?? "BrowserLock.IncompatibleLockHeld";
                    return lockCode.StartsWith("NotModelled.", StringComparison.Ordinal)
                        ? Refuse(lockCode, lockRes.Detail)
                        : Fail(PortableHResults.E_FAIL, lockCode, lockRes.Detail);
                }
                cohortLockGrant = lockRes.Grant;
            }

            // 7. Query exact file extent through F-161 mailbox on the newly acquired handle.
            BrowserTransferResult extResult = cohort.TransferClient.ExecuteSingleRequest(
                BrowserMailboxOp.GetExtent,
                inputHandle: acquiredHandle,
                fileIncarnation: binding.EntryIncarnation,
                canonicalEntryKey: binding.CanonicalEntryKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: Span<byte>.Empty,
                cancellation: request.Cancellation);

            if (extResult.OutcomeKind == BrowserTransferOutcomeKind.AbandonedSession)
            {
                cohortLockGrant?.Release();
                cohortLockGrant = null;
                acquiredHandleLiveOnBroker = false;
                outerInvocation.CloseByFailure(extResult.Detail ?? "Broker cohort abandoned during GetExtent.", hasUncertainEffects: true);
                throw new BrowserCohortAbandonedException(
                    extResult.FailureRecord,
                    extResult.Attempt,
                    extResult.Detail ?? "Browser storage cohort ended via EndSession during GetExtent (II-14 §8, T-PLAT-13).");
            }

            if (extResult.OutcomeKind != BrowserTransferOutcomeKind.Completed ||
                extResult.Response?.TerminalStatus != BrowserMailboxTerminalStatus.Complete ||
                !extResult.ResultExtent.HasValue)
            {
                bool wasCancelled = extResult.Response?.TerminalStatus == BrowserMailboxTerminalStatus.Cancelled;
                if (extResult.OutcomeKind != BrowserTransferOutcomeKind.FailedCall)
                {
                    CloseHandleQuietlyLocked(cohort, acquiredHandle, binding.EntryIncarnation, binding.CanonicalEntryKey);
                }
                acquiredHandleLiveOnBroker = false;
                cohortLockGrant?.Release();
                cohortLockGrant = null;
                bool isBrokerLossReturnError = extResult.OutcomeKind == BrowserTransferOutcomeKind.FailedCall;
                outerInvocation.CloseByFailure(
                    extResult.Detail ?? "GetExtent failed after acquisition.",
                    hasUncertainEffects: isBrokerLossReturnError);
                return wasCancelled
                    ? Fail(PortableHResults.E_FAIL, "BrowserDynamicOpen.Cancelled", $"Dynamic open for '{request.RequestedName}' was cancelled during GetExtent (WASM-CANCEL).")
                    : Fail(PortableHResults.E_FAIL,
                        isBrokerLossReturnError
                            ? "BrowserRead.BrokerLossReturnError"
                            : "BrowserDynamicOpen.GetExtentFailed",
                        extResult.Detail ?? "Failed to read file extent on acquired broker handle.");
            }

            observedExtent = extResult.ResultExtent.Value;
        }
        finally
        {
            try
            {
                cohort.SharedMailboxGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if cohort was concurrently disposed.
            }
        }

        // 8. Construct BrowserFileSession -> BrowserPositionedFile -> BrowserReadCacheSession (budget-checked when MemoryBudget is attached).
        BrowserFileSession? fileSession = null;
        BrowserPositionedFile? positionedFile = null;
        BrowserReadCacheSession? cacheSession = null;
        BrowserDynamicBrokerCohort.TrackedDynamicLease? tracked = null;

        try
        {
            fileSession = new BrowserFileSession(
                binding!.EntryIncarnation,
                binding,
                cohort.FaultProfile,
                observedExtent,
                lease: cohortLockGrant);
            cohort.Supervisor.RegisterSession(fileSession);

            positionedFile = BrowserPositionedFile.CreateBrokered(
                fileSession,
                cohort.TransferClient,
                acquiredHandle,
                cohort.Mailbox.ArenaCapacity,
                cohort.Options.StoragePartitionId,
                sharedMailboxGate: cohort.SharedMailboxGate);

            if (cohort.MemoryBudget is { } budget)
            {
                BrowserReadCacheCreationResult created = BrowserReadCacheSession.TryCreateWithBudget(
                    positionedFile,
                    cohort.Options.PageSize,
                    cohort.Options.DefaultFrameCount,
                    budget,
                    linearMemory: cohort.Options.LinearMemory,
                    brokerMailbox: cohort.Mailbox,
                    supervisor: cohort.Supervisor,
                    ownsFile: true,
                    sharedBrokerSlotGate: cohort.SharedMailboxGate);

                if (!created.Succeeded || created.Session is null)
                {
                    if (acquiredHandleLiveOnBroker && !cohort.IsFailed)
                    {
                        CloseHandleSerialized(cohort, positionedFile);
                    }
                    positionedFile.Dispose();
                    cohortLockGrant?.Release();
                    outerInvocation.CloseByFailure(created.Detail, hasUncertainEffects: false);
                    return Fail(
                        PortableHResults.E_OUTOFMEMORY,
                        created.RefusalReason ?? "BrowserMemory.BudgetExhausted",
                        created.Detail);
                }

                cacheSession = created.Session;
            }
            else
            {
                cacheSession = new BrowserReadCacheSession(
                    positionedFile,
                    cohort.Options.PageSize,
                    cohort.Options.DefaultFrameCount,
                    linearMemory: cohort.Options.LinearMemory,
                    brokerMailbox: cohort.Mailbox,
                    supervisor: cohort.Supervisor,
                    ownsFile: true,
                    sharedBrokerSlotGate: cohort.SharedMailboxGate);
            }

            BrowserPositionedFile localPositioned = positionedFile;
            BrowserFileSession localSession = fileSession;
            Func<BrowserPrimitiveResult> serializedCloseHandle = () => CloseHandleSerialized(cohort, localPositioned);

            tracked = new BrowserDynamicBrokerCohort.TrackedDynamicLease(
                binding.CanonicalEntryKey,
                acquiredHandle,
                cacheSession,
                cohortLockGrant,
                serializedCloseHandle);

            if (!cohort.TryTrackLease(tracked) || !outerInvocation.TryDeliverSuccess(acquiredHandle))
            {
                cohort.UntrackLease(tracked);
                if (tracked.TryMarkReleased())
                {
                    if (!cohort.IsFailed && !localSession.IsRevoked && !localSession.IsClosed)
                    {
                        _ = serializedCloseHandle();
                    }
                    cohortLockGrant?.Release();
                    cacheSession.Dispose();
                }

                if (cohort.Supervisor.FailureRecord is { SelectedExit: BrowserFailureExitKind.EndSession } endFailure)
                {
                    throw new BrowserCohortAbandonedException(
                        endFailure,
                        null,
                        endFailure.Detail);
                }

                return Fail(
                    PortableHResults.E_FAIL,
                    cohort.Supervisor.IsSessionFailed ? "BrowserRead.BrokerLossReturnError" : "BrowserDynamicOpen.CohortClosed",
                    cohort.Supervisor.FailureRecord?.Detail ?? "Cohort closed or failed before dynamic open lease could be delivered.");
            }

            // 9. Build route-matched BrowserDatabaseOpenOptions & BrowserOpenRouteLease (preserving ActiveBinding & W-02 domain).
            BrowserReaderDomainOptions domainOptions = new()
            {
                TargetDeclaration = request.ActiveBinding.TargetDeclaration,
                ExecutionProfile = request.ActiveBinding.ExecutionProfile with
                {
                    DefaultDatabaseRoute = StorageRouteKind.BrokerOwnedHandle,
                },
                StorageProfile = request.ActiveBinding.StorageProfile with
                {
                    RouteKind = StorageRouteKind.BrokerOwnedHandle,
                },
                ActiveBinding = request.ActiveBinding,
                ParticipantContext = DomainParticipantContext.FromBinding(request.ActiveBinding),
            };

            BrowserDatabaseOpenOptions openOptions = (cohort.Options.DatabaseOpenOptionsTemplate ?? new BrowserDatabaseOpenOptions()) with
            {
                DomainOptions = domainOptions,
                OwnsCacheSession = false,
            };

            BrowserDynamicBrokerCohort.TrackedDynamicLease localTracked = tracked;
            Action onRelease = () =>
            {
                cohort.UntrackLease(localTracked);
                if (localTracked.TryMarkReleased())
                {
                    if (!cohort.IsFailed && !localSession.IsRevoked && !localSession.IsClosed)
                    {
                        _ = serializedCloseHandle();
                    }
                    cohortLockGrant?.Release();
                }
            };

            BrowserOpenRouteLease lease = new(
                canonicalFileKey: binding.CanonicalEntryKey,
                routeKind: StorageRouteKind.BrokerOwnedHandle,
                cacheSession: cacheSession,
                openOptions: openOptions,
                readerAdmission: null,
                ownsCacheSession: true,
                onRelease: onRelease,
                isSharedCacheSession: false,
                snapshotGenerationTag: null,
                lifecycleSupervisor: cohort.Supervisor,
                closeHandleAction: serializedCloseHandle);

            return new BrowserRouteAcquireResult(true, lease, null);
        }
        catch (BrowserCohortAbandonedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (tracked is not null)
            {
                cohort.UntrackLease(tracked);
                tracked.TryMarkReleased();
            }

            if (positionedFile is not null)
            {
                if (acquiredHandleLiveOnBroker && !cohort.IsFailed)
                {
                    CloseHandleSerialized(cohort, positionedFile);
                }
            }
            else if (acquiredHandleLiveOnBroker && !cohort.IsFailed && binding is not null)
            {
                try
                {
                    cohort.ExecuteMailboxExclusive(() =>
                    {
                        CloseHandleQuietlyLocked(cohort, acquiredHandle, binding.EntryIncarnation, binding.CanonicalEntryKey);
                        return true;
                    });
                }
                catch
                {
                    // Best-effort cleanup on unexpected construction failure.
                }
            }

            if (cacheSession is not null)
            {
                cacheSession.Dispose();
            }
            else
            {
                positionedFile?.Dispose();
            }

            cohortLockGrant?.Release();
            outerInvocation.CloseByFailure($"Post-acquisition setup threw {ex.GetType().Name}: {ex.Message}", hasUncertainEffects: false);
            throw;
        }
    }

    /// <summary>
    /// Dynamically creates a brand-new database image over this cohort's storage broker (<c>W-08/browser-query-write</c>,
    /// <c>II-14 §5.1</c>, <c>R-WASM-1 WASM-CREATE</c>, <c>T-PLAT-65</c>): holds exclusive namespace admission across
    /// absent-entry check and creation request, never overwrites an existing entry, writes the complete synthesized
    /// native page image before publishing any binding, and removes only the proved owned entry on incomplete-image
    /// failure while preserving accepted databases if public reply delivery fails.
    /// </summary>
    public BrowserCreateDatabaseResult TryCreateDynamic(
        BrowserCreateDatabaseRequest request,
        byte[][] synthesizedPages)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(synthesizedPages);
        if (synthesizedPages.Length == 0 || synthesizedPages[0].Length < 512)
        {
            throw new ArgumentException("Synthesized database image must contain at least one page.", nameof(synthesizedPages));
        }

        if (IsDisposed)
        {
            return CreateFail(PortableHResults.E_FAIL, "BrowserDynamicCreate.AcquirerDisposed", "BrowserDynamicRouteAcquirer has been disposed.");
        }

        BrowserExecutionProfile exec = request.ActiveBinding.ExecutionProfile;
        if (exec.SuspensionPolicy == SuspensionPolicy.JspiUnqualifiedRefused)
        {
            return CreateRefuse("NotModelled.JspiSuspension", "JSPI stack suspension is unqualified; dynamic browser creation requires synchronous BlockedCallerLocal mailbox wait (II-14 §§2, 4, 5.1).");
        }
        if (exec.IsPrestagedOnly || request.ActiveBinding.StorageProfile.Enumeration == NamespaceEnumerationSemantics.FixedPrestagedSetOnly)
        {
            return CreateRefuse("NotImplemented.DynamicAcquisitionPrestagedOnly", $"Database '{request.RequestedName}' cannot be created dynamically on a prestaged-only session (II-14 §§4, 5.1).");
        }
        if (string.IsNullOrWhiteSpace(exec.StorageBrokerId))
        {
            return CreateFail(PortableHResults.E_FAIL, "ExecutionPolicy.MissingStorageBroker", "Dynamic browser database creation requires a dedicated storage broker (II-14 §4, F-160).");
        }
        if (exec.StorageBrokerCanInvokeRuntime)
        {
            return CreateFail(PortableHResults.E_FAIL, "ExecutionPolicy.BrokerCannotInvokeRuntime", "Storage broker is VFS-only and cannot invoke CalcVBA or the runtime owner (II-14 §4).");
        }

        BrowserDynamicBrokerCohort cohort = Cohort;
        if (cohort.IsDisposed || cohort.IsShuttingDown)
        {
            return CreateFail(PortableHResults.E_FAIL, "BrowserDynamicCreate.CohortClosed", "Browser dynamic broker cohort is shutting down or disposed.");
        }
        if (!cohort.Mount.AllowsDynamicAcquisition)
        {
            return CreateRefuse("NotModelled.BrowserDynamicAcquisitionDisabled", $"Browser mount '{cohort.Mount.MountId}' does not permit dynamic runtime acquisition.");
        }
        if (!cohort.Mount.AllowsCreate)
        {
            return CreateRefuse("NotModelled.BrowserCreateNotAdmitted", $"Browser mount '{cohort.Mount.MountId}' does not permit creating new database entries (II-14 §5.1).");
        }
        if (cohort.Supervisor.IsSessionFailed)
        {
            return CreateFail(
                PortableHResults.E_FAIL,
                "BrowserBrokerLoss.CohortFailed",
                $"Storage broker cohort failed ({cohort.Supervisor.FailureRecord?.ObservationKind}); dynamic creation requires a fresh replacement cohort (II-14 §8).");
        }
        if (cohort.Mailbox.IsRetired)
        {
            return CreateFail(
                PortableHResults.E_FAIL,
                "BrowserMailbox.RetiredRequiresFreshSession",
                "Shared mailbox is retired; dynamic creation requires a fresh cohort and mailbox (II-14 §6, T-PLAT-08).");
        }

        BrowserPathResolutionResult resolved = cohort.Mount.ResolvePath(request.RequestedName, forCreate: true);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            return CreateRefuse(resolved.RefusalReason ?? "NotModelled.UnadmittedBrowserPath", resolved.Detail);
        }

        byte[] pathUtf8 = Encoding.UTF8.GetBytes(request.RequestedName);
        if (pathUtf8.Length == 0 || pathUtf8.Length > cohort.Mailbox.ArenaCapacity)
        {
            return CreateFail(
                PortableHResults.E_INVALIDARG,
                "BrowserMailbox.PathExceedsArenaCapacity",
                $"Requested create path UTF-8 length ({pathUtf8.Length}) exceeds fixed mailbox arena capacity ({cohort.Mailbox.ArenaCapacity} bytes; II-14 §6, T-PLAT-07).");
        }

        if (request.Cancellation.IsCancellationRequested)
        {
            return CreateFail(
                PortableHResults.E_FAIL,
                "BrowserDynamicCreate.Cancelled",
                $"CreateDatabase for '{request.RequestedName}' was cancelled before namespace acquisition (WASM-CREATE, WASM-CANCEL).");
        }

        // II-14 §5.1: retain exclusive namespace admission across absent-entry check and creation request.
        CooperatingLockGrant? exclusiveNamespaceLock = null;
        if (cohort.Options.AcquireCohortWebLock && cohort.Options.LockCoordinator is { } lockCoord)
        {
            string lockOwner = $"{cohort.Options.CallerWorkerId}:{cohort.SessionNonce}:create:{resolved.CanonicalEntryKey}";
            CooperatingLockGrantResult lockRes = lockCoord.TryAcquire(
                cohort.Options.StoragePartitionId,
                resolved.CanonicalEntryKey,
                lockOwner,
                CooperatingLockMode.Exclusive,
                CooperatingHostOperation.WriterSession);
            if (!lockRes.Granted || lockRes.Grant is null)
            {
                string lockCode = lockRes.RefusalReason ?? "BrowserLock.IncompatibleLockHeld";
                return lockCode.StartsWith("NotModelled.", StringComparison.Ordinal)
                    ? CreateRefuse(lockCode, lockRes.Detail)
                    : CreateFail(PortableHResults.E_FAIL, lockCode, lockRes.Detail);
            }
            exclusiveNamespaceLock = lockRes.Grant;
        }

        HostInvocationRecord outerInvocation = cohort.Supervisor.BeginHostInvocation($"DynamicCreate:{resolved.CanonicalEntryKey}");
        BrokerHandle acquiredHandle = BrokerHandle.Absent;
        EntryBinding? binding = null;
        AcquisitionAttempt? acquisitionAttempt = null;
        CreationAttempt? creationAttempt = null;
        bool acquiredHandleLiveOnBroker = false;

        try
        {
            cohort.SharedMailboxGate.Wait(request.Cancellation);
        }
        catch (OperationCanceledException)
        {
            exclusiveNamespaceLock?.Release();
            outerInvocation.CloseByFailure("Cancelled while awaiting broker mailbox slot for CreateDatabase.", hasUncertainEffects: false);
            return CreateFail(PortableHResults.E_FAIL, "BrowserDynamicCreate.Cancelled", $"CreateDatabase for '{request.RequestedName}' was cancelled while awaiting mailbox slot.");
        }
        catch (ObjectDisposedException)
        {
            exclusiveNamespaceLock?.Release();
            outerInvocation.CloseByFailure("Cohort disposed while awaiting mailbox slot for CreateDatabase.", hasUncertainEffects: false);
            return CreateFail(PortableHResults.E_FAIL, "BrowserDynamicCreate.CohortClosed", "Browser dynamic broker cohort was disposed.");
        }

        try
        {
            if (cohort.IsDisposed || cohort.IsShuttingDown)
            {
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure("Cohort closed before CreateDatabase acquisition.", hasUncertainEffects: false);
                return CreateFail(PortableHResults.E_FAIL, "BrowserDynamicCreate.CohortClosed", "Browser dynamic broker cohort is shutting down or disposed.");
            }
            if (cohort.Supervisor.IsSessionFailed)
            {
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure("Cohort failed before CreateDatabase acquisition.", hasUncertainEffects: false);
                return CreateFail(PortableHResults.E_FAIL, "BrowserBrokerLoss.CohortFailed", $"Storage broker cohort failed ({cohort.Supervisor.FailureRecord?.ObservationKind}).");
            }
            if (cohort.Mailbox.IsRetired)
            {
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure("Mailbox retired before CreateDatabase acquisition.", hasUncertainEffects: false);
                return CreateFail(PortableHResults.E_FAIL, "BrowserMailbox.RetiredRequiresFreshSession", "Shared mailbox is retired.");
            }

            cohort.Broker.AcknowledgeCancellationBaseline(cohort.Mailbox.LoadCancellationGeneration());

            int acquisitionsBefore = cohort.Broker.RecordedAcquisitions.Count;
            BrowserTransferResult acqResult = cohort.TransferClient.ExecuteSingleRequest(
                BrowserMailboxOp.AcquireHandle,
                inputHandle: BrokerHandle.Absent,
                fileIncarnation: cohort.Mount.MountIncarnation,
                canonicalEntryKey: resolved.CanonicalEntryKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: pathUtf8,
                readDestination: Span<byte>.Empty,
                flags: BrowserMailboxRequestOptions.CreateIfAbsent | BrowserMailboxRequestOptions.ExclusiveCreate,
                cancellation: request.Cancellation);

            IReadOnlyList<AcquisitionAttempt> recordedAcqs = cohort.Broker.RecordedAcquisitions;
            if (recordedAcqs.Count > acquisitionsBefore)
            {
                acquisitionAttempt = recordedAcqs[^1];
            }

            if (acqResult.OutcomeKind == BrowserTransferOutcomeKind.AbandonedSession)
            {
                if (acquisitionAttempt is not null)
                {
                    creationAttempt = new CreationAttempt(acquisitionAttempt, checked((uint)synthesizedPages[0].Length), synthesizedPages.Length, hasExclusiveNamespaceAdmission: true);
                    creationAttempt.RecordFailure(CreationFailurePoint.CreationRequestedEntryUnknown, acqResult.Detail ?? "Broker cohort abandoned during CreateDatabase acquisition.");
                }
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure(acqResult.Detail ?? "Broker cohort abandoned during CreateDatabase acquisition.", hasUncertainEffects: true);
                throw new BrowserCohortAbandonedException(
                    acqResult.FailureRecord,
                    acqResult.Attempt,
                    acqResult.Detail ?? "Browser storage cohort ended via EndSession during CreateDatabase acquisition (II-14 §§5.1, 8; T-PLAT-65).");
            }

            if (acqResult.OutcomeKind == BrowserTransferOutcomeKind.FailedCall)
            {
                if (acquisitionAttempt is not null)
                {
                    creationAttempt = new CreationAttempt(acquisitionAttempt, checked((uint)synthesizedPages[0].Length), synthesizedPages.Length, hasExclusiveNamespaceAdmission: true);
                    creationAttempt.RecordFailure(CreationFailurePoint.CreationRequestedEntryUnknown, acqResult.Detail ?? "Broker loss ReturnError during CreateDatabase acquisition.");
                }
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure(acqResult.Detail ?? "Broker loss ReturnError during CreateDatabase acquisition.", hasUncertainEffects: true);
                return new BrowserCreateDatabaseResult(
                    false,
                    null,
                    creationAttempt,
                    new PortableServiceFailure(
                        PortableHResults.E_FAIL,
                        "BrowserRead.BrokerLossReturnError",
                        acqResult.FailureRecord?.Detail ?? acqResult.Detail ?? "Storage broker failed during CreateDatabase (ReturnError exit).",
                        Source: WorkspaceErrorSource));
            }

            if (acqResult.OutcomeKind == BrowserTransferOutcomeKind.MailboxRetiredOrExhausted)
            {
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure(acqResult.Detail ?? "Mailbox retired during CreateDatabase.", hasUncertainEffects: false);
                return CreateFail(PortableHResults.E_FAIL, "BrowserMailbox.RetiredRequiresFreshSession", acqResult.Detail ?? "Shared mailbox retired.");
            }

            if (acqResult.Response is not { } resp)
            {
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure(acqResult.Detail ?? "No mailbox response for CreateDatabase.", hasUncertainEffects: false);
                return CreateFail(PortableHResults.E_FAIL, "BrowserDynamicCreate.AcquisitionFailed", acqResult.Detail ?? "CreateDatabase AcquireHandle produced no response.");
            }

            if (resp.TerminalStatus == BrowserMailboxTerminalStatus.Cancelled)
            {
                bool cleanedProvedOwned = false;
                if (acquisitionAttempt is not null)
                {
                    creationAttempt = new CreationAttempt(acquisitionAttempt, checked((uint)synthesizedPages[0].Length), synthesizedPages.Length, hasExclusiveNamespaceAdmission: true);
                    CreationFailurePoint fp = acquisitionAttempt.CanRemoveProvedOwnedEntry
                        ? CreationFailurePoint.NewEntryAcquiredImageIncomplete
                        : (acquisitionAttempt.CreationKnowledge == CreationKnowledge.KnownAbsent
                            ? CreationFailurePoint.BeforeNamespaceCreation
                            : CreationFailurePoint.CreationRequestedEntryUnknown);
                    creationAttempt.RecordFailure(fp, "CreateDatabase cancelled during namespace acquisition.");

                    if (acquisitionAttempt.CanRemoveProvedOwnedEntry &&
                        acquisitionAttempt.ObservedEntry is { } cancelledBinding)
                    {
                        BrokerHandle? cancelledHandleOpt = acqResult.AcquiredHandle ?? acquisitionAttempt.AcquiredHandle;
                        if (cancelledHandleOpt is { IsAbsent: false } cancelledHandle && !cohort.IsFailed)
                        {
                            try
                            {
                                cohort.ExecuteMailboxExclusive(() =>
                                {
                                    CloseHandleQuietlyLocked(cohort, cancelledHandle, cancelledBinding.EntryIncarnation, cancelledBinding.CanonicalEntryKey);
                                    return true;
                                });
                            }
                            catch
                            {
                                // Best-effort close on cancelled acquisition.
                            }
                        }
                        if (cohort.NamespaceBackend is InMemoryBrowserNamespaceBackend memNs)
                        {
                            cleanedProvedOwned = memNs.RemoveEntryIfIncarnationMatches(
                                cancelledBinding.CanonicalEntryKey,
                                cancelledBinding.EntryIncarnation);
                        }
                    }
                }
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure("CreateDatabase cancelled in flight.", hasUncertainEffects: !cleanedProvedOwned && acquisitionAttempt?.CreationKnowledge != CreationKnowledge.KnownAbsent);
                return new BrowserCreateDatabaseResult(
                    false,
                    null,
                    creationAttempt,
                    new PortableServiceFailure(
                        PortableHResults.E_FAIL,
                        "BrowserDynamicCreate.Cancelled",
                        $"CreateDatabase for '{request.RequestedName}' was cancelled during namespace acquisition (WASM-CREATE, WASM-CANCEL).",
                        Source: WorkspaceErrorSource));
            }

            if (resp.TerminalStatus != BrowserMailboxTerminalStatus.Complete || acqResult.AcquiredHandle is not { IsAbsent: false } handle)
            {
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure(acqResult.Detail ?? "CreateDatabase AcquireHandle failed.", hasUncertainEffects: false);
                if (resp.NativeCauseCode == BrowserReceiptTranslator.CauseAlreadyExists)
                {
                    return new BrowserCreateDatabaseResult(
                        false,
                        null,
                        creationAttempt,
                        PortableDaoErrorBridge.MakeDaoFailure(3204, WorkspaceErrorSource, "Database already exists."));
                }
                BrowserRouteAcquireResult mapped = MapAcquisitionFailure(request.RequestedName, resp, acqResult.Detail);
                return new BrowserCreateDatabaseResult(false, null, creationAttempt, mapped.Failure);
            }

            acquiredHandle = handle;
            acquiredHandleLiveOnBroker = true;

            if (!cohort.HandleTable.TryGetEntryBinding(acquiredHandle, out binding) || binding is null)
            {
                CloseHandleQuietlyLocked(cohort, acquiredHandle, cohort.Mount.MountIncarnation, resolved.CanonicalEntryKey);
                acquiredHandleLiveOnBroker = false;
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure("Created handle binding unavailable.", hasUncertainEffects: false);
                return CreateFail(PortableHResults.E_FAIL, "BrowserIdentity.BindingUnavailable", $"Handle {acquiredHandle} binding was not found in BrokerHandleTable.");
            }

            if (!string.Equals(binding.CanonicalEntryKey, resolved.CanonicalEntryKey, StringComparison.Ordinal))
            {
                CloseHandleQuietlyLocked(cohort, acquiredHandle, binding.EntryIncarnation, binding.CanonicalEntryKey);
                acquiredHandleLiveOnBroker = false;
                exclusiveNamespaceLock?.Release();
                outerInvocation.CloseByFailure("Canonical entry key mismatch on created entry.", hasUncertainEffects: false);
                return CreateFail(PortableHResults.E_FAIL, "BrowserIdentity.CanonicalKeyMismatch", $"Created binding key '{binding.CanonicalEntryKey}' disagrees with mount key '{resolved.CanonicalEntryKey}'.");
            }

            if (acquisitionAttempt is not null)
            {
                creationAttempt = new CreationAttempt(
                    acquisitionAttempt,
                    checked((uint)synthesizedPages[0].Length),
                    synthesizedPages.Length,
                    hasExclusiveNamespaceAdmission: true);
            }
        }
        finally
        {
            try
            {
                cohort.SharedMailboxGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // Write synthesized pages through BrowserPositionedFile before publishing any Database binding (II-14 §5.1, T-PLAT-65).
        BrowserFileSession? fileSession = null;
        BrowserPositionedFile? positionedFile = null;
        BrowserReadCacheSession? cacheSession = null;
        BrowserDynamicBrokerCohort.TrackedDynamicLease? tracked = null;
        BrowserMemoryReservation? phaseBufferReservation = null;
        ulong pageSize = (ulong)synthesizedPages[0].Length;

        try
        {
            fileSession = new BrowserFileSession(
                binding!.EntryIncarnation,
                binding,
                cohort.FaultProfile,
                observedExtent: 0,
                lease: exclusiveNamespaceLock);
            cohort.Supervisor.RegisterSession(fileSession);

            positionedFile = BrowserPositionedFile.CreateBrokered(
                fileSession,
                cohort.TransferClient,
                acquiredHandle,
                cohort.Mailbox.ArenaCapacity,
                cohort.Options.StoragePartitionId,
                sharedMailboxGate: cohort.SharedMailboxGate);

            if (cohort.MemoryBudget is { } memBudget)
            {
                BrowserMemoryReservationResult phaseRes = memBudget.TryReserveLinear(
                    BrowserLinearMemoryCategory.StoredPhaseBuffers,
                    checked((long)pageSize),
                    $"CreateDatabase.PhaseImage({binding.CanonicalEntryKey})");
                if (!phaseRes.Admitted)
                {
                    creationAttempt?.RecordFailure(CreationFailurePoint.NewEntryAcquiredImageIncomplete, phaseRes.Detail);
                    CleanupIncompleteCreatedEntry(cohort, positionedFile, binding, exclusiveNamespaceLock);
                    acquiredHandleLiveOnBroker = false;
                    outerInvocation.CloseByFailure(phaseRes.Detail, hasUncertainEffects: false);
                    return new BrowserCreateDatabaseResult(
                        false,
                        null,
                        creationAttempt,
                        new PortableServiceFailure(PortableHResults.E_OUTOFMEMORY, phaseRes.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted", phaseRes.Detail, Source: WorkspaceErrorSource));
                }
                phaseBufferReservation = phaseRes.Reservation;
            }

            for (int p = 0; p < synthesizedPages.Length; p++)
            {
                byte[] pageBytes = synthesizedPages[p];
                ulong pageOffset = checked((ulong)p * pageSize);
                TransferReceipt wr = positionedFile.WriteAt(pageOffset, pageBytes, request.Cancellation);
                if (wr.Status != TransferStatus.Complete || wr.ProvenPrefixBytes != (ulong)pageBytes.Length || wr.PossibleEffect is not null)
                {
                    string failCode = wr.Status == TransferStatus.Cancelled
                        ? "BrowserDynamicCreate.Cancelled"
                        : (wr.NativeError == BrowserReceiptTranslator.CauseQuotaExceeded
                            ? "BrowserCreate.QuotaExceeded"
                            : "BrowserCreate.IncompleteImageWrite");
                    int failHr = wr.NativeError == BrowserReceiptTranslator.CauseQuotaExceeded
                        ? PortableHResults.E_OUTOFMEMORY
                        : PortableHResults.E_FAIL;
                    string failDetail = $"CreateDatabase page {p}/{synthesizedPages.Length} write did not complete cleanly (status={wr.Status}, proven={wr.ProvenPrefixBytes}/{pageBytes.Length}, cause={wr.NativeError?.ToString() ?? "none"}).";
                    creationAttempt?.RecordFailure(CreationFailurePoint.NewEntryAcquiredImageIncomplete, failDetail);
                    phaseBufferReservation?.Dispose();
                    phaseBufferReservation = null;
                    CleanupIncompleteCreatedEntry(cohort, positionedFile, binding, exclusiveNamespaceLock);
                    acquiredHandleLiveOnBroker = false;
                    outerInvocation.CloseByFailure(failDetail, hasUncertainEffects: wr.PossibleEffect is not null);
                    return new BrowserCreateDatabaseResult(
                        false,
                        null,
                        creationAttempt,
                        new PortableServiceFailure(failHr, failCode, failDetail, Source: WorkspaceErrorSource));
                }
            }

            BrowserOperationReceipt flushReceipt = positionedFile.FlushDetailed();
            phaseBufferReservation?.Dispose();
            phaseBufferReservation = null;

            if (!flushReceipt.Succeeded)
            {
                string flushDetail = flushReceipt.Detail ?? $"CreateDatabase flush failed (cause={flushReceipt.NativeError?.ToString() ?? "none"}).";
                creationAttempt?.RecordFailure(CreationFailurePoint.NewEntryAcquiredImageIncomplete, flushDetail);
                CleanupIncompleteCreatedEntry(cohort, positionedFile, binding, exclusiveNamespaceLock);
                acquiredHandleLiveOnBroker = false;
                outerInvocation.CloseByFailure(flushDetail, hasUncertainEffects: true);
                return new BrowserCreateDatabaseResult(
                    false,
                    null,
                    creationAttempt,
                    new PortableServiceFailure(
                        flushReceipt.NativeError == BrowserReceiptTranslator.CauseQuotaExceeded ? PortableHResults.E_OUTOFMEMORY : PortableHResults.E_FAIL,
                        flushReceipt.NativeError == BrowserReceiptTranslator.CauseQuotaExceeded ? "BrowserCreate.QuotaExceeded" : "BrowserCreate.FlushFailed",
                        flushDetail,
                        Source: WorkspaceErrorSource));
            }

            creationAttempt?.RecordImageCompleted(flushCompleted: true);

            if (cohort.MemoryBudget is { } budget)
            {
                BrowserReadCacheCreationResult createdCache = BrowserReadCacheSession.TryCreateWithBudget(
                    positionedFile,
                    cohort.Options.PageSize,
                    cohort.Options.DefaultFrameCount,
                    budget,
                    linearMemory: cohort.Options.LinearMemory,
                    brokerMailbox: cohort.Mailbox,
                    supervisor: cohort.Supervisor,
                    ownsFile: true,
                    sharedBrokerSlotGate: cohort.SharedMailboxGate);

                if (!createdCache.Succeeded || createdCache.Session is null)
                {
                    creationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, createdCache.Detail);
                    CloseHandleSerialized(cohort, positionedFile);
                    positionedFile.Dispose();
                    exclusiveNamespaceLock?.Release();
                    outerInvocation.CloseByFailure(createdCache.Detail, hasUncertainEffects: false);
                    return new BrowserCreateDatabaseResult(
                        false,
                        null,
                        creationAttempt,
                        new PortableServiceFailure(PortableHResults.E_OUTOFMEMORY, createdCache.RefusalReason ?? "BrowserMemory.BudgetExhausted", createdCache.Detail, Source: WorkspaceErrorSource));
                }

                cacheSession = createdCache.Session;
            }
            else
            {
                cacheSession = new BrowserReadCacheSession(
                    positionedFile,
                    cohort.Options.PageSize,
                    cohort.Options.DefaultFrameCount,
                    linearMemory: cohort.Options.LinearMemory,
                    brokerMailbox: cohort.Mailbox,
                    supervisor: cohort.Supervisor,
                    ownsFile: true,
                    sharedBrokerSlotGate: cohort.SharedMailboxGate);
            }

            BrowserPositionedFile localPositioned = positionedFile;
            BrowserFileSession localSession = fileSession;
            Func<BrowserPrimitiveResult> serializedCloseHandle = () => CloseHandleSerialized(cohort, localPositioned);

            tracked = new BrowserDynamicBrokerCohort.TrackedDynamicLease(
                binding.CanonicalEntryKey,
                acquiredHandle,
                cacheSession,
                exclusiveNamespaceLock,
                serializedCloseHandle);

            if (!cohort.TryTrackLease(tracked) || !outerInvocation.TryDeliverSuccess(acquiredHandle))
            {
                // II-14 §5.1 row 4: complete file accepted, reply lost -> preserve accepted database (do NOT delete it!).
                creationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, "Complete created database accepted on storage, but public reply delivery failed.");
                cohort.UntrackLease(tracked);
                if (tracked.TryMarkReleased())
                {
                    if (!cohort.IsFailed && !localSession.IsRevoked && !localSession.IsClosed)
                    {
                        _ = serializedCloseHandle();
                    }
                    exclusiveNamespaceLock?.Release();
                    cacheSession.Dispose();
                }

                if (cohort.Supervisor.FailureRecord is { SelectedExit: BrowserFailureExitKind.EndSession } endFailure)
                {
                    throw new BrowserCohortAbandonedException(endFailure, null, endFailure.Detail);
                }

                return new BrowserCreateDatabaseResult(
                    false,
                    null,
                    creationAttempt,
                    new PortableServiceFailure(
                        PortableHResults.E_FAIL,
                        cohort.Supervisor.IsSessionFailed ? "BrowserRead.BrokerLossReturnError" : "BrowserCreate.ReplyLostAfterAcceptance",
                        cohort.Supervisor.FailureRecord?.Detail ?? "Database image accepted on storage, but cohort closed before reply delivery (II-14 §5.1).",
                        Source: WorkspaceErrorSource));
            }

            if (creationAttempt is not null && !creationAttempt.TryPublishPublicBinding(out string? pubRefusal))
            {
                string detail = $"CreationAttempt refused publication: {pubRefusal}.";
                creationAttempt.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, detail);
                cohort.UntrackLease(tracked);
                if (tracked.TryMarkReleased())
                {
                    if (!cohort.IsFailed && !localSession.IsRevoked && !localSession.IsClosed)
                    {
                        _ = serializedCloseHandle();
                    }
                    exclusiveNamespaceLock?.Release();
                    cacheSession.Dispose();
                }
                return new BrowserCreateDatabaseResult(
                    false,
                    null,
                    creationAttempt,
                    new PortableServiceFailure(PortableHResults.E_FAIL, pubRefusal ?? "BrowserCreate.IncompletePlaceholder", detail, Source: WorkspaceErrorSource));
            }

            BrowserReaderDomainOptions domainOptions = new()
            {
                TargetDeclaration = request.ActiveBinding.TargetDeclaration,
                ExecutionProfile = request.ActiveBinding.ExecutionProfile with
                {
                    DefaultDatabaseRoute = StorageRouteKind.BrokerOwnedHandle,
                },
                StorageProfile = request.ActiveBinding.StorageProfile with
                {
                    RouteKind = StorageRouteKind.BrokerOwnedHandle,
                },
                ActiveBinding = request.ActiveBinding,
                ParticipantContext = DomainParticipantContext.FromBinding(request.ActiveBinding),
            };

            BrowserDatabaseOpenOptions openOptions = (cohort.Options.DatabaseOpenOptionsTemplate ?? new BrowserDatabaseOpenOptions()) with
            {
                DomainOptions = domainOptions,
                OwnsCacheSession = false,
            };

            BrowserDynamicBrokerCohort.TrackedDynamicLease localTracked = tracked;
            Action onRelease = () =>
            {
                cohort.UntrackLease(localTracked);
                if (localTracked.TryMarkReleased())
                {
                    if (!cohort.IsFailed && !localSession.IsRevoked && !localSession.IsClosed)
                    {
                        _ = serializedCloseHandle();
                    }
                    exclusiveNamespaceLock?.Release();
                }
            };

            BrowserOpenRouteLease lease = new(
                canonicalFileKey: binding.CanonicalEntryKey,
                routeKind: StorageRouteKind.BrokerOwnedHandle,
                cacheSession: cacheSession,
                openOptions: openOptions,
                readerAdmission: null,
                ownsCacheSession: true,
                onRelease: onRelease,
                isSharedCacheSession: false,
                snapshotGenerationTag: null,
                lifecycleSupervisor: cohort.Supervisor,
                closeHandleAction: serializedCloseHandle);

            return new BrowserCreateDatabaseResult(true, lease, creationAttempt, null);
        }
        catch (BrowserCohortAbandonedException)
        {
            phaseBufferReservation?.Dispose();
            CreationFailurePoint fp = creationAttempt is { ImageWritesCompleted: true }
                ? CreationFailurePoint.CompleteFileAcceptedReplyLost
                : CreationFailurePoint.NewEntryAcquiredImageIncomplete;
            creationAttempt?.RecordFailure(fp, "Broker cohort abandoned mid-creation (WASM-CREATE / CRASH-NEW).");
            if (tracked is not null)
            {
                cohort.UntrackLease(tracked);
                tracked.TryMarkReleased();
            }
            if (cacheSession is not null)
            {
                cacheSession.Dispose();
            }
            else
            {
                positionedFile?.Dispose();
            }
            exclusiveNamespaceLock?.Release();
            outerInvocation.CloseByFailure("Broker cohort abandoned mid-creation.", hasUncertainEffects: true);
            throw;
        }
        catch (Exception ex)
        {
            phaseBufferReservation?.Dispose();
            bool imageAlreadyAccepted = creationAttempt is { ImageWritesCompleted: true };
            creationAttempt?.RecordFailure(
                imageAlreadyAccepted ? CreationFailurePoint.CompleteFileAcceptedReplyLost : CreationFailurePoint.NewEntryAcquiredImageIncomplete,
                $"Unexpected CreateDatabase error: {ex.Message}");
            if (tracked is not null)
            {
                cohort.UntrackLease(tracked);
                tracked.TryMarkReleased();
            }
            if (imageAlreadyAccepted)
            {
                // II-14 §5.1 row 4: never silently delete an already-accepted complete database!
                if (cacheSession is not null)
                {
                    cacheSession.Dispose();
                }
                else
                {
                    positionedFile?.Dispose();
                }
                exclusiveNamespaceLock?.Release();
            }
            else if (positionedFile is not null && binding is not null)
            {
                CleanupIncompleteCreatedEntry(cohort, positionedFile, binding, exclusiveNamespaceLock, cacheSession);
            }
            else
            {
                if (acquiredHandleLiveOnBroker && !cohort.IsFailed && binding is not null)
                {
                    try
                    {
                        cohort.ExecuteMailboxExclusive(() =>
                        {
                            CloseHandleQuietlyLocked(cohort, acquiredHandle, binding.EntryIncarnation, binding.CanonicalEntryKey);
                            return true;
                        });
                    }
                    catch
                    {
                    }
                    if (cohort.NamespaceBackend is InMemoryBrowserNamespaceBackend memNs)
                    {
                        memNs.RemoveEntryIfIncarnationMatches(binding.CanonicalEntryKey, binding.EntryIncarnation);
                    }
                }
                exclusiveNamespaceLock?.Release();
            }
            outerInvocation.CloseByFailure($"CreateDatabase threw {ex.GetType().Name}: {ex.Message}", hasUncertainEffects: true);
            throw;
        }
    }

    private static void CleanupIncompleteCreatedEntry(
        BrowserDynamicBrokerCohort cohort,
        BrowserPositionedFile positionedFile,
        EntryBinding binding,
        CooperatingLockGrant? exclusiveNamespaceLock,
        BrowserReadCacheSession? cacheSession = null)
    {
        if (!cohort.IsFailed)
        {
            try
            {
                _ = CloseHandleSerialized(cohort, positionedFile);
            }
            catch
            {
            }
        }

        if (cacheSession is not null)
        {
            cacheSession.Dispose();
        }
        else
        {
            positionedFile.Dispose();
        }

        // II-14 §5.1: remove ONLY the proved owned entry matching exact canonical key + incarnation after I/O settlement.
        if (cohort.NamespaceBackend is InMemoryBrowserNamespaceBackend memNs)
        {
            memNs.RemoveEntryIfIncarnationMatches(binding.CanonicalEntryKey, binding.EntryIncarnation);
        }

        exclusiveNamespaceLock?.Release();
    }

    private static BrowserCreateDatabaseResult CreateRefuse(string code, string detail) =>
        new(false, null, null, PortableDaoErrorBridge.MakeRefusal(code, detail, WorkspaceErrorSource));

    private static BrowserCreateDatabaseResult CreateFail(int hresult, string code, string detail) =>
        new(false, null, null, new PortableServiceFailure(hresult, code, detail, Source: WorkspaceErrorSource));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsCohort)
        {
            Cohort.Dispose();
        }
    }

    private static BrowserPrimitiveResult CloseHandleSerialized(BrowserDynamicBrokerCohort cohort, BrowserPositionedFile file)
    {
        if (cohort.IsDisposed || cohort.IsFailed || file.Session.IsRevoked)
        {
            return BrowserPrimitiveResult.OkOperation(file.Session.ObservedExtent);
        }

        try
        {
            // BrowserPositionedFile.CloseActiveHandleExplicit() already serializes on SharedMailboxGate via ExecuteWithBrokerGate.
            return file.CloseActiveHandleExplicit();
        }
        catch (ObjectDisposedException)
        {
            return BrowserPrimitiveResult.OkOperation(file.Session.ObservedExtent);
        }
    }

    private static void CloseHandleQuietlyLocked(
        BrowserDynamicBrokerCohort cohort,
        BrokerHandle handle,
        ulong fileIncarnation,
        string canonicalEntryKey)
    {
        if (handle.IsAbsent || cohort.IsFailed || cohort.Mailbox.IsRetired)
        {
            return;
        }

        try
        {
            _ = cohort.TransferClient.ExecuteSingleRequest(
                BrowserMailboxOp.CloseHandle,
                inputHandle: handle,
                fileIncarnation: fileIncarnation,
                canonicalEntryKey: canonicalEntryKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: Span<byte>.Empty);
        }
        catch
        {
            // Best-effort cleanup of rejected handle; never masks original refusal.
        }
    }

    private static BrowserRouteAcquireResult MapAcquisitionFailure(
        string requestedName,
        BrowserMailboxResponseFields response,
        string? detail)
    {
        if (response.NativeCauseCode == BrowserReceiptTranslator.CauseNotFound)
        {
            return new BrowserRouteAcquireResult(
                false,
                null,
                PortableDaoErrorBridge.MakeDaoFailure(3024, WorkspaceErrorSource, PortableDaoErrorBridge.FileNotFound(requestedName)));
        }
        if (response.NativeCauseCode == BrowserReceiptTranslator.CauseReadWriteUnsafeProhibited)
        {
            return Refuse(
                "NotModelled.ReadWriteUnsafeSelection",
                detail ?? $"Selecting 'readwrite-unsafe' for '{requestedName}' is prohibited: it removes initial writer exclusion without a native coherence/rebase protocol (II-14 §9).");
        }
        if (response.NativeCauseCode == BrowserReceiptTranslator.CausePermissionDenied)
        {
            return Fail(
                PortableHResults.E_FAIL,
                "BrowserDynamicOpen.PermissionDenied",
                detail ?? $"Dynamic open for '{requestedName}' was denied by mount/backend policy.");
        }
        if (response.NativeCauseCode == BrowserReceiptTranslator.CauseQuotaExceeded)
        {
            return Fail(
                PortableHResults.E_OUTOFMEMORY,
                "BrowserHandleTable.CapacityOrQuotaExhausted",
                detail ?? $"Broker handle table capacity or storage quota exhausted for '{requestedName}'.");
        }

        return Fail(
            PortableHResults.E_FAIL,
            "BrowserDynamicOpen.AcquisitionFailed",
            detail ?? $"Dynamic acquisition failed for '{requestedName}' (status={response.TerminalStatus}, cause={response.NativeCauseCode}).");
    }

    private static BrowserRouteAcquireResult Refuse(string code, string detail) =>
        new(false, null, PortableDaoErrorBridge.MakeRefusal(code, detail, WorkspaceErrorSource));

    private static BrowserRouteAcquireResult Fail(int hresult, string code, string detail) =>
        new(false, null, new PortableServiceFailure(hresult, code, detail, Source: WorkspaceErrorSource));
}

/// <summary>
/// Unified <see cref="IBrowserDatabaseRouteProvider"/> combining prepared direct handles (<see cref="PrestagedBrowserRouteProvider"/>)
/// with dynamic runtime broker acquisition (<see cref="BrowserDynamicRouteAcquirer"/>) (<c>II-14 §4</c>, <c>F-160</c>,
/// <c>W-08/browser-dynamic-path</c>). Prepared hot databases use <see cref="StorageRouteKind.DirectPreparedHandle"/>;
/// unprepared mounted names dynamically acquire <see cref="StorageRouteKind.BrokerOwnedHandle"/> through the F-161
/// mailbox; prestaged-only sessions refuse unprepared names honestly before invoking the broker.
/// </summary>
public sealed class BrowserDynamicPathRouteProvider : IBrowserDatabaseRouteProvider, IBrowserDynamicCreateAcquirer, IDisposable
{
    private readonly PrestagedBrowserRouteProvider _prepared;
    private readonly bool _ownsAcquirer;
    private int _disposed;

    public BrowserDynamicPathRouteProvider(BrowserDynamicRouteAcquirer dynamicAcquirer, bool ownsAcquirer = false)
    {
        ArgumentNullException.ThrowIfNull(dynamicAcquirer);
        DynamicAcquirer = dynamicAcquirer;
        _ownsAcquirer = ownsAcquirer;
        _prepared = new PrestagedBrowserRouteProvider(dynamicAcquirer);
    }

    public BrowserDynamicRouteAcquirer DynamicAcquirer { get; }

    public int PreparedCount => _prepared.RegisteredCount;

    public void RegisterPrepared(
        string databaseName,
        BrowserReadCacheSession cacheSession,
        BrowserDatabaseOpenOptions? openOptions = null,
        bool ownsCacheSession = false) =>
        _prepared.RegisterPrepared(databaseName, cacheSession, openOptions, ownsCacheSession);

    public void RegisterPreparedFactory(
        string databaseName,
        Func<BrowserReadCacheSession> sessionFactory,
        BrowserDatabaseOpenOptions? openOptions = null,
        bool ownsCacheSession = true) =>
        _prepared.RegisterPreparedFactory(databaseName, sessionFactory, openOptions, ownsCacheSession);

    public bool UnregisterPrepared(string databaseName) => _prepared.Unregister(databaseName);

    public BrowserRouteAcquireResult TryAcquire(BrowserOpenRouteRequest request)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new BrowserRouteAcquireResult(
                false,
                null,
                new PortableServiceFailure(
                    PortableHResults.E_FAIL,
                    "BrowserRoute.ProviderDisposed",
                    "BrowserDynamicPathRouteProvider has been disposed.",
                    Source: "DAO.Workspace"));
        }

        return _prepared.TryAcquire(request);
    }

    public BrowserCreateDatabaseResult TryCreateDynamic(BrowserCreateDatabaseRequest request, byte[][] synthesizedPages)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                new PortableServiceFailure(
                    PortableHResults.E_FAIL,
                    "BrowserRoute.ProviderDisposed",
                    "BrowserDynamicPathRouteProvider has been disposed.",
                    Source: "DAO.Workspace"));
        }

        return _prepared.TryCreateDynamic(request, synthesizedPages);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsAcquirer)
        {
            DynamicAcquirer.Dispose();
        }
    }
}

/// <summary>
/// End-to-end quiescent route migration coordinator (<c>DirectPreparedHandle &lt;-&gt; BrokerOwnedHandle</c>,
/// <c>II-14 §5</c>, <c>W-08/browser-dynamic-path</c>) over <see cref="BrowserReadCacheSession"/>,
/// <see cref="BrowserPositionedFile"/>, <see cref="BrowserFileSession.MigrateRoute"/>, and
/// <see cref="BrowserDynamicBrokerCohort"/>. Guarantees zero leaked handles if identity, incarnation, rights,
/// extent, or view continuity fails validation.
/// </summary>
public static class BrowserDynamicRouteMigrator
{
    /// <summary>
    /// Quiescently migrate <paramref name="cacheSession"/> from <see cref="BrowserRouteKind.DirectPreparedHandle"/>
    /// to <see cref="BrowserRouteKind.BrokerOwnedHandle"/> on <paramref name="targetCohort"/>.
    /// </summary>
    public static RouteMigrationResult MigrateDirectToBroker(
        BrowserReadCacheSession cacheSession,
        BrowserDynamicBrokerCohort targetCohort,
        string requestedPath,
        bool viewContinuityVerified = true,
        IBrowserLease? newLease = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(cacheSession);
        ArgumentNullException.ThrowIfNull(targetCohort);

        if (targetCohort.IsFailed || targetCohort.Mailbox.IsRetired)
        {
            newLease?.Release();
            return new RouteMigrationResult(
                false,
                cacheSession.File.Session.Route,
                "BrowserMigration.TargetCohortUnavailable",
                "Target broker cohort is failed or its mailbox is retired (II-14 §§5, 8).");
        }

        BrowserPathResolutionResult resolved = targetCohort.Mount.ResolvePath(requestedPath, forCreate: false);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            newLease?.Release();
            return new RouteMigrationResult(
                false,
                cacheSession.File.Session.Route,
                resolved.RefusalReason ?? "NotModelled.UnadmittedBrowserPath",
                resolved.Detail);
        }

        byte[] pathUtf8 = Encoding.UTF8.GetBytes(requestedPath);
        if (pathUtf8.Length == 0 || pathUtf8.Length > targetCohort.Mailbox.ArenaCapacity)
        {
            newLease?.Release();
            return new RouteMigrationResult(
                false,
                cacheSession.File.Session.Route,
                "BrowserMailbox.PathExceedsArenaCapacity",
                $"Requested path UTF-8 byte length ({pathUtf8.Length}) exceeds target mailbox arena capacity ({targetCohort.Mailbox.ArenaCapacity}).");
        }

        RouteMigrationResult result;
        try
        {
            result = cacheSession.File.MigrateToBroker(oldBinding =>
                targetCohort.ExecuteMailboxExclusive(() =>
                {
                    targetCohort.Broker.AcknowledgeCancellationBaseline(targetCohort.Mailbox.LoadCancellationGeneration());

                    BrowserMailboxRequestOptions acqFlags = oldBinding.EffectiveRights == BrowserAccessRights.ReadOnly
                        ? BrowserMailboxRequestOptions.ReadOnly
                        : BrowserMailboxRequestOptions.None;

                    BrowserTransferResult acq = targetCohort.TransferClient.ExecuteSingleRequest(
                        BrowserMailboxOp.AcquireHandle,
                        inputHandle: BrokerHandle.Absent,
                        fileIncarnation: oldBinding.EntryIncarnation,
                        canonicalEntryKey: resolved.CanonicalEntryKey,
                        fileOffset: 0,
                        requestedByteCount: 0,
                        writeOrPathPayload: pathUtf8,
                        readDestination: Span<byte>.Empty,
                        flags: acqFlags,
                        cancellation: cancellation);

                    if (acq.OutcomeKind == BrowserTransferOutcomeKind.AbandonedSession)
                    {
                        throw new BrowserCohortAbandonedException(
                            acq.FailureRecord,
                            acq.Attempt,
                            acq.Detail ?? "Browser storage cohort ended via EndSession during Direct->Broker migration (II-14 §8).");
                    }

                    if (acq.OutcomeKind != BrowserTransferOutcomeKind.Completed ||
                        acq.Response?.TerminalStatus != BrowserMailboxTerminalStatus.Complete ||
                        acq.AcquiredHandle is not { IsAbsent: false } acquiredHandle)
                    {
                        return new BrowserBrokerRouteReacquisition(
                            Succeeded: false,
                            NewBinding: null,
                            BrokerClient: null,
                            BrokerHandle: BrokerHandle.Absent,
                            MailboxArenaCapacity: targetCohort.Mailbox.ArenaCapacity,
                            ObservedExtent: 0,
                            ViewContinuityVerified: false,
                            NewLease: newLease,
                            FailureReason: acq.Response?.TerminalStatus == BrowserMailboxTerminalStatus.Cancelled
                                ? "BrowserMigration.Cancelled"
                                : "BrowserMigration.BrokerAcquireFailed");
                    }

                    if (!targetCohort.HandleTable.TryGetEntryBinding(acquiredHandle, out EntryBinding? newBinding) || newBinding is null)
                    {
                        CloseBrokerHandleQuietly(targetCohort, acquiredHandle, oldBinding.EntryIncarnation, resolved.CanonicalEntryKey);
                        return new BrowserBrokerRouteReacquisition(
                            Succeeded: false,
                            NewBinding: null,
                            BrokerClient: null,
                            BrokerHandle: BrokerHandle.Absent,
                            MailboxArenaCapacity: targetCohort.Mailbox.ArenaCapacity,
                            ObservedExtent: 0,
                            ViewContinuityVerified: false,
                            NewLease: newLease,
                            FailureReason: "BrowserMigration.BindingUnavailable");
                    }

                    BrowserTransferResult ext = targetCohort.TransferClient.ExecuteSingleRequest(
                        BrowserMailboxOp.GetExtent,
                        inputHandle: acquiredHandle,
                        fileIncarnation: newBinding.EntryIncarnation,
                        canonicalEntryKey: newBinding.CanonicalEntryKey,
                        fileOffset: 0,
                        requestedByteCount: 0,
                        writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                        readDestination: Span<byte>.Empty,
                        cancellation: cancellation);

                    if (ext.OutcomeKind == BrowserTransferOutcomeKind.AbandonedSession)
                    {
                        throw new BrowserCohortAbandonedException(
                            ext.FailureRecord,
                            ext.Attempt,
                            ext.Detail ?? "Browser storage cohort ended via EndSession during Direct->Broker extent check (II-14 §8).");
                    }

                    if (ext.OutcomeKind != BrowserTransferOutcomeKind.Completed ||
                        ext.Response?.TerminalStatus != BrowserMailboxTerminalStatus.Complete ||
                        !ext.ResultExtent.HasValue)
                    {
                        CloseBrokerHandleQuietly(targetCohort, acquiredHandle, newBinding.EntryIncarnation, newBinding.CanonicalEntryKey);
                        return new BrowserBrokerRouteReacquisition(
                            Succeeded: false,
                            NewBinding: null,
                            BrokerClient: null,
                            BrokerHandle: BrokerHandle.Absent,
                            MailboxArenaCapacity: targetCohort.Mailbox.ArenaCapacity,
                            ObservedExtent: 0,
                            ViewContinuityVerified: false,
                            NewLease: newLease,
                            FailureReason: "BrowserMigration.GetExtentFailed");
                    }

                    return new BrowserBrokerRouteReacquisition(
                        Succeeded: true,
                        NewBinding: newBinding,
                        BrokerClient: targetCohort.TransferClient,
                        BrokerHandle: acquiredHandle,
                        MailboxArenaCapacity: targetCohort.Mailbox.ArenaCapacity,
                        ObservedExtent: ext.ResultExtent.Value,
                        ViewContinuityVerified: viewContinuityVerified,
                        NewLease: newLease,
                        CloseOnRollback: () => targetCohort.ExecuteMailboxExclusive(() =>
                        {
                            CloseBrokerHandleQuietly(targetCohort, acquiredHandle, newBinding.EntryIncarnation, newBinding.CanonicalEntryKey);
                            return true;
                        }),
                        SharedMailboxGate: targetCohort.SharedMailboxGate);
                }, cancellation));
        }
        catch
        {
            newLease?.Release();
            throw;
        }

        if (!result.Succeeded)
        {
            newLease?.Release();
        }
        else
        {
            cacheSession.UpdateBrokerContext(targetCohort.Mailbox, targetCohort.Supervisor, targetCohort.SharedMailboxGate);
            targetCohort.Supervisor.RegisterSession(cacheSession.File.Session);
        }

        return result;
    }

    /// <summary>
    /// Quiescently migrate <paramref name="cacheSession"/> from <see cref="BrowserRouteKind.BrokerOwnedHandle"/>
    /// (on <paramref name="sourceCohort"/>) to <see cref="BrowserRouteKind.DirectPreparedHandle"/>.
    /// </summary>
    public static RouteMigrationResult MigrateBrokerToDirect(
        BrowserReadCacheSession cacheSession,
        BrowserDynamicBrokerCohort sourceCohort,
        Func<EntryBinding, BrowserDirectRouteReacquisition> reacquireDirect)
    {
        ArgumentNullException.ThrowIfNull(cacheSession);
        ArgumentNullException.ThrowIfNull(sourceCohort);
        ArgumentNullException.ThrowIfNull(reacquireDirect);

        RouteMigrationResult result = sourceCohort.ExecuteMailboxExclusive(() =>
            cacheSession.File.MigrateToDirect(reacquireDirect));

        if (result.Succeeded)
        {
            cacheSession.UpdateBrokerContext(null, null, null);
        }

        return result;
    }

    private static void CloseBrokerHandleQuietly(
        BrowserDynamicBrokerCohort cohort,
        BrokerHandle handle,
        ulong incarnation,
        string canonicalKey)
    {
        if (handle.IsAbsent || cohort.IsFailed || cohort.Mailbox.IsRetired)
        {
            return;
        }
        try
        {
            _ = cohort.TransferClient.ExecuteSingleRequest(
                BrowserMailboxOp.CloseHandle,
                inputHandle: handle,
                fileIncarnation: incarnation,
                canonicalEntryKey: canonicalKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: Span<byte>.Empty);
        }
        catch
        {
            // Ignore best-effort rollback close errors.
        }
    }
}
