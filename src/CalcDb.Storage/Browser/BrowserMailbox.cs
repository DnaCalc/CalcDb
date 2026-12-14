using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace CalcDb.Storage.Browser;

/// <summary>Atomic request slot state in mailbox header bytes 0–3 (II-14 §6, F-161).</summary>
public enum BrowserMailboxState
{
    Idle = 0,
    Requested = 1,
    Accepted = 2,
    Done = 3,
}

/// <summary>One-way atomic failure request in mailbox header bytes 4–7 (II-14 §6, F-161).</summary>
public enum BrowserFailureRequestReason
{
    None = 0,
    Transport = 1,
    Protocol = 2,
}

/// <summary>Sticky session-failure cell in mailbox header bytes 12–15, written ONLY by the lifecycle supervisor (II-14 §§6, 8, F-161).</summary>
public enum BrowserSessionFailureState
{
    Live = 0,
    Failed = 1,
}

/// <summary>Operation code in mailbox header bytes 32–35 (F-161).</summary>
public enum BrowserMailboxOp : uint
{
    None = 0,
    Read = 1,
    Write = 2,
    Flush = 3,
    GetExtent = 4,
    Truncate = 5,
    AcquireHandle = 6,
    CloseHandle = 7,
}

/// <summary>Request flags in mailbox header bytes 36–39 (F-161).</summary>
[Flags]
public enum BrowserMailboxRequestOptions : uint
{
    None = 0,
    CreateIfAbsent = 1u << 0,
    ReadOnly = 1u << 1,
    ExclusiveCreate = 1u << 2,
    ForceOsFlush = 1u << 3,
}

/// <summary>Terminal status code in mailbox header bytes 80–83 (F-161).</summary>
public enum BrowserMailboxTerminalStatus : uint
{
    None = 0,
    Complete = 1,
    EndOfFile = 2,
    Failed = 3,
    Cancelled = 4,
    PreSubmissionRejected = 5,
}

/// <summary>Response/count-validity flags in mailbox header bytes 100–103 (F-161).</summary>
[Flags]
public enum BrowserMailboxResponseIndicators : uint
{
    None = 0,
    HasRawCount = 1u << 0,
    HasProvedPrefix = 1u << 1,
    HasPossibleEffect = 1u << 2,
    ResultIsExtent = 1u << 3,
    ResultIsAcquiredHandle = 1u << 4,
}

/// <summary>Immutable snapshot of request fields (bytes 16–63) claimed by the broker (II-14 §6, F-161).</summary>
public readonly record struct BrowserMailboxRequestFields(
    uint RequestGeneration,
    uint SessionGeneration,
    uint HandleSlot,
    uint HandleGeneration,
    BrowserMailboxOp Operation,
    BrowserMailboxRequestOptions Flags,
    ulong FileOffset,
    uint RequestedByteCount,
    uint PayloadDescriptor,
    uint ProtocolVersion,
    uint ReservedContext);

/// <summary>Immutable snapshot of response fields (bytes 64–127) written by the broker before publishing Done (II-14 §6, F-161).</summary>
public readonly record struct BrowserMailboxResponseFields(
    uint EchoedRequestGeneration,
    uint EchoedSessionGeneration,
    uint EchoedHandleSlot,
    uint EchoedHandleGeneration,
    BrowserMailboxTerminalStatus TerminalStatus,
    int NativeCauseCode,
    ulong RawBackendByteCount,
    uint ProvedPrefixBytes,
    BrowserMailboxResponseIndicators ResponseFlags,
    ByteRange? PossibleEffect,
    ulong OperationResultOrHandlePacked)
{
    public uint AcquiredHandleSlot => (uint)(OperationResultOrHandlePacked & 0xFFFF_FFFFUL);

    public uint AcquiredHandleGeneration => (uint)(OperationResultOrHandlePacked >> 32);

    public ulong ResultExtent => OperationResultOrHandlePacked;
}

/// <summary>Result of validating mailbox bootstrap buffer length and version (II-14 §6, T-PLAT-07).</summary>
public sealed record MailboxBootstrapValidation(bool IsValid, string? RefusalReason, string Detail);

/// <summary>
/// Fixed 128-byte little-endian shared mailbox header plus bounded payload arena beginning at byte 128
/// (II-14 §6, Figure F-161, T-PLAT-07, T-PLAT-08, T-PLAT-09).
/// Allocated separately from growable WASM memory; never stores object pointers or growable-heap addresses.
/// Control words (bytes 0–15) use atomic operations and do not overlap metadata bytes (16–127).
/// </summary>
public sealed class BrowserMailbox
{
    public const int HeaderSize = 128;
    public const uint CurrentProtocolVersion = 1;
    public const int DefaultPageArenaCapacity = 4096;

    // Exact Figure F-161 byte offsets (0..127).
    public const int OffsetAtomicState = 0;                 // 0..3
    public const int OffsetFailureRequest = 4;              // 4..7
    public const int OffsetCancellationGeneration = 8;      // 8..11
    public const int OffsetSessionFailure = 12;             // 12..15
    public const int OffsetRequestGeneration = 16;          // 16..19
    public const int OffsetSessionGeneration = 20;          // 20..23
    public const int OffsetHandleSlot = 24;                 // 24..27
    public const int OffsetHandleGeneration = 28;           // 28..31
    public const int OffsetOperation = 32;                  // 32..35
    public const int OffsetRequestFlags = 36;               // 36..39
    public const int OffsetFileOffsetLo = 40;               // 40..43
    public const int OffsetFileOffsetHi = 44;               // 44..47
    public const int OffsetRequestedByteCount = 48;         // 48..51
    public const int OffsetPayloadDescriptor = 52;          // 52..55
    public const int OffsetProtocolVersion = 56;            // 56..59
    public const int OffsetReservedContext = 60;            // 60..63
    public const int OffsetResponseRequestGeneration = 64;  // 64..67
    public const int OffsetResponseSessionGeneration = 68;  // 68..71
    public const int OffsetResponseHandleSlot = 72;         // 72..75
    public const int OffsetResponseHandleGeneration = 76;   // 76..79
    public const int OffsetTerminalStatus = 80;             // 80..83
    public const int OffsetNativeCauseCode = 84;            // 84..87
    public const int OffsetRawBackendByteCountLo = 88;      // 88..91
    public const int OffsetRawBackendByteCountHi = 92;      // 92..95
    public const int OffsetProvedPrefixBytes = 96;          // 96..99
    public const int OffsetResponseFlags = 100;             // 100..103
    public const int OffsetPossibleEffectStartLo = 104;     // 104..107
    public const int OffsetPossibleEffectStartHi = 108;     // 108..111
    public const int OffsetPossibleEffectEndLo = 112;       // 112..115
    public const int OffsetPossibleEffectEndHi = 116;       // 116..119
    public const int OffsetOperationResultLo = 120;         // 120..123
    public const int OffsetOperationResultHi = 124;         // 124..127

    private static long s_nextIncarnationId;

    private readonly byte[] _buffer;
    private readonly Lock _slotTransitionLock = new();
    private readonly object _waitLock = new();
    private readonly uint _maxRequestGeneration;
    private uint _lastIssuedRequestGeneration;
    private int _retired;

    public BrowserMailbox(
        uint sessionGeneration,
        ulong sessionNonce,
        int arenaCapacity = DefaultPageArenaCapacity,
        uint protocolVersion = CurrentProtocolVersion,
        uint maxRequestGeneration = uint.MaxValue - 1)
    {
        if (sessionGeneration == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionGeneration), "SessionGeneration must be non-zero.");
        }
        if (sessionNonce == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionNonce), "SessionNonce must be non-zero.");
        }
        MailboxBootstrapValidation validation = ValidateBootstrapLayout(HeaderSize + arenaCapacity, protocolVersion);
        if (!validation.IsValid)
        {
            throw new ArgumentException($"{validation.RefusalReason}: {validation.Detail}", nameof(arenaCapacity));
        }
        if (maxRequestGeneration == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRequestGeneration), "MaxRequestGeneration must be at least 1.");
        }

        MailboxIncarnationId = (ulong)Interlocked.Increment(ref s_nextIncarnationId);
        SessionGeneration = sessionGeneration;
        SessionNonce = sessionNonce;
        ArenaCapacity = arenaCapacity;
        ProtocolVersion = protocolVersion;
        _maxRequestGeneration = maxRequestGeneration;
        _buffer = new byte[HeaderSize + arenaCapacity];

        // Stamp immutable session generation and protocol version in header at bootstrap.
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(OffsetSessionGeneration, 4), sessionGeneration);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(OffsetProtocolVersion, 4), protocolVersion);
    }

    /// <summary>Validate total shared buffer byte length and protocol version at bootstrap (II-14 §6, T-PLAT-07).</summary>
    public static MailboxBootstrapValidation ValidateBootstrapLayout(int totalByteLength, uint protocolVersion)
    {
        if (totalByteLength <= HeaderSize)
        {
            return new MailboxBootstrapValidation(
                false,
                "BrowserMailbox.MalformedLength",
                $"Shared mailbox buffer length {totalByteLength} must exceed the 128-byte header (II-14 §6, T-PLAT-07).");
        }
        if (protocolVersion != CurrentProtocolVersion)
        {
            return new MailboxBootstrapValidation(
                false,
                "BrowserMailbox.UnsupportedProtocolVersion",
                $"Mailbox protocol version {protocolVersion} is unsupported (expected {CurrentProtocolVersion}).");
        }

        return new MailboxBootstrapValidation(true, null, $"Mailbox layout valid ({totalByteLength} bytes = 128 header + {totalByteLength - HeaderSize} arena).");
    }

    public ulong MailboxIncarnationId { get; }

    public uint SessionGeneration { get; }

    public ulong SessionNonce { get; }

    public int ArenaCapacity { get; }

    public int TotalByteLength => _buffer.Length;

    public uint ProtocolVersion { get; }

    public uint MaxRequestGeneration => _maxRequestGeneration;

    public bool IsRetired => Volatile.Read(ref _retired) != 0;

    /// <summary>When true, tests can simulate an omitted <c>Atomics.notify</c> so predicate recheck on bounded interval is verified (T-PLAT-09).</summary>
    public bool SuppressNotificationsForTest { get; set; }

    public BrowserMailboxState LoadState() => (BrowserMailboxState)Volatile.Read(ref ControlCell(OffsetAtomicState));

    public BrowserFailureRequestReason LoadFailureRequest() => (BrowserFailureRequestReason)Volatile.Read(ref ControlCell(OffsetFailureRequest));

    public uint LoadCancellationGeneration() => unchecked((uint)Volatile.Read(ref ControlCell(OffsetCancellationGeneration)));

    public BrowserSessionFailureState LoadSessionFailure() => (BrowserSessionFailureState)Volatile.Read(ref ControlCell(OffsetSessionFailure));

    /// <summary>
    /// Atomically record the first one-way failure request (Transport or Protocol) in bytes 4–7 (F-161).
    /// Does not overwrite an earlier failure request and never writes bytes 12–15 (supervisor-only).
    /// </summary>
    public bool TryRequestFailure(BrowserFailureRequestReason reason)
    {
        if (reason == BrowserFailureRequestReason.None)
        {
            throw new ArgumentOutOfRangeException(nameof(reason), "Failure request reason must be Transport or Protocol.");
        }

        bool recorded = Interlocked.CompareExchange(ref ControlCell(OffsetFailureRequest), (int)reason, (int)BrowserFailureRequestReason.None) == (int)BrowserFailureRequestReason.None;
        NotifyWaiters();
        return recorded;
    }

    /// <summary>Authorized host/caller updates the atomic cancellation generation in bytes 8–11 (F-161).</summary>
    public uint IncrementCancellationGeneration()
    {
        int next = Interlocked.Increment(ref ControlCell(OffsetCancellationGeneration));
        NotifyWaiters();
        return unchecked((uint)next);
    }

    /// <summary>
    /// Sole write path for the sticky <c>Failed</c> cell (bytes 12–15), invoked ONLY by <see cref="BrowserLifecycleSupervisor"/>.
    /// Never overwrites request state (bytes 0–3), response echoes (bytes 64–79), or payload arena bytes.
    /// </summary>
    internal bool MarkSessionFailedBySupervisor()
    {
        bool transitioned = Interlocked.CompareExchange(
            ref ControlCell(OffsetSessionFailure),
            (int)BrowserSessionFailureState.Failed,
            (int)BrowserSessionFailureState.Live) == (int)BrowserSessionFailureState.Live;
        Retire();
        NotifyWaiters();
        return transitioned;
    }

    /// <summary>Permanently retire this mailbox (on failure or generation exhaustion). A fresh session uses a fresh mailbox.</summary>
    public void Retire() => Interlocked.Exchange(ref _retired, 1);

    /// <summary>
    /// Allocate the next monotonic request generation without ever wrapping around (II-14 §6, T-PLAT-08).
    /// When exhausted, permanently retires this mailbox and returns false.
    /// </summary>
    public bool TryAllocateNextRequestGeneration(out uint generation)
    {
        if (IsRetired || LoadSessionFailure() == BrowserSessionFailureState.Failed)
        {
            generation = 0;
            return false;
        }

        lock (_waitLock)
        {
            if (IsRetired || _lastIssuedRequestGeneration >= _maxRequestGeneration)
            {
                Retire();
                generation = 0;
                return false;
            }

            _lastIssuedRequestGeneration++;
            generation = _lastIssuedRequestGeneration;
            return true;
        }
    }

    /// <summary>
    /// Caller writes immutable request fields (bytes 16–63) and optional write payload (bytes 128+) while slot is Idle,
    /// then publishes <see cref="BrowserMailboxState.Requested"/> atomically (II-14 §6).
    /// Validates that <c>SessionGeneration</c> matches this bootstrap-immutable mailbox.
    /// </summary>
    public bool TryPublishRequest(in BrowserMailboxRequestFields request, ReadOnlySpan<byte> writePayload)
    {
        if (request.SessionGeneration != SessionGeneration)
        {
            throw new ArgumentException($"Request SessionGeneration {request.SessionGeneration} does not match immutable mailbox SessionGeneration {SessionGeneration}.", nameof(request));
        }
        if (writePayload.Length > ArenaCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(writePayload), $"Payload length {writePayload.Length} exceeds mailbox arena capacity {ArenaCapacity}; split oversized requests before publication (II-14 §6).");
        }

        bool published;
        lock (_slotTransitionLock)
        {
            if (IsRetired || LoadSessionFailure() == BrowserSessionFailureState.Failed || LoadFailureRequest() != BrowserFailureRequestReason.None)
            {
                return false;
            }
            if (LoadState() != BrowserMailboxState.Idle)
            {
                return false;
            }

            // Write payload into bounded arena before atomic state publication.
            if (!writePayload.IsEmpty)
            {
                writePayload.CopyTo(_buffer.AsSpan(HeaderSize, writePayload.Length));
            }

            // Clear stale response header region (bytes 64..127) before publishing a fresh live request.
            _buffer.AsSpan(OffsetResponseRequestGeneration, HeaderSize - OffsetResponseRequestGeneration).Clear();

            Span<byte> hdr = _buffer.AsSpan(0, HeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetRequestGeneration..], request.RequestGeneration);
            // OffsetSessionGeneration (bytes 20..23) is immutable from bootstrap; already verified equal.
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetHandleSlot..], request.HandleSlot);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetHandleGeneration..], request.HandleGeneration);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetOperation..], (uint)request.Operation);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetRequestFlags..], (uint)request.Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetFileOffsetLo..], (uint)(request.FileOffset & 0xFFFF_FFFFUL));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetFileOffsetHi..], (uint)(request.FileOffset >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetRequestedByteCount..], request.RequestedByteCount);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetPayloadDescriptor..], request.PayloadDescriptor);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetProtocolVersion..], request.ProtocolVersion);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetReservedContext..], request.ReservedContext);

            // Full memory fence via Interlocked.CompareExchange: Idle -> Requested.
            published = Interlocked.CompareExchange(
                ref ControlCell(OffsetAtomicState),
                (int)BrowserMailboxState.Requested,
                (int)BrowserMailboxState.Idle) == (int)BrowserMailboxState.Idle;
        }

        if (published)
        {
            NotifyWaiters();
        }
        return published;
    }

    /// <summary>
    /// Broker claims <see cref="BrowserMailboxState.Requested"/> -> <see cref="BrowserMailboxState.Accepted"/> once
    /// for <paramref name="expectedRequestGeneration"/> (II-14 §6). Synchronized against publication to eliminate
    /// any TOCTOU window where a delayed wake for generation N could claim generation N+1.
    /// </summary>
    public bool TryBrokerClaimRequested(uint expectedSessionGeneration, uint expectedRequestGeneration, out BrowserMailboxRequestFields claimed)
    {
        claimed = default;
        if (expectedSessionGeneration != SessionGeneration)
        {
            return false;
        }

        lock (_slotTransitionLock)
        {
            if (LoadSessionFailure() == BrowserSessionFailureState.Failed || LoadFailureRequest() != BrowserFailureRequestReason.None)
            {
                return false;
            }
            if (LoadState() != BrowserMailboxState.Requested)
            {
                return false;
            }

            // Verify exact request generation under _slotTransitionLock before claiming.
            uint currentReqGen = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(OffsetRequestGeneration, 4));
            uint currentSessGen = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(OffsetSessionGeneration, 4));
            if (currentReqGen != expectedRequestGeneration || currentSessGen != expectedSessionGeneration)
            {
                return false;
            }

            if (Interlocked.CompareExchange(
                    ref ControlCell(OffsetAtomicState),
                    (int)BrowserMailboxState.Accepted,
                    (int)BrowserMailboxState.Requested) != (int)BrowserMailboxState.Requested)
            {
                return false;
            }

            claimed = ReadRequestFields();
            if (claimed.RequestGeneration != expectedRequestGeneration)
            {
                return false;
            }
        }

        NotifyWaiters();
        return true;
    }

    /// <summary>Broker reads the write/path payload from the bounded arena while holding Accepted ownership.</summary>
    public ReadOnlySpan<byte> ReadArenaPayload(int length)
    {
        if (length < 0 || length > ArenaCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(length), $"Arena payload read length {length} exceeds capacity {ArenaCapacity}.");
        }
        return _buffer.AsSpan(HeaderSize, length);
    }

    /// <summary>
    /// Broker writes complete bounded response metadata (bytes 64–127) and optional read payload (bytes 128+)
    /// BEFORE publishing <see cref="BrowserMailboxState.Done"/> atomically (II-14 §6).
    /// </summary>
    public bool TryBrokerPublishDone(in BrowserMailboxResponseFields response, ReadOnlySpan<byte> readPayload)
    {
        if (readPayload.Length > ArenaCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(readPayload), $"Read payload length {readPayload.Length} exceeds arena capacity {ArenaCapacity}.");
        }
        if (LoadState() != BrowserMailboxState.Accepted)
        {
            return false;
        }

        if (!readPayload.IsEmpty)
        {
            readPayload.CopyTo(_buffer.AsSpan(HeaderSize, readPayload.Length));
        }

        WriteResponseFieldsCore(in response);

        bool published = Interlocked.CompareExchange(
            ref ControlCell(OffsetAtomicState),
            (int)BrowserMailboxState.Done,
            (int)BrowserMailboxState.Accepted) == (int)BrowserMailboxState.Accepted;

        if (published)
        {
            NotifyWaiters();
        }
        return published;
    }

    /// <summary>
    /// Caller consumes a validated live Done result and returns the slot to Idle (II-14 §6).
    /// Refuses if session failure or any failure request is set.
    /// </summary>
    public bool TryCallerConsumeDoneToIdle()
    {
        if (LoadSessionFailure() == BrowserSessionFailureState.Failed || LoadFailureRequest() != BrowserFailureRequestReason.None)
        {
            return false;
        }

        bool released = Interlocked.CompareExchange(
            ref ControlCell(OffsetAtomicState),
            (int)BrowserMailboxState.Idle,
            (int)BrowserMailboxState.Done) == (int)BrowserMailboxState.Done;

        if (released)
        {
            NotifyWaiters();
        }
        return released;
    }

    /// <summary>Read immutable request fields (bytes 16–63) in exact little-endian layout.</summary>
    public BrowserMailboxRequestFields ReadRequestFields()
    {
        ReadOnlySpan<byte> hdr = _buffer.AsSpan(0, HeaderSize);
        uint reqGen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetRequestGeneration..]);
        uint sessGen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetSessionGeneration..]);
        uint slot = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetHandleSlot..]);
        uint handleGen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetHandleGeneration..]);
        BrowserMailboxOp op = (BrowserMailboxOp)BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetOperation..]);
        BrowserMailboxRequestOptions flags = (BrowserMailboxRequestOptions)BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetRequestFlags..]);
        uint offsetLo = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetFileOffsetLo..]);
        uint offsetHi = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetFileOffsetHi..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetRequestedByteCount..]);
        uint payloadDesc = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetPayloadDescriptor..]);
        uint protoVersion = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetProtocolVersion..]);
        uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetReservedContext..]);

        return new BrowserMailboxRequestFields(
            reqGen,
            sessGen,
            slot,
            handleGen,
            op,
            flags,
            CombineUnsignedWords(offsetLo, offsetHi),
            count,
            payloadDesc,
            protoVersion,
            reserved);
    }

    /// <summary>Read response fields (bytes 64–127) in exact little-endian layout.</summary>
    public BrowserMailboxResponseFields ReadResponseFields()
    {
        ReadOnlySpan<byte> hdr = _buffer.AsSpan(0, HeaderSize);
        uint echoReqGen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetResponseRequestGeneration..]);
        uint echoSessGen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetResponseSessionGeneration..]);
        uint echoSlot = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetResponseHandleSlot..]);
        uint echoHandleGen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetResponseHandleGeneration..]);
        BrowserMailboxTerminalStatus status = (BrowserMailboxTerminalStatus)BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetTerminalStatus..]);
        int nativeCause = BinaryPrimitives.ReadInt32LittleEndian(hdr[OffsetNativeCauseCode..]);
        uint rawLo = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetRawBackendByteCountLo..]);
        uint rawHi = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetRawBackendByteCountHi..]);
        uint provedPrefix = BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetProvedPrefixBytes..]);
        BrowserMailboxResponseIndicators flags = (BrowserMailboxResponseIndicators)BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetResponseFlags..]);

        ByteRange? possibleEffect = null;
        if ((flags & BrowserMailboxResponseIndicators.HasPossibleEffect) != 0)
        {
            ulong start = CombineUnsignedWords(
                BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetPossibleEffectStartLo..]),
                BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetPossibleEffectStartHi..]));
            ulong end = CombineUnsignedWords(
                BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetPossibleEffectEndLo..]),
                BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetPossibleEffectEndHi..]));
            possibleEffect = new ByteRange(start, end);
        }

        ulong opResult = CombineUnsignedWords(
            BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetOperationResultLo..]),
            BinaryPrimitives.ReadUInt32LittleEndian(hdr[OffsetOperationResultHi..]));

        return new BrowserMailboxResponseFields(
            echoReqGen,
            echoSessGen,
            echoSlot,
            echoHandleGen,
            status,
            nativeCause,
            CombineUnsignedWords(rawLo, rawHi),
            provedPrefix,
            flags,
            possibleEffect,
            opResult);
    }

    /// <summary>Copy out the exact 128-byte header snapshot for wire-format verification (F-161, T-PLAT-07).</summary>
    public byte[] SnapshotHeaderBytes() => _buffer.AsSpan(0, HeaderSize).ToArray();

    /// <summary>
    /// Bounded predicate wait emulating <c>Atomics.wait</c>: returns immediately if state or failure cells already
    /// differ from expected, otherwise waits up to <paramref name="observationInterval"/> (II-14 §6, T-PLAT-09).
    /// </summary>
    public void WaitWhileStateUnchanged(BrowserMailboxState expectedState, TimeSpan observationInterval)
    {
        lock (_waitLock)
        {
            if (LoadState() != expectedState ||
                LoadSessionFailure() == BrowserSessionFailureState.Failed ||
                LoadFailureRequest() != BrowserFailureRequestReason.None)
            {
                return;
            }

            int ms = Math.Clamp((int)Math.Ceiling(observationInterval.TotalMilliseconds), 1, 100);
            Monitor.Wait(_waitLock, ms);
        }
    }

    /// <summary>Bounded wait on the session-failure cell when a failure request is pending (II-14 §6).</summary>
    public void WaitForSessionFailureDecision(TimeSpan observationInterval)
    {
        lock (_waitLock)
        {
            if (LoadSessionFailure() == BrowserSessionFailureState.Failed)
            {
                return;
            }

            int ms = Math.Clamp((int)Math.Ceiling(observationInterval.TotalMilliseconds), 1, 100);
            Monitor.Wait(_waitLock, ms);
        }
    }

    /// <summary>
    /// Controlled fault-injection seam for T-PLAT-07/T-PLAT-08/F-162 tests: injects a raw response header and sets
    /// Done to simulate a stale or corrupted publisher without bypassing real header validation in the caller loop.
    /// </summary>
    internal void InjectConstructedDoneForTest(in BrowserMailboxResponseFields craftedResponse, ReadOnlySpan<byte> craftedPayload = default)
    {
        if (!craftedPayload.IsEmpty)
        {
            craftedPayload.CopyTo(_buffer.AsSpan(HeaderSize, craftedPayload.Length));
        }

        WriteResponseFieldsCore(in craftedResponse);
        Volatile.Write(ref ControlCell(OffsetAtomicState), (int)BrowserMailboxState.Done);
        NotifyWaiters();
    }

    /// <summary>Combine two 32-bit unsigned little-endian words without signed 32-bit shift (II-14 §10).</summary>
    public static ulong CombineUnsignedWords(uint low, uint high) => ((ulong)high << 32) | low;

    public static ulong PackHandlePair(uint slot, uint generation) => ((ulong)generation << 32) | slot;

    private ref int ControlCell(int byteOffset) =>
        ref MemoryMarshal.Cast<byte, int>(_buffer.AsSpan(byteOffset, 4))[0];

    private void WriteResponseFieldsCore(in BrowserMailboxResponseFields response)
    {
        Span<byte> hdr = _buffer.AsSpan(0, HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetResponseRequestGeneration..], response.EchoedRequestGeneration);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetResponseSessionGeneration..], response.EchoedSessionGeneration);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetResponseHandleSlot..], response.EchoedHandleSlot);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetResponseHandleGeneration..], response.EchoedHandleGeneration);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetTerminalStatus..], (uint)response.TerminalStatus);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[OffsetNativeCauseCode..], response.NativeCauseCode);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetRawBackendByteCountLo..], (uint)(response.RawBackendByteCount & 0xFFFF_FFFFUL));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetRawBackendByteCountHi..], (uint)(response.RawBackendByteCount >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetProvedPrefixBytes..], response.ProvedPrefixBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetResponseFlags..], (uint)response.ResponseFlags);

        if (response.PossibleEffect is { } effect)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetPossibleEffectStartLo..], (uint)(effect.Start & 0xFFFF_FFFFUL));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetPossibleEffectStartHi..], (uint)(effect.Start >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetPossibleEffectEndLo..], (uint)(effect.End & 0xFFFF_FFFFUL));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetPossibleEffectEndHi..], (uint)(effect.End >> 32));
        }
        else
        {
            hdr.Slice(OffsetPossibleEffectStartLo, 16).Clear();
        }

        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetOperationResultLo..], (uint)(response.OperationResultOrHandlePacked & 0xFFFF_FFFFUL));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[OffsetOperationResultHi..], (uint)(response.OperationResultOrHandlePacked >> 32));
    }

    private void NotifyWaiters()
    {
        if (SuppressNotificationsForTest)
        {
            return;
        }
        lock (_waitLock)
        {
            Monitor.PulseAll(_waitLock);
        }
    }
}
