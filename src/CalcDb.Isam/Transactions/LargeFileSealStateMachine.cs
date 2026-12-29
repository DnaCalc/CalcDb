using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Isam.Transactions;

/// <summary>
/// Explicit phase states of the two-phase <c>LargeCapable -&gt; LargeActive</c> Page 0 seal transition
/// (A-04 §4.3, <c>D-LARGE-3</c>, <c>RQ-LARGE-03</c>, <c>Astra C2</c>).
/// </summary>
public enum LargeFileSealState : byte
{
    Idle = 0,
    Quiescing = 1,
    AcquiringExclusive = 2,
    VerifyingIdentity = 3,
    FlushingSeal = 4,
    ReopeningShared = 5,
    RebasingFreshBase = 6,
    Sealed = 7,
    AbortedBeforeSeal = 8,
    FailedAfterSeal = 9,
}

/// <summary>Typed outcome classification for <see cref="LargeFileSealStateMachine.Execute"/>.</summary>
public enum LargeFileSealOutcomeKind : byte
{
    /// <summary>Page 0 bit <c>0x80</c> was durably flushed, shared access reopened, and fresh base rebased.</summary>
    Sealed = 0,

    /// <summary>Page 0 already carried bit <c>0x80</c> on exclusive identity verification; adopted cleanly.</summary>
    AlreadySealed = 1,

    /// <summary>Local quiesce failed cleanly before exclusive acquisition (0 bytes modified).</summary>
    QuiesceFailed = 2,

    /// <summary>
    /// Exclusive OS admission (<c>FILE_SHARE_NONE</c> / exclusive whole-file <c>F_OFD_SETLK</c>) was denied because
    /// another process (such as a live ACE peer) holds the database open (<c>DAO 3704</c>; 0 bytes modified;
    /// <c>evidence/r-large-1/lfm-seal-live-peer-accdb</c>).
    /// </summary>
    ExclusiveDenied = 3,

    /// <summary>
    /// Exclusive OS admission failed due to an unexpected OS/storage error (not peer sharing denial); aborted cleanly
    /// before seal (0 bytes modified).
    /// </summary>
    ExclusiveAcquireFailed = 10,

    /// <summary>
    /// File identity (volume/file-id/incarnation) changed between quiesce and exclusive acquisition; aborted before
    /// writing Page 0 (0 bytes modified).
    /// </summary>
    IdentityMismatch = 4,

    /// <summary>
    /// Target file is not eligible for sealing (e.g., Jet 4 MDB, malformed Page 0, or <c>Standard</c> file without
    /// <c>CalcDbLargeFile</c> opt-in); aborted cleanly before writing Page 0 (0 bytes modified).
    /// </summary>
    NotEligible = 5,

    /// <summary>Page 0 write failed cleanly before any bytes reached durable flush; aborted before seal.</summary>
    WriteFailedBeforeSeal = 6,

    /// <summary>
    /// Page 0 durable flush failed or timed out after write submission; on-disk seal bit durability is uncertain and
    /// the session MUST be quarantined until a fresh exclusive inspection determines actual disk state.
    /// </summary>
    SealFlushUncertain = 7,

    /// <summary>
    /// Page 0 bit <c>0x80</c> IS durably flushed on disk, but reopening the shared handle failed. Bit <c>0x80</c>
    /// stays set monotonically on disk.
    /// </summary>
    SharedReopenFailedAfterSeal = 8,

    /// <summary>
    /// Page 0 bit <c>0x80</c> IS durably flushed on disk and shared access reopened, but rebasing the fresh base
    /// failed. Bit <c>0x80</c> stays set monotonically on disk.
    /// </summary>
    RebaseFailedAfterSeal = 9,
}

/// <summary>Result of attempting one-time exclusive OS file admission for Phase 1 Page 0 sealing.</summary>
public enum ExclusiveAcquireKind : byte
{
    Acquired = 0,
    DeniedByPeer = 1,
    Failed = 2,
}

public readonly record struct ExclusiveAcquireResult(ExclusiveAcquireKind Kind, string? Detail = null)
{
    public static ExclusiveAcquireResult Ok() => new(ExclusiveAcquireKind.Acquired);
    public static ExclusiveAcquireResult PeerBusy(string? detail = null) => new(ExclusiveAcquireKind.DeniedByPeer, detail ?? "Another process holds the database open (FILE_SHARE_NONE denied).");
    public static ExclusiveAcquireResult Error(string detail) => new(ExclusiveAcquireKind.Failed, detail);
}

/// <summary>Result of writing and durably flushing the single sealed Page 0 image.</summary>
public enum SealFlushKind : byte
{
    Flushed = 0,
    WriteFailedBeforeSubmit = 1,
    FlushFailedUncertain = 2,
}

public readonly record struct SealFlushResult(SealFlushKind Kind, string? Detail = null)
{
    public static SealFlushResult Ok() => new(SealFlushKind.Flushed);
    public static SealFlushResult WriteFailed(string detail) => new(SealFlushKind.WriteFailedBeforeSubmit, detail);
    public static SealFlushResult Uncertain(string detail) => new(SealFlushKind.FlushFailedUncertain, detail);
}

/// <summary>
/// Injectable Phase 1 OS/storage operations for <see cref="LargeFileSealStateMachine"/> so every crash/error edge
/// (exclusive denial, pathname/inode swap, flush uncertainty, shared reopen failure, rebase failure, and triggering
/// business transaction rollback after seal) is deterministically testable without real multi-GB disk files.
/// </summary>
public interface ILargeFileSealOperations
{
    /// <summary>Quiesce in-process writers/readers and capture the pre-seal file identity.</summary>
    bool TryQuiesce(out FileIdentity baselineIdentity, out string? failure);

    /// <summary>Acquire exclusive OS file admission (<c>FILE_SHARE_NONE</c> / exclusive whole-file <c>F_OFD_SETLK</c>).</summary>
    ExclusiveAcquireResult AcquireExclusive();

    /// <summary>
    /// Under exclusive admission, re-verify the open handle's identity, read stored Page 0, physical extent in pages,
    /// and whether <c>MSysDb.LvProp("CalcDbLargeFile")</c> is <c>True</c>.
    /// </summary>
    bool TryVerifyExclusiveIdentityAndReadState(
        out FileIdentity exclusiveIdentity,
        out byte[] page0,
        out ulong extentPages,
        out bool hasLargeFileProperty,
        out string? failure);

    /// <summary>Write and durably <c>Flush()</c> the sealed Page 0 (<c>Version | 0x80</c>) alone as a single-page barrier.</summary>
    SealFlushResult WriteAndFlushSealedPage0(ReadOnlySpan<byte> sealedPage0);

    /// <summary>Transition from exclusive seal ownership back to shared read-write admission.</summary>
    bool TryReopenShared(out string? failure);

    /// <summary>Rebase the local page cache / session base over the freshly sealed Page 0.</summary>
    bool TryRebaseFreshBase(out string? failure);

    /// <summary>Release exclusive OS admission if still held on an error/abort path.</summary>
    void ReleaseExclusiveIfHeld();
}

/// <summary>Complete outcome of executing <see cref="LargeFileSealStateMachine"/>.</summary>
public sealed record LargeFileSealOutcome(
    LargeFileSealOutcomeKind Kind,
    LargeFileSealState FinalState,
    bool Page0SealDurablyFlushed,
    bool RequiresQuarantine,
    MutationError? Error,
    string? Detail,
    IReadOnlyList<LargeFileSealState> Transitions)
{
    public bool Succeeded => Kind is LargeFileSealOutcomeKind.Sealed or LargeFileSealOutcomeKind.AlreadySealed;
}

/// <summary>
/// Deterministic, monotonic two-phase <c>LargeCapable -&gt; LargeActive</c> seal state machine
/// (<c>A-04</c> §4.3, <c>D-LARGE-3</c>, <c>RQ-LARGE-03</c>, <c>Astra C1</c>, <c>Astra C2</c>):
/// <para>
/// <c>Idle -&gt; Quiescing -&gt; AcquiringExclusive -&gt; VerifyingIdentity -&gt; FlushingSeal -&gt; ReopeningShared -&gt; RebasingFreshBase -&gt; Sealed</c>.
/// </para>
/// <para>
/// <b>Monotonicity invariant (<c>Astra C2</c>):</b> once Page 0 bit <c>0x80</c> is durably flushed,
/// <see cref="IsSealDurablyFlushed"/> becomes permanently <see langword="true"/>; a subsequent failure in
/// <c>ReopeningShared</c>/<c>RebasingFreshBase</c> or a rollback of the triggering business transaction
/// (<see cref="NotifyTriggeringTransactionRolledBack"/>) NEVER clears bit <c>0x80</c>. Any failure prior to durable
/// flush leaves bit <c>0x80</c> clear and aborts cleanly with zero partial mutation.
/// </para>
/// </summary>
public sealed class LargeFileSealStateMachine
{
    private readonly FormatDescriptor _d;
    private readonly List<LargeFileSealState> _transitions = [LargeFileSealState.Idle];

    public LargeFileSealStateMachine(FormatDescriptor? descriptor = null)
    {
        _d = descriptor ?? FormatDescriptor.Jet4Family;
    }

    public LargeFileSealState State { get; private set; } = LargeFileSealState.Idle;

    /// <summary>True once Page 0 bit <c>0x80</c> is durably confirmed on disk; monotonic and never cleared.</summary>
    public bool IsSealDurablyFlushed { get; private set; }

    /// <summary>True if a flush failure left on-disk durability of bit <c>0x80</c> uncertain.</summary>
    public bool IsQuarantined { get; private set; }

    /// <summary>Number of triggering business transactions rolled back after the monotonic seal succeeded.</summary>
    public int TriggeringTransactionRollbacksAfterSeal { get; private set; }

    /// <summary>Ordered state history entered by this state machine.</summary>
    public IReadOnlyList<LargeFileSealState> Transitions => _transitions;

    /// <summary>
    /// Execute Phase 1 monotonic sealing. Set <paramref name="allowUnsealedOversizedRecoverySeal"/> to
    /// <see langword="true"/> only for explicit exclusive recovery/sealing of an
    /// <see cref="LargeFileState.UnsealedOversizedRecovery"/> (<c>Astra C1</c>) ACCDB.
    /// </summary>
    public LargeFileSealOutcome Execute(
        ILargeFileSealOperations operations,
        bool allowUnsealedOversizedRecoverySeal = false)
    {
        ArgumentNullException.ThrowIfNull(operations);

        if (IsQuarantined)
        {
            return Outcome(
                LargeFileSealOutcomeKind.SealFlushUncertain,
                error: null,
                detail: "Session is quarantined after an uncertain Page 0 seal flush; fresh exclusive inspection is required.");
        }

        if (State == LargeFileSealState.Sealed && IsSealDurablyFlushed)
        {
            return Outcome(LargeFileSealOutcomeKind.AlreadySealed, error: null, detail: null);
        }

        if (State != LargeFileSealState.Idle)
        {
            throw new InvalidOperationException($"LargeFileSealStateMachine cannot start Execute from terminal/active state {State}.");
        }

        // Phase 1.1: Quiesce local session and capture baseline FileIdentity.
        TransitionTo(LargeFileSealState.Quiescing);
        if (!operations.TryQuiesce(out FileIdentity baselineIdentity, out string? quiesceFailure))
        {
            TransitionTo(LargeFileSealState.AbortedBeforeSeal);
            return Outcome(LargeFileSealOutcomeKind.QuiesceFailed, error: null, detail: quiesceFailure ?? "Quiesce failed.");
        }

        // Phase 1.2: Acquire exclusive OS admission (FILE_SHARE_NONE / exclusive F_OFD_SETLK whole-file gate).
        TransitionTo(LargeFileSealState.AcquiringExclusive);
        ExclusiveAcquireResult acquire = operations.AcquireExclusive();
        if (acquire.Kind != ExclusiveAcquireKind.Acquired)
        {
            TransitionTo(LargeFileSealState.AbortedBeforeSeal);
            MutationError? err = acquire.Kind == ExclusiveAcquireKind.DeniedByPeer
                ? new MutationError(MutationError.ExclusiveAccessRequired, MutationErrorSource.Database)
                : null;
            return Outcome(
                acquire.Kind == ExclusiveAcquireKind.DeniedByPeer
                    ? LargeFileSealOutcomeKind.ExclusiveDenied
                    : LargeFileSealOutcomeKind.ExclusiveAcquireFailed,
                error: err,
                detail: acquire.Detail ?? "Exclusive OS file admission failed.");
        }

        bool exclusiveHeld = true;
        try
        {
            // Phase 1.3: Re-verify file identity under exclusive ownership and read authoritative Page 0 + state.
            TransitionTo(LargeFileSealState.VerifyingIdentity);
            if (!operations.TryVerifyExclusiveIdentityAndReadState(
                    out FileIdentity exclusiveIdentity,
                    out byte[] page0,
                    out ulong extentPages,
                    out bool hasLargeFileProperty,
                    out string? verifyFailure))
            {
                ReleaseExclusive(operations, ref exclusiveHeld);
                TransitionTo(LargeFileSealState.AbortedBeforeSeal);
                return Outcome(LargeFileSealOutcomeKind.IdentityMismatch, error: null, detail: verifyFailure ?? "Exclusive identity verification failed.");
            }

            if (exclusiveIdentity != baselineIdentity)
            {
                ReleaseExclusive(operations, ref exclusiveHeld);
                TransitionTo(LargeFileSealState.AbortedBeforeSeal);
                return Outcome(
                    LargeFileSealOutcomeKind.IdentityMismatch,
                    error: null,
                    detail: $"File identity changed between quiesce ({baselineIdentity}) and exclusive admission ({exclusiveIdentity}); aborted before seal.");
            }

            LargeFileAdmissionDecision decision = LargeFileAdmissionPolicy.Evaluate(page0, extentPages, hasLargeFileProperty, _d);
            if (!decision.IsProfileAdmitted || decision.Profile is null || !decision.Profile.IsAce)
            {
                ReleaseExclusive(operations, ref exclusiveHeld);
                TransitionTo(LargeFileSealState.AbortedBeforeSeal);
                return Outcome(
                    LargeFileSealOutcomeKind.NotEligible,
                    error: new MutationError(MutationError.InvalidArgument, MutationErrorSource.Database),
                    detail: decision.FailureDetail ?? "Only valid ACE ACCDB files can be sealed for Large-File Mode.");
            }

            if (decision.State == LargeFileState.LargeActive)
            {
                if (!decision.AllowsSharedReadWrite || !decision.AllowsExclusiveRecoveryAndSeal)
                {
                    ReleaseExclusive(operations, ref exclusiveHeld);
                    TransitionTo(LargeFileSealState.AbortedBeforeSeal);
                    return Outcome(
                        LargeFileSealOutcomeKind.NotEligible,
                        error: new MutationError(MutationError.InvalidArgument, MutationErrorSource.Database),
                        detail: decision.FailureDetail ?? $"Sealed database extent {extentPages} exceeds the 64 GiB ({LargeFileMode.LargeFileMaxPages}-page) ceiling.");
                }
                // Already durably sealed on disk within 64 GiB: adopt monotonically, reopen shared, and rebase fresh base.
                IsSealDurablyFlushed = true;
                return CompletePostSeal(operations, ref exclusiveHeld, LargeFileSealOutcomeKind.AlreadySealed);
            }

            bool eligible = decision.State == LargeFileState.LargeCapable
                || (allowUnsealedOversizedRecoverySeal && decision.State == LargeFileState.UnsealedOversizedRecovery && decision.AllowsExclusiveRecoveryAndSeal);
            if (!eligible)
            {
                ReleaseExclusive(operations, ref exclusiveHeld);
                TransitionTo(LargeFileSealState.AbortedBeforeSeal);
                return Outcome(
                    LargeFileSealOutcomeKind.NotEligible,
                    error: new MutationError(MutationError.InvalidArgument, MutationErrorSource.Database),
                    detail: $"Database state {decision.State} is not eligible for Phase 1 sealing (allowUnsealedOversizedRecoverySeal={allowUnsealedOversizedRecoverySeal}).");
            }

            // Phase 1.4: Monotonic single-page Page 0 seal write + durable Flush().
            TransitionTo(LargeFileSealState.FlushingSeal);
            byte[] sealedPage0 = page0.ToArray();
            if (!DatabaseHeader.TrySetLargeFileSeal(sealedPage0, _d, out string? sealFormatFailure))
            {
                ReleaseExclusive(operations, ref exclusiveHeld);
                TransitionTo(LargeFileSealState.AbortedBeforeSeal);
                return Outcome(LargeFileSealOutcomeKind.NotEligible, error: null, detail: sealFormatFailure);
            }

            SealFlushResult flushResult = operations.WriteAndFlushSealedPage0(sealedPage0);
            if (flushResult.Kind == SealFlushKind.WriteFailedBeforeSubmit)
            {
                ReleaseExclusive(operations, ref exclusiveHeld);
                TransitionTo(LargeFileSealState.AbortedBeforeSeal);
                return Outcome(
                    LargeFileSealOutcomeKind.WriteFailedBeforeSeal,
                    error: null,
                    detail: flushResult.Detail ?? "Page 0 seal write failed before submission; bit 0x80 remains clear.");
            }
            if (flushResult.Kind == SealFlushKind.FlushFailedUncertain)
            {
                IsQuarantined = true;
                ReleaseExclusive(operations, ref exclusiveHeld);
                TransitionTo(LargeFileSealState.FailedAfterSeal);
                return Outcome(
                    LargeFileSealOutcomeKind.SealFlushUncertain,
                    error: null,
                    detail: flushResult.Detail ?? "Page 0 seal durable flush failed; session quarantined with uncertain on-disk seal state.");
            }

            // Monotonic durability boundary crossed: bit 0x80 is now permanently durable on disk.
            IsSealDurablyFlushed = true;
            return CompletePostSeal(operations, ref exclusiveHeld, LargeFileSealOutcomeKind.Sealed);
        }
        finally
        {
            if (exclusiveHeld)
            {
                ReleaseExclusive(operations, ref exclusiveHeld);
            }
        }
    }

    /// <summary>
    /// Record that the business transaction that triggered Phase 1 sealing rolled back in Phase 2.
    /// Per <c>Astra C2</c>, rolling back the triggering business transaction NEVER clears Page 0 bit <c>0x80</c>:
    /// the database stays cleanly in <see cref="LargeFileSealState.Sealed"/> (<see cref="LargeFileState.LargeActive"/>).
    /// </summary>
    public void NotifyTriggeringTransactionRolledBack()
    {
        if (!IsSealDurablyFlushed || State != LargeFileSealState.Sealed)
        {
            throw new InvalidOperationException($"Cannot record post-seal transaction rollback in state {State} (IsSealDurablyFlushed={IsSealDurablyFlushed}).");
        }
        TriggeringTransactionRollbacksAfterSeal++;
    }

    private LargeFileSealOutcome CompletePostSeal(
        ILargeFileSealOperations operations,
        ref bool exclusiveHeld,
        LargeFileSealOutcomeKind successKind)
    {
        // Phase 1.5: Transition from exclusive admission back to shared admission.
        TransitionTo(LargeFileSealState.ReopeningShared);
        if (!operations.TryReopenShared(out string? reopenFailure))
        {
            ReleaseExclusive(operations, ref exclusiveHeld);
            TransitionTo(LargeFileSealState.FailedAfterSeal);
            return Outcome(
                LargeFileSealOutcomeKind.SharedReopenFailedAfterSeal,
                error: null,
                detail: reopenFailure ?? "Page 0 bit 0x80 is durably sealed on disk, but reopening shared access failed.");
        }
        exclusiveHeld = false;

        // Phase 1.6: Rebase local cache / session base over the freshly sealed Page 0.
        TransitionTo(LargeFileSealState.RebasingFreshBase);
        if (!operations.TryRebaseFreshBase(out string? rebaseFailure))
        {
            TransitionTo(LargeFileSealState.FailedAfterSeal);
            return Outcome(
                LargeFileSealOutcomeKind.RebaseFailedAfterSeal,
                error: null,
                detail: rebaseFailure ?? "Page 0 bit 0x80 is durably sealed on disk, but rebasing the fresh base failed.");
        }

        TransitionTo(LargeFileSealState.Sealed);
        return Outcome(successKind, error: null, detail: null);
    }

    private static void ReleaseExclusive(ILargeFileSealOperations operations, ref bool exclusiveHeld)
    {
        if (exclusiveHeld)
        {
            exclusiveHeld = false;
            operations.ReleaseExclusiveIfHeld();
        }
    }

    private void TransitionTo(LargeFileSealState next)
    {
        State = next;
        _transitions.Add(next);
    }

    private LargeFileSealOutcome Outcome(LargeFileSealOutcomeKind kind, MutationError? error, string? detail) =>
        new(kind, State, IsSealDurablyFlushed, IsQuarantined, error, detail, [.. _transitions]);
}
