using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Host;

/// <summary>
/// Microsoft Access / ACE sandbox mode values (II-10 §23, RQ-EXPR-01):
/// 0 disables sandboxing; 1 applies it to Access; 2 applies it to non-Access programs; 3 applies it to both.
/// Represented as an explicit host-configuration value without changing machine registry or Trust Center settings.
/// </summary>
public enum SandboxMode : byte
{
    Mode0 = 0,
    Mode1 = 1,
    Mode2 = 2,
    Mode3 = 3,
}

/// <summary>The host category under which expression admission is evaluated (II-10 §23).</summary>
public enum HostKind : byte
{
    Standalone = 0,
    AccessHost = 1,
    OptInDnaHost = 2,
}

/// <summary>The expression entry route (T-EXPR-51; evidence/r-access-host/eval-context, generated-module).</summary>
public enum HostExpressionRoute : byte
{
    StandaloneDao = 0,
    AccessApplicationEval = 1,
    AccessHostedDao = 2,
    AdmittedAdo = 3,
    OptInDnaHost = 4,
}

/// <summary>
/// Distinct internal admission causes (II-10 §23): kept separate even when ACE surfaces the same public error number
/// (such as 3085 or 3072) across missing host capability, policy denial, and binding/type failure.
/// </summary>
public enum SandboxAdmissionCause : byte
{
    None = 0,
    Allowed = 1,
    MissingHostContext = 2,
    MissingOrAmbiguousIdentity = 3,
    PolicyDenied = 4,
    BindingTypeFailure = 5,
    UnknownCapabilityMetadata = 6,
    EntryRevokedOrChanged = 7,
    HostUnavailableOrUnsupportedRoute = 8,
}

/// <summary>Well-known structured capability identities used by <see cref="FunctionInventory"/> and <see cref="SandboxPolicy"/>.</summary>
public static class HostCapabilityIds
{
    public const string BuiltinScalar = "builtin.scalar";
    public const string BuiltinClock = "builtin.clock";
    public const string BuiltinRnd = "builtin.rnd";
    public const string BuiltinGuid = "builtin.guid";
    public const string BuiltinIme = "builtin.ime";
    public const string BuiltinInspection = "builtin.inspection";

    public const string DomainPrefix = "domain.";
    public const string AccessHostPrefix = "access.host.";
    public const string SandboxSystemPrefix = "sandbox.system.";
    public const string OptInDnaHostPrefix = "dna.host.";

    public static string Domain(string functionName) => DomainPrefix + functionName.ToLowerInvariant();

    public static string AccessHost(string functionName) => AccessHostPrefix + functionName.ToLowerInvariant();

    public static string SandboxSystem(string functionName) => SandboxSystemPrefix + functionName.ToLowerInvariant();

    public static string OptInDnaHost(string providerIdentity, string functionName) =>
        $"{OptInDnaHostPrefix}{providerIdentity.ToLowerInvariant()}.{functionName.ToLowerInvariant()}";
}

/// <summary>
/// Immutable sandbox and host-capability policy (II-10 §23, RQ-EXPR-01).
/// Policy decisions check resolved capability identities rather than raw lowercase source tokens, and stay separate
/// from optimizer effect metadata.
/// </summary>
public sealed class SandboxPolicy
{
    private const string BuiltinUnknownPrefix = "builtin.unknown.";
    private readonly HashSet<string> _allowedCapabilities;
    private readonly HashSet<string> _blockedCapabilities;
    private readonly HashSet<string> _explicitLeafGrantOverrides;

    public SandboxPolicy(
        SandboxMode mode,
        string profileId,
        long policyGeneration,
        HostKind hostKind,
        IEnumerable<string>? allowedCapabilities = null,
        IEnumerable<string>? blockedCapabilities = null,
        bool allowDomainFunctions = true,
        bool allowAccessHostFunctions = false,
        bool allowOptInDnaHostFunctions = false)
        : this(
            mode,
            profileId,
            policyGeneration,
            hostKind,
            allowedCapabilities,
            blockedCapabilities,
            explicitLeafGrantOverrides: null,
            allowDomainFunctions,
            allowAccessHostFunctions,
            allowOptInDnaHostFunctions)
    {
    }

    private SandboxPolicy(
        SandboxMode mode,
        string profileId,
        long policyGeneration,
        HostKind hostKind,
        IEnumerable<string>? allowedCapabilities,
        IEnumerable<string>? blockedCapabilities,
        IEnumerable<string>? explicitLeafGrantOverrides,
        bool allowDomainFunctions,
        bool allowAccessHostFunctions,
        bool allowOptInDnaHostFunctions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(policyGeneration);

        Mode = mode;
        ProfileId = profileId;
        PolicyGeneration = policyGeneration;
        HostKind = hostKind;
        AllowDomainFunctions = allowDomainFunctions;
        AllowAccessHostFunctions = allowAccessHostFunctions;
        AllowOptInDnaHostFunctions = allowOptInDnaHostFunctions;

        _allowedCapabilities = allowedCapabilities is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(allowedCapabilities, StringComparer.OrdinalIgnoreCase);

        _blockedCapabilities = blockedCapabilities is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(blockedCapabilities, StringComparer.OrdinalIgnoreCase);

        _explicitLeafGrantOverrides = explicitLeafGrantOverrides is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(explicitLeafGrantOverrides, StringComparer.OrdinalIgnoreCase);
    }

    public SandboxMode Mode { get; }

    public string ProfileId { get; }

    public long PolicyGeneration { get; }

    public HostKind HostKind { get; }

    public bool AllowDomainFunctions { get; }

    public bool AllowAccessHostFunctions { get; }

    public bool AllowOptInDnaHostFunctions { get; }

    public IReadOnlySet<string> AllowedCapabilities => _allowedCapabilities;

    public IReadOnlySet<string> BlockedCapabilities => _blockedCapabilities;

    /// <summary>Whether sandbox blocking is active for <see cref="HostKind"/> under <see cref="Mode"/>.</summary>
    public bool IsSandboxActive => IsSandboxActiveFor(Mode, HostKind);

    public static bool IsSandboxActiveFor(SandboxMode mode, HostKind hostKind) => mode switch
    {
        SandboxMode.Mode0 => false,
        SandboxMode.Mode1 => hostKind == HostKind.AccessHost,
        SandboxMode.Mode2 => hostKind is HostKind.Standalone or HostKind.OptInDnaHost,
        SandboxMode.Mode3 => true,
        _ => true,
    };

    /// <summary>
    /// Evaluate capability admission (II-10 §23): unknown/empty capability metadata (including <c>builtin.unknown.*</c>)
    /// is denied rather than granted; exact leaf blocks win over everything; explicit leaf grants via
    /// <see cref="WithGrantedCapability"/> override broader wildcard blocks; wildcard blocks override static/wildcard grants.
    /// </summary>
    public SandboxAdmissionCause EvaluateCapability(
        string? capabilityIdentity,
        FunctionSemanticFamily family,
        HostExpressionRoute route)
    {
        if (string.IsNullOrWhiteSpace(capabilityIdentity)
            || capabilityIdentity.StartsWith(BuiltinUnknownPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return SandboxAdmissionCause.UnknownCapabilityMetadata;
        }

        if (_blockedCapabilities.Contains(capabilityIdentity))
        {
            return SandboxAdmissionCause.PolicyDenied;
        }

        if (IsCapabilityListed(_blockedCapabilities, capabilityIdentity)
            && !_explicitLeafGrantOverrides.Contains(capabilityIdentity))
        {
            return SandboxAdmissionCause.PolicyDenied;
        }

        if (IsSandboxActive && capabilityIdentity.StartsWith(HostCapabilityIds.SandboxSystemPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return SandboxAdmissionCause.PolicyDenied;
        }

        switch (family)
        {
            case FunctionSemanticFamily.Builtin:
                if (IsCapabilityListed(_allowedCapabilities, capabilityIdentity))
                {
                    return SandboxAdmissionCause.Allowed;
                }
                return capabilityIdentity.StartsWith("builtin.", StringComparison.OrdinalIgnoreCase)
                    ? SandboxAdmissionCause.PolicyDenied
                    : SandboxAdmissionCause.UnknownCapabilityMetadata;

            case FunctionSemanticFamily.Database:
                if (!AllowDomainFunctions)
                {
                    return SandboxAdmissionCause.PolicyDenied;
                }
                if (IsCapabilityListed(_allowedCapabilities, capabilityIdentity))
                {
                    return SandboxAdmissionCause.Allowed;
                }
                return SandboxAdmissionCause.PolicyDenied;

            case FunctionSemanticFamily.AccessHost:
                if (HostKind == HostKind.Standalone || route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo)
                {
                    return SandboxAdmissionCause.MissingHostContext;
                }
                if (!AllowAccessHostFunctions)
                {
                    return SandboxAdmissionCause.PolicyDenied;
                }
                if (IsCapabilityListed(_allowedCapabilities, capabilityIdentity))
                {
                    return SandboxAdmissionCause.Allowed;
                }
                return SandboxAdmissionCause.PolicyDenied;

            case FunctionSemanticFamily.OptInDnaHost:
                if (!AllowOptInDnaHostFunctions)
                {
                    return SandboxAdmissionCause.PolicyDenied;
                }
                if (IsCapabilityListed(_allowedCapabilities, capabilityIdentity))
                {
                    return SandboxAdmissionCause.Allowed;
                }
                return SandboxAdmissionCause.PolicyDenied;

            default:
                return SandboxAdmissionCause.UnknownCapabilityMetadata;
        }
    }

    private static bool IsCapabilityListed(HashSet<string> set, string capabilityIdentity)
    {
        if (set.Count == 0)
        {
            return false;
        }
        if (set.Contains(capabilityIdentity) || set.Contains("*"))
        {
            return true;
        }
        int dot = capabilityIdentity.IndexOf('.');
        while (dot >= 0)
        {
            if (set.Contains(string.Concat(capabilityIdentity.AsSpan(0, dot), ".*")))
            {
                return true;
            }
            dot = capabilityIdentity.IndexOf('.', dot + 1);
        }
        return false;
    }

    public bool IsCapabilityAllowed(
        string? capabilityIdentity,
        FunctionSemanticFamily family = FunctionSemanticFamily.OptInDnaHost,
        HostExpressionRoute route = HostExpressionRoute.OptInDnaHost) =>
        EvaluateCapability(capabilityIdentity, family, route) == SandboxAdmissionCause.Allowed;

    public SandboxPolicy WithGeneration(long generation) =>
        new(Mode, ProfileId, generation, HostKind, _allowedCapabilities, _blockedCapabilities, _explicitLeafGrantOverrides, AllowDomainFunctions, AllowAccessHostFunctions, AllowOptInDnaHostFunctions);

    public SandboxPolicy WithRevokedCapability(string capabilityIdentity, long generation)
    {
        var allowed = new HashSet<string>(_allowedCapabilities, StringComparer.OrdinalIgnoreCase);
        var leafOverrides = new HashSet<string>(_explicitLeafGrantOverrides, StringComparer.OrdinalIgnoreCase);
        RemoveMatchingCapabilities(allowed, capabilityIdentity);
        RemoveMatchingCapabilities(leafOverrides, capabilityIdentity);
        var blocked = new HashSet<string>(_blockedCapabilities, StringComparer.OrdinalIgnoreCase) { capabilityIdentity };
        return new(Mode, ProfileId, generation, HostKind, allowed, blocked, leafOverrides, AllowDomainFunctions, AllowAccessHostFunctions, AllowOptInDnaHostFunctions);
    }

    public SandboxPolicy WithGrantedCapability(string capabilityIdentity, long generation)
    {
        var allowed = new HashSet<string>(_allowedCapabilities, StringComparer.OrdinalIgnoreCase) { capabilityIdentity };
        var blocked = new HashSet<string>(_blockedCapabilities, StringComparer.OrdinalIgnoreCase);
        var leafOverrides = new HashSet<string>(_explicitLeafGrantOverrides, StringComparer.OrdinalIgnoreCase);
        blocked.Remove(capabilityIdentity);
        if (!IsWildcardPattern(capabilityIdentity) && IsCapabilityListed(blocked, capabilityIdentity))
        {
            leafOverrides.Add(capabilityIdentity);
        }
        return new(Mode, ProfileId, generation, HostKind, allowed, blocked, leafOverrides, AllowDomainFunctions, AllowAccessHostFunctions, AllowOptInDnaHostFunctions);
    }

    public SandboxPolicy WithGrantedCapabilities(IReadOnlyList<string> capabilityIdentities, long generation)
    {
        var allowed = new HashSet<string>(_allowedCapabilities, StringComparer.OrdinalIgnoreCase);
        var blocked = new HashSet<string>(_blockedCapabilities, StringComparer.OrdinalIgnoreCase);
        var leafOverrides = new HashSet<string>(_explicitLeafGrantOverrides, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < capabilityIdentities.Count; i++)
        {
            string cap = capabilityIdentities[i];
            allowed.Add(cap);
            blocked.Remove(cap);
            if (!IsWildcardPattern(cap) && IsCapabilityListed(blocked, cap))
            {
                leafOverrides.Add(cap);
            }
        }
        return new(Mode, ProfileId, generation, HostKind, allowed, blocked, leafOverrides, AllowDomainFunctions, AllowAccessHostFunctions, AllowOptInDnaHostFunctions);
    }

    private static bool IsWildcardPattern(string capabilityIdentity) =>
        capabilityIdentity == "*" || capabilityIdentity.EndsWith(".*", StringComparison.Ordinal);

    private static void RemoveMatchingCapabilities(HashSet<string> set, string pattern)
    {
        if (set.Count == 0)
        {
            return;
        }
        if (pattern == "*")
        {
            set.Clear();
            return;
        }
        if (pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            string prefix = pattern[..^1];
            set.RemoveWhere(entry =>
                entry.Equals(pattern, StringComparison.OrdinalIgnoreCase)
                || entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return;
        }
        set.Remove(pattern);
    }

    public static SandboxPolicy CreateStandaloneDefault(SandboxMode mode = SandboxMode.Mode2, long generation = 1) =>
        new(
            mode,
            profileId: $"standalone-mode{(int)mode}",
            policyGeneration: generation,
            hostKind: HostKind.Standalone,
            allowedCapabilities: ["builtin.*", "domain.*"],
            blockedCapabilities: null,
            allowDomainFunctions: true,
            allowAccessHostFunctions: false,
            allowOptInDnaHostFunctions: false);

    public static SandboxPolicy CreateAccessHostDefault(
        SandboxMode mode = SandboxMode.Mode3,
        IEnumerable<string>? extraAllowedCapabilities = null,
        long generation = 1)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "builtin.*",
            "domain.*",
            "access.host.*",
        };
        if (extraAllowedCapabilities is not null)
        {
            foreach (string cap in extraAllowedCapabilities)
            {
                allowed.Add(cap);
            }
        }
        return new(
            mode,
            profileId: $"access-host-mode{(int)mode}",
            policyGeneration: generation,
            hostKind: HostKind.AccessHost,
            allowedCapabilities: allowed,
            blockedCapabilities: null,
            allowDomainFunctions: true,
            allowAccessHostFunctions: true,
            allowOptInDnaHostFunctions: false);
    }

    public static SandboxPolicy CreateOptInDnaHost(
        IEnumerable<string> allowedCapabilities,
        SandboxMode mode = SandboxMode.Mode2,
        bool allowAccessHostFunctions = true,
        long generation = 1)
    {
        ArgumentNullException.ThrowIfNull(allowedCapabilities);
        var allowed = new HashSet<string>(allowedCapabilities, StringComparer.OrdinalIgnoreCase)
        {
            "builtin.*",
            "domain.*",
        };
        return new(
            mode,
            profileId: $"dna-opt-in-mode{(int)mode}",
            policyGeneration: generation,
            hostKind: HostKind.OptInDnaHost,
            allowedCapabilities: allowed,
            blockedCapabilities: null,
            allowDomainFunctions: true,
            allowAccessHostFunctions: allowAccessHostFunctions,
            allowOptInDnaHostFunctions: true);
    }
}

/// <summary>An atomic entry permit claimed before invoking a host function (Figure F-92, T-EXPR-57).</summary>
public readonly record struct PolicyEntryPermit(
    long PermitId,
    long PolicyGeneration,
    long RegistryIncarnation,
    long BindingGeneration,
    long FunctionIdentity,
    long DefinitionGeneration,
    long SignatureGeneration,
    string CapabilityIdentity);

/// <summary>Outcome of attempting to claim an entry permit against <see cref="SandboxPolicyPublisher"/>.</summary>
public readonly record struct PolicyEntryClaimResult(
    bool Granted,
    SandboxAdmissionCause Cause,
    PolicyEntryPermit? Permit,
    string? Detail = null);

/// <summary>
/// Thread-safe policy publisher that serializes <see cref="Publish"/> / revocation against
/// <see cref="TryClaimEntryPermit"/> under a short metadata lock with zero foreign calls (II-10 §23, T-EXPR-57).
/// </summary>
public sealed class SandboxPolicyPublisher
{
    private readonly Lock _sync = new();
    private SandboxPolicy _current;
    private long _nextPermitId = 1;

    public SandboxPolicyPublisher(SandboxPolicy initialPolicy)
    {
        ArgumentNullException.ThrowIfNull(initialPolicy);
        _current = initialPolicy;
    }

    public SandboxPolicy Current
    {
        get
        {
            lock (_sync)
            {
                return _current;
            }
        }
    }

    /// <summary>Publish a new immutable policy snapshot, advancing <see cref="SandboxPolicy.PolicyGeneration"/> monotonically.</summary>
    public SandboxPolicy Publish(SandboxPolicy nextPolicy)
    {
        ArgumentNullException.ThrowIfNull(nextPolicy);
        lock (_sync)
        {
            long gen = nextPolicy.PolicyGeneration > _current.PolicyGeneration
                ? nextPolicy.PolicyGeneration
                : _current.PolicyGeneration + 1;
            _current = gen == nextPolicy.PolicyGeneration ? nextPolicy : nextPolicy.WithGeneration(gen);
            return _current;
        }
    }

    /// <summary>Atomically revoke <paramref name="capabilityIdentity"/>, returning the newly published policy.</summary>
    public SandboxPolicy RevokeCapability(string capabilityIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityIdentity);
        lock (_sync)
        {
            _current = _current.WithRevokedCapability(capabilityIdentity, _current.PolicyGeneration + 1);
            return _current;
        }
    }

    /// <summary>Atomically grant <paramref name="capabilityIdentity"/>, returning the newly published policy.</summary>
    public SandboxPolicy GrantCapability(string capabilityIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityIdentity);
        lock (_sync)
        {
            _current = _current.WithGrantedCapability(capabilityIdentity, _current.PolicyGeneration + 1);
            return _current;
        }
    }

    /// <summary>Atomically grant a batch of capabilities in a single policy publication.</summary>
    public SandboxPolicy GrantCapabilities(IReadOnlyList<string> capabilityIdentities)
    {
        ArgumentNullException.ThrowIfNull(capabilityIdentities);
        if (capabilityIdentities.Count == 0)
        {
            return Current;
        }
        for (int i = 0; i < capabilityIdentities.Count; i++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(capabilityIdentities[i]);
        }
        lock (_sync)
        {
            _current = _current.WithGrantedCapabilities(capabilityIdentities, _current.PolicyGeneration + 1);
            return _current;
        }
    }

    /// <summary>
    /// Atomically validate current policy admission and descriptor currency, claiming one entry permit if admitted
    /// (Figure F-92 step 4, II-10 §23, T-EXPR-57). Runs zero foreign callbacks inside the lock.
    /// </summary>
    public PolicyEntryClaimResult TryClaimEntryPermit(
        FunctionDescriptor descriptor,
        HostExpressionRoute route,
        HostFunctionRegistry? registry = null,
        long? pinnedPolicyGeneration = null,
        long? pinnedRegistryIncarnation = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_sync)
        {
            SandboxPolicy policy = _current;
            if (pinnedPolicyGeneration is { } expectedPol && policy.PolicyGeneration != expectedPol)
            {
                // Re-evaluate under the new policy; if still allowed and strict generation wasn't violated by revocation,
                // report EntryRevokedOrChanged when capability is now denied or caller pinned generation.
                SandboxAdmissionCause newCause = policy.EvaluateCapability(descriptor.PolicyCapabilityIdentity, descriptor.SemanticFamily, route);
                return new PolicyEntryClaimResult(
                    Granted: false,
                    Cause: newCause == SandboxAdmissionCause.Allowed ? SandboxAdmissionCause.EntryRevokedOrChanged : newCause,
                    Permit: null,
                    Detail: $"Policy generation changed from {expectedPol} to {policy.PolicyGeneration} before entry.");
            }

            SandboxAdmissionCause cause = policy.EvaluateCapability(descriptor.PolicyCapabilityIdentity, descriptor.SemanticFamily, route);
            if (cause != SandboxAdmissionCause.Allowed)
            {
                return new PolicyEntryClaimResult(
                    Granted: false,
                    Cause: cause,
                    Permit: null,
                    Detail: $"Policy '{policy.ProfileId}' (gen {policy.PolicyGeneration}) denied capability '{descriptor.PolicyCapabilityIdentity}' ({cause}).");
            }

            long regInc = 0;
            long bindGen = 0;
            if (registry is not null)
            {
                if (!registry.IsDescriptorCurrent(descriptor, pinnedRegistryIncarnation, out regInc, out bindGen))
                {
                    return new PolicyEntryClaimResult(
                        Granted: false,
                        Cause: SandboxAdmissionCause.EntryRevokedOrChanged,
                        Permit: null,
                        Detail: $"Descriptor '{descriptor.CanonicalName}' (id {descriptor.FunctionIdentity}, defGen {descriptor.DefinitionGeneration}, sigGen {descriptor.SignatureGeneration}) is no longer current in registry.");
                }
            }
            else if (pinnedRegistryIncarnation is not null)
            {
                return new PolicyEntryClaimResult(
                    Granted: false,
                    Cause: SandboxAdmissionCause.EntryRevokedOrChanged,
                    Permit: null,
                    Detail: $"Descriptor '{descriptor.CanonicalName}' is pinned to registry incarnation {pinnedRegistryIncarnation.Value}, but no registry was supplied.");
            }

            var permit = new PolicyEntryPermit(
                PermitId: _nextPermitId++,
                PolicyGeneration: policy.PolicyGeneration,
                RegistryIncarnation: regInc,
                BindingGeneration: bindGen,
                FunctionIdentity: descriptor.FunctionIdentity,
                DefinitionGeneration: descriptor.DefinitionGeneration,
                SignatureGeneration: descriptor.SignatureGeneration,
                CapabilityIdentity: descriptor.PolicyCapabilityIdentity);

            return new PolicyEntryClaimResult(true, SandboxAdmissionCause.Allowed, permit);
        }
    }
}
