namespace CalcDb.Storage.Browser;

/// <summary>
/// Positioned browser storage adapter implementing <see cref="IPositionedFile"/> over either a direct prepared handle
/// (<see cref="BrowserRouteKind.DirectPreparedHandle"/> / <see cref="BrowserRouteKind.PrestagedDirectOnly"/>) or a
/// broker-owned handle via the 128-byte fixed shared mailbox (<see cref="BrowserRouteKind.BrokerOwnedHandle"/>)
/// (II-14 §§4–7, Figures F-160..F-162, T-PLAT-04..11).
/// </summary>
public sealed class BrowserPositionedFile : IPositionedFile
{
    private readonly BrowserFileSession _session;
    private readonly IBrowserSyncHandleBackend? _directBackend;
    private readonly BrowserMailboxTransferClient? _brokerClient;
    private readonly BrokerHandle _brokerHandle;
    private readonly int _maxChunkBytes;
    private readonly ulong _maxFormatExtent;
    private readonly string _storagePartitionId;
    private long _nextRequestId;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private BrowserPositionedFile(
        BrowserFileSession session,
        string storagePartitionId,
        IBrowserSyncHandleBackend? directBackend,
        BrowserMailboxTransferClient? brokerClient,
        BrokerHandle brokerHandle,
        int maxChunkBytes,
        ulong maxFormatExtent)
    {
        _session = session;
        _storagePartitionId = storagePartitionId;
        _directBackend = directBackend;
        _brokerClient = brokerClient;
        _brokerHandle = brokerHandle;
        _maxChunkBytes = maxChunkBytes;
        _maxFormatExtent = maxFormatExtent;
    }

    /// <summary>Create a direct prepared-handle adapter (caller worker owns the synchronous handle; II-14 §4, T-PLAT-04).</summary>
    public static BrowserPositionedFile CreateDirect(
        BrowserFileSession session,
        IBrowserSyncHandleBackend directBackend,
        string storagePartitionId = "opfs:default",
        ulong maxFormatExtent = ulong.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(directBackend);
        if (session.Route is not (BrowserRouteKind.DirectPreparedHandle or BrowserRouteKind.PrestagedDirectOnly))
        {
            throw new InvalidOperationException($"Direct BrowserPositionedFile requires a direct route, not {session.Route}.");
        }

        return new BrowserPositionedFile(
            session,
            storagePartitionId,
            directBackend,
            brokerClient: null,
            brokerHandle: BrokerHandle.Absent,
            maxChunkBytes: int.MaxValue,
            maxFormatExtent: maxFormatExtent);
    }

    /// <summary>Create a broker-routed adapter over a fixed shared mailbox and opaque <see cref="BrokerHandle"/> (II-14 §§4, 6).</summary>
    public static BrowserPositionedFile CreateBrokered(
        BrowserFileSession session,
        BrowserMailboxTransferClient brokerClient,
        BrokerHandle brokerHandle,
        int mailboxArenaCapacity,
        string storagePartitionId = "opfs:default",
        ulong maxFormatExtent = ulong.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(brokerClient);
        if (session.Route != BrowserRouteKind.BrokerOwnedHandle)
        {
            throw new InvalidOperationException($"Brokered BrowserPositionedFile requires BrokerOwnedHandle route, not {session.Route}.");
        }
        if (brokerHandle.IsAbsent)
        {
            throw new ArgumentException("BrokerHandle must not be Absent for a brokered file.", nameof(brokerHandle));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(mailboxArenaCapacity, 1);

        return new BrowserPositionedFile(
            session,
            storagePartitionId,
            directBackend: null,
            brokerClient: brokerClient,
            brokerHandle: brokerHandle,
            maxChunkBytes: mailboxArenaCapacity,
            maxFormatExtent: maxFormatExtent);
    }

    public ulong Incarnation => _session.FileIncarnation;

    public FileIdentity Identity => _session.Binding.ToFileIdentity(_storagePartitionId);

    public BrowserFileSession Session => _session;

    public BrowserVerificationOrigin VerificationOrigin => _session.FaultProfile.VerificationOrigin;

    public bool IsObservedBrowserRuntime => _session.FaultProfile.IsObservedBrowserRuntime;

    /// <summary>Most recent rich non-transfer operation receipt (truncate/flush), retaining extent &amp; possible-effect evidence (T-PLAT-11).</summary>
    public BrowserOperationReceipt? LastOperationReceipt { get; private set; }

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
    {
        ulong reqId = (ulong)Interlocked.Increment(ref _nextRequestId);
        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(offset, (ulong)buffer.Length, _maxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            return PreSubmissionFailure(reqId, offset, (ulong)buffer.Length, BrowserReceiptTranslator.CauseRangeOverflow);
        }

        if (IsDisposed || !_session.TryBeginRequest(out _))
        {
            return PreSubmissionFailure(reqId, offset, (ulong)buffer.Length, BrowserReceiptTranslator.CauseSessionRevoked);
        }

        try
        {
            if (_directBackend is not null)
            {
                BrowserPrimitiveResult raw;
                try
                {
                    raw = _directBackend.Read(offset, buffer.Span);
                }
                catch (Exception ex)
                {
                    raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
                }

                return BrowserReceiptTranslator.TranslateRead(Incarnation, reqId, reqId, rangeCheck.Range, raw);
            }

            return ReadViaBroker(reqId, offset, buffer, rangeCheck.Range, cancellation);
        }
        finally
        {
            _session.EndRequest();
        }
    }

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        ulong reqId = (ulong)Interlocked.Increment(ref _nextRequestId);
        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(offset, (ulong)buffer.Length, _maxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            return PreSubmissionFailure(reqId, offset, (ulong)buffer.Length, BrowserReceiptTranslator.CauseRangeOverflow);
        }

        if (_session.EffectiveRights == BrowserAccessRights.ReadOnly)
        {
            return PreSubmissionFailure(reqId, offset, (ulong)buffer.Length, BrowserReceiptTranslator.CausePermissionDenied);
        }

        if (IsDisposed || !_session.TryBeginRequest(out _))
        {
            return PreSubmissionFailure(reqId, offset, (ulong)buffer.Length, BrowserReceiptTranslator.CauseSessionRevoked);
        }

        try
        {
            if (_directBackend is not null)
            {
                BrowserPrimitiveResult raw;
                try
                {
                    raw = _directBackend.Write(offset, buffer.Span);
                }
                catch (Exception ex)
                {
                    raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
                }

                if (raw.ObservedExtent.HasValue)
                {
                    _session.UpdateObservedExtent(raw.ObservedExtent.Value);
                }
                return BrowserReceiptTranslator.TranslateWrite(Incarnation, reqId, reqId, rangeCheck.Range, raw, _session.FaultProfile);
            }

            return WriteViaBroker(reqId, offset, buffer, rangeCheck.Range, cancellation);
        }
        finally
        {
            _session.EndRequest();
        }
    }

    public FileOperationResult Flush() => FlushDetailed().ToFileOperationResult();

    public BrowserOperationReceipt FlushDetailed()
    {
        string? refusal = null;
        if (IsDisposed || !_session.TryBeginRequest(out refusal))
        {
            BrowserOperationReceipt failed = new()
            {
                Operation = "BrowserFlush",
                Succeeded = false,
                NativeError = BrowserReceiptTranslator.CauseSessionRevoked,
                Detail = refusal ?? "Session closed or revoked.",
            };
            LastOperationReceipt = failed;
            return failed;
        }

        try
        {
            if (_directBackend is not null)
            {
                BrowserPrimitiveResult raw;
                try
                {
                    raw = _directBackend.Flush();
                }
                catch (Exception ex)
                {
                    raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
                }

                BrowserOperationReceipt receipt = BrowserReceiptTranslator.TranslateFlush(raw);
                LastOperationReceipt = receipt;
                return receipt;
            }

            BrowserTransferResult result = _brokerClient!.ExecuteSingleRequest(
                BrowserMailboxOp.Flush,
                _brokerHandle,
                Incarnation,
                _session.Binding.CanonicalEntryKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: Span<byte>.Empty);

            ThrowIfCohortAbandoned(result);
            int? flushCause = result.Response?.NativeCauseCode is int code and not 0 ? code : null;
            BrowserOperationReceipt brokerReceipt = new()
            {
                Operation = "BrowserFlush",
                Succeeded = result.OutcomeKind == BrowserTransferOutcomeKind.Completed &&
                            result.Response?.TerminalStatus == BrowserMailboxTerminalStatus.Complete,
                ObservedExtentAfter = result.ResultExtent,
                NativeError = flushCause,
                ExceptionName = BrowserReceiptTranslator.MapCauseToExceptionName(flushCause),
                Detail = result.Detail,
            };
            LastOperationReceipt = brokerReceipt;
            return brokerReceipt;
        }
        finally
        {
            _session.EndRequest();
        }
    }

    public ulong GetExtent()
    {
        string? refusal = null;
        if (IsDisposed || !_session.TryBeginRequest(out refusal))
        {
            throw new IOException($"Cannot query extent on closed/revoked browser session: {refusal}");
        }

        try
        {
            if (_directBackend is not null)
            {
                BrowserPrimitiveResult raw = _directBackend.GetSize();
                if (!raw.Succeeded || !raw.ObservedExtent.HasValue)
                {
                    throw new IOException($"Browser GetSize failed: {raw.Detail ?? raw.ExceptionName}");
                }
                _session.UpdateObservedExtent(raw.ObservedExtent.Value);
                return raw.ObservedExtent.Value;
            }

            BrowserTransferResult result = _brokerClient!.ExecuteSingleRequest(
                BrowserMailboxOp.GetExtent,
                _brokerHandle,
                Incarnation,
                _session.Binding.CanonicalEntryKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: Span<byte>.Empty);

            ThrowIfCohortAbandoned(result);
            if (result.OutcomeKind != BrowserTransferOutcomeKind.Completed || !result.ResultExtent.HasValue)
            {
                throw new IOException($"Broker GetExtent failed: {result.Detail}");
            }
            _session.UpdateObservedExtent(result.ResultExtent.Value);
            return result.ResultExtent.Value;
        }
        finally
        {
            _session.EndRequest();
        }
    }

    public FileOperationResult SetExtent(ulong extent) => SetExtentDetailed(extent).ToFileOperationResult();

    public BrowserOperationReceipt SetExtentDetailed(ulong extent)
    {
        BrowserRangeValidation rangeCheck = BrowserReceiptTranslator.ValidateRange(extent, 0, _maxFormatExtent);
        if (!rangeCheck.IsValid)
        {
            BrowserOperationReceipt invalid = new()
            {
                Operation = "BrowserTruncate",
                Succeeded = false,
                ExtentBefore = _session.ObservedExtent,
                RequestedExtent = extent,
                NativeError = BrowserReceiptTranslator.CauseRangeOverflow,
                Detail = rangeCheck.Detail,
            };
            LastOperationReceipt = invalid;
            return invalid;
        }

        if (_session.EffectiveRights == BrowserAccessRights.ReadOnly)
        {
            BrowserOperationReceipt denied = new()
            {
                Operation = "BrowserTruncate",
                Succeeded = false,
                ExtentBefore = _session.ObservedExtent,
                RequestedExtent = extent,
                NativeError = BrowserReceiptTranslator.CausePermissionDenied,
                ExceptionName = "NoModificationAllowedError",
                Detail = "SetExtent/Truncate refused on ReadOnly browser session.",
            };
            LastOperationReceipt = denied;
            return denied;
        }

        string? refusal = null;
        if (IsDisposed || !_session.TryBeginRequest(out refusal))
        {
            BrowserOperationReceipt revoked = new()
            {
                Operation = "BrowserTruncate",
                Succeeded = false,
                ExtentBefore = _session.ObservedExtent,
                RequestedExtent = extent,
                NativeError = BrowserReceiptTranslator.CauseSessionRevoked,
                Detail = refusal ?? "Session closed or revoked.",
            };
            LastOperationReceipt = revoked;
            return revoked;
        }

        try
        {
            ulong? extentBefore = _session.ObservedExtent;
            if (_directBackend is not null)
            {
                try
                {
                    if (_directBackend.GetSize() is { Succeeded: true, ObservedExtent: ulong liveBefore })
                    {
                        extentBefore = liveBefore;
                    }
                }
                catch
                {
                    extentBefore = null;
                }

                BrowserPrimitiveResult raw;
                try
                {
                    raw = _directBackend.Truncate(extent);
                }
                catch (Exception ex)
                {
                    raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
                }

                ulong? observedAfter = raw.ObservedExtent;
                try
                {
                    if (_directBackend.GetSize() is { Succeeded: true, ObservedExtent: ulong after })
                    {
                        observedAfter = after;
                    }
                }
                catch
                {
                    // Keep observedAfter from raw result if post-truncate GetSize threw.
                }

                if (observedAfter.HasValue)
                {
                    _session.UpdateObservedExtent(observedAfter.Value);
                }

                BrowserOperationReceipt receipt = BrowserReceiptTranslator.TranslateTruncate(extentBefore, extent, raw, observedAfter);
                LastOperationReceipt = receipt;
                return receipt;
            }

            BrowserTransferResult result = _brokerClient!.ExecuteSingleRequest(
                BrowserMailboxOp.Truncate,
                _brokerHandle,
                Incarnation,
                _session.Binding.CanonicalEntryKey,
                fileOffset: extent,
                requestedByteCount: 0,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: Span<byte>.Empty);

            ThrowIfCohortAbandoned(result);
            if (result.ResultExtent.HasValue)
            {
                _session.UpdateObservedExtent(result.ResultExtent.Value);
            }

            int? truncCause = result.Response?.NativeCauseCode is int code and not 0 ? code : null;
            BrowserOperationReceipt brokerReceipt = new()
            {
                Operation = "BrowserTruncate",
                Succeeded = result.OutcomeKind == BrowserTransferOutcomeKind.Completed &&
                            result.Response?.TerminalStatus == BrowserMailboxTerminalStatus.Complete,
                ExtentBefore = extentBefore,
                RequestedExtent = extent,
                ObservedExtentAfter = result.ResultExtent,
                PossibleEffect = result.Response?.PossibleEffect,
                NativeError = truncCause,
                ExceptionName = BrowserReceiptTranslator.MapCauseToExceptionName(truncCause),
                Detail = result.Detail,
            };
            LastOperationReceipt = brokerReceipt;
            return brokerReceipt;
        }
        finally
        {
            _session.EndRequest();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_directBackend is not null)
        {
            _directBackend.Close();
        }
        else if (_brokerClient is not null && !_session.IsRevoked && !_session.IsClosed)
        {
            _ = _brokerClient.ExecuteSingleRequest(
                BrowserMailboxOp.CloseHandle,
                _brokerHandle,
                Incarnation,
                _session.Binding.CanonicalEntryKey,
                fileOffset: 0,
                requestedByteCount: 0,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: Span<byte>.Empty);
        }

        _session.Lease?.Release();
        _session.MarkClosed();
    }

    /// <summary>
    /// Split oversized broker reads BEFORE publication into sequential bounded-arena chunks without reordering (II-14 §6).
    /// Short reads stop immediately and never zero-fill missing trailing bytes.
    /// </summary>
    private TransferReceipt ReadViaBroker(ulong reqId, ulong offset, Memory<byte> buffer, ByteRange fullRange, CancellationToken cancellation)
    {
        int total = buffer.Length;
        if (total == 0)
        {
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = reqId,
                Attempted = fullRange,
                Status = TransferStatus.Complete,
                BackendReportedCount = 0,
                ProvenPrefixBytes = 0,
                PossibleEffect = null,
            };
        }

        ulong totalProven = 0;
        ulong totalRaw = 0;
        bool hasRaw = false;
        ulong lastRequestGeneration = reqId;
        int offsetInBuf = 0;

        while (offsetInBuf < total)
        {
            int chunkLen = Math.Min(_maxChunkBytes, total - offsetInBuf);
            BrowserTransferResult chunkResult = _brokerClient!.ExecuteSingleRequest(
                BrowserMailboxOp.Read,
                _brokerHandle,
                Incarnation,
                _session.Binding.CanonicalEntryKey,
                fileOffset: offset + (ulong)offsetInBuf,
                requestedByteCount: (uint)chunkLen,
                writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                readDestination: buffer.Span.Slice(offsetInBuf, chunkLen),
                cancellation: cancellation);

            ThrowIfCohortAbandoned(chunkResult);
            if (chunkResult.Attempt is not null)
            {
                lastRequestGeneration = chunkResult.Attempt.RequestGeneration;
            }
            if (chunkResult.TransferReceipt is null)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = lastRequestGeneration,
                    Attempted = fullRange,
                    Status = TransferStatus.Failed,
                    BackendReportedCount = hasRaw ? totalRaw : null,
                    ProvenPrefixBytes = totalProven,
                    PossibleEffect = null,
                    NativeError = BrowserReceiptTranslator.CauseSessionRevoked,
                };
            }

            TransferReceipt r = chunkResult.TransferReceipt;
            lastRequestGeneration = r.RequestGeneration;
            if (r.BackendReportedCount.HasValue)
            {
                hasRaw = true;
                totalRaw += r.BackendReportedCount.Value;
            }
            totalProven += r.ProvenPrefixBytes;
            offsetInBuf += (int)r.ProvenPrefixBytes;

            if (r.Status != TransferStatus.Complete || r.ProvenPrefixBytes < (ulong)chunkLen)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = lastRequestGeneration,
                    Attempted = fullRange,
                    Status = r.Status,
                    BackendReportedCount = hasRaw ? totalRaw : null,
                    ProvenPrefixBytes = totalProven,
                    PossibleEffect = null,
                    NativeError = r.NativeError,
                };
            }
        }

        return new TransferReceipt
        {
            FileIncarnation = Incarnation,
            RequestId = reqId,
            RequestGeneration = lastRequestGeneration,
            Attempted = fullRange,
            Status = TransferStatus.Complete,
            BackendReportedCount = hasRaw ? totalRaw : (ulong)total,
            ProvenPrefixBytes = totalProven,
            PossibleEffect = null,
        };
    }

    /// <summary>
    /// Split oversized broker writes BEFORE publication into sequential bounded-arena chunks without reordering (II-14 §6).
    /// Any short/failed/uncertain chunk stops immediately with exact proven prefix and possible-effect range.
    /// </summary>
    private TransferReceipt WriteViaBroker(ulong reqId, ulong offset, ReadOnlyMemory<byte> buffer, ByteRange fullRange, CancellationToken cancellation)
    {
        int total = buffer.Length;
        if (total == 0)
        {
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = reqId,
                Attempted = fullRange,
                Status = TransferStatus.Complete,
                BackendReportedCount = 0,
                ProvenPrefixBytes = 0,
                PossibleEffect = null,
            };
        }

        ulong totalProven = 0;
        ulong totalRaw = 0;
        bool hasRaw = false;
        ulong lastRequestGeneration = reqId;
        int offsetInBuf = 0;

        while (offsetInBuf < total)
        {
            int chunkLen = Math.Min(_maxChunkBytes, total - offsetInBuf);
            ulong chunkStart = offset + (ulong)offsetInBuf;
            BrowserTransferResult chunkResult = _brokerClient!.ExecuteSingleRequest(
                BrowserMailboxOp.Write,
                _brokerHandle,
                Incarnation,
                _session.Binding.CanonicalEntryKey,
                fileOffset: chunkStart,
                requestedByteCount: (uint)chunkLen,
                writeOrPathPayload: buffer.Span.Slice(offsetInBuf, chunkLen),
                readDestination: Span<byte>.Empty,
                cancellation: cancellation);

            ThrowIfCohortAbandoned(chunkResult);
            if (chunkResult.Attempt is not null)
            {
                lastRequestGeneration = chunkResult.Attempt.RequestGeneration;
            }
            if (chunkResult.TransferReceipt is null)
            {
                // Pre-publication exhaustion/rejection never submitted this chunk (PossibleEffect = null);
                // a FailedCall after publication bounds PossibleEffect strictly to the submitted chunk (II-14 §§6, 8).
                ByteRange? uncertainRange = chunkResult.OutcomeKind == BrowserTransferOutcomeKind.FailedCall
                    ? new ByteRange(chunkStart, chunkStart + (ulong)chunkLen)
                    : null;

                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = lastRequestGeneration,
                    Attempted = fullRange,
                    Status = TransferStatus.Failed,
                    BackendReportedCount = hasRaw ? totalRaw : null,
                    ProvenPrefixBytes = totalProven,
                    PossibleEffect = uncertainRange,
                    NativeError = BrowserReceiptTranslator.CauseSessionRevoked,
                };
            }

            TransferReceipt r = chunkResult.TransferReceipt;
            lastRequestGeneration = r.RequestGeneration;
            if (r.BackendReportedCount.HasValue)
            {
                hasRaw = true;
                totalRaw += r.BackendReportedCount.Value;
            }
            totalProven += r.ProvenPrefixBytes;
            offsetInBuf += (int)r.ProvenPrefixBytes;

            if (r.Status != TransferStatus.Complete || r.PossibleEffect is not null || r.ProvenPrefixBytes < (ulong)chunkLen)
            {
                // Preserve exact possible-effect range from the stopping chunk (or remaining span if uncertain).
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = lastRequestGeneration,
                    Attempted = fullRange,
                    Status = r.Status,
                    BackendReportedCount = hasRaw ? totalRaw : null,
                    ProvenPrefixBytes = totalProven,
                    PossibleEffect = r.PossibleEffect,
                    NativeError = r.NativeError,
                };
            }
        }

        ulong writtenEnd = offset + totalProven;
        if (writtenEnd > _session.ObservedExtent)
        {
            _session.UpdateObservedExtent(writtenEnd);
        }

        return new TransferReceipt
        {
            FileIncarnation = Incarnation,
            RequestId = reqId,
            RequestGeneration = lastRequestGeneration,
            Attempted = fullRange,
            Status = TransferStatus.Complete,
            BackendReportedCount = hasRaw ? totalRaw : (ulong)total,
            ProvenPrefixBytes = totalProven,
            PossibleEffect = null,
        };
    }

    private static void ThrowIfCohortAbandoned(BrowserTransferResult result)
    {
        if (result.OutcomeKind == BrowserTransferOutcomeKind.AbandonedSession)
        {
            throw new BrowserCohortAbandonedException(
                result.FailureRecord,
                result.Attempt,
                result.Detail ?? "Browser storage cohort ended via EndSession; caller has no normal or error return (II-14 §8).");
        }
    }

    private TransferReceipt PreSubmissionFailure(ulong reqId, ulong offset, ulong length, int nativeError)
    {
        ulong end = offset <= ulong.MaxValue - length ? offset + length : ulong.MaxValue;
        return new TransferReceipt
        {
            FileIncarnation = Incarnation,
            RequestId = reqId,
            RequestGeneration = reqId,
            Attempted = new ByteRange(offset, end),
            Status = TransferStatus.Failed,
            BackendReportedCount = null,
            ProvenPrefixBytes = 0,
            PossibleEffect = null,
            NativeError = nativeError,
        };
    }
}
