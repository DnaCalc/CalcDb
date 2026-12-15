using System.Collections.Concurrent;

namespace CalcDb.Storage;

/// <summary>
/// Provenance of a network/sharing verification run (II-09 §33). A constructed fault-injection model or local NTFS
/// process test is NEVER recorded as observed multi-host SMB compatibility.
/// </summary>
public enum VerificationOrigin : byte
{
    ConstructedModel,
    LocalNtfsProcess,
    ObservedMultiHostSmb,
}

/// <summary>
/// Distinct native operation boundaries at which <c>R-LOCK-4/WRITE-NET</c> injects or observes network interruptions
/// independently (II-09 §33).
/// </summary>
public enum NetworkFaultBoundary : byte
{
    None,
    Acquisition,
    GrantNotification,
    Publication,
    Flush,
    Unlock,
    Close,
}

/// <summary>
/// Captured SMB/network environment metadata qualifying any network-sharing claim (II-09 §33).
/// Never modifies Windows registry, oplock settings, antivirus, or machine policies.
/// </summary>
public sealed record SmbEnvironmentProfile
{
    public required string ClientOsBuild { get; init; }

    public required string ServerOsBuild { get; init; }

    public required string NegotiatedDialect { get; init; }

    public required string Filesystem { get; init; }

    public required string ShareConfiguration { get; init; }

    public bool LeasesEnabled { get; init; }

    public bool DurableHandlesEnabled { get; init; }

    public bool ResilientHandlesEnabled { get; init; }

    public NetworkFaultBoundary FaultInjectionBoundary { get; init; } = NetworkFaultBoundary.None;

    public VerificationOrigin Origin { get; init; } = VerificationOrigin.ConstructedModel;

    /// <summary>
    /// Honest provenance flag (II-09 §33): strictly <c>false</c> for constructed fault-injection models and local NTFS
    /// tests so they are never conflated with an observed multi-host SMB/ACE run.
    /// </summary>
    public bool IsObservedSmbNetwork => Origin == VerificationOrigin.ObservedMultiHostSmb;

    /// <summary>Always <c>false</c>: CalcDb never alters oplock, antivirus, security, or registry machine policies (II-09 §33).</summary>
    public bool MachinePolicyModified => false;

    /// <summary>Whether the captured share configuration supports server-preserved handles across transport loss.</summary>
    public bool SupportsTransparentHandlePreservation => DurableHandlesEnabled || ResilientHandlesEnabled;

    public static SmbEnvironmentProfile CreateConstructedModel(
        NetworkFaultBoundary faultBoundary = NetworkFaultBoundary.None,
        bool leasesEnabled = true,
        bool durableHandlesEnabled = true,
        bool resilientHandlesEnabled = false,
        string negotiatedDialect = "SMB 3.1.1 (Constructed Model)") =>
        new()
        {
            ClientOsBuild = "Constructed-Windows-x64",
            ServerOsBuild = "Constructed-SMB2-Server",
            NegotiatedDialect = negotiatedDialect,
            Filesystem = "NTFS-Model",
            ShareConfiguration = durableHandlesEnabled ? "ContinuousAvailability=false;DurableHandles=true" : "StandardShare",
            LeasesEnabled = leasesEnabled,
            DurableHandlesEnabled = durableHandlesEnabled,
            ResilientHandlesEnabled = resilientHandlesEnabled,
            FaultInjectionBoundary = faultBoundary,
            Origin = VerificationOrigin.ConstructedModel,
        };
}

/// <summary>
/// Monotonic backend handle incarnation assigned per open/reopen (II-09 §33, T-LOCK-59). Distinct from pathname and
/// persistent <see cref="FileIdentity"/>: grants are bound strictly to one <see cref="HandleIncarnationId"/>.
/// </summary>
public readonly record struct HandleIncarnationId(ulong Value)
{
    public bool IsValid => Value != 0;

    public override string ToString() => $"HandleInc({Value})";
}

/// <summary>
/// The 5-row event classification table of II-09 §33 (<c>T-LOCK-59</c>, <c>R-LOCK-4/WRITE-NET</c>).
/// </summary>
public enum NetworkChannelDisposition : byte
{
    Healthy,

    /// <summary>Row 1: One channel fails while the connection/session remains usable.</summary>
    SingleChannelFailureSessionUsable,

    /// <summary>Row 2: A durable/resilient open is retained by the server across transport interruption.</summary>
    DurableOpenPreservedEvidenceSuspended,

    /// <summary>Row 3: Handle is closed or replaced (application-level reopen).</summary>
    HandleClosedOrReplaced,

    /// <summary>Row 4: Write or flush outcome is uncertain across disconnect; replay is forbidden.</summary>
    WriteOrFlushOutcomeUncertain,

    /// <summary>Row 5: Confirmed reacquisition after a genuine gap; explicit revalidation required.</summary>
    ReacquiredAfterGapPendingRevalidation,
}

/// <summary>Lifecycle state of network evidence for a backend handle incarnation (II-09 §33).</summary>
public enum NetworkHandleEvidenceState : byte
{
    Established,
    EvidenceSuspended,
    ConfirmedContinuation,
    ConfirmedClosed,
    ReacquiredAwaitingRevalidation,
    Revalidated,
    WriteUncertainRestricted,
}

/// <summary>Immutable snapshot of the current handle evidence owned by <see cref="NetworkSessionSupervisor"/>.</summary>
public sealed record NetworkHandleEvidence(
    FileIdentity FileIdentity,
    string NormalizedPath,
    HandleIncarnationId HandleIncarnation,
    ulong SessionIncarnation,
    NetworkHandleEvidenceState State,
    NetworkChannelDisposition LastDisposition,
    SmbEnvironmentProfile Environment,
    IReadOnlyList<ulong> RetainedGrantIds,
    IReadOnlyList<ulong> RetainedRequestIds,
    bool FreshOperationsFrozen,
    bool RequiresRevalidation,
    bool WriteReplayForbidden,
    string Detail);

/// <summary>
/// Result of classifying a single channel failure while the session remains usable (II-09 §33 row 1).
/// </summary>
public sealed record SingleChannelFailureOutcome(
    ulong RequestId,
    bool RequestSucceeded,
    int? NativeError,
    bool SessionRemainsUsable,
    int ConfirmedSurvivingGrants,
    string Detail);

/// <summary>
/// Participant uncertainty receipt created when a write or flush outcome becomes uncertain across a disconnect
/// (II-09 §33 row 4, II-08 §19). <see cref="ReplayPermitted"/> is unconditionally <c>false</c>.
/// </summary>
public sealed record UncertainWriteOutcome(
    ulong OperationId,
    ulong AttemptSerial,
    LockerId LockerId,
    HandleIncarnationId HandleIncarnation,
    FileIdentity FileIdentity,
    NetworkFaultBoundary FaultBoundary,
    int LastSubmittedEffectIndex,
    string Detail)
{
    /// <summary>Reconnect is NEVER permission to replay an uncertain DAO/ISAM mutation (II-09 §33).</summary>
    public bool ReplayPermitted => false;
}

/// <summary>
/// Explicit header, catalog, row, and allocation epoch revalidation required after confirmed reacquisition across a
/// genuine gap before admitting new work (II-09 §33 row 5, T-LOCK-59).
/// </summary>
public sealed record FileCatalogRowAllocationRevalidation(
    HandleIncarnationId HandleIncarnation,
    ulong HeaderEpoch,
    ulong CatalogGeneration,
    ulong RowLayoutGeneration,
    ulong AllocationExtentPages,
    bool HeaderValidated,
    bool CatalogValidated,
    bool RowValidated,
    bool AllocationValidated,
    string Detail)
{
    public bool AllChecksPassed => HeaderValidated && CatalogValidated && RowValidated && AllocationValidated;
}

/// <summary>Result of checking grant ownership against the active <see cref="HandleIncarnationId"/>.</summary>
public sealed record GrantOwnershipCheck(
    ulong GrantId,
    HandleIncarnationId? BoundIncarnation,
    HandleIncarnationId CurrentIncarnation,
    bool ValidForCurrentHandle,
    string Reason);

/// <summary>Controlled fault-injection decision evaluated at one <see cref="NetworkFaultBoundary"/>.</summary>
public sealed record NetworkFaultInjectionDecision(
    bool InjectFault,
    NetworkFaultBoundary Boundary,
    NetworkChannelDisposition Disposition,
    int? NativeError = null,
    bool SingleChannelRequestSucceeded = false,
    string? Detail = null)
{
    public static NetworkFaultInjectionDecision Pass(NetworkFaultBoundary boundary) =>
        new(false, boundary, NetworkChannelDisposition.Healthy);
}

/// <summary>
/// Deterministic fault-injection seam for interrupting acquisition, grant notification, publication, flush, unlock,
/// and Close separately (II-09 §33, R-LOCK-4/WRITE-NET).
/// </summary>
public interface INetworkSessionFaultInjector
{
    NetworkFaultInjectionDecision Evaluate(
        NetworkFaultBoundary boundary,
        HandleIncarnationId handleIncarnation,
        ulong operationId,
        string? targetDetail = null);
}

/// <summary>Default no-fault injector for normal execution.</summary>
public sealed class NoOpNetworkSessionFaultInjector : INetworkSessionFaultInjector
{
    public static NoOpNetworkSessionFaultInjector Instance { get; } = new();

    public NetworkFaultInjectionDecision Evaluate(
        NetworkFaultBoundary boundary,
        HandleIncarnationId handleIncarnation,
        ulong operationId,
        string? targetDetail = null) =>
        NetworkFaultInjectionDecision.Pass(boundary);
}

/// <summary>Delegate-backed fault injector for controlled deterministic tests across every II-09 §33 boundary.</summary>
public sealed class DelegateNetworkSessionFaultInjector(
    Func<NetworkFaultBoundary, HandleIncarnationId, ulong, string?, NetworkFaultInjectionDecision> evaluator) : INetworkSessionFaultInjector
{
    private readonly Func<NetworkFaultBoundary, HandleIncarnationId, ulong, string?, NetworkFaultInjectionDecision> _evaluator =
        evaluator ?? throw new ArgumentNullException(nameof(evaluator));

    public NetworkFaultInjectionDecision Evaluate(
        NetworkFaultBoundary boundary,
        HandleIncarnationId handleIncarnation,
        ulong operationId,
        string? targetDetail = null) =>
        _evaluator(boundary, handleIncarnation, operationId, targetDetail);
}

/// <summary>
/// Supervises SMB2/network handle incarnations, grant evidence, certificate invalidation, durable-open suspension,
/// uncertain write non-replay, and post-gap revalidation (II-09 §33, T-LOCK-59, R-LOCK-4/WRITE-NET).
/// Uses the OS redirector through the VFS rather than implementing a custom SMB client inside the pager.
/// </summary>
public sealed class NetworkSessionSupervisor
{
    private readonly Lock _latch = new();
    private readonly Dictionary<ulong, BoundGrantEntry> _grants = [];
    private readonly Dictionary<ulong, BoundRequestEntry> _requests = [];
    private readonly List<BoundCertificateEntry> _certificates = [];
    private readonly Dictionary<ulong, UncertainWriteOutcome> _uncertainWrites = [];
    private readonly List<FileCatalogRowAllocationRevalidation> _revalidations = [];
    private readonly List<NetworkFaultBoundary> _observedFaultBoundaries = [];

    private FileIdentity _fileIdentity;
    private string _normalizedPath;
    private ulong _sessionIncarnation;
    private HandleIncarnationId _currentIncarnation;
    private NetworkHandleEvidenceState _state = NetworkHandleEvidenceState.Established;
    private NetworkChannelDisposition _lastDisposition = NetworkChannelDisposition.Healthy;
    private bool _freshOperationsFrozen;
    private bool _requiresRevalidation;
    private string _detail = "Handle incarnation established.";

    public NetworkSessionSupervisor(
        FileIdentity fileIdentity,
        string normalizedPath,
        ulong sessionIncarnation,
        SmbEnvironmentProfile? environment = null,
        INetworkSessionFaultInjector? faultInjector = null,
        ExternalPublicationGate? publicationGate = null)
    {
        ArgumentNullException.ThrowIfNull(fileIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPath);
        _fileIdentity = fileIdentity;
        _normalizedPath = normalizedPath;
        _sessionIncarnation = sessionIncarnation;
        _currentIncarnation = new HandleIncarnationId(1);
        Environment = environment ?? SmbEnvironmentProfile.CreateConstructedModel();
        FaultInjector = faultInjector ?? NoOpNetworkSessionFaultInjector.Instance;
        PublicationGate = publicationGate;
    }

    public SmbEnvironmentProfile Environment { get; }

    public INetworkSessionFaultInjector FaultInjector { get; }

    public ExternalPublicationGate? PublicationGate { get; }

    public HandleIncarnationId CurrentHandleIncarnation
    {
        get
        {
            lock (_latch)
            {
                return _currentIncarnation;
            }
        }
    }

    public NetworkHandleEvidenceState State
    {
        get
        {
            lock (_latch)
            {
                return _state;
            }
        }
    }

    public IReadOnlyList<UncertainWriteOutcome> UncertainWrites
    {
        get
        {
            lock (_latch)
            {
                return [.. _uncertainWrites.Values];
            }
        }
    }

    public IReadOnlyList<FileCatalogRowAllocationRevalidation> Revalidations
    {
        get
        {
            lock (_latch)
            {
                return [.. _revalidations];
            }
        }
    }

    public IReadOnlyList<NetworkFaultBoundary> ObservedFaultBoundaries
    {
        get
        {
            lock (_latch)
            {
                return [.. _observedFaultBoundaries];
            }
        }
    }

    /// <summary>Capture an immutable snapshot of current handle evidence.</summary>
    public NetworkHandleEvidence SnapshotEvidence()
    {
        lock (_latch)
        {
            return SnapshotEvidenceLocked();
        }
    }

    /// <summary>
    /// Retain a grant/request identity that arrived across a durable-open suspension race (II-09 §33 row 2,
    /// <c>NetworkFaultBoundary.GrantNotification</c>) so it is never lost while evidence is suspended.
    /// </summary>
    public void RetainGrantUnderSuspendedEvidence(NativeGrant grant, NativeRangeRequest? sourceRequest = null)
    {
        ArgumentNullException.ThrowIfNull(grant);
        lock (_latch)
        {
            _grants[grant.GrantId] = new BoundGrantEntry(grant, _currentIncarnation, Active: true);
            if (sourceRequest is not null)
            {
                _requests[sourceRequest.RequestId] = new BoundRequestEntry(sourceRequest, _currentIncarnation, Active: true);
            }
        }
    }

    /// <summary>
    /// Execute a controlled Close transition checking <see cref="NetworkFaultBoundary.Close"/> (II-09 §33).
    /// If Close is interrupted by an uncertain/suspended fault, retains unresolved obligations instead of fabricating
    /// clean teardown.
    /// </summary>
    public NetworkHandleEvidence CloseHandle(ulong operationId, string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        NetworkFaultInjectionDecision closeFault = CheckFaultBoundary(
            NetworkFaultBoundary.Close,
            operationId,
            targetDetail: detail);
        if (closeFault.InjectFault)
        {
            return SnapshotEvidence();
        }
        return ConfirmHandleClosed(detail);
    }
    /// <summary>Bind a newly acquired <see cref="NativeGrant"/> (and optional source request) strictly to the active handle incarnation.</summary>
    public bool TryRegisterGrant(NativeGrant grant, NativeRangeRequest? sourceRequest, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(grant);
        lock (_latch)
        {
            if (!CanAdmitFreshLocked(isMutation: false, out refusal))
            {
                return false;
            }
            _grants[grant.GrantId] = new BoundGrantEntry(grant, _currentIncarnation, Active: true);
            if (sourceRequest is not null)
            {
                _requests[sourceRequest.RequestId] = new BoundRequestEntry(sourceRequest, _currentIncarnation, Active: true);
            }
            refusal = null;
            return true;
        }
    }

    /// <summary>Record a pending native range request bound to the active handle incarnation.</summary>
    public bool TryRegisterPendingRequest(NativeRangeRequest request, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_latch)
        {
            if (!CanAdmitFreshLocked(isMutation: false, out refusal))
            {
                return false;
            }
            _requests[request.RequestId] = new BoundRequestEntry(request, _currentIncarnation, Active: true);
            refusal = null;
            return true;
        }
    }

    /// <summary>Bind a <see cref="NativeReadCertificate"/> strictly to the active handle incarnation.</summary>
    public bool TryRegisterCertificate(NativeReadCertificate certificate, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        lock (_latch)
        {
            if (!CanAdmitFreshLocked(isMutation: false, out refusal))
            {
                return false;
            }
            _certificates.Add(new BoundCertificateEntry(certificate, _currentIncarnation));
            refusal = null;
            return true;
        }
    }

    /// <summary>
    /// Verify whether <paramref name="grant"/> is valid for the active <see cref="HandleIncarnationId"/>.
    /// Grants from a closed or replaced handle NEVER transfer by pathname or persistent <see cref="FileIdentity"/>
    /// (II-09 §33 row 3, T-LOCK-59).
    /// </summary>
    public GrantOwnershipCheck ValidateGrantForCurrentIncarnation(NativeGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        lock (_latch)
        {
            if (!_grants.TryGetValue(grant.GrantId, out BoundGrantEntry? entry))
            {
                return new GrantOwnershipCheck(
                    grant.GrantId,
                    null,
                    _currentIncarnation,
                    false,
                    $"Grant {grant.GrantId} is not registered with this NetworkSessionSupervisor.");
            }
            if (entry.Incarnation != _currentIncarnation)
            {
                return new GrantOwnershipCheck(
                    grant.GrantId,
                    entry.Incarnation,
                    _currentIncarnation,
                    false,
                    $"Grant {grant.GrantId} belongs to replaced handle incarnation {entry.Incarnation}, not current {_currentIncarnation}; grants never inherit by pathname or FileIdentity (II-09 §33).");
            }
            if (!entry.Active || grant.ReleaseState != NativeGrantReleaseState.Active)
            {
                return new GrantOwnershipCheck(
                    grant.GrantId,
                    entry.Incarnation,
                    _currentIncarnation,
                    false,
                    $"Grant {grant.GrantId} is no longer active (entryActive={entry.Active}, releaseState={grant.ReleaseState}).");
            }
            if (_freshOperationsFrozen
                || _state is NetworkHandleEvidenceState.EvidenceSuspended
                    or NetworkHandleEvidenceState.ConfirmedClosed
                    or NetworkHandleEvidenceState.ReacquiredAwaitingRevalidation
                    or NetworkHandleEvidenceState.WriteUncertainRestricted)
            {
                return new GrantOwnershipCheck(
                    grant.GrantId,
                    entry.Incarnation,
                    _currentIncarnation,
                    false,
                    $"Grant {grant.GrantId} cannot authorize fresh work while handle evidence state is {_state} (frozen={_freshOperationsFrozen}).");
            }
            return new GrantOwnershipCheck(
                grant.GrantId,
                entry.Incarnation,
                _currentIncarnation,
                true,
                $"Grant {grant.GrantId} is active on current incarnation {_currentIncarnation} ({_state}).");
        }
    }

    /// <summary>Check whether fresh operations (reads or mutations) may be admitted under the current network evidence state.</summary>
    public bool CanAdmitFreshOperation(bool isMutation, out string? refusal)
    {
        lock (_latch)
        {
            return CanAdmitFreshLocked(isMutation, out refusal);
        }
    }

    /// <summary>
    /// Evaluate the controlled <see cref="INetworkSessionFaultInjector"/> at one <see cref="NetworkFaultBoundary"/>
    /// (acquisition, grant notification, publication, flush, unlock, or Close) and apply the corresponding II-09 §33
    /// state transition when a fault fires.
    /// </summary>
    public NetworkFaultInjectionDecision CheckFaultBoundary(
        NetworkFaultBoundary boundary,
        ulong operationId,
        ulong attemptSerial = 0,
        LockerId? lockerId = null,
        int lastSubmittedEffectIndex = -1,
        string? targetDetail = null)
    {
        HandleIncarnationId current;
        lock (_latch)
        {
            current = _currentIncarnation;
        }

        NetworkFaultInjectionDecision decision = FaultInjector.Evaluate(boundary, current, operationId, targetDetail);
        if (!decision.InjectFault)
        {
            return decision;
        }

        string detail = decision.Detail ?? $"Injected network fault at boundary {boundary} ({decision.Disposition}).";
        lock (_latch)
        {
            _observedFaultBoundaries.Add(boundary);
        }

        switch (decision.Disposition)
        {
            case NetworkChannelDisposition.SingleChannelFailureSessionUsable:
                ReportSingleChannelFailure(operationId, decision.SingleChannelRequestSucceeded, decision.NativeError, detail);
                break;

            case NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended:
                ReportTransportInterruptionDurableOpen(detail);
                break;

            case NetworkChannelDisposition.HandleClosedOrReplaced:
                ConfirmHandleClosed(detail);
                break;

            case NetworkChannelDisposition.WriteOrFlushOutcomeUncertain:
                ReportUncertainWriteOrFlush(
                    operationId,
                    attemptSerial,
                    lockerId ?? new LockerId(0),
                    boundary,
                    lastSubmittedEffectIndex,
                    detail);
                break;

            case NetworkChannelDisposition.ReacquiredAfterGapPendingRevalidation:
                lock (_latch)
                {
                    _lastDisposition = NetworkChannelDisposition.ReacquiredAfterGapPendingRevalidation;
                    _state = NetworkHandleEvidenceState.ReacquiredAwaitingRevalidation;
                    _requiresRevalidation = true;
                    _freshOperationsFrozen = true;
                    _detail = detail;
                }
                break;
        }

        return decision;
    }

    /// <summary>
    /// Row 1 of II-09 §33: One channel fails while the connection/session remains usable.
    /// Classifies from the backend's actual request result without falsely killing the file session or revoking
    /// confirmed surviving grants.
    /// </summary>
    public SingleChannelFailureOutcome ReportSingleChannelFailure(
        ulong requestId,
        bool requestSucceeded,
        int? nativeError,
        string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        lock (_latch)
        {
            _lastDisposition = NetworkChannelDisposition.SingleChannelFailureSessionUsable;
            if (_requests.TryGetValue(requestId, out BoundRequestEntry? req))
            {
                req.Request.Outcome = requestSucceeded ? NativeRangeOutcome.Granted : NativeRangeOutcome.Failed;
                req.Request.FailureError = requestSucceeded ? null : nativeError;
                req.Request.FailureDetail = requestSucceeded ? null : detail;
            }
            int surviving = _grants.Values.Count(g =>
                g.Active
                && g.Incarnation == _currentIncarnation
                && g.Grant.ReleaseState == NativeGrantReleaseState.Active);
            _detail = $"Single-channel failure for request {requestId} (succeeded={requestSucceeded}, err={nativeError}): session remains usable with {surviving} surviving grant(s). {detail}";
            return new SingleChannelFailureOutcome(
                requestId,
                requestSucceeded,
                nativeError,
                SessionRemainsUsable: _state is NetworkHandleEvidenceState.Established or NetworkHandleEvidenceState.ConfirmedContinuation or NetworkHandleEvidenceState.Revalidated,
                ConfirmedSurvivingGrants: surviving,
                Detail: _detail);
        }
    }

    /// <summary>
    /// Row 2 of II-09 §33: A durable/resilient open is retained by the server across transport interruption.
    /// Transitions to <see cref="NetworkHandleEvidenceState.EvidenceSuspended"/>, freezes fresh operations that depend
    /// on old grants, and retains all old <see cref="NativeGrant"/> / <see cref="NativeRangeRequest"/> identities until
    /// confirmed continuation or confirmed closure.
    /// </summary>
    public NetworkHandleEvidence ReportTransportInterruptionDurableOpen(string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        lock (_latch)
        {
            _state = NetworkHandleEvidenceState.EvidenceSuspended;
            _lastDisposition = NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended;
            _freshOperationsFrozen = true;
            _detail = $"Durable/resilient open evidence suspended (UnresolvedOldOpen); fresh dependent operations frozen while retaining old grant/request identities. {detail}";
            return SnapshotEvidenceLocked();
        }
    }

    /// <summary>
    /// Resolve Row 2 suspension as <see cref="NetworkHandleEvidenceState.ConfirmedContinuation"/>: backend confirmed
    /// the server preserved the exact handle incarnation and its surviving grants.
    /// </summary>
    public NetworkHandleEvidence ConfirmDurableOpenContinuation(string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        lock (_latch)
        {
            if (_state != NetworkHandleEvidenceState.EvidenceSuspended)
            {
                throw new InvalidOperationException($"Cannot confirm durable-open continuation from state {_state}.");
            }
            _state = _uncertainWrites.Count > 0
                ? NetworkHandleEvidenceState.WriteUncertainRestricted
                : NetworkHandleEvidenceState.ConfirmedContinuation;
            _freshOperationsFrozen = _uncertainWrites.Count > 0;
            _detail = $"Backend confirmed durable-open continuation on {_currentIncarnation}. {detail}";
            return SnapshotEvidenceLocked();
        }
    }

    /// <summary>
    /// Resolve Row 2 suspension (or Row 3 close) as <see cref="NetworkHandleEvidenceState.ConfirmedClosed"/>:
    /// revokes certificates and invalidates grants bound to the closed incarnation without erasing retained obligations.
    /// </summary>
    public NetworkHandleEvidence ConfirmHandleClosed(string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        lock (_latch)
        {
            InvalidateCurrentIncarnationLocked($"Handle {_currentIncarnation} confirmed closed: {detail}");
            _state = NetworkHandleEvidenceState.ConfirmedClosed;
            _lastDisposition = NetworkChannelDisposition.HandleClosedOrReplaced;
            _freshOperationsFrozen = true;
            _requiresRevalidation = true;
            _detail = $"Handle {_currentIncarnation} confirmed closed; grants and certificates invalidated. {detail}";
            return SnapshotEvidenceLocked();
        }
    }

    /// <summary>
    /// Row 3 of II-09 §33: Application-level handle replacement / reopen.
    /// Allocates a strictly new <see cref="HandleIncarnationId"/>, invalidates all grants, pending source permissions,
    /// and <see cref="NativeReadCertificate"/> freshness evidence bound to the old incarnation, and requires explicit
    /// <see cref="CompleteRevalidation"/> (Row 5) before admitting new work. Never inherits grants by pathname or
    /// persistent <see cref="FileIdentity"/>.
    /// </summary>
    public NetworkHandleEvidence ReopenHandle(
        FileIdentity fileIdentity,
        string normalizedPath,
        string reason,
        ulong? newSessionIncarnation = null)
    {
        ArgumentNullException.ThrowIfNull(fileIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_latch)
        {
            HandleIncarnationId previous = _currentIncarnation;
            InvalidateCurrentIncarnationLocked($"Handle {previous} replaced by application reopen: {reason}");

            _fileIdentity = fileIdentity;
            _normalizedPath = normalizedPath;
            if (newSessionIncarnation is { } inc)
            {
                _sessionIncarnation = inc;
            }
            _currentIncarnation = new HandleIncarnationId(previous.Value + 1);
            _state = NetworkHandleEvidenceState.ReacquiredAwaitingRevalidation;
            _lastDisposition = NetworkChannelDisposition.ReacquiredAfterGapPendingRevalidation;
            _freshOperationsFrozen = true;
            _requiresRevalidation = true;
            _detail = $"Reopened handle with strictly new incarnation {_currentIncarnation} (replacing {previous}); old grants non-inheritable even for matching FileIdentity/pathname; revalidation required. {reason}";
            return SnapshotEvidenceLocked();
        }
    }

    /// <summary>
    /// Row 4 of II-09 §33: Record an uncertain write or flush outcome across disconnect. Transitions participant into
    /// <see cref="NetworkHandleEvidenceState.WriteUncertainRestricted"/> and permanently forbids replaying
    /// <paramref name="operationId"/> across reconnect.
    /// </summary>
    public UncertainWriteOutcome ReportUncertainWriteOrFlush(
        ulong operationId,
        ulong attemptSerial,
        LockerId lockerId,
        NetworkFaultBoundary boundary,
        int lastSubmittedEffectIndex,
        string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        lock (_latch)
        {
            var outcome = new UncertainWriteOutcome(
                operationId,
                attemptSerial,
                lockerId,
                _currentIncarnation,
                _fileIdentity,
                boundary,
                lastSubmittedEffectIndex,
                detail);
            _uncertainWrites[operationId] = outcome;
            _state = NetworkHandleEvidenceState.WriteUncertainRestricted;
            _lastDisposition = NetworkChannelDisposition.WriteOrFlushOutcomeUncertain;
            _freshOperationsFrozen = true;
            _detail = $"Uncertain write/flush outcome for operation {operationId} at {boundary}; replay forbidden across reconnect (II-09 §33). {detail}";
            return outcome;
        }
    }

    /// <summary>
    /// Explicitly query whether <paramref name="operationId"/> (or matching <see cref="UncertainWriteOutcome.AttemptSerial"/>)
    /// may be replayed after reconnect (II-09 §33 row 4). Always returns <c>false</c> for any uncertain operation.
    /// </summary>
    public bool CanReplayOperation(ulong operationId, out string? refusal)
    {
        lock (_latch)
        {
            if (_uncertainWrites.TryGetValue(operationId, out UncertainWriteOutcome? uncertain))
            {
                refusal = $"Operation {operationId} (attempt {uncertain.AttemptSerial}) has an uncertain {uncertain.FaultBoundary} outcome on {uncertain.HandleIncarnation}; reconnect is NEVER permission to replay a DAO/ISAM mutation (II-09 §33).";
                return false;
            }
            foreach (UncertainWriteOutcome entry in _uncertainWrites.Values)
            {
                if (entry.AttemptSerial != 0 && entry.AttemptSerial == operationId)
                {
                    refusal = $"Attempt {operationId} (operation {entry.OperationId}) has an uncertain {entry.FaultBoundary} outcome on {entry.HandleIncarnation}; reconnect is NEVER permission to replay a DAO/ISAM mutation (II-09 §33).";
                    return false;
                }
            }
            refusal = null;
            return true;
        }
    }

    /// <summary>
    /// Row 5 of II-09 §33: Complete explicit header, catalog, row, and allocation epoch revalidation after confirmed
    /// reacquisition across a genuine gap before admitting new work. Refuses to resurrect a closed or suspended handle
    /// without an explicit <see cref="ReopenHandle"/>.
    /// </summary>
    public bool CompleteRevalidation(FileCatalogRowAllocationRevalidation revalidation, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(revalidation);
        lock (_latch)
        {
            if (_state != NetworkHandleEvidenceState.ReacquiredAwaitingRevalidation)
            {
                refusal = $"Cannot complete revalidation while handle {_currentIncarnation} is in state {_state}; explicit reopen after a gap is required (II-09 §33).";
                return false;
            }
            if (revalidation.HandleIncarnation != _currentIncarnation)
            {
                refusal = $"Revalidation target {revalidation.HandleIncarnation} does not match current handle incarnation {_currentIncarnation}.";
                return false;
            }
            if (!revalidation.AllChecksPassed)
            {
                refusal = $"Revalidation failed (header={revalidation.HeaderValidated}, catalog={revalidation.CatalogValidated}, row={revalidation.RowValidated}, allocation={revalidation.AllocationValidated}): {revalidation.Detail}";
                return false;
            }

            _revalidations.Add(revalidation);
            _requiresRevalidation = false;
            _freshOperationsFrozen = false;
            _state = _uncertainWrites.Count > 0
                ? NetworkHandleEvidenceState.WriteUncertainRestricted
                : NetworkHandleEvidenceState.Revalidated;
            _detail = _uncertainWrites.Count > 0
                ? $"Handle {_currentIncarnation} revalidated for fresh non-replay inspection, while {_uncertainWrites.Count} uncertain write(s) remain non-replayable."
                : $"Handle {_currentIncarnation} revalidated (header={revalidation.HeaderEpoch}, catalog={revalidation.CatalogGeneration}, row={revalidation.RowLayoutGeneration}, extent={revalidation.AllocationExtentPages} pages).";
            refusal = null;
            return true;
        }
    }

    /// <summary>
    /// Verify whether a retained local historical <see cref="ReadView"/> remains readable under its separate read-view
    /// policy even while fresh network operations are suspended or awaiting revalidation (II-09 §33 row 5, T-LOCK-59).
    /// When fresh network reads are not currently admitted, requires local resident or spilled backing so an
    /// unmaterialized page cannot trigger a live native reload.
    /// </summary>
    public bool CanReadRetainedHistoricalView(ReadView view, PageCache cache, ulong pageNumber, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(cache);
        if (cache.IsClosed)
        {
            refusal = "PageCache is closed.";
            return false;
        }
        ImageId? resolved = cache.ResolveExternalView(view, pageNumber);
        if (resolved is null)
        {
            refusal = $"Retained ReadView {view.Serial} has no preserved local image for page {pageNumber}; historical views remain usable ONLY under their separate read-view backing policy (II-09 §33).";
            return false;
        }
        bool freshAllowed = CanAdmitFreshOperation(isMutation: false, out _);
        if (!freshAllowed && !cache.IsResident(resolved.Value) && !cache.IsSpilled(resolved.Value))
        {
            refusal = $"Retained ReadView {view.Serial} has no locally materialized (resident or spilled) backing for page {pageNumber} while network handle is not admitted for fresh native loads (II-09 §33).";
            return false;
        }
        refusal = null;
        return true;
    }

    private bool CanAdmitFreshLocked(bool isMutation, out string? refusal)
    {
        if (_state == NetworkHandleEvidenceState.ConfirmedClosed)
        {
            refusal = $"Handle {_currentIncarnation} is confirmed closed; reopen and revalidation required before admitting operations (II-09 §33).";
            return false;
        }
        if (_state == NetworkHandleEvidenceState.EvidenceSuspended || _freshOperationsFrozen)
        {
            refusal = $"Fresh operations are frozen while handle {_currentIncarnation} is in {_state} ({_lastDisposition}).";
            return false;
        }
        if (_requiresRevalidation || _state == NetworkHandleEvidenceState.ReacquiredAwaitingRevalidation)
        {
            refusal = $"Handle {_currentIncarnation} was reacquired after a gap and requires explicit FileCatalogRowAllocationRevalidation before admitting new work (II-09 §33).";
            return false;
        }
        if (isMutation && _uncertainWrites.Count > 0)
        {
            refusal = $"Participant has {_uncertainWrites.Count} unresolved uncertain write/flush outcome(s); fresh mutations and replays remain blocked until explicit resolution (II-09 §33).";
            return false;
        }
        refusal = null;
        return true;
    }

    private void InvalidateCurrentIncarnationLocked(string reason)
    {
        foreach (BoundGrantEntry entry in _grants.Values)
        {
            if (entry.Incarnation == _currentIncarnation)
            {
                entry.Active = false;
            }
        }
        foreach (BoundRequestEntry entry in _requests.Values)
        {
            if (entry.Incarnation == _currentIncarnation)
            {
                entry.Active = false;
            }
        }
        foreach (BoundCertificateEntry entry in _certificates)
        {
            if (entry.Incarnation == _currentIncarnation && entry.Certificate.IsLive)
            {
                entry.Certificate.Revoke(reason);
            }
        }
    }

    private NetworkHandleEvidence SnapshotEvidenceLocked() =>
        new(
            _fileIdentity,
            _normalizedPath,
            _currentIncarnation,
            _sessionIncarnation,
            _state,
            _lastDisposition,
            Environment,
            [.. _grants.Values.Where(g => g.Active && g.Grant.ReleaseState != NativeGrantReleaseState.Released).Select(static g => g.Grant.GrantId)],
            [.. _requests.Values.Where(r => r.Active).Select(static r => r.Request.RequestId)],
            _freshOperationsFrozen,
            _requiresRevalidation,
            _uncertainWrites.Count > 0,
            _detail);

    private sealed class BoundGrantEntry(NativeGrant grant, HandleIncarnationId incarnation, bool Active)
    {
        public NativeGrant Grant { get; } = grant;
        public HandleIncarnationId Incarnation { get; } = incarnation;
        public bool Active { get; set; } = Active;
    }

    private sealed class BoundRequestEntry(NativeRangeRequest request, HandleIncarnationId incarnation, bool Active)
    {
        public NativeRangeRequest Request { get; } = request;
        public HandleIncarnationId Incarnation { get; } = incarnation;
        public bool Active { get; set; } = Active;
    }

    private sealed record BoundCertificateEntry(NativeReadCertificate Certificate, HandleIncarnationId Incarnation);
}

/// <summary>
/// Structured coordination measurement snapshot at the native operation boundary (II-09 §34, T-LOCK-60; II-14 §37).
/// Charges retained image bytes separately from cache residency and attributes contention to concrete shared pages.
/// </summary>
public sealed record CoordinationMeasurementCounters
{
    public long ExternalAcquisitions { get; init; }

    public long LocalOwnerLookups { get; init; }

    public long WaitNodeCreations { get; init; }

    public long ViewSelections { get; init; }

    public long ImagePinOperations { get; init; }

    public long WorkerTaskSubmissions { get; init; }

    public long HistoricalViewRegistrations { get; init; }

    public long DistinctChangedPages { get; init; }

    public long IntermediateRevisions { get; init; }

    public long ProtectedReadRebaseBytes { get; init; }

    public long HistoryCopiedBytes { get; init; }

    public long HistorySpilledBytes { get; init; }

    /// <summary>Bytes retained by historical views/readers, charged separately from <see cref="CacheResidentBytes"/> (II-09 §34).</summary>
    public long RetainedImageBytes { get; init; }

    /// <summary>Total resident cache frame bytes (distinct from reader/operation retention charges).</summary>
    public long CacheResidentBytes { get; init; }

    public long RetainedLockTicks { get; init; }

    public long SynchronizationCrossings { get; init; }

    /// <summary>Full-page codec input/output bytes (II-14 §37: MUST remain 0 for unencrypted reads).</summary>
    public long CodecInputOutputBytes { get; init; }

    /// <summary>Concrete shared-page conflict/contention counts (only actual lock or promotion conflicts).</summary>
    public IReadOnlyDictionary<ulong, long> ContendedPageHits { get; init; } = new Dictionary<ulong, long>();

    /// <summary>Concrete shared-page physical touches during mutation preparation (distinct from lock conflicts).</summary>
    public IReadOnlyDictionary<ulong, long> SharedPageTouches { get; init; } = new Dictionary<ulong, long>();

    /// <summary>Breakdown of retention owners keeping historical images alive (e.g. RegisteredViews, PendingLoads).</summary>
    public IReadOnlyDictionary<string, long> RetentionAttribution { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>Compute the monotonic counter delta relative to <paramref name="baseline"/>.</summary>
    public CoordinationMeasurementCounters Subtract(CoordinationMeasurementCounters baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        var pageDelta = new Dictionary<ulong, long>();
        foreach ((ulong page, long hits) in ContendedPageHits)
        {
            long prev = baseline.ContendedPageHits.GetValueOrDefault(page);
            long diff = hits - prev;
            if (diff != 0)
            {
                pageDelta[page] = diff;
            }
        }
        var touchDelta = new Dictionary<ulong, long>();
        foreach ((ulong page, long touches) in SharedPageTouches)
        {
            long prev = baseline.SharedPageTouches.GetValueOrDefault(page);
            long diff = touches - prev;
            if (diff != 0)
            {
                touchDelta[page] = diff;
            }
        }
        return new CoordinationMeasurementCounters
        {
            ExternalAcquisitions = ExternalAcquisitions - baseline.ExternalAcquisitions,
            LocalOwnerLookups = LocalOwnerLookups - baseline.LocalOwnerLookups,
            WaitNodeCreations = WaitNodeCreations - baseline.WaitNodeCreations,
            ViewSelections = ViewSelections - baseline.ViewSelections,
            ImagePinOperations = ImagePinOperations - baseline.ImagePinOperations,
            WorkerTaskSubmissions = WorkerTaskSubmissions - baseline.WorkerTaskSubmissions,
            HistoricalViewRegistrations = HistoricalViewRegistrations - baseline.HistoricalViewRegistrations,
            DistinctChangedPages = DistinctChangedPages - baseline.DistinctChangedPages,
            IntermediateRevisions = IntermediateRevisions - baseline.IntermediateRevisions,
            ProtectedReadRebaseBytes = ProtectedReadRebaseBytes - baseline.ProtectedReadRebaseBytes,
            HistoryCopiedBytes = HistoryCopiedBytes - baseline.HistoryCopiedBytes,
            HistorySpilledBytes = HistorySpilledBytes - baseline.HistorySpilledBytes,
            RetainedImageBytes = RetainedImageBytes,
            CacheResidentBytes = CacheResidentBytes,
            RetainedLockTicks = RetainedLockTicks - baseline.RetainedLockTicks,
            SynchronizationCrossings = SynchronizationCrossings - baseline.SynchronizationCrossings,
            CodecInputOutputBytes = CodecInputOutputBytes - baseline.CodecInputOutputBytes,
            ContendedPageHits = pageDelta,
            SharedPageTouches = touchDelta,
            RetentionAttribution = RetentionAttribution,
        };
    }
}

/// <summary>
/// Thread-safe, low-overhead counter collector for II-09 §34 (<c>T-LOCK-60</c>) and II-14 §37 codec byte accounting.
/// </summary>
public sealed class CoordinationMeasurementTracker
{
    private long _externalAcquisitions;
    private long _localOwnerLookups;
    private long _waitNodeCreations;
    private long _viewSelections;
    private long _imagePinOperations;
    private long _workerTaskSubmissions;
    private long _historicalViewRegistrations;
    private long _distinctChangedPages;
    private long _intermediateRevisions;
    private long _protectedReadRebaseBytes;
    private long _historyCopiedBytes;
    private long _historySpilledBytes;
    private long _retainedLockTicks;
    private long _synchronizationCrossings;
    private long _codecInputOutputBytes;
    private readonly ConcurrentDictionary<ulong, long> _contendedPages = [];
    private readonly ConcurrentDictionary<ulong, long> _sharedPageTouches = [];

    public void RecordExternalAcquisition(long count = 1) => Interlocked.Add(ref _externalAcquisitions, count);

    public void RecordLocalOwnerLookup(long count = 1) => Interlocked.Add(ref _localOwnerLookups, count);

    public void RecordWaitNodeCreation(long count = 1) => Interlocked.Add(ref _waitNodeCreations, count);

    public void RecordViewSelection(long count = 1) => Interlocked.Add(ref _viewSelections, count);

    public void RecordImagePin(long count = 1) => Interlocked.Add(ref _imagePinOperations, count);

    public void RecordWorkerTaskSubmission(long count = 1) => Interlocked.Add(ref _workerTaskSubmissions, count);

    public void RecordHistoricalViewRegistration(long count = 1) => Interlocked.Add(ref _historicalViewRegistrations, count);

    public void RecordMutationMetrics(
        long distinctChangedPages,
        long intermediateRevisions,
        long protectedReadRebaseBytes,
        long historyCopiedBytes = 0,
        long historySpilledBytes = 0)
    {
        if (distinctChangedPages != 0)
        {
            Interlocked.Add(ref _distinctChangedPages, distinctChangedPages);
        }
        if (intermediateRevisions != 0)
        {
            Interlocked.Add(ref _intermediateRevisions, intermediateRevisions);
        }
        if (protectedReadRebaseBytes != 0)
        {
            Interlocked.Add(ref _protectedReadRebaseBytes, protectedReadRebaseBytes);
        }
        if (historyCopiedBytes != 0)
        {
            Interlocked.Add(ref _historyCopiedBytes, historyCopiedBytes);
        }
        if (historySpilledBytes != 0)
        {
            Interlocked.Add(ref _historySpilledBytes, historySpilledBytes);
        }
    }

    public void RecordRetainedLockTicks(long ticks) => Interlocked.Add(ref _retainedLockTicks, ticks);

    public void RecordSynchronizationCrossing(long count = 1) => Interlocked.Add(ref _synchronizationCrossings, count);

    public void RecordCodecBytes(long bytes) => Interlocked.Add(ref _codecInputOutputBytes, bytes);

    public void RecordContendedPage(ulong pageNumber, long count = 1) =>
        _contendedPages.AddOrUpdate(pageNumber, count, (_, existing) => existing + count);

    public void RecordSharedPageTouch(ulong pageNumber, long count = 1) =>
        _sharedPageTouches.AddOrUpdate(pageNumber, count, (_, existing) => existing + count);

    /// <summary>
    /// Capture an immutable <see cref="CoordinationMeasurementCounters"/> snapshot. When <paramref name="cache"/> is
    /// provided, charges retained historical/owned image bytes separately from cache residency in one atomic latch
    /// snapshot (II-09 §34, T-LOCK-60).
    /// </summary>
    public CoordinationMeasurementCounters CaptureSnapshot(PageCache? cache = null)
    {
        long retainedBytes = 0;
        long residentBytes = 0;
        long historySpilled = Volatile.Read(ref _historySpilledBytes);
        var attribution = new Dictionary<string, long>(StringComparer.Ordinal);

        if (cache is not null)
        {
            PageCache.CacheRetentionSnapshot retention = cache.CaptureRetentionAccounting();
            retainedBytes = Math.Max(retention.OwnedDistinctImageBytes, retention.RetainedHistoryBytes);
            residentBytes = retention.ResidentImageBytes;
            historySpilled = Math.Max(historySpilled, checked(retention.SpillWrites * cache.PageSize));
            attribution["RegisteredViews"] = retention.RegisteredViews;
            attribution["VisibleIntervals"] = retention.VisibleIntervals;
            attribution["RetainedHistoryImages"] = retention.RetainedHistoryImages;
            attribution["OwnedDistinctImages"] = retention.OwnedDistinctImages;
            attribution["OwnedResidentFrames"] = retention.OwnedResidentFrames;
            attribution["PendingLoads"] = retention.PendingLoads;
            attribution["PinnedFrames"] = retention.PinnedFrames;
        }

        return new CoordinationMeasurementCounters
        {
            ExternalAcquisitions = Volatile.Read(ref _externalAcquisitions),
            LocalOwnerLookups = Volatile.Read(ref _localOwnerLookups),
            WaitNodeCreations = Volatile.Read(ref _waitNodeCreations),
            ViewSelections = Volatile.Read(ref _viewSelections),
            ImagePinOperations = Volatile.Read(ref _imagePinOperations),
            WorkerTaskSubmissions = Volatile.Read(ref _workerTaskSubmissions),
            HistoricalViewRegistrations = Volatile.Read(ref _historicalViewRegistrations),
            DistinctChangedPages = Volatile.Read(ref _distinctChangedPages),
            IntermediateRevisions = Volatile.Read(ref _intermediateRevisions),
            ProtectedReadRebaseBytes = Volatile.Read(ref _protectedReadRebaseBytes),
            HistoryCopiedBytes = Volatile.Read(ref _historyCopiedBytes),
            HistorySpilledBytes = historySpilled,
            RetainedImageBytes = retainedBytes,
            CacheResidentBytes = residentBytes,
            RetainedLockTicks = Volatile.Read(ref _retainedLockTicks),
            SynchronizationCrossings = Volatile.Read(ref _synchronizationCrossings),
            CodecInputOutputBytes = Volatile.Read(ref _codecInputOutputBytes),
            ContendedPageHits = new Dictionary<ulong, long>(_contendedPages),
            SharedPageTouches = new Dictionary<ulong, long>(_sharedPageTouches),
            RetentionAttribution = attribution,
        };
    }
}
