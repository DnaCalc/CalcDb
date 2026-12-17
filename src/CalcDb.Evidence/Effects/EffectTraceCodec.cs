using System.Buffers.Binary;
using System.Text;

namespace CalcDb.Evidence.Effects;

/// <summary>
/// Event kinds for the F-197 80-byte <c>CDT1</c> binary trace prefix (II-15 §18).
/// </summary>
public enum EffectTraceEventKind : ushort
{
    Submit = 1,
    Complete = 2,
    Acquire = 3,
    Release = 4,
    Publish = 5,
    Callback = 6,
    Fault = 7,
    ModelPersistence = 8,
    Cancel = 9,
    Terminal = 10,
}

/// <summary>
/// Declared payload and evidence flags for F-197 records (II-15 §18, T-EVID-33).
/// Low 16 bits are optional/informational flags; high 16 bits are required flags where unknown bits reject replay.
/// </summary>
[Flags]
#pragma warning disable CA1028 // Underlying uint matches the 4-byte F-197 wire field at offset 0x0C.
public enum EffectTraceOptions : uint
#pragma warning restore CA1028
{
    None = 0,
    HasCausalParentsInPayload = 1u << 0,
    Overflow = 1u << 1,
    ModelPersistenceClaim = 1u << 2,
    DiagnosticBudgetExhausted = 1u << 3,

    RequiredReplayCheck = 1u << 16,
    RequiredPayloadDigest = 1u << 17,
}

/// <summary>Checked payload grammar identifiers for F-197 offset <c>0x4C</c>.</summary>
public enum EffectPayloadKind : uint
{
    Empty = 0,
    WriteSubmission = 1,
    CompletionReceipt = 2,
    ModelPersistence = 3,
    LockTransition = 4,
    TerminalSummary = 5,
    DecisionWitness = 6,
}

/// <summary>Exact F-197 80-byte little-endian event prefix (II-15 §18).</summary>
public readonly record struct EffectTracePrefix(
    ushort CodecVersion,
    EffectTraceEventKind EventKind,
    uint RecordBytes,
    EffectTraceOptions Flags,
    ulong StreamSequence,
    ulong OperationId,
    ulong OwnerId,
    ulong ResourceId,
    ulong Generation,
    ulong CausalEventId,
    ulong VirtualTick,
    uint PayloadBytes,
    EffectPayloadKind PayloadKind);

/// <summary>A decoded F-197 trace record containing its 80-byte prefix and exact unpadded payload.</summary>
public sealed record EffectTraceRecord(EffectTracePrefix Prefix, ReadOnlyMemory<byte> Payload);

public enum TraceDecodeStatus
{
    Ok = 0,
    TruncatedPrefix = 1,
    TruncatedRecord = 2,
    InvalidMagic = 3,
    UnsupportedCodecVersion = 4,
    UnknownEventKind = 5,
    InvalidRecordAlignment = 6,
    InvalidRecordLength = 7,
    UnknownRequiredFlags = 8,
    NonZeroPadding = 9,
    NonMonotonicSequence = 10,
    PayloadTooLarge = 11,
    InvalidPayloadFormat = 12,
    MissingTerminalRecord = 13,
}

public sealed record TraceDecodeError(int RecordIndex, int ByteOffset, TraceDecodeStatus Status, string Message);

public sealed record TerminalTraceSummary(
    ulong EmittedEvents,
    ulong DroppedEvents,
    bool Overflow,
    IReadOnlyList<ulong> UnresolvedOwnerIds,
    string StatusNote);

public sealed record EffectTraceDecodeResult(
    IReadOnlyList<EffectTraceRecord> Records,
    TraceDecodeError? Error,
    TerminalTraceSummary? Terminal)
{
    public bool Succeeded => Error is null;

    public bool HasTerminalRecord => Terminal is not null;

    public bool Overflow => Terminal?.Overflow ?? false;

    public ulong DroppedEvents => Terminal?.DroppedEvents ?? 0;

    /// <summary>
    /// Exact-replay qualification requires a clean decode, a terminal record, zero dropped events, and no overflow
    /// (II-15 §18, T-EVID-25, T-EVID-33).
    /// </summary>
    public bool IsQualifiedForExactReplay =>
        Error is null
        && Terminal is not null
        && !Terminal.Overflow
        && Terminal.DroppedEvents == 0
        && Records.Count > 0;
}

/// <summary>
/// Structured binary payload for <see cref="EffectPayloadKind.WriteSubmission"/> (II-15 §18).
/// </summary>
public sealed record WriteSubmissionPayload(
    ulong FileIdentityToken,
    ulong StoredImageId,
    ulong Offset,
    ulong RequestedLength,
    uint NativePhase,
    ulong LeaseGeneration,
    ulong RetainedSourceToken,
    string ArgumentDigest);

/// <summary>
/// Structured binary payload for <see cref="EffectPayloadKind.CompletionReceipt"/> (II-15 §18).
/// Keeps reported count, proved prefix, possible-effect range, and resolution status distinct.
/// </summary>
public sealed record CompletionReceiptPayload(
    ulong EffectId,
    int BackendStatus,
    ulong? BackendReportedCount,
    ulong ProvenPrefixBytes,
    ulong? PossibleEffectStart,
    ulong? PossibleEffectEnd,
    string ResolutionStatus,
    string ArgumentDigest);

/// <summary>
/// Structured binary payload for <see cref="EffectPayloadKind.ModelPersistence"/> (II-15 §18).
/// Explicit model-persistence events are never rendered as observed Windows disk completions.
/// </summary>
public sealed record ModelPersistencePayload(
    string ModelRule,
    IReadOnlyList<(ulong Start, ulong End)> StableRanges,
    bool IsObservedWindowsDurability = false);

/// <summary>
/// Structured binary payload for <see cref="EffectPayloadKind.DecisionWitness"/> used by exact replay (II-15 §18).
/// </summary>
public sealed record DecisionWitnessPayload(
    string KindLabel,
    string ArgumentDigest);

/// <summary>
/// F-197 80-byte little-endian <c>CDT1</c> binary trace encoder/decoder (II-15 §18, T-EVID-25, T-EVID-33).
/// </summary>
public static class EffectTraceCodec
{
    public const int PrefixSize = 80;
    public const ushort CurrentCodecVersion = 1;
    public const int DefaultMaxPayloadBytes = 1024 * 1024;
    public const uint RequiredFlagsMask = 0xFFFF_0000u;
    public const EffectTraceOptions KnownRequiredFlags = EffectTraceOptions.RequiredReplayCheck | EffectTraceOptions.RequiredPayloadDigest;

    // ASCII "CDT1" = 43 44 54 31 -> little-endian uint32 0x31544443
    public static ReadOnlySpan<byte> MagicBytes => "CDT1"u8;

    public static uint Align8(uint byteCount) => (byteCount + 7u) & ~7u;

    public static int AlignedRecordLength(int payloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(payloadBytes);
        return checked((int)(((long)PrefixSize + payloadBytes + 7L) & ~7L));
    }

    public static int EncodeRecord(
        Span<byte> destination,
        EffectTraceEventKind eventKind,
        EffectTraceOptions flags,
        ulong streamSequence,
        ulong operationId,
        ulong ownerId,
        ulong resourceId,
        ulong generation,
        ulong causalEventId,
        ulong virtualTick,
        EffectPayloadKind payloadKind,
        ReadOnlySpan<byte> payload,
        ushort codecVersion = CurrentCodecVersion)
    {
        int recordBytes = AlignedRecordLength(payload.Length);
        if (destination.Length < recordBytes)
        {
            throw new ArgumentException($"Destination buffer ({destination.Length} bytes) is smaller than aligned record size ({recordBytes} bytes).", nameof(destination));
        }

        destination[..recordBytes].Clear();
        MagicBytes.CopyTo(destination[..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[0x04..0x06], codecVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[0x06..0x08], (ushort)eventKind);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0x08..0x0C], (uint)recordBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0x0C..0x10], (uint)flags);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[0x10..0x18], streamSequence);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[0x18..0x20], operationId);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[0x20..0x28], ownerId);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[0x28..0x30], resourceId);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[0x30..0x38], generation);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[0x38..0x40], causalEventId);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[0x40..0x48], virtualTick);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0x48..0x4C], (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[0x4C..0x50], (uint)payloadKind);

        if (!payload.IsEmpty)
        {
            payload.CopyTo(destination.Slice(PrefixSize, payload.Length));
        }
        return recordBytes;
    }

    public static byte[] EncodeRecordBytes(
        EffectTraceEventKind eventKind,
        EffectTraceOptions flags,
        ulong streamSequence,
        ulong operationId,
        ulong ownerId,
        ulong resourceId,
        ulong generation,
        ulong causalEventId,
        ulong virtualTick,
        EffectPayloadKind payloadKind,
        ReadOnlySpan<byte> payload,
        ushort codecVersion = CurrentCodecVersion)
    {
        byte[] buffer = new byte[AlignedRecordLength(payload.Length)];
        EncodeRecord(buffer, eventKind, flags, streamSequence, operationId, ownerId, resourceId, generation, causalEventId, virtualTick, payloadKind, payload, codecVersion);
        return buffer;
    }

    public static EffectTraceDecodeResult DecodeStream(
        ReadOnlySpan<byte> streamBytes,
        int maxPayloadBytes = DefaultMaxPayloadBytes,
        EffectTraceOptions extraKnownRequiredFlags = EffectTraceOptions.None)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxPayloadBytes);
        List<EffectTraceRecord> records = [];
        TerminalTraceSummary? terminal = null;
        int offset = 0;
        ulong? previousSequence = null;
        uint knownRequiredMask = (uint)(KnownRequiredFlags | extraKnownRequiredFlags);

        while (offset < streamBytes.Length)
        {
            int recordIndex = records.Count;
            if (terminal is not null)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.InvalidPayloadFormat, $"CDT1 record appeared after Terminal record at offset 0x{offset:X}."),
                    terminal);
            }

            ReadOnlySpan<byte> remaining = streamBytes[offset..];
            if (remaining.Length < PrefixSize)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.TruncatedPrefix, $"Truncated CDT1 prefix at offset 0x{offset:X}: {remaining.Length} bytes remain."),
                    terminal);
            }

            if (!remaining[..4].SequenceEqual(MagicBytes))
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.InvalidMagic, $"Invalid CDT1 magic at offset 0x{offset:X}."),
                    terminal);
            }

            ushort codecVersion = BinaryPrimitives.ReadUInt16LittleEndian(remaining[0x04..0x06]);
            if (codecVersion != CurrentCodecVersion)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.UnsupportedCodecVersion, $"Unsupported CDT1 codec version {codecVersion} at offset 0x{offset:X}."),
                    terminal);
            }

            ushort rawKind = BinaryPrimitives.ReadUInt16LittleEndian(remaining[0x06..0x08]);
            if (!Enum.IsDefined(typeof(EffectTraceEventKind), rawKind))
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.UnknownEventKind, $"Unknown CDT1 event kind {rawKind} at offset 0x{offset:X}."),
                    terminal);
            }
            var eventKind = (EffectTraceEventKind)rawKind;

            uint recordBytes = BinaryPrimitives.ReadUInt32LittleEndian(remaining[0x08..0x0C]);
            if (recordBytes < PrefixSize || (recordBytes & 7u) != 0)
            {
                TraceDecodeStatus status = recordBytes < PrefixSize ? TraceDecodeStatus.InvalidRecordLength : TraceDecodeStatus.InvalidRecordAlignment;
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, status, $"Invalid CDT1 record length {recordBytes} at offset 0x{offset:X}."),
                    terminal);
            }

            uint rawFlags = BinaryPrimitives.ReadUInt32LittleEndian(remaining[0x0C..0x10]);
            uint unknownRequired = rawFlags & RequiredFlagsMask & ~knownRequiredMask;
            if (unknownRequired != 0)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.UnknownRequiredFlags, $"Unknown required CDT1 flags 0x{unknownRequired:X8} at offset 0x{offset:X}."),
                    terminal);
            }
            var flags = (EffectTraceOptions)rawFlags;

            ulong streamSequence = BinaryPrimitives.ReadUInt64LittleEndian(remaining[0x10..0x18]);
            if (previousSequence is { } prev && streamSequence <= prev)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.NonMonotonicSequence, $"Non-monotonic CDT1 stream sequence {streamSequence} after {prev} at offset 0x{offset:X}."),
                    terminal);
            }

            ulong operationId = BinaryPrimitives.ReadUInt64LittleEndian(remaining[0x18..0x20]);
            ulong ownerId = BinaryPrimitives.ReadUInt64LittleEndian(remaining[0x20..0x28]);
            ulong resourceId = BinaryPrimitives.ReadUInt64LittleEndian(remaining[0x28..0x30]);
            ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(remaining[0x30..0x38]);
            ulong causalEventId = BinaryPrimitives.ReadUInt64LittleEndian(remaining[0x38..0x40]);
            ulong virtualTick = BinaryPrimitives.ReadUInt64LittleEndian(remaining[0x40..0x48]);
            uint payloadBytes = BinaryPrimitives.ReadUInt32LittleEndian(remaining[0x48..0x4C]);
            uint rawPayloadKind = BinaryPrimitives.ReadUInt32LittleEndian(remaining[0x4C..0x50]);
            if (!Enum.IsDefined(typeof(EffectPayloadKind), rawPayloadKind))
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.InvalidPayloadFormat, $"Unknown CDT1 payload kind {rawPayloadKind} at offset 0x{offset:X}."),
                    terminal);
            }
            var payloadKind = (EffectPayloadKind)rawPayloadKind;

            if (payloadBytes > (uint)maxPayloadBytes)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.PayloadTooLarge, $"CDT1 payload size {payloadBytes} exceeds bound {maxPayloadBytes} at offset 0x{offset:X}."),
                    terminal);
            }

            ulong unaligned = (ulong)PrefixSize + payloadBytes;
            ulong expectedRecordBytes = (unaligned + 7UL) & ~7UL;
            if (recordBytes != expectedRecordBytes)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.InvalidRecordLength, $"CDT1 recordBytes {recordBytes} does not match aligned 80 + payload({payloadBytes}) = {expectedRecordBytes} at offset 0x{offset:X}."),
                    terminal);
            }

            if ((ulong)remaining.Length < recordBytes)
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.TruncatedRecord, $"Truncated CDT1 record body at offset 0x{offset:X}: need {recordBytes}, have {remaining.Length}."),
                    terminal);
            }

            int paddingStart = checked(PrefixSize + (int)payloadBytes);
            int recordLenInt = checked((int)recordBytes);
            for (int p = paddingStart; p < recordLenInt; p++)
            {
                if (remaining[p] != 0)
                {
                    return new EffectTraceDecodeResult(
                        records,
                        new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.NonZeroPadding, $"Non-zero CDT1 padding byte 0x{remaining[p]:X2} at offset 0x{offset + p:X}."),
                        terminal);
                }
            }

            byte[] payloadCopy = payloadBytes == 0
                ? []
                : remaining.Slice(PrefixSize, (int)payloadBytes).ToArray();

            var prefix = new EffectTracePrefix(
                codecVersion,
                eventKind,
                recordBytes,
                flags,
                streamSequence,
                operationId,
                ownerId,
                resourceId,
                generation,
                causalEventId,
                virtualTick,
                payloadBytes,
                payloadKind);

            if (eventKind == EffectTraceEventKind.Terminal)
            {
                if (payloadKind != EffectPayloadKind.TerminalSummary || !TryDecodeTerminalPayload(payloadCopy, out TerminalTraceSummary? parsedTerminal))
                {
                    return new EffectTraceDecodeResult(
                        records,
                        new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.InvalidPayloadFormat, $"Invalid Terminal payload at offset 0x{offset:X}."),
                        terminal);
                }
                terminal = parsedTerminal;
            }
            else if (!ValidateStructuredPayload(payloadKind, payloadCopy))
            {
                return new EffectTraceDecodeResult(
                    records,
                    new TraceDecodeError(recordIndex, offset, TraceDecodeStatus.InvalidPayloadFormat, $"Invalid {payloadKind} payload at offset 0x{offset:X}."),
                    terminal);
            }

            records.Add(new EffectTraceRecord(prefix, payloadCopy));
            previousSequence = streamSequence;
            offset += recordLenInt;
        }

        if (terminal is null)
        {
            return new EffectTraceDecodeResult(
                records,
                new TraceDecodeError(records.Count, offset, TraceDecodeStatus.MissingTerminalRecord, "CDT1 trace stream ended without a Terminal record."),
                null);
        }

        return new EffectTraceDecodeResult(records, null, terminal);
    }

    public static byte[] EncodeWriteSubmissionPayload(WriteSubmissionPayload p)
    {
        ArgumentNullException.ThrowIfNull(p);
        byte[] digestBytes = Encoding.UTF8.GetBytes(p.ArgumentDigest);
        byte[] buffer = new byte[56 + digestBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(0, 8), p.FileIdentityToken);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8, 8), p.StoredImageId);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(16, 8), p.Offset);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(24, 8), p.RequestedLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(32, 4), p.NativePhase);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(36, 8), p.LeaseGeneration);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(44, 8), p.RetainedSourceToken);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(52, 4), digestBytes.Length);
        digestBytes.CopyTo(buffer.AsSpan(56));
        return buffer;
    }

    private static bool ValidateStructuredPayload(EffectPayloadKind payloadKind, ReadOnlySpan<byte> payload) => payloadKind switch
    {
        EffectPayloadKind.Empty => payload.IsEmpty,
        EffectPayloadKind.WriteSubmission => TryDecodeWriteSubmissionPayload(payload, out _),
        EffectPayloadKind.CompletionReceipt => TryDecodeCompletionReceiptPayload(payload, out _),
        EffectPayloadKind.ModelPersistence => TryDecodeModelPersistencePayload(payload, out _),
        EffectPayloadKind.LockTransition => true,
        EffectPayloadKind.TerminalSummary => false,
        EffectPayloadKind.DecisionWitness => TryDecodeDecisionWitnessPayload(payload, out _),
        _ => false,
    };

    public static bool TryDecodeWriteSubmissionPayload(ReadOnlySpan<byte> payload, out WriteSubmissionPayload? result)
    {
        result = null;
        if (payload.Length < 56)
        {
            return false;
        }
        int digestLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(52, 4));
        if (digestLen < 0 || (long)payload.Length != 56L + digestLen)
        {
            return false;
        }
        result = new WriteSubmissionPayload(
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(8, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(24, 8)),
            BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(32, 4)),
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(36, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(44, 8)),
            Encoding.UTF8.GetString(payload.Slice(56, digestLen)));
        return true;
    }

    public static byte[] EncodeCompletionReceiptPayload(CompletionReceiptPayload p)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (p.PossibleEffectStart.HasValue != p.PossibleEffectEnd.HasValue)
        {
            throw new ArgumentException("PossibleEffectStart and PossibleEffectEnd must either both be specified or both be null.", nameof(p));
        }
        byte[] resBytes = Encoding.UTF8.GetBytes(p.ResolutionStatus);
        byte[] digestBytes = Encoding.UTF8.GetBytes(p.ArgumentDigest);
        byte[] buffer = new byte[49 + resBytes.Length + 4 + digestBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(0, 8), p.EffectId);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), p.BackendStatus);
        byte flags = 0;
        if (p.BackendReportedCount.HasValue)
        {
            flags |= 1;
        }
        if (p.PossibleEffectStart.HasValue && p.PossibleEffectEnd.HasValue)
        {
            flags |= 2;
        }
        buffer[12] = flags;
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(13, 8), p.BackendReportedCount ?? 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(21, 8), p.ProvenPrefixBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(29, 8), p.PossibleEffectStart ?? 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(37, 8), p.PossibleEffectEnd ?? 0);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(45, 4), resBytes.Length);
        int pos = 49;
        resBytes.CopyTo(buffer.AsSpan(pos));
        pos += resBytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(pos, 4), digestBytes.Length);
        pos += 4;
        digestBytes.CopyTo(buffer.AsSpan(pos));
        return buffer;
    }

    public static bool TryDecodeCompletionReceiptPayload(ReadOnlySpan<byte> payload, out CompletionReceiptPayload? result)
    {
        result = null;
        if (payload.Length < 53)
        {
            return false;
        }
        byte flags = payload[12];
        if ((flags & ~0x03) != 0)
        {
            return false;
        }
        int resLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(45, 4));
        if (resLen < 0 || (long)payload.Length < 49L + resLen + 4L)
        {
            return false;
        }
        int digestLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(49 + resLen, 4));
        if (digestLen < 0 || (long)payload.Length != 49L + resLen + 4L + digestLen)
        {
            return false;
        }
        result = new CompletionReceiptPayload(
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8)),
            BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4)),
            (flags & 1) != 0 ? BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(13, 8)) : null,
            BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(21, 8)),
            (flags & 2) != 0 ? BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(29, 8)) : null,
            (flags & 2) != 0 ? BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(37, 8)) : null,
            Encoding.UTF8.GetString(payload.Slice(49, resLen)),
            Encoding.UTF8.GetString(payload.Slice(49 + resLen + 4, digestLen)));
        return true;
    }

    public static byte[] EncodeModelPersistencePayload(ModelPersistencePayload p)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (p.IsObservedWindowsDurability)
        {
            throw new ArgumentException("Model-persistence events must never be marked as observed Windows disk durability (II-15 §18).", nameof(p));
        }
        byte[] ruleBytes = Encoding.UTF8.GetBytes(p.ModelRule);
        byte[] buffer = new byte[1 + 4 + ruleBytes.Length + 4 + (p.StableRanges.Count * 16)];
        buffer[0] = 0; // explicitly false: model persistence only
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1, 4), ruleBytes.Length);
        ruleBytes.CopyTo(buffer.AsSpan(5));
        int pos = 5 + ruleBytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(pos, 4), p.StableRanges.Count);
        pos += 4;
        foreach ((ulong start, ulong end) in p.StableRanges)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(pos, 8), start);
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(pos + 8, 8), end);
            pos += 16;
        }
        return buffer;
    }

    public static bool TryDecodeModelPersistencePayload(ReadOnlySpan<byte> payload, out ModelPersistencePayload? result)
    {
        result = null;
        if (payload.Length < 9 || payload[0] != 0)
        {
            return false;
        }
        int ruleLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(1, 4));
        if (ruleLen < 0 || (long)payload.Length < 5L + ruleLen + 4L)
        {
            return false;
        }
        int rangeCount = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(5 + ruleLen, 4));
        if (rangeCount < 0 || (long)payload.Length != 5L + ruleLen + 4L + (rangeCount * 16L))
        {
            return false;
        }
        var ranges = new List<(ulong Start, ulong End)>(rangeCount);
        int pos = 5 + ruleLen + 4;
        for (int i = 0; i < rangeCount; i++)
        {
            ulong start = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos, 8));
            ulong end = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos + 8, 8));
            ranges.Add((start, end));
            pos += 16;
        }
        result = new ModelPersistencePayload(Encoding.UTF8.GetString(payload.Slice(5, ruleLen)), ranges, IsObservedWindowsDurability: false);
        return true;
    }

    public static byte[] EncodeDecisionWitnessPayload(DecisionWitnessPayload p)
    {
        ArgumentNullException.ThrowIfNull(p);
        byte[] kindBytes = Encoding.UTF8.GetBytes(p.KindLabel);
        byte[] digestBytes = Encoding.UTF8.GetBytes(p.ArgumentDigest);
        byte[] buffer = new byte[8 + kindBytes.Length + digestBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), kindBytes.Length);
        kindBytes.CopyTo(buffer.AsSpan(4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4 + kindBytes.Length, 4), digestBytes.Length);
        digestBytes.CopyTo(buffer.AsSpan(8 + kindBytes.Length));
        return buffer;
    }

    public static bool TryDecodeDecisionWitnessPayload(ReadOnlySpan<byte> payload, out DecisionWitnessPayload? result)
    {
        result = null;
        if (payload.Length < 8)
        {
            return false;
        }
        int kindLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        if (kindLen < 0 || (long)payload.Length < 4L + kindLen + 4L)
        {
            return false;
        }
        int digestLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4 + kindLen, 4));
        if (digestLen < 0 || (long)payload.Length != 8L + kindLen + digestLen)
        {
            return false;
        }
        result = new DecisionWitnessPayload(
            Encoding.UTF8.GetString(payload.Slice(4, kindLen)),
            Encoding.UTF8.GetString(payload.Slice(8 + kindLen, digestLen)));
        return true;
    }

    public static byte[] EncodeTerminalPayload(TerminalTraceSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        byte[] noteBytes = Encoding.UTF8.GetBytes(summary.StatusNote);
        byte[] buffer = new byte[8 + 8 + 1 + 4 + (summary.UnresolvedOwnerIds.Count * 8) + 4 + noteBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(0, 8), summary.EmittedEvents);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8, 8), summary.DroppedEvents);
        buffer[16] = summary.Overflow ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(17, 4), summary.UnresolvedOwnerIds.Count);
        int pos = 21;
        foreach (ulong ownerId in summary.UnresolvedOwnerIds)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(pos, 8), ownerId);
            pos += 8;
        }
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(pos, 4), noteBytes.Length);
        pos += 4;
        noteBytes.CopyTo(buffer.AsSpan(pos));
        return buffer;
    }

    public static bool TryDecodeTerminalPayload(ReadOnlySpan<byte> payload, out TerminalTraceSummary? summary)
    {
        summary = null;
        if (payload.Length < 25)
        {
            return false;
        }
        ulong emitted = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8));
        ulong dropped = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(8, 8));
        bool overflow = payload[16] != 0;
        int ownerCount = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(17, 4));
        if (ownerCount < 0 || (long)payload.Length < 21L + (ownerCount * 8L) + 4L)
        {
            return false;
        }
        var owners = new ulong[ownerCount];
        int pos = 21;
        for (int i = 0; i < ownerCount; i++)
        {
            owners[i] = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(pos, 8));
            pos += 8;
        }
        int noteLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos, 4));
        pos += 4;
        if (noteLen < 0 || (long)payload.Length != (long)pos + noteLen)
        {
            return false;
        }
        string note = Encoding.UTF8.GetString(payload.Slice(pos, noteLen));
        summary = new TerminalTraceSummary(emitted, dropped, overflow, owners, note);
        return true;
    }
}

/// <summary>
/// Pre-allocated fixed-capacity <c>CDT1</c> trace writer with reserved terminal/error space and separate
/// diagnostic-capture budget (II-15 §18, T-EVID-25, T-EVID-33).
/// </summary>
public sealed class EffectTraceBuffer
{
    private readonly byte[] _buffer;
    private readonly int _ordinaryLimit;
    private readonly int _diagnosticBudgetBytes;
    private int _written;
    private int _diagnosticBytesUsed;
    private ulong _nextSequence;
    private bool _terminalWritten;

    public EffectTraceBuffer(int totalCapacityBytes, int reservedTerminalBytes = 160, int diagnosticBudgetBytes = 4096)
    {
        // Reserved space must fit at least the 128-byte aligned "truncated-terminal" fallback record.
        ArgumentOutOfRangeException.ThrowIfLessThan(reservedTerminalBytes, EffectTraceCodec.PrefixSize + 48);
        ArgumentOutOfRangeException.ThrowIfLessThan(totalCapacityBytes, reservedTerminalBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(diagnosticBudgetBytes);

        _buffer = new byte[totalCapacityBytes];
        _ordinaryLimit = totalCapacityBytes - reservedTerminalBytes;
        _diagnosticBudgetBytes = diagnosticBudgetBytes;
    }

    public int TotalCapacityBytes => _buffer.Length;

    public int ReservedTerminalBytes => _buffer.Length - _ordinaryLimit;

    public int WrittenBytes => _written;

    public ulong EmittedEvents { get; private set; }

    public ulong DroppedEvents { get; private set; }

    public bool Overflow { get; private set; }

    public bool DiagnosticBudgetExhausted { get; private set; }

    public string? DiagnosticFailureReason { get; private set; }

    public bool HasTerminalRecord => _terminalWritten;

    public bool TryWrite(
        EffectTraceEventKind eventKind,
        EffectTraceOptions flags,
        ulong operationId,
        ulong ownerId,
        ulong resourceId,
        ulong generation,
        ulong causalEventId,
        ulong virtualTick,
        EffectPayloadKind payloadKind,
        ReadOnlySpan<byte> payload)
    {
        if (eventKind == EffectTraceEventKind.Terminal)
        {
            throw new ArgumentException("Use WriteTerminal for terminal records.", nameof(eventKind));
        }
        if (_terminalWritten)
        {
            throw new InvalidOperationException("Cannot append ordinary records after Terminal record has been written.");
        }

        long alignedLong = AlignedRecordLength64(payload.Length);
        if ((long)_written + alignedLong > _ordinaryLimit)
        {
            Overflow = true;
            DroppedEvents++;
            return false;
        }

        int aligned = (int)alignedLong;
        EffectTraceCodec.EncodeRecord(
            _buffer.AsSpan(_written, aligned),
            eventKind,
            flags,
            _nextSequence++,
            operationId,
            ownerId,
            resourceId,
            generation,
            causalEventId,
            virtualTick,
            payloadKind,
            payload);

        _written += aligned;
        EmittedEvents++;
        return true;
    }

    /// <summary>
    /// Charge harness-only diagnostic capture against its own budget so an engine-allocation failure does not erase
    /// its evidence, and diagnostic-budget failure is explicit (II-15 §18).
    /// </summary>
    public bool TryReserveDiagnosticBytes(int byteCount, out string? evidenceFailure)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        if ((long)_diagnosticBytesUsed + byteCount > _diagnosticBudgetBytes)
        {
            DiagnosticBudgetExhausted = true;
            DiagnosticFailureReason = $"Diagnostic capture budget exhausted ({_diagnosticBytesUsed} + {byteCount} > {_diagnosticBudgetBytes}).";
            evidenceFailure = DiagnosticFailureReason;
            return false;
        }
        _diagnosticBytesUsed += byteCount;
        evidenceFailure = null;
        return true;
    }

    public bool TryWriteTerminal(
        IReadOnlyList<ulong> unresolvedOwnerIds,
        string statusNote,
        ulong virtualTick,
        ulong operationId = 0,
        ulong ownerId = 0)
    {
        ArgumentNullException.ThrowIfNull(unresolvedOwnerIds);
        ArgumentNullException.ThrowIfNull(statusNote);
        if (_terminalWritten)
        {
            return false;
        }

        var summary = new TerminalTraceSummary(EmittedEvents, DroppedEvents, Overflow, unresolvedOwnerIds, statusNote);
        byte[] payload = EffectTraceCodec.EncodeTerminalPayload(summary);
        long alignedLong = AlignedRecordLength64(payload.Length);
        if ((long)_written + alignedLong > _buffer.Length)
        {
            // Fall back to compact status note so reserved terminal space is guaranteed to record Overflow/Dropped counts.
            summary = new TerminalTraceSummary(EmittedEvents, DroppedEvents, Overflow, unresolvedOwnerIds, "overflow-terminal");
            payload = EffectTraceCodec.EncodeTerminalPayload(summary);
            alignedLong = AlignedRecordLength64(payload.Length);
            if ((long)_written + alignedLong > _buffer.Length)
            {
                summary = new TerminalTraceSummary(EmittedEvents, DroppedEvents, Overflow, [], "truncated-terminal");
                payload = EffectTraceCodec.EncodeTerminalPayload(summary);
                alignedLong = AlignedRecordLength64(payload.Length);
                if ((long)_written + alignedLong > _buffer.Length)
                {
                    return false;
                }
            }
        }

        int aligned = (int)alignedLong;
        EffectTraceOptions flags = Overflow ? EffectTraceOptions.Overflow : EffectTraceOptions.None;
        if (DiagnosticBudgetExhausted)
        {
            flags |= EffectTraceOptions.DiagnosticBudgetExhausted;
        }

        EffectTraceCodec.EncodeRecord(
            _buffer.AsSpan(_written, aligned),
            EffectTraceEventKind.Terminal,
            flags,
            _nextSequence++,
            operationId,
            ownerId,
            0,
            0,
            0,
            virtualTick,
            EffectPayloadKind.TerminalSummary,
            payload);

        _written += aligned;
        EmittedEvents++;
        _terminalWritten = true;
        return true;
    }

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    public byte[] ToArray() => _buffer.AsSpan(0, _written).ToArray();

    private static long AlignedRecordLength64(int payloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(payloadBytes);
        return ((long)EffectTraceCodec.PrefixSize + payloadBytes + 7L) & ~7L;
    }
}

/// <summary>Trace manifest metadata required before replay (II-15 §18).</summary>
public sealed record EffectTraceManifest(
    string EngineBuild,
    string DependencyHashes,
    string TargetAbi,
    string FormatRevision,
    string EffectModelRevision,
    string CaseId,
    IReadOnlyList<string> InitialImageDigests,
    string ScheduleAlgorithm,
    ulong Seed,
    IReadOnlyList<string> EnabledInjectionSites,
    ushort CodecVersion = EffectTraceCodec.CurrentCodecVersion);

/// <summary>An enabled decision offered by the deterministic replay world at one checkpoint (II-15 §18).</summary>
public readonly record struct ReadyDecision(
    ulong OperationId,
    EffectTraceEventKind EventKind,
    ulong OwnerId,
    ulong ResourceId,
    ulong Generation,
    string ArgumentDigest);

public sealed record ReplayDiverged(
    int StepIndex,
    EffectTraceRecord? RecordedDecision,
    IReadOnlyList<ReadyDecision> ReadyDecisions,
    int RetainedPrefixCount,
    string Reason);

public sealed record ReplayOutcome(
    bool Succeeded,
    ReplayDiverged? Divergence,
    EffectTraceDecodeResult Decoded,
    string? FailureReason = null)
{
    public bool IsDivergent => Divergence is not null;
}

/// <summary>
/// Exact logical ID / kind / generation / argument-digest replay verifier (II-15 §18, T-EVID-25, T-EVID-33).
/// </summary>
public static class EffectTraceReplayer
{
    public static ReplayOutcome VerifyAndReplay<TWorld>(
        EffectTraceManifest manifest,
        EffectTraceManifest expectedBuildManifest,
        ReadOnlySpan<byte> traceBytes,
        Func<TWorld> createFreshWorld,
        Func<TWorld, IReadOnlyList<ReadyDecision>> enumerateReady,
        Func<TWorld, EffectTraceRecord, ReadyDecision, bool> applyDecision,
        Func<TWorld, TerminalTraceSummary, bool>? verifyTerminal = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(expectedBuildManifest);
        ArgumentNullException.ThrowIfNull(createFreshWorld);
        ArgumentNullException.ThrowIfNull(enumerateReady);
        ArgumentNullException.ThrowIfNull(applyDecision);

        EffectTraceDecodeResult decoded = EffectTraceCodec.DecodeStream(traceBytes);
        if (!decoded.Succeeded)
        {
            return new ReplayOutcome(false, null, decoded, decoded.Error?.Message);
        }
        if (decoded.Overflow || decoded.DroppedEvents > 0)
        {
            return new ReplayOutcome(false, null, decoded, "Trace overflowed or dropped events; exact replay qualification is invalidated.");
        }

        if (manifest.CodecVersion != expectedBuildManifest.CodecVersion
            || !string.Equals(manifest.EngineBuild, expectedBuildManifest.EngineBuild, StringComparison.Ordinal)
            || !string.Equals(manifest.DependencyHashes, expectedBuildManifest.DependencyHashes, StringComparison.Ordinal)
            || !string.Equals(manifest.EffectModelRevision, expectedBuildManifest.EffectModelRevision, StringComparison.Ordinal)
            || !string.Equals(manifest.TargetAbi, expectedBuildManifest.TargetAbi, StringComparison.Ordinal)
            || !string.Equals(manifest.FormatRevision, expectedBuildManifest.FormatRevision, StringComparison.Ordinal)
            || !manifest.InitialImageDigests.SequenceEqual(expectedBuildManifest.InitialImageDigests, StringComparer.Ordinal))
        {
            return new ReplayOutcome(
                false,
                new ReplayDiverged(0, decoded.Records.Count > 0 ? decoded.Records[0] : null, [], 0, "Incompatible manifest build, ABI, format, codec, or effect-model revision."),
                decoded,
                "Incompatible replay manifest.");
        }

        TWorld world = createFreshWorld();
        HashSet<(ulong ResourceId, ulong Generation, ulong OperationId)> activeSubmitted = [];
        int retainedPrefix = 0;

        for (int i = 0; i < decoded.Records.Count; i++)
        {
            EffectTraceRecord rec = decoded.Records[i];
            if (rec.Prefix.EventKind == EffectTraceEventKind.Terminal)
            {
                if (i != decoded.Records.Count - 1)
                {
                    return new ReplayOutcome(
                        false,
                        new ReplayDiverged(i, rec, [], retainedPrefix, "Terminal record appeared before the end of the trace."),
                        decoded,
                        "Terminal record out of order.");
                }
                if (verifyTerminal is not null && !verifyTerminal(world, decoded.Terminal!))
                {
                    return new ReplayOutcome(
                        false,
                        new ReplayDiverged(i, rec, [], retainedPrefix, "Terminal unresolved-owner accounting verification failed."),
                        decoded,
                        "Unresolved-owner mismatch.");
                }
                retainedPrefix++;
                continue;
            }

            if (rec.Prefix.EventKind == EffectTraceEventKind.ModelPersistence)
            {
                if (!EffectTraceCodec.TryDecodeModelPersistencePayload(rec.Payload.Span, out _))
                {
                    return new ReplayOutcome(
                        false,
                        new ReplayDiverged(i, rec, [], retainedPrefix, "Invalid ModelPersistence payload."),
                        decoded,
                        "Invalid model-persistence payload.");
                }
            }

            if (rec.Prefix.EventKind == EffectTraceEventKind.Complete)
            {
                var key = (rec.Prefix.ResourceId, rec.Prefix.Generation, rec.Prefix.OperationId);
                if (!activeSubmitted.Contains(key))
                {
                    IReadOnlyList<ReadyDecision> readyAtFail = enumerateReady(world);
                    return new ReplayOutcome(
                        false,
                        new ReplayDiverged(i, rec, readyAtFail, retainedPrefix, $"Completion for unsubmitted effect op={rec.Prefix.OperationId}, resource={rec.Prefix.ResourceId}, gen={rec.Prefix.Generation}."),
                        decoded,
                        "Illegal completion without matching submission.");
                }
            }

            string digest = ExtractArgumentDigest(rec);
            IReadOnlyList<ReadyDecision> ready = enumerateReady(world);
            List<ReadyDecision> matches = [];
            foreach (ReadyDecision candidate in ready)
            {
                if (candidate.OperationId == rec.Prefix.OperationId
                    && candidate.EventKind == rec.Prefix.EventKind
                    && candidate.OwnerId == rec.Prefix.OwnerId
                    && candidate.ResourceId == rec.Prefix.ResourceId
                    && candidate.Generation == rec.Prefix.Generation
                    && string.Equals(candidate.ArgumentDigest, digest, StringComparison.Ordinal))
                {
                    matches.Add(candidate);
                }
            }

            if (matches.Count != 1)
            {
                string reason = matches.Count == 0
                    ? $"Replay diverged at step {i}: recorded decision (op={rec.Prefix.OperationId}, kind={rec.Prefix.EventKind}, owner={rec.Prefix.OwnerId}, res={rec.Prefix.ResourceId}, gen={rec.Prefix.Generation}, arg={digest}) is absent from ready set."
                    : $"Replay diverged at step {i}: recorded decision matched {matches.Count} ambiguous ready entries.";
                return new ReplayOutcome(
                    false,
                    new ReplayDiverged(i, rec, ready, retainedPrefix, reason),
                    decoded,
                    reason);
            }

            if (rec.Prefix.EventKind == EffectTraceEventKind.Submit)
            {
                var submitKey = (rec.Prefix.ResourceId, rec.Prefix.Generation, rec.Prefix.OperationId);
                if (!activeSubmitted.Add(submitKey))
                {
                    return new ReplayOutcome(
                        false,
                        new ReplayDiverged(i, rec, ready, retainedPrefix, $"Duplicate active submission for effect op={rec.Prefix.OperationId}, resource={rec.Prefix.ResourceId}, gen={rec.Prefix.Generation}."),
                        decoded,
                        "Duplicate active submission.");
                }
            }
            else if (rec.Prefix.EventKind == EffectTraceEventKind.Complete)
            {
                activeSubmitted.Remove((rec.Prefix.ResourceId, rec.Prefix.Generation, rec.Prefix.OperationId));
            }

            if (!applyDecision(world, rec, matches[0]))
            {
                return new ReplayOutcome(
                    false,
                    new ReplayDiverged(i, rec, ready, retainedPrefix, $"Transition execution failed at step {i}."),
                    decoded,
                    "Transition execution failed.");
            }

            retainedPrefix++;
        }

        return new ReplayOutcome(true, null, decoded);
    }

    private static string ExtractArgumentDigest(EffectTraceRecord rec) => rec.Prefix.PayloadKind switch
    {
        EffectPayloadKind.WriteSubmission when EffectTraceCodec.TryDecodeWriteSubmissionPayload(rec.Payload.Span, out WriteSubmissionPayload? w) => w!.ArgumentDigest,
        EffectPayloadKind.CompletionReceipt when EffectTraceCodec.TryDecodeCompletionReceiptPayload(rec.Payload.Span, out CompletionReceiptPayload? c) => c!.ArgumentDigest,
        EffectPayloadKind.DecisionWitness when EffectTraceCodec.TryDecodeDecisionWitnessPayload(rec.Payload.Span, out DecisionWitnessPayload? d) => d!.ArgumentDigest,
        _ => string.Empty,
    };
}
