using System.Runtime.InteropServices;

namespace CalcDb.Storage.Linux;

/// <summary>
/// Live Linux kernel Open File Description (<c>F_OFD_SETLK</c>/<c>F_OFD_SETLKW</c>) implementation of
/// <see cref="INativeRangeAdapter"/> (W-11/W-12, II-09 §§7–9, 20–28; F-70, F-78; mirrors
/// <c>CalcDb.Storage.Windows.WindowsNativeRangeAdapter</c>). Maps <c>(TargetHandleOwner, NativeResourceNamespace)</c>
/// to <see cref="PosixFile"/> / <see cref="PosixLockFile"/> descriptors so distinct open file descriptions contend
/// through the Linux kernel (both across processes and between independent descriptors in the same process) while
/// retaining exact per-grant <see cref="PosixLockReceipt"/> identity, canonical-alias borrowing, and honest
/// <see cref="NativeGrantReleaseState.ReleaseFailedRetained"/> settlement on unlock failure.
/// </summary>
public sealed class PosixNativeRangeAdapter : INativeRangeAdapter, IDisposable
{
    private const int ErrorInvalidHandle = LinuxErrno.Ebadf;

    private readonly Lock _latch = new();
    private readonly object _inFlightReleaseGate = new();
    private readonly Dictionary<(string TargetHandleOwner, NativeResourceNamespace Namespace), HandleRegistration> _handles = [];
    private readonly Dictionary<(string TargetHandleOwner, NativeResourceNamespace Namespace, string CanonicalAliasGroup), List<InFlightAliasAcquire>> _inFlightAliasAcquires = [];
    private readonly List<ManualResetEventSlim> _sameOfdWaiters = [];
    private readonly List<GrantEntry> _active = [];
    private readonly Dictionary<NativeGrant, GrantEntry> _entriesByGrant = new(ReferenceEqualityComparer.Instance);
    private ulong _nextGrantId;
    private ulong _sequence;
    private int _inFlightReleases;
    private bool _disposed;

    /// <summary>Normalized view of one active grant on a single open file description (OFD).</summary>
    internal readonly record struct ActiveOfdInterval(ulong Offset, ulong End, NativeLockMode Mode, bool SameOwner);

    /// <summary>Desired kernel OFD transition for a half-open range <c>[Offset, Offset + Length)</c> (<c>TargetMode == null</c> means <c>F_UNLCK</c>).</summary>
    internal readonly record struct OfdRangeOp(ulong Offset, ulong Length, NativeLockMode? TargetMode);

    /// <summary>Test-only hook invoked in <see cref="Acquire"/> immediately after exiting <c>_latch</c> and before <c>F_OFD_SETLK</c>.</summary>
    internal Action? BeforeLockForTest { get; set; }

    /// <summary>Test-only hook invoked in <see cref="Release(NativeGrant, LockerId?)"/> immediately after exiting <c>_latch</c> and before <c>F_UNLCK</c>.</summary>
    internal Action? BeforeUnlockForTest { get; set; }

    public PosixNativeRangeAdapter()
    {
    }

    public PosixNativeRangeAdapter(
        PosixFile? databaseFile,
        PosixFile? lockFile = null,
        string targetHandleOwner = "default",
        bool disposeHandlesOnDispose = false)
    {
        RegisterSession(databaseFile, lockFile, targetHandleOwner, disposeHandlesOnDispose);
    }

    public PosixNativeRangeAdapter(
        PosixFile? databaseFile,
        PosixLockFile? lockFile,
        string targetHandleOwner = "default",
        bool disposeHandlesOnDispose = false)
    {
        RegisterSession(databaseFile, lockFile, targetHandleOwner, disposeHandlesOnDispose);
    }

    /// <summary>Snapshot of grants currently tracked by this adapter (including <see cref="NativeGrantReleaseState.ReleaseFailedRetained"/>).</summary>
    public IReadOnlyList<NativeGrant> ActiveGrants
    {
        get
        {
            lock (_latch)
            {
                return [.. _active.Select(static e => e.Grant)];
            }
        }
    }

    /// <summary>Register a <see cref="PosixFile"/> descriptor for <paramref name="targetHandleOwner"/> in <paramref name="resourceNamespace"/>.</summary>
    public void RegisterHandle(
        NativeResourceNamespace resourceNamespace,
        PosixFile file,
        string targetHandleOwner = "default",
        bool disposeWithAdapter = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHandleOwner);

        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var key = (targetHandleOwner, resourceNamespace);
            if (_handles.ContainsKey(key))
            {
                throw new InvalidOperationException($"A handle is already registered for owner '{targetHandleOwner}' in namespace {resourceNamespace}.");
            }
            _handles[key] = new HandleRegistration(file, LockFile: null, disposeWithAdapter);
        }
    }

    /// <summary>Register an open <see cref="PosixLockFile"/> descriptor under <see cref="NativeResourceNamespace.LockFile"/>.</summary>
    public void RegisterLockFile(
        PosixLockFile lockFile,
        string targetHandleOwner = "default",
        bool disposeWithAdapter = false)
    {
        ArgumentNullException.ThrowIfNull(lockFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHandleOwner);

        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var key = (targetHandleOwner, NativeResourceNamespace.LockFile);
            if (_handles.ContainsKey(key))
            {
                throw new InvalidOperationException($"A handle is already registered for owner '{targetHandleOwner}' in namespace {NativeResourceNamespace.LockFile}.");
            }
            _handles[key] = new HandleRegistration(lockFile.File, lockFile, disposeWithAdapter);
        }
    }

    /// <summary>Register optional database and lock-file <see cref="PosixFile"/> descriptors for one session owner.</summary>
    public void RegisterSession(
        PosixFile? databaseFile,
        PosixFile? lockFile = null,
        string targetHandleOwner = "default",
        bool disposeWithAdapter = false)
    {
        if (databaseFile is not null)
        {
            RegisterHandle(NativeResourceNamespace.DatabaseFile, databaseFile, targetHandleOwner, disposeWithAdapter);
        }
        if (lockFile is not null)
        {
            RegisterHandle(NativeResourceNamespace.LockFile, lockFile, targetHandleOwner, disposeWithAdapter);
        }
    }

    /// <summary>Register optional database <see cref="PosixFile"/> and <see cref="PosixLockFile"/> descriptors for one session owner.</summary>
    public void RegisterSession(
        PosixFile? databaseFile,
        PosixLockFile? lockFile,
        string targetHandleOwner = "default",
        bool disposeWithAdapter = false)
    {
        if (databaseFile is not null)
        {
            RegisterHandle(NativeResourceNamespace.DatabaseFile, databaseFile, targetHandleOwner, disposeWithAdapter);
        }
        if (lockFile is not null)
        {
            RegisterLockFile(lockFile, targetHandleOwner, disposeWithAdapter);
        }
    }

    /// <summary>
    /// Unregister the descriptor for <paramref name="targetHandleOwner"/> in <paramref name="resourceNamespace"/>.
    /// Any active grants on that descriptor will transition to <see cref="NativeGrantReleaseState.ReleaseFailedRetained"/>
    /// if released while the handle is absent unless re-registered.
    /// </summary>
    public bool UnregisterHandle(
        NativeResourceNamespace resourceNamespace,
        string targetHandleOwner = "default",
        bool disposeIfOwned = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHandleOwner);

        HandleRegistration? removed;
        lock (_latch)
        {
            if (!_handles.Remove((targetHandleOwner, resourceNamespace), out removed))
            {
                return false;
            }
        }

        if (disposeIfOwned && removed.DisposeWithAdapter)
        {
            lock (_inFlightReleaseGate)
            {
                while (_inFlightReleases > 0)
                {
                    Monitor.Wait(_inFlightReleaseGate);
                }
            }
            DisposeRegistration(removed);
        }
        return true;
    }

    public NativeRangeAcquireResult Acquire(
        NativeRangeRequest request,
        string? canonicalAliasGroup = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!NativeRangeAddress.TryComputeEnd(request.Offset, request.Length, out ulong requestEnd))
        {
            request.Outcome = NativeRangeOutcome.Failed;
            request.FailureDetail = $"Invalid 64-bit native range offset=0x{request.Offset:X} length=0x{request.Length:X}.";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail);
        }

        request.Outcome = NativeRangeOutcome.Submitted;
        if (cancellation.IsCancellationRequested || request.CancellationRequested)
        {
            request.CancellationRequested = true;
            request.Outcome = NativeRangeOutcome.Aborted;
            request.FailureDetail = "Range acquisition cancelled before native grant.";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: request.FailureDetail);
        }

        (string TargetHandleOwner, NativeResourceNamespace Namespace, string CanonicalAliasGroup) aliasKey = canonicalAliasGroup is not null
            ? (request.TargetHandleOwner, request.ResourceNamespace, canonicalAliasGroup)
            : default;
        InFlightAliasAcquire? ownedAliasGate = null;
        PosixFile file;
        List<OfdRangeOp> acquireOps;

        while (true)
        {
            ManualResetEventSlim? waitForAlias = null;
            ManualResetEventSlim? waitForSameOfd = null;
            lock (_latch)
            {
                if (_disposed)
                {
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = ErrorInvalidHandle;
                    request.FailureDetail = "PosixNativeRangeAdapter is disposed.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: ErrorInvalidHandle);
                }

                if (!_handles.TryGetValue((request.TargetHandleOwner, request.ResourceNamespace), out HandleRegistration? reg))
                {
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = ErrorInvalidHandle;
                    request.FailureDetail = $"No PosixFile handle registered for owner '{request.TargetHandleOwner}' in namespace {request.ResourceNamespace}.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: ErrorInvalidHandle);
                }

                if (canonicalAliasGroup is not null)
                {
                    if (TryMatchAliasGrantUnderLatch(request, canonicalAliasGroup, out NativeRangeAcquireResult aliasResult))
                    {
                        return aliasResult;
                    }

                    if (_inFlightAliasAcquires.TryGetValue(aliasKey, out List<InFlightAliasAcquire>? inFlightList))
                    {
                        foreach (InFlightAliasAcquire inFlight in inFlightList)
                        {
                            if (inFlight.Covers(request.Offset, requestEnd)
                                && (!inFlight.IsBlockingWait || request.WaitIntent == NativeWaitIntent.Wait))
                            {
                                waitForAlias = inFlight.Done;
                                break;
                            }
                        }
                    }
                }

                if (waitForAlias is null)
                {
                    // Linux F_OFD_SETLK never self-conflicts on the same open file description (OFD) and coalesces
                    // overlapping locks per OFD. Enforce cross-owner same-OFD exclusion and compute only the minimal
                    // uncovered/upgrade subranges BEFORE issuing any kernel lock call so active F_WRLCK ranges are
                    // never downgraded to F_RDLCK and cross-owner conflicts are never bypassed.
                    ActiveOfdInterval[] existingOnFile = CollectSameOfdIntervalsUnderLatch(reg.File, request.LogicalOwnerId, excludeEntry: null);
                    if (HasSameOfdCrossOwnerConflict(existingOnFile, request.Offset, requestEnd, request.SharedOrExclusive))
                    {
                        if (request.WaitIntent == NativeWaitIntent.Immediate)
                        {
                            request.Outcome = NativeRangeOutcome.Failed;
                            request.FailureError = LinuxErrno.Eagain;
                            request.FailureDetail = $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} denied by same-OFD cross-owner lock conflict.";
                            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: LinuxErrno.Eagain);
                        }

                        waitForSameOfd = new ManualResetEventSlim(false);
                        _sameOfdWaiters.Add(waitForSameOfd);
                        request.Outcome = NativeRangeOutcome.Pending;
                    }
                    else
                    {
                        acquireOps = ComputeOfdAcquireDelta(existingOnFile, request.Offset, requestEnd, request.SharedOrExclusive);
                        if (acquireOps.Count == 0)
                        {
                            // Every byte of [request.Offset, requestEnd) is already held at >= requested strength on
                            // this OFD. Register the logical grant without issuing F_OFD_SETLK so existing F_WRLCK
                            // locks on the OFD cannot be downgraded.
                            var coveredGrant = CreateGrantUnderLatch(request, canonicalAliasGroup);
                            var coveredReceipt = new PosixLockReceipt(
                                PosixLockOutcome.Granted,
                                request.Offset,
                                request.Length,
                                request.SharedOrExclusive == NativeLockMode.Exclusive,
                                NativeError: null);
                            var coveredEntry = new GrantEntry(coveredGrant, reg.File, coveredReceipt);
                            _active.Add(coveredEntry);
                            _entriesByGrant.Add(coveredGrant, coveredEntry);
                            request.Outcome = NativeRangeOutcome.Granted;
                            return new NativeRangeAcquireResult(true, coveredGrant, NativeRangeOutcome.Granted, BorrowedExisting: false);
                        }

                        if (canonicalAliasGroup is not null)
                        {
                            if (!_inFlightAliasAcquires.TryGetValue(aliasKey, out List<InFlightAliasAcquire>? inFlightList))
                            {
                                _inFlightAliasAcquires[aliasKey] = inFlightList = [];
                            }
                            ownedAliasGate = new InFlightAliasAcquire(
                                new ManualResetEventSlim(false),
                                request.WaitIntent == NativeWaitIntent.Wait,
                                request.Offset,
                                requestEnd);
                            inFlightList.Add(ownedAliasGate);
                        }

                        file = reg.File;
                        request.Outcome = request.WaitIntent == NativeWaitIntent.Wait
                            ? NativeRangeOutcome.Pending
                            : NativeRangeOutcome.Submitted;
                        break;
                    }
                }
            }

            if (waitForSameOfd is not null)
            {
                try
                {
                    waitForSameOfd.Wait(cancellation);
                }
                catch (OperationCanceledException)
                {
                    request.CancellationRequested = true;
                    request.Outcome = NativeRangeOutcome.Aborted;
                    request.FailureDetail = "Range acquisition cancelled while waiting for same-OFD cross-owner release.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: request.FailureDetail);
                }
                finally
                {
                    lock (_latch)
                    {
                        _sameOfdWaiters.Remove(waitForSameOfd);
                    }
                    waitForSameOfd.Dispose();
                }
                continue;
            }

            try
            {
                waitForAlias!.Wait(cancellation);
            }
            catch (OperationCanceledException)
            {
                request.CancellationRequested = true;
                request.Outcome = NativeRangeOutcome.Aborted;
                request.FailureDetail = "Range acquisition cancelled while waiting for in-flight canonical alias acquisition.";
                return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: request.FailureDetail);
            }
        }

        try
        {
            BeforeLockForTest?.Invoke();

            bool exclusive = request.SharedOrExclusive == NativeLockMode.Exclusive;
            bool wait = request.WaitIntent == NativeWaitIntent.Wait;
            bool grantedAfterCancellation = false;
            int appliedOps = 0;
            PosixLockReceipt? lastReceipt = null;

            foreach (OfdRangeOp op in acquireOps)
            {
                lastReceipt = file.TryLock(op.Offset, op.Length, exclusive: op.TargetMode == NativeLockMode.Exclusive, wait, cancellation);
                if (lastReceipt.Outcome != PosixLockOutcome.Granted)
                {
                    break;
                }
                grantedAfterCancellation |= lastReceipt.GrantedAfterCancellation;
                appliedOps++;
            }

            if (appliedOps == acquireOps.Count)
            {
                if (grantedAfterCancellation)
                {
                    request.CancellationRequested = true;
                }

                var grantReceipt = new PosixLockReceipt(
                    PosixLockOutcome.Granted,
                    request.Offset,
                    request.Length,
                    exclusive,
                    NativeError: null)
                {
                    GrantedAfterCancellation = grantedAfterCancellation,
                };

                NativeGrant? grant = null;
                bool disposedWhilePending;
                bool matchedExistingAlias = false;
                bool racedCrossOwnerConflict = false;
                NativeRangeAcquireResult matchedAliasResult = default;
                List<OfdRangeOp>? reconcileOps = null;
                List<OfdRangeOp>? postGrantReassertOps = null;

                lock (_latch)
                {
                    disposedWhilePending = _disposed;
                    if (!disposedWhilePending && canonicalAliasGroup is not null
                        && TryMatchAliasGrantUnderLatch(request, canonicalAliasGroup, out matchedAliasResult))
                    {
                        matchedExistingAlias = true;
                        reconcileOps = ComputeOfdReconcileOps(
                            CollectSameOfdIntervalsUnderLatch(file, request.LogicalOwnerId, excludeEntry: null),
                            request.Offset,
                            requestEnd);
                    }
                    else if (!disposedWhilePending
                        && HasSameOfdCrossOwnerConflict(
                            CollectSameOfdIntervalsUnderLatch(file, request.LogicalOwnerId, excludeEntry: null),
                            request.Offset,
                            requestEnd,
                            request.SharedOrExclusive))
                    {
                        racedCrossOwnerConflict = true;
                        reconcileOps = ComputeOfdReconcileOps(
                            CollectSameOfdIntervalsUnderLatch(file, request.LogicalOwnerId, excludeEntry: null),
                            request.Offset,
                            requestEnd);
                    }
                    else if (disposedWhilePending)
                    {
                        grant = CreateGrantUnderLatch(request, canonicalAliasGroup);
                        reconcileOps = ComputeOfdReconcileOps(
                            CollectSameOfdIntervalsUnderLatch(file, request.LogicalOwnerId, excludeEntry: null),
                            request.Offset,
                            requestEnd);
                    }
                    else
                    {
                        // If a concurrent same-owner Exclusive grant was added on this OFD while our Shared F_RDLCK
                        // was outside _latch, re-assert F_WRLCK on any subrange of acquireOps that now overlaps
                        // an Exclusive grant so F_WRLCK is preserved without redundant syscalls on untouched ranges.
                        if (!exclusive)
                        {
                            ActiveOfdInterval[] currentOnFile = CollectSameOfdIntervalsUnderLatch(file, request.LogicalOwnerId, excludeEntry: null);
                            foreach (OfdRangeOp appliedOp in acquireOps)
                            {
                                List<OfdRangeOp> overlay = ComputeOfdExclusiveOverlayOps(
                                    currentOnFile,
                                    appliedOp.Offset,
                                    checked(appliedOp.Offset + appliedOp.Length));
                                if (overlay.Count > 0)
                                {
                                    postGrantReassertOps ??= [];
                                    postGrantReassertOps.AddRange(overlay);
                                }
                            }
                        }

                        grant = CreateGrantUnderLatch(request, canonicalAliasGroup);
                        var entry = new GrantEntry(grant, file, grantReceipt);
                        _active.Add(entry);
                        _entriesByGrant.Add(grant, entry);
                    }
                }

                if (matchedExistingAlias)
                {
                    if (reconcileOps is { Count: > 0 }
                        && !TryApplyOfdOpsSafe(file, reconcileOps, out int? recErr, out string? recDetail))
                    {
                        request.Outcome = NativeRangeOutcome.Failed;
                        request.FailureError = recErr ?? ErrorInvalidHandle;
                        request.FailureDetail = $"Alias reconciliation failed on Linux OFD lock: {recDetail}";
                        return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: request.FailureError, GrantedAfterCancellation: grantedAfterCancellation);
                    }
                    return matchedAliasResult with { GrantedAfterCancellation = grantedAfterCancellation };
                }

                if (racedCrossOwnerConflict)
                {
                    _ = TryApplyOfdOpsSafe(file, reconcileOps!, out _, out _);
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = LinuxErrno.Eagain;
                    request.FailureDetail = $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} denied by concurrent same-OFD cross-owner lock conflict.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: LinuxErrno.Eagain, GrantedAfterCancellation: grantedAfterCancellation);
                }

                if (disposedWhilePending)
                {
                    bool unlocked = TryApplyOfdOpsSafe(file, reconcileOps!, out int? unlockErr, out string? unlockDetail);
                    if (unlocked)
                    {
                        grant!.MarkReleased();
                        request.Outcome = NativeRangeOutcome.Failed;
                        request.FailureError = unlockErr ?? ErrorInvalidHandle;
                        request.FailureDetail = "PosixNativeRangeAdapter was disposed while F_OFD_SETLK was pending.";
                        return new NativeRangeAcquireResult(
                            false,
                            null,
                            NativeRangeOutcome.Failed,
                            FailureDetail: request.FailureDetail,
                            NativeError: request.FailureError,
                            GrantedAfterCancellation: grantedAfterCancellation);
                    }

                    string retainedDetail = unlockDetail ?? "Adapter disposed while pending OFD lock succeeded and cleanup unlock failed.";
                    grant!.MarkReleaseFailedRetained(retainedDetail);
                    lock (_latch)
                    {
                        var failedEntry = new GrantEntry(grant, file, grantReceipt);
                        _active.Add(failedEntry);
                        _entriesByGrant.Add(grant, failedEntry);
                    }
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = unlockErr ?? ErrorInvalidHandle;
                    request.FailureDetail = $"PosixNativeRangeAdapter was disposed while F_OFD_SETLK was pending; cleanup unlock failed: {retainedDetail}";
                    return new NativeRangeAcquireResult(
                        false,
                        grant,
                        NativeRangeOutcome.Failed,
                        FailureDetail: request.FailureDetail,
                        NativeError: request.FailureError,
                        GrantedAfterCancellation: grantedAfterCancellation);
                }

                if (postGrantReassertOps is { Count: > 0 }
                    && !TryApplyOfdOpsSafe(file, postGrantReassertOps, out int? reassertErr, out string? reassertDetail))
                {
                    _ = Release(grant!);
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = reassertErr ?? ErrorInvalidHandle;
                    request.FailureDetail = $"Failed to preserve concurrent same-OFD F_WRLCK during Shared acquire: {reassertDetail}";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: request.FailureError, GrantedAfterCancellation: grantedAfterCancellation);
                }

                request.Outcome = NativeRangeOutcome.Granted;
                return new NativeRangeAcquireResult(
                    true,
                    grant,
                    NativeRangeOutcome.Granted,
                    BorrowedExisting: false,
                    FailureDetail: null,
                    NativeError: null,
                    GrantedAfterCancellation: grantedAfterCancellation);
            }

            if (appliedOps > 0)
            {
                List<OfdRangeOp> rollbackOps;
                lock (_latch)
                {
                    rollbackOps = ComputeOfdReconcileOps(
                        CollectSameOfdIntervalsUnderLatch(file, request.LogicalOwnerId, excludeEntry: null),
                        request.Offset,
                        requestEnd);
                }
                _ = TryApplyOfdOpsSafe(file, rollbackOps, out _, out _);
            }

            if (lastReceipt!.Outcome == PosixLockOutcome.Cancelled)
            {
                request.CancellationRequested = true;
                request.Outcome = NativeRangeOutcome.Aborted;
                request.FailureError = lastReceipt.NativeError;
                request.FailureDetail = $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} cancelled in F_OFD_SETLK (errno={lastReceipt.NativeError}).";
                return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: request.FailureDetail, NativeError: lastReceipt.NativeError);
            }

            request.Outcome = NativeRangeOutcome.Failed;
            request.FailureError = lastReceipt.NativeError;
            request.FailureDetail = lastReceipt.Outcome == PosixLockOutcome.Denied
                ? $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} denied by Linux F_OFD_SETLK (Denied, errno={lastReceipt.NativeError})."
                : $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} failed in Linux F_OFD_SETLK (errno={lastReceipt.NativeError}).";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: lastReceipt.NativeError);
        }
        finally
        {
            if (ownedAliasGate is not null)
            {
                lock (_latch)
                {
                    if (_inFlightAliasAcquires.TryGetValue(aliasKey, out List<InFlightAliasAcquire>? currentList))
                    {
                        currentList.Remove(ownedAliasGate);
                        if (currentList.Count == 0)
                        {
                            _inFlightAliasAcquires.Remove(aliasKey);
                        }
                    }
                }
                ownedAliasGate.Done.Set();
            }
        }
    }

    public NativeRangeReleaseResult Release(NativeGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return Release(grant, borrower: null);
    }

    /// <summary>
    /// Release one borrower from <paramref name="grant"/> (or force-release immediately when
    /// <paramref name="borrower"/> is null), issuing <c>F_OFD_SETLK(F_UNLCK)</c> for the exact range once the last
    /// borrower leaves.
    /// </summary>
    public NativeRangeReleaseResult Release(NativeGrant grant, LockerId? borrower)
    {
        ArgumentNullException.ThrowIfNull(grant);

        GrantEntry entry;
        List<OfdRangeOp> releaseOps;
        while (true)
        {
            bool waitSiblingRelease = false;
            lock (_latch)
            {
                if (!_entriesByGrant.TryGetValue(grant, out GrantEntry? found))
                {
                    return new NativeRangeReleaseResult(
                        grant.ReleaseState == NativeGrantReleaseState.Released,
                        grant.ReleaseState,
                        grant.RetainedErrorContext);
                }

                if (borrower is { } b && grant.RemoveBorrower(b) > 0)
                {
                    return new NativeRangeReleaseResult(true, grant.ReleaseState);
                }

                if (found.InFlightRelease)
                {
                    return new NativeRangeReleaseResult(false, grant.ReleaseState, "Release already in flight for this grant.");
                }

                if (!_handles.TryGetValue((grant.TargetHandleOwner, grant.ResourceNamespace), out HandleRegistration? reg)
                    || !ReferenceEquals(reg.File, found.File))
                {
                    string missingReason = $"Handle '{grant.TargetHandleOwner}' in {grant.ResourceNamespace} is no longer registered for grant {grant.GrantId}.";
                    grant.MarkReleasing();
                    grant.MarkReleaseFailedRetained(missingReason);
                    return new NativeRangeReleaseResult(false, NativeGrantReleaseState.ReleaseFailedRetained, missingReason, ErrorInvalidHandle);
                }

                // Serialize kernel F_UNLCK / downgrade transitions per open file description so concurrent releases
                // of overlapping same-OFD grants always compute exact residual coverage.
                foreach (GrantEntry other in _active)
                {
                    if (other != found && ReferenceEquals(other.File, found.File) && other.InFlightRelease)
                    {
                        waitSiblingRelease = true;
                        break;
                    }
                }

                if (!waitSiblingRelease)
                {
                    entry = found;
                    entry.InFlightRelease = true;
                    grant.MarkReleasing();
                    ulong grantEnd = checked(grant.ExactOffset + grant.ExactLength);
                    ActiveOfdInterval[] remainingOnFile = CollectSameOfdIntervalsUnderLatch(found.File, owner: default, excludeEntry: found);
                    releaseOps = ComputeOfdReleaseDelta(remainingOnFile, grant.ExactOffset, grantEnd, grant.ExactNativeMode);
                    lock (_inFlightReleaseGate)
                    {
                        _inFlightReleases++;
                    }
                    break;
                }
            }

            lock (_inFlightReleaseGate)
            {
                if (_inFlightReleases > 0)
                {
                    Monitor.Wait(_inFlightReleaseGate, millisecondsTimeout: 5);
                }
            }
        }

        bool unlocked = false;
        int? nativeError = null;
        string? failureDetail = null;
        try
        {
            BeforeUnlockForTest?.Invoke();
            unlocked = releaseOps.Count == 0
                || TryApplyOfdOpsSafe(entry.File, releaseOps, out nativeError, out failureDetail);
        }
        finally
        {
            lock (_latch)
            {
                entry.InFlightRelease = false;
                if (unlocked)
                {
                    _active.Remove(entry);
                    _entriesByGrant.Remove(grant);
                    grant.MarkReleased();
                    PulseSameOfdWaitersUnderLatch();
                }
                else
                {
                    grant.MarkReleaseFailedRetained(failureDetail ?? "Linux F_OFD_SETLK(F_UNLCK) did not complete.");
                }

                lock (_inFlightReleaseGate)
                {
                    _inFlightReleases--;
                    Monitor.PulseAll(_inFlightReleaseGate);
                }
            }
        }

        if (unlocked)
        {
            return new NativeRangeReleaseResult(true, NativeGrantReleaseState.Released);
        }

        return new NativeRangeReleaseResult(false, NativeGrantReleaseState.ReleaseFailedRetained, failureDetail, nativeError);
    }

    public void Dispose()
    {
        List<GrantEntry> toRelease;
        List<HandleRegistration> toDispose;
        lock (_latch)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            PulseSameOfdWaitersUnderLatch();
            toRelease = [.. _active.OrderByDescending(static e => e.Grant.AcquisitionSequence)];
            toDispose = [.. _handles.Values.Where(static h => h.DisposeWithAdapter)];
        }

        foreach (GrantEntry entry in toRelease)
        {
            Release(entry.Grant);
        }

        while (true)
        {
            lock (_latch)
            {
                lock (_inFlightReleaseGate)
                {
                    if (_inFlightReleases == 0)
                    {
                        _handles.Clear();
                        break;
                    }
                }
            }

            lock (_inFlightReleaseGate)
            {
                while (_inFlightReleases > 0)
                {
                    Monitor.Wait(_inFlightReleaseGate);
                }
            }
        }

        var disposedObjects = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (HandleRegistration reg in toDispose)
        {
            if (reg.LockFile is not null)
            {
                if (disposedObjects.Add(reg.LockFile))
                {
                    disposedObjects.Add(reg.File);
                    reg.LockFile.Dispose();
                }
            }
            else if (disposedObjects.Add(reg.File))
            {
                reg.File.Dispose();
            }
        }
    }

    /// <summary>
    /// Returns true if any active grant on the same open file description (OFD) overlaps <c>[requestOffset, requestEnd)</c>
    /// for a different logical owner with at least one side being <see cref="NativeLockMode.Exclusive"/>.
    /// </summary>
    internal static bool HasSameOfdCrossOwnerConflict(
        ReadOnlySpan<ActiveOfdInterval> existingOnFile,
        ulong requestOffset,
        ulong requestEnd,
        NativeLockMode requestMode)
    {
        foreach (ActiveOfdInterval existing in existingOnFile)
        {
            if (existing.Offset < requestEnd && requestOffset < existing.End
                && !existing.SameOwner
                && (requestMode == NativeLockMode.Exclusive || existing.Mode == NativeLockMode.Exclusive))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Computes the minimal set of kernel OFD lock operations needed to satisfy <c>[requestOffset, requestEnd)</c> at
    /// <paramref name="requestMode"/> without ever downgrading bytes already covered by <see cref="NativeLockMode.Exclusive"/>.
    /// </summary>
    internal static List<OfdRangeOp> ComputeOfdAcquireDelta(
        ReadOnlySpan<ActiveOfdInterval> existingOnFile,
        ulong requestOffset,
        ulong requestEnd,
        NativeLockMode requestMode)
    {
        List<ulong> points = CollectCutPoints(existingOnFile, requestOffset, requestEnd);
        List<OfdRangeOp> ops = [];
        for (int i = 0; i + 1 < points.Count; i++)
        {
            ulong segStart = points[i];
            ulong segEnd = points[i + 1];
            if (segEnd <= segStart)
            {
                continue;
            }
            NativeLockMode? current = MaxCoverageMode(existingOnFile, segStart, segEnd);
            NativeLockMode? needed = requestMode == NativeLockMode.Exclusive
                ? (current == NativeLockMode.Exclusive ? null : NativeLockMode.Exclusive)
                : (current is null ? NativeLockMode.Shared : null);
            if (needed is not null)
            {
                AppendCoalescedOp(ops, segStart, segEnd - segStart, needed);
            }
        }
        return ops;
    }

    /// <summary>
    /// Computes the exact kernel OFD transitions needed when releasing a grant over <c>[releasedOffset, releasedEnd)</c>
    /// with mode <paramref name="releasedMode"/> while <paramref name="remainingOnFile"/> grants stay active on the same OFD:
    /// uncovered subranges emit <c>F_UNLCK</c> (<c>TargetMode == null</c>), exclusive-to-shared subranges emit
    /// <see cref="NativeLockMode.Shared"/>, and still-covered subranges emit no syscall.
    /// </summary>
    internal static List<OfdRangeOp> ComputeOfdReleaseDelta(
        ReadOnlySpan<ActiveOfdInterval> remainingOnFile,
        ulong releasedOffset,
        ulong releasedEnd,
        NativeLockMode releasedMode)
    {
        List<ulong> points = CollectCutPoints(remainingOnFile, releasedOffset, releasedEnd);
        List<OfdRangeOp> ops = [];
        for (int i = 0; i + 1 < points.Count; i++)
        {
            ulong segStart = points[i];
            ulong segEnd = points[i + 1];
            if (segEnd <= segStart)
            {
                continue;
            }
            NativeLockMode? residual = MaxCoverageMode(remainingOnFile, segStart, segEnd);
            if (residual is null)
            {
                AppendCoalescedOp(ops, segStart, segEnd - segStart, targetMode: null);
            }
            else if (releasedMode == NativeLockMode.Exclusive && residual == NativeLockMode.Shared)
            {
                AppendCoalescedOp(ops, segStart, segEnd - segStart, NativeLockMode.Shared);
            }
        }
        return ops;
    }

    /// <summary>
    /// Computes the full kernel reconciliation ops across <c>[rangeOffset, rangeEnd)</c> to restore exact coverage of
    /// <paramref name="activeOnFile"/> (re-asserting <c>F_WRLCK</c>/<c>F_RDLCK</c> on covered bytes and emitting
    /// <c>F_UNLCK</c> on uncovered bytes).
    /// </summary>
    internal static List<OfdRangeOp> ComputeOfdReconcileOps(
        ReadOnlySpan<ActiveOfdInterval> activeOnFile,
        ulong rangeOffset,
        ulong rangeEnd)
    {
        List<ulong> points = CollectCutPoints(activeOnFile, rangeOffset, rangeEnd);
        List<OfdRangeOp> ops = [];
        for (int i = 0; i + 1 < points.Count; i++)
        {
            ulong segStart = points[i];
            ulong segEnd = points[i + 1];
            if (segEnd <= segStart)
            {
                continue;
            }
            NativeLockMode? desired = MaxCoverageMode(activeOnFile, segStart, segEnd);
            AppendCoalescedOp(ops, segStart, segEnd - segStart, desired);
        }
        return ops;
    }

    private static List<OfdRangeOp> ComputeOfdExclusiveOverlayOps(
        ReadOnlySpan<ActiveOfdInterval> activeOnFile,
        ulong rangeOffset,
        ulong rangeEnd)
    {
        List<ulong> points = CollectCutPoints(activeOnFile, rangeOffset, rangeEnd);
        List<OfdRangeOp> ops = [];
        for (int i = 0; i + 1 < points.Count; i++)
        {
            ulong segStart = points[i];
            ulong segEnd = points[i + 1];
            if (segEnd <= segStart)
            {
                continue;
            }
            if (MaxCoverageMode(activeOnFile, segStart, segEnd) == NativeLockMode.Exclusive)
            {
                AppendCoalescedOp(ops, segStart, segEnd - segStart, NativeLockMode.Exclusive);
            }
        }
        return ops;
    }

    private static List<ulong> CollectCutPoints(ReadOnlySpan<ActiveOfdInterval> intervals, ulong rangeStart, ulong rangeEnd)
    {
        var points = new List<ulong>(intervals.Length * 2 + 2) { rangeStart, rangeEnd };
        foreach (ActiveOfdInterval interval in intervals)
        {
            if (interval.Offset >= rangeEnd || interval.End <= rangeStart)
            {
                continue;
            }
            ulong clippedStart = Math.Max(interval.Offset, rangeStart);
            ulong clippedEnd = Math.Min(interval.End, rangeEnd);
            points.Add(clippedStart);
            points.Add(clippedEnd);
        }
        points.Sort();
        return points;
    }

    private static NativeLockMode? MaxCoverageMode(ReadOnlySpan<ActiveOfdInterval> intervals, ulong segStart, ulong segEnd)
    {
        NativeLockMode? max = null;
        foreach (ActiveOfdInterval interval in intervals)
        {
            if (interval.Offset <= segStart && segEnd <= interval.End)
            {
                if (interval.Mode == NativeLockMode.Exclusive)
                {
                    return NativeLockMode.Exclusive;
                }
                max = NativeLockMode.Shared;
            }
        }
        return max;
    }

    private static void AppendCoalescedOp(List<OfdRangeOp> ops, ulong offset, ulong length, NativeLockMode? targetMode)
    {
        if (ops.Count > 0)
        {
            OfdRangeOp prev = ops[^1];
            if (prev.TargetMode == targetMode && prev.Offset + prev.Length == offset)
            {
                ops[^1] = prev with { Length = prev.Length + length };
                return;
            }
        }
        ops.Add(new OfdRangeOp(offset, length, targetMode));
    }

    private NativeGrant CreateGrantUnderLatch(NativeRangeRequest request, string? canonicalAliasGroup)
    {
        var grant = new NativeGrant
        {
            GrantId = ++_nextGrantId,
            OriginalRequestId = request.RequestId,
            TargetHandleOwner = request.TargetHandleOwner,
            ResourceNamespace = request.ResourceNamespace,
            ExactOffset = request.Offset,
            ExactLength = request.Length,
            ExactNativeMode = request.SharedOrExclusive,
            AcquisitionSequence = ++_sequence,
            CanonicalAliasGroup = canonicalAliasGroup,
        };
        grant.AddBorrower(request.LogicalOwnerId);
        return grant;
    }

    private ActiveOfdInterval[] CollectSameOfdIntervalsUnderLatch(PosixFile file, LockerId owner, GrantEntry? excludeEntry)
    {
        var result = new List<ActiveOfdInterval>();
        foreach (GrantEntry entry in _active)
        {
            if (entry == excludeEntry || !ReferenceEquals(entry.File, file))
            {
                continue;
            }
            if (entry.Grant.ReleaseState == NativeGrantReleaseState.Released)
            {
                continue;
            }
            ulong end = checked(entry.Grant.ExactOffset + entry.Grant.ExactLength);
            bool sameOwner = owner != default && entry.Grant.HasBorrower(owner);
            result.Add(new ActiveOfdInterval(entry.Grant.ExactOffset, end, entry.Grant.ExactNativeMode, sameOwner));
        }
        return [.. result];
    }

    private void PulseSameOfdWaitersUnderLatch()
    {
        foreach (ManualResetEventSlim waiter in _sameOfdWaiters)
        {
            waiter.Set();
        }
    }

    private static bool TryApplyOfdOpsSafe(PosixFile file, IReadOnlyList<OfdRangeOp> ops, out int? nativeError, out string? failureDetail)
    {
        foreach (OfdRangeOp op in ops)
        {
            if (op.TargetMode is null)
            {
                if (!TryUnlockRangeSafe(file, op.Offset, op.Length, out nativeError, out failureDetail))
                {
                    return false;
                }
            }
            else
            {
                if (!TryRelockRangeSafe(file, op.Offset, op.Length, exclusive: op.TargetMode == NativeLockMode.Exclusive, out nativeError, out failureDetail))
                {
                    return false;
                }
            }
        }
        nativeError = null;
        failureDetail = null;
        return true;
    }

    private static bool TryUnlockRangeSafe(PosixFile file, ulong offset, ulong length, out int? nativeError, out string? failureDetail)
    {
        try
        {
            var unlockReceipt = new PosixLockReceipt(PosixLockOutcome.Granted, offset, length, Exclusive: false, NativeError: null);
            if (file.Unlock(unlockReceipt))
            {
                nativeError = null;
                failureDetail = null;
                return true;
            }

            int err = Marshal.GetLastPInvokeError();
            nativeError = err != 0 ? err : null;
            failureDetail = $"Linux F_OFD_SETLK(F_UNLCK) failed for [0x{offset:X}, +0x{length:X}) (errno={err}).";
            return false;
        }
        catch (ObjectDisposedException ex)
        {
            nativeError = ErrorInvalidHandle;
            failureDetail = $"PosixFile descriptor was disposed before unlocking [0x{offset:X}, +0x{length:X}): {ex.Message}";
            return false;
        }
    }

    private static bool TryRelockRangeSafe(PosixFile file, ulong offset, ulong length, bool exclusive, out int? nativeError, out string? failureDetail)
    {
        try
        {
            PosixLockReceipt receipt = file.TryLock(offset, length, exclusive, wait: false, CancellationToken.None);
            if (receipt.Outcome == PosixLockOutcome.Granted)
            {
                nativeError = null;
                failureDetail = null;
                return true;
            }

            nativeError = receipt.NativeError;
            failureDetail = $"Linux F_OFD_SETLK({(exclusive ? "F_WRLCK" : "F_RDLCK")}) failed for [0x{offset:X}, +0x{length:X}) (outcome={receipt.Outcome}, errno={receipt.NativeError}).";
            return false;
        }
        catch (ObjectDisposedException ex)
        {
            nativeError = ErrorInvalidHandle;
            failureDetail = $"PosixFile descriptor was disposed before re-locking [0x{offset:X}, +0x{length:X}): {ex.Message}";
            return false;
        }
    }

    private static void DisposeRegistration(HandleRegistration reg)
    {
        if (reg.LockFile is not null)
        {
            reg.LockFile.Dispose();
        }
        else
        {
            reg.File.Dispose();
        }
    }

    private sealed record HandleRegistration(PosixFile File, PosixLockFile? LockFile, bool DisposeWithAdapter);

    private sealed record InFlightAliasAcquire(ManualResetEventSlim Done, bool IsBlockingWait, ulong Offset, ulong End)
    {
        public bool Covers(ulong offset, ulong end) => Offset <= offset && end <= End;
    }

    private sealed class GrantEntry(NativeGrant grant, PosixFile file, PosixLockReceipt receipt)
    {
        public NativeGrant Grant { get; } = grant;
        public PosixFile File { get; } = file;
        public PosixLockReceipt Receipt { get; } = receipt;
        public bool InFlightRelease { get; set; }
    }

    private bool TryMatchAliasGrantUnderLatch(
        NativeRangeRequest request,
        string canonicalAliasGroup,
        out NativeRangeAcquireResult result)
    {
        foreach (GrantEntry existingEntry in _active)
        {
            NativeGrant existing = existingEntry.Grant;
            if (existing.ReleaseState != NativeGrantReleaseState.Active)
            {
                continue;
            }
            if (string.Equals(existing.CanonicalAliasGroup, canonicalAliasGroup, StringComparison.Ordinal)
                && string.Equals(existing.TargetHandleOwner, request.TargetHandleOwner, StringComparison.Ordinal)
                && existing.Covers(request.ResourceNamespace, request.Offset, request.Length))
            {
                bool sameOwner = existing.HasBorrower(request.LogicalOwnerId);
                bool compatibleMode = existing.ExactNativeMode == NativeLockMode.Shared
                    ? request.SharedOrExclusive == NativeLockMode.Shared
                    : sameOwner;
                if (compatibleMode)
                {
                    existing.AddBorrower(request.LogicalOwnerId);
                    request.Outcome = NativeRangeOutcome.Granted;
                    result = new NativeRangeAcquireResult(true, existing, NativeRangeOutcome.Granted, BorrowedExisting: true);
                    return true;
                }
                request.Outcome = NativeRangeOutcome.Failed;
                request.FailureDetail = $"Canonical alias group '{canonicalAliasGroup}' conflicts with {existing.ExactNativeMode} grant {existing.GrantId}.";
                result = new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail);
                return true;
            }
        }
        result = default;
        return false;
    }
}
