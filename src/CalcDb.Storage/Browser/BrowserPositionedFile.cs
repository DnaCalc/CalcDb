namespace CalcDb.Storage.Browser;

/// <summary>Result returned by the reacquisition delegate when quiescently migrating a <see cref="BrowserPositionedFile"/> from direct to broker route (<c>II-14 §5</c>).</summary>
public sealed record BrowserBrokerRouteReacquisition(
    bool Succeeded,
    EntryBinding? NewBinding,
    BrowserMailboxTransferClient? BrokerClient,
    BrokerHandle BrokerHandle,
    int MailboxArenaCapacity,
    ulong ObservedExtent,
    bool ViewContinuityVerified,
    IBrowserLease? NewLease = null,
    Action? CloseOnRollback = null,
    string? FailureReason = null,
    SemaphoreSlim? SharedMailboxGate = null);

/// <summary>Result returned by the reacquisition delegate when quiescently migrating a <see cref="BrowserPositionedFile"/> from broker to direct route (<c>II-14 §5</c>).</summary>
public sealed record BrowserDirectRouteReacquisition(
    bool Succeeded,
    EntryBinding? NewBinding,
    IBrowserSyncHandleBackend? DirectBackend,
    ulong ObservedExtent,
    bool ViewContinuityVerified,
    IBrowserLease? NewLease = null,
    string? FailureReason = null);

/// <summary>
/// Positioned browser storage adapter implementing <see cref="IPositionedFile"/> over either a direct prepared handle
/// (<see cref="BrowserRouteKind.DirectPreparedHandle"/> / <see cref="BrowserRouteKind.PrestagedDirectOnly"/>) or a
/// broker-owned handle via the 128-byte fixed shared mailbox (<see cref="BrowserRouteKind.BrokerOwnedHandle"/>)
/// (II-14 §§4–7, Figures F-160..F-162, T-PLAT-04..11).
/// </summary>
public sealed class BrowserPositionedFile : IPositionedFile
{
    private sealed record RouteState(
        IBrowserSyncHandleBackend? DirectBackend,
        BrowserMailboxTransferClient? BrokerClient,
        BrokerHandle BrokerHandle,
        int MaxChunkBytes,
        SemaphoreSlim? CloseMailboxGate,
        bool SerializeReadsWithGate = false);

    private readonly Lock _routeLock = new();
    private readonly BrowserFileSession _session;
    private RouteState _routeState;
    private bool _handleClosedExplicitly;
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
        ulong maxFormatExtent,
        SemaphoreSlim? closeMailboxGate = null,
        bool serializeReadsWithGate = false)
    {
        _session = session;
        _storagePartitionId = storagePartitionId;
        _routeState = new RouteState(directBackend, brokerClient, brokerHandle, maxChunkBytes, closeMailboxGate, serializeReadsWithGate);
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
        ulong maxFormatExtent = ulong.MaxValue,
        SemaphoreSlim? sharedMailboxGate = null,
        bool serializeReadsWithGate = false)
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
            maxFormatExtent: maxFormatExtent,
            closeMailboxGate: sharedMailboxGate,
            serializeReadsWithGate: serializeReadsWithGate);
    }

    /// <summary>
    /// Executes a direct non-PageSource read/extent operation serialized against this file's shared F-161 mailbox
    /// gate (when broker-routed) so concurrent broker callers cannot race the single-slot mailbox.
    /// </summary>
    public T ExecuteWithMailboxGate<T>(Func<T> action, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        RouteState state = Volatile.Read(ref _routeState);
        return ExecuteWithBrokerGate(state, action, cancellation);
    }

    public ulong Incarnation => _session.FileIncarnation;

    public FileIdentity Identity => _session.Binding.ToFileIdentity(_storagePartitionId);

    public BrowserFileSession Session => _session;

    /// <summary>Currently active broker handle token, or <see cref="BrokerHandle.Absent"/> when on a direct route.</summary>
    public BrokerHandle CurrentBrokerHandle => Volatile.Read(ref _routeState).BrokerHandle;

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
            RouteState state = Volatile.Read(ref _routeState);
            if (state.DirectBackend is { } direct)
            {
                BrowserPrimitiveResult raw;
                try
                {
                    raw = direct.Read(offset, buffer.Span);
                }
                catch (Exception ex)
                {
                    raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
                }

                return BrowserReceiptTranslator.TranslateRead(Incarnation, reqId, reqId, rangeCheck.Range, raw);
            }

            return ReadViaBroker(state, reqId, offset, buffer, rangeCheck.Range, cancellation);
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
            RouteState state = Volatile.Read(ref _routeState);
            if (state.DirectBackend is { } direct)
            {
                BrowserPrimitiveResult raw;
                try
                {
                    raw = direct.Write(offset, buffer.Span);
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

            return WriteViaBroker(state, reqId, offset, buffer, rangeCheck.Range, cancellation);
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
            RouteState state = Volatile.Read(ref _routeState);
            if (state.DirectBackend is { } direct)
            {
                BrowserPrimitiveResult raw;
                try
                {
                    raw = direct.Flush();
                }
                catch (Exception ex)
                {
                    raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
                }

                BrowserOperationReceipt receipt = BrowserReceiptTranslator.TranslateFlush(raw);
                LastOperationReceipt = receipt;
                return receipt;
            }

            BrowserTransferResult result = ExecuteWithBrokerGate(state, () =>
                state.BrokerClient!.ExecuteSingleRequest(
                    BrowserMailboxOp.Flush,
                    state.BrokerHandle,
                    Incarnation,
                    _session.Binding.CanonicalEntryKey,
                    fileOffset: 0,
                    requestedByteCount: 0,
                    writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                    readDestination: Span<byte>.Empty),
                CancellationToken.None);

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
            RouteState state = Volatile.Read(ref _routeState);
            if (state.DirectBackend is { } direct)
            {
                BrowserPrimitiveResult raw = direct.GetSize();
                if (!raw.Succeeded || !raw.ObservedExtent.HasValue)
                {
                    throw new IOException($"Browser GetSize failed: {raw.Detail ?? raw.ExceptionName}");
                }
                _session.UpdateObservedExtent(raw.ObservedExtent.Value);
                return raw.ObservedExtent.Value;
            }

            BrowserTransferResult result = state.SerializeReadsWithGate
                ? ExecuteWithBrokerGate(state, () =>
                    state.BrokerClient!.ExecuteSingleRequest(
                        BrowserMailboxOp.GetExtent,
                        state.BrokerHandle,
                        Incarnation,
                        _session.Binding.CanonicalEntryKey,
                        fileOffset: 0,
                        requestedByteCount: 0,
                        writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                        readDestination: Span<byte>.Empty))
                : state.BrokerClient!.ExecuteSingleRequest(
                    BrowserMailboxOp.GetExtent,
                    state.BrokerHandle,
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
            RouteState state = Volatile.Read(ref _routeState);
            if (state.DirectBackend is { } direct)
            {
                try
                {
                    if (direct.GetSize() is { Succeeded: true, ObservedExtent: ulong liveBefore })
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
                    raw = direct.Truncate(extent);
                }
                catch (Exception ex)
                {
                    raw = BrowserPrimitiveResult.Failure(BrowserReceiptTranslator.CauseBackendException, ex.GetType().Name, ex.Message);
                }

                ulong? observedAfter = raw.ObservedExtent;
                try
                {
                    if (direct.GetSize() is { Succeeded: true, ObservedExtent: ulong after })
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

            BrowserTransferResult result = ExecuteWithBrokerGate(state, () =>
                state.BrokerClient!.ExecuteSingleRequest(
                    BrowserMailboxOp.Truncate,
                    state.BrokerHandle,
                    Incarnation,
                    _session.Binding.CanonicalEntryKey,
                    fileOffset: extent,
                    requestedByteCount: 0,
                    writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                    readDestination: Span<byte>.Empty),
                CancellationToken.None);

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

    /// <summary>
    /// Explicitly close the currently active direct or broker handle and return its <see cref="BrowserPrimitiveResult"/>
    /// for <see cref="BrowserCloseCoordinator.ExecuteControlledClose"/> (<c>WASM-CLOSE</c>, <c>II-14 §8</c>).
    /// Idempotent with <see cref="Dispose"/> so a subsequent dispose never sends a duplicate <c>CloseHandle</c>.
    /// </summary>
    public BrowserPrimitiveResult CloseActiveHandleExplicit()
    {
        RouteState state;
        lock (_routeLock)
        {
            if (_handleClosedExplicitly)
            {
                return BrowserPrimitiveResult.OkOperation(_session.ObservedExtent);
            }
            _handleClosedExplicitly = true;
            state = _routeState;
        }

        if (state.DirectBackend is { } direct)
        {
            return direct.Close();
        }

        if (state.BrokerClient is { } client && !state.BrokerHandle.IsAbsent && !_session.IsRevoked)
        {
            BrowserTransferResult closeRes = ExecuteWithBrokerGate(state, () =>
                client.ExecuteSingleRequest(
                    BrowserMailboxOp.CloseHandle,
                    state.BrokerHandle,
                    Incarnation,
                    _session.Binding.CanonicalEntryKey,
                    fileOffset: 0,
                    requestedByteCount: 0,
                    writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                    readDestination: Span<byte>.Empty));

            if (closeRes.OutcomeKind == BrowserTransferOutcomeKind.Completed &&
                closeRes.Response?.TerminalStatus == BrowserMailboxTerminalStatus.Complete)
            {
                return BrowserPrimitiveResult.OkOperation(_session.ObservedExtent);
            }

            int cause = closeRes.Response?.NativeCauseCode is int c and not 0
                ? c
                : BrowserReceiptTranslator.CauseSessionRevoked;
            return BrowserPrimitiveResult.Failure(
                cause,
                BrowserReceiptTranslator.MapCauseToExceptionName(cause) ?? "InvalidStateError",
                closeRes.Detail ?? "Broker CloseHandle did not complete cleanly.");
        }

        return BrowserPrimitiveResult.OkOperation(_session.ObservedExtent);
    }

    /// <summary>
    /// Quiescently migrate this file from <see cref="BrowserRouteKind.DirectPreparedHandle"/> to
    /// <see cref="BrowserRouteKind.BrokerOwnedHandle"/> via <see cref="BrowserFileSession.MigrateRoute"/> (<c>II-14 §5</c>).
    /// Swaps the immutable route state atomically BEFORE <c>MigrateRoute</c> clears its migrating gate so no concurrent
    /// request can ever observe the closed old route, and closes any newly acquired broker handle on rejection (zero leaks).
    /// </summary>
    public RouteMigrationResult MigrateToBroker(Func<EntryBinding, BrowserBrokerRouteReacquisition> reacquireBrokerRoute)
    {
        ArgumentNullException.ThrowIfNull(reacquireBrokerRoute);

        BrowserBrokerRouteReacquisition? acquired = null;
        RouteMigrationResult result = _session.MigrateRoute(
            BrowserRouteKind.BrokerOwnedHandle,
            closeOldRoute: () =>
            {
                RouteState oldState;
                lock (_routeLock)
                {
                    oldState = _routeState;
                    _handleClosedExplicitly = true;
                }
                oldState.DirectBackend?.Close();
            },
            reacquire: oldBinding =>
            {
                acquired = reacquireBrokerRoute(oldBinding);
                if (!acquired.Succeeded || acquired.NewBinding is null || acquired.BrokerClient is null || acquired.BrokerHandle.IsAbsent || acquired.MailboxArenaCapacity < 1)
                {
                    return new RouteReacquisitionOutcome(
                        false,
                        acquired.NewBinding,
                        acquired.ObservedExtent,
                        acquired.ViewContinuityVerified,
                        acquired.NewLease,
                        acquired.FailureReason ?? "BrowserMigration.BrokerReacquisitionFailed");
                }

                return new RouteReacquisitionOutcome(
                    true,
                    acquired.NewBinding,
                    acquired.ObservedExtent,
                    acquired.ViewContinuityVerified,
                    acquired.NewLease);
            },
            onBeforeComplete: () =>
            {
                if (acquired is not null)
                {
                    lock (_routeLock)
                    {
                        Volatile.Write(
                            ref _routeState,
                            new RouteState(
                                DirectBackend: null,
                                BrokerClient: acquired.BrokerClient,
                                BrokerHandle: acquired.BrokerHandle,
                                MaxChunkBytes: acquired.MailboxArenaCapacity,
                                CloseMailboxGate: acquired.SharedMailboxGate));
                        _handleClosedExplicitly = false;
                    }
                }
            });

        if (!result.Succeeded && acquired is { BrokerHandle.IsAbsent: false })
        {
            if (acquired.CloseOnRollback is not null)
            {
                acquired.CloseOnRollback();
            }
            else if (acquired.BrokerClient is not null)
            {
                _ = acquired.BrokerClient.ExecuteSingleRequest(
                    BrowserMailboxOp.CloseHandle,
                    acquired.BrokerHandle,
                    Incarnation,
                    acquired.NewBinding?.CanonicalEntryKey ?? _session.Binding.CanonicalEntryKey,
                    fileOffset: 0,
                    requestedByteCount: 0,
                    writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                    readDestination: Span<byte>.Empty);
            }
        }

        return result;
    }

    /// <summary>
    /// Quiescently migrate this file from <see cref="BrowserRouteKind.BrokerOwnedHandle"/> to
    /// <see cref="BrowserRouteKind.DirectPreparedHandle"/> via <see cref="BrowserFileSession.MigrateRoute"/> (<c>II-14 §5</c>).
    /// Swaps the immutable route state atomically BEFORE <c>MigrateRoute</c> clears its migrating gate, and closes any
    /// newly acquired direct handle on rejection (zero leaks).
    /// </summary>
    public RouteMigrationResult MigrateToDirect(Func<EntryBinding, BrowserDirectRouteReacquisition> reacquireDirectRoute)
    {
        ArgumentNullException.ThrowIfNull(reacquireDirectRoute);

        BrowserDirectRouteReacquisition? acquired = null;
        RouteMigrationResult result = _session.MigrateRoute(
            BrowserRouteKind.DirectPreparedHandle,
            closeOldRoute: () =>
            {
                RouteState oldState;
                lock (_routeLock)
                {
                    oldState = _routeState;
                    _handleClosedExplicitly = true;
                }
                if (oldState.BrokerClient is { } oldClient && !oldState.BrokerHandle.IsAbsent)
                {
                    _ = oldClient.ExecuteSingleRequest(
                        BrowserMailboxOp.CloseHandle,
                        oldState.BrokerHandle,
                        Incarnation,
                        _session.Binding.CanonicalEntryKey,
                        fileOffset: 0,
                        requestedByteCount: 0,
                        writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                        readDestination: Span<byte>.Empty);
                }
            },
            reacquire: oldBinding =>
            {
                acquired = reacquireDirectRoute(oldBinding);
                if (!acquired.Succeeded || acquired.NewBinding is null || acquired.DirectBackend is null)
                {
                    return new RouteReacquisitionOutcome(
                        false,
                        acquired.NewBinding,
                        acquired.ObservedExtent,
                        acquired.ViewContinuityVerified,
                        acquired.NewLease,
                        acquired.FailureReason ?? "BrowserMigration.DirectReacquisitionFailed");
                }

                return new RouteReacquisitionOutcome(
                    true,
                    acquired.NewBinding,
                    acquired.ObservedExtent,
                    acquired.ViewContinuityVerified,
                    acquired.NewLease);
            },
            onBeforeComplete: () =>
            {
                if (acquired is not null)
                {
                    lock (_routeLock)
                    {
                        Volatile.Write(
                            ref _routeState,
                            new RouteState(
                                DirectBackend: acquired.DirectBackend,
                                BrokerClient: null,
                                BrokerHandle: BrokerHandle.Absent,
                                MaxChunkBytes: int.MaxValue,
                                CloseMailboxGate: null));
                        _handleClosedExplicitly = false;
                    }
                }
            });

        if (!result.Succeeded && acquired?.DirectBackend is not null)
        {
            acquired.DirectBackend.Close();
        }

        return result;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        RouteState state;
        bool alreadyClosed;
        lock (_routeLock)
        {
            alreadyClosed = _handleClosedExplicitly;
            _handleClosedExplicitly = true;
            state = _routeState;
        }

        if (!alreadyClosed)
        {
            if (state.DirectBackend is { } direct)
            {
                direct.Close();
            }
            else if (state.BrokerClient is { } client && !state.BrokerHandle.IsAbsent && !_session.IsRevoked && !_session.IsClosed)
            {
                bool acquiredGate = false;
                try
                {
                    if (state.CloseMailboxGate is { } gate)
                    {
                        gate.Wait();
                        acquiredGate = true;
                    }

                    _ = client.ExecuteSingleRequest(
                        BrowserMailboxOp.CloseHandle,
                        state.BrokerHandle,
                        Incarnation,
                        _session.Binding.CanonicalEntryKey,
                        fileOffset: 0,
                        requestedByteCount: 0,
                        writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                        readDestination: Span<byte>.Empty);
                }
                catch (ObjectDisposedException)
                {
                    // Cohort mailbox gate was concurrently disposed during shutdown.
                }
                finally
                {
                    if (acquiredGate)
                    {
                        try
                        {
                            state.CloseMailboxGate!.Release();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                }
            }
        }

        _session.Lease?.Release();
        _session.MarkClosed();
    }

    /// <summary>
    /// Split oversized broker reads BEFORE publication into sequential bounded-arena chunks without reordering (II-14 §6).
    /// Short reads stop immediately and never zero-fill missing trailing bytes.
    /// </summary>
    private TransferReceipt ReadViaBroker(RouteState state, ulong reqId, ulong offset, Memory<byte> buffer, ByteRange fullRange, CancellationToken cancellation)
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
            int chunkLen = Math.Min(state.MaxChunkBytes, total - offsetInBuf);
            ulong chunkStart = offset + (ulong)offsetInBuf;
            BrowserTransferResult chunkResult;
            try
            {
                chunkResult = state.SerializeReadsWithGate
                    ? ExecuteWithBrokerGate(state, () =>
                        state.BrokerClient!.ExecuteSingleRequest(
                            BrowserMailboxOp.Read,
                            state.BrokerHandle,
                            Incarnation,
                            _session.Binding.CanonicalEntryKey,
                            fileOffset: chunkStart,
                            requestedByteCount: (uint)chunkLen,
                            writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                            readDestination: buffer.Span.Slice(offsetInBuf, chunkLen),
                            cancellation: cancellation),
                        cancellation)
                    : state.BrokerClient!.ExecuteSingleRequest(
                        BrowserMailboxOp.Read,
                        state.BrokerHandle,
                        Incarnation,
                        _session.Binding.CanonicalEntryKey,
                        fileOffset: chunkStart,
                        requestedByteCount: (uint)chunkLen,
                        writeOrPathPayload: ReadOnlySpan<byte>.Empty,
                        readDestination: buffer.Span.Slice(offsetInBuf, chunkLen),
                        cancellation: cancellation);
            }
            catch (OperationCanceledException)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = lastRequestGeneration,
                    Attempted = fullRange,
                    Status = TransferStatus.Cancelled,
                    BackendReportedCount = hasRaw ? totalRaw : null,
                    ProvenPrefixBytes = totalProven,
                    PossibleEffect = null,
                };
            }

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
    private TransferReceipt WriteViaBroker(RouteState state, ulong reqId, ulong offset, ReadOnlyMemory<byte> buffer, ByteRange fullRange, CancellationToken cancellation)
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
            int chunkLen = Math.Min(state.MaxChunkBytes, total - offsetInBuf);
            ulong chunkStart = offset + (ulong)offsetInBuf;
            BrowserTransferResult chunkResult;
            try
            {
                chunkResult = ExecuteWithBrokerGate(state, () =>
                    state.BrokerClient!.ExecuteSingleRequest(
                        BrowserMailboxOp.Write,
                        state.BrokerHandle,
                        Incarnation,
                        _session.Binding.CanonicalEntryKey,
                        fileOffset: chunkStart,
                        requestedByteCount: (uint)chunkLen,
                        writeOrPathPayload: buffer.Span.Slice(offsetInBuf, chunkLen),
                        readDestination: Span<byte>.Empty,
                        cancellation: cancellation),
                    cancellation);
            }
            catch (OperationCanceledException)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = lastRequestGeneration,
                    Attempted = fullRange,
                    Status = TransferStatus.Cancelled,
                    BackendReportedCount = hasRaw ? totalRaw : null,
                    ProvenPrefixBytes = totalProven,
                    PossibleEffect = null,
                };
            }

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

    private static T ExecuteWithBrokerGate<T>(RouteState state, Func<T> action, CancellationToken cancellation = default)
    {
        SemaphoreSlim? gate = state.CloseMailboxGate;
        if (gate is null)
        {
            return action();
        }

        gate.Wait(cancellation);
        try
        {
            return action();
        }
        finally
        {
            try
            {
                gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if cohort mailbox gate was concurrently disposed during shutdown.
            }
        }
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
