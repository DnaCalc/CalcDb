namespace CalcDb.Storage.Browser;

/// <summary>
/// Distinguishes constructed-model / controlled-backend verification from live browser runtime observation
/// (II-14 §6, R-WASM-1, W-03/browser-storage). A constructed state-machine check establishes its own transitions only.
/// </summary>
public enum BrowserVerificationOrigin
{
    ConstructedModel,
    ObservedBrowserRuntime,
}

/// <summary>Declared fault/interruption kinds kept distinct in browser fault profiles (II-14 §§5, 11; R-WASM-1).</summary>
public enum BrowserInterruptionKind
{
    WorkerKill,
    RendererTermination,
    CleanClose,
    OsFailure,
    PowerInterruption,
    QuotaExhaustion,
    LostReply,
}

/// <summary>Path case-comparison policy enforced by a <see cref="BrowserMount"/> before issuing storage effects (II-14 §5).</summary>
public enum BrowserPathCasePolicy
{
    CaseSensitive,
    CaseInsensitiveOrdinal,
}

/// <summary>Effective access rights granted to an admitted browser entry binding (II-14 §5).</summary>
public enum BrowserAccessRights
{
    ReadOnly,
    ReadWrite,
    CreateAndReadWrite,
}

/// <summary>The one active storage route owned by a live <see cref="BrowserFileSession"/> (II-14 §4, F-160).</summary>
public enum BrowserRouteKind
{
    DirectPreparedHandle,
    BrokerOwnedHandle,
    PrestagedDirectOnly,
}

/// <summary>
/// Bound fault and capability profile for a browser storage session (II-14 §§4–8, T-PLAT-10, T-PLAT-13).
/// Never silently strengthens during recovery or execution; browser API facts (close does not flush,
/// <c>isSameEntry</c> does not prove persistent incarnation) remain explicit.
/// </summary>
public sealed record BrowserFaultProfile
{
    public required string ProfileName { get; init; }

    public BrowserVerificationOrigin VerificationOrigin { get; init; } = BrowserVerificationOrigin.ConstructedModel;

    /// <summary>False for constructed-model and controlled-backend runs; true only when backed by live browser evidence.</summary>
    public bool IsObservedBrowserRuntime => VerificationOrigin == BrowserVerificationOrigin.ObservedBrowserRuntime;

    /// <summary>
    /// Whether this adapter profile has qualified evidence that a short write count proves a contiguous prefix
    /// (II-14 §7, F-162, T-PLAT-10). False by default (conservative initial rule: no suffix loop).
    /// </summary>
    public bool QualifiedExactWritePrefix { get; init; }

    public bool SupportsSharedArrayBuffer { get; init; } = true;

    public bool SupportsNativeReadOnlyAccessHandle { get; init; }

    public bool SupportsCooperatingWebLocks { get; init; } = true;

    /// <summary>
    /// Whether the alternative <c>ReturnError</c> failure exit is qualified for this runtime (II-14 §8, T-PLAT-13).
    /// Initial profile uses <c>EndSession</c> (false).
    /// </summary>
    public bool SupportsReturnErrorExit { get; init; }

    /// <summary>WHATWG File System Standard: close does not guarantee underlying-device transfer (II-14 §4).</summary>
    public bool CloseImpliesFlush => false;

    /// <summary>WHATWG File System Standard: locator equality (<c>isSameEntry</c>) is not persistent incarnation proof (II-14 §§4, 9).</summary>
    public bool IsSameEntryProvesIncarnation => false;

    /// <summary>Host availability policy for no-progress detection; never an ACE timeout or proof of worker death/rollback (II-14 §8).</summary>
    public TimeSpan NoProgressAllowance { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Bounded recheck interval for <c>Atomics.wait</c> predicate polling; never an I/O deadline (II-14 §6).</summary>
    public TimeSpan WaitObservationInterval { get; init; } = TimeSpan.FromMilliseconds(10);

    public IReadOnlyList<BrowserInterruptionKind> DeclaredInterruptions { get; init; } =
    [
        BrowserInterruptionKind.WorkerKill,
        BrowserInterruptionKind.CleanClose,
        BrowserInterruptionKind.QuotaExhaustion,
        BrowserInterruptionKind.LostReply,
    ];

    public string EvidenceProvenance { get; init; } = "ConstructedModel.II-14.W-03";

    public static BrowserFaultProfile ConservativeConstructedModel(string profileName = "W-03.ConstructedModel.Conservative") => new()
    {
        ProfileName = profileName,
        VerificationOrigin = BrowserVerificationOrigin.ConstructedModel,
        QualifiedExactWritePrefix = false,
        SupportsSharedArrayBuffer = true,
        SupportsNativeReadOnlyAccessHandle = false,
        SupportsCooperatingWebLocks = true,
        SupportsReturnErrorExit = false,
        EvidenceProvenance = "ConstructedModel.II-14.W-03",
    };

    /// <summary>
    /// Recovery or runtime paths may never silently strengthen a bound fault profile (II-14 §5).
    /// Any request to upgrade capability or qualification booleans during recovery is refused by name.
    /// </summary>
    public BrowserProfileStrengthenResult TryStrengthenDuringRecovery(BrowserFaultProfile candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        bool strengthensPrefix = !QualifiedExactWritePrefix && candidate.QualifiedExactWritePrefix;
        bool strengthensExit = !SupportsReturnErrorExit && candidate.SupportsReturnErrorExit;
        bool strengthensOrigin = !IsObservedBrowserRuntime && candidate.IsObservedBrowserRuntime;
        bool strengthensSab = !SupportsSharedArrayBuffer && candidate.SupportsSharedArrayBuffer;
        bool strengthensNativeRo = !SupportsNativeReadOnlyAccessHandle && candidate.SupportsNativeReadOnlyAccessHandle;
        bool strengthensWebLocks = !SupportsCooperatingWebLocks && candidate.SupportsCooperatingWebLocks;
        if (strengthensPrefix || strengthensExit || strengthensOrigin || strengthensSab || strengthensNativeRo || strengthensWebLocks)
        {
            return new BrowserProfileStrengthenResult(
                false,
                "NotModelled.BrowserFaultProfileSilentStrengthening",
                "Bound BrowserFaultProfile cannot be strengthened during recovery without fresh qualified bootstrap evidence (II-14 §5).");
        }

        return new BrowserProfileStrengthenResult(true, null, "Candidate does not strengthen the bound fault profile.");
    }
}

/// <summary>Outcome of checking whether a candidate fault profile attempts forbidden strengthening (II-14 §5).</summary>
public sealed record BrowserProfileStrengthenResult(bool IsAllowed, string? RefusalReason, string Detail);

/// <summary>Outcome of resolving a requested path through a <see cref="BrowserMount"/> (II-14 §5).</summary>
public sealed record BrowserPathResolutionResult(
    bool IsAdmitted,
    string OriginalRequestedPath,
    string? CanonicalEntryKey,
    BrowserAccessRights? AdmittedRights,
    string? RefusalReason,
    string Detail);

/// <summary>
/// Host-managed browser mount namespace mapping a requested name to an admitted root and canonical entry key,
/// retaining the original path for diagnostics (II-14 §5, T-PLAT-19). Arbitrary Windows pathnames in unchanged VBA
/// do not grant access unless explicitly mapped by the mount policy.
/// </summary>
public sealed class BrowserMount
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, BrowserAccessRights> _admittedEntries;
    private readonly Dictionary<string, string> _aliases;
    private readonly StringComparer _comparer;

    public BrowserMount(
        string mountId,
        string hostAuthority,
        string rootLocator,
        ulong mountIncarnation,
        BrowserPathCasePolicy casePolicy = BrowserPathCasePolicy.CaseInsensitiveOrdinal,
        bool allowsDynamicAcquisition = true,
        bool allowsCreate = true,
        IReadOnlyDictionary<string, BrowserAccessRights>? admittedEntries = null,
        IReadOnlyDictionary<string, string>? aliasToCanonical = null)
    {
        if (string.IsNullOrWhiteSpace(mountId))
        {
            throw new ArgumentException("MountId is required.", nameof(mountId));
        }
        if (string.IsNullOrWhiteSpace(hostAuthority))
        {
            throw new ArgumentException("HostAuthority is required.", nameof(hostAuthority));
        }
        if (string.IsNullOrWhiteSpace(rootLocator))
        {
            throw new ArgumentException("RootLocator is required.", nameof(rootLocator));
        }
        if (mountIncarnation == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mountIncarnation), "MountIncarnation must be non-zero.");
        }

        MountId = mountId;
        HostAuthority = hostAuthority;
        RootLocator = rootLocator.TrimEnd('/', '\\');
        MountIncarnation = mountIncarnation;
        CasePolicy = casePolicy;
        AllowsDynamicAcquisition = allowsDynamicAcquisition;
        AllowsCreate = allowsCreate;
        _comparer = casePolicy == BrowserPathCasePolicy.CaseSensitive
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

        _admittedEntries = new Dictionary<string, BrowserAccessRights>(_comparer);
        if (admittedEntries is not null)
        {
            foreach (KeyValuePair<string, BrowserAccessRights> kvp in admittedEntries)
            {
                string canonical = NormalizeRelativeKey(kvp.Key);
                _admittedEntries[canonical] = kvp.Value;
            }
        }

        _aliases = new Dictionary<string, string>(_comparer);
        if (aliasToCanonical is not null)
        {
            foreach (KeyValuePair<string, string> kvp in aliasToCanonical)
            {
                string aliasKey = NormalizeRelativeKey(kvp.Key);
                string targetKey = NormalizeRelativeKey(kvp.Value);
                _aliases[aliasKey] = targetKey;
            }
        }
    }

    public string MountId { get; }

    public string HostAuthority { get; }

    public string RootLocator { get; }

    public ulong MountIncarnation { get; }

    public BrowserPathCasePolicy CasePolicy { get; }

    public bool AllowsDynamicAcquisition { get; }

    public bool AllowsCreate { get; }

    /// <summary>Register an admitted entry under this mount with explicit rights.</summary>
    public void AdmitEntry(string relativePath, BrowserAccessRights rights)
    {
        string canonical = NormalizeRelativeKey(relativePath);
        lock (_gate)
        {
            _admittedEntries[canonical] = rights;
        }
    }

    /// <summary>
    /// Remove a previously admitted entry from this mount (used when rolling back an incomplete <c>WASM-CREATE</c>
    /// creation attempt so no placeholder admission lingers; <c>II-14 §5.1</c>, <c>T-PLAT-65</c>).
    /// </summary>
    public bool RevokeEntry(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }
        string canonical = NormalizeRelativeKey(relativePath);
        lock (_gate)
        {
            return _admittedEntries.Remove(canonical);
        }
    }

    /// <summary>
    /// Register a host-known alias path pointing to an existing canonical entry key.
    /// Per II-14 §5, possession of an alias never upgrades the rights attached to the alias or entry.
    /// </summary>
    public void RegisterAlias(string aliasRelativePath, string canonicalRelativePath, BrowserAccessRights? aliasRights = null)
    {
        string aliasKey = NormalizeRelativeKey(aliasRelativePath);
        string targetKey = NormalizeRelativeKey(canonicalRelativePath);
        lock (_gate)
        {
            _aliases[aliasKey] = targetKey;
            if (aliasRights.HasValue)
            {
                _admittedEntries[aliasKey] = aliasRights.Value;
            }
        }
    }

    /// <summary>
    /// Resolve <paramref name="requestedPath"/> against the mount root, namespace policy, and admitted entries.
    /// Rejects arbitrary Windows drive/UNC paths and parent-traversal escapes without issuing any storage effect.
    /// </summary>
    public BrowserPathResolutionResult ResolvePath(string requestedPath, bool forCreate = false)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return new BrowserPathResolutionResult(
                false,
                requestedPath ?? string.Empty,
                null,
                null,
                "NotModelled.UnadmittedBrowserPath",
                "Requested browser path is empty.");
        }

        string trimmed = requestedPath.Trim();

        // Arbitrary Windows drive paths (e.g. C:\foo.accdb) or UNC paths (\\server\share) are never implicitly granted.
        if (IsWindowsAbsoluteOrUncPath(trimmed))
        {
            return new BrowserPathResolutionResult(
                false,
                requestedPath,
                null,
                null,
                "NotModelled.UnadmittedBrowserPath",
                $"Arbitrary native path '{requestedPath}' is not admitted in browser mount '{MountId}' (II-14 §5).");
        }

        string normalized = trimmed.Replace('\\', '/');
        StringComparison rootComparison = CasePolicy == BrowserPathCasePolicy.CaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        if (normalized.StartsWith(RootLocator + "/", rootComparison))
        {
            normalized = normalized[(RootLocator.Length + 1)..];
        }
        else if (normalized.StartsWith('/'))
        {
            normalized = normalized.TrimStart('/');
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return new BrowserPathResolutionResult(
                false,
                requestedPath,
                null,
                null,
                "NotModelled.UnadmittedBrowserPath",
                $"Path '{requestedPath}' does not identify a file entry.");
        }

        foreach (string seg in segments)
        {
            if (seg == "." || seg == "..")
            {
                return new BrowserPathResolutionResult(
                    false,
                    requestedPath,
                    null,
                    null,
                    "NotModelled.BrowserPathTraversal",
                    $"Path '{requestedPath}' contains disallowed traversal segment '{seg}'.");
            }
        }

        string relativeKey = string.Join('/', segments);
        string lookupKey = CasePolicy == BrowserPathCasePolicy.CaseInsensitiveOrdinal
            ? relativeKey.ToLowerInvariant()
            : relativeKey;

        bool isAlias;
        string? mappedCanonical;
        BrowserAccessRights aliasRightsValue = default;
        bool hasAliasRights;
        BrowserAccessRights canonicalRightsValue;
        bool hasCanonicalRights;
        string canonicalRelative;

        lock (_gate)
        {
            isAlias = _aliases.TryGetValue(lookupKey, out mappedCanonical);
            canonicalRelative = isAlias ? mappedCanonical! : lookupKey;

            // Determine rights: if an alias has explicit narrower rights, never elevate them from the canonical entry.
            hasAliasRights = isAlias && _admittedEntries.TryGetValue(lookupKey, out aliasRightsValue);
            hasCanonicalRights = _admittedEntries.TryGetValue(canonicalRelative, out canonicalRightsValue);
        }

        string canonicalFullKey = $"{MountId}:{MountIncarnation}/{canonicalRelative}";

        if (!hasAliasRights && !hasCanonicalRights)
        {
            if (forCreate && AllowsCreate && AllowsDynamicAcquisition)
            {
                return new BrowserPathResolutionResult(
                    true,
                    requestedPath,
                    canonicalFullKey,
                    BrowserAccessRights.CreateAndReadWrite,
                    null,
                    $"Admitted new creation target '{canonicalFullKey}' under mount '{MountId}'.");
            }

            return new BrowserPathResolutionResult(
                false,
                requestedPath,
                canonicalFullKey,
                null,
                "NotModelled.UnadmittedBrowserPath",
                $"Path '{requestedPath}' (canonical '{canonicalFullKey}') is not admitted under mount '{MountId}'.");
        }

        BrowserAccessRights effectiveRights;
        if (hasAliasRights && hasCanonicalRights)
        {
            effectiveRights = NarrowestRights(aliasRightsValue, canonicalRightsValue);
        }
        else if (hasAliasRights)
        {
            effectiveRights = aliasRightsValue;
        }
        else
        {
            effectiveRights = canonicalRightsValue;
        }

        if (forCreate && (!AllowsCreate || effectiveRights != BrowserAccessRights.CreateAndReadWrite))
        {
            return new BrowserPathResolutionResult(
                false,
                requestedPath,
                canonicalFullKey,
                effectiveRights,
                "NotModelled.BrowserCreateNotAdmitted",
                $"Mount '{MountId}' does not grant creation rights for '{canonicalFullKey}' (effective={effectiveRights}).");
        }

        return new BrowserPathResolutionResult(
            true,
            requestedPath,
            canonicalFullKey,
            effectiveRights,
            null,
            $"Resolved '{requestedPath}' to canonical entry '{canonicalFullKey}' ({effectiveRights}).");
    }

    private string NormalizeRelativeKey(string path)
    {
        string normalized = path.Trim().Replace('\\', '/').TrimStart('/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == "." || seg == "..")
            {
                throw new ArgumentException($"Invalid path segment '{seg}' in '{path}'.", nameof(path));
            }
        }

        string joined = string.Join('/', segments);
        return CasePolicy == BrowserPathCasePolicy.CaseInsensitiveOrdinal
            ? joined.ToLowerInvariant()
            : joined;
    }

    private static bool IsWindowsAbsoluteOrUncPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        return path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
    }

    private static BrowserAccessRights NarrowestRights(BrowserAccessRights a, BrowserAccessRights b) =>
        (BrowserAccessRights)Math.Min((int)a, (int)b);
}

/// <summary>
/// Binding of one canonical browser entry, its incarnation, route, effective rights, and alias evidence (II-14 §5, T-PLAT-19).
/// Rejects <c>readwrite-unsafe</c> handle mode unconditionally (II-14 §9).
/// </summary>
public sealed record EntryBinding
{
    public EntryBinding(
        string canonicalEntryKey,
        string originalRequestedPath,
        ulong entryIncarnation,
        BrowserRouteKind route,
        BrowserAccessRights effectiveRights,
        BrowserAdmissionProfile admissionProfile,
        string? aliasEvidence = null,
        bool isSameEntryLocatorOnly = false,
        string? handleModeRequested = null,
        string? handleModeEffective = null)
    {
        if (string.IsNullOrWhiteSpace(canonicalEntryKey))
        {
            throw new ArgumentException("CanonicalEntryKey is required.", nameof(canonicalEntryKey));
        }
        if (entryIncarnation == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entryIncarnation), "EntryIncarnation must be non-zero.");
        }

        BrowserAdmissionDecision modeCheck = BrowserAdmissionPolicy.ValidateRequestedHandleMode(handleModeRequested, handleModeEffective);
        if (!modeCheck.IsAdmitted)
        {
            throw new InvalidOperationException($"{modeCheck.RefusalReason}: {modeCheck.Detail}");
        }

        CanonicalEntryKey = canonicalEntryKey;
        OriginalRequestedPath = originalRequestedPath ?? canonicalEntryKey;
        EntryIncarnation = entryIncarnation;
        Route = route;
        EffectiveRights = effectiveRights;
        AdmissionProfile = admissionProfile;
        AliasEvidence = aliasEvidence;
        IsSameEntryLocatorOnly = isSameEntryLocatorOnly;
        HandleModeRequested = handleModeRequested;
        HandleModeEffective = handleModeEffective;
    }

    public string CanonicalEntryKey { get; }

    public string OriginalRequestedPath { get; }

    public ulong EntryIncarnation { get; }

    public BrowserRouteKind Route { get; }

    public BrowserAccessRights EffectiveRights { get; }

    public BrowserAdmissionProfile AdmissionProfile { get; }

    public string? AliasEvidence { get; }

    /// <summary>True when only locator equality (<c>isSameEntry</c>) was checked without persistent incarnation proof (T-PLAT-19).</summary>
    public bool IsSameEntryLocatorOnly { get; }

    public string? HandleModeRequested { get; }

    public string? HandleModeEffective { get; }

    public FileIdentity ToFileIdentity(string storagePartitionId) => new(
        VolumeSerial: storagePartitionId,
        FileId: $"{CanonicalEntryKey}#{EntryIncarnation}",
        IdentityKind: IsSameEntryLocatorOnly ? "BrowserLocatorOnly" : "BrowserCanonicalEntryAndIncarnation")
    {
        Limitation = IsSameEntryLocatorOnly
            ? "Browser isSameEntry compares locators only and does not prove persistent file incarnation (II-14 §§4, 9)."
            : "Origin-private browser canonical key and session incarnation; not a Windows NTFS/ACE file identity.",
    };
}

/// <summary>
/// Opaque broker-side handle token: session nonce, sparse table slot, and slot generation (II-14 §5, F-161).
/// Never reused while an old request or result can still name that incarnation.
/// </summary>
public readonly record struct BrokerHandle(ulong SessionNonce, uint Slot, uint Generation)
{
    /// <summary>Absent-handle sentinel echoed by acquisition requests (F-161 bytes 72–79).</summary>
    public static BrokerHandle Absent { get; } = new(0, 0, 0);

    public bool IsAbsent => Slot == 0 && Generation == 0;

    public override string ToString() => IsAbsent ? "Handle(Absent)" : $"Handle(nonce={SessionNonce}, slot={Slot}, gen={Generation})";
}

/// <summary>Pre-reserved slot capacity held by an <see cref="AcquisitionAttempt"/> prior to backend acquisition (II-14 §5).</summary>
public sealed record BrokerHandleReservation(uint Slot, ulong OwnerAttemptId, ulong SessionNonce);

/// <summary>Active entry owned inside a <see cref="BrokerHandleTable"/>; the backend handle stays strictly inside the broker.</summary>
public sealed class BrokerHandleEntry
{
    internal BrokerHandleEntry(BrokerHandle handle, EntryBinding binding, IBrowserSyncHandleBackend backend)
    {
        Handle = handle;
        Binding = binding;
        Backend = backend;
    }

    public BrokerHandle Handle { get; }

    public EntryBinding Binding { get; }

    public IBrowserSyncHandleBackend Backend { get; }

    public bool IsRetired { get; internal set; }

    internal int ActiveReferences { get; set; }
}

/// <summary>
/// Sparse, bounded handle table owned by the storage broker (II-14 §§5, 6; T-PLAT-08).
/// Capacity is reserved before acquisition so insertion cannot leak an acquired handle.
/// Slot reuse waits until all prior owners end; generation exhaustion retires the slot and flags quiescent
/// session replacement rather than wrapping around.
/// </summary>
public sealed class BrokerHandleTable
{
    private readonly Lock _gate = new();
    private readonly SlotRecord[] _slots;
    private readonly uint _maxGeneration;

    private sealed class SlotRecord
    {
        public uint LastGeneration;
        public bool Reserved;
        public ulong ReservedByAttemptId;
        public BrokerHandleEntry? ActiveEntry;
        public bool Exhausted;
    }

    public BrokerHandleTable(ulong sessionNonce, int maxSlots = 64, uint maxGeneration = uint.MaxValue - 1)
    {
        if (sessionNonce == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionNonce), "SessionNonce must be non-zero.");
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSlots, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGeneration, 1u);

        SessionNonce = sessionNonce;
        MaxSlots = maxSlots;
        _maxGeneration = maxGeneration;
        _slots = new SlotRecord[maxSlots];
        for (int i = 0; i < maxSlots; i++)
        {
            _slots[i] = new SlotRecord();
        }
    }

    public ulong SessionNonce { get; }

    public int MaxSlots { get; }

    /// <summary>True once any slot or the entire table has exhausted its generation space and requires quiescent session replacement.</summary>
    public bool RequiresQuiescentSessionReplacement { get; private set; }

    /// <summary>Number of currently active (non-retired) handles.</summary>
    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                for (int i = 0; i < _slots.Length; i++)
                {
                    if (_slots[i].ActiveEntry is { IsRetired: false })
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    /// <summary>Number of currently reserved slots awaiting backend acquisition binding (II-14 §5).</summary>
    public int ReservedCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                for (int i = 0; i < _slots.Length; i++)
                {
                    if (_slots[i].Reserved)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    /// <summary>
    /// Read-only metadata lookup for a live non-retired <paramref name="handle"/>.
    /// Exposes only the entry's <see cref="EntryBinding"/> metadata; never transfers or exposes the broker's
    /// untransferable <see cref="IBrowserSyncHandleBackend"/> (II-14 §§4, 5).
    /// </summary>
    public bool TryGetEntryBinding(BrokerHandle handle, out EntryBinding? binding)
    {
        lock (_gate)
        {
            binding = null;
            if (handle.IsAbsent || handle.SessionNonce != SessionNonce)
            {
                return false;
            }

            int index = (int)handle.Slot - 1;
            if (index < 0 || index >= _slots.Length)
            {
                return false;
            }

            BrokerHandleEntry? current = _slots[index].ActiveEntry;
            if (current is null || current.IsRetired || current.Handle != handle)
            {
                return false;
            }

            binding = current.Binding;
            return true;
        }
    }

    /// <summary>Reserve a handle-table slot before starting backend acquisition (II-14 §5).</summary>
    public bool TryReserveSlot(ulong ownerAttemptId, out BrokerHandleReservation? reservation, out string? refusalReason)
    {
        lock (_gate)
        {
            bool sawExhausted = false;
            for (int i = 0; i < _slots.Length; i++)
            {
                SlotRecord slot = _slots[i];
                if (slot.Exhausted)
                {
                    sawExhausted = true;
                    continue;
                }
                if (slot.Reserved)
                {
                    continue;
                }
                if (slot.ActiveEntry is { } existing)
                {
                    // Never reuse while active or while an old request/owner still references this incarnation.
                    if (!existing.IsRetired || existing.ActiveReferences > 0)
                    {
                        continue;
                    }
                }

                if (slot.LastGeneration >= _maxGeneration)
                {
                    slot.Exhausted = true;
                    RequiresQuiescentSessionReplacement = true;
                    sawExhausted = true;
                    continue;
                }

                slot.Reserved = true;
                slot.ReservedByAttemptId = ownerAttemptId;
                slot.ActiveEntry = null;
                reservation = new BrokerHandleReservation((uint)(i + 1), ownerAttemptId, SessionNonce);
                refusalReason = null;
                return true;
            }

            reservation = null;
            if (sawExhausted)
            {
                RequiresQuiescentSessionReplacement = true;
                refusalReason = "BrowserHandleTable.GenerationExhaustedRequiresSessionReplacement";
            }
            else
            {
                refusalReason = "BrowserHandleTable.CapacityExhausted";
            }
            return false;
        }
    }

    /// <summary>Bind an acquired backend handle into a pre-reserved slot, assigning a strictly monotonic generation.</summary>
    public BrokerHandle BindReservedSlot(BrokerHandleReservation reservation, EntryBinding binding, IBrowserSyncHandleBackend backend)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(backend);

        lock (_gate)
        {
            if (reservation.SessionNonce != SessionNonce)
            {
                throw new InvalidOperationException("Reservation belongs to a different broker session nonce.");
            }

            int index = checked((int)reservation.Slot - 1);
            if (index < 0 || index >= _slots.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(reservation), "Slot index out of range.");
            }

            SlotRecord slot = _slots[index];
            if (!slot.Reserved || slot.ReservedByAttemptId != reservation.OwnerAttemptId)
            {
                throw new InvalidOperationException($"Slot {reservation.Slot} is not reserved by attempt {reservation.OwnerAttemptId}.");
            }
            if (slot.LastGeneration >= _maxGeneration)
            {
                slot.Exhausted = true;
                slot.Reserved = false;
                RequiresQuiescentSessionReplacement = true;
                throw new InvalidOperationException("Broker handle generation exhausted; quiescent session replacement is required (never wraparound).");
            }

            uint nextGen = slot.LastGeneration + 1;
            slot.LastGeneration = nextGen;
            slot.Reserved = false;
            slot.ReservedByAttemptId = 0;

            BrokerHandle handle = new(SessionNonce, reservation.Slot, nextGen);
            slot.ActiveEntry = new BrokerHandleEntry(handle, binding, backend);
            if (nextGen >= _maxGeneration)
            {
                // This incarnation is valid, but once retired the slot cannot issue another generation.
                RequiresQuiescentSessionReplacement = true;
            }
            return handle;
        }
    }

    /// <summary>Release a pre-reserved slot if acquisition failed or was cancelled before binding.</summary>
    public void ReleaseReservation(BrokerHandleReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        lock (_gate)
        {
            if (reservation.SessionNonce != SessionNonce)
            {
                return;
            }

            int index = (int)reservation.Slot - 1;
            if (index >= 0 && index < _slots.Length)
            {
                SlotRecord slot = _slots[index];
                if (slot.Reserved && slot.ReservedByAttemptId == reservation.OwnerAttemptId)
                {
                    slot.Reserved = false;
                    slot.ReservedByAttemptId = 0;
                }
            }
        }
    }

    /// <summary>Resolve a handle and acquire a temporary owner reference to prevent reuse during an active request.</summary>
    public bool TryAcquireReference(BrokerHandle handle, out BrokerHandleEntry? entry)
    {
        lock (_gate)
        {
            entry = null;
            if (handle.IsAbsent || handle.SessionNonce != SessionNonce)
            {
                return false;
            }

            int index = (int)handle.Slot - 1;
            if (index < 0 || index >= _slots.Length)
            {
                return false;
            }

            BrokerHandleEntry? current = _slots[index].ActiveEntry;
            if (current is null || current.IsRetired || current.Handle != handle)
            {
                return false;
            }

            current.ActiveReferences++;
            entry = current;
            return true;
        }
    }

    /// <summary>Release an active request's reference on a handle.</summary>
    public void ReleaseReference(BrokerHandleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            if (entry.ActiveReferences > 0)
            {
                entry.ActiveReferences--;
            }

            int index = (int)entry.Handle.Slot - 1;
            if (index >= 0 && index < _slots.Length)
            {
                SlotRecord slot = _slots[index];
                if (ReferenceEquals(slot.ActiveEntry, entry) && entry.IsRetired && entry.ActiveReferences == 0)
                {
                    slot.ActiveEntry = null;
                    if (slot.LastGeneration >= _maxGeneration)
                    {
                        slot.Exhausted = true;
                        RequiresQuiescentSessionReplacement = true;
                    }
                }
            }
        }
    }

    /// <summary>Retire a handle so no new requests can use it. The slot stays un-reusable until active references hit zero.</summary>
    public bool TryRetireHandle(BrokerHandle handle, out BrokerHandleEntry? retiredEntry)
    {
        lock (_gate)
        {
            retiredEntry = null;
            if (handle.IsAbsent || handle.SessionNonce != SessionNonce)
            {
                return false;
            }

            int index = (int)handle.Slot - 1;
            if (index < 0 || index >= _slots.Length)
            {
                return false;
            }

            SlotRecord slot = _slots[index];
            if (slot.ActiveEntry is null || slot.ActiveEntry.Handle != handle)
            {
                return false;
            }

            retiredEntry = slot.ActiveEntry;
            retiredEntry.IsRetired = true;
            if (retiredEntry.ActiveReferences == 0)
            {
                slot.ActiveEntry = null;
                if (slot.LastGeneration >= _maxGeneration)
                {
                    slot.Exhausted = true;
                    RequiresQuiescentSessionReplacement = true;
                }
            }
            return true;
        }
    }

    /// <summary>Snapshot all live handles (used for controlled close / cohort revocation).</summary>
    public IReadOnlyList<BrokerHandleEntry> SnapshotLiveEntries()
    {
        lock (_gate)
        {
            List<BrokerHandleEntry> result = [];
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].ActiveEntry is { IsRetired: false } entry)
                {
                    result.Add(entry);
                }
            }
            return result;
        }
    }
}

/// <summary>Explicit acquisition phases distinguishing lookup, create, entry observation, access, handle, publish and cleanup (II-14 §5).</summary>
public enum AcquisitionPhase
{
    Reserved,
    Lookup,
    CreationRequested,
    EntryObserved,
    AccessRequested,
    HandleAcquired,
    Published,
    CleanupOwed,
    Settled,
    Failed,
}

/// <summary>Whether an entry was known absent, known created, known preexisting, or left uncertain after cancellation/failure (II-14 §§5, 5.1).</summary>
public enum CreationKnowledge
{
    KnownAbsent,
    CreationUnknown,
    KnownCreated,
    KnownPreexisting,
}

/// <summary>One recorded phase transition inside an <see cref="AcquisitionAttempt"/>.</summary>
public sealed record AcquisitionPhaseTransition(AcquisitionPhase Phase, string Note);

/// <summary>
/// Stateful file acquisition attempt with pre-reserved handle-table and result capacity (II-14 §5, WASM-OPEN).
/// Cancellation after <c>create=true</c> retains <see cref="CreationKnowledge.CreationUnknown"/> and never permits
/// deleting a later entry merely by name match. Late handle acquisitions arriving after cancellation remain owned
/// until explicitly adopted or closed.
/// </summary>
public sealed class AcquisitionAttempt
{
    private readonly List<AcquisitionPhaseTransition> _history = [];
    private readonly Lock _gate = new();

    public AcquisitionAttempt(
        ulong attemptId,
        string requestedPath,
        BrowserAccessRights requestedRights,
        bool createRequested,
        BrokerHandleReservation reservedSlot,
        string? namespaceLeaseId = null)
    {
        ArgumentNullException.ThrowIfNull(reservedSlot);
        if (attemptId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptId), "AttemptId must be non-zero.");
        }

        AttemptId = attemptId;
        RequestedPath = requestedPath ?? string.Empty;
        RequestedRights = requestedRights;
        CreateRequested = createRequested;
        ReservedSlot = reservedSlot;
        NamespaceLeaseId = namespaceLeaseId;
        Phase = AcquisitionPhase.Reserved;
        CreationKnowledge = CreationKnowledge.KnownAbsent;
        _history.Add(new AcquisitionPhaseTransition(AcquisitionPhase.Reserved, $"Reserved slot {reservedSlot.Slot} before backend call."));
    }

    public ulong AttemptId { get; }

    public string RequestedPath { get; }

    public BrowserAccessRights RequestedRights { get; }

    public bool CreateRequested { get; }

    public BrokerHandleReservation ReservedSlot { get; }

    public string? NamespaceLeaseId { get; }

    public AcquisitionPhase Phase { get; private set; }

    public CreationKnowledge CreationKnowledge { get; private set; }

    public EntryBinding? ObservedEntry { get; private set; }

    public BrokerHandle? AcquiredHandle { get; private set; }

    public bool CancellationRequested { get; private set; }

    public bool LateHandleCaptured { get; private set; }

    public bool CleanupCompleted { get; private set; }

    public string? FailureReason { get; private set; }

    /// <summary>
    /// Deletion by name match is strictly forbidden whenever creation knowledge is unknown (II-14 §§5, 5.1).
    /// Only a proved owned newly created entry with settled I/O may be removed by native-selected cleanup.
    /// </summary>
    public bool CanDeleteByNameMatch => false;

    public bool CanRemoveProvedOwnedEntry =>
        CreationKnowledge == CreationKnowledge.KnownCreated &&
        ObservedEntry is not null &&
        !ObservedEntry.IsSameEntryLocatorOnly;

    public IReadOnlyList<AcquisitionPhaseTransition> PhaseHistory
    {
        get
        {
            lock (_gate)
            {
                return [.. _history];
            }
        }
    }

    public void BeginLookup()
    {
        lock (_gate)
        {
            TransitionLocked(AcquisitionPhase.Lookup, "Directory lookup started.");
        }
    }

    public void RecordCreationRequested()
    {
        lock (_gate)
        {
            if (!CreateRequested)
            {
                throw new InvalidOperationException("CreationRequested recorded on a non-creating AcquisitionAttempt.");
            }
            CreationKnowledge = CreationKnowledge.CreationUnknown;
            TransitionLocked(AcquisitionPhase.CreationRequested, "getFileHandle(create=true) requested; creation outcome is unknown until settled.");
        }
    }

    public void RecordEntryObserved(EntryBinding entry, bool existedBefore)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            ObservedEntry = entry;
            CreationKnowledge = existedBefore
                ? CreationKnowledge.KnownPreexisting
                : (CreateRequested ? CreationKnowledge.KnownCreated : CreationKnowledge.KnownPreexisting);
            TransitionLocked(AcquisitionPhase.EntryObserved, $"Observed entry '{entry.CanonicalEntryKey}' (incarnation={entry.EntryIncarnation}, knowledge={CreationKnowledge}).");
        }
    }

    public void BeginAccessRequest()
    {
        lock (_gate)
        {
            TransitionLocked(AcquisitionPhase.AccessRequested, "Backend handle access requested.");
        }
    }

    /// <summary>
    /// Record an acquired handle. If cancellation was already requested, capture the late handle under this owner
    /// and transition to <see cref="AcquisitionPhase.CleanupOwed"/> rather than leaking or publishing it (II-14 §5).
    /// </summary>
    public void RecordHandleAcquired(BrokerHandle handle)
    {
        lock (_gate)
        {
            AcquiredHandle = handle;
            if (CancellationRequested)
            {
                LateHandleCaptured = true;
                TransitionLocked(AcquisitionPhase.CleanupOwed, $"Late handle {handle} arrived after cancellation; cleanup owed under attempt owner.");
            }
            else
            {
                TransitionLocked(AcquisitionPhase.HandleAcquired, $"Acquired handle {handle}.");
            }
        }
    }

    public void MarkPublished()
    {
        lock (_gate)
        {
            if (CancellationRequested || AcquiredHandle is null)
            {
                throw new InvalidOperationException("Cannot publish an acquisition that was cancelled or has no acquired handle.");
            }
            TransitionLocked(AcquisitionPhase.Published, $"Published handle {AcquiredHandle} to caller.");
        }
    }

    /// <summary>
    /// Request cancellation of this acquisition attempt. Preserves <see cref="CreationKnowledge.CreationUnknown"/>
    /// if <c>create=true</c> was already issued; never invents known-absent after creation request (II-14 §5).
    /// </summary>
    public void RequestCancel(string reason = "Cancellation requested.")
    {
        lock (_gate)
        {
            CancellationRequested = true;
            FailureReason ??= reason;
            if (Phase == AcquisitionPhase.CreationRequested && ObservedEntry is null)
            {
                CreationKnowledge = CreationKnowledge.CreationUnknown;
            }
            if (AcquiredHandle is not null && Phase != AcquisitionPhase.Published && !CleanupCompleted)
            {
                TransitionLocked(AcquisitionPhase.CleanupOwed, $"{reason} Handle cleanup owed.");
            }
            else
            {
                _history.Add(new AcquisitionPhaseTransition(Phase, $"{reason} (CreationKnowledge={CreationKnowledge})."));
            }
        }
    }

    /// <summary>Execute terminal cleanup of a captured late or failed handle and publish cleanup disposition.</summary>
    public void SettleCleanup(Action? closeHandleAction, string note = "Cleanup settled.")
    {
        closeHandleAction?.Invoke();
        lock (_gate)
        {
            CleanupCompleted = true;
            TransitionLocked(AcquisitionPhase.Settled, note);
        }
    }

    public void MarkFailed(string reason, bool cleanupOwed = false)
    {
        lock (_gate)
        {
            FailureReason = reason;
            TransitionLocked(cleanupOwed ? AcquisitionPhase.CleanupOwed : AcquisitionPhase.Failed, reason);
        }
    }

    private void TransitionLocked(AcquisitionPhase phase, string note)
    {
        Phase = phase;
        _history.Add(new AcquisitionPhaseTransition(phase, note));
    }
}

/// <summary>Distinct failure points of new-database creation (II-14 §5.1, WASM-CREATE).</summary>
public enum CreationFailurePoint
{
    None,
    BeforeNamespaceCreation,
    CreationRequestedEntryUnknown,
    NewEntryAcquiredImageIncomplete,
    CompleteFileAcceptedReplyLost,
}

/// <summary>
/// Tracks new-database creation using the shared native image builder recipe (II-14 §5.1, WASM-CREATE).
/// A zero-length OPFS placeholder is never published as an opened database; creation requires exclusive namespace
/// admission across absent-entry verification and creation request.
/// </summary>
public sealed class CreationAttempt
{
    public CreationAttempt(
        AcquisitionAttempt acquisition,
        uint pageSize,
        int preparedPageCount,
        bool hasExclusiveNamespaceAdmission)
    {
        ArgumentNullException.ThrowIfNull(acquisition);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512u);
        ArgumentOutOfRangeException.ThrowIfLessThan(preparedPageCount, 1);

        Acquisition = acquisition;
        PageSize = pageSize;
        PreparedPageCount = preparedPageCount;
        HasExclusiveNamespaceAdmission = hasExclusiveNamespaceAdmission;
    }

    public AcquisitionAttempt Acquisition { get; }

    public uint PageSize { get; }

    public int PreparedPageCount { get; }

    public bool HasExclusiveNamespaceAdmission { get; }

    public bool ImageWritesCompleted { get; private set; }

    public bool RequiredFlushCompleted { get; private set; }

    public bool PublicBindingPublished { get; private set; }

    public CreationFailurePoint FailurePoint { get; private set; } = CreationFailurePoint.None;

    public string? DispositionDetail { get; private set; }

    public bool CanPublishPublicDatabaseBinding =>
        HasExclusiveNamespaceAdmission &&
        Acquisition.CreationKnowledge == CreationKnowledge.KnownCreated &&
        Acquisition.ObservedEntry is not null &&
        ImageWritesCompleted &&
        FailurePoint == CreationFailurePoint.None;

    /// <summary>When the file was accepted but the public reply was lost, never replay creation or delete the database (II-14 §5.1).</summary>
    public bool MustNotReplayOrDeleteAcceptedDatabase =>
        FailurePoint == CreationFailurePoint.CompleteFileAcceptedReplyLost;

    public void RecordImageCompleted(bool flushCompleted)
    {
        if (!HasExclusiveNamespaceAdmission)
        {
            throw new InvalidOperationException("Cannot complete creation without exclusive namespace admission (II-14 §5.1).");
        }
        ImageWritesCompleted = true;
        RequiredFlushCompleted = flushCompleted;
    }

    public bool TryPublishPublicBinding(out string? refusalReason)
    {
        if (!CanPublishPublicDatabaseBinding)
        {
            refusalReason = "BrowserCreate.ZeroLengthOrIncompletePlaceholderNotPublishable";
            return false;
        }
        PublicBindingPublished = true;
        refusalReason = null;
        return true;
    }

    public void RecordFailure(CreationFailurePoint point, string detail)
    {
        FailurePoint = point;
        DispositionDetail = detail;
    }
}

/// <summary>Result of re-acquiring a file session under a new route during quiescent migration (II-14 §5).</summary>
public sealed record RouteReacquisitionOutcome(
    bool Succeeded,
    EntryBinding? NewBinding,
    ulong ObservedExtent,
    bool ViewContinuityVerified,
    IBrowserLease? NewLease = null,
    string? FailureReason = null);

/// <summary>Result of quiescent direct↔broker route migration (II-14 §5).</summary>
public sealed record RouteMigrationResult(
    bool Succeeded,
    BrowserRouteKind ResultingRoute,
    string? RefusalReason,
    string Detail);

/// <summary>
/// One live browser file session owning exactly one route (direct or broker), effective rights, fault profile,
/// lease owner, observed extent, and quiescent route-migration state (II-14 §§4, 5).
/// </summary>
public sealed class BrowserFileSession
{
    private readonly Lock _gate = new();
    private readonly HashSet<ulong> _retainedReloadSources = [];
    private readonly HashSet<ulong> _activeTransactions = [];
    private bool _migrating;

    public BrowserFileSession(
        ulong fileIncarnation,
        EntryBinding binding,
        BrowserFaultProfile faultProfile,
        ulong observedExtent,
        IBrowserLease? lease = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(faultProfile);
        if (fileIncarnation == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileIncarnation), "FileIncarnation must be non-zero.");
        }

        FileIncarnation = fileIncarnation;
        Binding = binding;
        FaultProfile = faultProfile;
        ObservedExtent = observedExtent;
        Lease = lease;
        RequestedRights = binding.EffectiveRights;
    }

    public ulong FileIncarnation { get; }

    public EntryBinding Binding { get; private set; }

    public BrowserRouteKind Route => Binding.Route;

    public BrowserFaultProfile FaultProfile { get; }

    public BrowserAdmissionProfile AdmissionProfile => Binding.AdmissionProfile;

    public BrowserAccessRights RequestedRights { get; }

    public BrowserAccessRights EffectiveRights => Binding.EffectiveRights;

    public ulong ObservedExtent { get; private set; }

    public IBrowserLease? Lease { get; private set; }

    public int ActiveRequestCount { get; private set; }

    public int RetainedReloadSourceCount
    {
        get
        {
            lock (_gate)
            {
                return _retainedReloadSources.Count;
            }
        }
    }

    public int ActiveTransactionCount
    {
        get
        {
            lock (_gate)
            {
                return _activeTransactions.Count;
            }
        }
    }

    public bool IsClosing { get; private set; }

    public bool IsClosed { get; private set; }

    public bool IsRevoked { get; private set; }

    public string? RevocationReason { get; private set; }

    public bool CanAdmitNewOperation
    {
        get
        {
            lock (_gate)
            {
                return !IsRevoked && !IsClosing && !IsClosed && !_migrating && (Lease is null || Lease.IsHeld);
            }
        }
    }

    public bool TryBeginRequest(out string? refusalReason)
    {
        lock (_gate)
        {
            if (IsRevoked)
            {
                refusalReason = $"BrowserSession.Revoked:{RevocationReason ?? "SessionRevoked"}";
                return false;
            }
            if (IsClosed || IsClosing)
            {
                refusalReason = "BrowserSession.ClosingOrClosed";
                return false;
            }
            if (_migrating)
            {
                refusalReason = "BrowserSession.MigrationInProgress";
                return false;
            }
            if (Lease is { IsHeld: false })
            {
                refusalReason = "BrowserSession.LeaseExpiredOrReleased";
                return false;
            }

            ActiveRequestCount++;
            refusalReason = null;
            return true;
        }
    }

    public void EndRequest()
    {
        lock (_gate)
        {
            if (ActiveRequestCount > 0)
            {
                ActiveRequestCount--;
            }
        }
    }

    public void RegisterReloadSource(ulong sourceId)
    {
        lock (_gate)
        {
            if (IsRevoked || IsClosed || IsClosing)
            {
                throw new InvalidOperationException("Cannot register a reload source on a revoked or closing browser session.");
            }
            _retainedReloadSources.Add(sourceId);
        }
    }

    public void ReleaseReloadSource(ulong sourceId)
    {
        lock (_gate)
        {
            _retainedReloadSources.Remove(sourceId);
        }
    }

    public void RegisterActiveTransaction(ulong transactionId)
    {
        lock (_gate)
        {
            if (IsRevoked || IsClosed || IsClosing)
            {
                throw new InvalidOperationException("Cannot register a transaction on a revoked or closing browser session.");
            }
            _activeTransactions.Add(transactionId);
        }
    }

    public void ReleaseActiveTransaction(ulong transactionId)
    {
        lock (_gate)
        {
            _activeTransactions.Remove(transactionId);
        }
    }

    public void UpdateObservedExtent(ulong newExtent)
    {
        lock (_gate)
        {
            ObservedExtent = newExtent;
        }
    }

    public void BeginClose()
    {
        lock (_gate)
        {
            IsClosing = true;
        }
    }

    public void MarkClosed()
    {
        lock (_gate)
        {
            IsClosing = true;
            IsClosed = true;
            _retainedReloadSources.Clear();
            _activeTransactions.Clear();
        }
    }

    public void Revoke(string reason)
    {
        lock (_gate)
        {
            IsRevoked = true;
            RevocationReason ??= reason;
            _retainedReloadSources.Clear();
            _activeTransactions.Clear();
        }
    }

    /// <summary>
    /// Quiescent direct↔broker route migration (II-14 §5): stops new admission, requires zero active requests
    /// and zero reload sources/transactions relying on the old lease, closes the old route, re-acquires through
    /// the target route, and revalidates canonical identity, incarnation, rights, extent, and admitted view.
    /// Cached page bytes alone cannot bridge an unproved continuity gap.
    /// </summary>
    public RouteMigrationResult MigrateRoute(
        BrowserRouteKind targetRoute,
        Action closeOldRoute,
        Func<EntryBinding, RouteReacquisitionOutcome> reacquire,
        Action? onBeforeComplete = null)
    {
        ArgumentNullException.ThrowIfNull(closeOldRoute);
        ArgumentNullException.ThrowIfNull(reacquire);

        EntryBinding oldBinding;
        ulong oldExtent;
        IBrowserLease? oldLease;

        lock (_gate)
        {
            if (IsRevoked || IsClosed || IsClosing)
            {
                return new RouteMigrationResult(false, Route, "BrowserMigration.SessionNotLive", "Cannot migrate a closed, closing, or revoked session.");
            }
            if (_migrating)
            {
                return new RouteMigrationResult(false, Route, "BrowserMigration.AlreadyMigrating", "Route migration is already in progress.");
            }
            if (Route == targetRoute)
            {
                return new RouteMigrationResult(true, Route, null, $"Session is already on route {targetRoute}.");
            }
            if (ActiveRequestCount > 0)
            {
                return new RouteMigrationResult(
                    false,
                    Route,
                    "BrowserMigration.ActiveRequestsInFlight",
                    $"Cannot migrate route while {ActiveRequestCount} request(s) remain in flight (II-14 §5).");
            }
            if (_retainedReloadSources.Count > 0 || _activeTransactions.Count > 0)
            {
                return new RouteMigrationResult(
                    false,
                    Route,
                    "BrowserMigration.ActiveReloadOrTransactionDependsOnLease",
                    $"Cannot migrate route while {_retainedReloadSources.Count} reload source(s) and {_activeTransactions.Count} transaction(s) still depend on the old lease (II-14 §5).");
            }

            _migrating = true;
            oldBinding = Binding;
            oldExtent = ObservedExtent;
            oldLease = Lease;
        }

        try
        {
            try
            {
                closeOldRoute();
                oldLease?.Release();
            }
            catch (Exception ex)
            {
                Revoke($"BrowserMigration.CloseOldRouteFailed:{ex.GetType().Name}");
                throw;
            }

            RouteReacquisitionOutcome outcome;
            try
            {
                outcome = reacquire(oldBinding);
            }
            catch (Exception ex)
            {
                Revoke($"BrowserMigration.ReacquireThrew:{ex.GetType().Name}");
                throw;
            }

            if (!outcome.Succeeded || outcome.NewBinding is null)
            {
                outcome.NewLease?.Release();
                Revoke(outcome.FailureReason ?? "BrowserMigration.ReacquisitionFailed");
                return new RouteMigrationResult(
                    false,
                    oldBinding.Route,
                    outcome.FailureReason ?? "BrowserMigration.ReacquisitionFailed",
                    "Failed to reacquire file under target route; old route is closed and session is revoked.");
            }

            EntryBinding candidate = outcome.NewBinding;
            if (candidate.Route != targetRoute)
            {
                outcome.NewLease?.Release();
                Revoke("BrowserMigration.TargetRouteMismatch");
                return new RouteMigrationResult(
                    false,
                    oldBinding.Route,
                    "BrowserMigration.TargetRouteMismatch",
                    $"Reacquisition returned route {candidate.Route} instead of requested {targetRoute}.");
            }
            if (candidate.IsSameEntryLocatorOnly)
            {
                outcome.NewLease?.Release();
                Revoke("BrowserMigration.LocatorOnlyIdentityInsufficient");
                return new RouteMigrationResult(
                    false,
                    oldBinding.Route,
                    "BrowserMigration.LocatorOnlyIdentityInsufficient",
                    "Locator-only isSameEntry evidence cannot prove persistent incarnation continuity across route migration (II-14 §§4, 5).");
            }
            if (!string.Equals(candidate.CanonicalEntryKey, oldBinding.CanonicalEntryKey, StringComparison.Ordinal) ||
                candidate.EntryIncarnation != oldBinding.EntryIncarnation)
            {
                outcome.NewLease?.Release();
                Revoke("BrowserMigration.IdentityContinuityLost");
                return new RouteMigrationResult(
                    false,
                    oldBinding.Route,
                    "BrowserMigration.IdentityContinuityLost",
                    $"Reacquired entry '{candidate.CanonicalEntryKey}#{candidate.EntryIncarnation}' does not match '{oldBinding.CanonicalEntryKey}#{oldBinding.EntryIncarnation}'; cached bytes cannot bridge an unproved continuity gap (II-14 §5).");
            }
            if (candidate.EffectiveRights < oldBinding.EffectiveRights)
            {
                outcome.NewLease?.Release();
                Revoke("BrowserMigration.RightsDowngraded");
                return new RouteMigrationResult(
                    false,
                    oldBinding.Route,
                    "BrowserMigration.RightsDowngraded",
                    $"Reacquired rights ({candidate.EffectiveRights}) are narrower than prior session rights ({oldBinding.EffectiveRights}).");
            }
            if (outcome.ObservedExtent != oldExtent || !outcome.ViewContinuityVerified)
            {
                outcome.NewLease?.Release();
                Revoke("BrowserMigration.ViewOrExtentContinuityUnproved");
                return new RouteMigrationResult(
                    false,
                    oldBinding.Route,
                    "BrowserMigration.ViewOrExtentContinuityUnproved",
                    $"Observed extent changed ({oldExtent} -> {outcome.ObservedExtent}) or view continuity was unproved across route migration (II-14 §5).");
            }

            bool rejectedByConcurrentLifecycle = false;
            lock (_gate)
            {
                if (IsRevoked || IsClosing || IsClosed)
                {
                    rejectedByConcurrentLifecycle = true;
                }
                else
                {
                    Binding = candidate;
                    ObservedExtent = outcome.ObservedExtent;
                    Lease = outcome.NewLease;
                }
            }

            if (rejectedByConcurrentLifecycle)
            {
                outcome.NewLease?.Release();
                return new RouteMigrationResult(
                    false,
                    oldBinding.Route,
                    "BrowserMigration.SessionRevokedOrClosedDuringMigration",
                    "Session was concurrently revoked or closed during route migration; newly acquired lease released.");
            }

            // Invoke route-adapter swap callback BEFORE finally clears _migrating = false so no concurrent
            // TryBeginRequest() can ever observe the closed old route (Gate 4 Finding #1, II-14 §5).
            onBeforeComplete?.Invoke();

            return new RouteMigrationResult(true, targetRoute, null, $"Quiescently migrated route {oldBinding.Route} -> {targetRoute} with verified continuity.");
        }
        finally
        {
            lock (_gate)
            {
                _migrating = false;
            }
        }
    }
}

/// <summary>Result of a single low-level browser storage primitive before conservative receipt translation (II-14 §7).</summary>
public sealed record BrowserPrimitiveResult
{
    public required bool Succeeded { get; init; }

    /// <summary>Raw byte count reported by the browser primitive (kept strictly distinct from proved prefix).</summary>
    public ulong? RawByteCount { get; init; }

    /// <summary>Observed file size/extent reported by the backend, if available.</summary>
    public ulong? ObservedExtent { get; init; }

    /// <summary>Native error/cause code (mapped to mailbox bytes 84–87), if any.</summary>
    public int? NativeCauseCode { get; init; }

    /// <summary>Browser DOMException or error name (e.g. QuotaExceededError, NotReadableError), if any.</summary>
    public string? ExceptionName { get; init; }

    public bool ThrewException { get; init; }

    public string? Detail { get; init; }

    public static BrowserPrimitiveResult OkTransfer(ulong rawByteCount, ulong? observedExtent = null) => new()
    {
        Succeeded = true,
        RawByteCount = rawByteCount,
        ObservedExtent = observedExtent,
    };

    public static BrowserPrimitiveResult OkOperation(ulong? observedExtent = null) => new()
    {
        Succeeded = true,
        ObservedExtent = observedExtent,
    };

    public static BrowserPrimitiveResult Failure(int nativeCauseCode, string exceptionName, string detail, bool threwException = true, ulong? rawByteCount = null, ulong? observedExtent = null) => new()
    {
        Succeeded = false,
        RawByteCount = rawByteCount,
        ObservedExtent = observedExtent,
        NativeCauseCode = nativeCauseCode,
        ExceptionName = exceptionName,
        ThrewException = threwException,
        Detail = detail,
    };
}

/// <summary>
/// Portable abstraction over one browser OPFS <c>FileSystemSyncAccessHandle</c> or controlled model backend
/// (II-14 §§4, 7). Every read/write takes an explicit positioned offset.
/// </summary>
public interface IBrowserSyncHandleBackend : IDisposable
{
    string BackendHandleId { get; }

    BrowserVerificationOrigin VerificationOrigin { get; }

    string ModeRequested { get; }

    string ModeEffective { get; }

    bool IsClosed { get; }

    BrowserPrimitiveResult Read(ulong offset, Span<byte> destination);

    BrowserPrimitiveResult Write(ulong offset, ReadOnlySpan<byte> source);

    BrowserPrimitiveResult Flush();

    BrowserPrimitiveResult GetSize();

    BrowserPrimitiveResult Truncate(ulong newSize);

    BrowserPrimitiveResult Close();
}

/// <summary>Lease held by a browser file session (exclusive handle or cooperating Web Lock + File source; II-14 §§8, 9).</summary>
public interface IBrowserLease : IDisposable
{
    string LeaseId { get; }

    string CanonicalEntryKey { get; }

    bool IsHeld { get; }

    bool IsExclusive { get; }

    /// <summary>Release the lease and invalidate any associated reload source.</summary>
    void Release();
}
