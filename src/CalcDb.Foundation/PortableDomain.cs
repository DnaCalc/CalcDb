namespace CalcDb.Foundation;

/// <summary>
/// Deployment target family (W-02/portable-domain, II-14 §1, F-158). Build/host metadata, never stored in an Access file.
/// </summary>
public enum DeploymentTargetKind
{
    WindowsX64,
    Wasm32Browser,
    PortableNativeNonWindows,
}

/// <summary>Identifies one retained code deployment generation and its imported services (F-158).</summary>
public readonly record struct ProgramGenerationId(ulong Value)
{
    public bool IsValid => Value != 0;
}

/// <summary>Identifies one immutable published host/deployment binding instance (F-158, II-13 §23).</summary>
public readonly record struct HostBindingId(ulong Value)
{
    public bool IsValid => Value != 0;
}

/// <summary>Identifies the live memory instance containing interface objects, values and allocations (F-158).</summary>
public readonly record struct MemoryDomainId(string Value)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Value);
}

/// <summary>Identifies the compatible indirect-call table and typed entries (F-158).</summary>
public readonly record struct CallDomainId(string Value)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Value);
}

/// <summary>Identifies the CalcVBA runtime and allowed caller owner (F-158: storage brokers never invoke it).</summary>
public readonly record struct RuntimeOwnerId(string Value)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Value);
}

/// <summary>
/// Return and cleanup allocator domain descriptor across all Automation/internal allocation families (F-158, II-14 §1).
/// </summary>
public sealed record AllocatorDomainDescriptor(
    string BstrAllocatorId,
    string SafeArrayAllocatorId,
    string TaskMemoryAllocatorId,
    string InternalAllocatorId)
{
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(BstrAllocatorId) &&
        !string.IsNullOrWhiteSpace(SafeArrayAllocatorId) &&
        !string.IsNullOrWhiteSpace(TaskMemoryAllocatorId) &&
        !string.IsNullOrWhiteSpace(InternalAllocatorId);
}

/// <summary>
/// Storage route selected for a live file session (II-14 §4, F-160): each live file session has exactly one route.
/// </summary>
public enum StorageRouteKind
{
    DirectPreparedHandle,
    BrokerOwnedHandle,
    PrestagedDirectOnly,
    NativePositionedFile,
}

/// <summary>Byte transfer semantics supported by a concrete storage profile (II-14 §§3, 7; T-PLAT-10).</summary>
public enum ByteTransferSemantics
{
    None,
    PositionedReadOnly,
    PositionedReadWriteConservative,
    PositionedReadWriteWithProvedPrefix,
    SequentialStreamOnly,
}

/// <summary>Lock and admission behavior observed for a storage profile (II-14 §§3, 4; R-WASM-1/WASM-READERS).</summary>
public enum LockAdmissionSemantics
{
    None,
    ExclusiveProcessOnly,
    BrowserExclusiveSyncHandle,
    CooperatingHostWebLockWithNativeReadOnly,
    CooperatingHostWebLockOnly,
    NativeFileExclusiveAndLocalLockers,
}

/// <summary>How file incarnation identity is established (II-14 §§3, 4: isSameEntry/locator equality is insufficient).</summary>
public enum IncarnationIdentitySemantics
{
    None,
    LocatorOnlyUnqualified,
    CanonicalEntryKeyAndSessionIncarnation,
    NativeFileIdentity,
}

/// <summary>Namespace enumeration capability (distinguishes fixed prestaged files from dynamic acquisition).</summary>
public enum NamespaceEnumerationSemantics
{
    None,
    FixedPrestagedSetOnly,
    DynamicNamespaceEnumeration,
    NativeDirectoryEnumeration,
}

/// <summary>Update/mutation capability (II-14 §2: WritableStream replacement is not native in-place commit).</summary>
public enum UpdateMutationSemantics
{
    ReadOnly,
    InPlacePositionedWrite,
    AtomicStreamReplaceOnly,
    CreateAndInPlaceWrite,
}

/// <summary>Transaction scope semantics (II-14 §3: support flags do not establish cross-source distributed commit).</summary>
public enum TransactionScopeSemantics
{
    Unqualified,
    SingleDomainLocalLockersOnly,
    SingleSourceExclusiveOnly,
    PerSourceIndependentNoCrossSourceAtomicity,
}

/// <summary>Observed durability/flush semantics (II-14 §§3, 4: close does not imply flush).</summary>
public enum ObservedDurabilitySemantics
{
    Unobserved,
    ExplicitFlushAttemptsDeviceTransfer,
    NativeOsFlushObserved,
    CloseDoesNotFlush,
}

/// <summary>Operations evaluated against a granular <see cref="StorageProfileDescriptor"/> (II-14 §3).</summary>
public enum StorageOperationKind
{
    PositionedRead,
    PositionedWrite,
    ExactSuffixShortWriteRetry,
    Truncate,
    ExplicitFlush,
    DynamicOpenOrCreate,
    SharedManyReaders,
    MultiSourceAtomicCommit,
}

/// <summary>Result of checking whether a storage profile supports a requested operation.</summary>
public sealed record StorageOperationAdmission(bool IsAdmitted, string? RefusalReason, string Detail);

/// <summary>
/// Granular storage profile descriptor (II-14 §§3, 4, F-158): models byte transfers, lock/admission semantics,
/// stable incarnation identity, enumeration/update capabilities, transaction scope and observed durability rather than
/// reducing storage capability to flat <c>can_read</c>/<c>can_write</c> booleans.
/// </summary>
public sealed record StorageProfileDescriptor
{
    public required StorageRouteKind RouteKind { get; init; }
    public required ByteTransferSemantics ByteTransfers { get; init; }
    public required LockAdmissionSemantics LockAdmission { get; init; }
    public required IncarnationIdentitySemantics IncarnationIdentity { get; init; }
    public required NamespaceEnumerationSemantics Enumeration { get; init; }
    public required UpdateMutationSemantics Updates { get; init; }
    public required TransactionScopeSemantics TransactionScope { get; init; }
    public required ObservedDurabilitySemantics ObservedDurability { get; init; }
    public required bool SupportsTruncate { get; init; }
    public required string EvidenceProvenance { get; init; }

    /// <summary>
    /// Answer whether the profile admits <paramref name="operation"/>; missing capabilities yield a typed refusal
    /// without silently selecting a private format or unrelated engine (II-14 §3).
    /// </summary>
    public StorageOperationAdmission EvaluateOperation(StorageOperationKind operation) => operation switch
    {
        StorageOperationKind.PositionedRead =>
            ByteTransfers is ByteTransferSemantics.PositionedReadOnly or ByteTransferSemantics.PositionedReadWriteConservative or ByteTransferSemantics.PositionedReadWriteWithProvedPrefix &&
            IncarnationIdentity is IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation or IncarnationIdentitySemantics.NativeFileIdentity
                ? new StorageOperationAdmission(true, null, "Positioned byte reads admitted under verified incarnation.")
                : new StorageOperationAdmission(false, "UnsupportedStorageCapability.PositionedRead", $"ByteTransfers={ByteTransfers}, IncarnationIdentity={IncarnationIdentity} cannot service positioned reads."),

        StorageOperationKind.PositionedWrite =>
            ByteTransfers is ByteTransferSemantics.PositionedReadWriteConservative or ByteTransferSemantics.PositionedReadWriteWithProvedPrefix &&
            Updates is UpdateMutationSemantics.InPlacePositionedWrite or UpdateMutationSemantics.CreateAndInPlaceWrite &&
            IncarnationIdentity is IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation or IncarnationIdentitySemantics.NativeFileIdentity
                ? new StorageOperationAdmission(true, null, "In-place positioned writes admitted.")
                : Updates == UpdateMutationSemantics.AtomicStreamReplaceOnly
                    ? new StorageOperationAdmission(false, "NotModelled.WritableStreamInPlaceCommit", "Writable streams publish via close/replacement and cannot substitute for native in-place commit (II-14 §2).")
                    : new StorageOperationAdmission(false, "UnsupportedStorageCapability.PositionedWrite", $"Route={RouteKind}, ByteTransfers={ByteTransfers}, Updates={Updates}, IncarnationIdentity={IncarnationIdentity} does not admit in-place positioned writes."),

        StorageOperationKind.ExactSuffixShortWriteRetry =>
            ByteTransfers == ByteTransferSemantics.PositionedReadWriteWithProvedPrefix &&
            Updates is UpdateMutationSemantics.InPlacePositionedWrite or UpdateMutationSemantics.CreateAndInPlaceWrite &&
            IncarnationIdentity is IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation or IncarnationIdentitySemantics.NativeFileIdentity
                ? new StorageOperationAdmission(true, null, "Qualified contiguous prefix proof allows exact-suffix retry (T-PLAT-10).")
                : Updates == UpdateMutationSemantics.AtomicStreamReplaceOnly
                    ? new StorageOperationAdmission(false, "NotModelled.WritableStreamInPlaceCommit", "Writable streams publish via close/replacement and cannot perform in-place suffix retry (II-14 §2).")
                    : new StorageOperationAdmission(false, "UnsupportedStorageCapability.UnqualifiedShortWritePrefix", $"ByteTransfers={ByteTransfers}, Updates={Updates}, IncarnationIdentity={IncarnationIdentity} lacks proved contiguous prefix evidence and in-place write/incarnation for exact-suffix continuation (II-14 §7, T-PLAT-10)."),

        StorageOperationKind.Truncate =>
            SupportsTruncate &&
            ByteTransfers is ByteTransferSemantics.PositionedReadWriteConservative or ByteTransferSemantics.PositionedReadWriteWithProvedPrefix &&
            Updates is UpdateMutationSemantics.InPlacePositionedWrite or UpdateMutationSemantics.CreateAndInPlaceWrite &&
            IncarnationIdentity is IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation or IncarnationIdentitySemantics.NativeFileIdentity
                ? new StorageOperationAdmission(true, null, "File truncate admitted.")
                : new StorageOperationAdmission(false, "UnsupportedStorageCapability.Truncate", $"SupportsTruncate={SupportsTruncate}, ByteTransfers={ByteTransfers}, Updates={Updates}, IncarnationIdentity={IncarnationIdentity} does not admit truncate."),

        StorageOperationKind.ExplicitFlush =>
            ObservedDurability is ObservedDurabilitySemantics.ExplicitFlushAttemptsDeviceTransfer or ObservedDurabilitySemantics.NativeOsFlushObserved
                ? new StorageOperationAdmission(true, null, $"Explicit flush admitted ({ObservedDurability}).")
                : new StorageOperationAdmission(false, "UnsupportedStorageCapability.ExplicitFlush", $"ObservedDurability={ObservedDurability} provides no explicit device-transfer flush."),

        StorageOperationKind.DynamicOpenOrCreate =>
            RouteKind is StorageRouteKind.BrokerOwnedHandle or StorageRouteKind.NativePositionedFile &&
            Enumeration is NamespaceEnumerationSemantics.DynamicNamespaceEnumeration or NamespaceEnumerationSemantics.NativeDirectoryEnumeration
                ? new StorageOperationAdmission(true, null, "Dynamic namespace acquisition admitted.")
                : RouteKind == StorageRouteKind.PrestagedDirectOnly || Enumeration == NamespaceEnumerationSemantics.FixedPrestagedSetOnly
                    ? new StorageOperationAdmission(false, "NotImplemented.DynamicAcquisitionPrestagedOnly", "Prestaged-only sessions cannot acquire unprepared files during a blocking call (II-14 §4).")
                    : new StorageOperationAdmission(false, "UnsupportedStorageCapability.DynamicOpenOrCreate", $"Route={RouteKind}, Enumeration={Enumeration} cannot dynamically open or create entries."),

        StorageOperationKind.SharedManyReaders =>
            LockAdmission is LockAdmissionSemantics.CooperatingHostWebLockWithNativeReadOnly or LockAdmissionSemantics.CooperatingHostWebLockOnly or LockAdmissionSemantics.NativeFileExclusiveAndLocalLockers &&
            IncarnationIdentity is IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation or IncarnationIdentitySemantics.NativeFileIdentity
                ? new StorageOperationAdmission(true, null, $"Shared reader admission qualified ({LockAdmission}).")
                : new StorageOperationAdmission(false, "UnsupportedStorageCapability.SharedManyReaders", $"LockAdmission={LockAdmission}, IncarnationIdentity={IncarnationIdentity} does not qualify shared multi-reader exclusion (II-14 §4)."),

        StorageOperationKind.MultiSourceAtomicCommit =>
            new StorageOperationAdmission(false, "NotModelled.DistributedCrossSourceCommit", $"TransactionScope={TransactionScope}: support flags never establish cross-source atomic commit (II-14 §3)."),

        _ => new StorageOperationAdmission(false, "UnsupportedStorageCapability.UnknownOperation", $"Unknown storage operation '{operation}'."),
    };
}

/// <summary>Caller suspension policy for browser execution (II-14 §2, T-INT-57).</summary>
public enum SuspensionPolicy
{
    /// <summary>Preferred D-WASM-1 policy: dedicated caller worker executes blocking DAO/ADO calls locally.</summary>
    BlockedCallerLocal,

    /// <summary>JSPI stack-suspension is not qualified for CalcVBA callbacks/reentry/Close and is refused.</summary>
    JspiUnqualifiedRefused,
}

/// <summary>
/// Browser execution topology and policy profile (II-14 §§2, 4, F-160).
/// </summary>
public sealed record BrowserExecutionProfile
{
    public required string CallerWorkerId { get; init; }
    public required string LifecycleSupervisorId { get; init; }
    public string? StorageBrokerId { get; init; }
    public required bool StorageBrokerCanInvokeRuntime { get; init; }
    public required SuspensionPolicy SuspensionPolicy { get; init; }
    public required bool IsPrestagedOnly { get; init; }
    public required StorageRouteKind DefaultDatabaseRoute { get; init; }

    /// <summary>
    /// Whether this profile requires a live shared-memory cell exchange probe before admitting VBA (II-14 §4).
    /// </summary>
    public bool RequiresSharedMemoryProbe =>
        !IsPrestagedOnly &&
        !string.IsNullOrWhiteSpace(StorageBrokerId) &&
        DefaultDatabaseRoute != StorageRouteKind.NativePositionedFile;

    /// <summary>
    /// Honest coverage flag (II-14 §4): prestaged-only sessions never claim complete runtime WASM acquisition.
    /// </summary>
    public bool IsCompleteRuntimeAcquisition =>
        !IsPrestagedOnly &&
        SuspensionPolicy == SuspensionPolicy.BlockedCallerLocal &&
        (DefaultDatabaseRoute == StorageRouteKind.NativePositionedFile ||
         (!string.IsNullOrWhiteSpace(StorageBrokerId) && !StorageBrokerCanInvokeRuntime));

    public string CoverageClassification =>
        SuspensionPolicy == SuspensionPolicy.JspiUnqualifiedRefused
            ? "Refused.JspiUnqualified"
            : IsPrestagedOnly
                ? "IncompleteInitialCoverage.PrestagedOnly"
                : IsCompleteRuntimeAcquisition
                    ? "QualifiedTopology.BlockingCallerWithBroker"
                    : "IncompleteInitialCoverage.UnqualifiedTopology";
}

/// <summary>Outcome of validating an execution profile or file route registration.</summary>
public sealed record ExecutionPolicyValidationResult(bool IsAdmitted, string? RefusalCode, string Detail);

/// <summary>Live file session route registration used to enforce one-route-per-file-session exclusivity.</summary>
public sealed record FileSessionRouteBinding(
    string CanonicalFileKey,
    StorageRouteKind RouteKind,
    HostBindingId HostBinding,
    ProgramGenerationId ProgramGeneration);

/// <summary>
/// Enforces F-160 browser topology rules, JSPI vs blocking-caller separation, prestaged-only honesty, and
/// single-route-per-file-session exclusivity (II-14 §§2, 4).
/// </summary>
public static class ExecutionModelPolicy
{
    public static ExecutionPolicyValidationResult ValidateProfile(
        BrowserExecutionProfile profile,
        StorageProfileDescriptor storageProfile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(storageProfile);

        if (profile.SuspensionPolicy == SuspensionPolicy.JspiUnqualifiedRefused)
        {
            return new ExecutionPolicyValidationResult(
                false,
                "NotModelled.JspiSuspension",
                "JSPI stack suspension is unqualified across CalcVBA nested callbacks, reentry and Close; blocking caller-local execution is required (II-14 §2).");
        }

        if (string.IsNullOrWhiteSpace(profile.CallerWorkerId) || string.IsNullOrWhiteSpace(profile.LifecycleSupervisorId))
        {
            return new ExecutionPolicyValidationResult(
                false,
                "ExecutionPolicy.MissingTopologyOwner",
                "Both dedicated caller worker and external lifecycle supervisor identities are required (F-160).");
        }

        if (string.Equals(profile.CallerWorkerId, profile.LifecycleSupervisorId, StringComparison.Ordinal))
        {
            return new ExecutionPolicyValidationResult(
                false,
                "ExecutionPolicy.SupervisorMustBeOutsideCaller",
                "Host lifecycle supervisor / UI must remain outside the dedicated caller worker (II-14 §4, F-160).");
        }

        if (profile.StorageBrokerCanInvokeRuntime)
        {
            return new ExecutionPolicyValidationResult(
                false,
                "ExecutionPolicy.BrokerCannotInvokeRuntime",
                "Storage broker is a VFS-only host adapter and must never invoke CalcVBA or the runtime owner (F-158, II-14 §4).");
        }

        if (profile.DefaultDatabaseRoute != storageProfile.RouteKind)
        {
            return new ExecutionPolicyValidationResult(
                false,
                "ExecutionPolicy.RouteProfileMismatch",
                $"Profile DefaultDatabaseRoute ({profile.DefaultDatabaseRoute}) does not match StorageProfileDescriptor.RouteKind ({storageProfile.RouteKind}).");
        }

        if (profile.IsPrestagedOnly)
        {
            if (profile.DefaultDatabaseRoute != StorageRouteKind.PrestagedDirectOnly ||
                storageProfile.Enumeration != NamespaceEnumerationSemantics.FixedPrestagedSetOnly)
            {
                return new ExecutionPolicyValidationResult(
                    false,
                    "ExecutionPolicy.InvalidPrestagedProfile",
                    "Prestaged-only session must use StorageRouteKind.PrestagedDirectOnly and FixedPrestagedSetOnly enumeration, with IsCompleteRuntimeAcquisition == false (II-14 §4).");
            }

            return new ExecutionPolicyValidationResult(
                true,
                null,
                "Prestaged-only session admitted as explicit incomplete coverage (IsCompleteRuntimeAcquisition == false).");
        }

        if (profile.DefaultDatabaseRoute == StorageRouteKind.PrestagedDirectOnly)
        {
            return new ExecutionPolicyValidationResult(
                false,
                "ExecutionPolicy.UnlabelledPrestagedRoute",
                "PrestagedDirectOnly route must be explicitly marked IsPrestagedOnly so incomplete coverage is not hidden (II-14 §4).");
        }

        if (profile.DefaultDatabaseRoute != StorageRouteKind.NativePositionedFile)
        {
            if (string.IsNullOrWhiteSpace(profile.StorageBrokerId))
            {
                return new ExecutionPolicyValidationResult(
                    false,
                    "ExecutionPolicy.MissingStorageBroker",
                    "Full browser runtime acquisition requires a dedicated storage broker outside the caller worker and supervisor (II-14 §4, F-160).");
            }

            if (string.Equals(profile.StorageBrokerId, profile.CallerWorkerId, StringComparison.Ordinal) ||
                string.Equals(profile.StorageBrokerId, profile.LifecycleSupervisorId, StringComparison.Ordinal))
            {
                return new ExecutionPolicyValidationResult(
                    false,
                    "ExecutionPolicy.BrokerMustBeDedicated",
                    "Dedicated storage broker must be distinct from both the caller worker and the lifecycle supervisor (II-14 §4, F-160).");
            }
        }

        return new ExecutionPolicyValidationResult(true, null, "Execution profile admitted.");
    }
}

/// <summary>
/// Tracks live file-session routes to enforce single-route-per-file-session exclusivity (II-14 §4: never open a
/// speculative direct handle plus a broker handle for the same live file).
/// </summary>
public sealed class BrowserFileRouteRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, FileSessionRouteBinding> _activeByFile = new(StringComparer.Ordinal);

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _activeByFile.Count;
            }
        }
    }

    public ExecutionPolicyValidationResult TryAcquireRoute(FileSessionRouteBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        if (string.IsNullOrWhiteSpace(binding.CanonicalFileKey))
        {
            return new ExecutionPolicyValidationResult(
                false,
                "FileRoute.InvalidCanonicalKey",
                "Canonical file identity key is required before acquiring a storage route.");
        }

        if (!binding.HostBinding.IsValid || !binding.ProgramGeneration.IsValid)
        {
            return new ExecutionPolicyValidationResult(
                false,
                "FileRoute.UnboundHostOrGeneration",
                "A live file route requires valid HostBindingId and ProgramGenerationId.");
        }

        lock (_gate)
        {
            if (_activeByFile.TryGetValue(binding.CanonicalFileKey, out FileSessionRouteBinding? existing))
            {
                return new ExecutionPolicyValidationResult(
                    false,
                    "FileRoute.CompetingRouteActive",
                    $"File '{binding.CanonicalFileKey}' already has active route {existing.RouteKind} (generation {existing.ProgramGeneration.Value}); speculative dual direct+broker handles are prohibited (II-14 §4). Quiescent close is required before route migration.");
            }

            _activeByFile.Add(binding.CanonicalFileKey, binding);
            return new ExecutionPolicyValidationResult(true, null, $"Acquired exclusive route {binding.RouteKind} for '{binding.CanonicalFileKey}'.");
        }
    }

    public bool ReleaseRoute(
        string canonicalFileKey,
        StorageRouteKind expectedRoute,
        HostBindingId expectedHostBinding,
        ProgramGenerationId expectedGeneration)
    {
        if (string.IsNullOrWhiteSpace(canonicalFileKey) || !expectedHostBinding.IsValid || !expectedGeneration.IsValid)
        {
            return false;
        }

        lock (_gate)
        {
            if (_activeByFile.TryGetValue(canonicalFileKey, out FileSessionRouteBinding? existing) &&
                existing.RouteKind == expectedRoute &&
                existing.HostBinding == expectedHostBinding &&
                existing.ProgramGeneration == expectedGeneration)
            {
                _activeByFile.Remove(canonicalFileKey);
                return true;
            }

            return false;
        }
    }

    public FileSessionRouteBinding? GetActiveRoute(string canonicalFileKey)
    {
        if (string.IsNullOrWhiteSpace(canonicalFileKey))
        {
            return null;
        }

        lock (_gate)
        {
            return _activeByFile.GetValueOrDefault(canonicalFileKey);
        }
    }
}

/// <summary>Domain identities attached to a live participant inside a deployment (F-158, II-14 §1).</summary>
public sealed record DomainParticipantContext(
    ProgramGenerationId ProgramGeneration,
    MemoryDomainId MemoryDomain,
    CallDomainId CallDomain,
    AllocatorDomainDescriptor Allocators,
    RuntimeOwnerId? RuntimeOwner = null)
{
    public static DomainParticipantContext FromBinding(ActiveDeploymentBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return new DomainParticipantContext(
            binding.ProgramGeneration,
            binding.MemoryDomain,
            binding.CallDomain,
            binding.Allocators,
            binding.RuntimeOwner);
    }
}

/// <summary>Why <see cref="DomainPointerGuard"/> refused a direct pointer, indirect call slot, or boundary payload.</summary>
public enum DomainTransferRefusalKind
{
    UnassignedDomainIdentity,
    ProgramGenerationMismatch,
    MemoryDomainMismatch,
    CallDomainMismatch,
    AllocatorDomainMismatch,
    TargetAbiMismatch,
    CallSignatureMismatch,
    CrossBoundaryRawPointerProhibited,
}

/// <summary>Typed refusal returned when a pointer, vtable index, or payload cannot cross a boundary directly.</summary>
public sealed record DomainTransferRefusal(
    DomainTransferRefusalKind Kind,
    string Code,
    string Message,
    string RequiredBoundaryRepresentation);

/// <summary>Result of validating a direct pointer transfer, indirect call slot, or cross-boundary payload.</summary>
public sealed record DomainTransferResult(bool IsAdmitted, DomainTransferRefusal? Refusal)
{
    public static DomainTransferResult Admit() => new(true, null);

    public static DomainTransferResult Refuse(
        DomainTransferRefusalKind kind,
        string code,
        string message,
        string requiredBoundaryRepresentation) =>
        new(false, new DomainTransferRefusal(kind, code, message, requiredBoundaryRepresentation));
}

/// <summary>Payload representations that may be proposed across a worker/UI boundary (II-14 §§1, 4).</summary>
public enum CrossBoundaryPayloadKind
{
    ExplicitOwnedBytes,
    OpaqueHostRequestHandle,
    RawMemoryPointer,
    InterfacePointer,
    IndirectCallTableSlot,
}

/// <summary>
/// Enforces F-158 and II-14 §1 domain boundaries (T-PLAT-01, T-PLAT-02): admits intra-domain pointer/slot transfers
/// only when <see cref="MemoryDomainId"/>, <see cref="CallDomainId"/>, <see cref="ProgramGenerationId"/> and
/// <see cref="AllocatorDomainDescriptor"/> match, and rejects cross-domain raw pointers (e.g. BSTR at <c>0x1204</c>)
/// or indirect call indices (e.g. vtable slot <c>19</c>) in favor of owned bytes or opaque host request handles.
/// </summary>
public static class DomainPointerGuard
{
    public const string OwnedBytesOrOpaqueHandleContract = "ExplicitOwnedBytesOrOpaqueHostRequestHandle";
    public const string SameCallDomainAndGenerationContract = "MatchingCallDomainAndProgramGeneration";

    public static DomainTransferResult ValidateDirectPointerTransfer(
        DomainParticipantContext source,
        DomainParticipantContext target,
        ulong rawPointerAddress,
        string resourceKind,
        TargetDeclaration? sourceTarget = null,
        TargetDeclaration? targetTarget = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (string.IsNullOrWhiteSpace(resourceKind))
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.UnassignedDomainIdentity,
                "DomainTransfer.MissingResourceKind",
                "Resource kind must be named before validating a direct pointer transfer.",
                OwnedBytesOrOpaqueHandleContract);
        }

        if (ValidateCommonDomainIdentities(source, target, rawPointerAddress, resourceKind, OwnedBytesOrOpaqueHandleContract) is { } commonRefusal)
        {
            return commonRefusal;
        }

        if ((sourceTarget is null) != (targetTarget is null))
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.TargetAbiMismatch,
                "DomainTransfer.IncompleteTargetDeclarationPair",
                $"Both source and target TargetDeclaration must be provided when validating target ABI compatibility for {resourceKind} pointer 0x{rawPointerAddress:X}.",
                OwnedBytesOrOpaqueHandleContract);
        }

        if (sourceTarget is not null && targetTarget is not null)
        {
            TargetCompatibilityResult abi = TargetDeclarationValidator.ValidateCompatibility(sourceTarget, targetTarget);
            if (!abi.IsCompatible)
            {
                return DomainTransferResult.Refuse(
                    DomainTransferRefusalKind.TargetAbiMismatch,
                    "DomainTransfer.TargetAbiMismatch",
                    $"Target ABI mismatch prevents direct {resourceKind} pointer 0x{rawPointerAddress:X} transfer: {abi.Mismatches[0].Field}.",
                    OwnedBytesOrOpaqueHandleContract);
            }
        }

        return DomainTransferResult.Admit();
    }

    public static DomainTransferResult ValidateIndirectCallSlot(
        DomainParticipantContext caller,
        DomainParticipantContext callee,
        int slotIndex,
        string expectedSignature,
        string actualSignature)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(callee);

        if (slotIndex < 0)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.CallSignatureMismatch,
                "DomainTransfer.InvalidSlotIndex",
                $"Indirect call slot index {slotIndex} is negative.",
                SameCallDomainAndGenerationContract);
        }

        if (!caller.ProgramGeneration.IsValid || !callee.ProgramGeneration.IsValid ||
            !caller.MemoryDomain.IsValid || !callee.MemoryDomain.IsValid ||
            !caller.CallDomain.IsValid || !callee.CallDomain.IsValid ||
            !caller.Allocators.IsComplete || !callee.Allocators.IsComplete)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.UnassignedDomainIdentity,
                "DomainTransfer.UnassignedDomainIdentity",
                $"Indirect call slot {slotIndex} requires complete ProgramGeneration, MemoryDomain, CallDomain and Allocators on both participants.",
                SameCallDomainAndGenerationContract);
        }

        if (caller.ProgramGeneration != callee.ProgramGeneration)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.ProgramGenerationMismatch,
                "DomainTransfer.ProgramGenerationMismatch",
                $"Vtable/indirect slot {slotIndex} belongs to generation {caller.ProgramGeneration.Value}, not {callee.ProgramGeneration.Value}; live objects cannot silently switch generation (F-158).",
                SameCallDomainAndGenerationContract);
        }

        if (caller.CallDomain != callee.CallDomain)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.CallDomainMismatch,
                "DomainTransfer.CallDomainMismatch",
                $"Indirect call slot {slotIndex} in call domain '{caller.CallDomain.Value}' cannot dispatch into call domain '{callee.CallDomain.Value}' even when signatures match (II-14 §1, T-PLAT-02).",
                SameCallDomainAndGenerationContract);
        }

        if (caller.MemoryDomain != callee.MemoryDomain)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.MemoryDomainMismatch,
                "DomainTransfer.MemoryDomainMismatch",
                $"Indirect call slot {slotIndex} cannot cross memory domains '{caller.MemoryDomain.Value}' -> '{callee.MemoryDomain.Value}'.",
                OwnedBytesOrOpaqueHandleContract);
        }

        if (caller.Allocators != callee.Allocators)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.AllocatorDomainMismatch,
                "DomainTransfer.AllocatorDomainMismatch",
                $"Indirect call slot {slotIndex} cannot share return/cleanup paths across mismatched allocator domains.",
                OwnedBytesOrOpaqueHandleContract);
        }

        if (string.IsNullOrWhiteSpace(expectedSignature) ||
            !string.Equals(expectedSignature, actualSignature, StringComparison.Ordinal))
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.CallSignatureMismatch,
                "DomainTransfer.CallSignatureMismatch",
                $"Indirect call slot {slotIndex} signature '{actualSignature}' does not match expected '{expectedSignature}'.",
                SameCallDomainAndGenerationContract);
        }

        return DomainTransferResult.Admit();
    }

    public static DomainTransferResult ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind payloadKind) => payloadKind switch
    {
        CrossBoundaryPayloadKind.ExplicitOwnedBytes or CrossBoundaryPayloadKind.OpaqueHostRequestHandle =>
            DomainTransferResult.Admit(),

        CrossBoundaryPayloadKind.RawMemoryPointer or
        CrossBoundaryPayloadKind.InterfacePointer or
        CrossBoundaryPayloadKind.IndirectCallTableSlot =>
            DomainTransferResult.Refuse(
                DomainTransferRefusalKind.CrossBoundaryRawPointerProhibited,
                "DomainTransfer.CrossBoundaryRawPointerProhibited",
                $"Payload kind {payloadKind} cannot cross a worker/UI host boundary; interface pointers and BSTR addresses stay inside the caller worker (II-14 §§1, 4).",
                OwnedBytesOrOpaqueHandleContract),

        _ => DomainTransferResult.Refuse(
            DomainTransferRefusalKind.CrossBoundaryRawPointerProhibited,
            "DomainTransfer.UnknownBoundaryPayload",
            $"Unknown boundary payload kind '{payloadKind}'.",
            OwnedBytesOrOpaqueHandleContract),
    };

    private static DomainTransferResult? ValidateCommonDomainIdentities(
        DomainParticipantContext source,
        DomainParticipantContext target,
        ulong rawPointerAddress,
        string resourceKind,
        string requiredBoundary)
    {
        if (!source.ProgramGeneration.IsValid || !target.ProgramGeneration.IsValid ||
            !source.MemoryDomain.IsValid || !target.MemoryDomain.IsValid ||
            !source.CallDomain.IsValid || !target.CallDomain.IsValid ||
            !source.Allocators.IsComplete || !target.Allocators.IsComplete)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.UnassignedDomainIdentity,
                "DomainTransfer.UnassignedDomainIdentity",
                $"Direct {resourceKind} pointer 0x{rawPointerAddress:X} requires valid ProgramGeneration, MemoryDomain, CallDomain and complete Allocators on both sides.",
                requiredBoundary);
        }

        if (source.ProgramGeneration != target.ProgramGeneration)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.ProgramGenerationMismatch,
                "DomainTransfer.ProgramGenerationMismatch",
                $"Direct {resourceKind} pointer 0x{rawPointerAddress:X} cannot cross generation {source.ProgramGeneration.Value} -> {target.ProgramGeneration.Value}.",
                requiredBoundary);
        }

        if (source.MemoryDomain != target.MemoryDomain)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.MemoryDomainMismatch,
                "DomainTransfer.MemoryDomainMismatch",
                $"Direct {resourceKind} pointer 0x{rawPointerAddress:X} in memory domain '{source.MemoryDomain.Value}' cannot be dereferenced in memory domain '{target.MemoryDomain.Value}'; send owned bytes or an opaque host handle instead (II-14 §1, T-PLAT-02).",
                requiredBoundary);
        }

        if (source.CallDomain != target.CallDomain)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.CallDomainMismatch,
                "DomainTransfer.CallDomainMismatch",
                $"Direct {resourceKind} pointer 0x{rawPointerAddress:X} cannot cross call domains '{source.CallDomain.Value}' -> '{target.CallDomain.Value}'.",
                requiredBoundary);
        }

        if (source.Allocators != target.Allocators)
        {
            return DomainTransferResult.Refuse(
                DomainTransferRefusalKind.AllocatorDomainMismatch,
                "DomainTransfer.AllocatorDomainMismatch",
                $"Direct {resourceKind} pointer 0x{rawPointerAddress:X} cannot cross mismatched allocator domains.",
                requiredBoundary);
        }

        return null;
    }
}

/// <summary>Immutable input plan for <see cref="PortableDomainBootstrapper.BootstrapBrowserProgramAsync"/> (II-14 §1).</summary>
public sealed record BrowserDeploymentPlan
{
    public required DeploymentTargetKind TargetKind { get; init; }
    public required TargetDeclaration ExpectedTarget { get; init; }
    public required TargetDeclaration ActualTarget { get; init; }
    public required MemoryDomainId MemoryDomain { get; init; }
    public required CallDomainId CallDomain { get; init; }
    public required AllocatorDomainDescriptor Allocators { get; init; }
    public required RuntimeOwnerId RuntimeOwner { get; init; }
    public required BrowserExecutionProfile ExecutionProfile { get; init; }
    public required StorageProfileDescriptor StorageProfile { get; init; }
    public required string Origin { get; init; }
    public IReadOnlyList<string> RequiredHostServices { get; init; } = [];
    public IReadOnlyList<string> PrestagedResourceNames { get; init; } = [];
}

/// <summary>
/// Immutable active deployment binding published once all required owners are retained and validated (F-158, II-14 §1).
/// Retained objects capture this binding and keep their original generation/tables/allocators across reconfiguration.
/// </summary>
public sealed record ActiveDeploymentBinding
{
    public required HostBindingId HostBinding { get; init; }
    public required ProgramGenerationId ProgramGeneration { get; init; }
    public required DeploymentTargetKind TargetKind { get; init; }
    public required TargetDeclaration TargetDeclaration { get; init; }
    public required MemoryDomainId MemoryDomain { get; init; }
    public required CallDomainId CallDomain { get; init; }
    public required AllocatorDomainDescriptor Allocators { get; init; }
    public required RuntimeOwnerId RuntimeOwner { get; init; }
    public required BrowserExecutionProfile ExecutionProfile { get; init; }
    public required StorageProfileDescriptor StorageProfile { get; init; }
    public required IReadOnlyList<string> RetainedOwners { get; init; }
    public bool IsCompleteRuntimeAcquisition => ExecutionProfile.IsCompleteRuntimeAcquisition;
}

/// <summary>
/// Result of testing actual shared-memory cell exchange between caller worker and storage broker (II-14 §4).
/// A matching origin string alone never qualifies shared memory.
/// </summary>
public sealed record CrossOriginIsolationProbeResult
{
    public required bool CallerOriginMatchesBroker { get; init; }
    public required bool SameAgentCluster { get; init; }
    public required bool EffectiveCrossOriginIsolated { get; init; }
    public required bool SharedCellWriteObserved { get; init; }
    public required bool AtomicsWaitSupported { get; init; }
    public string? FailureDetail { get; init; }

    public bool IsQualified =>
        CallerOriginMatchesBroker &&
        SameAgentCluster &&
        EffectiveCrossOriginIsolated &&
        SharedCellWriteObserved &&
        AtomicsWaitSupported;
}

/// <summary>Lifecycle stage of a <see cref="BootstrapAttempt"/> (II-14 §1 lines 42–56).</summary>
public enum BootstrapStage
{
    Registered,
    PreparingHostServices,
    ProbingSharedMemory,
    ValidatingDomains,
    BindingRuntime,
    PreparingStorage,
    PublishingBinding,
    Published,
    FailedRetained,
}

/// <summary>Named failure category of a failed bootstrap attempt.</summary>
public enum BootstrapFailureKind
{
    None,
    EngineLatchHeld,
    ReentrantBootstrapRefused,
    BudgetExhausted,
    HostPreparationFailed,
    SharedCellProbeFailed,
    TargetAbiMismatch,
    DomainValidationFailed,
    ExecutionPolicyRefused,
    RuntimeBindingFailed,
    StoragePreparationFailed,
    Cancelled,
}

/// <summary>Typed failure detail for a failed <see cref="BootstrapAttempt"/>.</summary>
public sealed record BootstrapFailure(
    BootstrapFailureKind Kind,
    string Code,
    string Detail,
    IReadOnlyList<TargetDeclarationMismatch>? TargetMismatches = null);

/// <summary>
/// Owns bounded reservation, partial modules/services/handles and residual cleanup for one bootstrap attempt
/// (II-14 §1 lines 45–54, T-PLAT-03).
/// </summary>
public sealed class BootstrapAttempt
{
    private readonly List<string> _retainedOwners = [];
    private readonly List<string> _auxiliaryOwners = [];
    private readonly List<string> _retiredOwners = [];
    private readonly List<string> _unresolvedCleanup = [];

    internal BootstrapAttempt(long attemptId, long reservedAttemptBytes)
    {
        AttemptId = attemptId;
        ReservedAttemptBytes = reservedAttemptBytes;
        Stage = BootstrapStage.Registered;
    }

    public long AttemptId { get; }
    public long ReservedAttemptBytes { get; }
    public BootstrapStage Stage { get; private set; }
    public BootstrapFailure? Failure { get; private set; }
    public IReadOnlyList<string> RetainedOwners => _retainedOwners;
    public IReadOnlyList<string> AuxiliaryOwners => _auxiliaryOwners;
    public IReadOnlyList<string> RetiredOwners => _retiredOwners;
    public IReadOnlyList<string> UnresolvedCleanup => _unresolvedCleanup;

    internal void AdvanceTo(BootstrapStage stage) => Stage = stage;

    internal void RecordStepOwners(IReadOnlyList<string> retained, IReadOnlyList<string> auxiliary)
    {
        foreach (string owner in retained)
        {
            if (!string.IsNullOrWhiteSpace(owner))
            {
                _retainedOwners.Add(owner);
            }
        }

        foreach (string aux in auxiliary)
        {
            if (!string.IsNullOrWhiteSpace(aux))
            {
                _auxiliaryOwners.Add(aux);
            }
        }
    }

    internal void MarkAuxiliaryRetired(IReadOnlyList<string> unresolved)
    {
        HashSet<string> unresolvedSet = new(unresolved, StringComparer.Ordinal);
        foreach (string aux in _auxiliaryOwners)
        {
            if (unresolvedSet.Contains(aux))
            {
                _unresolvedCleanup.Add(aux);
            }
            else
            {
                _retiredOwners.Add(aux);
            }
        }
    }

    internal void FailAndRecordCleanup(BootstrapFailure failure, IReadOnlyList<string> unresolved)
    {
        Failure = failure;
        Stage = BootstrapStage.FailedRetained;
        HashSet<string> unresolvedSet = new(unresolved, StringComparer.Ordinal);
        foreach (string owner in _retainedOwners)
        {
            if (unresolvedSet.Contains(owner))
            {
                _unresolvedCleanup.Add(owner);
            }
            else
            {
                _retiredOwners.Add(owner);
            }
        }

        foreach (string aux in _auxiliaryOwners)
        {
            if (unresolvedSet.Contains(aux))
            {
                _unresolvedCleanup.Add(aux);
            }
            else
            {
                _retiredOwners.Add(aux);
            }
        }
    }
}

/// <summary>Outcome returned by a stepwise host/runtime/storage preparation operation.</summary>
public sealed record PreparationStepOutcome(
    bool Succeeded,
    IReadOnlyList<string> AcquiredOwners,
    IReadOnlyList<string> AuxiliaryPreparationOwners,
    string? FailureDetail = null)
{
    public static PreparationStepOutcome Success(
        IReadOnlyList<string> acquiredOwners,
        IReadOnlyList<string>? auxiliaryPreparationOwners = null) =>
        new(true, acquiredOwners, auxiliaryPreparationOwners ?? [], null);

    public static PreparationStepOutcome Fail(
        string failureDetail,
        IReadOnlyList<string>? partialAcquiredOwners = null,
        IReadOnlyList<string>? partialAuxiliaryOwners = null) =>
        new(false, partialAcquiredOwners ?? [], partialAuxiliaryOwners ?? [], failureDetail);
}

/// <summary>Host preparation authority consumed by <see cref="PortableDomainBootstrapper"/> (II-14 §1, I-HOST-1).</summary>
public interface IPortableHostAuthority
{
    /// <summary>True when an engine latch is currently held (prohibits starting async host preparation).</summary>
    bool IsEngineLatchHeld();

    Task<PreparationStepOutcome> PrepareHostServicesAsync(
        BrowserDeploymentPlan plan,
        BootstrapAttempt attempt,
        CancellationToken cancellationToken);

    Task<CrossOriginIsolationProbeResult> ProbeSharedMemoryCellAsync(
        BrowserDeploymentPlan plan,
        BootstrapAttempt attempt,
        CancellationToken cancellationToken);

    Task<PreparationStepOutcome> BindRuntimeOwnerAsync(
        BrowserDeploymentPlan plan,
        ProgramGenerationId candidateGeneration,
        BootstrapAttempt attempt,
        CancellationToken cancellationToken);

    Task<PreparationStepOutcome> PrepareStorageRoutesAsync(
        BrowserDeploymentPlan plan,
        BootstrapAttempt attempt,
        CancellationToken cancellationToken);

    /// <summary>
    /// Retire the named owners; return any owners whose cleanup remained unresolved (empty when all retired cleanly).
    /// </summary>
    Task<IReadOnlyList<string>> RetireOwnersAsync(
        IReadOnlyList<string> owners,
        CancellationToken cancellationToken);
}

/// <summary>Result of <see cref="PortableDomainBootstrapper.BootstrapBrowserProgramAsync"/>.</summary>
public sealed record BootstrapOutcome(
    bool Succeeded,
    ActiveDeploymentBinding? ActiveBinding,
    BootstrapAttempt Attempt,
    BootstrapFailure? Failure);

/// <summary>
/// Implements II-14 §1 <c>BootstrapBrowserProgram(plan, host_authority)</c> (lines 42–56, T-PLAT-03):
/// reserves bounded attempt storage before host preparation, verifies no engine latch is held, runs async/stepwise
/// preparation and shared-cell isolation probing, validates target declarations and domains, publishes ONE immutable
/// <see cref="ActiveDeploymentBinding"/> only after all required owners are retained, retires partial owners on failure
/// without publishing a binding, and increments <see cref="ProgramGenerationId"/> on reconfiguration without mutating
/// previously captured bindings.
/// </summary>
public sealed class PortableDomainBootstrapper
{
    private readonly Lock _gate = new();
    private bool _bootstrapInProgress;
    private long _nextAttemptId = 1;
    private ulong _nextHostBindingId = 1;
    private ulong _nextGenerationId = 1;
    private ActiveDeploymentBinding? _activeBinding;

    /// <summary>Current active immutable binding, or null before successful bootstrap.</summary>
    public ActiveDeploymentBinding? ActiveBinding
    {
        get
        {
            lock (_gate)
            {
                return _activeBinding;
            }
        }
    }

    public async Task<BootstrapOutcome> BootstrapBrowserProgramAsync(
        BrowserDeploymentPlan plan,
        IPortableHostAuthority hostAuthority,
        AllocationBudget attemptBudget,
        long requiredAttemptBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(hostAuthority);
        ArgumentNullException.ThrowIfNull(attemptBudget);

        long attemptId;
        lock (_gate)
        {
            if (_bootstrapInProgress)
            {
                BootstrapAttempt reentrantAttempt = new(_nextAttemptId++, 0);
                BootstrapFailure reentrantFailure = new(
                    BootstrapFailureKind.ReentrantBootstrapRefused,
                    "Bootstrap.ReentrantRefused",
                    "Bootstrap cannot reenter while another bootstrap attempt is in flight (T-PLAT-03).");
                reentrantAttempt.FailAndRecordCleanup(reentrantFailure, []);
                return new BootstrapOutcome(false, null, reentrantAttempt, reentrantFailure);
            }

            _bootstrapInProgress = true;
            attemptId = _nextAttemptId++;
        }

        BootstrapAttempt? attempt = null;
        bool budgetReserved = false;
        ActiveDeploymentBinding? publishedBinding = null;

        try
        {
            try
            {
                if (hostAuthority.IsEngineLatchHeld())
                {
                    attempt = new BootstrapAttempt(attemptId, 0);
                    BootstrapFailure latchFailure = new(
                        BootstrapFailureKind.EngineLatchHeld,
                        "Bootstrap.EngineLatchHeld",
                        "No engine latch may be held across asynchronous preparation or foreign service initialization (II-14 §1).");
                    attempt.FailAndRecordCleanup(latchFailure, []);
                    return new BootstrapOutcome(false, null, attempt, latchFailure);
                }

                if (requiredAttemptBytes <= 0 || !attemptBudget.TryReserve(requiredAttemptBytes))
                {
                    attempt = new BootstrapAttempt(attemptId, 0);
                    BootstrapFailure budgetFailure = new(
                        BootstrapFailureKind.BudgetExhausted,
                        "Bootstrap.BudgetExhausted",
                        $"Unable to reserve {requiredAttemptBytes} bytes for BootstrapAttempt before host preparation (Remaining={attemptBudget.Remaining}).");
                    attempt.FailAndRecordCleanup(budgetFailure, []);
                    return new BootstrapOutcome(false, null, attempt, budgetFailure);
                }

                budgetReserved = true;
                attempt = new BootstrapAttempt(attemptId, requiredAttemptBytes);

                cancellationToken.ThrowIfCancellationRequested();

                // 1. Prepare code and host services asynchronously on the available event loop.
                attempt.AdvanceTo(BootstrapStage.PreparingHostServices);
                PreparationStepOutcome hostPrep = await hostAuthority.PrepareHostServicesAsync(plan, attempt, cancellationToken);
                attempt.RecordStepOwners(hostPrep.AcquiredOwners, hostPrep.AuxiliaryPreparationOwners);
                if (!hostPrep.Succeeded)
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.HostPreparationFailed,
                            "Bootstrap.HostPreparationFailed",
                            hostPrep.FailureDetail ?? "Host service preparation failed."),
                        cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // 2. Shared-memory cell exchange probe (never trust matching origin string alone, II-14 §4).
                if (plan.ExecutionProfile.RequiresSharedMemoryProbe)
                {
                    if (hostAuthority.IsEngineLatchHeld())
                    {
                        return await FailAndRollbackAsync(
                            attempt,
                            hostAuthority,
                            attemptBudget,
                            requiredAttemptBytes,
                            budgetReserved,
                            new BootstrapFailure(
                                BootstrapFailureKind.EngineLatchHeld,
                                "Bootstrap.EngineLatchHeld",
                                "No engine latch may be held before probing shared-memory isolation (II-14 §1)."),
                            cancellationToken);
                    }

                    attempt.AdvanceTo(BootstrapStage.ProbingSharedMemory);
                    CrossOriginIsolationProbeResult probe = await hostAuthority.ProbeSharedMemoryCellAsync(plan, attempt, cancellationToken);
                    if (!probe.IsQualified)
                    {
                        return await FailAndRollbackAsync(
                            attempt,
                            hostAuthority,
                            attemptBudget,
                            requiredAttemptBytes,
                            budgetReserved,
                            new BootstrapFailure(
                                BootstrapFailureKind.SharedCellProbeFailed,
                                "Bootstrap.SharedCellProbeFailed",
                                probe.FailureDetail ?? $"Shared-memory cell probe failed (OriginMatches={probe.CallerOriginMatchesBroker}, SameAgentCluster={probe.SameAgentCluster}, CrossOriginIsolated={probe.EffectiveCrossOriginIsolated}, SharedCellWriteObserved={probe.SharedCellWriteObserved}, AtomicsWait={probe.AtomicsWaitSupported}); matching origin string alone does not qualify shared memory (II-14 §4)."),
                            cancellationToken);
                    }
                }

                // 3. Validate target kind consistency, memory/call/allocator domains, execution policy and target declarations.
                attempt.AdvanceTo(BootstrapStage.ValidatingDomains);
                string expectedTargetName = plan.TargetKind switch
                {
                    DeploymentTargetKind.WindowsX64 => TargetDeclarations.WindowsX64.Target,
                    DeploymentTargetKind.Wasm32Browser => TargetDeclarations.Wasm32Ilp32.Target,
                    DeploymentTargetKind.PortableNativeNonWindows => TargetDeclarations.PortableNativeLp64.Target,
                    _ => string.Empty,
                };
                if (!string.Equals(plan.ExpectedTarget.Target, expectedTargetName, StringComparison.Ordinal))
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.DomainValidationFailed,
                            "Bootstrap.TargetKindMismatch",
                            $"Deployment TargetKind '{plan.TargetKind}' requires expected target '{expectedTargetName}', not '{plan.ExpectedTarget.Target}'."),
                        cancellationToken);
                }

                if (plan.TargetKind == DeploymentTargetKind.Wasm32Browser &&
                    plan.ExecutionProfile.DefaultDatabaseRoute == StorageRouteKind.NativePositionedFile)
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.ExecutionPolicyRefused,
                            "Bootstrap.InvalidRouteForBrowserTarget",
                            "Wasm32Browser deployment cannot select StorageRouteKind.NativePositionedFile; use DirectPreparedHandle, BrokerOwnedHandle, or PrestagedDirectOnly."),
                        cancellationToken);
                }

                TargetCompatibilityResult abiResult = TargetDeclarationValidator.ValidateCompatibility(plan.ExpectedTarget, plan.ActualTarget);
                if (!abiResult.IsCompatible)
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.TargetAbiMismatch,
                            "Bootstrap.TargetAbiMismatch",
                            $"Target declaration validation failed with {abiResult.Mismatches.Count} mismatch(es): {abiResult.Mismatches[0].Field}.",
                            abiResult.Mismatches),
                        cancellationToken);
                }

                if (string.IsNullOrWhiteSpace(plan.Origin))
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.DomainValidationFailed,
                            "Bootstrap.InvalidOrigin",
                            "Deployment plan Origin must be a non-empty, non-whitespace origin identity (II-14 §§1, 4)."),
                        cancellationToken);
                }

                if (!plan.MemoryDomain.IsValid || !plan.CallDomain.IsValid || !plan.RuntimeOwner.IsValid || !plan.Allocators.IsComplete)
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.DomainValidationFailed,
                            "Bootstrap.InvalidDomainIdentities",
                            "MemoryDomain, CallDomain, RuntimeOwner and all four AllocatorDomainDescriptor identities must be assigned."),
                        cancellationToken);
                }

                ExecutionPolicyValidationResult policyResult = ExecutionModelPolicy.ValidateProfile(plan.ExecutionProfile, plan.StorageProfile);
                if (!policyResult.IsAdmitted)
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.ExecutionPolicyRefused,
                            policyResult.RefusalCode ?? "Bootstrap.ExecutionPolicyRefused",
                            policyResult.Detail),
                        cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Allocate candidate generation for runtime binding (assigned only on publish).
                ProgramGenerationId candidateGeneration;
                HostBindingId candidateHostBinding;
                lock (_gate)
                {
                    candidateGeneration = new ProgramGenerationId(_nextGenerationId);
                    candidateHostBinding = new HostBindingId(_nextHostBindingId);
                }

                // 4. Bind portable activation and the selected runtime owner.
                if (hostAuthority.IsEngineLatchHeld())
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.EngineLatchHeld,
                            "Bootstrap.EngineLatchHeld",
                            "No engine latch may be held before binding the runtime owner (II-14 §1)."),
                        cancellationToken);
                }

                attempt.AdvanceTo(BootstrapStage.BindingRuntime);
                PreparationStepOutcome runtimePrep = await hostAuthority.BindRuntimeOwnerAsync(plan, candidateGeneration, attempt, cancellationToken);
                attempt.RecordStepOwners(runtimePrep.AcquiredOwners, runtimePrep.AuxiliaryPreparationOwners);
                if (!runtimePrep.Succeeded)
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.RuntimeBindingFailed,
                            "Bootstrap.RuntimeBindingFailed",
                            runtimePrep.FailureDetail ?? "Runtime owner binding failed."),
                        cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // 5. Prepare direct handles and broker/reader capabilities for this profile.
                if (hostAuthority.IsEngineLatchHeld())
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.EngineLatchHeld,
                            "Bootstrap.EngineLatchHeld",
                            "No engine latch may be held before preparing storage routes (II-14 §1)."),
                        cancellationToken);
                }

                attempt.AdvanceTo(BootstrapStage.PreparingStorage);
                PreparationStepOutcome storagePrep = await hostAuthority.PrepareStorageRoutesAsync(plan, attempt, cancellationToken);
                attempt.RecordStepOwners(storagePrep.AcquiredOwners, storagePrep.AuxiliaryPreparationOwners);
                if (!storagePrep.Succeeded)
                {
                    return await FailAndRollbackAsync(
                        attempt,
                        hostAuthority,
                        attemptBudget,
                        requiredAttemptBytes,
                        budgetReserved,
                        new BootstrapFailure(
                            BootstrapFailureKind.StoragePreparationFailed,
                            "Bootstrap.StoragePreparationFailed",
                            storagePrep.FailureDetail ?? "Storage route preparation failed."),
                        cancellationToken);
                }

                // Verify all plan.RequiredHostServices were retained before publishing the immutable binding (II-14 §1, F-158).
                if (plan.RequiredHostServices is { Count: > 0 })
                {
                    HashSet<string> retainedSet = new(attempt.RetainedOwners, StringComparer.Ordinal);
                    List<string>? missingServices = null;
                    foreach (string requiredService in plan.RequiredHostServices)
                    {
                        if (string.IsNullOrWhiteSpace(requiredService) || !retainedSet.Contains(requiredService))
                        {
                            (missingServices ??= []).Add(string.IsNullOrWhiteSpace(requiredService) ? "<empty>" : requiredService);
                        }
                    }

                    if (missingServices is not null)
                    {
                        return await FailAndRollbackAsync(
                            attempt,
                            hostAuthority,
                            attemptBudget,
                            requiredAttemptBytes,
                            budgetReserved,
                            new BootstrapFailure(
                                BootstrapFailureKind.HostPreparationFailed,
                                "Bootstrap.MissingRequiredHostServices",
                                $"Required host services were not retained before publication: {string.Join(", ", missingServices)} (II-14 §1, F-158)."),
                            cancellationToken);
                    }
                }

                // 6. Publish ONE ActiveDeploymentBinding only after all required owners are retained.
                attempt.AdvanceTo(BootstrapStage.PublishingBinding);
                ActiveDeploymentBinding binding = new()
                {
                    HostBinding = candidateHostBinding,
                    ProgramGeneration = candidateGeneration,
                    TargetKind = plan.TargetKind,
                    TargetDeclaration = plan.ActualTarget,
                    MemoryDomain = plan.MemoryDomain,
                    CallDomain = plan.CallDomain,
                    Allocators = plan.Allocators,
                    RuntimeOwner = plan.RuntimeOwner,
                    ExecutionProfile = plan.ExecutionProfile,
                    StorageProfile = plan.StorageProfile,
                    RetainedOwners = [.. attempt.RetainedOwners],
                };

                lock (_gate)
                {
                    _nextHostBindingId++;
                    _nextGenerationId++;
                    _activeBinding = binding;
                }

                publishedBinding = binding;
            }
            catch (OperationCanceledException)
            {
                attempt ??= new BootstrapAttempt(attemptId, budgetReserved ? requiredAttemptBytes : 0);
                return await FailAndRollbackAsync(
                    attempt,
                    hostAuthority,
                    attemptBudget,
                    requiredAttemptBytes,
                    budgetReserved,
                    new BootstrapFailure(
                        BootstrapFailureKind.Cancelled,
                        "Bootstrap.Cancelled",
                        "Bootstrap was cancelled before publication; partial owners retired and no binding published."),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                attempt ??= new BootstrapAttempt(attemptId, budgetReserved ? requiredAttemptBytes : 0);
                BootstrapFailureKind stageFailureKind = attempt.Stage switch
                {
                    BootstrapStage.ProbingSharedMemory => BootstrapFailureKind.SharedCellProbeFailed,
                    BootstrapStage.BindingRuntime => BootstrapFailureKind.RuntimeBindingFailed,
                    BootstrapStage.PreparingStorage => BootstrapFailureKind.StoragePreparationFailed,
                    _ => BootstrapFailureKind.HostPreparationFailed,
                };
                return await FailAndRollbackAsync(
                    attempt,
                    hostAuthority,
                    attemptBudget,
                    requiredAttemptBytes,
                    budgetReserved,
                    new BootstrapFailure(
                        stageFailureKind,
                        $"Bootstrap.{stageFailureKind}",
                        $"Host preparation threw {ex.GetType().Name}: {ex.Message}"),
                    CancellationToken.None);
            }

            // Post-publish cleanup runs strictly outside the pre-publish rollback try/catch so once
            // _activeBinding is published, no auxiliary cleanup or budget fault can ever roll back the live binding
            // or retire its RetainedOwners (II-14 §1, T-PLAT-03, BUG-CRB-060).
            IReadOnlyList<string> unresolvedAux = [];
            if (attempt.AuxiliaryOwners.Count > 0)
            {
                string[] auxToRetire = [.. attempt.AuxiliaryOwners];
                try
                {
                    unresolvedAux = await hostAuthority.RetireOwnersAsync(auxToRetire, CancellationToken.None) ?? [];
                }
                catch (Exception)
                {
                    unresolvedAux = auxToRetire;
                }

                attempt.MarkAuxiliaryRetired(unresolvedAux);
            }

            attempt.AdvanceTo(BootstrapStage.Published);
            if (unresolvedAux.Count == 0 && attempt.UnresolvedCleanup.Count == 0)
            {
                attemptBudget.Release(requiredAttemptBytes);
            }

            return new BootstrapOutcome(true, publishedBinding, attempt, null);
        }
        finally
        {
            lock (_gate)
            {
                _bootstrapInProgress = false;
            }
        }
    }

    private static async Task<BootstrapOutcome> FailAndRollbackAsync(
        BootstrapAttempt attempt,
        IPortableHostAuthority hostAuthority,
        AllocationBudget attemptBudget,
        long requiredAttemptBytes,
        bool budgetReserved,
        BootstrapFailure failure,
        CancellationToken cancellationToken)
    {
        List<string> toRetire = [.. attempt.RetainedOwners, .. attempt.AuxiliaryOwners];
        IReadOnlyList<string> unresolved = [];
        if (toRetire.Count > 0)
        {
            try
            {
                unresolved = await hostAuthority.RetireOwnersAsync(toRetire, CancellationToken.None) ?? [];
            }
            catch (Exception)
            {
                unresolved = toRetire;
            }
        }

        attempt.FailAndRecordCleanup(failure, unresolved);

        if (budgetReserved && unresolved.Count == 0 && attempt.UnresolvedCleanup.Count == 0)
        {
            attemptBudget.Release(requiredAttemptBytes);
        }

        _ = cancellationToken;
        return new BootstrapOutcome(false, null, attempt, failure);
    }
}
