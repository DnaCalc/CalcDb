using System.Security.Cryptography;

namespace CalcDb.Evidence.Effects;

public readonly record struct ModelByteRange(ulong Start, ulong End)
{
    public ulong Length => End - Start;

    public override string ToString() => $"[0x{Start:X}, 0x{End:X})";
}

public enum StorageRequestKind
{
    Read = 1,
    Write = 2,
    Flush = 3,
    SetExtent = 4,
}

public enum WriteTransferOutcomeKind
{
    CompleteDurable = 1,
    CompleteUnflushed = 2,
    QualifiedContiguousPrefix = 3,
    UnqualifiedRawCount = 4,
    NonContiguousSectors = 5,
    DefiniteFailure = 6,
}

/// <summary>
/// Explicit transfer outcome rule for one write request in <see cref="StorageEffectModel"/> (II-15 §20, F-199).
/// </summary>
public sealed record WriteTransferRule
{
    public required WriteTransferOutcomeKind Kind { get; init; }

    public int Count { get; init; }

    public IReadOnlyList<ModelByteRange> RelativeRanges { get; init; } = [];

    public int? NativeError { get; init; }

    public string ModelRuleName { get; init; } = "ModelDeclared";

    public static WriteTransferRule CompleteDurable(string modelRuleName = "ModelExplicitDurable") =>
        new() { Kind = WriteTransferOutcomeKind.CompleteDurable, ModelRuleName = modelRuleName };

    public static WriteTransferRule CompleteUnflushed { get; } =
        new() { Kind = WriteTransferOutcomeKind.CompleteUnflushed, ModelRuleName = "BufferedCacheOnly" };

    public static WriteTransferRule QualifiedContiguousPrefix(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return new() { Kind = WriteTransferOutcomeKind.QualifiedContiguousPrefix, Count = count, ModelRuleName = "QualifiedPrefix" };
    }

    public static WriteTransferRule UnqualifiedRawCount(int count, int? nativeError = 1117)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return new() { Kind = WriteTransferOutcomeKind.UnqualifiedRawCount, Count = count, NativeError = nativeError, ModelRuleName = "UnqualifiedRawCount" };
    }

    public static WriteTransferRule NonContiguousSectors(IReadOnlyList<ModelByteRange> relativeRanges, int? nativeError = 1117)
    {
        ArgumentNullException.ThrowIfNull(relativeRanges);
        return new() { Kind = WriteTransferOutcomeKind.NonContiguousSectors, RelativeRanges = relativeRanges, NativeError = nativeError, ModelRuleName = "NonContiguousSectors" };
    }

    public static WriteTransferRule DefiniteFailure(int? nativeError = 6) =>
        new() { Kind = WriteTransferOutcomeKind.DefiniteFailure, NativeError = nativeError, ModelRuleName = "DefiniteFailure" };
}

public sealed record SubmittedStorageRequest(
    ulong RequestId,
    ulong Generation,
    StorageRequestKind Kind,
    ulong Offset,
    ulong Length,
    string? IntendedDigest,
    WriteTransferOutcomeKind? OutcomeKind,
    ulong? BackendReportedCount,
    ulong ProvenPrefixBytes,
    ModelByteRange? PossibleEffect,
    int? NativeError);

public sealed record PendingCachedEffect(
    ulong RequestId,
    ulong Offset,
    ulong Length,
    byte[] Bytes);

public sealed record ModelPersistenceEvent(
    ulong Sequence,
    string ModelRule,
    IReadOnlyList<ModelByteRange> StableRanges,
    bool IsObservedWindowsDurability = false);

public enum ModelLockState
{
    Pending = 1,
    Granted = 2,
    Released = 3,
}

public sealed record ModelLockRecord(
    string LockId,
    ulong OwnerId,
    ulong Offset,
    ulong Length,
    string Mode,
    ulong Generation,
    ModelLockState State);

public sealed record ModelTransferReceipt(
    ulong FileIncarnation,
    ulong RequestId,
    ulong RequestGeneration,
    ModelByteRange Attempted,
    bool CompletedCleanly,
    bool IsEndOfFile,
    ulong? BackendReportedCount,
    ulong ProvenPrefixBytes,
    ModelByteRange? PossibleEffect,
    int? NativeError,
    WriteTransferOutcomeKind? OutcomeKind);

public sealed record ModelOperationResult(bool Succeeded, int? NativeError, string Operation);

public enum ObservedStorageClass
{
    CachedIo = 1,
    FastIo = 2,
    PagingIo = 3,
    FileExtent = 4,
    Flush = 5,
}

public sealed record ObservedOperationRecord(
    string TargetKind,
    ObservedStorageClass IoClass,
    string Relationship,
    bool PayloadCaptured,
    bool EventLost,
    bool CanPauseSafely);

public sealed record ControllableCutRecord(
    string CutName,
    bool Supported,
    string? LimitationReason = null);

/// <summary>
/// Separates observation coverage from controllable cuts (II-15 §21, T-EVID-28, T-TXN-40).
/// An observed request that cannot safely be paused retains its observation without asserting interruption control.
/// </summary>
public sealed record CutCoverageSummary(
    IReadOnlyList<ObservedOperationRecord> ObservedOperations,
    IReadOnlyList<ControllableCutRecord> ControllableCuts)
{
    public bool HasAnyPayloadOrEventLoss => ObservedOperations.Any(o => !o.PayloadCaptured || o.EventLost);

    public IReadOnlyList<ObservedOperationRecord> ObservedButUncontrollable =>
        [.. ObservedOperations.Where(o => !o.CanPauseSafely)];

    public bool IsObservedAceOutcome => false;
}

/// <summary>
/// Controlled storage effect model (II-15 §20, F-199, T-EVID-27, T-EVID-28, T-EVID-32).
/// Tracks separate <see cref="SubmittedRequests"/>, <see cref="VisibleBytes"/>, <see cref="PendingCachedEffects"/>,
/// <see cref="StableBytes"/>, <see cref="Extent"/>, and <see cref="NativeLocks"/> without promoting model
/// persistence into observed Windows disk durability.
/// </summary>
public sealed class StorageEffectModel
{
    private readonly List<SubmittedStorageRequest> _submitted = [];
    private readonly List<PendingCachedEffect> _pendingCached = [];
    private readonly List<ModelPersistenceEvent> _persistenceEvents = [];
    private readonly List<ModelByteRange> _uncertainRanges = [];
    private readonly List<ModelByteRange> _observedModelChangedRanges = [];
    private readonly Dictionary<string, ModelLockRecord> _locks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _metadata = new(StringComparer.Ordinal);
    private byte[] _visibleBytes;
    private byte[] _stableBytes;
    private ulong _nextRequestId = 1;
    private ulong _nextPersistenceSeq = 1;
    private ulong _virtualTick;

    public StorageEffectModel(
        ReadOnlySpan<byte> initialBytes,
        ulong fileIncarnation = 1,
        EffectTraceBuffer? traceBuffer = null)
    {
        FileIncarnation = fileIncarnation;
        TraceBuffer = traceBuffer;
        _visibleBytes = initialBytes.ToArray();
        _stableBytes = initialBytes.ToArray();
        Extent = (ulong)initialBytes.Length;
        _metadata["modelPersistenceIsWindowsDurability"] = "false";
    }

    public ulong FileIncarnation { get; }

    public EffectTraceBuffer? TraceBuffer { get; }

    public ulong Extent { get; private set; }

    public bool FailNextFlush { get; set; }

    public int? FlushFailureError { get; set; } = 1117;

    public bool FailNextExtent { get; set; }

    public int? ExtentFailureError { get; set; } = 112;

    public Func<ulong, ulong, int, WriteTransferRule>? WriteRuleSelector { get; set; }

    public IReadOnlyList<SubmittedStorageRequest> SubmittedRequests => _submitted;

    public ReadOnlySpan<byte> VisibleBytes => _visibleBytes;

    public ReadOnlySpan<byte> StableBytes => _stableBytes;

    public IReadOnlyList<PendingCachedEffect> PendingCachedEffects => _pendingCached;

    public IReadOnlyList<ModelPersistenceEvent> PersistenceEvents => _persistenceEvents;

    public IReadOnlyList<ModelByteRange> UncertainRanges => _uncertainRanges;

    public IReadOnlyList<ModelByteRange> ObservedModelChangedRanges => _observedModelChangedRanges;

    public IReadOnlyDictionary<string, ModelLockRecord> NativeLocks => _locks;

    public IReadOnlyDictionary<string, string> MetadataState => _metadata;

    public void SetMetadata(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        _metadata[key] = value;
    }

    public byte[] SnapshotVisibleBytes() => _visibleBytes.ToArray();

    public byte[] SnapshotStableBytes() => _stableBytes.ToArray();

    public ModelLockRecord RequestLock(string lockId, ulong ownerId, ulong offset, ulong length, string mode, ulong generation)
    {
        ArgumentException.ThrowIfNullOrEmpty(lockId);
        ArgumentException.ThrowIfNullOrEmpty(mode);
        var pending = new ModelLockRecord(lockId, ownerId, offset, length, mode, generation, ModelLockState.Pending);
        _locks[lockId] = pending;
        TraceBuffer?.TryWrite(
            EffectTraceEventKind.Acquire,
            EffectTraceOptions.None,
            0,
            ownerId,
            offset,
            generation,
            0,
            ++_virtualTick,
            EffectPayloadKind.Empty,
            []);
        return pending;
    }

    public ModelLockRecord GrantLock(string lockId)
    {
        ModelLockRecord current = _locks[lockId];
        var granted = current with { State = ModelLockState.Granted };
        _locks[lockId] = granted;
        TraceBuffer?.TryWrite(
            EffectTraceEventKind.Acquire,
            EffectTraceOptions.None,
            1,
            granted.OwnerId,
            granted.Offset,
            granted.Generation,
            0,
            ++_virtualTick,
            EffectPayloadKind.Empty,
            []);
        return granted;
    }

    public ModelLockRecord ReleaseLock(string lockId)
    {
        ModelLockRecord current = _locks[lockId];
        var released = current with { State = ModelLockState.Released };
        _locks[lockId] = released;
        TraceBuffer?.TryWrite(
            EffectTraceEventKind.Release,
            EffectTraceOptions.None,
            2,
            released.OwnerId,
            released.Offset,
            released.Generation,
            0,
            ++_virtualTick,
            EffectPayloadKind.Empty,
            []);
        return released;
    }

    public ModelTransferReceipt ReadAt(ulong offset, Memory<byte> destination)
    {
        ulong requestId = _nextRequestId++;
        int available = (int)Math.Min((ulong)destination.Length, Extent > offset ? Extent - offset : 0);
        if (available > 0)
        {
            _visibleBytes.AsSpan(checked((int)offset), available).CopyTo(destination.Span);
        }
        bool eof = available < destination.Length;
        _submitted.Add(new SubmittedStorageRequest(
            requestId,
            1,
            StorageRequestKind.Read,
            offset,
            (ulong)destination.Length,
            null,
            null,
            (ulong)available,
            (ulong)available,
            null,
            null));

        return new ModelTransferReceipt(
            FileIncarnation,
            requestId,
            1,
            new ModelByteRange(offset, offset + (ulong)destination.Length),
            CompletedCleanly: !eof,
            IsEndOfFile: eof,
            BackendReportedCount: (ulong)available,
            ProvenPrefixBytes: (ulong)available,
            PossibleEffect: null,
            NativeError: null,
            OutcomeKind: null);
    }

    public ModelTransferReceipt WriteAt(ulong offset, ReadOnlySpan<byte> data)
    {
        ulong requestId = _nextRequestId++;
        string intendedDigest = Convert.ToHexStringLower(SHA256.HashData(data));
        int callIndex = _submitted.Count(s => s.Kind == StorageRequestKind.Write);
        WriteTransferRule rule = WriteRuleSelector?.Invoke(offset, (ulong)callIndex, data.Length) ?? WriteTransferRule.CompleteUnflushed;

        EmitWriteSubmissionTrace(requestId, offset, (ulong)data.Length, intendedDigest);

        int len = data.Length;
        var attempted = new ModelByteRange(offset, offset + (ulong)len);
        ulong? reportedCount = null;
        ulong provenPrefix = 0;
        ModelByteRange? possibleEffect = null;
        bool completedCleanly = false;
        int? nativeError = rule.NativeError;

        switch (rule.Kind)
        {
            case WriteTransferOutcomeKind.CompleteDurable:
                {
                    StageGapZeroFillIfNeeded(requestId, offset, durable: true);
                    EnsureVisibleLength(offset + (ulong)len);
                    EnsureStableLength(offset + (ulong)len);
                    data.CopyTo(_visibleBytes.AsSpan(checked((int)offset), len));
                    data.CopyTo(_stableBytes.AsSpan(checked((int)offset), len));
                    Extent = Math.Max(Extent, offset + (ulong)len);
                    reportedCount = (ulong)len;
                    provenPrefix = (ulong)len;
                    completedCleanly = true;
                    _observedModelChangedRanges.Add(attempted);
                    RecordModelPersistence(rule.ModelRuleName, [attempted]);
                    break;
                }
            case WriteTransferOutcomeKind.CompleteUnflushed:
                {
                    StageGapZeroFillIfNeeded(requestId, offset, durable: false);
                    EnsureVisibleLength(offset + (ulong)len);
                    data.CopyTo(_visibleBytes.AsSpan(checked((int)offset), len));
                    Extent = Math.Max(Extent, offset + (ulong)len);
                    _pendingCached.Add(new PendingCachedEffect(requestId, offset, (ulong)len, data.ToArray()));
                    reportedCount = (ulong)len;
                    provenPrefix = (ulong)len;
                    completedCleanly = true;
                    _observedModelChangedRanges.Add(attempted);
                    break;
                }
            case WriteTransferOutcomeKind.QualifiedContiguousPrefix:
                {
                    int count = Math.Min(rule.Count, len);
                    if (count > 0)
                    {
                        StageGapZeroFillIfNeeded(requestId, offset, durable: false);
                        EnsureVisibleLength(offset + (ulong)count);
                        data[..count].CopyTo(_visibleBytes.AsSpan(checked((int)offset), count));
                        Extent = Math.Max(Extent, offset + (ulong)count);
                        _pendingCached.Add(new PendingCachedEffect(requestId, offset, (ulong)count, data[..count].ToArray()));
                        _observedModelChangedRanges.Add(new ModelByteRange(offset, offset + (ulong)count));
                    }
                    reportedCount = (ulong)count;
                    provenPrefix = (ulong)count;
                    completedCleanly = true; // short prefix proven; suffix untouched and safe to continue
                    break;
                }
            case WriteTransferOutcomeKind.UnqualifiedRawCount:
                {
                    int count = Math.Min(rule.Count, len);
                    if (count > 0)
                    {
                        // Model effect: raw count does not prove contiguous prefix; bytes within attempted range may change.
                        StageGapZeroFillIfNeeded(requestId, offset, durable: false);
                        EnsureVisibleLength(offset + (ulong)count);
                        data[..count].CopyTo(_visibleBytes.AsSpan(checked((int)offset), count));
                        Extent = Math.Max(Extent, offset + (ulong)count);
                        _pendingCached.Add(new PendingCachedEffect(requestId, offset, (ulong)count, data[..count].ToArray()));
                    }
                    reportedCount = (ulong)count;
                    provenPrefix = 0; // Unqualified raw count CANNOT prove a prefix or unchanged suffix!
                    possibleEffect = attempted;
                    completedCleanly = false;
                    _uncertainRanges.Add(attempted);
                    break;
                }
            case WriteTransferOutcomeKind.NonContiguousSectors:
                {
                    ulong changedBytes = 0;
                    foreach (ModelByteRange rel in rule.RelativeRanges)
                    {
                        if (rel.End <= rel.Start || rel.End > (ulong)len)
                        {
                            throw new InvalidOperationException($"Non-contiguous range {rel} exceeds request length {len}.");
                        }
                        ulong absStart = offset + rel.Start;
                        ulong absEnd = offset + rel.End;
                        int segLen = checked((int)rel.Length);
                        StageGapZeroFillIfNeeded(requestId, absStart, durable: false);
                        EnsureVisibleLength(absEnd);
                        data.Slice(checked((int)rel.Start), segLen).CopyTo(_visibleBytes.AsSpan(checked((int)absStart), segLen));
                        Extent = Math.Max(Extent, absEnd);
                        _pendingCached.Add(new PendingCachedEffect(requestId, absStart, rel.Length, data.Slice(checked((int)rel.Start), segLen).ToArray()));
                        _observedModelChangedRanges.Add(new ModelByteRange(absStart, absEnd));
                        changedBytes += rel.Length;
                    }
                    reportedCount = changedBytes;
                    provenPrefix = 0; // Non-contiguous sectors prove NO contiguous prefix!
                    possibleEffect = attempted;
                    completedCleanly = false;
                    _uncertainRanges.Add(attempted);
                    break;
                }
            case WriteTransferOutcomeKind.DefiniteFailure:
            default:
                {
                    reportedCount = null;
                    provenPrefix = 0;
                    possibleEffect = null;
                    completedCleanly = false;
                    break;
                }
        }

        _submitted.Add(new SubmittedStorageRequest(
            requestId,
            1,
            StorageRequestKind.Write,
            offset,
            (ulong)len,
            intendedDigest,
            rule.Kind,
            reportedCount,
            provenPrefix,
            possibleEffect,
            nativeError));

        EmitCompletionTrace(requestId, offset, completedCleanly, reportedCount, provenPrefix, possibleEffect, rule.ModelRuleName, intendedDigest);

        return new ModelTransferReceipt(
            FileIncarnation,
            requestId,
            1,
            attempted,
            completedCleanly,
            IsEndOfFile: false,
            reportedCount,
            provenPrefix,
            possibleEffect,
            nativeError,
            rule.Kind);
    }

    public ModelOperationResult Flush()
    {
        ulong requestId = _nextRequestId++;
        bool fail = FailNextFlush;
        FailNextFlush = false;

        EmitOperationSubmissionTrace(requestId, resourceId: 0, "ModelFlush", $"extent:{Extent}");

        if (fail)
        {
            _submitted.Add(new SubmittedStorageRequest(requestId, 1, StorageRequestKind.Flush, 0, 0, null, null, null, 0, null, FlushFailureError));
            EmitCompletionTrace(requestId, offset: 0, completedCleanly: false, reportedCount: null, provenPrefix: 0, possibleEffect: null, "ModelFlushFailed", $"err:{FlushFailureError}");
            return new ModelOperationResult(false, FlushFailureError, "ModelFlush");
        }

        List<ModelByteRange> flushedRanges = [];
        foreach (PendingCachedEffect effect in _pendingCached)
        {
            if (effect.Offset >= Extent || effect.Length == 0)
            {
                continue;
            }
            ulong clampedLen = Math.Min(effect.Length, Extent - effect.Offset);
            int copyLen = checked((int)clampedLen);
            EnsureStableLength(effect.Offset + clampedLen);
            effect.Bytes.AsSpan(0, copyLen).CopyTo(_stableBytes.AsSpan(checked((int)effect.Offset), copyLen));
            flushedRanges.Add(new ModelByteRange(effect.Offset, effect.Offset + clampedLen));
        }
        _pendingCached.Clear();
        EnsureStableLength(Extent);
        int extentInt = checked((int)Extent);
        if (_stableBytes.Length > extentInt)
        {
            Array.Resize(ref _stableBytes, extentInt);
        }

        RecordModelPersistence("ModelFlushToStable", flushedRanges);
        _submitted.Add(new SubmittedStorageRequest(requestId, 1, StorageRequestKind.Flush, 0, 0, null, null, null, 0, null, null));
        EmitCompletionTrace(requestId, offset: 0, completedCleanly: true, reportedCount: null, provenPrefix: Extent, possibleEffect: null, "ModelFlush", $"extent:{Extent}");
        return new ModelOperationResult(true, null, "ModelFlush");
    }

    public ModelOperationResult SetExtent(ulong newExtent)
    {
        ulong requestId = _nextRequestId++;
        ulong oldExtent = Extent;
        bool fail = FailNextExtent;
        FailNextExtent = false;

        EmitOperationSubmissionTrace(requestId, resourceId: newExtent, "ModelSetExtent", $"from:{oldExtent}->to:{newExtent}");

        if (fail)
        {
            ulong minExt = Math.Min(oldExtent, newExtent);
            ulong maxExt = Math.Max(oldExtent, newExtent);
            var range = new ModelByteRange(minExt, maxExt);
            _uncertainRanges.Add(range);
            _submitted.Add(new SubmittedStorageRequest(requestId, 1, StorageRequestKind.SetExtent, minExt, maxExt - minExt, null, null, null, 0, range, ExtentFailureError));
            EmitCompletionTrace(requestId, offset: newExtent, completedCleanly: false, reportedCount: null, provenPrefix: 0, possibleEffect: range, "ModelSetExtentFailed", $"err:{ExtentFailureError}");
            return new ModelOperationResult(false, ExtentFailureError, "ModelSetExtent");
        }

        if (newExtent < oldExtent)
        {
            // Drop or clamp buffered writes past the new extent so a later extend + Flush or SimulatePowerLoss
            // can never resurrect truncated bytes and flushedRanges never claims bytes beyond Extent.
            for (int i = _pendingCached.Count - 1; i >= 0; i--)
            {
                PendingCachedEffect effect = _pendingCached[i];
                if (effect.Offset >= newExtent)
                {
                    _pendingCached.RemoveAt(i);
                }
                else if (effect.Offset + effect.Length > newExtent)
                {
                    ulong clampedLen = newExtent - effect.Offset;
                    _pendingCached[i] = new PendingCachedEffect(
                        effect.RequestId,
                        effect.Offset,
                        clampedLen,
                        effect.Bytes[..checked((int)clampedLen)]);
                }
            }
        }
        else if (newExtent > oldExtent && oldExtent < (ulong)_stableBytes.Length)
        {
            // Extending after an unflushed shrink zero-fills [oldExtent, overlapEnd) in volatile cache;
            // stage the zero-fill so a subsequent Flush overwrites any stale bytes in _stableBytes.
            ulong overlapEnd = Math.Min(newExtent, (ulong)_stableBytes.Length);
            ulong zeroLen = overlapEnd - oldExtent;
            if (zeroLen > 0)
            {
                _pendingCached.Add(new PendingCachedEffect(requestId, oldExtent, zeroLen, new byte[checked((int)zeroLen)]));
            }
        }

        Extent = newExtent;
        if (newExtent != (ulong)_visibleBytes.Length)
        {
            Array.Resize(ref _visibleBytes, checked((int)newExtent));
        }
        _submitted.Add(new SubmittedStorageRequest(requestId, 1, StorageRequestKind.SetExtent, 0, newExtent, null, null, null, 0, null, null));
        EmitCompletionTrace(requestId, offset: newExtent, completedCleanly: true, reportedCount: newExtent, provenPrefix: newExtent, possibleEffect: null, "ModelSetExtent", $"from:{oldExtent}->to:{newExtent}");
        return new ModelOperationResult(true, null, "ModelSetExtent");
    }

    /// <summary>
    /// Simulate OS/VM/power loss: drops the volatile cache (<see cref="VisibleBytes"/> reverts to <see cref="StableBytes"/>,
    /// <see cref="PendingCachedEffects"/> are discarded), while explicitly labeling any persistence event as model-only.
    /// </summary>
    public void SimulatePowerLoss(string modelRule = "ModelPowerLossDropVolatile")
    {
        _visibleBytes = _stableBytes.ToArray();
        _pendingCached.Clear();
        Extent = (ulong)_stableBytes.Length;
        foreach (string key in _locks.Keys.ToList())
        {
            _locks[key] = _locks[key] with { State = ModelLockState.Released };
        }
        RecordModelPersistence(modelRule, []);
    }

    /// <summary>
    /// Simulate process death while OS/cache remains (II-15 §21 F-200, T-TXN-41): process-local locks are released/lost,
    /// while <see cref="VisibleBytes"/> and <see cref="PendingCachedEffects"/> remain in OS cache.
    /// </summary>
    public void SimulateProcessDeath()
    {
        foreach (string key in _locks.Keys.ToList())
        {
            _locks[key] = _locks[key] with { State = ModelLockState.Released };
        }
        _metadata["lastBoundary"] = "ProcessDeathRetainedOsCache";
    }

    private void RecordModelPersistence(string modelRule, IReadOnlyList<ModelByteRange> stableRanges)
    {
        var evt = new ModelPersistenceEvent(_nextPersistenceSeq++, modelRule, stableRanges, IsObservedWindowsDurability: false);
        _persistenceEvents.Add(evt);
        if (TraceBuffer is not null)
        {
            byte[] payload = EffectTraceCodec.EncodeModelPersistencePayload(
                new ModelPersistencePayload(modelRule, [.. stableRanges.Select(r => (r.Start, r.End))], IsObservedWindowsDurability: false));
            TraceBuffer.TryWrite(
                EffectTraceEventKind.ModelPersistence,
                EffectTraceOptions.ModelPersistenceClaim,
                evt.Sequence,
                0,
                0,
                1,
                0,
                ++_virtualTick,
                EffectPayloadKind.ModelPersistence,
                payload);
        }
    }

    private void EmitWriteSubmissionTrace(ulong requestId, ulong offset, ulong length, string intendedDigest)
    {
        if (TraceBuffer is null)
        {
            return;
        }
        byte[] payload = EffectTraceCodec.EncodeWriteSubmissionPayload(
            new WriteSubmissionPayload(FileIncarnation, requestId, offset, length, 0, 1, requestId, intendedDigest));
        TraceBuffer.TryWrite(
            EffectTraceEventKind.Submit,
            EffectTraceOptions.None,
            requestId,
            1,
            offset,
            1,
            0,
            ++_virtualTick,
            EffectPayloadKind.WriteSubmission,
            payload);
    }

    private void EmitCompletionTrace(
        ulong requestId,
        ulong offset,
        bool completedCleanly,
        ulong? reportedCount,
        ulong provenPrefix,
        ModelByteRange? possibleEffect,
        string resolutionStatus,
        string argumentDigest)
    {
        if (TraceBuffer is null)
        {
            return;
        }
        byte[] payload = EffectTraceCodec.EncodeCompletionReceiptPayload(
            new CompletionReceiptPayload(
                requestId,
                completedCleanly ? 0 : 1,
                reportedCount,
                provenPrefix,
                possibleEffect?.Start,
                possibleEffect?.End,
                resolutionStatus,
                argumentDigest));
        TraceBuffer.TryWrite(
            completedCleanly ? EffectTraceEventKind.Complete : EffectTraceEventKind.Fault,
            EffectTraceOptions.None,
            requestId,
            1,
            offset,
            1,
            requestId,
            ++_virtualTick,
            EffectPayloadKind.CompletionReceipt,
            payload);
    }

    private void EnsureVisibleLength(ulong length)
    {
        if (length > (ulong)_visibleBytes.Length)
        {
            Array.Resize(ref _visibleBytes, checked((int)length));
        }
    }

    private void EnsureStableLength(ulong length)
    {
        if (length > (ulong)_stableBytes.Length)
        {
            Array.Resize(ref _stableBytes, checked((int)length));
        }
    }

    private void EmitOperationSubmissionTrace(ulong requestId, ulong resourceId, string kindLabel, string argumentDigest)
    {
        if (TraceBuffer is null)
        {
            return;
        }
        byte[] payload = EffectTraceCodec.EncodeDecisionWitnessPayload(new DecisionWitnessPayload(kindLabel, argumentDigest));
        TraceBuffer.TryWrite(
            EffectTraceEventKind.Submit,
            EffectTraceOptions.None,
            requestId,
            1,
            resourceId,
            1,
            0,
            ++_virtualTick,
            EffectPayloadKind.DecisionWitness,
            payload);
    }

    private void StageGapZeroFillIfNeeded(ulong requestId, ulong writeStart, bool durable)
    {
        if (writeStart <= Extent || Extent >= (ulong)_stableBytes.Length)
        {
            return;
        }
        ulong gapEnd = Math.Min(writeStart, (ulong)_stableBytes.Length);
        ulong gapLen = gapEnd - Extent;
        if (gapLen == 0)
        {
            return;
        }
        if (durable)
        {
            _stableBytes.AsSpan(checked((int)Extent), checked((int)gapLen)).Clear();
        }
        else
        {
            _pendingCached.Add(new PendingCachedEffect(requestId, Extent, gapLen, new byte[checked((int)gapLen)]));
        }
    }
}
