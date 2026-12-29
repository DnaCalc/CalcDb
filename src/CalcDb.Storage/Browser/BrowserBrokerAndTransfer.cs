using System.Collections.Concurrent;
using System.Text;

namespace CalcDb.Storage.Browser;

/// <summary>Result of asynchronous namespace acquisition inside <see cref="IBrowserNamespaceBackend"/> (II-14 §5).</summary>
public sealed record BrowserNamespaceOpenResult(
    bool Succeeded,
    EntryBinding? Binding,
    IBrowserSyncHandleBackend? BackendHandle,
    bool ExistedBefore,
    int? NativeCauseCode = null,
    string? ExceptionName = null,
    string? FailureDetail = null);

/// <summary>
/// Asynchronous browser OPFS / namespace acquisition abstraction consumed exclusively by <see cref="BrowserStorageBroker"/>
/// (II-14 §§4, 5). Never invoked on a blocked caller worker's event loop.
/// </summary>
public interface IBrowserNamespaceBackend
{
    BrowserVerificationOrigin VerificationOrigin { get; }

    Task<BrowserNamespaceOpenResult> AcquireEntryAsync(
        string canonicalEntryKey,
        string originalRequestedPath,
        BrowserAccessRights requestedRights,
        bool createIfAbsent,
        bool exclusiveCreate,
        AcquisitionAttempt attempt,
        CancellationToken cancellation);
}

/// <summary>Deterministic broker interruption points for WASM-BROKER-LOSS / T-PLAT-13 testing.</summary>
public enum BrokerKillCut
{
    None,
    BeforeClaim,
    AfterClaimBeforePrimitive,
    AfterPrimitiveBeforePublishDone,
    AfterPublishDone,
    NoErrorEventKill,
}

/// <summary>
/// Deterministic, fault-injectable in-memory browser handle backend for constructed-model testing
/// (II-14 §§6, 7; T-PLAT-04..14, T-PLAT-19). Explicitly marked <see cref="BrowserVerificationOrigin.ConstructedModel"/>.
/// </summary>
public sealed class InMemoryBrowserBackend : IBrowserSyncHandleBackend
{
    private readonly Lock _gate = new();
    private byte[] _data;
    private ulong _length;
    private ulong _incarnation = 1;
    private bool _closed;
    private readonly Action<byte[]>? _onLiveBytesChanged;

    public InMemoryBrowserBackend(
        string backendHandleId,
        ReadOnlySpan<byte> initialBytes = default,
        string modeRequested = "readwrite",
        string? modeEffective = null,
        Action<byte[]>? onLiveBytesChanged = null)
    {
        if (string.IsNullOrWhiteSpace(backendHandleId))
        {
            throw new ArgumentException("BackendHandleId is required.", nameof(backendHandleId));
        }

        BrowserAdmissionDecision modeCheck = BrowserAdmissionPolicy.ValidateRequestedHandleMode(modeRequested, modeEffective ?? modeRequested);
        if (!modeCheck.IsAdmitted)
        {
            throw new InvalidOperationException($"{modeCheck.RefusalReason}: {modeCheck.Detail}");
        }

        BackendHandleId = backendHandleId;
        ModeRequested = modeRequested;
        ModeEffective = modeEffective ?? modeRequested;
        _data = initialBytes.ToArray();
        _length = (ulong)_data.Length;
        _onLiveBytesChanged = onLiveBytesChanged;
    }

    public string BackendHandleId { get; }

    public BrowserVerificationOrigin VerificationOrigin => BrowserVerificationOrigin.ConstructedModel;

    public string ModeRequested { get; }

    public string ModeEffective { get; }

    public bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    public ulong CurrentIncarnation
    {
        get
        {
            lock (_gate)
            {
                return _incarnation;
            }
        }
    }

    public int ReadCalls { get; private set; }

    public int WriteCalls { get; private set; }

    public int FlushCalls { get; private set; }

    public int TruncateCalls { get; private set; }

    public int CloseCalls { get; private set; }

    /// <summary>Optional fault hooks for testing short transfers, exceptions, quota exhaustion, etc.</summary>
    public Func<ulong, int, BrowserPrimitiveResult?>? ReadFaultHook { get; set; }

    public Func<ulong, ReadOnlyMemory<byte>, BrowserPrimitiveResult?>? WriteFaultHook { get; set; }

    public Func<ulong, BrowserPrimitiveResult?>? TruncateFaultHook { get; set; }

    public Func<BrowserPrimitiveResult?>? FlushFaultHook { get; set; }

    public Func<BrowserPrimitiveResult?>? CloseFaultHook { get; set; }

    public byte[] SnapshotBytes()
    {
        lock (_gate)
        {
            byte[] copy = new byte[_length];
            Array.Copy(_data, 0, copy, 0, (int)_length);
            return copy;
        }
    }

    /// <summary>Simulate entry removal and recreation at the same path (advances incarnation; T-PLAT-19).</summary>
    public ulong SimulateRemoveAndRecreate(ReadOnlySpan<byte> replacementBytes)
    {
        lock (_gate)
        {
            _data = replacementBytes.ToArray();
            _length = (ulong)_data.Length;
            _incarnation++;
            return _incarnation;
        }
    }

    /// <summary>Simulate an unauthorized same-origin writer bypassing cooperating locks (T-PLAT-19).</summary>
    public void SimulateUnauthorizedBypassWrite(ulong offset, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            int end = checked((int)(offset + (ulong)bytes.Length));
            EnsureCapacityLocked(end);
            bytes.CopyTo(_data.AsSpan((int)offset, bytes.Length));
            if ((ulong)end > _length)
            {
                _length = (ulong)end;
            }
        }
    }

    public BrowserPrimitiveResult Read(ulong offset, Span<byte> destination)
    {
        lock (_gate)
        {
            ReadCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (ReadFaultHook?.Invoke(offset, destination.Length) is { } fault)
            {
                return fault;
            }
            if (offset >= _length || destination.Length == 0)
            {
                return BrowserPrimitiveResult.OkTransfer(0, _length);
            }

            ulong available = _length - offset;
            int toCopy = (int)Math.Min((ulong)destination.Length, available);
            _data.AsSpan((int)offset, toCopy).CopyTo(destination[..toCopy]);
            // Short read intentionally does NOT zero-fill destination[toCopy..] (II-14 §7, F-162).
            return BrowserPrimitiveResult.OkTransfer((ulong)toCopy, _length);
        }
    }

    public BrowserPrimitiveResult Write(ulong offset, ReadOnlySpan<byte> source)
    {
        byte[]? liveCopy = null;
        BrowserPrimitiveResult result;
        lock (_gate)
        {
            WriteCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (string.Equals(ModeEffective, "read-only", StringComparison.OrdinalIgnoreCase))
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CausePermissionDenied, "NoModificationAllowedError", "Write prohibited on read-only handle.");
            }
            if (WriteFaultHook is not null)
            {
                BrowserPrimitiveResult? fault = WriteFaultHook(offset, source.ToArray());
                if (fault is not null)
                {
                    // If a fault hook simulated a partial write with a reported count, write those bytes to the backing store
                    // so tests can inspect exact file bytes and suffix continuation behavior.
                    if (fault.Succeeded && fault.RawByteCount is { } partial && partial > 0 && partial <= (ulong)source.Length)
                    {
                        int partialLen = checked((int)partial);
                        int partialEnd = checked((int)(offset + partial));
                        EnsureCapacityLocked(partialEnd);
                        source[..partialLen].CopyTo(_data.AsSpan((int)offset, partialLen));
                        if ((ulong)partialEnd > _length)
                        {
                            _length = (ulong)partialEnd;
                        }
                        liveCopy = SnapshotLiveBytesLocked();
                    }
                    result = fault;
                    goto NotifyAndReturn;
                }
            }

            int end = checked((int)(offset + (ulong)source.Length));
            EnsureCapacityLocked(end);
            source.CopyTo(_data.AsSpan((int)offset, source.Length));
            if ((ulong)end > _length)
            {
                _length = (ulong)end;
            }
            liveCopy = SnapshotLiveBytesLocked();
            result = BrowserPrimitiveResult.OkTransfer((ulong)source.Length, _length);
        }

    NotifyAndReturn:
        if (liveCopy is not null)
        {
            _onLiveBytesChanged?.Invoke(liveCopy);
        }
        return result;
    }

    public BrowserPrimitiveResult Flush()
    {
        lock (_gate)
        {
            FlushCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (FlushFaultHook?.Invoke() is { } fault)
            {
                return fault;
            }
            return BrowserPrimitiveResult.OkOperation(_length);
        }
    }

    public BrowserPrimitiveResult GetSize()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            return BrowserPrimitiveResult.OkOperation(_length);
        }
    }

    public BrowserPrimitiveResult Truncate(ulong newSize)
    {
        byte[]? liveCopy;
        BrowserPrimitiveResult result;
        lock (_gate)
        {
            TruncateCalls++;
            if (_closed)
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseSessionRevoked, "InvalidStateError", "Handle is closed.");
            }
            if (string.Equals(ModeEffective, "read-only", StringComparison.OrdinalIgnoreCase))
            {
                return BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CausePermissionDenied, "NoModificationAllowedError", "Truncate prohibited on read-only handle.");
            }
            if (TruncateFaultHook?.Invoke(newSize) is { } fault)
            {
                return fault;
            }

            int target = checked((int)newSize);
            if (newSize > _length)
            {
                EnsureCapacityLocked(target);
                _data.AsSpan((int)_length, target - (int)_length).Clear();
            }
            _length = newSize;
            liveCopy = SnapshotLiveBytesLocked();
            result = BrowserPrimitiveResult.OkOperation(_length);
        }

        if (liveCopy is not null)
        {
            _onLiveBytesChanged?.Invoke(liveCopy);
        }
        return result;
    }

    public BrowserPrimitiveResult Close()
    {
        lock (_gate)
        {
            CloseCalls++;
            if (CloseFaultHook?.Invoke() is { } fault)
            {
                return fault;
            }
            _closed = true;
            return BrowserPrimitiveResult.OkOperation(_length);
        }
    }

    public void Dispose() => Close();

    private byte[]? SnapshotLiveBytesLocked()
    {
        if (_onLiveBytesChanged is null)
        {
            return null;
        }
        byte[] copy = new byte[_length];
        if (_length > 0)
        {
            Array.Copy(_data, 0, copy, 0, (int)_length);
        }
        return copy;
    }

    private void EnsureCapacityLocked(int required)
    {
        if (required <= _data.Length)
        {
            return;
        }
        int nextSize = Math.Max(required, Math.Max(4096, _data.Length * 2));
        Array.Resize(ref _data, nextSize);
    }
}

/// <summary>
/// Structured reclamation report produced by <see cref="BrowserStorageBroker.ReclaimOrphanedHandlesAfterCallerLoss"/>
/// when a caller worker dies or disconnects mid-acquisition or while holding broker-owned handles
/// (<c>W-08/browser-dynamic-path</c>, <c>WASM-CALLER-LOSS</c>, <c>II-14 §8</c>, <c>T-PLAT-12</c>).
/// Keeps known cleanup separate from residual uncertainty and never authorizes replay or mailbox recycling.
/// </summary>
public sealed record BrowserCallerLossReclamationReport
{
    public required int ReclaimedHandlesCount { get; init; }
    public required int LateAcquisitionsSettledCount { get; init; }
    public required int RemainingActiveHandles { get; init; }
    public required int RemainingReservedSlots { get; init; }
    public required bool MailboxQuarantined { get; init; }
    public required bool DrainCompletedWithinTimeout { get; init; }
    public required IReadOnlyList<BrokerHandle> ReclaimedHandles { get; init; }
    public required IReadOnlyList<string> CleanupErrors { get; init; }
    public required IReadOnlyList<ResidualAttemptRecord> RetainedResidualAttempts { get; init; }
}

/// <summary>
/// Concrete, thread-safe, fault/delay-injectable in-memory <see cref="IBrowserNamespaceBackend"/> paired with a
/// <see cref="BrowserMount"/> (<c>W-08/browser-dynamic-path</c>, <c>II-14 §§4, 5, 9</c>, <c>T-PLAT-05..14/19</c>).
/// Explicitly marked <see cref="BrowserVerificationOrigin.ConstructedModel"/>; tracks persistent per-entry
/// <c>EntryIncarnation</c> independently of locator paths (<c>T-PLAT-19</c>) and counts created vs closed handles.
/// </summary>
public sealed class InMemoryBrowserNamespaceBackend : IBrowserNamespaceBackend
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, MountedEntryRecord> _entries = new(StringComparer.Ordinal);
    private readonly List<InMemoryBrowserBackend> _issuedBackends = [];
    private long _nextIncarnation = 100;
    private long _nextHandleSeq;
    private int _acquireCallCount;

    private sealed class MountedEntryRecord
    {
        public required string CanonicalEntryKey { get; init; }
        public required byte[] Bytes { get; set; }
        public required ulong Incarnation { get; set; }
        public required BrowserAccessRights Rights { get; set; }
        public required BrowserAdmissionProfile AdmissionProfile { get; set; }
        public required bool IsSameEntryLocatorOnly { get; set; }
        public required string HandleModeRequested { get; set; }
        public required string HandleModeEffective { get; set; }
    }

    public InMemoryBrowserNamespaceBackend(BrowserMount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        Mount = mount;
    }

    public BrowserMount Mount { get; }

    public BrowserVerificationOrigin VerificationOrigin => BrowserVerificationOrigin.ConstructedModel;

    public bool IsObservedBrowserRuntime => false;

    public int AcquireCallCount => Volatile.Read(ref _acquireCallCount);

    /// <summary>
    /// Optional asynchronous hook invoked inside <see cref="AcquireEntryAsync"/> before resolving the entry,
    /// enabling deterministic tests for blocking caller wait without JSPI (<c>T-PLAT-05</c>), mid-acquisition
    /// cancellation (<c>WASM-CANCEL</c>), caller loss (<c>WASM-CALLER-LOSS</c>), and broker kill (<c>WASM-BROKER-LOSS</c>).
    /// </summary>
    public Func<string, AcquisitionAttempt, Task>? OnBeforeAcquireAsync { get; set; }

    /// <summary>
    /// Optional hook invoked whenever this namespace backend constructs an <see cref="InMemoryBrowserBackend"/>
    /// (enables deterministic <c>WASM-CRASH</c> / <c>CRASH-RELATION</c> / <c>T-PLAT-17/20/65</c> fault injection on
    /// dynamically opened or created handles).
    /// </summary>
    public Action<string, InMemoryBrowserBackend>? OnBackendCreated { get; set; }

    /// <summary>Total backend handles created by this namespace backend across broker and direct acquisitions.</summary>
    public int CreatedBackendsCount
    {
        get
        {
            lock (_gate)
            {
                return _issuedBackends.Count;
            }
        }
    }

    /// <summary>Count of backend handles created by this namespace backend that are currently closed.</summary>
    public int ClosedBackendsCount
    {
        get
        {
            InMemoryBrowserBackend[] snapshot;
            lock (_gate)
            {
                snapshot = [.. _issuedBackends];
            }
            int closed = 0;
            foreach (InMemoryBrowserBackend b in snapshot)
            {
                if (b.IsClosed)
                {
                    closed++;
                }
            }
            return closed;
        }
    }

    /// <summary>Count of backend handles created by this namespace backend that are still open.</summary>
    public int OpenBackendsCount
    {
        get
        {
            InMemoryBrowserBackend[] snapshot;
            lock (_gate)
            {
                snapshot = [.. _issuedBackends];
            }
            int open = 0;
            foreach (InMemoryBrowserBackend b in snapshot)
            {
                if (!b.IsClosed)
                {
                    open++;
                }
            }
            return open;
        }
    }

    /// <summary>Register a mounted database image under <see cref="Mount"/> and return its canonical key and incarnation.</summary>
    public (string CanonicalEntryKey, ulong Incarnation) RegisterFile(
        string relativePath,
        ReadOnlySpan<byte> imageBytes,
        BrowserAccessRights rights = BrowserAccessRights.ReadOnly,
        BrowserAdmissionProfile admissionProfile = BrowserAdmissionProfile.ExclusiveBroker,
        bool isSameEntryLocatorOnly = false,
        string? handleModeRequested = null,
        string? handleModeEffective = null,
        bool admitInMount = true)
    {
        if (admitInMount)
        {
            Mount.AdmitEntry(relativePath, rights);
        }

        BrowserPathResolutionResult resolved = Mount.ResolvePath(relativePath);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            throw new InvalidOperationException($"Path '{relativePath}' is not admitted in mount '{Mount.MountId}': {resolved.Detail}");
        }

        string requestedMode = handleModeRequested ?? (rights == BrowserAccessRights.ReadOnly ? "read-only" : "readwrite");
        string effectiveMode = handleModeEffective ?? requestedMode;

        ulong incarnation = (ulong)Interlocked.Increment(ref _nextIncarnation);
        MountedEntryRecord record = new()
        {
            CanonicalEntryKey = resolved.CanonicalEntryKey,
            Bytes = imageBytes.ToArray(),
            Incarnation = incarnation,
            Rights = rights,
            AdmissionProfile = admissionProfile,
            IsSameEntryLocatorOnly = isSameEntryLocatorOnly,
            HandleModeRequested = requestedMode,
            HandleModeEffective = effectiveMode,
        };

        lock (_gate)
        {
            _entries[resolved.CanonicalEntryKey] = record;
        }

        return (resolved.CanonicalEntryKey, incarnation);
    }

    /// <summary>Checks whether <paramref name="relativePath"/> currently resolves to a live entry in this namespace.</summary>
    public bool EntryExists(string relativePath)
    {
        BrowserPathResolutionResult resolved = Mount.ResolvePath(relativePath, forCreate: false);
        if (string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            return false;
        }
        lock (_gate)
        {
            return _entries.ContainsKey(resolved.CanonicalEntryKey);
        }
    }

    /// <summary>
    /// Exports a byte-exact snapshot of the mounted entry at <paramref name="relativePath"/>
    /// (for native opener / <c>Inspector.Inspect</c> verification and <c>T-PLAT-20</c> export checks).
    /// </summary>
    public bool TrySnapshotEntryBytes(string relativePath, out byte[]? bytes)
    {
        BrowserPathResolutionResult resolved = Mount.ResolvePath(relativePath, forCreate: false);
        if (string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            bytes = null;
            return false;
        }
        lock (_gate)
        {
            if (_entries.TryGetValue(resolved.CanonicalEntryKey, out MountedEntryRecord? record))
            {
                bytes = [.. record.Bytes];
                return true;
            }
        }
        bytes = null;
        return false;
    }

    /// <summary>
    /// Removes <paramref name="canonicalEntryKey"/> ONLY when its live <c>Incarnation</c> equals
    /// <paramref name="expectedIncarnation"/> (safe <c>WASM-CREATE</c> / <c>II-14 §5.1</c> cleanup of a newly created
    /// owned placeholder without ever deleting a pre-existing or replaced entry).
    /// </summary>
    public bool RemoveEntryIfIncarnationMatches(string canonicalEntryKey, ulong expectedIncarnation)
    {
        if (string.IsNullOrWhiteSpace(canonicalEntryKey) || expectedIncarnation == 0)
        {
            return false;
        }
        bool removed;
        lock (_gate)
        {
            if (_entries.TryGetValue(canonicalEntryKey, out MountedEntryRecord? existing) &&
                existing.Incarnation == expectedIncarnation)
            {
                removed = _entries.Remove(canonicalEntryKey);
            }
            else
            {
                removed = false;
            }
        }
        if (removed && TryExtractRelativeKey(canonicalEntryKey, out string relativeKey))
        {
            Mount.RevokeEntry(relativeKey);
        }
        return removed;
    }

    private bool TryExtractRelativeKey(string canonicalEntryKey, out string relativeKey)
    {
        string prefix = $"{Mount.MountId}:{Mount.MountIncarnation}/";
        if (canonicalEntryKey.StartsWith(prefix, StringComparison.Ordinal) && canonicalEntryKey.Length > prefix.Length)
        {
            relativeKey = canonicalEntryKey[prefix.Length..];
            return true;
        }
        relativeKey = string.Empty;
        return false;
    }

    /// <summary>Remove a mounted entry (subsequent acquisitions return <c>NotFoundError</c>; <c>T-PLAT-19</c>).</summary>
    public bool RemoveFile(string relativePath)
    {
        BrowserPathResolutionResult resolved = Mount.ResolvePath(relativePath);
        if (string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            return false;
        }
        lock (_gate)
        {
            return _entries.Remove(resolved.CanonicalEntryKey);
        }
    }

    /// <summary>
    /// Simulate removing and recreating the file at <paramref name="relativePath"/> with new bytes and a strictly
    /// newer <c>EntryIncarnation</c> (<c>WASM-IDENTITY</c>, <c>T-PLAT-19</c>).
    /// </summary>
    public ulong SimulateRemoveAndRecreate(string relativePath, ReadOnlySpan<byte> replacementBytes)
    {
        BrowserPathResolutionResult resolved = Mount.ResolvePath(relativePath);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            throw new InvalidOperationException($"Path '{relativePath}' is not admitted in mount '{Mount.MountId}': {resolved.Detail}");
        }

        ulong nextIncarnation = (ulong)Interlocked.Increment(ref _nextIncarnation);
        lock (_gate)
        {
            if (!_entries.TryGetValue(resolved.CanonicalEntryKey, out MountedEntryRecord? existing))
            {
                throw new InvalidOperationException($"Canonical entry '{resolved.CanonicalEntryKey}' is not registered.");
            }
            existing.Bytes = replacementBytes.ToArray();
            existing.Incarnation = nextIncarnation;
        }
        return nextIncarnation;
    }

    /// <summary>Query the current live persistent incarnation of <paramref name="canonicalEntryKey"/> (<c>WASM-IDENTITY</c>).</summary>
    public bool TryGetLiveIncarnation(string canonicalEntryKey, out ulong incarnation)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(canonicalEntryKey, out MountedEntryRecord? existing))
            {
                incarnation = existing.Incarnation;
                return true;
            }
        }
        incarnation = 0;
        return false;
    }

    /// <summary>
    /// Create a direct-route <see cref="InMemoryBrowserBackend"/> and matching <see cref="EntryBinding"/> for the same
    /// mounted canonical entry and incarnation (used for prepared direct handles and quiescent <c>Direct &lt;-&gt; Broker</c>
    /// route migration; <c>II-14 §§4, 5</c>).
    /// </summary>
    public bool TryCreateDirectBackend(
        string requestedPath,
        out EntryBinding? binding,
        out InMemoryBrowserBackend? backend,
        out ulong observedExtent,
        BrowserAdmissionProfile admissionProfile = BrowserAdmissionProfile.ExclusiveDirect)
    {
        binding = null;
        backend = null;
        observedExtent = 0;

        BrowserPathResolutionResult resolved = Mount.ResolvePath(requestedPath);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            return false;
        }

        byte[] snapshot;
        ulong incarnation;
        string canonicalEntryKey;
        BrowserAccessRights recordRights;
        bool isSameEntryLocatorOnly;
        string handleModeRequested;
        string handleModeEffective;
        lock (_gate)
        {
            if (!_entries.TryGetValue(resolved.CanonicalEntryKey, out MountedEntryRecord? record))
            {
                return false;
            }
            snapshot = [.. record.Bytes];
            incarnation = record.Incarnation;
            canonicalEntryKey = record.CanonicalEntryKey;
            recordRights = record.Rights;
            isSameEntryLocatorOnly = record.IsSameEntryLocatorOnly;
            handleModeRequested = record.HandleModeRequested;
            handleModeEffective = record.HandleModeEffective;
        }

        BrowserAdmissionDecision modeCheck = BrowserAdmissionPolicy.ValidateRequestedHandleMode(
            handleModeRequested,
            handleModeEffective);
        if (!modeCheck.IsAdmitted)
        {
            return false;
        }

        BrowserAccessRights effectiveRights = resolved.AdmittedRights ?? recordRights;
        Action<byte[]>? writeSync = effectiveRights != BrowserAccessRights.ReadOnly
            ? updated => SyncEntryBytesIfIncarnationMatches(canonicalEntryKey, incarnation, updated)
            : null;
        string handleId = $"direct:{canonicalEntryKey}#{incarnation}:{Interlocked.Increment(ref _nextHandleSeq)}";
        InMemoryBrowserBackend directBackend = new(handleId, snapshot, handleModeRequested, handleModeEffective, writeSync);
        OnBackendCreated?.Invoke(canonicalEntryKey, directBackend);
        EntryBinding directBinding = new(
            canonicalEntryKey: canonicalEntryKey,
            originalRequestedPath: requestedPath,
            entryIncarnation: incarnation,
            route: BrowserRouteKind.DirectPreparedHandle,
            effectiveRights: resolved.AdmittedRights ?? recordRights,
            admissionProfile: admissionProfile,
            aliasEvidence: !string.Equals(requestedPath, canonicalEntryKey, StringComparison.Ordinal) ? requestedPath : null,
            isSameEntryLocatorOnly: isSameEntryLocatorOnly,
            handleModeRequested: handleModeRequested,
            handleModeEffective: handleModeEffective);

        lock (_gate)
        {
            _issuedBackends.Add(directBackend);
        }

        binding = directBinding;
        backend = directBackend;
        observedExtent = (ulong)snapshot.Length;
        return true;
    }

    public async Task<BrowserNamespaceOpenResult> AcquireEntryAsync(
        string canonicalEntryKey,
        string originalRequestedPath,
        BrowserAccessRights requestedRights,
        bool createIfAbsent,
        bool exclusiveCreate,
        AcquisitionAttempt attempt,
        CancellationToken cancellation)
    {
        Interlocked.Increment(ref _acquireCallCount);

        if (OnBeforeAcquireAsync is { } hook)
        {
            await hook(canonicalEntryKey, attempt).ConfigureAwait(false);
        }

        cancellation.ThrowIfCancellationRequested();

        byte[] snapshot;
        ulong incarnation;
        bool existedBefore;
        BrowserAccessRights recordRights;
        BrowserAdmissionProfile recordAdmissionProfile;
        bool recordLocatorOnly;
        string recordModeRequested;
        string recordModeEffective;
        lock (_gate)
        {
            if (!_entries.TryGetValue(canonicalEntryKey, out MountedEntryRecord? record))
            {
                if (createIfAbsent && Mount.AllowsCreate && requestedRights == BrowserAccessRights.CreateAndReadWrite)
                {
                    ulong newIncarnation = (ulong)Interlocked.Increment(ref _nextIncarnation);
                    record = new MountedEntryRecord
                    {
                        CanonicalEntryKey = canonicalEntryKey,
                        Bytes = [],
                        Incarnation = newIncarnation,
                        Rights = BrowserAccessRights.CreateAndReadWrite,
                        AdmissionProfile = BrowserAdmissionProfile.ExclusiveBroker,
                        IsSameEntryLocatorOnly = false,
                        HandleModeRequested = "readwrite",
                        HandleModeEffective = "readwrite",
                    };
                    _entries[canonicalEntryKey] = record;
                    if (TryExtractRelativeKey(canonicalEntryKey, out string createdRelKey))
                    {
                        Mount.AdmitEntry(createdRelKey, BrowserAccessRights.CreateAndReadWrite);
                    }
                    snapshot = [];
                    incarnation = newIncarnation;
                    existedBefore = false;
                }
                else
                {
                    return new BrowserNamespaceOpenResult(
                        Succeeded: false,
                        Binding: null,
                        BackendHandle: null,
                        ExistedBefore: false,
                        NativeCauseCode: BrowserReceiptTranslator.CauseNotFound,
                        ExceptionName: "NotFoundError",
                        FailureDetail: $"Mounted browser entry '{originalRequestedPath}' (canonical '{canonicalEntryKey}') was not found.");
                }
            }
            else if (exclusiveCreate)
            {
                return new BrowserNamespaceOpenResult(
                    Succeeded: false,
                    Binding: null,
                    BackendHandle: null,
                    ExistedBefore: true,
                    NativeCauseCode: BrowserReceiptTranslator.CauseAlreadyExists,
                    ExceptionName: "InvalidModificationError",
                    FailureDetail: $"Exclusive create refused because entry '{canonicalEntryKey}' already exists (II-14 §5.1).");
            }
            else
            {
                snapshot = [.. record.Bytes];
                incarnation = record.Incarnation;
                existedBefore = true;
            }

            recordRights = record.Rights;
            recordAdmissionProfile = record.AdmissionProfile;
            recordLocatorOnly = record.IsSameEntryLocatorOnly;
            recordModeRequested = record.HandleModeRequested;
            recordModeEffective = record.HandleModeEffective;
        }

        if (requestedRights > recordRights)
        {
            return new BrowserNamespaceOpenResult(
                Succeeded: false,
                Binding: null,
                BackendHandle: null,
                ExistedBefore: existedBefore,
                NativeCauseCode: BrowserReceiptTranslator.CausePermissionDenied,
                ExceptionName: "NotAllowedError",
                FailureDetail: $"Requested rights {requestedRights} exceed mounted entry rights {recordRights} for '{canonicalEntryKey}'.");
        }

        BrowserAdmissionDecision modeCheck = BrowserAdmissionPolicy.ValidateRequestedHandleMode(
            recordModeRequested,
            recordModeEffective);
        if (!modeCheck.IsAdmitted)
        {
            return new BrowserNamespaceOpenResult(
                Succeeded: false,
                Binding: null,
                BackendHandle: null,
                ExistedBefore: existedBefore,
                NativeCauseCode: BrowserReceiptTranslator.CauseReadWriteUnsafeProhibited,
                ExceptionName: "ReadWriteUnsafeProhibited",
                FailureDetail: $"{modeCheck.RefusalReason}: {modeCheck.Detail}");
        }

        Action<byte[]>? writeSync = requestedRights != BrowserAccessRights.ReadOnly
            ? updated => SyncEntryBytesIfIncarnationMatches(canonicalEntryKey, incarnation, updated)
            : null;
        string handleId = $"broker:{canonicalEntryKey}#{incarnation}:{Interlocked.Increment(ref _nextHandleSeq)}";
        InMemoryBrowserBackend backend = new(handleId, snapshot, recordModeRequested, recordModeEffective, writeSync);
        OnBackendCreated?.Invoke(canonicalEntryKey, backend);
        EntryBinding binding = new(
            canonicalEntryKey: canonicalEntryKey,
            originalRequestedPath: originalRequestedPath,
            entryIncarnation: incarnation,
            route: BrowserRouteKind.BrokerOwnedHandle,
            effectiveRights: requestedRights,
            admissionProfile: recordAdmissionProfile,
            aliasEvidence: !string.Equals(originalRequestedPath, canonicalEntryKey, StringComparison.Ordinal) ? originalRequestedPath : null,
            isSameEntryLocatorOnly: recordLocatorOnly,
            handleModeRequested: recordModeRequested,
            handleModeEffective: recordModeEffective);

        lock (_gate)
        {
            _issuedBackends.Add(backend);
        }

        return new BrowserNamespaceOpenResult(
            Succeeded: true,
            Binding: binding,
            BackendHandle: backend,
            ExistedBefore: existedBefore);
    }

    private void SyncEntryBytesIfIncarnationMatches(string canonicalEntryKey, ulong expectedIncarnation, byte[] updatedBytes)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(canonicalEntryKey, out MountedEntryRecord? record) &&
                record.Incarnation == expectedIncarnation)
            {
                record.Bytes = updatedBytes;
            }
        }
    }
}

/// <summary>
/// Event-driven dedicated storage broker executing <c>OnBrokerWake</c> over a fixed <see cref="BrowserMailbox"/>
/// (II-14 §§4–8, F-160, F-161, T-PLAT-05, 07, 08, 09, 12, 13).
/// Never invokes CalcVBA, never blocks its event loop waiting on its own async acquisition, claims each requested
/// generation once, echoes its claimed identity (never rereads mutable request slots), and serializes effects per handle.
/// </summary>
public sealed class BrowserStorageBroker
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<uint, Lock> _perSlotLocks = new();
    private readonly List<AcquisitionAttempt> _acquisitions = [];
    private readonly List<Task> _pendingAsyncContinuations = [];
    private long _nextAcquisitionAttemptId;
    private long _nextBrokerRequestId;
    private uint _acknowledgedCancellationGeneration;
    private int _isDead;
    private int _duplicateWakesIgnored;
    private int _staleOrWrongSessionWakesIgnored;
    private int _claimedRequestsCount;

    public BrowserStorageBroker(
        BrowserMailbox mailbox,
        BrowserMount mount,
        BrokerHandleTable handleTable,
        BrowserFaultProfile faultProfile,
        IBrowserNamespaceBackend? namespaceBackend = null,
        BrowserLifecycleSupervisor? supervisor = null,
        ulong maxFormatExtent = ulong.MaxValue,
        IBrowserWorkDispatcher? workDispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(handleTable);
        ArgumentNullException.ThrowIfNull(faultProfile);

        Mailbox = mailbox;
        Mount = mount;
        HandleTable = handleTable;
        FaultProfile = faultProfile;
        NamespaceBackend = namespaceBackend;
        Supervisor = supervisor;
        MaxFormatExtent = maxFormatExtent;
        WorkDispatcher = workDispatcher ?? InlineBrowserWorkDispatcher.Instance;
    }

    public BrowserMailbox Mailbox { get; }

    public BrowserMount Mount { get; }

    public BrokerHandleTable HandleTable { get; }

    public BrowserFaultProfile FaultProfile { get; }

    public IBrowserNamespaceBackend? NamespaceBackend { get; }

    public BrowserLifecycleSupervisor? Supervisor { get; }

    public ulong MaxFormatExtent { get; }

    /// <summary>Controlled fault-injection cut point for WASM-BROKER-LOSS / T-PLAT-13 tests.</summary>
    public BrokerKillCut KillCut { get; set; } = BrokerKillCut.None;

    /// <summary>Optional hook invoked right after claiming Requested -> Accepted (useful for race / cancellation tests).</summary>
    public Action<BrowserMailboxRequestFields>? OnAfterClaimForTest { get; set; }

    /// <summary>Optional hook invoked right before publishing Done (useful for Failure-races-Done tests; T-PLAT-09).</summary>
    public Action<BrowserMailboxRequestFields>? OnBeforePublishDoneForTest { get; set; }

    public bool IsKilled => Volatile.Read(ref _isDead) != 0;

    public int DuplicateWakesIgnored => Volatile.Read(ref _duplicateWakesIgnored);

    public int StaleOrWrongSessionWakesIgnored => Volatile.Read(ref _staleOrWrongSessionWakesIgnored);

    public int ClaimedRequestsCount => Volatile.Read(ref _claimedRequestsCount);

    public IReadOnlyList<AcquisitionAttempt> RecordedAcquisitions
    {
        get
        {
            lock (_gate)
            {
                return [.. _acquisitions];
            }
        }
    }

    /// <summary>Advance the broker's acknowledged cancellation baseline when a new outer admitted call starts (II-14 §8).</summary>
    public void AcknowledgeCancellationBaseline(uint cancellationGeneration) =>
        Volatile.Write(ref _acknowledgedCancellationGeneration, cancellationGeneration);

    /// <summary>Simulate abrupt worker kill (browser-level kill with or without error event; T-PLAT-13).</summary>
    public void KillBroker() => Interlocked.Exchange(ref _isDead, 1);

    /// <summary>Wait for any in-flight asynchronous broker continuations (used during controlled Close drain).</summary>
    public void DrainAsyncContinuations(TimeSpan timeout)
    {
        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pendingAsyncContinuations.Where(static t => !t.IsCompleted)];
        }
        if (pending.Length > 0)
        {
            Task.WaitAll(pending, timeout);
        }
    }

    /// <summary>
    /// Deterministic <c>WASM-CALLER-LOSS</c> (<c>T-PLAT-12</c>, <c>II-14 §8</c>) reclamation:
    /// after the lifecycle supervisor has declared cohort failure (quarantining the mailbox and marking in-flight
    /// attempts <see cref="RequestOwnershipState.Residual"/>/<see cref="RequestOwnershipState.AbandonedSession"/>),
    /// drains in-flight asynchronous acquisition continuations (so late handles are captured and closed cleanly) and
    /// retires/closes every orphaned <see cref="BrokerHandleTable"/> handle belonging to this dead caller cohort
    /// without recycling the quarantined mailbox or wedging sibling cohorts.
    /// </summary>
    public BrowserCallerLossReclamationReport ReclaimOrphanedHandlesAfterCallerLoss(TimeSpan? drainTimeout = null)
    {
        TimeSpan effectiveTimeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        bool drainCompleted = true;
        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pendingAsyncContinuations.Where(static t => !t.IsCompleted)];
        }
        if (pending.Length > 0)
        {
            try
            {
                drainCompleted = Task.WaitAll(pending, effectiveTimeout);
            }
            catch
            {
                // Individual continuation exceptions are already captured on their AcquisitionAttempt.
            }
        }

        return ReclaimOrphanedHandlesCore(drainCompleted);
    }

    /// <summary>
    /// Exact <c>OnBrokerWake(mailbox, announced_generation)</c> dispatch (II-14 §6).
    /// Duplicate wake hints for the same generation never execute twice; stale wakes are ignored;
    /// failed/failure-requested sessions retain state without mutating the mailbox.
    /// </summary>
    public bool OnBrokerWake(BrowserMailbox mailbox, uint announcedSessionGeneration, uint announcedRequestGeneration)
    {
        ArgumentNullException.ThrowIfNull(mailbox);

        if (IsKilled || KillCut == BrokerKillCut.NoErrorEventKill)
        {
            KillBroker();
            return false;
        }

        if (!ReferenceEquals(mailbox, Mailbox) ||
            mailbox.MailboxIncarnationId != Mailbox.MailboxIncarnationId ||
            announcedSessionGeneration != Mailbox.SessionGeneration)
        {
            Interlocked.Increment(ref _staleOrWrongSessionWakesIgnored);
            return false;
        }

        if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed ||
            Mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None)
        {
            return false;
        }

        if (KillCut == BrokerKillCut.BeforeClaim)
        {
            KillBroker();
            return false;
        }

        if (!Mailbox.TryBrokerClaimRequested(announcedSessionGeneration, announcedRequestGeneration, out BrowserMailboxRequestFields claimed))
        {
            Interlocked.Increment(ref _duplicateWakesIgnored);
            return false;
        }

        Interlocked.Increment(ref _claimedRequestsCount);
        OnAfterClaimForTest?.Invoke(claimed);

        if (KillCut == BrokerKillCut.AfterClaimBeforePrimitive)
        {
            KillBroker();
            return false;
        }

        // Validate protocol version, reserved context, and operation before any file effect (T-PLAT-07).
        if (claimed.ProtocolVersion != BrowserMailbox.CurrentProtocolVersion || claimed.ReservedContext != 0)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseAdapterViolation);
            return true;
        }

        if (claimed.Operation == BrowserMailboxOp.AcquireHandle)
        {
            StartAsyncAcquisition(claimed);
            return true;
        }

        // Check atomic cancellation before starting a synchronous file effect (II-14 §8, WASM-CANCEL).
        // Cleanup CloseHandle is exempt so a prior call's cancellation never blocks releasing handles (WASM-CLOSE).
        if (claimed.Operation != BrowserMailboxOp.CloseHandle &&
            Mailbox.LoadCancellationGeneration() > Volatile.Read(ref _acknowledgedCancellationGeneration))
        {
            PublishPreSubmissionCancelled(claimed);
            return true;
        }

        ExecuteSynchronousOperation(claimed);
        return true;
    }

    private void StartAsyncAcquisition(BrowserMailboxRequestFields claimed)
    {
        // Acquisition requests must carry the absent input-handle sentinel (0, 0); acquired handle returns in bytes 120–127 (F-161, T-PLAT-07).
        if (claimed.HandleSlot != 0 || claimed.HandleGeneration != 0)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseAdapterViolation);
            return;
        }
        if (claimed.PayloadDescriptor == 0 || claimed.PayloadDescriptor > (uint)Mailbox.ArenaCapacity)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        string requestedPath = Encoding.UTF8.GetString(Mailbox.ReadArenaPayload((int)claimed.PayloadDescriptor));
        bool createIfAbsent = (claimed.Flags & BrowserMailboxRequestOptions.CreateIfAbsent) != 0;
        bool exclusiveCreate = (claimed.Flags & BrowserMailboxRequestOptions.ExclusiveCreate) != 0;
        BrowserAccessRights requestedRights = (claimed.Flags & BrowserMailboxRequestOptions.ReadOnly) != 0
            ? BrowserAccessRights.ReadOnly
            : (createIfAbsent ? BrowserAccessRights.CreateAndReadWrite : BrowserAccessRights.ReadWrite);

        BrowserPathResolutionResult resolution = Mount.ResolvePath(requestedPath, forCreate: createIfAbsent);
        if (!resolution.IsAdmitted || resolution.CanonicalEntryKey is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }
        if (requestedRights > resolution.AdmittedRights)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }
        if (NamespaceBackend is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseBackendException);
            return;
        }

        ulong attemptId = (ulong)Interlocked.Increment(ref _nextAcquisitionAttemptId);
        if (!HandleTable.TryReserveSlot(attemptId, out BrokerHandleReservation? reservation, out _) || reservation is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseQuotaExceeded);
            return;
        }

        AcquisitionAttempt attempt = new(attemptId, requestedPath, requestedRights, createIfAbsent, reservation);
        // Register the continuation completion token BEFORE invoking WorkDispatcher.DispatchAsync so that
        // InlineBrowserWorkDispatcher (which runs synchronously into NamespaceBackend.AcquireEntryAsync before
        // returning an incomplete Task) never leaves a race window where ReclaimOrphanedHandlesAfterCallerLoss
        // snapshots zero pending continuations while an acquisition is already suspended mid-flight (II-14 §8, T-PLAT-12).
        TaskCompletionSource continuationCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _acquisitions.Add(attempt);
            _pendingAsyncContinuations.RemoveAll(static t => t.IsCompleted);
            _pendingAsyncContinuations.Add(continuationCompletion.Task);
        }

        uint cancelGenAtStart = Mailbox.LoadCancellationGeneration();
        bool alreadyCancelledBeforeStart = cancelGenAtStart > Volatile.Read(ref _acknowledgedCancellationGeneration);

        // Start exactly one owned async continuation through WorkDispatcher (single-thread-safe inline by default; II-14 §§4, 6; T-PLAT-05).
        Task? continuation;
        try
        {
            continuation = WorkDispatcher.DispatchAsync(async () =>
            {
                try
                {
                    attempt.BeginLookup();

                    // Check cancellation BEFORE issuing getFileHandle(create=true) so pre-call cancellation preserves KnownAbsent (II-14 §5).
                    if (alreadyCancelledBeforeStart || Mailbox.LoadCancellationGeneration() != cancelGenAtStart)
                    {
                        attempt.RequestCancel("Cancelled before async backend acquisition.");
                        HandleTable.ReleaseReservation(reservation);
                        PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Cancelled, 0, BrokerHandle.Absent);
                        return;
                    }

                    if (createIfAbsent)
                    {
                        attempt.RecordCreationRequested();
                    }

                    BrowserNamespaceOpenResult openResult = await NamespaceBackend.AcquireEntryAsync(
                        resolution.CanonicalEntryKey,
                        requestedPath,
                        requestedRights,
                        createIfAbsent,
                        exclusiveCreate,
                        attempt,
                        CancellationToken.None);

                    // Re-check session failure and cancellation after await (II-14 §§5, 6).
                    bool cancelledAfterAwait = Mailbox.LoadCancellationGeneration() != cancelGenAtStart;
                    bool sessionFailed = Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed ||
                                         Mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None;

                    if (!openResult.Succeeded || openResult.Binding is null || openResult.BackendHandle is null)
                    {
                        attempt.MarkFailed(openResult.FailureDetail ?? "Backend acquisition failed.");
                        HandleTable.ReleaseReservation(reservation);
                        if (!sessionFailed)
                        {
                            PublishAcquisitionOutcome(
                                claimed,
                                attempt,
                                cancelledAfterAwait ? BrowserMailboxTerminalStatus.Cancelled : BrowserMailboxTerminalStatus.Failed,
                                openResult.NativeCauseCode ?? BrowserReceiptTranslator.MapExceptionCause(openResult.ExceptionName),
                                BrokerHandle.Absent);
                        }
                        return;
                    }

                    attempt.RecordEntryObserved(openResult.Binding, openResult.ExistedBefore);

                    if (cancelledAfterAwait || sessionFailed)
                    {
                        // Late acquired handle MUST still be owned and explicitly closed before settling (II-14 §5, WASM-OPEN).
                        attempt.RequestCancel(sessionFailed ? "Session failed during async acquisition." : "Cancelled while async acquisition was in flight.");
                        BrokerHandle tempToken = new(HandleTable.SessionNonce, reservation.Slot, 0);
                        attempt.RecordHandleAcquired(tempToken);
                        attempt.SettleCleanup(() => openResult.BackendHandle.Close(), "Closed late acquired backend handle after cancellation/failure.");
                        HandleTable.ReleaseReservation(reservation);

                        if (!sessionFailed)
                        {
                            PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Cancelled, 0, BrokerHandle.Absent);
                        }
                        return;
                    }

                    // Bind into pre-reserved slot; if anything fails unexpectedly, close backend handle so it never leaks (II-14 §5).
                    BrokerHandle acquiredHandle;
                    try
                    {
                        acquiredHandle = HandleTable.BindReservedSlot(reservation, openResult.Binding, openResult.BackendHandle);
                    }
                    catch
                    {
                        attempt.MarkFailed("Handle table insertion failed unexpectedly.", cleanupOwed: true);
                        attempt.SettleCleanup(() => openResult.BackendHandle.Close(), "Closed backend handle after table insertion failure.");
                        HandleTable.ReleaseReservation(reservation);
                        PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Failed, BrowserReceiptTranslator.CauseBackendException, BrokerHandle.Absent);
                        return;
                    }

                    attempt.RecordHandleAcquired(acquiredHandle);
                    bool published = PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Complete, 0, acquiredHandle);
                    if (published)
                    {
                        attempt.MarkPublished();
                    }
                    else
                    {
                        // Publication failed or session died before Done: retire handle under per-slot lock and close only if we retired it (II-14 §5).
                        Lock slotLock = _perSlotLocks.GetOrAdd(acquiredHandle.Slot, static _ => new Lock());
                        bool retiredHere;
                        lock (slotLock)
                        {
                            retiredHere = HandleTable.TryRetireHandle(acquiredHandle, out _);
                        }
                        attempt.MarkFailed("Session failed or broker stopped before acquisition publication.", cleanupOwed: true);
                        attempt.SettleCleanup(
                            retiredHere ? () => openResult.BackendHandle.Close() : null,
                            retiredHere
                                ? "Closed acquired backend handle after failed publication."
                                : "Handle already retired and closed by caller-loss reclamation.");
                    }
                }
                catch (Exception ex)
                {
                    attempt.MarkFailed($"Async acquisition threw {ex.GetType().Name}: {ex.Message}");
                    HandleTable.ReleaseReservation(reservation);
                    if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Live)
                    {
                        PublishAcquisitionOutcome(claimed, attempt, BrowserMailboxTerminalStatus.Failed, BrowserReceiptTranslator.CauseBackendException, BrokerHandle.Absent);
                    }
                }
                finally
                {
                    continuationCompletion.TrySetResult();
                }
            });
        }
        catch
        {
            continuationCompletion.TrySetResult();
            lock (_gate)
            {
                _pendingAsyncContinuations.RemoveAll(static t => t.IsCompleted);
            }
            throw;
        }

        if (continuation is null || continuation.IsCompleted)
        {
            continuationCompletion.TrySetResult();
            lock (_gate)
            {
                _pendingAsyncContinuations.RemoveAll(static t => t.IsCompleted);
            }
        }
        else
        {
            // Safety net in case a custom IBrowserWorkDispatcher completes/cancels the returned Task without invoking the lambda.
            _ = continuation.ContinueWith(
                static (_, state) => ((TaskCompletionSource)state!).TrySetResult(),
                continuationCompletion,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private bool PublishAcquisitionOutcome(
        BrowserMailboxRequestFields claimed,
        AcquisitionAttempt attempt,
        BrowserMailboxTerminalStatus status,
        int nativeCause,
        BrokerHandle acquiredHandle)
    {
        if (IsKilled)
        {
            return false;
        }
        OnBeforePublishDoneForTest?.Invoke(claimed);

        if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
        {
            // Session failed before publication: retain attempt evidence, do not corrupt or overwrite mailbox.
            return false;
        }

        // Echo absent input handle (0,0) at bytes 72–79; return acquired handle (slot, gen) at bytes 120–127 (F-161).
        BrowserMailboxResponseIndicators flags = status == BrowserMailboxTerminalStatus.Complete && !acquiredHandle.IsAbsent
            ? BrowserMailboxResponseIndicators.ResultIsAcquiredHandle
            : BrowserMailboxResponseIndicators.None;

        ulong packedResult = flags != BrowserMailboxResponseIndicators.None
            ? BrowserMailbox.PackHandlePair(acquiredHandle.Slot, acquiredHandle.Generation)
            : 0UL;

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: status,
            NativeCauseCode: nativeCause,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: flags,
            PossibleEffect: null,
            OperationResultOrHandlePacked: packedResult);

        _ = attempt;
        return Mailbox.TryBrokerPublishDone(in response, ReadOnlySpan<byte>.Empty);
    }

    private void ExecuteSynchronousOperation(BrowserMailboxRequestFields claimed)
    {
        BrokerHandle requestedHandle = new(HandleTable.SessionNonce, claimed.HandleSlot, claimed.HandleGeneration);
        if (!HandleTable.TryAcquireReference(requestedHandle, out BrokerHandleEntry? entry) || entry is null)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseSessionRevoked);
            return;
        }

        Lock slotLock = _perSlotLocks.GetOrAdd(claimed.HandleSlot, static _ => new Lock());
        try
        {
            // Serialize overlapping effects on each retained handle (II-14 §6).
            lock (slotLock)
            {
                switch (claimed.Operation)
                {
                    case BrowserMailboxOp.Read:
                        ExecuteRead(claimed, entry);
                        break;
                    case BrowserMailboxOp.Write:
                        ExecuteWrite(claimed, entry);
                        break;
                    case BrowserMailboxOp.Flush:
                        ExecuteFlush(claimed, entry);
                        break;
                    case BrowserMailboxOp.GetExtent:
                        ExecuteGetExtent(claimed, entry);
                        break;
                    case BrowserMailboxOp.Truncate:
                        ExecuteTruncate(claimed, entry);
                        break;
                    case BrowserMailboxOp.CloseHandle:
                        ExecuteCloseHandle(claimed, entry);
                        break;
                    default:
                        PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseAdapterViolation);
                        break;
                }
            }
        }
        finally
        {
            HandleTable.ReleaseReference(entry);
        }
    }

    private void ExecuteRead(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        if (claimed.RequestedByteCount > (uint)Mailbox.ArenaCapacity)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(claimed.FileOffset, claimed.RequestedByteCount, MaxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        byte[] readBuffer = claimed.RequestedByteCount > 0 ? new byte[claimed.RequestedByteCount] : [];
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Read(claimed.FileOffset, readBuffer);
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        ulong reqId = (ulong)Interlocked.Increment(ref _nextBrokerRequestId);
        TransferReceipt receipt = BrowserReceiptTranslator.TranslateRead(
            entry.Binding.EntryIncarnation,
            reqId,
            claimed.RequestGeneration,
            rangeCheck.Range,
            raw);

        PublishTransferDone(claimed, receipt, readBuffer.AsSpan(0, (int)receipt.ProvenPrefixBytes));
    }

    private void ExecuteWrite(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        if (entry.Binding.EffectiveRights == BrowserAccessRights.ReadOnly)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }
        if (claimed.RequestedByteCount > (uint)Mailbox.ArenaCapacity || claimed.PayloadDescriptor != claimed.RequestedByteCount)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(claimed.FileOffset, claimed.RequestedByteCount, MaxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        // Copy write payload from mailbox arena while holding exclusive Accepted ownership.
        byte[] writePayload = Mailbox.ReadArenaPayload((int)claimed.RequestedByteCount).ToArray();
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Write(claimed.FileOffset, writePayload);
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        ulong reqId = (ulong)Interlocked.Increment(ref _nextBrokerRequestId);
        TransferReceipt receipt = BrowserReceiptTranslator.TranslateWrite(
            entry.Binding.EntryIncarnation,
            reqId,
            claimed.RequestGeneration,
            rangeCheck.Range,
            raw,
            FaultProfile);

        PublishTransferDone(claimed, receipt, ReadOnlySpan<byte>.Empty);
    }

    private void ExecuteFlush(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Flush();
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        BrowserOperationReceipt opReceipt = BrowserReceiptTranslator.TranslateFlush(raw);
        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: opReceipt.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: opReceipt.NativeError ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: opReceipt.ObservedExtentAfter.HasValue ? BrowserMailboxResponseIndicators.ResultIsExtent : BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: opReceipt.ObservedExtentAfter ?? 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void ExecuteGetExtent(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.GetSize();
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: raw.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: raw.NativeCauseCode ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: raw.Succeeded ? BrowserMailboxResponseIndicators.ResultIsExtent : BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: raw.ObservedExtent ?? 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void ExecuteTruncate(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        if (entry.Binding.EffectiveRights == BrowserAccessRights.ReadOnly)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CausePermissionDenied);
            return;
        }

        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(claimed.FileOffset, 0, MaxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            PublishPreSubmissionRejection(claimed, BrowserReceiptTranslator.CauseRangeOverflow);
            return;
        }

        ulong? extentBefore = null;
        try
        {
            BrowserPrimitiveResult sizeBefore = entry.Backend.GetSize();
            if (sizeBefore.Succeeded && sizeBefore.ObservedExtent.HasValue)
            {
                extentBefore = sizeBefore.ObservedExtent.Value;
            }
        }
        catch
        {
            extentBefore = null;
        }

        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Truncate(claimed.FileOffset);
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        if (KillCut == BrokerKillCut.AfterPrimitiveBeforePublishDone)
        {
            KillBroker();
            return;
        }

        ulong? observedAfter = null;
        try
        {
            BrowserPrimitiveResult sizeAfter = entry.Backend.GetSize();
            if (sizeAfter.Succeeded && sizeAfter.ObservedExtent.HasValue)
            {
                observedAfter = sizeAfter.ObservedExtent.Value;
            }
        }
        catch
        {
            observedAfter = null;
        }

        BrowserOperationReceipt opReceipt = BrowserReceiptTranslator.TranslateTruncate(extentBefore, claimed.FileOffset, raw, observedAfter);
        BrowserMailboxResponseIndicators flags = BrowserMailboxResponseIndicators.None;
        if (opReceipt.PossibleEffect is not null)
        {
            flags |= BrowserMailboxResponseIndicators.HasPossibleEffect;
        }
        if (opReceipt.ObservedExtentAfter.HasValue)
        {
            flags |= BrowserMailboxResponseIndicators.ResultIsExtent;
        }

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: opReceipt.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: opReceipt.NativeError ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: flags,
            PossibleEffect: opReceipt.PossibleEffect,
            OperationResultOrHandlePacked: opReceipt.ObservedExtentAfter ?? 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void ExecuteCloseHandle(BrowserMailboxRequestFields claimed, BrokerHandleEntry entry)
    {
        BrowserPrimitiveResult raw;
        try
        {
            raw = entry.Backend.Close();
        }
        catch (Exception ex)
        {
            raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
        }

        HandleTable.TryRetireHandle(entry.Handle, out _);

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: raw.Succeeded ? BrowserMailboxTerminalStatus.Complete : BrowserMailboxTerminalStatus.Failed,
            NativeCauseCode: raw.NativeCauseCode ?? 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void PublishTransferDone(BrowserMailboxRequestFields claimed, TransferReceipt receipt, ReadOnlySpan<byte> readPayload)
    {
        BrowserMailboxResponseIndicators flags = BrowserMailboxResponseIndicators.None;
        if (receipt.BackendReportedCount.HasValue)
        {
            flags |= BrowserMailboxResponseIndicators.HasRawCount;
        }
        if (receipt.ProvenPrefixBytes > 0 || receipt.Status == TransferStatus.Complete)
        {
            flags |= BrowserMailboxResponseIndicators.HasProvedPrefix;
        }
        if (receipt.PossibleEffect.HasValue)
        {
            flags |= BrowserMailboxResponseIndicators.HasPossibleEffect;
        }

        BrowserMailboxTerminalStatus terminal = receipt.Status switch
        {
            TransferStatus.Complete => BrowserMailboxTerminalStatus.Complete,
            TransferStatus.EndOfFile => BrowserMailboxTerminalStatus.EndOfFile,
            TransferStatus.Cancelled => BrowserMailboxTerminalStatus.Cancelled,
            _ => BrowserMailboxTerminalStatus.Failed,
        };

        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: terminal,
            NativeCauseCode: receipt.NativeError ?? 0,
            RawBackendByteCount: receipt.BackendReportedCount ?? 0UL,
            ProvedPrefixBytes: checked((uint)receipt.ProvenPrefixBytes),
            ResponseFlags: flags,
            PossibleEffect: receipt.PossibleEffect,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, readPayload, receipt);
    }

    private void PublishResponseIfLive(
        BrowserMailboxRequestFields claimed,
        in BrowserMailboxResponseFields response,
        ReadOnlySpan<byte> readPayload,
        TransferReceipt? lateReceipt)
    {
        OnBeforePublishDoneForTest?.Invoke(claimed);

        if (Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
        {
            // Session already failed: settle residual ownership ONLY (never overwrite mailbox or reopen host result gate; II-14 §§6, 8).
            if (lateReceipt is not null)
            {
                Supervisor?.TryRecordLateReceiptForResidualCleanup(
                    Mailbox.MailboxIncarnationId,
                    claimed.SessionGeneration,
                    claimed.RequestGeneration,
                    new BrokerHandle(HandleTable.SessionNonce, claimed.HandleSlot, claimed.HandleGeneration),
                    lateReceipt);
            }
            return;
        }

        Mailbox.TryBrokerPublishDone(in response, readPayload);
        if (KillCut == BrokerKillCut.AfterPublishDone)
        {
            KillBroker();
        }
    }

    private void PublishPreSubmissionCancelled(BrowserMailboxRequestFields claimed)
    {
        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: BrowserMailboxTerminalStatus.Cancelled,
            NativeCauseCode: 0,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    private void PublishPreSubmissionRejection(BrowserMailboxRequestFields claimed, int causeCode)
    {
        BrowserMailboxResponseFields response = new(
            EchoedRequestGeneration: claimed.RequestGeneration,
            EchoedSessionGeneration: claimed.SessionGeneration,
            EchoedHandleSlot: claimed.HandleSlot,
            EchoedHandleGeneration: claimed.HandleGeneration,
            TerminalStatus: BrowserMailboxTerminalStatus.PreSubmissionRejected,
            NativeCauseCode: causeCode,
            RawBackendByteCount: 0,
            ProvedPrefixBytes: 0,
            ResponseFlags: BrowserMailboxResponseIndicators.None,
            PossibleEffect: null,
            OperationResultOrHandlePacked: 0UL);

        PublishResponseIfLive(claimed, in response, ReadOnlySpan<byte>.Empty, lateReceipt: null);
    }

    /// <summary>Execution dispatcher for async broker continuations (defaults to <see cref="InlineBrowserWorkDispatcher.Instance"/>).</summary>
    public IBrowserWorkDispatcher WorkDispatcher { get; }

    /// <summary>Single-thread-safe async drain for any in-flight asynchronous broker continuations (II-14 §8).</summary>
    public async Task DrainAsyncContinuationsAsync(CancellationToken cancellation = default)
    {
        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pendingAsyncContinuations.Where(static t => !t.IsCompleted)];
        }
        if (pending.Length > 0)
        {
            await Task.WhenAll(pending).WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Single-thread-safe async variant of <see cref="ReclaimOrphanedHandlesAfterCallerLoss"/> that awaits
    /// pending continuations cooperatively without blocking (<c>WASM-CALLER-LOSS</c>, <c>T-PLAT-12</c>).
    /// </summary>
    public async Task<BrowserCallerLossReclamationReport> ReclaimOrphanedHandlesAfterCallerLossAsync(CancellationToken cancellation = default)
    {
        bool drainCompleted = true;
        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pendingAsyncContinuations.Where(static t => !t.IsCompleted)];
        }
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                drainCompleted = false;
            }
            catch
            {
                // Individual continuation exceptions are already captured on their AcquisitionAttempt.
            }
        }

        return ReclaimOrphanedHandlesCore(drainCompleted);
    }

    private BrowserCallerLossReclamationReport ReclaimOrphanedHandlesCore(bool drainCompleted)
    {
        List<BrokerHandle> reclaimed = [];
        List<string> cleanupErrors = [];
        IReadOnlyList<BrokerHandleEntry> liveEntries = HandleTable.SnapshotLiveEntries();
        foreach (BrokerHandleEntry entry in liveEntries)
        {
            Lock slotLock = _perSlotLocks.GetOrAdd(entry.Handle.Slot, static _ => new Lock());
            lock (slotLock)
            {
                if (!HandleTable.TryRetireHandle(entry.Handle, out BrokerHandleEntry? retired) || retired is null)
                {
                    continue;
                }

                try
                {
                    BrowserPrimitiveResult closeRes = retired.Backend.Close();
                    if (!closeRes.Succeeded)
                    {
                        cleanupErrors.Add($"Close({retired.Handle}) failed: {closeRes.Detail ?? closeRes.ExceptionName}");
                    }
                }
                catch (Exception ex)
                {
                    cleanupErrors.Add($"Close({retired.Handle}) threw {ex.GetType().Name}: {ex.Message}");
                }

                reclaimed.Add(retired.Handle);
            }
        }

        int lateSettled = 0;
        lock (_gate)
        {
            foreach (AcquisitionAttempt attempt in _acquisitions)
            {
                if (attempt.LateHandleCaptured && attempt.CleanupCompleted)
                {
                    lateSettled++;
                }
            }
        }

        IReadOnlyList<ResidualAttemptRecord> retainedResidual = Supervisor is not null
            ? Supervisor.RetainedAttempts
                .Where(static a => a.OwnershipState is RequestOwnershipState.Residual or RequestOwnershipState.AbandonedSession or RequestOwnershipState.FailedCall)
                .ToArray()
            : [];

        return new BrowserCallerLossReclamationReport
        {
            ReclaimedHandlesCount = reclaimed.Count,
            LateAcquisitionsSettledCount = lateSettled,
            RemainingActiveHandles = HandleTable.ActiveCount,
            RemainingReservedSlots = HandleTable.ReservedCount,
            MailboxQuarantined = Mailbox.IsRetired || Mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed,
            DrainCompletedWithinTimeout = drainCompleted,
            ReclaimedHandles = reclaimed,
            CleanupErrors = cleanupErrors,
            RetainedResidualAttempts = retainedResidual,
        };
    }
}

/// <summary>Outcome classification of one caller-side mailbox transaction (II-14 §§6, 8; F-163).</summary>
public enum BrowserTransferOutcomeKind
{
    Completed,
    PreSubmissionRejected,
    MailboxRetiredOrExhausted,
    AbandonedSession,
    FailedCall,
}

/// <summary>Result of one caller-side mailbox request via <see cref="BrowserMailboxTransferClient"/>.</summary>
public sealed record BrowserTransferResult
{
    public required BrowserTransferOutcomeKind OutcomeKind { get; init; }

    public BrowserMailboxResponseFields? Response { get; init; }

    public TransferReceipt? TransferReceipt { get; init; }

    public BrokerHandle? AcquiredHandle { get; init; }

    public ulong? ResultExtent { get; init; }

    public ResidualAttemptRecord? Attempt { get; init; }

    public SupervisorFailureRecord? FailureRecord { get; init; }

    public string? Detail { get; init; }
}

/// <summary>
/// Caller-side <c>BrowserTransfer</c> implementation over a fixed <see cref="BrowserMailbox"/> (II-14 §6, F-161, F-162, F-163).
/// Enforces:
/// <list type="bullet">
/// <item>Failure / failure_request priority over Done at every check and before adopting a receipt or frame.</item>
/// <item>Stale/mismatched Done echoes request Protocol failure, never clear Done to Idle, and publish no frame.</item>
/// <item>Failed wake send requests Transport failure while retaining publication.</item>
/// <item>Generation exhaustion permanently retires the mailbox without wraparound.</item>
/// <item>Oversized requests split cleanly before publication without reordering.</item>
/// </list>
/// </summary>
public sealed class BrowserMailboxTransferClient
{
    private readonly BrowserMailbox _mailbox;
    private readonly BrowserLifecycleSupervisor _supervisor;
    private readonly Func<uint, uint, bool> _sendWakeHint;
    private readonly Action? _onWaitLoopTick;
    private readonly bool _autoPollSupervisorInCaller;
    private long _nextRequestId;

    public BrowserMailboxTransferClient(
        BrowserMailbox mailbox,
        BrowserLifecycleSupervisor supervisor,
        Func<uint, uint, bool> sendWakeHint,
        Action? onWaitLoopTick = null,
        bool autoPollSupervisorInCaller = true)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(sendWakeHint);

        _mailbox = mailbox;
        _supervisor = supervisor;
        _sendWakeHint = sendWakeHint;
        _onWaitLoopTick = onWaitLoopTick;
        _autoPollSupervisorInCaller = autoPollSupervisorInCaller;
    }

    /// <summary>Optional hook invoked right after copying a valid read payload into an unpublished buffer, before the final failure recheck (T-PLAT-09).</summary>
    public Action? OnBeforeFinalAdoptCheckForTest { get; set; }

    /// <summary>Execute one single-arena-bounded mailbox request following the exact II-14 §6 predicate loop.</summary>
    public BrowserTransferResult ExecuteSingleRequest(
        BrowserMailboxOp operation,
        BrokerHandle inputHandle,
        ulong fileIncarnation,
        string canonicalEntryKey,
        ulong fileOffset,
        uint requestedByteCount,
        ReadOnlySpan<byte> writeOrPathPayload,
        Span<byte> readDestination,
        BrowserMailboxRequestOptions flags = BrowserMailboxRequestOptions.None,
        CancellationToken cancellation = default)
    {
        if (_mailbox.IsRetired || _mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
        {
            return new BrowserTransferResult
            {
                OutcomeKind = _supervisor.FailureRecord?.SelectedExit == BrowserFailureExitKind.ReturnError
                    ? BrowserTransferOutcomeKind.FailedCall
                    : BrowserTransferOutcomeKind.MailboxRetiredOrExhausted,
                FailureRecord = _supervisor.FailureRecord,
                Detail = "Mailbox is retired or session already failed; a fresh session requires a fresh mailbox (II-14 §§6, 8).",
            };
        }

        if (!_mailbox.TryAllocateNextRequestGeneration(out uint reqGen))
        {
            return new BrowserTransferResult
            {
                OutcomeKind = BrowserTransferOutcomeKind.MailboxRetiredOrExhausted,
                Detail = "Request generation exhausted; mailbox permanently retired without wraparound (II-14 §6, T-PLAT-08).",
            };
        }

        uint expectedSessGen = _mailbox.SessionGeneration;
        ulong attemptedEnd = fileOffset <= ulong.MaxValue - requestedByteCount ? fileOffset + requestedByteCount : ulong.MaxValue;
        ByteRange attemptedRange = new(fileOffset, attemptedEnd);
        ResidualAttemptRecord attempt = _supervisor.RegisterAttemptBeforePublication(
            reqGen,
            inputHandle,
            fileIncarnation,
            canonicalEntryKey,
            operation,
            attemptedRange);

        BrowserMailboxRequestFields request = new(
            RequestGeneration: reqGen,
            SessionGeneration: expectedSessGen,
            HandleSlot: inputHandle.Slot,
            HandleGeneration: inputHandle.Generation,
            Operation: operation,
            Flags: flags,
            FileOffset: fileOffset,
            RequestedByteCount: requestedByteCount,
            PayloadDescriptor: (uint)writeOrPathPayload.Length,
            ProtocolVersion: _mailbox.ProtocolVersion,
            ReservedContext: 0);

        if (!_mailbox.TryPublishRequest(in request, writeOrPathPayload))
        {
            if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed || _mailbox.IsRetired)
            {
                return new BrowserTransferResult
                {
                    OutcomeKind = _supervisor.FailureRecord?.SelectedExit == BrowserFailureExitKind.ReturnError
                        ? BrowserTransferOutcomeKind.FailedCall
                        : BrowserTransferOutcomeKind.MailboxRetiredOrExhausted,
                    Attempt = attempt,
                    FailureRecord = _supervisor.FailureRecord,
                    Detail = "Mailbox retired or failed before Requested publication (attempt stayed Idle).",
                };
            }

            return new BrowserTransferResult
            {
                OutcomeKind = BrowserTransferOutcomeKind.PreSubmissionRejected,
                Attempt = attempt,
                Detail = "Mailbox slot was not Idle; request was not published (II-14 §6).",
            };
        }

        attempt.TransitionTo(RequestOwnershipState.Requested);

        bool cancellationPublishedForThisRequest = false;
        if (cancellation.IsCancellationRequested)
        {
            cancellationPublishedForThisRequest = true;
            _mailbox.IncrementCancellationGeneration();
        }

        // Send wake hint carrying only session and request generation; failed wake requests Transport failure (II-14 §6).
        bool wakeSent;
        try
        {
            wakeSent = _sendWakeHint(expectedSessGen, reqGen);
        }
        catch
        {
            wakeSent = false;
        }

        if (!wakeSent)
        {
            _mailbox.TryRequestFailure(BrowserFailureRequestReason.Transport);
        }

        TimeSpan waitInterval = _supervisor.FaultProfile.WaitObservationInterval;

        // Exact BrowserTransfer predicate loop (II-14 §6).
        while (true)
        {
            // 1. Failure has priority over Done at EVERY observation.
            if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
            {
                return ResolveHostFailure(attempt, "Observed sticky Failed cell before receipt adoption.");
            }

            // 2. If any failure request is pending, wait for supervisor's decision; retain every owner; no normal continuation.
            if (_mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None)
            {
                if (_autoPollSupervisorInCaller)
                {
                    _supervisor.PollControlState();
                }
                if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
                {
                    return ResolveHostFailure(attempt, "Supervisor declared failure for pending FailureRequest.");
                }
                _onWaitLoopTick?.Invoke();
                _mailbox.WaitForSessionFailureDecision(waitInterval);
                continue;
            }

            BrowserMailboxState state = _mailbox.LoadState();
            if (state == BrowserMailboxState.Accepted && attempt.OwnershipState == RequestOwnershipState.Requested)
            {
                attempt.TransitionTo(RequestOwnershipState.Accepted);
            }

            if (state == BrowserMailboxState.Done)
            {
                attempt.TransitionTo(RequestOwnershipState.Done);
                BrowserMailboxResponseFields response = _mailbox.ReadResponseFields();

                // Validate echoes and bounds BEFORE copying any payload or adopting any receipt (F-162, T-PLAT-07, T-PLAT-08).
                if (!IsValidResponse(in response, expectedSessGen, reqGen, inputHandle, operation, requestedByteCount, readDestination.Length))
                {
                    _mailbox.TryRequestFailure(BrowserFailureRequestReason.Protocol);
                    attempt.TransitionTo(RequestOwnershipState.Residual);
                    attempt.RecordRejectedReceipt(
                        $"Mismatched/invalid Done response (echoSess={response.EchoedSessionGeneration}, echoReq={response.EchoedRequestGeneration}, echoHandle=({response.EchoedHandleSlot},{response.EchoedHandleGeneration}), status={response.TerminalStatus}, proved={response.ProvedPrefixBytes}).");
                    // NEVER clear Done to Idle, NEVER publish read bytes!
                    continue;
                }

                // Copy only proved received bytes into an UNPUBLISHED temporary buffer first (II-14 §6).
                byte[]? unpublishedReadFrame = null;
                if (operation == BrowserMailboxOp.Read && response.ProvedPrefixBytes > 0)
                {
                    unpublishedReadFrame = _mailbox.ReadArenaPayload((int)response.ProvedPrefixBytes).ToArray();
                }

                OnBeforeFinalAdoptCheckForTest?.Invoke();

                // Final failure priority check BEFORE consuming Done or publishing frame (T-PLAT-09).
                if (_mailbox.LoadSessionFailure() == BrowserSessionFailureState.Failed)
                {
                    // Do NOT publish unpublishedReadFrame to caller's readDestination!
                    return ResolveHostFailure(attempt, "Session failed before adopting validated Done response.");
                }

                if (_mailbox.LoadFailureRequest() != BrowserFailureRequestReason.None)
                {
                    // Retain copied result and unpublished frame; wait for supervisor decision.
                    continue;
                }

                // End broker payload ownership and publish Idle BEFORE mutating caller's readDestination (II-14 §6, T-PLAT-09).
                if (!_mailbox.TryCallerConsumeDoneToIdle())
                {
                    // Failure or failure_request arrived concurrently with Idle transition; do NOT publish frame!
                    continue;
                }

                if (unpublishedReadFrame is not null && unpublishedReadFrame.Length > 0)
                {
                    unpublishedReadFrame.AsSpan().CopyTo(readDestination[..unpublishedReadFrame.Length]);
                }

                attempt.TransitionTo(RequestOwnershipState.Idle);

                TransferReceipt? transferReceipt = null;
                if (operation is BrowserMailboxOp.Read or BrowserMailboxOp.Write)
                {
                    transferReceipt = BuildTransferReceipt(fileIncarnation, reqGen, attemptedRange, in response);
                    attempt.RecordLiveSettledReceipt(transferReceipt);
                }

                BrokerHandle? acquiredHandle =
                    operation == BrowserMailboxOp.AcquireHandle &&
                    response.TerminalStatus == BrowserMailboxTerminalStatus.Complete &&
                    (response.ResponseFlags & BrowserMailboxResponseIndicators.ResultIsAcquiredHandle) != 0
                        ? new BrokerHandle(_mailbox.SessionNonce, response.AcquiredHandleSlot, response.AcquiredHandleGeneration)
                        : null;

                ulong? resultExtent =
                    (response.ResponseFlags & BrowserMailboxResponseIndicators.ResultIsExtent) != 0
                        ? response.ResultExtent
                        : null;

                return new BrowserTransferResult
                {
                    OutcomeKind = response.TerminalStatus == BrowserMailboxTerminalStatus.PreSubmissionRejected
                        ? BrowserTransferOutcomeKind.PreSubmissionRejected
                        : BrowserTransferOutcomeKind.Completed,
                    Response = response,
                    TransferReceipt = transferReceipt,
                    AcquiredHandle = acquiredHandle,
                    ResultExtent = resultExtent,
                    Attempt = attempt,
                    Detail = $"Completed {operation} reqGen={reqGen} status={response.TerminalStatus}.",
                };
            }

            // Observe cancellation once per request (II-14 §§6, 8).
            if (cancellation.IsCancellationRequested && !cancellationPublishedForThisRequest)
            {
                cancellationPublishedForThisRequest = true;
                _mailbox.IncrementCancellationGeneration();
            }

            _onWaitLoopTick?.Invoke();
            _mailbox.WaitWhileStateUnchanged(state, waitInterval);
        }
    }

    private bool IsValidResponse(
        in BrowserMailboxResponseFields response,
        uint expectedSessGen,
        uint expectedReqGen,
        BrokerHandle expectedInputHandle,
        BrowserMailboxOp operation,
        uint requestedByteCount,
        int readDestinationLength)
    {
        if (response.EchoedSessionGeneration != expectedSessGen ||
            response.EchoedRequestGeneration != expectedReqGen ||
            response.EchoedHandleSlot != expectedInputHandle.Slot ||
            response.EchoedHandleGeneration != expectedInputHandle.Generation)
        {
            return false;
        }

        if (response.TerminalStatus == BrowserMailboxTerminalStatus.None ||
            !Enum.IsDefined(response.TerminalStatus))
        {
            return false;
        }

        if (response.ProvedPrefixBytes > requestedByteCount ||
            response.ProvedPrefixBytes > (uint)_mailbox.ArenaCapacity ||
            (operation == BrowserMailboxOp.Read && response.ProvedPrefixBytes > (uint)readDestinationLength))
        {
            return false;
        }

        if (response.PossibleEffect is { } eff && eff.Start > eff.End)
        {
            return false;
        }

        if (operation == BrowserMailboxOp.AcquireHandle &&
            response.TerminalStatus == BrowserMailboxTerminalStatus.Complete &&
            ((response.ResponseFlags & BrowserMailboxResponseIndicators.ResultIsAcquiredHandle) == 0 ||
             response.AcquiredHandleSlot == 0 ||
             response.AcquiredHandleGeneration == 0))
        {
            return false;
        }

        if (operation == BrowserMailboxOp.Read &&
            response.TerminalStatus == BrowserMailboxTerminalStatus.Complete &&
            response.ProvedPrefixBytes != requestedByteCount)
        {
            return false;
        }

        return true;
    }

    private TransferReceipt BuildTransferReceipt(
        ulong fileIncarnation,
        uint reqGen,
        ByteRange attempted,
        in BrowserMailboxResponseFields response)
    {
        TransferStatus status = response.TerminalStatus switch
        {
            BrowserMailboxTerminalStatus.Complete => TransferStatus.Complete,
            BrowserMailboxTerminalStatus.EndOfFile => TransferStatus.EndOfFile,
            BrowserMailboxTerminalStatus.Cancelled => TransferStatus.Cancelled,
            _ => TransferStatus.Failed,
        };

        return new TransferReceipt
        {
            FileIncarnation = fileIncarnation,
            RequestId = (ulong)Interlocked.Increment(ref _nextRequestId),
            RequestGeneration = reqGen,
            Attempted = attempted,
            Status = status,
            BackendReportedCount = (response.ResponseFlags & BrowserMailboxResponseIndicators.HasRawCount) != 0
                ? response.RawBackendByteCount
                : null,
            ProvenPrefixBytes = response.ProvedPrefixBytes,
            PossibleEffect = response.PossibleEffect,
            NativeError = response.NativeCauseCode == 0 ? null : response.NativeCauseCode,
        };
    }

    private BrowserTransferResult ResolveHostFailure(ResidualAttemptRecord attempt, string detail)
    {
        SupervisorFailureRecord? failure = _supervisor.FailureRecord;
        if (failure is null)
        {
            _supervisor.PollControlState();
            failure = _supervisor.FailureRecord;
        }

        if (attempt.OwnershipState is RequestOwnershipState.Requested or RequestOwnershipState.Accepted or RequestOwnershipState.Done)
        {
            attempt.TransitionTo(RequestOwnershipState.Residual);
        }

        if (failure?.SelectedExit == BrowserFailureExitKind.ReturnError)
        {
            attempt.TransitionTo(RequestOwnershipState.FailedCall);
            return new BrowserTransferResult
            {
                OutcomeKind = BrowserTransferOutcomeKind.FailedCall,
                Attempt = attempt,
                FailureRecord = failure,
                Detail = detail,
            };
        }

        // Initial EndSession profile: caller parks for termination and never returns a normal/error DAO value (II-14 §8).
        attempt.CallerParkedForTermination = true;
        attempt.TransitionTo(RequestOwnershipState.AbandonedSession);
        return new BrowserTransferResult
        {
            OutcomeKind = BrowserTransferOutcomeKind.AbandonedSession,
            Attempt = attempt,
            FailureRecord = failure,
            Detail = detail,
        };
    }
}
