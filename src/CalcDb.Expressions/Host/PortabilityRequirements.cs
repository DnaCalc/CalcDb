namespace CalcDb.Expressions.Host;

/// <summary>Classifies the host/portability requirement of an expression node, domain call, or query (II-10 §22, RQ-EXPR-03).</summary>
public enum PortabilityKind : byte
{
    /// <summary>Standard portable Access SQL / scalar expression.</summary>
    Portable,

    /// <summary>Requires an Access Application host context (for example <c>Nz</c>, <c>Eval</c>, Access VBA modules, or <c>Forms!…</c>).</summary>
    AccessHostRequired,

    /// <summary>Requires an explicit opt-in DNA Calc host provider.</summary>
    OptInDnaHostRequired,

    /// <summary>Contains an unresolved dynamic target (such as dynamic <c>Eval</c> text or non-literal domain target); never treated as portable.</summary>
    UnresolvedDynamic,
}

/// <summary>Identifies where a portability dependency originated so provenance survives physical transformations.</summary>
public sealed record PortabilityOrigin(string SourceKind, string SourceName, int Site = -1)
{
    public static PortabilityOrigin Expression(string name, int site = -1) => new("Expression", name, site);

    public static PortabilityOrigin SavedQuery(string queryName, int site = -1) => new("SavedQuery", queryName, site);

    public static PortabilityOrigin DomainCall(string domainName, int site = -1) => new("DomainCall", domainName, site);

    public static PortabilityOrigin DynamicEval(string targetDescription, int site = -1) => new("DynamicEval", targetDescription, site);

    public static PortabilityOrigin HostCall(string functionName, int site = -1) => new("HostCall", functionName, site);
}

/// <summary>One host or dynamic dependency retained by a bound expression, domain call plan, or query (II-10 §22, RQ-EXPR-03).</summary>
public sealed record PortabilityDependency(
    PortabilityKind Kind,
    string? HostIdentity,
    string? CapabilityIdentity,
    PortabilityOrigin Origin,
    string? Detail = null)
{
    /// <summary>Whether the target identity is statically resolved (false for unresolved dynamic targets).</summary>
    public bool IsResolved => Kind != PortabilityKind.UnresolvedDynamic;

    /// <summary>Whether this dependency makes its enclosing plan non-portable to standalone Access/ACE.</summary>
    public bool MakesNonPortable => Kind != PortabilityKind.Portable;

    public static PortabilityDependency AccessHost(
        string hostIdentity,
        string capabilityIdentity,
        PortabilityOrigin origin,
        string? detail = null) =>
        new(PortabilityKind.AccessHostRequired, hostIdentity, capabilityIdentity, origin, detail);

    public static PortabilityDependency OptInDnaHost(
        string hostIdentity,
        string capabilityIdentity,
        PortabilityOrigin origin,
        string? detail = null) =>
        new(PortabilityKind.OptInDnaHostRequired, hostIdentity, capabilityIdentity, origin, detail);

    public static PortabilityDependency UnresolvedDynamic(
        PortabilityOrigin origin,
        string? detail = null,
        string? hostIdentity = null) =>
        new(PortabilityKind.UnresolvedDynamic, hostIdentity, null, origin, detail);
}

/// <summary>
/// Immutable query- and expression-level portability summary (II-10 §22, RQ-EXPR-03, T-EXPR-52):
/// carries required host/provider identities, dependency provenance, non-portable status, and any unresolved dynamic
/// dependency. Metadata propagation never executes host code and never grants execution permission.
/// </summary>
public sealed class PortabilityRequirements
{
    private readonly HashSet<string> _requiredHostIdentities;
    private readonly PortabilityDependency[] _dependencies;

    private PortabilityRequirements(
        HashSet<string> requiredHostIdentities,
        PortabilityDependency[] dependencies,
        bool isNonPortable,
        bool hasUnresolvedDynamicDependency)
    {
        _requiredHostIdentities = requiredHostIdentities;
        _dependencies = dependencies;
        IsNonPortable = isNonPortable;
        HasUnresolvedDynamicDependency = hasUnresolvedDynamicDependency;
    }

    public static PortabilityRequirements Portable { get; } = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        [],
        isNonPortable: false,
        hasUnresolvedDynamicDependency: false);

    /// <summary>Distinct required host/provider identities across all resolved non-portable dependencies.</summary>
    public IReadOnlySet<string> RequiredHostIdentities => _requiredHostIdentities;

    /// <summary>Ordered dependency provenance list (retained even if a physical rewrite omits a node).</summary>
    public IReadOnlyList<PortabilityDependency> Dependencies => _dependencies;

    /// <summary>True when at least one dependency requires a host extension or remains an unresolved dynamic target.</summary>
    public bool IsNonPortable { get; }

    /// <summary>True when a dynamic <c>Eval</c> or non-literal target could not be statically resolved.</summary>
    public bool HasUnresolvedDynamicDependency { get; }

    public static PortabilityRequirements FromDependency(PortabilityDependency dependency)
    {
        ArgumentNullException.ThrowIfNull(dependency);
        if (!dependency.MakesNonPortable)
        {
            return Portable;
        }
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(dependency.HostIdentity))
        {
            hosts.Add(dependency.HostIdentity);
        }
        return new PortabilityRequirements(
            hosts,
            [dependency],
            isNonPortable: true,
            hasUnresolvedDynamicDependency: dependency.Kind == PortabilityKind.UnresolvedDynamic);
    }

    public static PortabilityRequirements FromDependencies(IEnumerable<PortabilityDependency> dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<PortabilityDependency>();
        var seen = new HashSet<PortabilityDependency>();
        bool nonPortable = false;
        bool unresolved = false;

        foreach (PortabilityDependency dep in dependencies)
        {
            if (dep is null || !dep.MakesNonPortable)
            {
                continue;
            }
            if (seen.Add(dep))
            {
                list.Add(dep);
            }
            if (!string.IsNullOrWhiteSpace(dep.HostIdentity))
            {
                hosts.Add(dep.HostIdentity);
            }
            nonPortable = true;
            if (dep.Kind == PortabilityKind.UnresolvedDynamic)
            {
                unresolved = true;
            }
        }

        return list.Count == 0
            ? Portable
            : new PortabilityRequirements(hosts, [.. list], nonPortable, unresolved);
    }

    /// <summary>Return the union of this summary and <paramref name="other"/> without executing code or granting permission.</summary>
    public PortabilityRequirements Union(PortabilityRequirements? other)
    {
        if (other is null || ReferenceEquals(other, Portable) || (!other.IsNonPortable && other._dependencies.Length == 0))
        {
            return this;
        }
        if (ReferenceEquals(this, Portable) || (!IsNonPortable && _dependencies.Length == 0))
        {
            return other;
        }

        var hosts = new HashSet<string>(_requiredHostIdentities, StringComparer.OrdinalIgnoreCase);
        foreach (string h in other._requiredHostIdentities)
        {
            hosts.Add(h);
        }

        var seen = new HashSet<PortabilityDependency>(_dependencies);
        var list = new List<PortabilityDependency>(_dependencies.Length + other._dependencies.Length);
        list.AddRange(_dependencies);
        foreach (PortabilityDependency dep in other._dependencies)
        {
            if (seen.Add(dep))
            {
                list.Add(dep);
            }
        }

        return new PortabilityRequirements(
            hosts,
            [.. list],
            IsNonPortable || other.IsNonPortable,
            HasUnresolvedDynamicDependency || other.HasUnresolvedDynamicDependency);
    }

    /// <summary>Return a new summary adding <paramref name="dependency"/>.</summary>
    public PortabilityRequirements Add(PortabilityDependency dependency) =>
        Union(FromDependency(dependency));

    /// <summary>Return the union across all supplied summaries (for example direct calls, nested saved queries, and domain plans).</summary>
    public static PortabilityRequirements UnionAll(IEnumerable<PortabilityRequirements?> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        PortabilityRequirements acc = Portable;
        foreach (PortabilityRequirements? item in items)
        {
            acc = acc.Union(item);
        }
        return acc;
    }

    /// <summary>Tag all dependencies in this summary with a wrapping saved-query or parent origin while preserving inner detail.</summary>
    public PortabilityRequirements WithParentProvenance(PortabilityOrigin parentOrigin)
    {
        ArgumentNullException.ThrowIfNull(parentOrigin);
        if (!IsNonPortable)
        {
            return Portable;
        }
        var wrapped = new List<PortabilityDependency>(_dependencies.Length);
        foreach (PortabilityDependency dep in _dependencies)
        {
            string detail = string.IsNullOrEmpty(dep.Detail)
                ? $"via {parentOrigin.SourceKind}:{parentOrigin.SourceName}"
                : $"{dep.Detail} (via {parentOrigin.SourceKind}:{parentOrigin.SourceName})";
            wrapped.Add(dep with { Detail = detail });
        }
        return FromDependencies(wrapped);
    }
}
