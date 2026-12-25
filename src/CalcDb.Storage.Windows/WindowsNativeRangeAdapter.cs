using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CalcDb.Storage.Windows;

/// <summary>
/// Live Windows kernel <c>LockFileEx</c> / <c>UnlockFileEx</c> implementation of <see cref="INativeRangeAdapter"/>
/// (W-11/W-12, II-09 §§7–9, 20–28; F-70, F-78). Maps <c>(TargetHandleOwner, NativeResourceNamespace)</c> to real
/// <see cref="WindowsFile"/> / <see cref="LockFile"/> handles so distinct OS handles contend through the Windows kernel
/// while retaining exact per-grant <see cref="LockReceipt"/> identity without coalescing adjacent ranges on unlock.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsNativeRangeAdapter : INativeRangeAdapter, IDisposable
{
    private const int ErrorInvalidHandle = 6;

    private readonly Lock _latch = new();
    private readonly object _inFlightReleaseGate = new();
    private readonly Dictionary<(string TargetHandleOwner, NativeResourceNamespace Namespace), HandleRegistration> _handles = [];
    private readonly Dictionary<(string TargetHandleOwner, NativeResourceNamespace Namespace, string CanonicalAliasGroup), List<InFlightAliasAcquire>> _inFlightAliasAcquires = [];
    private readonly List<GrantEntry> _active = [];
    private readonly Dictionary<NativeGrant, GrantEntry> _entriesByGrant = new(ReferenceEqualityComparer.Instance);
    private ulong _nextGrantId;
    private ulong _sequence;
    private int _inFlightReleases;
    private bool _disposed;

    /// <summary>Test-only hook invoked in <see cref="Acquire"/> immediately after exiting <c>_latch</c> and before <c>LockFileEx</c> (BUG-CRB-052).</summary>
    internal Action? BeforeLockForTest { get; set; }

    /// <summary>Test-only hook invoked in <see cref="Release(NativeGrant, LockerId?)"/> immediately after exiting <c>_latch</c> and before <c>UnlockFileEx</c>.</summary>
    internal Action? BeforeUnlockForTest { get; set; }

    public WindowsNativeRangeAdapter()
    {
    }

    public WindowsNativeRangeAdapter(
        WindowsFile? databaseFile,
        WindowsFile? lockFile = null,
        string targetHandleOwner = "default",
        bool disposeHandlesOnDispose = false)
    {
        RegisterSession(databaseFile, lockFile, targetHandleOwner, disposeHandlesOnDispose);
    }

    public WindowsNativeRangeAdapter(
        WindowsFile? databaseFile,
        LockFile? lockFile,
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

    /// <summary>Register a <see cref="WindowsFile"/> handle for <paramref name="targetHandleOwner"/> in <paramref name="resourceNamespace"/>.</summary>
    public void RegisterHandle(
        NativeResourceNamespace resourceNamespace,
        WindowsFile file,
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

    /// <summary>Register an open <see cref="LockFile"/> handle under <see cref="NativeResourceNamespace.LockFile"/>.</summary>
    public void RegisterLockFile(
        LockFile lockFile,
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

    /// <summary>Register optional database and lock-file <see cref="WindowsFile"/> handles for one session owner.</summary>
    public void RegisterSession(
        WindowsFile? databaseFile,
        WindowsFile? lockFile = null,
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

    /// <summary>Register optional database <see cref="WindowsFile"/> and <see cref="LockFile"/> handles for one session owner.</summary>
    public void RegisterSession(
        WindowsFile? databaseFile,
        LockFile? lockFile,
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
    /// Unregister the handle for <paramref name="targetHandleOwner"/> in <paramref name="resourceNamespace"/>.
    /// Any active grants on that handle will transition to <see cref="NativeGrantReleaseState.ReleaseFailedRetained"/>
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
            // Since the handle is already removed from _handles under _latch, no new Release can start on it;
            // drain any in-flight UnlockFileEx before closing the OS handle (BUG-CRB-120).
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
        WindowsFile file;

        // Serialize in-flight acquisitions for the same (TargetHandleOwner, ResourceNamespace, CanonicalAliasGroup)
        // without holding _latch across LockFileEx so concurrent callers borrow or conflict cleanly without
        // self-conflicting or creating duplicate Active grants (II-09 §§7-9, 20-28; BUG-CRB-052).
        while (true)
        {
            ManualResetEventSlim? waitForAlias = null;
            lock (_latch)
            {
                if (_disposed)
                {
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = ErrorInvalidHandle;
                    request.FailureDetail = "WindowsNativeRangeAdapter is disposed.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: ErrorInvalidHandle);
                }

                if (!_handles.TryGetValue((request.TargetHandleOwner, request.ResourceNamespace), out HandleRegistration? reg))
                {
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = ErrorInvalidHandle;
                    request.FailureDetail = $"No WindowsFile handle registered for owner '{request.TargetHandleOwner}' in namespace {request.ResourceNamespace}.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: ErrorInvalidHandle);
                }

                // Canonical alias borrowing applies only within the same (TargetHandleOwner, ResourceNamespace); distinct
                // handle owners always contend through Windows LockFileEx.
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
                            // Wait only on an in-flight acquisition whose range actually covers [Offset, requestEnd);
                            // do not block an Immediate caller behind a blocking Wait caller.
                            if (inFlight.Covers(request.Offset, requestEnd)
                                && (!inFlight.IsBlockingWait || request.WaitIntent == NativeWaitIntent.Wait))
                            {
                                waitForAlias = inFlight.Done;
                                break;
                            }
                        }
                    }
                    if (waitForAlias is null)
                    {
                        ownedAliasGate = new InFlightAliasAcquire(
                            new ManualResetEventSlim(false),
                            request.WaitIntent == NativeWaitIntent.Wait,
                            request.Offset,
                            requestEnd);
                        if (inFlightList is null)
                        {
                            _inFlightAliasAcquires[aliasKey] = inFlightList = [];
                        }
                        inFlightList.Add(ownedAliasGate);
                    }
                }

                if (waitForAlias is null)
                {
                    file = reg.File;
                    request.Outcome = request.WaitIntent == NativeWaitIntent.Wait
                        ? NativeRangeOutcome.Pending
                        : NativeRangeOutcome.Submitted;
                    break;
                }
            }

            try
            {
                waitForAlias.Wait(cancellation);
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

            // Submit the kernel LockFileEx request outside _latch so blocking Wait calls never stall concurrent Release/Acquire.
            bool exclusive = request.SharedOrExclusive == NativeLockMode.Exclusive;
            bool failImmediately = request.WaitIntent == NativeWaitIntent.Immediate;
            LockReceipt receipt = file.Lock(request.Offset, request.Length, exclusive, failImmediately, cancellation);

            if (receipt.Outcome == LockOutcome.Granted)
            {
                if (receipt.GrantedAfterCancellation)
                {
                    request.CancellationRequested = true;
                }

                NativeGrant? grant = null;
                bool disposedWhilePending;
                bool matchedExistingAlias = false;
                NativeRangeAcquireResult matchedAliasResult = default;
                lock (_latch)
                {
                    disposedWhilePending = _disposed;
                    if (!disposedWhilePending && canonicalAliasGroup is not null
                        && TryMatchAliasGrantUnderLatch(request, canonicalAliasGroup, out matchedAliasResult))
                    {
                        matchedExistingAlias = true;
                    }
                    else
                    {
                        grant = new NativeGrant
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
                        if (!disposedWhilePending)
                        {
                            var entry = new GrantEntry(grant, file, receipt);
                            _active.Add(entry);
                            _entriesByGrant.Add(grant, entry);
                        }
                    }
                }

                if (matchedExistingAlias)
                {
                    // Another concurrent caller established an active grant for this alias group while our
                    // LockFileEx ran; release our redundant kernel lock so no duplicate grant or OS lock leaks.
                    bool unlocked = TryUnlockSafe(file, receipt, out int? unlockErr, out string? unlockDetail);
                    if (unlocked)
                    {
                        return matchedAliasResult with { GrantedAfterCancellation = receipt.GrantedAfterCancellation };
                    }

                    // Honest settlement: never hide a kernel lock whose cleanup unlock failed (II-09 §8).
                    NativeGrant? borrowedToRelease = matchedAliasResult.Granted ? matchedAliasResult.Grant : null;
                    NativeGrant retainedGrant;
                    lock (_latch)
                    {
                        retainedGrant = new NativeGrant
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
                        retainedGrant.AddBorrower(request.LogicalOwnerId);
                        string retainedDetail = unlockDetail ?? "Cleanup unlock of redundant concurrent alias lock failed.";
                        retainedGrant.MarkReleaseFailedRetained(retainedDetail);
                        var failedEntry = new GrantEntry(retainedGrant, file, receipt);
                        _active.Add(failedEntry);
                        _entriesByGrant.Add(retainedGrant, failedEntry);
                    }
                    // Release our borrower claim via Release() outside _latch so that if other borrowers already
                    // left while TryUnlockSafe ran, the borrowed OS lock is properly unlocked rather than orphaned.
                    if (borrowedToRelease is not null)
                    {
                        _ = Release(borrowedToRelease, request.LogicalOwnerId);
                    }
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = unlockErr ?? ErrorInvalidHandle;
                    request.FailureDetail = $"Concurrent alias acquisition succeeded after another grant; cleanup unlock failed: {retainedGrant.RetainedErrorContext}";
                    return new NativeRangeAcquireResult(
                        false,
                        retainedGrant,
                        NativeRangeOutcome.Failed,
                        FailureDetail: request.FailureDetail,
                        NativeError: request.FailureError,
                        GrantedAfterCancellation: receipt.GrantedAfterCancellation);
                }

                if (disposedWhilePending)
                {
                    // Never return a fabricated never-acquired result while a kernel lock remains held (II-09 §8).
                    bool unlocked = TryUnlockSafe(file, receipt, out int? unlockErr, out string? unlockDetail);
                    if (unlocked)
                    {
                        grant!.MarkReleased();
                        request.Outcome = NativeRangeOutcome.Failed;
                        request.FailureError = unlockErr ?? ErrorInvalidHandle;
                        request.FailureDetail = "WindowsNativeRangeAdapter was disposed while LockFileEx was pending.";
                        return new NativeRangeAcquireResult(
                            false,
                            null,
                            NativeRangeOutcome.Failed,
                            FailureDetail: request.FailureDetail,
                            NativeError: request.FailureError,
                            GrantedAfterCancellation: receipt.GrantedAfterCancellation);
                    }

                    string retainedDetail = unlockDetail ?? "Adapter disposed while pending lock succeeded and cleanup unlock failed.";
                    grant!.MarkReleaseFailedRetained(retainedDetail);
                    lock (_latch)
                    {
                        var failedEntry = new GrantEntry(grant, file, receipt);
                        _active.Add(failedEntry);
                        _entriesByGrant.Add(grant, failedEntry);
                    }
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureError = unlockErr ?? ErrorInvalidHandle;
                    request.FailureDetail = $"WindowsNativeRangeAdapter was disposed while LockFileEx was pending; cleanup unlock failed: {retainedDetail}";
                    return new NativeRangeAcquireResult(
                        false,
                        grant,
                        NativeRangeOutcome.Failed,
                        FailureDetail: request.FailureDetail,
                        NativeError: request.FailureError,
                        GrantedAfterCancellation: receipt.GrantedAfterCancellation);
                }

                request.Outcome = NativeRangeOutcome.Granted;
                return new NativeRangeAcquireResult(
                    true,
                    grant,
                    NativeRangeOutcome.Granted,
                    BorrowedExisting: false,
                    FailureDetail: null,
                    NativeError: null,
                    GrantedAfterCancellation: receipt.GrantedAfterCancellation);
            }

            if (receipt.Outcome == LockOutcome.Cancelled)
            {
                request.CancellationRequested = true;
                request.Outcome = NativeRangeOutcome.Aborted;
                request.FailureError = receipt.NativeError;
                request.FailureDetail = $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} cancelled in LockFileEx (Win32 error={receipt.NativeError}).";
                return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: request.FailureDetail, NativeError: receipt.NativeError);
            }

            request.Outcome = NativeRangeOutcome.Failed;
            request.FailureError = receipt.NativeError;
            request.FailureDetail = receipt.Outcome == LockOutcome.Denied
                ? $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} denied by Windows LockFileEx (ERROR_LOCK_VIOLATION={receipt.NativeError})."
                : $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} failed in Windows LockFileEx (Win32 error={receipt.NativeError}).";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: receipt.NativeError);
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
    /// <paramref name="borrower"/> is null), issuing <c>UnlockFileEx</c> for the exact unmerged range once the last
    /// borrower leaves.
    /// </summary>
    public NativeRangeReleaseResult Release(NativeGrant grant, LockerId? borrower)
    {
        ArgumentNullException.ThrowIfNull(grant);

        GrantEntry entry;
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

            entry = found;
            entry.InFlightRelease = true;
            grant.MarkReleasing();
            // Fixed lock order: _latch -> _inFlightReleaseGate. Incrementing inside _latch ensures Dispose() can never
            // observe InFlightRelease == true with _inFlightReleases == 0 and close handles ahead of UnlockFileEx (BUG-CRB-120).
            lock (_inFlightReleaseGate)
            {
                _inFlightReleases++;
            }
        }

        bool unlocked = false;
        int? nativeError = null;
        string? failureDetail = null;
        try
        {
            BeforeUnlockForTest?.Invoke();
            unlocked = TryUnlockSafe(entry.File, entry.Receipt, out nativeError, out failureDetail);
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
                }
                else
                {
                    grant.MarkReleaseFailedRetained(failureDetail ?? "Windows UnlockFileEx did not complete.");
                }

                lock (_inFlightReleaseGate)
                {
                    _inFlightReleases--;
                    if (_inFlightReleases == 0)
                    {
                        Monitor.PulseAll(_inFlightReleaseGate);
                    }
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
            toRelease = [.. _active.OrderByDescending(static e => e.Grant.AcquisitionSequence)];
            toDispose = [.. _handles.Values.Where(static h => h.DisposeWithAdapter)];
        }

        foreach (GrantEntry entry in toRelease)
        {
            Release(entry.Grant);
        }

        // Wait for any concurrent Release(grant) UnlockFileEx calls to finish, then clear handles only when none remain
        // in flight under _latch so no concurrent Release retry can begin UnlockFileEx after the barrier (BUG-CRB-120).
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

    private static bool TryUnlockSafe(WindowsFile file, LockReceipt receipt, out int? nativeError, out string? failureDetail)
    {
        try
        {
            if (file.Unlock(receipt))
            {
                nativeError = null;
                failureDetail = null;
                return true;
            }

            int err = Marshal.GetLastPInvokeError();
            nativeError = err != 0 ? err : null;
            failureDetail = $"Windows UnlockFileEx failed for [0x{receipt.Offset:X}, +0x{receipt.Length:X}) (Win32 error={err}).";
            return false;
        }
        catch (ObjectDisposedException ex)
        {
            nativeError = ErrorInvalidHandle;
            failureDetail = $"WindowsFile handle was disposed before unlocking [0x{receipt.Offset:X}, +0x{receipt.Length:X}): {ex.Message}";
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

    private sealed record HandleRegistration(WindowsFile File, LockFile? LockFile, bool DisposeWithAdapter);

    private sealed record InFlightAliasAcquire(ManualResetEventSlim Done, bool IsBlockingWait, ulong Offset, ulong End)
    {
        public bool Covers(ulong offset, ulong end) => Offset <= offset && end <= End;
    }

    private sealed class GrantEntry(NativeGrant grant, WindowsFile file, LockReceipt receipt)
    {
        public NativeGrant Grant { get; } = grant;
        public WindowsFile File { get; } = file;
        public LockReceipt Receipt { get; } = receipt;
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
