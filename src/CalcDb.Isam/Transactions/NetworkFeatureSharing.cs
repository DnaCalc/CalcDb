using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Isam.Transactions;

/// <summary>Later-feature sharing dimensions combined with W-12 (II-14 §37, II-16 §24).</summary>
[Flags]
public enum FeatureSharingKind : byte
{
    None = 0,
    Encryption = 1 << 0,        // W-L1 ENC
    LinkedSource = 1 << 1,      // W-L2 LINK
    ComplexAttachment = 1 << 2, // W-L3 CX
    RebuildCompaction = 1 << 3, // W-L4 RB
}

/// <summary>
/// Declarative policy composing W-12 network/shared-write rules with selected later-feature adapters without turning
/// later features into initial dependencies (II-14 §37, II-16 §24).
/// </summary>
public sealed record FeatureSharingPolicy(
    FeatureSharingKind ActiveFeatures,
    SmbEnvironmentProfile Environment,
    RetiredPageReusePolicy LvReusePolicy,
    int MaxLocksPerFile,
    IReadOnlyList<string> SupportingCaptureIds)
{
    public bool IsObservedSmbNetwork => Environment.IsObservedSmbNetwork;

    public bool HasFeature(FeatureSharingKind kind) => (ActiveFeatures & kind) == kind;
}

/// <summary>Scenario category for T-LOCK-48 shared-write crash-cut verification.</summary>
public enum SharedWriteCrashCutScenario : byte
{
    ExternalRebaseMultiLockerPublication,
    PageToTablePromotionFailure,
    SmbWriteUncertainReconnect,
}

/// <summary>
/// Verification report for one T-LOCK-48 shared-write crash-cut scenario. Always carries
/// <see cref="IsObservedAceOutcome"/> = <c>false</c> and <see cref="RequiresSidecar"/> = <c>false</c>.
/// </summary>
public sealed record SharedWriteCrashCutReport(
    SharedWriteCrashCutScenario Scenario,
    CrashCutEnumeration? Enumeration,
    IReadOnlyList<byte[]> InspectedImages,
    IReadOnlyList<InspectionReport> Inspections,
    bool AllInspectedImagesOpenCleanly,
    bool PriorStatePreservedByteForByte,
    bool ReplayBlockedAfterReconnect,
    string Detail)
{
    /// <summary>Constructed CalcDb crash cuts are never reported as observed ACE outcomes (II-08 §23, T-LOCK-48).</summary>
    public bool IsObservedAceOutcome => false;

    /// <summary>The database file is the truth; no sidecar/WAL is ever required (II-09 §23, T-LOCK-48).</summary>
    public bool RequiresSidecar => false;
}

/// <summary>
/// Exports and verifies deterministic shared-write publication, promotion-failure, and SMB write-uncertain crash cuts
/// against <see cref="Inspector.Inspect"/> (II-09 §§23, 26, 33; T-LOCK-48, R-LOCK-4/WRITE-FAIL, R-CRASH-1).
/// </summary>
public static class SharedWriteCrashCutBuilder
{
    /// <summary>
    /// Export distinct ACCDB/Jet 4 MDB cut images interrupted across data page, index page, and global-map/page-0
    /// publication steps and inspect every distinct cut image independently via <see cref="Inspector.Inspect"/>.
    /// </summary>
    public static SharedWriteCrashCutReport ExportAndVerifyPublicationCuts(
        ReadOnlyMemory<byte> baseDatabaseImage,
        PreparedParticipantProgram prepared,
        IReadOnlyList<ProgramPolicy> policies,
        ulong fileIncarnation,
        FormatDescriptor format,
        CrashCutModel? model = null,
        CrashCutContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(format);

        CrashCutEnumeration enumeration = SharedWriteCoordinator.ExportCrashCuts(
            baseDatabaseImage,
            prepared,
            policies,
            fileIncarnation,
            model ?? new CrashCutModel { AllowWholePageReordering = false, EnumerateSubmissionPrefixes = true },
            context ?? new CrashCutContext
            {
                OperationLabel = "ExternalRebasePublication",
                ActiveLockerIds = [prepared.LockerId.Value],
            });

        List<byte[]> images = [];
        List<InspectionReport> inspections = [];
        bool allClean = true;
        foreach (ExportedCutArtifact artifact in enumeration.DistinctArtifacts)
        {
            images.Add(artifact.Image);
            InspectionReport report = Inspector.Inspect(artifact.Image, format);
            inspections.Add(report);
            if (report.Refusal != ProfileRefusal.None || report.Problems.Count > 0)
            {
                allClean = false;
            }
        }

        return new SharedWriteCrashCutReport(
            SharedWriteCrashCutScenario.ExternalRebaseMultiLockerPublication,
            enumeration,
            images,
            inspections,
            AllInspectedImagesOpenCleanly: allClean && inspections.Count > 0,
            PriorStatePreservedByteForByte: false,
            ReplayBlockedAfterReconnect: false,
            Detail: $"Exported {enumeration.DistinctArtifacts.Count} distinct publication cut image(s) across {enumeration.Cuts.Count} state(s); zero sidecar dependency; allClean={allClean}.");
    }

    /// <summary>
    /// Verify a failed <see cref="LockPromotionAttempt"/> emits zero partial writes and preserves the prior committed
    /// ACCDB/MDB database image byte-for-byte cleanly under <see cref="Inspector.Inspect"/> (T-LOCK-47, T-LOCK-48).
    /// </summary>
    public static SharedWriteCrashCutReport ExportAndVerifyPromotionFailureCut(
        ReadOnlyMemory<byte> priorCommittedImage,
        ReadOnlyMemory<byte> postFailureImage,
        LockPromotionAttemptResult promotionResult,
        FormatDescriptor format)
    {
        ArgumentNullException.ThrowIfNull(promotionResult);
        ArgumentNullException.ThrowIfNull(format);

        bool byteExact = priorCommittedImage.Span.SequenceEqual(postFailureImage.Span);
        byte[] snapshot = postFailureImage.ToArray();
        InspectionReport report = Inspector.Inspect(snapshot, format);
        bool clean = report.Refusal == ProfileRefusal.None && report.Problems.Count == 0;

        return new SharedWriteCrashCutReport(
            SharedWriteCrashCutScenario.PageToTablePromotionFailure,
            Enumeration: null,
            InspectedImages: [snapshot],
            Inspections: [report],
            AllInspectedImagesOpenCleanly: clean,
            PriorStatePreservedByteForByte: byteExact && !promotionResult.Promoted && !promotionResult.CommittedEarly,
            ReplayBlockedAfterReconnect: false,
            Detail: $"Promotion failure ({promotionResult.State}, ACE {promotionResult.DaoError}) preserved prior committed image byteExact={byteExact}, cleanInspect={clean}, committedEarly={promotionResult.CommittedEarly}.");
    }

    /// <summary>
    /// Export an interrupted SMB write-uncertain / reconnect cut image, verify independent <see cref="Inspector.Inspect"/>
    /// readability, and prove that <see cref="NetworkSessionSupervisor.CanReplayOperation"/> forbids replaying the
    /// uncertain operation across handle reopen + revalidation (II-09 §33 row 4, T-LOCK-48, T-LOCK-59).
    /// </summary>
    public static SharedWriteCrashCutReport ExportAndVerifySmbUncertainCut(
        ReadOnlyMemory<byte> baseDatabaseImage,
        PreparedParticipantProgram prepared,
        int interruptedAfterStepCount,
        NetworkSessionSupervisor supervisor,
        ulong operationId,
        FormatDescriptor format)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(format);

        CrashCutEnumeration enumeration = CrashCutExporter.Enumerate(
            baseDatabaseImage,
            prepared.Program,
            new CrashCutModel { AllowWholePageReordering = false, EnumerateSubmissionPrefixes = true },
            new CrashCutContext
            {
                OperationLabel = $"SmbUncertainDisconnect@{interruptedAfterStepCount}",
                ActiveLockerIds = [prepared.LockerId.Value],
            });

        if (enumeration.Cuts.Count == 0)
        {
            throw new InvalidOperationException("Prepared program produced zero crash cuts.");
        }
        int clampedIndex = Math.Clamp(interruptedAfterStepCount, 0, enumeration.Cuts.Count - 1);
        CrashCut interruptedCut = enumeration.Cuts[clampedIndex];
        InspectionReport report = Inspector.Inspect(interruptedCut.Image, format);
        bool clean = report.Refusal == ProfileRefusal.None && report.Problems.Count == 0;
        bool replayBlocked = !supervisor.CanReplayOperation(operationId, out _);

        return new SharedWriteCrashCutReport(
            SharedWriteCrashCutScenario.SmbWriteUncertainReconnect,
            enumeration,
            InspectedImages: [interruptedCut.Image],
            Inspections: [report],
            AllInspectedImagesOpenCleanly: clean,
            PriorStatePreservedByteForByte: interruptedCut.Image.AsSpan().SequenceEqual(baseDatabaseImage.Span),
            ReplayBlockedAfterReconnect: replayBlocked,
            Detail: $"SMB disconnect cut at step {clampedIndex} ({interruptedCut.ImageSha256[..12]}): cleanInspect={clean}, replayBlockedAfterReconnect={replayBlocked}.");
    }
}

/// <summary>
/// Bridges <see cref="IFormatPageCipher"/> (<c>CalcDb.Format</c>) to <see cref="IPageCodec"/> (<c>CalcDb.Storage</c>)
/// with II-14 §37 codec byte accounting: guarantees zero codec bytes are charged when a file/page is unencrypted.
/// </summary>
public sealed class FormatCipherPageCodecAdapter : IPageCodec
{
    private readonly IFormatPageCipher _cipher;
    private readonly CoordinationMeasurementTracker? _tracker;

    public FormatCipherPageCodecAdapter(IFormatPageCipher cipher, CoordinationMeasurementTracker? tracker = null)
    {
        _cipher = cipher ?? throw new ArgumentNullException(nameof(cipher));
        _tracker = tracker;
    }

    public IFormatPageCipher Cipher => _cipher;

    /// <summary>The tracker receiving codec byte counts from this adapter, if any.</summary>
    public CoordinationMeasurementTracker? Tracker => _tracker;

    /// <summary>Whether this adapter reports codec input/output bytes directly to a <see cref="CoordinationMeasurementTracker"/>.</summary>
    public bool ReportsToTracker => _tracker is not null;

    public bool Transforms(ulong pageNumber) => _cipher.Transforms(pageNumber);

    public void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded)
    {
        if (stored.Overlaps(decoded))
        {
            throw new ArgumentException("Page codec must never decode in place (II-03 §1.2).", nameof(decoded));
        }
        if (!_cipher.Transforms(pageNumber))
        {
            stored.CopyTo(decoded);
            return;
        }
        _cipher.Decode(pageNumber, stored, decoded);
        _tracker?.RecordCodecBytes(decoded.Length);
    }

    public void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored)
    {
        if (decoded.Overlaps(stored))
        {
            throw new ArgumentException("Page codec must never encode in place (II-03 §1.2).", nameof(stored));
        }
        if (!_cipher.Transforms(pageNumber))
        {
            decoded.CopyTo(stored);
            return;
        }
        _cipher.Encode(pageNumber, decoded, stored);
        _tracker?.RecordCodecBytes(stored.Length);
    }
}

/// <summary>
/// Composes <c>W-L1</c> full-page encryption (<see cref="IFormatPageCipher"/>) with <c>W-12</c> shared-write rebase
/// and SMB handle-incarnation invalidation (II-14 §37, II-09 §33).
/// Binds the active credential/codec owner strictly to one <see cref="HandleIncarnationId"/> so handle replacement
/// immediately invalidates the old codec owner until fresh credentials and revalidation succeed.
/// </summary>
public sealed class EncryptedSharedWriteAdapter
{
    private readonly Lock _latch = new();
    private readonly NetworkSessionSupervisor _supervisor;
    private readonly CoordinationMeasurementTracker? _tracker;
    private IFormatPageCipher? _boundCipher;
    private HandleIncarnationId _boundIncarnation;
    private ulong _credentialGeneration;

    public EncryptedSharedWriteAdapter(
        NetworkSessionSupervisor supervisor,
        IFormatPageCipher initialCipher,
        CoordinationMeasurementTracker? tracker = null)
    {
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _boundCipher = initialCipher ?? throw new ArgumentNullException(nameof(initialCipher));
        _tracker = tracker;
        _boundIncarnation = supervisor.CurrentHandleIncarnation;
        _credentialGeneration = 1;
    }

    public ulong CredentialGeneration
    {
        get
        {
            lock (_latch)
            {
                return _credentialGeneration;
            }
        }
    }

    public bool IsCredentialValidForCurrentHandle
    {
        get
        {
            lock (_latch)
            {
                NetworkHandleEvidence evidence = _supervisor.SnapshotEvidence();
                return _boundCipher is not null
                    && _boundIncarnation == evidence.HandleIncarnation
                    && !evidence.FreshOperationsFrozen
                    && !evidence.RequiresRevalidation
                    && evidence.State is NetworkHandleEvidenceState.Established
                        or NetworkHandleEvidenceState.ConfirmedContinuation
                        or NetworkHandleEvidenceState.Revalidated;
            }
        }
    }

    /// <summary>
    /// Resolve the active <see cref="IPageCodec"/> only if the credential owner matches the current handle incarnation;
    /// handle replacement invalidates the old credential/codec owner immediately (II-14 §37, II-09 §33).
    /// </summary>
    public bool TryGetActiveCodec(out IPageCodec? codec, out string? refusal, CoordinationMeasurementTracker? overrideTracker = null)
    {
        lock (_latch)
        {
            NetworkHandleEvidence evidence = _supervisor.SnapshotEvidence();
            HandleIncarnationId current = evidence.HandleIncarnation;
            if (_boundCipher is null || _boundIncarnation != current)
            {
                codec = null;
                refusal = $"Credential/codec owner bound to {_boundIncarnation} was invalidated by handle replacement to {current}; rebind credentials after revalidation (II-14 §37, II-09 §33).";
                return false;
            }
            if (!_supervisor.CanAdmitFreshOperation(isMutation: false, out string? netRefusal))
            {
                codec = null;
                refusal = netRefusal;
                return false;
            }
            codec = new FormatCipherPageCodecAdapter(_boundCipher, overrideTracker ?? _tracker);
            refusal = null;
            return true;
        }
    }

    /// <summary>
    /// Rebind fresh credentials and cipher to a newly reopened and revalidated handle incarnation.
    /// </summary>
    public bool TryRebindCredentials(IFormatPageCipher freshCipher, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(freshCipher);
        lock (_latch)
        {
            NetworkHandleEvidence evidence = _supervisor.SnapshotEvidence();
            if (evidence.State == NetworkHandleEvidenceState.ConfirmedClosed
                || evidence.FreshOperationsFrozen
                || evidence.RequiresRevalidation)
            {
                refusal = $"Cannot rebind encryption credentials while handle {evidence.HandleIncarnation} is in {evidence.State} (frozen={evidence.FreshOperationsFrozen}, requiresRevalidation={evidence.RequiresRevalidation}).";
                return false;
            }
            _boundCipher = freshCipher;
            _boundIncarnation = evidence.HandleIncarnation;
            _credentialGeneration++;
            refusal = null;
            return true;
        }
    }

    /// <summary>
    /// Prepare a shared-write publication program that decodes fresh encrypted stored pages, rebases deltas, and
    /// re-encrypts modified pages with the bound cipher (charging 0 codec bytes for unencrypted pages/files).
    /// </summary>
    public PrepareProgramResult PrepareEncryptedPublication(SharedWritePreparationRequest baseRequest)
    {
        ArgumentNullException.ThrowIfNull(baseRequest);
        CoordinationMeasurementTracker? effectiveTracker = baseRequest.MeasurementTracker ?? _tracker;
        if (!TryGetActiveCodec(out IPageCodec? codec, out string? refusal, effectiveTracker) || codec is null)
        {
            return new PrepareProgramResult(
                PrepareProgramStatus.Failure,
                OpenReason: MutationOpen.Publication,
                FailureDetail: refusal,
                TransactionGrantsRetained: true,
                SemanticReceiptsPreserved: true);
        }

        var requestWithCodec = new SharedWritePreparationRequest
        {
            Attempt = baseRequest.Attempt,
            AttemptSerial = baseRequest.AttemptSerial,
            LockerId = baseRequest.LockerId,
            OwnerIncarnation = baseRequest.OwnerIncarnation,
            Cache = baseRequest.Cache,
            Overlay = baseRequest.Overlay,
            Format = baseRequest.Format,
            Mode = baseRequest.Mode,
            LocalLocks = baseRequest.LocalLocks,
            PublicationGate = baseRequest.PublicationGate,
            LockBudget = baseRequest.LockBudget,
            WaitPolicy = baseRequest.WaitPolicy,
            Scheduler = baseRequest.Scheduler,
            Receipts = baseRequest.Receipts,
            AcceptedDeltas = baseRequest.AcceptedDeltas,
            PreflightLocalClaims = baseRequest.PreflightLocalClaims,
            PreflightNativeTargets = baseRequest.PreflightNativeTargets,
            Profile = baseRequest.Profile,
            NativeAdapter = baseRequest.NativeAdapter,
            RequestCoordinator = baseRequest.RequestCoordinator,
            ExistingHeldTransactionLocks = baseRequest.ExistingHeldTransactionLocks,
            PageRoles = baseRequest.PageRoles,
            ProgramPolicy = baseRequest.ProgramPolicy,
            ExistingPrivateGate = baseRequest.ExistingPrivateGate,
            LateClosureDiscovery = baseRequest.LateClosureDiscovery,
            ExternalReadCertificate = baseRequest.ExternalReadCertificate,
            NetworkSupervisor = _supervisor,
            MeasurementTracker = effectiveTracker,
            PageCodec = codec,
        };
        return SharedWriteCoordinator.PreparePublicationProgram(requestWithCodec);
    }
}

/// <summary>Per-file participant descriptor for <c>W-L2</c> Linked Source + <c>W-12</c> Shared Write (II-14 §37).</summary>
public sealed record LinkedParticipantDescriptor(
    string ParticipantName,
    bool IsLinkedSource,
    FileIdentity FileIdentity,
    NetworkSessionSupervisor Supervisor,
    SharedWritePreparationRequest PreparationRequest,
    Action<PreparedParticipantProgram>? ExecutePublication = null);

/// <summary>Per-participant outcome recorded in <see cref="LinkedParticipantOutcomeLedger"/> (II-08 §19, II-14 §37).</summary>
public sealed record ParticipantLedgerEntry(
    string ParticipantName,
    bool IsLinkedSource,
    FileIdentity FileIdentity,
    HandleIncarnationId HandleIncarnation,
    ParticipantOutcomeKind Outcome,
    bool ReplayForbidden,
    int? DaoError,
    string Detail,
    IReadOnlyList<NativeGrant>? RetainedReleaseObligations = null);

/// <summary>
/// Per-file outcome ledger across local host DB and linked native Access sources (II-08 §19, II-14 §37,
/// <c>evidence/r-enc-link/txn-local-and-link</c>, <c>evidence/r-q2-ado-misc/link-txn-xproc</c>).
/// Never fabricates global two-phase commit and never replays an already-settled local participant when a linked
/// source encounters a network disconnect.
/// </summary>
public sealed record LinkedParticipantOutcomeLedger(
    ulong ResolutionSerial,
    ResolutionLogicalOutcome OverallOutcome,
    IReadOnlyList<ParticipantLedgerEntry> Participants,
    bool GlobalTwoPhaseCommitFabricated,
    bool SettledParticipantsReplayed,
    string Detail)
{
    public ParticipantLedgerEntry? FindParticipant(string name) =>
        Participants.FirstOrDefault(p => string.Equals(p.ParticipantName, name, StringComparison.Ordinal));
}

/// <summary>
/// Coordinates local + linked native Access files under shared write and network interruption (II-14 §37, W-L2 + W-12).
/// Orders participants stably by <see cref="FileIdentity"/> (local host first when tied), preserves per-file
/// <see cref="HandleIncarnationId"/>, and isolates linked-source disconnects into participant uncertainty.
/// </summary>
public static class LinkedSourceSharedWriteCoordinator
{
    public static LinkedParticipantOutcomeLedger ExecuteParticipants(
        ulong resolutionSerial,
        IReadOnlyList<LinkedParticipantDescriptor> participants,
        CoordinationMeasurementTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(participants);
        if (participants.Count == 0)
        {
            throw new ArgumentException("At least one participant is required.", nameof(participants));
        }

        // Stable ordering: local host first, then by FileIdentity (VolumeSerial, FileId, ParticipantName).
        List<LinkedParticipantDescriptor> ordered =
        [
            .. participants
                .OrderBy(static p => p.IsLinkedSource ? 1 : 0)
                .ThenBy(static p => p.FileIdentity.VolumeSerial, StringComparer.Ordinal)
                .ThenBy(static p => p.FileIdentity.FileId, StringComparer.Ordinal)
                .ThenBy(static p => p.ParticipantName, StringComparer.Ordinal),
        ];

        List<ParticipantLedgerEntry> ledgerEntries = [];
        bool anyUncertain = false;
        bool anyFailed = false;
        bool anyCompleted = false;

        foreach (LinkedParticipantDescriptor participant in ordered)
        {
            HandleIncarnationId incarnation = participant.Supervisor.CurrentHandleIncarnation;
            SharedWritePreparationRequest req = participant.PreparationRequest;

            // Evaluate explicit network preparation + publication boundaries per participant's own handle incarnation.
            PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
            {
                Attempt = req.Attempt,
                AttemptSerial = req.AttemptSerial,
                LockerId = req.LockerId,
                OwnerIncarnation = req.OwnerIncarnation,
                Cache = req.Cache,
                Overlay = req.Overlay,
                Format = req.Format,
                Mode = req.Mode,
                LocalLocks = req.LocalLocks,
                PublicationGate = req.PublicationGate,
                LockBudget = req.LockBudget,
                WaitPolicy = req.WaitPolicy,
                Scheduler = req.Scheduler,
                Receipts = req.Receipts,
                AcceptedDeltas = req.AcceptedDeltas,
                PreflightLocalClaims = req.PreflightLocalClaims,
                PreflightNativeTargets = req.PreflightNativeTargets,
                Profile = req.Profile,
                NativeAdapter = req.NativeAdapter,
                RequestCoordinator = req.RequestCoordinator,
                ExistingHeldTransactionLocks = req.ExistingHeldTransactionLocks,
                PageRoles = req.PageRoles,
                ProgramPolicy = req.ProgramPolicy,
                ExistingPrivateGate = req.ExistingPrivateGate,
                LateClosureDiscovery = req.LateClosureDiscovery,
                ExternalReadCertificate = req.ExternalReadCertificate,
                NetworkSupervisor = participant.Supervisor,
                MeasurementTracker = req.MeasurementTracker ?? tracker,
                PageCodec = req.PageCodec,
            });

            if (prep.Status != PrepareProgramStatus.Prepared || prep.Prepared is null)
            {
                bool isUncertain = participant.Supervisor.State == NetworkHandleEvidenceState.WriteUncertainRestricted
                    || !participant.Supervisor.CanReplayOperation(req.AttemptSerial, out _);
                ParticipantOutcomeKind outcome = isUncertain
                    ? ParticipantOutcomeKind.Uncertain
                    : ParticipantOutcomeKind.FailedBeforeEffects;
                if (isUncertain)
                {
                    anyUncertain = true;
                }
                else
                {
                    anyFailed = true;
                }
                ledgerEntries.Add(new ParticipantLedgerEntry(
                    participant.ParticipantName,
                    participant.IsLinkedSource,
                    participant.FileIdentity,
                    incarnation,
                    outcome,
                    ReplayForbidden: isUncertain,
                    DaoError: prep.Error?.Number,
                    Detail: prep.FailureDetail ?? $"Participant '{participant.ParticipantName}' failed during preparation ({prep.Status})."));
                continue;
            }

            PreparedParticipantProgram prepared = prep.Prepared;
            try
            {
                participant.ExecutePublication?.Invoke(prepared);
            }
            catch (Exception ex)
            {
                participant.Supervisor.ReportUncertainWriteOrFlush(
                    req.AttemptSerial,
                    req.AttemptSerial,
                    req.LockerId,
                    NetworkFaultBoundary.Publication,
                    lastSubmittedEffectIndex: 0,
                    detail: $"Exception during ExecutePublication for '{participant.ParticipantName}': {ex.Message}");
                IReadOnlyList<NativeGrant>? retainedOnEx = ReleaseGrantsWithNetworkUnlockCheck(prepared, participant.Supervisor, req);
                prepared.MarkGrantsConsumed();
                prepared.GateLease.Dispose();
                anyUncertain = true;
                ledgerEntries.Add(new ParticipantLedgerEntry(
                    participant.ParticipantName,
                    participant.IsLinkedSource,
                    participant.FileIdentity,
                    incarnation,
                    ParticipantOutcomeKind.Uncertain,
                    ReplayForbidden: true,
                    DaoError: null,
                    Detail: $"Participant '{participant.ParticipantName}' threw during publication; outcome uncertain and replay forbidden: {ex.Message}",
                    RetainedReleaseObligations: retainedOnEx));
                continue;
            }

            // Evaluate Flush boundary independently per participant so a linked-source disconnect after local commit
            // produces Uncertain for the link ONLY without replaying the settled local participant (M4).
            NetworkFaultInjectionDecision flushFault = participant.Supervisor.CheckFaultBoundary(
                NetworkFaultBoundary.Flush,
                req.AttemptSerial,
                req.AttemptSerial,
                req.LockerId,
                lastSubmittedEffectIndex: prepared.Program.Effects.Count - 1,
                targetDetail: $"participant={participant.ParticipantName}");
            if (flushFault.InjectFault)
            {
                // Any post-write Flush interruption (including DurableOpenPreservedEvidenceSuspended) leaves written
                // effects uncertain and forbids replay (II-09 §33 row 4, M4).
                if (participant.Supervisor.CanReplayOperation(req.AttemptSerial, out _))
                {
                    participant.Supervisor.ReportUncertainWriteOrFlush(
                        req.AttemptSerial,
                        req.AttemptSerial,
                        req.LockerId,
                        NetworkFaultBoundary.Flush,
                        lastSubmittedEffectIndex: prepared.Program.Effects.Count - 1,
                        detail: flushFault.Detail ?? $"Post-write Flush fault ({flushFault.Disposition}) left participant '{participant.ParticipantName}' uncertain.");
                }
                IReadOnlyList<NativeGrant>? retainedOnFlush = ReleaseGrantsWithNetworkUnlockCheck(prepared, participant.Supervisor, req);
                prepared.MarkGrantsConsumed();
                if (retainedOnFlush is null || retainedOnFlush.Count == 0)
                {
                    prepared.GateLease.Dispose();
                }
                anyUncertain = true;
                ledgerEntries.Add(new ParticipantLedgerEntry(
                    participant.ParticipantName,
                    participant.IsLinkedSource,
                    participant.FileIdentity,
                    incarnation,
                    ParticipantOutcomeKind.Uncertain,
                    ReplayForbidden: true,
                    DaoError: flushFault.NativeError,
                    Detail: flushFault.Detail ?? $"Participant '{participant.ParticipantName}' interrupted at Flush ({flushFault.Disposition}); outcome uncertain and replay forbidden.",
                    RetainedReleaseObligations: retainedOnFlush));
                continue;
            }

            IReadOnlyList<NativeGrant>? retainedOnClean = ReleaseGrantsWithNetworkUnlockCheck(prepared, participant.Supervisor, req);
            prepared.MarkGrantsConsumed();
            prepared.GateLease.Dispose();

            anyCompleted = true;
            ledgerEntries.Add(new ParticipantLedgerEntry(
                participant.ParticipantName,
                participant.IsLinkedSource,
                participant.FileIdentity,
                incarnation,
                ParticipantOutcomeKind.Completed,
                ReplayForbidden: false,
                DaoError: null,
                Detail: $"Participant '{participant.ParticipantName}' settled on {incarnation} ({prepared.Unit.Revisions.Count} page(s)).",
                RetainedReleaseObligations: retainedOnClean));
        }

        ResolutionLogicalOutcome overall = anyUncertain
            ? ResolutionLogicalOutcome.Uncertain
            : anyFailed
                ? (anyCompleted ? ResolutionLogicalOutcome.PartialFailure : ResolutionLogicalOutcome.PrivateFailure)
                : ResolutionLogicalOutcome.Committed;

        return new LinkedParticipantOutcomeLedger(
            resolutionSerial,
            overall,
            ledgerEntries,
            GlobalTwoPhaseCommitFabricated: false,
            SettledParticipantsReplayed: false,
            Detail: $"Executed {ledgerEntries.Count} participant(s) in FileIdentity order -> {overall} (completed={ledgerEntries.Count(e => e.Outcome == ParticipantOutcomeKind.Completed)}, uncertain={ledgerEntries.Count(e => e.Outcome == ParticipantOutcomeKind.Uncertain)}, failed={ledgerEntries.Count(e => e.Outcome is ParticipantOutcomeKind.FailedBeforeEffects or ParticipantOutcomeKind.FailedAfterEffects)}).");
    }

    private static IReadOnlyList<NativeGrant>? ReleaseGrantsWithNetworkUnlockCheck(
        PreparedParticipantProgram prepared,
        NetworkSessionSupervisor supervisor,
        SharedWritePreparationRequest req)
    {
        if (prepared.NativeGrants is not { } grants || prepared.NativeAdapter is not { } adapter)
        {
            return null;
        }
        for (int i = grants.ExactNativeGrantHandles.Count - 1; i >= 0; i--)
        {
            NativeGrant grant = grants.ExactNativeGrantHandles[i];
            if (grant.ReleaseState == NativeGrantReleaseState.Released)
            {
                grants.RemoveSettledObligation(grant);
                continue;
            }
            NetworkFaultInjectionDecision unlockFault = supervisor.CheckFaultBoundary(
                NetworkFaultBoundary.Unlock,
                grant.OriginalRequestId,
                req.AttemptSerial,
                req.LockerId,
                targetDetail: $"grant={grant.GrantId}");
            if (unlockFault.InjectFault)
            {
                grant.MarkReleaseFailedRetained(unlockFault.Detail ?? $"Network fault at Unlock ({unlockFault.Disposition}).");
                grants.RecordRemainingReleaseObligation(grant);
                continue;
            }
            NativeRangeReleaseResult rel = adapter.Release(grant, req.LockerId);
            if (rel.Succeeded)
            {
                grants.RemoveSettledObligation(grant);
            }
            else
            {
                grants.RecordRemainingReleaseObligation(grant);
            }
        }
        return grants.RemainingReleaseObligations.Count > 0 ? [.. grants.RemainingReleaseObligations] : null;
    }
}

/// <summary>
/// Coordinated mutation unit joining a parent table row, child <c>f_*</c> complex backing table page, and attachment
/// LVAL chain pages (with optional retired LVAL page and optional encryption codec) under <c>W-L3</c> + <c>W-12</c>
/// (II-14 §37, R-LOCK-4 <c>WRITE-LV</c>, T-LOCK-47).
/// </summary>
public sealed record ComplexAttachmentMutationUnit(
    RowId ParentRowRoot,
    uint ParentDataPage,
    IReadOnlyList<IPageDelta> ParentDeltas,
    uint ChildBackingDataPage,
    IReadOnlyList<IPageDelta> ChildBackingDeltas,
    uint NewAttachmentLvPage,
    IReadOnlyList<IPageDelta> NewAttachmentLvDeltas,
    uint RetiredAttachmentLvPage = 0,
    IReadOnlyList<AllocationReservation>? AllocationReservations = null,
    ulong GlobalMapPage = 1,
    ulong OwnerMapPage = 0);

/// <summary>Outcome of preparing a coordinated parent + child <c>f_*</c> + attachment LVAL shared mutation.</summary>
public sealed record ComplexAttachmentSharedWriteResult(
    bool Succeeded,
    PrepareProgramResult? PrepareResult,
    RetiredPageRecord? RetiredLvRecord,
    int? DaoError,
    string Detail);

/// <summary>
/// Coordinates <c>W-L3</c> complex/attachment/LV mutations with <c>W-12</c> <see cref="SharedWriteCoordinator"/> and
/// <see cref="RetiredPageQuarantine"/> (<c>WRITE-LV</c>), optionally composed with <c>W-L1</c> encryption for
/// encrypted attachment-bearing databases (II-14 §37, T-LOCK-47).
/// </summary>
public static class ComplexAttachmentSharedWriteCoordinator
{
    public static ComplexAttachmentSharedWriteResult PrepareComplexAttachmentMutation(
        ComplexAttachmentMutationUnit unit,
        SharedWritePreparationRequest baseRequest,
        RetiredPageQuarantine lvQuarantine,
        EncryptedSharedWriteAdapter? encryptedAdapter = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(baseRequest);
        ArgumentNullException.ThrowIfNull(lvQuarantine);

        if (unit.AllocationReservations is { Count: > 0 } && unit.OwnerMapPage == 0)
        {
            throw new ArgumentException("OwnerMapPage must be non-zero when AllocationReservations are supplied (page 0 is the database header).", nameof(unit));
        }

        // Step 1: Side-effect-free WRITE-LV check (3186 if another reader holds a live memo/attachment read on this row).
        // Do NOT retire unit.RetiredAttachmentLvPage until Step 2 succeeds so failed preparations never quarantine live data (H2).
        if (unit.RetiredAttachmentLvPage != 0)
        {
            if (!lvQuarantine.CanReplaceMemo(
                    baseRequest.LockerId,
                    unit.ParentRowRoot.Page,
                    unit.ParentRowRoot.Row,
                    out int? lvError,
                    out string? lvDetail))
            {
                return new ComplexAttachmentSharedWriteResult(
                    Succeeded: false,
                    PrepareResult: null,
                    RetiredLvRecord: null,
                    DaoError: lvError,
                    Detail: lvDetail ?? "Attachment LVAL replacement refused due to active reader hold (3186).");
            }
        }

        // Step 2: Join parent row, child f_* backing table, and attachment LVAL page into one SharedWriteCoordinator unit.
        List<AcceptedMutationDelta> combinedDeltas =
        [
            new AcceptedMutationDelta
            {
                RowRoot = unit.ParentRowRoot,
                DataPage = unit.ParentDataPage,
                PageDeltas = unit.ParentDeltas,
            },
            new AcceptedMutationDelta
            {
                RowRoot = new RowId(unit.ChildBackingDataPage, 0),
                DataPage = unit.ChildBackingDataPage,
                PageDeltas = unit.ChildBackingDeltas,
            },
            new AcceptedMutationDelta
            {
                RowRoot = new RowId(unit.NewAttachmentLvPage, 0),
                DataPage = unit.NewAttachmentLvPage,
                PageDeltas = unit.NewAttachmentLvDeltas,
                AllocationReservations = unit.AllocationReservations ?? [],
                GlobalMapPage = unit.GlobalMapPage,
                OwnerMapPage = unit.OwnerMapPage,
            },
        ];

        var pageRoles = new Dictionary<ulong, PageRole>(baseRequest.PageRoles ?? new Dictionary<ulong, PageRole>())
        {
            [unit.ParentDataPage] = PageRole.Data,
            [unit.ChildBackingDataPage] = PageRole.Data,
            [unit.NewAttachmentLvPage] = PageRole.Data,
        };
        if (unit.AllocationReservations is { Count: > 0 })
        {
            pageRoles[unit.GlobalMapPage] = PageRole.Map;
            if (unit.OwnerMapPage != 0)
            {
                pageRoles[unit.OwnerMapPage] = PageRole.Map;
            }
        }

        var combinedRequest = new SharedWritePreparationRequest
        {
            Attempt = baseRequest.Attempt,
            AttemptSerial = baseRequest.AttemptSerial,
            LockerId = baseRequest.LockerId,
            OwnerIncarnation = baseRequest.OwnerIncarnation,
            Cache = baseRequest.Cache,
            Overlay = baseRequest.Overlay,
            Format = baseRequest.Format,
            Mode = baseRequest.Mode,
            LocalLocks = baseRequest.LocalLocks,
            PublicationGate = baseRequest.PublicationGate,
            LockBudget = baseRequest.LockBudget,
            WaitPolicy = baseRequest.WaitPolicy,
            Scheduler = baseRequest.Scheduler,
            Receipts = baseRequest.Receipts,
            AcceptedDeltas = combinedDeltas,
            PreflightLocalClaims = baseRequest.PreflightLocalClaims,
            PreflightNativeTargets = baseRequest.PreflightNativeTargets,
            Profile = baseRequest.Profile,
            NativeAdapter = baseRequest.NativeAdapter,
            RequestCoordinator = baseRequest.RequestCoordinator,
            ExistingHeldTransactionLocks = baseRequest.ExistingHeldTransactionLocks,
            PageRoles = pageRoles,
            ProgramPolicy = baseRequest.ProgramPolicy,
            ExistingPrivateGate = baseRequest.ExistingPrivateGate,
            LateClosureDiscovery = baseRequest.LateClosureDiscovery,
            ExternalReadCertificate = baseRequest.ExternalReadCertificate,
            NetworkSupervisor = baseRequest.NetworkSupervisor,
            MeasurementTracker = baseRequest.MeasurementTracker,
            PageCodec = baseRequest.PageCodec,
        };

        PrepareProgramResult prep = encryptedAdapter is not null
            ? encryptedAdapter.PrepareEncryptedPublication(combinedRequest)
            : SharedWriteCoordinator.PreparePublicationProgram(combinedRequest);

        if (prep.Status != PrepareProgramStatus.Prepared || prep.Prepared is null)
        {
            return new ComplexAttachmentSharedWriteResult(
                Succeeded: false,
                PrepareResult: prep,
                RetiredLvRecord: null,
                DaoError: prep.Error?.Number,
                Detail: prep.FailureDetail ?? $"Complex/attachment shared preparation returned {prep.Status}.");
        }

        // Step 3: Now that publication preparation succeeded, commit LVAL retirement into quarantine atomically (H2).
        // If a concurrent reader acquired a memo hold in the interim, dispose the prepared program cleanly and return 3186.
        RetiredPageRecord? retiredRecord = null;
        if (unit.RetiredAttachmentLvPage != 0)
        {
            if (!lvQuarantine.TryReplaceMemo(
                    baseRequest.LockerId,
                    unit.ParentRowRoot.Page,
                    unit.ParentRowRoot.Row,
                    unit.RetiredAttachmentLvPage,
                    out int? lvError,
                    out string? lvDetail))
            {
                prep.Prepared.Dispose();
                return new ComplexAttachmentSharedWriteResult(
                    Succeeded: false,
                    PrepareResult: null,
                    RetiredLvRecord: null,
                    DaoError: lvError,
                    Detail: lvDetail ?? "Attachment LVAL replacement refused due to concurrent active reader hold (3186).");
            }
            retiredRecord = lvQuarantine.GetRecord(unit.RetiredAttachmentLvPage);
        }

        return new ComplexAttachmentSharedWriteResult(
            Succeeded: true,
            PrepareResult: prep,
            RetiredLvRecord: retiredRecord,
            DaoError: null,
            Detail: $"Prepared coordinated parent(p{unit.ParentDataPage}) + child f_*(p{unit.ChildBackingDataPage}) + attachment LVAL(p{unit.NewAttachmentLvPage}) publication unit (retiredLv={unit.RetiredAttachmentLvPage}, encrypted={encryptedAdapter is not null}).");
    }
}

/// <summary>Observed source/destination protection state checked before W-L4 rebuild destination publication.</summary>
public sealed record RebuildSourceProtectionState(
    FileFormat SourceFormat,
    string NormalizedSourcePath,
    string NormalizedDestinationPath,
    bool DestinationAlreadyExists,
    int ActiveSharedParticipantCount,
    bool HeldExclusivelyOrNativeHandle,
    IReadOnlyList<NativeGrant> ActiveExternalLeases,
    NetworkSessionSupervisor? NetworkSupervisor = null);

/// <summary>Outcome of <see cref="RebuildSharedPublicationGuard.EvaluatePublication"/> (II-14 §37, T-PLAT-47/50).</summary>
public sealed record RebuildPublicationDecision(
    bool Permitted,
    int? DaoError,
    bool SourceUnchanged,
    bool DestinationCreated,
    string Detail);

/// <summary>
/// Enforces exclusive-destination vs shared-source protection profile for <c>W-L4</c> Rebuild/Compaction under
/// <c>W-12</c> sharing (II-14 §37, <c>T-PLAT-47</c>/<c>T-PLAT-50</c>,
/// <c>evidence/r-cplx-rebuild/publish-existing-and-aliases</c>, <c>publish-held-inproc</c>, <c>publish-held-xproc</c>).
/// Refuses destination publication while any external/network participant holds an active lease or unresolved handle
/// incarnation, leaving the source intact (0 bytes changed).
/// </summary>
public static class RebuildSharedPublicationGuard
{
    public const int DatabaseAlreadyExistsError = 3204;
    public const int SharedHolderAccdbError = 3704;
    public const int ExclusiveOrMdbHolderError = 3045;

    public static RebuildPublicationDecision EvaluatePublication(RebuildSourceProtectionState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        // 1. Destination already exists or aliases source -> 3204 (publish-existing-and-aliases, rb-compact-source-equals-destination).
        if (state.DestinationAlreadyExists
            || string.Equals(state.NormalizedSourcePath, state.NormalizedDestinationPath, StringComparison.OrdinalIgnoreCase))
        {
            return new RebuildPublicationDecision(
                Permitted: false,
                DaoError: DatabaseAlreadyExistsError,
                SourceUnchanged: true,
                DestinationCreated: false,
                Detail: "Database already exists or destination aliases source (3204); source untouched, no destination created.");
        }

        // 2. Exclusive / native-handle holder -> 3045 (ACCDB & MDB, publish-held-inproc / publish-held-xproc; takes precedence over 3704, M6).
        if (state.HeldExclusivelyOrNativeHandle)
        {
            return new RebuildPublicationDecision(
                Permitted: false,
                DaoError: ExclusiveOrMdbHolderError,
                SourceUnchanged: true,
                DestinationCreated: false,
                Detail: "Could not use source database; file already in use exclusively or via native handle (3045); source intact.");
        }

        // 3. Any open or unresolved network handle incarnation (non-ConfirmedClosed or retained grants) refuses source replacement (M6).
        if (state.NetworkSupervisor is { } supervisor)
        {
            NetworkHandleEvidence evidence = supervisor.SnapshotEvidence();
            if (evidence.State != NetworkHandleEvidenceState.ConfirmedClosed
                || evidence.RetainedGrantIds.Count > 0)
            {
                int err = state.SourceFormat == FileFormat.Jet4 ? ExclusiveOrMdbHolderError : SharedHolderAccdbError;
                return new RebuildPublicationDecision(
                    Permitted: false,
                    DaoError: err,
                    SourceUnchanged: true,
                    DestinationCreated: false,
                    Detail: $"Rebuild destination publication refused while network participant holds active handle or unresolved incarnation ({evidence.HandleIncarnation}, state={evidence.State}, grants={evidence.RetainedGrantIds.Count}); ACE {err}, source intact.");
            }
        }

        // 4. Shared participant or any unsettled external native lease (Active, Releasing, ReleaseFailedRetained, Transferred) -> 3704 (ACCDB) / 3045 (MDB) (H4).
        int unsettledLeases = state.ActiveExternalLeases.Count(static g => g.ReleaseState != NativeGrantReleaseState.Released);
        if (state.ActiveSharedParticipantCount > 0 || unsettledLeases > 0)
        {
            int err = state.SourceFormat == FileFormat.Jet4 ? ExclusiveOrMdbHolderError : SharedHolderAccdbError;
            return new RebuildPublicationDecision(
                Permitted: false,
                DaoError: err,
                SourceUnchanged: true,
                DestinationCreated: false,
                Detail: $"Rebuild destination publication refused while {state.ActiveSharedParticipantCount} shared participant(s) and {unsettledLeases} unsettled external lease(s) hold source (ACE {err}); source untouched.");
        }

        return new RebuildPublicationDecision(
            Permitted: true,
            DaoError: null,
            SourceUnchanged: true,
            DestinationCreated: false,
            Detail: "Source has no active shared/external leases or unresolved network incarnations; exclusive destination publication permitted.");
    }
}

/// <summary>
/// Unified composable coordinator binding <see cref="FeatureSharingPolicy"/>, <see cref="NetworkSessionSupervisor"/>,
/// <see cref="CoordinationMeasurementTracker"/>, <see cref="RetiredPageQuarantine"/>, and <see cref="LockBudgetPolicy"/>
/// for W-12 cross-feature sharing combinations (II-14 §37, II-16 §24).
/// </summary>
public sealed class SharedFeatureCombinationCoordinator
{
    public SharedFeatureCombinationCoordinator(
        FeatureSharingPolicy policy,
        NetworkSessionSupervisor networkSupervisor,
        CoordinationMeasurementTracker? tracker = null,
        RetiredPageQuarantine? lvQuarantine = null,
        LockBudgetPolicy? lockBudget = null)
    {
        Policy = policy ?? throw new ArgumentNullException(nameof(policy));
        NetworkSupervisor = networkSupervisor ?? throw new ArgumentNullException(nameof(networkSupervisor));
        Tracker = tracker ?? new CoordinationMeasurementTracker();
        LvQuarantine = lvQuarantine ?? new RetiredPageQuarantine(policy.LvReusePolicy, policy.SupportingCaptureIds);
        LockBudget = lockBudget ?? new LockBudgetPolicy(policy.MaxLocksPerFile);
    }

    public FeatureSharingPolicy Policy { get; }

    public NetworkSessionSupervisor NetworkSupervisor { get; }

    public CoordinationMeasurementTracker Tracker { get; }

    public RetiredPageQuarantine LvQuarantine { get; }

    public LockBudgetPolicy LockBudget { get; }

    public EncryptedSharedWriteAdapter CreateEncryptedAdapter(IFormatPageCipher initialCipher) =>
        new(NetworkSupervisor, initialCipher, Tracker);

    public LinkedParticipantOutcomeLedger ExecuteLinkedParticipants(
        ulong resolutionSerial,
        IReadOnlyList<LinkedParticipantDescriptor> participants) =>
        LinkedSourceSharedWriteCoordinator.ExecuteParticipants(resolutionSerial, participants, Tracker);

    public ComplexAttachmentSharedWriteResult PrepareComplexAttachment(
        ComplexAttachmentMutationUnit unit,
        SharedWritePreparationRequest baseRequest,
        EncryptedSharedWriteAdapter? encryptedAdapter = null) =>
        ComplexAttachmentSharedWriteCoordinator.PrepareComplexAttachmentMutation(unit, baseRequest, LvQuarantine, encryptedAdapter);

    public RebuildPublicationDecision EvaluateRebuildPublication(RebuildSourceProtectionState state) =>
        RebuildSharedPublicationGuard.EvaluatePublication(state);

    public CoordinationMeasurementCounters CaptureCounters(PageCache? cache = null) =>
        Tracker.CaptureSnapshot(cache);
}
