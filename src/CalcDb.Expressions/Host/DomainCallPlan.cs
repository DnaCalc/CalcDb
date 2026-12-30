using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Host;

/// <summary>Explicit database and Workspace binding supplied by the host/entry context (II-10 §27).</summary>
public sealed record DomainDatabaseBinding(
    string DatabaseIdentity,
    string? WorkspaceIdentity,
    long CatalogGeneration,
    HostExpressionRoute Route,
    bool IsAccessHostSelected = false);

/// <summary>What catalog object a domain function targets (II-10 §27).</summary>
public enum DomainSourceKind : byte
{
    Table = 0,
    SavedQuery = 1,
    DynamicUnresolved = 2,
}

/// <summary>
/// Qualified child visibility recipe for a domain call (II-10 §27; qualified.md R-EXPR-1 EXPR-DOMAIN):
/// reuses shared ISAM/view services without leaking buffered DAO <c>Edit</c>/<c>AddNew</c> values or other-Workspace
/// uncommitted writes.
/// </summary>
public sealed record DomainVisibilityRecipe(
    string RecipeName,
    bool SeesOwnWorkspaceUncommitted,
    bool SeesOtherWorkspaceUncommitted,
    bool SeesBufferedDaoEdit,
    bool AllowsQualifiedAncestorBorrow)
{
    public static DomainVisibilityRecipe DefaultWorkspace { get; } = new(
        "WorkspaceRetainedView",
        SeesOwnWorkspaceUncommitted: true,
        SeesOtherWorkspaceUncommitted: false,
        SeesBufferedDaoEdit: false,
        AllowsQualifiedAncestorBorrow: true);

    public static DomainVisibilityRecipe ProtectedFreshSource { get; } = new(
        "ProtectedFreshSource",
        SeesOwnWorkspaceUncommitted: true,
        SeesOtherWorkspaceUncommitted: false,
        SeesBufferedDaoEdit: false,
        AllowsQualifiedAncestorBorrow: false);
}

/// <summary>Result of resolving a domain table or saved QueryDef in catalog metadata.</summary>
public sealed record DomainCatalogResolution(
    bool Exists,
    DomainSourceKind SourceKind,
    string NormalizedName,
    long CatalogGeneration = 1,
    PortabilityRequirements? NestedQueryPortability = null,
    IReadOnlyList<string>? ImportedQueryDependencies = null);

/// <summary>Portable catalog lookup seam used by <see cref="DomainCallPlan"/> without inventing catalog tables.</summary>
public interface IDomainCatalogSource
{
    DomainCatalogResolution ResolveDomain(string normalizedName);
}

/// <summary>Separately parsed projection or criteria fragment of a <see cref="DomainCallPlan"/> (II-10 §27).</summary>
public sealed class DomainFragmentProgram : IDisposable
{
    internal DomainFragmentProgram(
        bool isProjection,
        string sourceText,
        bool isCountStar,
        bool isEmptyCriteria,
        ExpressionSyntax? syntax,
        IReadOnlyList<string> referencedFunctions,
        IReadOnlyList<FunctionDescriptor> resolvedHostFunctions,
        IReadOnlyList<string> hostNamespaces,
        PortabilityRequirements portability)
    {
        IsProjection = isProjection;
        SourceText = sourceText;
        IsCountStar = isCountStar;
        IsEmptyCriteria = isEmptyCriteria;
        Syntax = syntax;
        ReferencedFunctions = referencedFunctions;
        ResolvedHostFunctions = resolvedHostFunctions;
        HostNamespaces = hostNamespaces;
        Portability = portability;
    }

    public bool IsProjection { get; }

    public string SourceText { get; }

    public bool IsCountStar { get; }

    public bool IsEmptyCriteria { get; }

    public ExpressionSyntax? Syntax { get; }

    public IReadOnlyList<string> ReferencedFunctions { get; }

    public IReadOnlyList<FunctionDescriptor> ResolvedHostFunctions { get; }

    public IReadOnlyList<string> HostNamespaces { get; }

    public PortabilityRequirements Portability { get; }

    public void Dispose() => Syntax?.Dispose();
}

/// <summary>
/// Bound child query plan for a SQL/host domain aggregate (<c>DLookup</c>, <c>DCount</c>, <c>DSum</c>, …)
/// over native catalog/ISAM services (II-10 §27, Figure F-95, RQ-EXPR-03).
/// Parses projection and criteria separately without synthesizing SQL strings by concatenation, requires an explicit
/// <see cref="DomainDatabaseBinding"/>, and propagates <see cref="Portability"/> without executing code.
/// </summary>
public sealed class DomainCallPlan : IDisposable
{
    private DomainCallPlan(
        DomainFunction domainFunction,
        string domainScopeOwner,
        DomainDatabaseBinding databaseBinding,
        string domainObjectName,
        DomainSourceKind sourceKind,
        long catalogGeneration,
        DomainFragmentProgram projection,
        DomainFragmentProgram? criteria,
        DomainVisibilityRecipe visibilityRecipe,
        IReadOnlyList<string> importedQueryDependencies,
        IReadOnlyList<FunctionDescriptor> functionDependencies,
        IReadOnlyList<string> hostNamespaceDependencies,
        PortabilityRequirements portability,
        long? budgetParentId)
    {
        DomainFunction = domainFunction;
        DomainScopeOwner = domainScopeOwner;
        DatabaseBinding = databaseBinding;
        DomainObjectName = domainObjectName;
        SourceKind = sourceKind;
        CatalogGeneration = catalogGeneration;
        Projection = projection;
        Criteria = criteria;
        VisibilityRecipe = visibilityRecipe;
        ImportedQueryDependencies = importedQueryDependencies;
        FunctionDependencies = functionDependencies;
        HostNamespaceDependencies = hostNamespaceDependencies;
        Portability = portability;
        BudgetParentId = budgetParentId;
    }

    public DomainFunction DomainFunction { get; }

    public string DomainScopeOwner { get; }

    public DomainDatabaseBinding DatabaseBinding { get; }

    public string DomainObjectName { get; }

    public DomainSourceKind SourceKind { get; }

    public long CatalogGeneration { get; }

    public DomainFragmentProgram Projection { get; }

    public DomainFragmentProgram? Criteria { get; }

    public DomainVisibilityRecipe VisibilityRecipe { get; }

    public IReadOnlyList<string> ImportedQueryDependencies { get; }

    public IReadOnlyList<FunctionDescriptor> FunctionDependencies { get; }

    public IReadOnlyList<string> HostNamespaceDependencies { get; }

    public PortabilityRequirements Portability { get; }

    public long? BudgetParentId { get; }

    public static string NormalizeDomainName(string rawDomain)
    {
        ArgumentNullException.ThrowIfNull(rawDomain);
        string trimmed = rawDomain.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            if (IsSingleDelimitedSegment(trimmed, ']'))
            {
                return trimmed[1..^1].Replace("]]", "]", StringComparison.Ordinal);
            }
            return trimmed;
        }
        if (trimmed.Length >= 2 && trimmed[0] == '`' && trimmed[^1] == '`')
        {
            if (IsSingleDelimitedSegment(trimmed, '`'))
            {
                return trimmed[1..^1].Replace("``", "`", StringComparison.Ordinal);
            }
            return trimmed;
        }
        return trimmed;
    }

    private static bool IsSingleDelimitedSegment(string delimited, char closeDelimiter)
    {
        for (int i = 1; i < delimited.Length - 1; i++)
        {
            if (delimited[i] == closeDelimiter)
            {
                if (i + 1 < delimited.Length - 1 && delimited[i + 1] == closeDelimiter)
                {
                    i++;
                    continue;
                }
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Create a <see cref="DomainCallPlan"/> with explicit <paramref name="databaseBinding"/> (never fabricating a
    /// process-global default database) and propagate <see cref="PortabilityRequirements"/> without invoking host code.
    /// </summary>
    public static bool TryCreate(
        DomainFunction domainFunction,
        string domainScopeOwner,
        DomainDatabaseBinding? databaseBinding,
        string? projectionText,
        string? rawDomainName,
        string? criteriaText,
        ExpressionUse use,
        ExpressionHostContext? hostContext,
        IDomainCatalogSource? catalogSource,
        out DomainCallPlan? plan,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause,
        DomainVisibilityRecipe? visibilityRecipe = null,
        bool isDynamicDomainOrFragment = false,
        long? budgetParentId = null)
    {
        plan = null;
        failure = null;

        if (databaseBinding is null)
        {
            admissionCause = SandboxAdmissionCause.MissingHostContext;
            failure = ExpressionFailure.Open(
                ExpressionPhase.Bind,
                "NotModelled.MissingDomainDatabase",
                $"{domainFunction}: an explicit current database binding is required (no fallback global database is opened).");
            return false;
        }

        if (string.IsNullOrWhiteSpace(projectionText))
        {
            admissionCause = SandboxAdmissionCause.BindingTypeFailure;
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3075, ExpressionMessages.MissingOperator);
            return false;
        }

        if (!isDynamicDomainOrFragment && string.IsNullOrWhiteSpace(rawDomainName))
        {
            admissionCause = SandboxAdmissionCause.BindingTypeFailure;
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3078, $"The Microsoft Access database engine cannot find the input table or query '{rawDomainName}'.");
            return false;
        }

        string normalizedDomain = isDynamicDomainOrFragment && string.IsNullOrWhiteSpace(rawDomainName)
            ? "<dynamic>"
            : NormalizeDomainName(rawDomainName!);

        // Resolve catalog object if a catalog source is provided and target is static.
        DomainSourceKind sourceKind = isDynamicDomainOrFragment ? DomainSourceKind.DynamicUnresolved : DomainSourceKind.Table;
        long catalogGen = databaseBinding.CatalogGeneration;
        PortabilityRequirements catalogPortability = PortabilityRequirements.Portable;
        var importedQueries = new List<string>();

        if (!isDynamicDomainOrFragment && catalogSource is not null)
        {
            DomainCatalogResolution resolved = catalogSource.ResolveDomain(normalizedDomain);
            if (!resolved.Exists)
            {
                admissionCause = SandboxAdmissionCause.BindingTypeFailure;
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3078, $"The Microsoft Access database engine cannot find the input table or query '{normalizedDomain}'.");
                return false;
            }
            sourceKind = resolved.SourceKind;
            catalogGen = resolved.CatalogGeneration;
            if (resolved.SourceKind == DomainSourceKind.SavedQuery)
            {
                importedQueries.Add(resolved.NormalizedName);
                if (resolved.NestedQueryPortability is { } nestedPort)
                {
                    catalogPortability = catalogPortability.Union(
                        nestedPort.WithParentProvenance(PortabilityOrigin.SavedQuery(resolved.NormalizedName)));
                }
            }
            if (resolved.ImportedQueryDependencies is not null)
            {
                foreach (string q in resolved.ImportedQueryDependencies)
                {
                    if (!importedQueries.Contains(q, StringComparer.OrdinalIgnoreCase))
                    {
                        importedQueries.Add(q);
                    }
                }
            }
        }

        // Parse projection fragment independently (never string-concatenated).
        if (!TryBuildFragment(
            isProjection: true,
            projectionText,
            domainFunction,
            normalizedDomain,
            use,
            hostContext,
            catalogSource,
            importedQueries,
            out DomainFragmentProgram? projProgram,
            out failure,
            out admissionCause))
        {
            return false;
        }

        DomainFragmentProgram? critProgram = null;
        if (criteriaText is not null && criteriaText.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(criteriaText))
            {
                projProgram!.Dispose();
                admissionCause = SandboxAdmissionCause.BindingTypeFailure;
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3075, ExpressionMessages.MissingOperator);
                return false;
            }

            if (!TryBuildFragment(
                isProjection: false,
                criteriaText,
                domainFunction,
                normalizedDomain,
                use,
                hostContext,
                catalogSource,
                importedQueries,
                out critProgram,
                out failure,
                out admissionCause))
            {
                projProgram!.Dispose();
                return false;
            }
        }

        // Collect combined dependencies & portability without executing any host code.
        var fnDeps = new List<FunctionDescriptor>();
        var fnSeen = new HashSet<long>();
        foreach (FunctionDescriptor d in projProgram!.ResolvedHostFunctions)
        {
            if (fnSeen.Add(d.FunctionIdentity))
            {
                fnDeps.Add(d);
            }
        }
        if (critProgram is not null)
        {
            foreach (FunctionDescriptor d in critProgram.ResolvedHostFunctions)
            {
                if (fnSeen.Add(d.FunctionIdentity))
                {
                    fnDeps.Add(d);
                }
            }
        }

        var nsDeps = new List<string>();
        var nsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string ns in projProgram.HostNamespaces)
        {
            if (nsSeen.Add(ns))
            {
                nsDeps.Add(ns);
            }
        }
        if (critProgram is not null)
        {
            foreach (string ns in critProgram.HostNamespaces)
            {
                if (nsSeen.Add(ns))
                {
                    nsDeps.Add(ns);
                }
            }
        }

        PortabilityRequirements combinedPortability = PortabilityRequirements.Portable
            .Union(projProgram.Portability)
            .Union(critProgram?.Portability)
            .Union(catalogPortability);

        if (isDynamicDomainOrFragment)
        {
            combinedPortability = combinedPortability.Add(
                PortabilityDependency.UnresolvedDynamic(
                    PortabilityOrigin.DomainCall(normalizedDomain),
                    $"{domainFunction}: domain target or fragment is dynamic/non-literal."));
        }

        if (databaseBinding.IsAccessHostSelected || databaseBinding.Route == HostExpressionRoute.AccessApplicationEval)
        {
            combinedPortability = combinedPortability.Add(
                PortabilityDependency.AccessHost(
                    "Access.Host",
                    HostCapabilityIds.Domain(domainFunction.ToString()),
                    PortabilityOrigin.DomainCall(normalizedDomain),
                    $"{domainFunction} evaluated in Access host context"));
        }

        plan = new DomainCallPlan(
            domainFunction,
            domainScopeOwner,
            databaseBinding,
            normalizedDomain,
            sourceKind,
            catalogGen,
            projProgram,
            critProgram,
            visibilityRecipe ?? DomainVisibilityRecipe.DefaultWorkspace,
            importedQueries,
            fnDeps,
            nsDeps,
            combinedPortability,
            budgetParentId);

        admissionCause = SandboxAdmissionCause.Allowed;
        return true;
    }

    private static bool TryBuildFragment(
        bool isProjection,
        string text,
        DomainFunction domainFunction,
        string domainName,
        ExpressionUse use,
        ExpressionHostContext? hostContext,
        IDomainCatalogSource? catalogSource,
        List<string>? importedQueries,
        out DomainFragmentProgram? fragment,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause)
    {
        fragment = null;
        failure = null;
        admissionCause = SandboxAdmissionCause.Allowed;

        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        if (isProjection && trimmed.SequenceEqual("*"))
        {
            if (domainFunction != DomainFunction.DCount)
            {
                admissionCause = SandboxAdmissionCause.BindingTypeFailure;
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3075, ExpressionMessages.MissingOperator);
                return false;
            }
            fragment = new DomainFragmentProgram(
                isProjection: true,
                text,
                isCountStar: true,
                isEmptyCriteria: false,
                syntax: null,
                [],
                [],
                [],
                PortabilityRequirements.Portable);
            return true;
        }

        ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        if (syntax.Failure is not null || syntax.Root is null)
        {
            ExpressionFailure? parseErr = syntax.Failure;
            syntax.Dispose();
            admissionCause = SandboxAdmissionCause.BindingTypeFailure;
            failure = parseErr ?? ExpressionFailure.Ace(ExpressionPhase.Parse, 3075, ExpressionMessages.SyntaxError);
            return false;
        }

        var referencedFunctions = new List<string>();
        var resolvedHostFunctions = new List<FunctionDescriptor>();
        var hostNamespaces = new List<string>();
        var dependencies = new List<PortabilityDependency>();

        InspectNode(
            syntax.Root,
            domainName,
            use,
            hostContext,
            referencedFunctions,
            resolvedHostFunctions,
            hostNamespaces,
            dependencies,
            evalDepth: 0,
            catalogSource: catalogSource,
            importedQueries: importedQueries);

        fragment = new DomainFragmentProgram(
            isProjection,
            text,
            isCountStar: false,
            isEmptyCriteria: false,
            syntax,
            referencedFunctions,
            resolvedHostFunctions,
            hostNamespaces,
            PortabilityRequirements.FromDependencies(dependencies));
        return true;
    }

    private const int MaxEvalInspectionDepth = 8;

    internal static void InspectNode(
        SyntaxNode? node,
        string domainName,
        ExpressionUse use,
        ExpressionHostContext? hostContext,
        List<string> referencedFunctions,
        List<FunctionDescriptor> resolvedHostFunctions,
        List<string> hostNamespaces,
        List<PortabilityDependency> dependencies,
        int evalDepth = 0,
        IDomainCatalogSource? catalogSource = null,
        List<string>? importedQueries = null)
    {
        if (node is null)
        {
            return;
        }

        if (node.Kind == SyntaxKind.Call && !string.IsNullOrWhiteSpace(node.Text))
        {
            string fnName = node.Text;
            referencedFunctions.Add(fnName);

            if (fnName.Equals("Eval", StringComparison.OrdinalIgnoreCase))
            {
                // Dynamic Eval target (RQ-EXPR-03): if argument is non-literal, record UnresolvedDynamic without executing it;
                // if argument is a string literal, parse and recursively inspect its expression tree with bounded depth.
                bool isLiteral = node.Items.Count == 1 && node.Items[0] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text };
                if (!isLiteral)
                {
                    dependencies.Add(PortabilityDependency.UnresolvedDynamic(
                        PortabilityOrigin.DynamicEval(fnName, node.Offset),
                        $"Dynamic Eval argument inside domain '{domainName}'",
                        "Access.Host"));
                }
                else
                {
                    string? literalText = node.Items[0].Text;
                    dependencies.Add(PortabilityDependency.AccessHost(
                        "Access.Host",
                        HostCapabilityIds.AccessHost("eval"),
                        PortabilityOrigin.DynamicEval(literalText ?? fnName, node.Offset),
                        $"Eval inside domain '{domainName}'"));

                    if (evalDepth >= MaxEvalInspectionDepth)
                    {
                        dependencies.Add(PortabilityDependency.UnresolvedDynamic(
                            PortabilityOrigin.DynamicEval(literalText ?? fnName, node.Offset),
                            $"Nested Eval exceeded static inspection depth ({MaxEvalInspectionDepth}) inside domain '{domainName}'",
                            "Access.Host"));
                    }
                    else if (!string.IsNullOrWhiteSpace(literalText))
                    {
                        using ExpressionSyntax innerSyntax = ExpressionSyntax.Parse(literalText);
                        if (innerSyntax.Failure is not null || innerSyntax.Root is null)
                        {
                            dependencies.Add(PortabilityDependency.UnresolvedDynamic(
                                PortabilityOrigin.DynamicEval(literalText, node.Offset),
                                $"Unparseable literal Eval expression inside domain '{domainName}'",
                                "Access.Host"));
                        }
                        else
                        {
                            InspectNode(
                                innerSyntax.Root,
                                domainName,
                                use,
                                hostContext,
                                referencedFunctions,
                                resolvedHostFunctions,
                                hostNamespaces,
                                dependencies,
                                evalDepth + 1,
                                catalogSource,
                                importedQueries);
                        }
                    }
                }
            }
            else if (FunctionInventory.Resolve(fnName) is { Availability: FunctionAvailability.Domain })
            {
                InspectNestedDomainCall(
                    node,
                    fnName,
                    domainName,
                    use,
                    hostContext,
                    referencedFunctions,
                    resolvedHostFunctions,
                    hostNamespaces,
                    dependencies,
                    evalDepth,
                    catalogSource,
                    importedQueries);
            }

            bool resolvedInHost = false;
            if (hostContext?.Registry is { } reg)
            {
                HostResolutionResult res = reg.Resolve(fnName, use, hostContext.Route, out HostInvokerLease? lease);
                if (res.Status == HostResolutionStatus.WrongMemberKind
                    && node.Items.Count > 0
                    && res.Descriptor is { MemberKind: HostMemberKind.PropertyGet } propDesc
                    && (propDesc.MaximumArguments > 0 || propDesc.IsVariadic))
                {
                    lease?.Dispose();
                    res = reg.Resolve(fnName, use, hostContext.Route, out lease, HostMemberKind.PropertyGet);
                }
                using (lease)
                {
                    if (res.Status == HostResolutionStatus.Resolved && res.Descriptor is { } desc)
                    {
                        resolvedInHost = true;
                        resolvedHostFunctions.Add(desc);
                        if (desc.PortabilityRequirement.MakesNonPortable)
                        {
                            dependencies.Add(desc.PortabilityRequirement with
                            {
                                Origin = PortabilityOrigin.DomainCall($"{domainName}:{fnName}", node.Offset),
                            });
                        }
                    }
                }
            }
            if (!resolvedInHost && FunctionInventory.ResolveMetadata(fnName) is { } meta && meta.RequiresHostContext)
            {
                dependencies.Add(PortabilityDependency.AccessHost(
                    "Access.Host",
                    meta.PolicyCapabilityIdentity,
                    PortabilityOrigin.DomainCall($"{domainName}:{fnName}", node.Offset)));
            }
        }
        else if (node.Kind == SyntaxKind.Name && !string.IsNullOrWhiteSpace(node.Text))
        {
            if (TryGetHostNamespaceCapability(node.Text, out string namespaceCapability))
            {
                hostNamespaces.Add(node.Text);
                dependencies.Add(PortabilityDependency.AccessHost(
                    "Access.Host",
                    HostCapabilityIds.AccessHost(namespaceCapability),
                    PortabilityOrigin.DomainCall($"{domainName}:{node.Text}", node.Offset),
                    $"Host namespace '{node.Text}'"));
            }

            // Match ExpressionProgram's zero-arg host PropertyGet resolution so host property references inside
            // domain fragments are tracked as host dependencies instead of misclassified Portable.
            if (hostContext?.Registry is { } propReg)
            {
                HostResolutionResult propRes = propReg.Resolve(node.Text, use, hostContext.Route, out HostInvokerLease? propLease, HostMemberKind.PropertyGet);
                using (propLease)
                {
                    if (propRes.Status == HostResolutionStatus.Resolved && propRes.Descriptor is { } propDesc)
                    {
                        referencedFunctions.Add(node.Text);
                        resolvedHostFunctions.Add(propDesc);
                        if (propDesc.PortabilityRequirement.MakesNonPortable)
                        {
                            dependencies.Add(propDesc.PortabilityRequirement with
                            {
                                Origin = PortabilityOrigin.DomainCall($"{domainName}:{node.Text}", node.Offset),
                            });
                        }
                    }
                }
            }
        }

        InspectNode(node.Left, domainName, use, hostContext, referencedFunctions, resolvedHostFunctions, hostNamespaces, dependencies, evalDepth, catalogSource, importedQueries);
        InspectNode(node.Right, domainName, use, hostContext, referencedFunctions, resolvedHostFunctions, hostNamespaces, dependencies, evalDepth, catalogSource, importedQueries);
        for (int i = 0; i < node.Items.Count; i++)
        {
            InspectNode(node.Items[i], domainName, use, hostContext, referencedFunctions, resolvedHostFunctions, hostNamespaces, dependencies, evalDepth, catalogSource, importedQueries);
        }
    }

    private static void InspectNestedDomainCall(
        SyntaxNode node,
        string fnName,
        string outerDomainName,
        ExpressionUse use,
        ExpressionHostContext? hostContext,
        List<string> referencedFunctions,
        List<FunctionDescriptor> resolvedHostFunctions,
        List<string> hostNamespaces,
        List<PortabilityDependency> dependencies,
        int evalDepth,
        IDomainCatalogSource? catalogSource,
        List<string>? importedQueries)
    {
        if (node.Items.Count < 2)
        {
            return;
        }

        string nestedDomainLabel = fnName;
        SyntaxNode domainArg = node.Items[1];
        if (domainArg is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } rawNestedDomain }
            && !string.IsNullOrWhiteSpace(rawNestedDomain))
        {
            nestedDomainLabel = NormalizeDomainName(rawNestedDomain);
            if (catalogSource is not null)
            {
                DomainCatalogResolution resolved = catalogSource.ResolveDomain(nestedDomainLabel);
                if (resolved.Exists)
                {
                    if (resolved.SourceKind == DomainSourceKind.SavedQuery)
                    {
                        if (importedQueries is not null
                            && !importedQueries.Contains(resolved.NormalizedName, StringComparer.OrdinalIgnoreCase))
                        {
                            importedQueries.Add(resolved.NormalizedName);
                        }
                        if (resolved.NestedQueryPortability is { } nestedPort)
                        {
                            PortabilityRequirements propagated = nestedPort.WithParentProvenance(
                                PortabilityOrigin.SavedQuery(resolved.NormalizedName));
                            foreach (PortabilityDependency dep in propagated.Dependencies)
                            {
                                dependencies.Add(dep);
                            }
                        }
                    }
                    if (importedQueries is not null && resolved.ImportedQueryDependencies is not null)
                    {
                        foreach (string q in resolved.ImportedQueryDependencies)
                        {
                            if (!importedQueries.Contains(q, StringComparer.OrdinalIgnoreCase))
                            {
                                importedQueries.Add(q);
                            }
                        }
                    }
                }
            }
        }
        else
        {
            dependencies.Add(PortabilityDependency.UnresolvedDynamic(
                PortabilityOrigin.DomainCall($"{outerDomainName}:{fnName}", node.Offset),
                $"Dynamic domain target in nested {fnName} inside domain '{outerDomainName}'"));
        }

        InspectNestedDomainFragmentArg(
            node.Items[0],
            isProjection: true,
            fnName,
            outerDomainName,
            nestedDomainLabel,
            use,
            hostContext,
            referencedFunctions,
            resolvedHostFunctions,
            hostNamespaces,
            dependencies,
            evalDepth,
            catalogSource,
            importedQueries);

        if (node.Items.Count >= 3)
        {
            InspectNestedDomainFragmentArg(
                node.Items[2],
                isProjection: false,
                fnName,
                outerDomainName,
                nestedDomainLabel,
                use,
                hostContext,
                referencedFunctions,
                resolvedHostFunctions,
                hostNamespaces,
                dependencies,
                evalDepth,
                catalogSource,
                importedQueries);
        }
    }

    private static void InspectNestedDomainFragmentArg(
        SyntaxNode argNode,
        bool isProjection,
        string fnName,
        string outerDomainName,
        string nestedDomainLabel,
        ExpressionUse use,
        ExpressionHostContext? hostContext,
        List<string> referencedFunctions,
        List<FunctionDescriptor> resolvedHostFunctions,
        List<string> hostNamespaces,
        List<PortabilityDependency> dependencies,
        int evalDepth,
        IDomainCatalogSource? catalogSource,
        List<string>? importedQueries)
    {
        if (argNode is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } text })
        {
            dependencies.Add(PortabilityDependency.UnresolvedDynamic(
                PortabilityOrigin.DomainCall($"{outerDomainName}:{fnName}", argNode.Offset),
                $"Dynamic {(isProjection ? "projection" : "criteria")} argument in nested {fnName} inside domain '{outerDomainName}'"));
            return;
        }

        if (string.IsNullOrWhiteSpace(text)
            || (isProjection && fnName.Equals("DCount", StringComparison.OrdinalIgnoreCase) && text.AsSpan().Trim().SequenceEqual("*")))
        {
            return;
        }

        if (evalDepth >= MaxEvalInspectionDepth)
        {
            dependencies.Add(PortabilityDependency.UnresolvedDynamic(
                PortabilityOrigin.DomainCall($"{outerDomainName}:{fnName}", argNode.Offset),
                $"Nested {fnName} exceeded static inspection depth ({MaxEvalInspectionDepth}) inside domain '{outerDomainName}'"));
            return;
        }

        using ExpressionSyntax innerSyntax = ExpressionSyntax.Parse(text);
        if (innerSyntax.Failure is not null || innerSyntax.Root is null)
        {
            dependencies.Add(PortabilityDependency.UnresolvedDynamic(
                PortabilityOrigin.DomainCall($"{outerDomainName}:{fnName}", argNode.Offset),
                $"Unparseable literal {(isProjection ? "projection" : "criteria")} in nested {fnName} inside domain '{outerDomainName}'"));
            return;
        }

        InspectNode(
            innerSyntax.Root,
            nestedDomainLabel,
            use,
            hostContext,
            referencedFunctions,
            resolvedHostFunctions,
            hostNamespaces,
            dependencies,
            evalDepth + 1,
            catalogSource,
            importedQueries);
    }

    public static bool IsHostNamespaceReference(string name) =>
        TryGetHostNamespaceCapability(name, out _);

    public static bool TryGetHostNamespaceCapability(string? name, out string capabilityLeaf)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            capabilityLeaf = string.Empty;
            return false;
        }
        if (name.StartsWith("Forms!", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Forms.", StringComparison.OrdinalIgnoreCase))
        {
            capabilityLeaf = "forms";
            return true;
        }
        if (name.StartsWith("Reports!", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Reports.", StringComparison.OrdinalIgnoreCase))
        {
            capabilityLeaf = "reports";
            return true;
        }
        if (name.StartsWith("Screen!", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Screen.", StringComparison.OrdinalIgnoreCase))
        {
            capabilityLeaf = "screen";
            return true;
        }
        if (name.StartsWith("TempVars!", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("TempVars.", StringComparison.OrdinalIgnoreCase))
        {
            capabilityLeaf = "tempvars";
            return true;
        }
        capabilityLeaf = string.Empty;
        return false;
    }

    public void Dispose()
    {
        Projection.Dispose();
        Criteria?.Dispose();
    }
}
