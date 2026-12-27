using System.Collections.ObjectModel;

using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Foundation;

namespace CalcDb.Sql.LinkedSource;

/// <summary>
/// Attributable participant outcome inside multi-participant transaction coordination
/// (II-14 §18, T-PLAT-34; internal evidence states, not new DAO errors).
/// </summary>
public enum SourceParticipantOutcome : byte
{
    NotSubmitted = 0,
    SubmittedWithAcceptedIdentity = 1,
    Succeeded = 2,
    FailedWithKnownEffect = 3,
    Unresolved = 4,
}

/// <summary>Local native participant outcome in <see cref="MultiParticipantLedgerReceipt"/>.</summary>
public enum LocalParticipantDisposition : byte
{
    NotEnlisted = 0,
    Committed = 1,
    RolledBack = 2,
    FailedBeforeEffects = 3,
    Unresolved = 4,
}

/// <summary>Combined outcome across local and linked participants (II-14 §18, T-PLAT-34).</summary>
public enum MultiParticipantCommitOutcome : byte
{
    AllCommitted = 0,
    AllRolledBack = 1,
    PartialOrMixedOutcome = 2,
    UnresolvedRequiresObservation = 3,
    RefusedCapability = 4,
}

/// <summary>Host runtime environment used for explicit transport/driver admission checks (II-14 §18, T-PLAT-35).</summary>
public enum HostTransportEnvironment : byte
{
    DesktopNative = 0,
    DesktopWithOdbc = 1,
    BrowserWasm32 = 2,
}

/// <summary>Long-value streaming state for owned cancellation and replay prevention (T-PLAT-36).</summary>
public enum SourceLvStreamState : byte
{
    NotStarted = 0,
    Fetching = 1,
    FetchedPrefix = 2,
    Updating = 3,
    Completed = 4,
    CanceledRetainingReceipt = 5,
}

/// <summary>
/// Adapter session key incorporating Workspace <c>IsolateODBCTrans</c> policy and credential identity
/// (II-14 §18, R-LINK-1 LINK-SESSION, <c>r-q-ado-misc/link-session-two-workspaces-own</c>,
/// <c>r-enc-link/session-two-workspaces</c>).
/// Never embeds raw secret bytes; native Access links isolate per Workspace regardless of <c>IsolateODBCTrans</c>.
/// </summary>
public sealed class SourceSessionKey : IEquatable<SourceSessionKey>
{
    public SourceSessionKey(
        SourceAdapterFamily adapterFamily,
        string resolvedSourceIdentity,
        bool isolateOdbcTrans,
        string workspaceIdentity,
        string credentialIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedSourceIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialIdentity);

        AdapterFamily = adapterFamily;
        ResolvedSourceIdentity = resolvedSourceIdentity;
        IsolateOdbcTrans = isolateOdbcTrans;
        WorkspaceIdentity = workspaceIdentity;
        CredentialIdentity = credentialIdentity;
    }

    public SourceAdapterFamily AdapterFamily { get; }

    public string ResolvedSourceIdentity { get; }

    public bool IsolateOdbcTrans { get; }

    public string WorkspaceIdentity { get; }

    public string CredentialIdentity { get; }

    /// <summary>
    /// Effective workspace scope for pooling: ODBC with <c>IsolateODBCTrans == false</c> shares across Workspaces
    /// when source and credential identities match; <c>IsolateODBCTrans == true</c> or native Access links isolate per Workspace.
    /// </summary>
    public string EffectiveWorkspaceScope =>
        AdapterFamily == SourceAdapterFamily.Odbc && !IsolateOdbcTrans
            ? "<shared-odbc-pool>"
            : WorkspaceIdentity;

    public bool Equals(SourceSessionKey? other)
    {
        if (other is null)
        {
            return false;
        }
        return AdapterFamily == other.AdapterFamily
            && string.Equals(ResolvedSourceIdentity, other.ResolvedSourceIdentity, StringComparison.OrdinalIgnoreCase)
            && string.Equals(EffectiveWorkspaceScope, other.EffectiveWorkspaceScope, StringComparison.OrdinalIgnoreCase)
            && string.Equals(CredentialIdentity, other.CredentialIdentity, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as SourceSessionKey);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(AdapterFamily);
        hc.Add(ResolvedSourceIdentity, StringComparer.OrdinalIgnoreCase);
        hc.Add(EffectiveWorkspaceScope, StringComparer.OrdinalIgnoreCase);
        hc.Add(CredentialIdentity, StringComparer.Ordinal);
        return hc.ToHashCode();
    }

    public override string ToString() =>
        $"Family={AdapterFamily};Source={ResolvedSourceIdentity};Scope={EffectiveWorkspaceScope};IsolateODBCTrans={IsolateOdbcTrans};CredentialId={CredentialIdentity}";
}

/// <summary>
/// Retained per-participant receipt in a multi-participant transaction (II-14 §18, T-PLAT-34).
/// <c>Database.Transactions</c> support is never treated as a distributed 2PC atomicity certificate.
/// </summary>
public sealed record SourceParticipantReceipt(
    string ParticipantId,
    string SourceIdentity,
    SourceSessionKey SessionKey,
    TransactionCapability Capabilities,
    SourceParticipantOutcome Outcome,
    long? AcceptedOperationId,
    long ObservedRowsAffected,
    int? FailureNumber,
    string? FailureDetail,
    string? SettlementNote,
    bool IsDisconnected)
{
    public bool SupportsDistributedAtomicity => false;
}

/// <summary>Snapshot produced by <see cref="MultiParticipantOutcomeLedger"/> across local and linked participants.</summary>
public sealed record MultiParticipantLedgerReceipt(
    MultiParticipantCommitOutcome OverallOutcome,
    LocalParticipantDisposition LocalDisposition,
    ResolutionOutcome? LocalResolution,
    IReadOnlyList<SourceParticipantReceipt> LinkedParticipants,
    bool IsDistributedAtomicityInferred,
    string EvidenceCitation);

/// <summary>
/// Attributable multi-participant transaction coordinator ledger (II-14 §18, T-PLAT-34,
/// <c>r-q2-ado-misc/link-txn-xproc</c>, <c>r-q-ado-misc/link-session-two-workspaces-own</c>).
/// Coordinates mixed native and linked participants without inventing a private coordinator database,
/// without inferring distributed 2PC from <c>Database.Transactions</c>, and without retrying accepted lost-reply mutations.
/// </summary>
public sealed class MultiParticipantOutcomeLedger
{
    private sealed class ParticipantEntry
    {
        public required string ParticipantId { get; init; }
        public required string SourceIdentity { get; init; }
        public required SourceSessionKey SessionKey { get; init; }
        public required TransactionCapability Capabilities { get; init; }
        public SourceParticipantOutcome Outcome { get; set; } = SourceParticipantOutcome.NotSubmitted;
        public long? AcceptedOperationId { get; set; }
        public long ObservedRowsAffected { get; set; }
        public int? FailureNumber { get; set; }
        public string? FailureDetail { get; set; }
        public string? SettlementNote { get; set; }
        public bool IsDisconnected { get; set; }
        public bool ReplyLostAfterAccept { get; set; }
        public bool RolledBackConfirmed { get; set; }
        public int EnlistedDepth { get; init; }
        public int? SubmittedDepth { get; set; }
    }

    private readonly Dictionary<string, ParticipantEntry> _participants = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];
    private readonly TransactionCoordinator? _localCoordinator;
    private int _nestingDepth;

    public MultiParticipantOutcomeLedger(TransactionCoordinator? localCoordinator = null)
    {
        _localCoordinator = localCoordinator;
    }

    public int NestingDepth => _nestingDepth;

    public bool HasUnresolvedParticipant => _participants.Values.Any(static p => p.Outcome == SourceParticipantOutcome.Unresolved);

    public void EnlistParticipant(string participantId, SourceBinding binding, SourceSessionKey sessionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(sessionKey);

        if (_participants.ContainsKey(participantId))
        {
            throw new InvalidOperationException($"Participant '{participantId}' is already enlisted.");
        }

        _participants[participantId] = new ParticipantEntry
        {
            ParticipantId = participantId,
            SourceIdentity = binding.ResolvedSourceIdentity,
            SessionKey = sessionKey,
            Capabilities = binding.Capabilities.Transaction,
            EnlistedDepth = _nestingDepth,
        };
        _order.Add(participantId);
    }

    /// <summary>
    /// Begin a transaction scope across enlisted participants; checks <see cref="TransactionCapability.SupportsNesting"/>
    /// (II-14 §18: ODBC access through ACE restricts nesting when <c>SupportsNesting == false</c>).
    /// </summary>
    public bool TryBeginTransaction(out SqlFailure? failure)
    {
        if (_nestingDepth > 0)
        {
            foreach (string id in _order)
            {
                ParticipantEntry entry = _participants[id];
                if (entry.Capabilities.SupportsTransactions && !entry.Capabilities.SupportsNesting)
                {
                    failure = SqlFailure.Open(
                        SqlPhase.Execute,
                        "NotModelled.LinkedSource.NestedTransactionUnsupported",
                        $"Linked participant '{id}' ({entry.SessionKey.AdapterFamily}) does not support nested transactions.");
                    return false;
                }
            }
        }

        if (_localCoordinator is not null)
        {
            // II-08 / II-14 §18 (BUG-CRB-037): surface deferred-close flush refusals cleanly as SqlFailure.Open instead of throwing.
            if (_localCoordinator.BeginTrans(out MutationOpen open, out string? reason) is { } mutErr)
            {
                failure = SqlFailure.Ace(SqlPhase.Execute, mutErr.Number, mutErr.Argument ?? mutErr.Describe());
                return false;
            }
            if (open != MutationOpen.None)
            {
                string detail = reason ?? open.ToString();
                string name = detail.StartsWith("NotModelled.", StringComparison.Ordinal)
                    ? detail.Split(':')[0].Trim()
                    : "NotModelled.BeginTrans." + open;
                failure = SqlFailure.Open(SqlPhase.Execute, name, detail);
                return false;
            }
        }

        _nestingDepth++;
        failure = null;
        return true;
    }

    public void MarkSubmitted(string participantId, long acceptedOperationId, long provisionalRowsAffected = 0)
    {
        ParticipantEntry entry = Require(participantId);
        if (entry.Outcome == SourceParticipantOutcome.Unresolved)
        {
            throw new InvalidOperationException($"Participant '{participantId}' is Unresolved and cannot be resubmitted before explicit observation settles it (T-PLAT-34).");
        }
        entry.AcceptedOperationId = acceptedOperationId;
        entry.ObservedRowsAffected = provisionalRowsAffected;
        entry.Outcome = SourceParticipantOutcome.SubmittedWithAcceptedIdentity;
        entry.RolledBackConfirmed = false;
        entry.SubmittedDepth = _nestingDepth;
    }

    public void RecordCommitSuccess(string participantId, long rowsAffected = 0, string? note = null)
    {
        ParticipantEntry entry = Require(participantId);
        if (entry.Outcome == SourceParticipantOutcome.Unresolved)
        {
            throw new InvalidOperationException($"Participant '{participantId}' is Unresolved; settle it via TrySettleUnresolvedFromObservation instead of overwriting its outcome (T-PLAT-34).");
        }
        entry.ObservedRowsAffected = rowsAffected;
        entry.Outcome = SourceParticipantOutcome.Succeeded;
        entry.RolledBackConfirmed = false;
        entry.SettlementNote = note ?? "Committed";
    }

    public void RecordCommitFailureWithKnownEffect(
        string participantId,
        int? failureNumber,
        string failureDetail,
        long observedRowsAffected = 0)
    {
        ParticipantEntry entry = Require(participantId);
        if (entry.Outcome == SourceParticipantOutcome.Unresolved)
        {
            throw new InvalidOperationException($"Participant '{participantId}' is Unresolved; settle it via TrySettleUnresolvedFromObservation instead of overwriting its outcome (T-PLAT-34).");
        }
        entry.FailureNumber = failureNumber;
        entry.FailureDetail = failureDetail;
        entry.ObservedRowsAffected = observedRowsAffected;
        entry.Outcome = SourceParticipantOutcome.FailedWithKnownEffect;
        entry.RolledBackConfirmed = false;
        entry.SettlementNote = "FailedWithKnownEffect";
    }

    /// <summary>
    /// Record a lost commit reply after the remote participant accepted the operation (II-14 §18, T-PLAT-34):
    /// transitions participant to <see cref="SourceParticipantOutcome.Unresolved"/> and permanently blocks
    /// automatic retry/replay.
    /// </summary>
    public void RecordLostReply(string participantId, string detail)
    {
        ParticipantEntry entry = Require(participantId);
        if (entry.Outcome != SourceParticipantOutcome.SubmittedWithAcceptedIdentity)
        {
            throw new InvalidOperationException($"Participant '{participantId}' must be in SubmittedWithAcceptedIdentity before lost-reply transition (was {entry.Outcome}).");
        }
        entry.ReplyLostAfterAccept = true;
        entry.Outcome = SourceParticipantOutcome.Unresolved;
        entry.FailureDetail = detail;
        entry.SettlementNote = "Commit reply lost after accepted submission; outcome unresolved pending supported observation.";
    }

    /// <summary>
    /// Record a source disconnect (II-14 §18): a disconnected source cannot be declared rolled back merely
    /// because its local wrapper closed.
    /// </summary>
    public void RecordDisconnect(string participantId, string detail)
    {
        ParticipantEntry entry = Require(participantId);
        entry.IsDisconnected = true;
        if (entry.Outcome == SourceParticipantOutcome.Unresolved)
        {
            if (string.IsNullOrEmpty(entry.FailureDetail))
            {
                entry.FailureDetail = detail;
            }
            return;
        }
        entry.FailureDetail = detail;
        if (entry.Outcome == SourceParticipantOutcome.SubmittedWithAcceptedIdentity)
        {
            entry.Outcome = SourceParticipantOutcome.Unresolved;
            entry.SettlementNote = "Source disconnected after accepted submission; cannot be declared rolled back.";
        }
        else if (entry.Outcome == SourceParticipantOutcome.NotSubmitted)
        {
            entry.Outcome = SourceParticipantOutcome.FailedWithKnownEffect;
            entry.SettlementNote = "Source disconnected before submission.";
        }
    }

    /// <summary>
    /// Refuses retrying an accepted mutation after a lost commit reply (II-14 §18, The Plan §2.3).
    /// </summary>
    public bool TryRetryLostReply(string participantId, out string refusalReason)
    {
        ParticipantEntry entry = Require(participantId);
        if (entry.ReplyLostAfterAccept || entry.Outcome == SourceParticipantOutcome.Unresolved)
        {
            refusalReason =
                $"NotModelled.LinkedSource.NoAutomaticReplayAfterLostReply: participant '{participantId}' " +
                $"(op={entry.AcceptedOperationId?.ToString() ?? "<none>"}) is Unresolved after lost reply; retrying might duplicate the mutation.";
            return false;
        }
        refusalReason = "Participant does not have an unresolved lost-reply operation.";
        return false;
    }

    /// <summary>
    /// Settle an <see cref="SourceParticipantOutcome.Unresolved"/> participant only when an explicit
    /// supported observation proves whether the accepted operation committed or rolled back.
    /// </summary>
    public bool TrySettleUnresolvedFromObservation(string participantId, bool observedCommitted, string observationNote)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observationNote);
        ParticipantEntry entry = Require(participantId);
        if (entry.Outcome != SourceParticipantOutcome.Unresolved)
        {
            return false;
        }
        entry.Outcome = observedCommitted
            ? SourceParticipantOutcome.Succeeded
            : SourceParticipantOutcome.FailedWithKnownEffect;
        entry.RolledBackConfirmed = false;
        entry.SettlementNote = observationNote;
        return true;
    }

    /// <summary>
    /// Roll back local and transactional linked participants while preserving truthful outcomes for
    /// nontransactional, already-committed, unconfirmed, or disconnected sources (II-14 §18, T-PLAT-34, BUG-CRB-042).
    /// Requires explicit per-participant rollback confirmation; a null handler or throwing handler marks the
    /// transactional participant <see cref="SourceParticipantOutcome.Unresolved"/>.
    /// </summary>
    public MultiParticipantLedgerReceipt RollbackAll(
        Action<string>? rollbackTransactionalSource = null,
        LocalParticipantDisposition? simulatedLocalDisposition = null) =>
        RollbackAllCore(
            rollbackTransactionalSource is null
                ? null
                : id =>
                {
                    rollbackTransactionalSource(id);
                    return true;
                },
            simulatedLocalDisposition);

    /// <summary>
    /// Roll back local and transactional linked participants using an explicit confirmation callback returning
    /// <see langword="true"/> only when the transactional participant confirmed rollback (II-14 §18, T-PLAT-34, BUG-CRB-042).
    /// Returning <see langword="false"/> or throwing transitions the participant to <see cref="SourceParticipantOutcome.Unresolved"/>.
    /// </summary>
    public MultiParticipantLedgerReceipt RollbackAll(
        Func<string, bool> confirmTransactionalRollback,
        LocalParticipantDisposition? simulatedLocalDisposition = null)
    {
        ArgumentNullException.ThrowIfNull(confirmTransactionalRollback);
        return RollbackAllCore(confirmTransactionalRollback, simulatedLocalDisposition);
    }

    private MultiParticipantLedgerReceipt RollbackAllCore(
        Func<string, bool>? confirmTransactionalRollback,
        LocalParticipantDisposition? simulatedLocalDisposition)
    {
        ResolutionOutcome? localRes = null;
        LocalParticipantDisposition localDisp;
        if (_localCoordinator is not null && _localCoordinator.Depth > 0)
        {
            localRes = _localCoordinator.Rollback();
            localDisp = localRes.Value.Succeeded
                ? LocalParticipantDisposition.RolledBack
                : LocalParticipantDisposition.Unresolved;
        }
        else
        {
            localDisp = simulatedLocalDisposition ?? LocalParticipantDisposition.RolledBack;
        }

        int rollingBackDepth = _nestingDepth;
        if (_nestingDepth > 0)
        {
            _nestingDepth--;
        }

        bool anyNonRolledBackEffect = false;
        bool anyUnresolved = false;

        foreach (string id in _order)
        {
            ParticipantEntry entry = _participants[id];
            // II-14 §18 (T-PLAT-34): when rolling back a nested transaction level (> 1), scope rollback strictly
            // to participants enlisted or submitted at the rolled-back level so outer-level participants stay active.
            if (rollingBackDepth > 1
                && entry.EnlistedDepth < rollingBackDepth
                && (entry.SubmittedDepth is null || entry.SubmittedDepth.Value < rollingBackDepth))
            {
                continue;
            }
            if (entry.Outcome == SourceParticipantOutcome.Unresolved
                || (entry.IsDisconnected && entry.Outcome == SourceParticipantOutcome.SubmittedWithAcceptedIdentity))
            {
                anyUnresolved = true;
                entry.Outcome = SourceParticipantOutcome.Unresolved;
                entry.SettlementNote ??= "Disconnected or lost-reply source cannot be declared rolled back.";
                continue;
            }

            if (entry.Outcome == SourceParticipantOutcome.FailedWithKnownEffect)
            {
                anyNonRolledBackEffect = true;
                entry.SettlementNote ??= "Previously accepted external effect remains; local rollback cannot undo source effect.";
                continue;
            }

            if (!entry.Capabilities.SupportsTransactions)
            {
                if (entry.Outcome is SourceParticipantOutcome.SubmittedWithAcceptedIdentity or SourceParticipantOutcome.Succeeded)
                {
                    anyNonRolledBackEffect = true;
                    entry.Outcome = SourceParticipantOutcome.FailedWithKnownEffect;
                    entry.SettlementNote = "LocalRollbackCannotUndoNontransactionalSource: source does not support transactions; prior accepted effect remains.";
                }
                continue;
            }

            if (entry.Outcome == SourceParticipantOutcome.Succeeded)
            {
                if (entry.RolledBackConfirmed)
                {
                    continue;
                }
                anyNonRolledBackEffect = true;
                entry.Outcome = SourceParticipantOutcome.FailedWithKnownEffect;
                entry.SettlementNote = "AlreadyCommittedParticipantCannotBeRolledBack: linked participant already committed before local rollback.";
                continue;
            }

            if (entry.Outcome == SourceParticipantOutcome.SubmittedWithAcceptedIdentity)
            {
                if (confirmTransactionalRollback is null)
                {
                    anyUnresolved = true;
                    entry.Outcome = SourceParticipantOutcome.Unresolved;
                    entry.FailureDetail = "No rollback confirmation handler provided for transactional linked participant.";
                    entry.SettlementNote = "RollbackConfirmationMissing: transactional linked participant cannot be declared rolled back without explicit rollback confirmation.";
                    continue;
                }

                bool confirmed;
                try
                {
                    confirmed = confirmTransactionalRollback(id);
                }
                catch (Exception ex)
                {
                    anyUnresolved = true;
                    entry.Outcome = SourceParticipantOutcome.Unresolved;
                    entry.FailureDetail = ex.Message;
                    entry.SettlementNote = "RollbackFailed: transactional linked participant rollback threw; outcome unresolved pending observation.";
                    continue;
                }

                if (!confirmed)
                {
                    anyUnresolved = true;
                    entry.Outcome = SourceParticipantOutcome.Unresolved;
                    entry.FailureDetail = "Transactional linked participant did not confirm rollback.";
                    entry.SettlementNote = "RollbackUnconfirmed: transactional linked participant did not confirm rollback; outcome unresolved pending observation.";
                    continue;
                }

                entry.Outcome = SourceParticipantOutcome.Succeeded;
                entry.RolledBackConfirmed = true;
                entry.SettlementNote = "Transactional linked participant rolled back.";
            }
        }

        MultiParticipantCommitOutcome overall = anyUnresolved || localDisp == LocalParticipantDisposition.Unresolved
            ? MultiParticipantCommitOutcome.UnresolvedRequiresObservation
            : anyNonRolledBackEffect || localDisp != LocalParticipantDisposition.RolledBack
                ? MultiParticipantCommitOutcome.PartialOrMixedOutcome
                : MultiParticipantCommitOutcome.AllRolledBack;

        return BuildReceipt(overall, localDisp, localRes);
    }

    /// <summary>
    /// Settle commit across local and linked participants, retaining per-participant receipts without
    /// assuming distributed two-phase commit atomicity (II-14 §18, T-PLAT-34).
    /// </summary>
    public MultiParticipantLedgerReceipt SettleCommit(
        LocalParticipantDisposition? simulatedLocalDisposition = null)
    {
        ResolutionOutcome? localRes = null;
        LocalParticipantDisposition localDisp;
        if (_localCoordinator is not null && _localCoordinator.Depth > 0)
        {
            localRes = _localCoordinator.CommitTrans();
            localDisp = localRes.Value.Succeeded
                ? LocalParticipantDisposition.Committed
                : LocalParticipantDisposition.Unresolved;
        }
        else
        {
            localDisp = simulatedLocalDisposition ?? LocalParticipantDisposition.Committed;
        }

        if (_nestingDepth > 0)
        {
            _nestingDepth--;
        }

        bool allLinkedSucceeded = true;
        bool anyUnresolved = false;
        foreach (string id in _order)
        {
            ParticipantEntry entry = _participants[id];
            if (entry.Outcome == SourceParticipantOutcome.NotSubmitted)
            {
                continue;
            }
            if (entry.Outcome == SourceParticipantOutcome.Unresolved
                || (entry.IsDisconnected && entry.Outcome == SourceParticipantOutcome.SubmittedWithAcceptedIdentity))
            {
                anyUnresolved = true;
                allLinkedSucceeded = false;
                entry.Outcome = SourceParticipantOutcome.Unresolved;
                entry.SettlementNote ??= "Disconnected or lost-reply participant commit outcome is unresolved.";
            }
            else if (entry.Outcome != SourceParticipantOutcome.Succeeded || entry.RolledBackConfirmed)
            {
                allLinkedSucceeded = false;
            }
        }

        MultiParticipantCommitOutcome overall = anyUnresolved || localDisp == LocalParticipantDisposition.Unresolved
            ? MultiParticipantCommitOutcome.UnresolvedRequiresObservation
            : (localDisp == LocalParticipantDisposition.Committed && allLinkedSucceeded)
                ? MultiParticipantCommitOutcome.AllCommitted
                : MultiParticipantCommitOutcome.PartialOrMixedOutcome;

        return BuildReceipt(overall, localDisp, localRes);
    }

    public MultiParticipantLedgerReceipt Snapshot(LocalParticipantDisposition localDisposition = LocalParticipantDisposition.NotEnlisted)
    {
        MultiParticipantCommitOutcome overall = HasUnresolvedParticipant
            ? MultiParticipantCommitOutcome.UnresolvedRequiresObservation
            : MultiParticipantCommitOutcome.PartialOrMixedOutcome;
        return BuildReceipt(overall, localDisposition, null);
    }

    private MultiParticipantLedgerReceipt BuildReceipt(
        MultiParticipantCommitOutcome overall,
        LocalParticipantDisposition localDisp,
        ResolutionOutcome? localRes)
    {
        var list = new List<SourceParticipantReceipt>(_order.Count);
        foreach (string id in _order)
        {
            ParticipantEntry e = _participants[id];
            list.Add(new SourceParticipantReceipt(
                e.ParticipantId,
                e.SourceIdentity,
                e.SessionKey,
                e.Capabilities,
                e.Outcome,
                e.AcceptedOperationId,
                e.ObservedRowsAffected,
                e.FailureNumber,
                e.FailureDetail,
                e.SettlementNote,
                e.IsDisconnected));
        }
        return new MultiParticipantLedgerReceipt(
            overall,
            localDisp,
            localRes,
            new ReadOnlyCollection<SourceParticipantReceipt>(list),
            IsDistributedAtomicityInferred: false,
            EvidenceCitation: "II-14 §18 T-PLAT-34; r-q2-ado-misc/link-txn-xproc; r-q-ado-misc/link-session-two-workspaces-own");
    }

    private ParticipantEntry Require(string participantId)
    {
        if (!_participants.TryGetValue(participantId, out ParticipantEntry? entry))
        {
            throw new KeyNotFoundException($"Participant '{participantId}' is not enlisted in this ledger.");
        }
        return entry;
    }
}

/// <summary>
/// Retained receipt for a linked long-value fetch or update cancelled after external effects (II-14 §18, T-PLAT-36).
/// Reconnect or reprepare must never replay an unknown mutation once external effects were accepted.
/// </summary>
public sealed record SourceLvReceipt(
    long OperationId,
    string SourceIdentity,
    bool IsWriteMutation,
    long BytesTransferred,
    int ChunksAccepted,
    string? ExternalMutationIdentity,
    bool ReplayBlocked,
    DateTimeOffset CapturedUtc);

/// <summary>
/// Owned cancellation, drain, and LV receipt tracker for an in-flight source operation (II-14 §18, T-PLAT-36):
/// cancellation never disposes an in-flight session, never runs under an engine latch, and retains accepted
/// LV fetch/update receipts against replay.
/// </summary>
public sealed class CancellableSourceOperation
{
    private readonly Lock _sync = new();
    private bool _cancellationRequested;
    private bool _sessionRetained = true;
    private bool _drained;
    private SourceLvStreamState _lvState = SourceLvStreamState.NotStarted;
    private SourceLvReceipt? _lvReceipt;

    public CancellableSourceOperation(SourceOperation operation, string sourceIdentity, bool isWriteMutation)
    {
        Operation = operation ?? throw new ArgumentNullException(nameof(operation));
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceIdentity);
        SourceIdentity = sourceIdentity;
        IsWriteMutation = isWriteMutation;
    }

    public SourceOperation Operation { get; }

    public string SourceIdentity { get; }

    public bool IsWriteMutation { get; }

    public bool CancellationRequested
    {
        get { lock (_sync) return _cancellationRequested; }
    }

    /// <summary>Remains true across cancellation until <see cref="DrainAndRelease"/> finishes cleanly.</summary>
    public bool SessionRetained
    {
        get { lock (_sync) return _sessionRetained; }
    }

    public bool IsDrained
    {
        get { lock (_sync) return _drained; }
    }

    public SourceLvStreamState LvState
    {
        get { lock (_sync) return _lvState; }
    }

    public SourceLvReceipt? RetainedLvReceipt
    {
        get { lock (_sync) return _lvReceipt; }
    }

    public bool IsReplayBlocked
    {
        get { lock (_sync) return _lvReceipt?.ReplayBlocked == true || Operation.AcceptedExternalEffect; }
    }

    public void BeginLvStream()
    {
        lock (_sync)
        {
            Operation.MarkSubmitted();
            _lvState = IsWriteMutation ? SourceLvStreamState.Updating : SourceLvStreamState.Fetching;
        }
    }

    public void RecordAcceptedLvEffect(long bytesTransferred, int chunksAccepted, string? externalMutationIdentity = null)
    {
        lock (_sync)
        {
            Operation.RecordProgress(rowsObservedDelta: 0, bytesTransferredDelta: bytesTransferred, externalEffectAccepted: true);
            _lvState = _cancellationRequested
                ? SourceLvStreamState.CanceledRetainingReceipt
                : IsWriteMutation
                    ? SourceLvStreamState.Updating
                    : SourceLvStreamState.FetchedPrefix;
            _lvReceipt = new SourceLvReceipt(
                Operation.OperationId,
                SourceIdentity,
                IsWriteMutation,
                Operation.BytesTransferred,
                chunksAccepted,
                externalMutationIdentity,
                ReplayBlocked: true,
                PortableClock.UtcNow);
        }
    }

    /// <summary>
    /// Request cancellation of the in-flight operation without disposing its session.
    /// Accepted external LV receipts survive and block replay.
    /// </summary>
    public void RequestCancel(string reason = "Operation canceled by caller.")
    {
        lock (_sync)
        {
            _cancellationRequested = true;
            if (_lvReceipt is not null || Operation.AcceptedExternalEffect)
            {
                _lvState = SourceLvStreamState.CanceledRetainingReceipt;
                _lvReceipt ??= new SourceLvReceipt(
                    Operation.OperationId,
                    SourceIdentity,
                    IsWriteMutation,
                    Operation.BytesTransferred,
                    0,
                    null,
                    ReplayBlocked: true,
                    PortableClock.UtcNow);
            }
            Operation.MarkCanceled(reason);
            // Critically: _sessionRetained stays true until DrainAndRelease completes outside latches!
        }
    }

    /// <summary>
    /// Drain and release the session once the source operation has actually finished or drained.
    /// </summary>
    public bool DrainAndRelease(bool externalDrainCompleted)
    {
        lock (_sync)
        {
            if (!externalDrainCompleted)
            {
                return false;
            }
            _drained = true;
            _sessionRetained = false;
            Operation.SettlementGrant?.MarkSettled();
            return true;
        }
    }

    /// <summary>
    /// Reconnect/reprepare guard (T-PLAT-36): refuses replay once an LV fetch/update accepted external effects.
    /// </summary>
    public bool TryPrepareReplay(out string? refusalReason)
    {
        lock (_sync)
        {
            if (_lvReceipt?.ReplayBlocked == true || Operation.AcceptedExternalEffect)
            {
                refusalReason =
                    $"NotModelled.LinkedSource.ReplayBlockedAfterExternalEffect: operation {Operation.OperationId} on '{SourceIdentity}' " +
                    $"retains accepted LV receipt (bytes={_lvReceipt?.BytesTransferred ?? Operation.BytesTransferred}, " +
                    $"chunks={_lvReceipt?.ChunksAccepted ?? 0}, write={IsWriteMutation}) and cannot be replayed (II-14 §18, T-PLAT-36).";
                return false;
            }
            refusalReason = null;
            return true;
        }
    }
}

/// <summary>Result of admitting a linked-source route against host transport, driver availability, and credentials (T-PLAT-35).</summary>
public sealed record LinkedSourceAdmissionResult(
    bool Admitted,
    SourceSettlementGrant? SettlementGrant,
    SqlFailure? Failure,
    bool IsUnsupportedCapability)
{
    public NotSupportedException? ToNotSupportedException() =>
        IsUnsupportedCapability && Failure is not null ? new NotSupportedException(Failure.Message) : null;
}

/// <summary>
/// Explicit host/route capability admission for linked sources (II-14 §18, T-PLAT-35):
/// returns truthful <see cref="NotSupportedException"/> / <c>NotModelled.LinkedSource.*</c> failures
/// for browser/wasm32 without a host broker, missing desktop drivers, or revoked credentials.
/// </summary>
public static class LinkedSourceRouteAdmission
{
    public static LinkedSourceAdmissionResult Admit(
        LinkDefinition link,
        SourceCapabilities capabilities,
        SourceCredentialLease? credentialLease,
        HostTransportEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(capabilities);

        if (environment == HostTransportEnvironment.BrowserWasm32
            && (capabilities.AdapterFamily != SourceAdapterFamily.HostBroker
                || capabilities.Availability == SourceAdapterAvailability.BrowserHostBrokerRequired))
        {
            var failure = SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.LinkedSource.BrowserBrokerRequired",
                $"Linked source '{link.LocalTableName}' ({capabilities.AdapterFamily}) is not supported in browser wasm32 without an explicit host broker capability (T-PLAT-35).");
            return new LinkedSourceAdmissionResult(false, null, failure, IsUnsupportedCapability: true);
        }

        if (environment == HostTransportEnvironment.DesktopNative
            && capabilities.AdapterFamily == SourceAdapterFamily.Odbc)
        {
            var failure = SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.LinkedSource.OdbcRequiresDesktopWithOdbc",
                $"Linked ODBC source '{link.LocalTableName}' is unavailable in DesktopNative environment without ODBC driver transport (T-PLAT-35).");
            return new LinkedSourceAdmissionResult(false, null, failure, IsUnsupportedCapability: true);
        }

        if (capabilities.Availability == SourceAdapterAvailability.MissingDriver)
        {
            var failure = SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.LinkedSource.MissingDriver",
                capabilities.AvailabilityDetail ?? $"Required driver for linked source '{link.LocalTableName}' is not installed (T-PLAT-35).");
            return new LinkedSourceAdmissionResult(false, null, failure, IsUnsupportedCapability: true);
        }

        if (capabilities.Availability != SourceAdapterAvailability.Available)
        {
            var failure = SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.LinkedSource.UnsupportedRoute",
                capabilities.AvailabilityDetail ?? $"Linked source route '{capabilities.AdapterFamily}' is unavailable (T-PLAT-35).");
            return new LinkedSourceAdmissionResult(false, null, failure, IsUnsupportedCapability: true);
        }

        if (credentialLease is not null)
        {
            if (!credentialLease.TryAdmitNewOperation(out SourceSettlementGrant? grant, out string? refusal))
            {
                var failure = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.LinkedSource.CredentialRevoked",
                    $"Credential lease '{credentialLease.CredentialIdentity}' is revoked or disposed ({refusal}); new admission refused while accepted operations settle (T-PLAT-35).");
                return new LinkedSourceAdmissionResult(false, null, failure, IsUnsupportedCapability: false);
            }
            return new LinkedSourceAdmissionResult(true, grant, null, IsUnsupportedCapability: false);
        }

        return new LinkedSourceAdmissionResult(true, null, null, IsUnsupportedCapability: false);
    }
}
