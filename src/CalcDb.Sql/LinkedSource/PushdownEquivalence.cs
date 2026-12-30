using System.Globalization;

using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.LinkedSource;

/// <summary>
/// Named <c>F-170</c> pushdown equivalence counterexample or capability discriminator (II-14 §17, T-PLAT-32).
/// </summary>
public enum PushdownDiscriminator : byte
{
    None = 0,

    /// <summary>F-170(a): Case-sensitive or differing remote collation can exclude locally equal rows (e.g. 'a' vs 'A').</summary>
    CollationMismatch = 1,

    /// <summary>F-170(b): Delegation can alter short-circuit/demand order or suppress observable errors (e.g. Amount &lt;&gt; 0 AND 1/Amount &gt; 2).</summary>
    ExpressionDemandAndErrorOrder = 2,

    /// <summary>F-170(c): TOP ... ORDER BY depends on matching collation, Null ordering, and cutoff tie semantics.</summary>
    TopOrderTieOrCollationUnproven = 3,

    /// <summary>F-170(d): Remote text/scalar conversion can depend on a different locale or precision.</summary>
    TextConversionLocaleOrPrecision = 4,

    /// <summary>F-170(e): Host/domain functions must run on the admitted local caller, never delegated or speculated remotely.</summary>
    HostFunctionNonDelegable = 5,

    /// <summary>F-170(f): Joined result update provenance (<c>UpdateMap</c>) cannot collapse duplicate occurrences into remote bulk mutation.</summary>
    JoinedUpdateProvenance = 6,

    /// <summary>Source capability does not support the requested operator, comparison, or Null/LIKE dialect.</summary>
    NullOrLikeSemanticsUnproven = 7,

    /// <summary>Source capability explicitly omits the needed scan, filter, or mutation support.</summary>
    UnsupportedSourceCapability = 8,

    /// <summary>Candidate proof was checked against an older capability, schema, or link-definition generation.</summary>
    SchemaOrCapabilityStale = 9,
}

/// <summary>Classification of a <see cref="CandidateProof"/> produced by <see cref="PushdownEquivalenceChecker"/>.</summary>
public enum CandidateProofKind : byte
{
    LocalOnly = 0,
    SupersetCandidate = 1,
    ExactDelegation = 2,
}

/// <summary>Origin kind for an output field in <see cref="LinkedUpdateMap"/> (II-07 §12, II-11, F-170).</summary>
public enum LinkedOutputFieldOriginKind : byte
{
    Direct = 0,
    Derived = 1,
    Aggregate = 2,
    ProviderOrigin = 3,
}

/// <summary>
/// Tracks an output column back to its physical source slot, binding incarnation, and column ID (II-07 §12 <c>OutputFieldOrigin</c>).
/// </summary>
public sealed record LinkedOutputFieldOrigin(
    LinkedOutputFieldOriginKind Kind,
    int SourceSlot,
    long BindingIncarnation,
    int ColumnId,
    string OutputName,
    string? SourceColumnName,
    bool IsWritableOrigin);

/// <summary>
/// <c>UpdateMap</c> provenance descriptor for linked/joined results (II-07 §12, II-14 §17 F-170(f), T-PLAT-33).
/// Prevents joined duplicate occurrences referencing one source row from being delegated as an unqualified remote update.
/// </summary>
public sealed record LinkedUpdateMap(
    IReadOnlyList<LinkedOutputFieldOrigin> FieldOrigins,
    IReadOnlyList<int> TargetSourceSlots,
    bool HasJoinedDuplicateSourceOccurrences,
    bool IsConsistentPolicy,
    bool HasNullableJoinSide,
    long SchemaGeneration,
    long CapabilityGeneration)
{
    public bool CanDelegateBulkMutation(out PushdownDiscriminator? discriminator, out string? reason)
    {
        if (HasJoinedDuplicateSourceOccurrences)
        {
            discriminator = PushdownDiscriminator.JoinedUpdateProvenance;
            reason = "Joined result exposes duplicate occurrences referring to one source row; preserve II-07/II-11 target provenance locally before submission (F-170(f)).";
            return false;
        }
        if (TargetSourceSlots.Count > 1 || HasNullableJoinSide)
        {
            discriminator = PushdownDiscriminator.JoinedUpdateProvenance;
            reason = "Multi-target or nullable-side joined update cannot be delegated as an unqualified single-source remote mutation (F-170(f)).";
            return false;
        }
        if (TargetSourceSlots.Count == 0 || !FieldOrigins.Any(static f => f.Kind == LinkedOutputFieldOriginKind.Direct && f.IsWritableOrigin))
        {
            discriminator = PushdownDiscriminator.JoinedUpdateProvenance;
            reason = "Update map has no writable direct source column origin.";
            return false;
        }
        discriminator = null;
        reason = null;
        return true;
    }
}

/// <summary>One ORDER BY key in a <see cref="DemandDescriptor"/>.</summary>
public sealed record OrderKeyDemand(
    SyntaxNode? Syntax,
    ExpressionProgram? Bound,
    bool Descending,
    string Label);

/// <summary>
/// Semantic demand descriptor for a local SQL operation evaluated for linked-source pushdown
/// (II-11, II-14 §17, F-170).
/// </summary>
public sealed record DemandDescriptor(
    string OperationName,
    ExpressionContext SqlContext,
    PortabilityRequirements? Portability = null,
    SyntaxNode? FilterSyntax = null,
    ExpressionProgram? FilterBound = null,
    IReadOnlyList<SyntaxNode>? ProjectedSyntaxes = null,
    IReadOnlyList<ExpressionProgram>? ProjectedBounds = null,
    TopClause? Top = null,
    IReadOnlyList<OrderKeyDemand>? OrderBy = null,
    SelectPredicate Predicate = SelectPredicate.All,
    bool IsWriteAction = false,
    LinkedUpdateMap? UpdateMap = null,
    string? CandidateTextForDiagnostics = null,
    bool IsGrouped = false,
    bool HasHaving = false,
    int SourceCount = 1,
    bool IsUnionOrCrosstab = false,
    bool HasComplexExpansions = false,
    IReadOnlyList<SyntaxNode>? GroupBySyntaxes = null,
    IReadOnlyList<ExpressionProgram>? GroupByBounds = null,
    SyntaxNode? HavingSyntax = null,
    ExpressionProgram? HavingBound = null,
    IReadOnlyList<ExpressionProgram>? AggregateArgumentBounds = null)
{
    /// <summary>
    /// Build a <see cref="DemandDescriptor"/> from a bound <see cref="BoundSelect"/>, capturing
    /// WHERE, SELECT projections, GROUP BY, HAVING, aggregates, and ORDER BY clauses (II-14 §17, F-170).
    /// </summary>
    public static DemandDescriptor FromSelect(BoundSelect select, LinkedUpdateMap? updateMap = null)
    {
        ArgumentNullException.ThrowIfNull(select);

        var portabilityItems = new List<PortabilityRequirements?> { select.Portability };
        if (select.Where is not null)
        {
            portabilityItems.Add(select.Where.Portability);
        }

        var projectedSyntaxes = new List<SyntaxNode>(select.Columns.Count);
        var projectedBounds = new List<ExpressionProgram>(select.Columns.Count);
        foreach (ResultColumn col in select.Columns)
        {
            portabilityItems.Add(col.Program.Portability);
            projectedBounds.Add(col.Program);
            if (col.Root is not null)
            {
                projectedSyntaxes.Add(col.Root);
            }
        }

        var groupBySyntaxes = new List<SyntaxNode>(select.Syntax.GroupBy.Count);
        foreach (Fragment groupFrag in select.Syntax.GroupBy)
        {
            if (groupFrag.Syntax.Root is { } groupRoot)
            {
                groupBySyntaxes.Add(groupRoot);
            }
        }

        var groupByBounds = new List<ExpressionProgram>(select.Keys.Count);
        foreach (ExpressionProgram keyExpr in select.Keys)
        {
            portabilityItems.Add(keyExpr.Portability);
            groupByBounds.Add(keyExpr);
        }

        var aggregateArgBounds = new List<ExpressionProgram>(select.Aggregates.Count);
        foreach (AggregateSpec agg in select.Aggregates)
        {
            if (agg.Argument is not null)
            {
                portabilityItems.Add(agg.Argument.Portability);
                aggregateArgBounds.Add(agg.Argument);
            }
        }

        if (select.Having is not null)
        {
            portabilityItems.Add(select.Having.Portability);
        }

        var orderDemands = new List<OrderKeyDemand>(select.Order.Count);
        for (int i = 0; i < select.Order.Count; i++)
        {
            OrderKey ok = select.Order[i];
            SyntaxNode? orderSyntax = i < select.Syntax.OrderBy.Count
                ? select.Syntax.OrderBy[i].Expression.Syntax.Root
                : null;
            portabilityItems.Add(ok.Program.Portability);
            orderDemands.Add(new OrderKeyDemand(orderSyntax, ok.Program, ok.Descending, ok.Program.BareField?.Column.Name ?? "expr"));
        }

        SyntaxNode? havingSyntax = select.Syntax.Having?.Syntax.Root;
        PortabilityRequirements combinedPortability = PortabilityRequirements.UnionAll(portabilityItems);
        return new DemandDescriptor(
            OperationName: "SELECT",
            SqlContext: select.Context,
            Portability: combinedPortability,
            FilterSyntax: select.Syntax.Where?.Syntax.Root,
            FilterBound: select.Where,
            ProjectedSyntaxes: projectedSyntaxes,
            ProjectedBounds: projectedBounds,
            Top: select.Top,
            OrderBy: orderDemands,
            Predicate: select.Predicate,
            IsWriteAction: false,
            UpdateMap: updateMap,
            CandidateTextForDiagnostics: select.Source,
            IsGrouped: select.Grouped || select.Aggregates.Count > 0 || select.Keys.Count > 0 || groupBySyntaxes.Count > 0,
            HasHaving: select.Having is not null || havingSyntax is not null,
            SourceCount: select.Sources.Count,
            IsUnionOrCrosstab: select.IsUnion || select.IsCrosstab,
            HasComplexExpansions: select.ComplexExpansions.Count > 0,
            GroupBySyntaxes: groupBySyntaxes.Count > 0 ? groupBySyntaxes : null,
            GroupByBounds: groupByBounds.Count > 0 ? groupByBounds : null,
            HavingSyntax: havingSyntax,
            HavingBound: select.Having,
            AggregateArgumentBounds: aggregateArgBounds.Count > 0 ? aggregateArgBounds : null);
    }
}

/// <summary>
/// Equivalence proof extended with source capability, schema, and link-definition generations
/// (II-14 §17: never a driver-name whitelist).
/// </summary>
public sealed record CandidateProof(
    long ProofId,
    CandidateProofKind Kind,
    SourceAdapterFamily SourceAdapterFamily,
    long CapabilityGeneration,
    long SchemaGeneration,
    long DefinitionGeneration,
    string? QualifiedFilterDescription,
    IReadOnlyList<string> RetainedLocalResiduals,
    IReadOnlyList<PushdownDiscriminator> RejectedDiscriminators,
    IReadOnlyList<string> Reasons,
    string EvidenceCitation)
{
    public bool IsDelegated => Kind is CandidateProofKind.ExactDelegation or CandidateProofKind.SupersetCandidate;

    public bool IsCurrentFor(SourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return binding.CapabilityGeneration == CapabilityGeneration
            && binding.SchemaGeneration == SchemaGeneration
            && binding.DefinitionGeneration == DefinitionGeneration;
    }
}

/// <summary>
/// Proves whether a <see cref="DemandDescriptor"/> can be safely delegated (exactly or as a superset candidate)
/// to a <see cref="SourceBinding"/> without altering Access values, errors, collations, ties, host-call counts,
/// or joined update provenance (II-14 §17, F-170, T-PLAT-32, <c>r-enc-link/pushdown-link-vs-local</c>).
/// </summary>
public static class PushdownEquivalenceChecker
{
    private static readonly HashSet<string> ConversionFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CBool",
        "CByte",
        "CInt",
        "CLng",
        "CSng",
        "CDbl",
        "CCur",
        "CDate",
        "CStr",
        "CVar",
        "CDec",
        "Format",
        "Format$",
        "FormatNumber",
        "FormatCurrency",
        "FormatPercent",
        "FormatDateTime",
        "Val",
        "Str",
        "Str$",
    };

    private static readonly HashSet<string> TextProducingFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CStr",
        "UCase",
        "UCase$",
        "LCase",
        "LCase$",
        "Left",
        "Left$",
        "Right",
        "Right$",
        "Mid",
        "Mid$",
        "Chr",
        "Chr$",
        "ChrW",
        "ChrW$",
        "Str",
        "Str$",
        "Format",
        "Format$",
        "FormatNumber",
        "FormatCurrency",
        "FormatPercent",
        "FormatDateTime",
        "Space",
        "Space$",
        "String",
        "String$",
        "Trim",
        "Trim$",
        "LTrim",
        "LTrim$",
        "RTrim",
        "RTrim$",
    };

    private static readonly HashSet<string> DomainCheckedFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Left",
        "Left$",
        "Right",
        "Right$",
        "Mid",
        "Mid$",
        "Chr",
        "Chr$",
        "ChrW",
        "ChrW$",
        "DateSerial",
        "TimeSerial",
        "Round",
        "Abs",
        "Int",
        "Fix",
        "Sgn",
        "Space",
        "Space$",
        "String",
        "String$",
        "UCase$",
        "LCase$",
        "Trim$",
        "LTrim$",
        "RTrim$",
    };

    private static readonly HashSet<string> HostOrDomainFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DLookup",
        "DCount",
        "DSum",
        "DMin",
        "DMax",
        "DAvg",
        "DFirst",
        "DLast",
        "DStDev",
        "DStDevP",
        "DVar",
        "DVarP",
        "Eval",
        "Nz",
    };

    private static readonly HashSet<string> BuiltinSafeScalarFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsNull",
        "IsEmpty",
        "Len",
        "Int",
        "Fix",
        "Abs",
        "Sgn",
        "Round",
        "UCase",
        "UCase$",
        "LCase",
        "LCase$",
        "Left",
        "Left$",
        "Right",
        "Right$",
        "Mid",
        "Mid$",
        "Chr",
        "Chr$",
        "ChrW",
        "ChrW$",
        "DateSerial",
        "TimeSerial",
        "Space",
        "Space$",
        "String",
        "String$",
        "Trim",
        "Trim$",
        "LTrim",
        "LTrim$",
        "RTrim",
        "RTrim$",
        "IsError",
    };

    private static long s_nextProofId;

    public static CandidateProof Evaluate(DemandDescriptor demand, SourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(demand);
        ArgumentNullException.ThrowIfNull(binding);

        long proofId = Interlocked.Increment(ref s_nextProofId);
        var discriminators = new List<PushdownDiscriminator>();
        var reasons = new List<string>();
        var localResiduals = new List<string>();

        if (binding.IsDisposed || binding.Capabilities.Availability != SourceAdapterAvailability.Available)
        {
            discriminators.Add(PushdownDiscriminator.UnsupportedSourceCapability);
            reasons.Add($"Source binding '{binding.ResolvedSourceIdentity}' is unavailable ({binding.Capabilities.Availability}).");
            return LocalOnlyProof(proofId, binding, discriminators, reasons, ["FullLocalQuery"], "II-14 §17 / T-PLAT-35");
        }

        SourceCapabilities caps = binding.Capabilities;

        // 0. Composite query shapes (multi-source joins, UNION, CROSSTAB, complex multi-value expansions) stay local.
        if (demand.SourceCount > 1 || demand.IsUnionOrCrosstab || demand.HasComplexExpansions)
        {
            discriminators.Add(PushdownDiscriminator.UnsupportedSourceCapability);
            reasons.Add("Multi-source joins, UNION, CROSSTAB, or complex-column queries do not delegate as a single-table source scan (II-14 §17).");
            localResiduals.Add("LocalCompositeQueryPlan");
        }

        // 1. F-170(e): Host functions and domain calls MUST NEVER be delegated or speculatively evaluated.
        if (HasHostOrDomainDependency(demand, out string hostReason))
        {
            discriminators.Add(PushdownDiscriminator.HostFunctionNonDelegable);
            reasons.Add(hostReason);
            localResiduals.Add("HostFunctionLocalEvaluation");
        }

        // 2. F-170(f): Joined-result update provenance (UpdateMap) before any remote mutation delegation.
        if (demand.IsWriteAction)
        {
            if (demand.UpdateMap is not { } umap)
            {
                discriminators.Add(PushdownDiscriminator.JoinedUpdateProvenance);
                reasons.Add("Action operation lacks a bound LinkedUpdateMap.");
                localResiduals.Add("LocalUpdateMapResolution");
            }
            else if (umap.SchemaGeneration != binding.SchemaGeneration || umap.CapabilityGeneration != binding.CapabilityGeneration)
            {
                discriminators.Add(PushdownDiscriminator.SchemaOrCapabilityStale);
                reasons.Add("UpdateMap schema or capability generation does not match current SourceBinding.");
                localResiduals.Add("RebindUpdateMap");
            }
            else if (!umap.CanDelegateBulkMutation(out PushdownDiscriminator? udisc, out string? ureason))
            {
                discriminators.Add(udisc!.Value);
                reasons.Add(ureason!);
                localResiduals.Add("LocalOccurrenceTargetResolution");
            }
        }

        // 3. Projection capabilities, F-170(d) conversions, text comparisons, and erroring projections.
        bool hasErroringProjection = false;
        if (demand.ProjectedSyntaxes is not null)
        {
            if (demand.ProjectedSyntaxes.Count > 0 && !caps.Projection.SupportsColumnProjection)
            {
                AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                reasons.Add("Source does not support column projection.");
                localResiduals.Add("LocalProjection");
            }

            foreach (SyntaxNode proj in demand.ProjectedSyntaxes)
            {
                if (!caps.Projection.SupportsExpressionProjection && proj.Kind is not (SyntaxKind.Name or SyntaxKind.Star))
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add("Source does not support expression projection; evaluate projected expressions locally (II-14 §17).");
                    localResiduals.Add("LocalExpressionProjection");
                }

                if (ContainsTextOrTypeConversion(proj, out string convName))
                {
                    hasErroringProjection = true;
                    if (!caps.Projection.PreservesConversionPrecision
                        || !caps.Projection.QualifiedConversionLcids.Contains(demand.SqlContext.Lcid))
                    {
                        AddUnique(discriminators, PushdownDiscriminator.TextConversionLocaleOrPrecision);
                        reasons.Add($"Projection conversion '{convName}' cannot be delegated: source locale/precision for LCID {demand.SqlContext.Lcid} is not qualified (F-170(d)).");
                        localResiduals.Add($"LocalProjection:{convName}");
                    }
                }
                else if (ContainsPotentiallyErroringEvaluation(proj))
                {
                    hasErroringProjection = true;
                }

                InspectExpressionSyntaxForEquivalence(proj, demand.SqlContext, binding, discriminators, reasons, localResiduals, isFilterClause: false);
            }
        }
        if (demand.ProjectedBounds is not null)
        {
            if (demand.ProjectedBounds.Count > 0 && !caps.Projection.SupportsColumnProjection)
            {
                AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                reasons.Add("Source does not support column projection.");
                localResiduals.Add("LocalProjection");
            }

            foreach (ExpressionProgram projBound in demand.ProjectedBounds)
            {
                if (projBound.Portability.IsNonPortable || projBound.BoundHostFunctions.Count > 0 || projBound.UsesDomainFunctions)
                {
                    AddUnique(discriminators, PushdownDiscriminator.HostFunctionNonDelegable);
                    reasons.Add("Projected expression contains non-delegable host or domain function (F-170(e)).");
                    localResiduals.Add("LocalHostProjection");
                }
                if (projBound.UsesSubqueries)
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add("Projected expression contains an embedded subquery and is not delegated to a single-table source scan.");
                    localResiduals.Add("LocalProjectionSubquery");
                }
            }
        }

        // 3b. DISTINCT / DISTINCTROW / GROUP BY / HAVING require exact collation, Null three-valued logic,
        // and empty-vs-Null distinction (II-14 §17, r-enc-link/pushdown-link-vs-local q6_LK/q7_LK).
        bool hasGroupBySyntax = demand.GroupBySyntaxes is { Count: > 0 };
        bool hasHavingClause = demand.HasHaving || demand.HavingSyntax is not null || demand.HavingBound is not null;
        bool isGroupedDemand = demand.IsGrouped || hasGroupBySyntax || (demand.GroupByBounds is { Count: > 0 });
        bool isDistinctOrGrouped = demand.Predicate is SelectPredicate.Distinct or SelectPredicate.DistinctRow
            || isGroupedDemand
            || hasHavingClause;
        if (isDistinctOrGrouped)
        {
            if (!caps.Filter.NullPropagationMatchesThreeValuedLogic || !caps.Scan.DistinguishesEmptyTextFromNull)
            {
                AddUnique(discriminators, PushdownDiscriminator.NullOrLikeSemanticsUnproven);
                reasons.Add("DISTINCT or grouped aggregation cannot be delegated without proven Null and empty-text semantics (II-14 §17).");
                localResiduals.Add("LocalDistinctOrGroup");
            }
            if ((isGroupedDemand || hasHavingClause)
                && (binding.AdapterFamily != SourceAdapterFamily.NativeAccess || !caps.Projection.SupportsExpressionProjection))
            {
                AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                reasons.Add("Remote grouped aggregation / HAVING is not proven equivalent outside qualified native source capability (II-14 §17, r-enc-link/pushdown-link-vs-local q7_LK).");
                localResiduals.Add("LocalGroupedAggregation");
            }

            bool hasNoClauseSyntax = (demand.ProjectedSyntaxes is null || demand.ProjectedSyntaxes.Count == 0)
                && !hasGroupBySyntax
                && demand.HavingSyntax is null;
            bool hasTextColumn = hasNoClauseSyntax
                || (demand.ProjectedSyntaxes?.Any(p => p.Kind == SyntaxKind.Star || InvolvesTextOperand(p, binding.Schema)) ?? false)
                || (demand.ProjectedBounds?.Any(ExpressionProgramInvolvesText) ?? false)
                || (demand.GroupBySyntaxes?.Any(g => InvolvesTextOperand(g, binding.Schema)) ?? false)
                || (demand.GroupByBounds?.Any(ExpressionProgramInvolvesText) ?? false)
                || (demand.HavingSyntax is not null && InvolvesTextOperand(demand.HavingSyntax, binding.Schema))
                || (demand.HavingBound is not null && ExpressionProgramInvolvesText(demand.HavingBound));
            if (hasTextColumn && !IsTextCollationCompatible(demand.SqlContext, caps.Filter))
            {
                AddUnique(discriminators, PushdownDiscriminator.CollationMismatch);
                reasons.Add("DISTINCT / GROUP BY / HAVING text equivalence cannot be delegated under incompatible remote collation (II-14 §17, r-enc-link/pushdown-link-vs-local q6_LK/q7_LK).");
                localResiduals.Add("LocalDistinctOrGroupCollation");
            }

            if (demand.GroupBySyntaxes is not null)
            {
                foreach (SyntaxNode groupSyntax in demand.GroupBySyntaxes)
                {
                    if (ContainsTextOrTypeConversion(groupSyntax, out string convName)
                        && (!caps.Projection.PreservesConversionPrecision
                            || !caps.Projection.QualifiedConversionLcids.Contains(demand.SqlContext.Lcid)))
                    {
                        AddUnique(discriminators, PushdownDiscriminator.TextConversionLocaleOrPrecision);
                        reasons.Add($"GROUP BY conversion '{convName}' cannot be delegated: source locale/precision for LCID {demand.SqlContext.Lcid} is not qualified (F-170(d)).");
                        localResiduals.Add($"LocalGroupByConversion:{convName}");
                    }
                    if (ContainsPotentiallyErroringEvaluation(groupSyntax) && !caps.Filter.PreservesShortCircuitAndErrorOrder)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.ExpressionDemandAndErrorOrder);
                        reasons.Add("GROUP BY contains potentially-erroring expression and source does not guarantee Access error demand order (F-170(b)).");
                        localResiduals.Add("LocalGroupByErrorOrder");
                    }
                    InspectExpressionSyntaxForEquivalence(groupSyntax, demand.SqlContext, binding, discriminators, reasons, localResiduals, isFilterClause: false);
                }
            }

            if (demand.GroupByBounds is not null)
            {
                foreach (ExpressionProgram groupBound in demand.GroupByBounds)
                {
                    if (groupBound.Portability.IsNonPortable || groupBound.BoundHostFunctions.Count > 0 || groupBound.UsesDomainFunctions)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.HostFunctionNonDelegable);
                        reasons.Add("GROUP BY expression invokes a host or domain function and must remain local (F-170(e)).");
                        localResiduals.Add("LocalGroupByHost");
                    }
                    if (groupBound.UsesSubqueries)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                        reasons.Add("GROUP BY expression contains an embedded subquery and is not delegated to a single-table source scan.");
                        localResiduals.Add("LocalGroupBySubquery");
                    }
                    foreach (ColumnBinding cb in groupBound.Fields)
                    {
                        if (!caps.Filter.SupportedNativeTypes.Contains(cb.Column.TypeCode))
                        {
                            AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                            reasons.Add($"GROUP BY field '{cb.Column.Name}' (native type {cb.Column.TypeCode}) is outside source supported types.");
                            localResiduals.Add($"LocalGroupByField:{cb.Column.Name}");
                        }
                    }
                }
            }

            if (demand.AggregateArgumentBounds is not null)
            {
                foreach (ExpressionProgram aggArg in demand.AggregateArgumentBounds)
                {
                    if (aggArg.Portability.IsNonPortable || aggArg.BoundHostFunctions.Count > 0 || aggArg.UsesDomainFunctions)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.HostFunctionNonDelegable);
                        reasons.Add("Aggregate argument invokes a host or domain function and must remain local (F-170(e)).");
                        localResiduals.Add("LocalAggregateArgHost");
                    }
                    if (aggArg.UsesSubqueries)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                        reasons.Add("Aggregate argument contains an embedded subquery and is not delegated to a single-table source scan.");
                        localResiduals.Add("LocalAggregateArgSubquery");
                    }
                    foreach (ColumnBinding cb in aggArg.Fields)
                    {
                        if (!caps.Filter.SupportedNativeTypes.Contains(cb.Column.TypeCode))
                        {
                            AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                            reasons.Add($"Aggregate argument field '{cb.Column.Name}' (native type {cb.Column.TypeCode}) is outside source supported types.");
                            localResiduals.Add($"LocalAggregateArgField:{cb.Column.Name}");
                        }
                    }
                }
            }

            if (demand.HavingBound is { } havingBound)
            {
                if (havingBound.Portability.IsNonPortable || havingBound.BoundHostFunctions.Count > 0 || havingBound.UsesDomainFunctions)
                {
                    AddUnique(discriminators, PushdownDiscriminator.HostFunctionNonDelegable);
                    reasons.Add("HAVING expression invokes a host or domain function and must remain local (F-170(e)).");
                    localResiduals.Add("LocalHavingHost");
                }
                if (havingBound.UsesSubqueries)
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add("HAVING expression contains an embedded subquery and is not delegated to a single-table source scan.");
                    localResiduals.Add("LocalHavingSubquery");
                }
                foreach (ColumnBinding cb in havingBound.Fields)
                {
                    if (!caps.Filter.SupportedNativeTypes.Contains(cb.Column.TypeCode))
                    {
                        AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                        reasons.Add($"HAVING field '{cb.Column.Name}' (native type {cb.Column.TypeCode}) is outside source supported types.");
                        localResiduals.Add($"LocalHavingField:{cb.Column.Name}");
                    }
                }
            }

            if (demand.HavingSyntax is { } havingSyntax)
            {
                if (ContainsTextOrTypeConversion(havingSyntax, out string convName)
                    && (!caps.Projection.PreservesConversionPrecision
                        || !caps.Projection.QualifiedConversionLcids.Contains(demand.SqlContext.Lcid)))
                {
                    AddUnique(discriminators, PushdownDiscriminator.TextConversionLocaleOrPrecision);
                    reasons.Add($"HAVING conversion '{convName}' cannot be delegated: source locale/precision for LCID {demand.SqlContext.Lcid} is not qualified (F-170(d)).");
                    localResiduals.Add($"LocalHavingConversion:{convName}");
                }
                if (ContainsPotentiallyErroringEvaluation(havingSyntax) && !caps.Filter.PreservesShortCircuitAndErrorOrder)
                {
                    AddUnique(discriminators, PushdownDiscriminator.ExpressionDemandAndErrorOrder);
                    reasons.Add("HAVING contains potentially-erroring expression and source does not guarantee Access short-circuit/error demand order (F-170(b)).");
                    localResiduals.Add("LocalHavingErrorOrder");
                }
                InspectExpressionSyntaxForEquivalence(havingSyntax, demand.SqlContext, binding, discriminators, reasons, localResiduals, isFilterClause: false);
            }
        }

        // 4. Inspect candidate filter predicate against F-170(a), (b), (d), (e) and Null/LIKE rules.
        int preFilterDiscriminatorCount = discriminators.Count;
        string? supersetDescription = null;
        if (demand.FilterSyntax is not null || demand.FilterBound is not null)
        {
            if (!caps.Filter.SupportsCandidateFilter)
            {
                discriminators.Add(PushdownDiscriminator.UnsupportedSourceCapability);
                reasons.Add("Source filter capability is disabled.");
                localResiduals.Add("LocalWhereFilter");
            }
            else
            {
                InspectFilterNode(
                    demand.FilterSyntax,
                    demand.FilterBound,
                    demand.SqlContext,
                    binding,
                    hasErroringProjection,
                    discriminators,
                    reasons,
                    localResiduals);

                // F-170 / II-14 §17: If the full WHERE failed ONLY inside the filter step and the query is an
                // unordered, ungrouped, non-DISTINCT, non-write read without an error-sensitive projection suppressible
                // by remote filtering, check if a left-to-right AND prefix is provably safe as a SupersetCandidate.
                if (discriminators.Count > preFilterDiscriminatorCount
                    && preFilterDiscriminatorCount == 0
                    && demand.FilterSyntax is not null
                    && !demand.IsWriteAction
                    && demand.Top is null
                    && (demand.OrderBy is null || demand.OrderBy.Count == 0)
                    && !isDistinctOrGrouped
                    && !(hasErroringProjection && !caps.Filter.PreservesShortCircuitAndErrorOrder)
                    && TryBuildLeftPrefixSupersetCandidate(
                        demand.FilterSyntax,
                        demand.SqlContext,
                        binding,
                        hasErroringProjection,
                        demandHasHostOrDomainCall: HasHostOrDomainDependency(demand, out _),
                        out int delegatedConjunctCount,
                        out IReadOnlyList<string> residualConjuncts))
                {
                    discriminators.Clear();
                    reasons.Clear();
                    localResiduals.Clear();
                    foreach (string r in residualConjuncts)
                    {
                        localResiduals.Add(r);
                    }
                    supersetDescription = $"LeftPrefixAnd({delegatedConjunctCount} conjunct(s)) of {demand.CandidateTextForDiagnostics ?? demand.OperationName}";
                }
            }
        }

        // 5. F-170(c): TOP ... ORDER BY cutoff & tie equivalence + sort collation / Null order.
        if (demand.Top is not null || (demand.OrderBy is not null && demand.OrderBy.Count > 0))
        {
            InspectOrderingAndTop(demand, binding, discriminators, reasons, localResiduals);
            if (discriminators.Count > 0 && supersetDescription is not null)
            {
                supersetDescription = null;
            }
        }

        if (discriminators.Count > 0)
        {
            return LocalOnlyProof(
                proofId,
                binding,
                discriminators,
                reasons,
                localResiduals.Count > 0 ? localResiduals : ["FullLocalEvaluation"],
                "II-14 §17 F-170; r-enc-link/pushdown-link-vs-local");
        }

        bool isSuperset = supersetDescription is not null;
        CandidateProofKind kind = isSuperset
            ? CandidateProofKind.SupersetCandidate
            : CandidateProofKind.ExactDelegation;

        string? qualifiedDesc = supersetDescription ?? demand.CandidateTextForDiagnostics ?? demand.OperationName;
        IReadOnlyList<string> proofReasons = isSuperset
            ? ["Safe left-prefix AND superset filter delegated; remaining conjuncts retained locally in serial demand order (II-14 §17, F-170)."]
            : ["All F-170 equivalence checks satisfied for source capability and schema generations."];

        return new CandidateProof(
            proofId,
            kind,
            binding.AdapterFamily,
            binding.CapabilityGeneration,
            binding.SchemaGeneration,
            binding.DefinitionGeneration,
            qualifiedDesc,
            localResiduals,
            Array.Empty<PushdownDiscriminator>(),
            proofReasons,
            "II-14 §17 F-170; r-enc-link/pushdown-link-vs-local");
    }

    /// <summary>
    /// Evaluate a bound <see cref="BoundSelect"/> against <paramref name="binding"/> (convenience bridge
    /// for <c>CalcDb.Sql</c> planners).
    /// </summary>
    public static CandidateProof EvaluateSelect(
        BoundSelect select,
        SourceBinding binding,
        LinkedUpdateMap? updateMap = null)
    {
        ArgumentNullException.ThrowIfNull(select);
        ArgumentNullException.ThrowIfNull(binding);
        return Evaluate(DemandDescriptor.FromSelect(select, updateMap), binding);
    }

    private static bool HasHostOrDomainDependency(DemandDescriptor demand, out string reason)
    {
        if (demand.Portability is { IsNonPortable: true } port)
        {
            string hosts = port.RequiredHostIdentities.Count > 0
                ? string.Join(", ", port.RequiredHostIdentities)
                : "unresolved-dynamic";
            reason = $"Operation requires non-portable host context ({hosts}) and must stay on the local admitted caller (F-170(e)).";
            return true;
        }
        if (demand.FilterBound is { } fb && (fb.Portability.IsNonPortable || fb.BoundHostFunctions.Count > 0 || fb.UsesDomainFunctions))
        {
            reason = "Filter expression invokes a host or domain function and must stay on the local admitted caller (F-170(e)).";
            return true;
        }
        if (demand.FilterSyntax is not null && ContainsHostOrUnknownCall(demand.FilterSyntax, out string callName))
        {
            reason = $"Filter expression calls '{callName}', which requires local host/domain admission (F-170(e)).";
            return true;
        }
        if (demand.ProjectedBounds is not null)
        {
            foreach (ExpressionProgram projBound in demand.ProjectedBounds)
            {
                if (projBound.Portability.IsNonPortable || projBound.BoundHostFunctions.Count > 0 || projBound.UsesDomainFunctions)
                {
                    reason = "Projected expression invokes a host or domain function and must stay on the local admitted caller (F-170(e)).";
                    return true;
                }
            }
        }
        if (demand.ProjectedSyntaxes is not null)
        {
            foreach (SyntaxNode proj in demand.ProjectedSyntaxes)
            {
                if (ContainsHostOrUnknownCall(proj, out string projCall))
                {
                    reason = $"Projected expression calls '{projCall}', which requires local host/domain admission (F-170(e)).";
                    return true;
                }
            }
        }
        if (demand.GroupByBounds is not null)
        {
            foreach (ExpressionProgram groupBound in demand.GroupByBounds)
            {
                if (groupBound.Portability.IsNonPortable || groupBound.BoundHostFunctions.Count > 0 || groupBound.UsesDomainFunctions)
                {
                    reason = "GROUP BY expression invokes a host or domain function and must stay on the local admitted caller (F-170(e)).";
                    return true;
                }
            }
        }
        if (demand.GroupBySyntaxes is not null)
        {
            foreach (SyntaxNode groupSyntax in demand.GroupBySyntaxes)
            {
                if (ContainsHostOrUnknownCall(groupSyntax, out string groupCall))
                {
                    reason = $"GROUP BY expression calls '{groupCall}', which requires local host/domain admission (F-170(e)).";
                    return true;
                }
            }
        }
        if (demand.AggregateArgumentBounds is not null)
        {
            foreach (ExpressionProgram aggArg in demand.AggregateArgumentBounds)
            {
                if (aggArg.Portability.IsNonPortable || aggArg.BoundHostFunctions.Count > 0 || aggArg.UsesDomainFunctions)
                {
                    reason = "Aggregate argument invokes a host or domain function and must stay on the local admitted caller (F-170(e)).";
                    return true;
                }
            }
        }
        if (demand.HavingBound is { } hb && (hb.Portability.IsNonPortable || hb.BoundHostFunctions.Count > 0 || hb.UsesDomainFunctions))
        {
            reason = "HAVING expression invokes a host or domain function and must stay on the local admitted caller (F-170(e)).";
            return true;
        }
        if (demand.HavingSyntax is not null && ContainsHostOrUnknownCall(demand.HavingSyntax, out string havingCall))
        {
            reason = $"HAVING expression calls '{havingCall}', which requires local host/domain admission (F-170(e)).";
            return true;
        }
        if (demand.OrderBy is not null)
        {
            foreach (OrderKeyDemand key in demand.OrderBy)
            {
                if (key.Bound is { } kb && (kb.Portability.IsNonPortable || kb.BoundHostFunctions.Count > 0 || kb.UsesDomainFunctions))
                {
                    reason = $"ORDER BY key '{key.Label}' invokes a host or domain function and must stay on the local admitted caller (F-170(e)).";
                    return true;
                }
                if (key.Syntax is not null && ContainsHostOrUnknownCall(key.Syntax, out string orderCall))
                {
                    reason = $"ORDER BY key '{key.Label}' calls '{orderCall}', which requires local host/domain admission (F-170(e)).";
                    return true;
                }
            }
        }
        reason = string.Empty;
        return false;
    }

    private static void InspectFilterNode(
        SyntaxNode? syntax,
        ExpressionProgram? bound,
        ExpressionContext context,
        SourceBinding binding,
        bool projectionHasErroringEval,
        List<PushdownDiscriminator> discriminators,
        List<string> reasons,
        List<string> localResiduals)
    {
        CandidateFilterCapability filterCap = binding.Capabilities.Filter;

        if (!filterCap.NullPropagationMatchesThreeValuedLogic)
        {
            AddUnique(discriminators, PushdownDiscriminator.NullOrLikeSemanticsUnproven);
            reasons.Add("Source Null three-valued logic is not proven equivalent to Access SQL.");
            localResiduals.Add("LocalNullThreeValuedFilter");
        }

        // II-14 §17: A candidate filter must not remove an observable evaluation (e.g. a SELECT conversion error
        // like CLng(N) in r-enc-link/pushdown-link-vs-local or 1/Amount) unless error order is explicitly proven equivalent.
        if (projectionHasErroringEval && !filterCap.PreservesShortCircuitAndErrorOrder)
        {
            AddUnique(discriminators, PushdownDiscriminator.ExpressionDemandAndErrorOrder);
            reasons.Add("Candidate filter could omit rows whose projected conversion or arithmetic raises an observable local error (II-14 §17, F-170(b)).");
            localResiduals.Add("LocalErrorPreservingEval");
        }

        // Always check bound fields and host portability even if FilterSyntax is omitted.
        if (bound is not null)
        {
            if (bound.Portability.IsNonPortable || bound.BoundHostFunctions.Count > 0 || bound.UsesDomainFunctions)
            {
                AddUnique(discriminators, PushdownDiscriminator.HostFunctionNonDelegable);
                reasons.Add("Bound filter invokes a host or domain function and must remain local (F-170(e)).");
                localResiduals.Add("LocalHostFilter");
            }
            if (bound.UsesSubqueries)
            {
                AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                reasons.Add("Bound filter contains an embedded subquery and is not delegated to a single-table source scan.");
                localResiduals.Add("LocalFilterSubquery");
            }

            foreach (ColumnBinding cb in bound.Fields)
            {
                if (!filterCap.SupportedNativeTypes.Contains(cb.Column.TypeCode))
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add($"Field '{cb.Column.Name}' (native type {cb.Column.TypeCode}) is outside source filter supported types.");
                    localResiduals.Add($"LocalFilterField:{cb.Column.Name}");
                }
            }

            if (syntax is null)
            {
                AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                reasons.Add("Bound filter lacks syntax AST proof for F-170 equivalence verification.");
                localResiduals.Add("LocalUnprovenBoundFilter");
                return;
            }
        }

        if (syntax is null)
        {
            return;
        }

        InspectExpressionSyntaxForEquivalence(syntax, context, binding, discriminators, reasons, localResiduals);

        // If the predicate itself contains any potentially-erroring operation (division, modulo, power, conversion),
        // require PreservesShortCircuitAndErrorOrder (F-170(b): Amount <> 0 AND 1/Amount > 2).
        if (ContainsPotentiallyErroringEvaluation(syntax) && !filterCap.PreservesShortCircuitAndErrorOrder)
        {
            AddUnique(discriminators, PushdownDiscriminator.ExpressionDemandAndErrorOrder);
            reasons.Add("Filter contains potentially-erroring division or conversion expression and source does not guarantee Access short-circuit/error demand order (F-170(b)).");
            localResiduals.Add("LocalOrderedDemandPredicate");
        }
    }

    private static bool TryBuildLeftPrefixSupersetCandidate(
        SyntaxNode filterSyntax,
        ExpressionContext context,
        SourceBinding binding,
        bool hasErroringProjection,
        bool demandHasHostOrDomainCall,
        out int delegatedConjunctCount,
        out IReadOnlyList<string> residualConjuncts)
    {
        var conjuncts = new List<SyntaxNode>();
        FlattenLeftToRightAnd(filterSyntax, conjuncts);
        if (conjuncts.Count <= 1)
        {
            delegatedConjunctCount = 0;
            residualConjuncts = Array.Empty<string>();
            return false;
        }

        // Only a contiguous left-to-right prefix of conjuncts can be pushed without skipping earlier serial errors/host calls;
        // under Access 3-valued logic, Null AND rhs still evaluates rhs (surfacing errors and calling host UDFs, F-170(b)/(e)).
        CandidateFilterCapability filterCap = binding.Capabilities.Filter;
        SourceSchema schema = binding.Schema;
        if (!filterCap.NullPropagationMatchesThreeValuedLogic)
        {
            delegatedConjunctCount = 0;
            residualConjuncts = Array.Empty<string>();
            return false;
        }
        bool anyHostCall = demandHasHostOrDomainCall || conjuncts.Any(static c => ContainsHostOrUnknownCall(c, out _));
        bool anyErrorSensitive = hasErroringProjection || conjuncts.Any(ContainsPotentiallyErroringEvaluation);
        if (!filterCap.PreservesShortCircuitAndErrorOrder && (anyErrorSensitive || anyHostCall))
        {
            delegatedConjunctCount = 0;
            residualConjuncts = Array.Empty<string>();
            return false;
        }

        int safePrefix = 0;
        for (int i = 0; i < conjuncts.Count; i++)
        {
            SyntaxNode c = conjuncts[i];
            if (ContainsHostOrUnknownCall(c, out _))
            {
                break;
            }
            if (ContainsPotentiallyErroringEvaluation(c) && !filterCap.PreservesShortCircuitAndErrorOrder)
            {
                break;
            }
            if (!AllColumnsResolvedAndSupported(c, schema, filterCap))
            {
                break;
            }
            var subDisc = new List<PushdownDiscriminator>();
            var subReasons = new List<string>();
            var subRes = new List<string>();
            InspectExpressionSyntaxForEquivalence(c, context, binding, subDisc, subReasons, subRes);
            if (subDisc.Count > 0)
            {
                break;
            }
            safePrefix++;
        }

        if (safePrefix == 0 || safePrefix == conjuncts.Count)
        {
            delegatedConjunctCount = 0;
            residualConjuncts = Array.Empty<string>();
            return false;
        }

        // Access 3VL (F-170(b)/(e)): if any residual conjunct or projection is error-sensitive or invokes a host/domain
        // function, a pushed prefix conjunct P MUST either never evaluate to Null (all referenced columns proven NOT NULL
        // in SourceSchema and P cannot produce Null on non-null inputs) or explicitly retain Null rows via (P0 OR col IS NULL).
        bool residualSensitive = hasErroringProjection || demandHasHostOrDomainCall;
        if (!residualSensitive)
        {
            for (int i = safePrefix; i < conjuncts.Count; i++)
            {
                if (ContainsPotentiallyErroringEvaluation(conjuncts[i]) || ContainsHostOrUnknownCall(conjuncts[i], out _))
                {
                    residualSensitive = true;
                    break;
                }
            }
        }
        if (residualSensitive)
        {
            int nullSafePrefix = 0;
            for (int i = 0; i < safePrefix; i++)
            {
                if (!IsProvenNonNullOrNullRetainingPredicate(conjuncts[i], schema, filterCap.SupportsNullPredicates))
                {
                    break;
                }
                nullSafePrefix++;
            }
            safePrefix = nullSafePrefix;
            if (safePrefix == 0)
            {
                delegatedConjunctCount = 0;
                residualConjuncts = Array.Empty<string>();
                return false;
            }
        }

        var residuals = new List<string>(conjuncts.Count - safePrefix);
        for (int i = safePrefix; i < conjuncts.Count; i++)
        {
            residuals.Add($"LocalResidualConjunct[{i}]:{conjuncts[i].Kind}");
        }
        delegatedConjunctCount = safePrefix;
        residualConjuncts = residuals;
        return true;
    }

    private static bool AllColumnsResolvedAndSupported(SyntaxNode node, SourceSchema schema, CandidateFilterCapability filterCap)
    {
        if (node.Kind == SyntaxKind.Name && node.Text is { } name)
        {
            string bare = ExtractBareColumnName(name);
            if (!schema.TryGetColumn(bare, out SourceColumnSchema? col) || col is null)
            {
                return false;
            }
            if (!filterCap.SupportedNativeTypes.Contains(col.LocalNativeType))
            {
                return false;
            }
        }
        if (node.Left is not null && !AllColumnsResolvedAndSupported(node.Left, schema, filterCap))
        {
            return false;
        }
        if (node.Right is not null && !AllColumnsResolvedAndSupported(node.Right, schema, filterCap))
        {
            return false;
        }
        foreach (SyntaxNode item in node.Items)
        {
            if (!AllColumnsResolvedAndSupported(item, schema, filterCap))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsProvenNonNullOrNullRetainingPredicate(SyntaxNode node, SourceSchema schema, bool supportsNullPredicates)
    {
        if (IsProvenNonNullPredicate(node, schema))
        {
            return true;
        }
        if (!supportsNullPredicates)
        {
            return false;
        }
        // Explicitly null-retaining disjunction: (P) OR (col IS NULL) covering every nullable column referenced by P.
        var disjuncts = new List<SyntaxNode>();
        FlattenOr(node, disjuncts);
        if (disjuncts.Count < 2)
        {
            return false;
        }
        var coveredNullableColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var otherBranches = new List<SyntaxNode>();
        foreach (SyntaxNode d in disjuncts)
        {
            if (d is { Kind: SyntaxKind.IsNull, Negated: false, Left: { Kind: SyntaxKind.Name, Text: { } colName } })
            {
                string bare = ExtractBareColumnName(colName);
                if (schema.TryGetColumn(bare, out SourceColumnSchema? col) && col is not null)
                {
                    coveredNullableColumns.Add(col.ExternalName);
                    continue;
                }
            }
            otherBranches.Add(d);
        }
        if (coveredNullableColumns.Count == 0 || otherBranches.Count == 0)
        {
            return false;
        }
        foreach (SyntaxNode branch in otherBranches)
        {
            if (!IsSimpleNonNullGivenNotNullColumns(branch, schema, coveredNullableColumns))
            {
                return false;
            }
        }
        return true;
    }

    private static void FlattenOr(SyntaxNode node, List<SyntaxNode> disjuncts)
    {
        if (node.Kind == SyntaxKind.Binary && node.Operation == ScalarOperation.Or && node.Left is not null && node.Right is not null)
        {
            FlattenOr(node.Left, disjuncts);
            FlattenOr(node.Right, disjuncts);
            return;
        }
        disjuncts.Add(node);
    }

    private static bool IsProvenNonNullPredicate(SyntaxNode node, SourceSchema schema) =>
        IsSimpleNonNullGivenNotNullColumns(node, schema, coveredNullableColumns: null);

    private static bool IsSimpleNonNullGivenNotNullColumns(
        SyntaxNode node,
        SourceSchema schema,
        HashSet<string>? coveredNullableColumns)
    {
        switch (node.Kind)
        {
            case SyntaxKind.IsNull:
                return true;

            case SyntaxKind.Unary when node.Operation == ScalarOperation.Not && node.Left is not null:
                return IsSimpleNonNullGivenNotNullColumns(node.Left, schema, coveredNullableColumns);

            case SyntaxKind.Binary when node.Operation is ScalarOperation.And or ScalarOperation.Or:
                return node.Left is not null
                    && node.Right is not null
                    && IsSimpleNonNullGivenNotNullColumns(node.Left, schema, coveredNullableColumns)
                    && IsSimpleNonNullGivenNotNullColumns(node.Right, schema, coveredNullableColumns);

            case SyntaxKind.Binary when node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual
                or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual:
                return node.Left is not null
                    && node.Right is not null
                    && IsSimplePushableNonNullScalar(node.Left, schema, coveredNullableColumns)
                    && IsSimplePushableNonNullScalar(node.Right, schema, coveredNullableColumns);

            case SyntaxKind.Between:
                return node.Left is not null
                    && node.Items.Count == 2
                    && IsSimplePushableNonNullScalar(node.Left, schema, coveredNullableColumns)
                    && IsSimplePushableNonNullScalar(node.Items[0], schema, coveredNullableColumns)
                    && IsSimplePushableNonNullScalar(node.Items[1], schema, coveredNullableColumns);

            case SyntaxKind.In:
                return node.Left is not null
                    && node.Items.Count > 0
                    && IsSimplePushableNonNullScalar(node.Left, schema, coveredNullableColumns)
                    && node.Items.All(item => IsSimplePushableNonNullScalar(item, schema, coveredNullableColumns));

            case SyntaxKind.Like:
                return node.Left is not null
                    && node.Right is not null
                    && IsSimplePushableNonNullScalar(node.Left, schema, coveredNullableColumns)
                    && IsSimplePushableNonNullScalar(node.Right, schema, coveredNullableColumns);

            default:
                return false;
        }
    }

    private static bool IsSimplePushableNonNullScalar(
        SyntaxNode node,
        SourceSchema schema,
        HashSet<string>? coveredNullableColumns)
    {
        switch (node.Kind)
        {
            case SyntaxKind.Literal:
                return node.Literal != LiteralKind.Null;

            case SyntaxKind.Name when node.Text is { } name:
                string bare = ExtractBareColumnName(name);
                if (!schema.TryGetColumn(bare, out SourceColumnSchema? col) || col is null)
                {
                    return false;
                }
                return !col.SqlType.Nullable
                    || (coveredNullableColumns is not null && coveredNullableColumns.Contains(col.ExternalName));

            case SyntaxKind.Unary when node.Operation == ScalarOperation.Negate && node.Left is not null:
                return IsSimplePushableNonNullScalar(node.Left, schema, coveredNullableColumns);

            case SyntaxKind.Binary when node.Operation is ScalarOperation.Add or ScalarOperation.Subtract or ScalarOperation.Multiply or ScalarOperation.Concatenate:
                return node.Left is not null
                    && node.Right is not null
                    && IsSimplePushableNonNullScalar(node.Left, schema, coveredNullableColumns)
                    && IsSimplePushableNonNullScalar(node.Right, schema, coveredNullableColumns);

            default:
                return false;
        }
    }

    private static void FlattenLeftToRightAnd(SyntaxNode node, List<SyntaxNode> conjuncts)
    {
        if (node.Kind == SyntaxKind.Binary && node.Operation == ScalarOperation.And && node.Left is not null && node.Right is not null)
        {
            FlattenLeftToRightAnd(node.Left, conjuncts);
            FlattenLeftToRightAnd(node.Right, conjuncts);
            return;
        }
        conjuncts.Add(node);
    }

    private static void InspectExpressionSyntaxForEquivalence(
        SyntaxNode node,
        ExpressionContext context,
        SourceBinding binding,
        List<PushdownDiscriminator> discriminators,
        List<string> reasons,
        List<string> localResiduals,
        bool isFilterClause = true)
    {
        CandidateFilterCapability filterCap = binding.Capabilities.Filter;

        switch (node.Kind)
        {
            case SyntaxKind.Name when node.Text is { } name:
                string bareName = ExtractBareColumnName(name);
                if (!binding.Schema.TryGetColumn(bareName, out SourceColumnSchema? schemaCol) || schemaCol is null)
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add($"Column '{name}' is not present in bound source schema '{binding.Schema.SourceTableName}'.");
                    localResiduals.Add($"LocalUnknownColumn:{bareName}");
                }
                else if (!filterCap.SupportedNativeTypes.Contains(schemaCol.LocalNativeType))
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add(isFilterClause
                        ? $"Field '{schemaCol.ExternalName}' (native type {schemaCol.LocalNativeType}) is outside source filter supported types."
                        : $"Field '{schemaCol.ExternalName}' (native type {schemaCol.LocalNativeType}) is outside source supported types.");
                    localResiduals.Add(isFilterClause
                        ? $"LocalFilterField:{schemaCol.ExternalName}"
                        : $"LocalClauseField:{schemaCol.ExternalName}");
                }
                break;

            case SyntaxKind.Like:
                bool ansi92Like = context.Ansi92Like || node.Alike;
                if (filterCap.LikeDialect == SourceLikeDialect.Unknown
                    || (ansi92Like && filterCap.LikeDialect != SourceLikeDialect.AccessAnsi92)
                    || (!ansi92Like && filterCap.LikeDialect != SourceLikeDialect.AccessAnsi89))
                {
                    AddUnique(discriminators, PushdownDiscriminator.NullOrLikeSemanticsUnproven);
                    reasons.Add($"Source LIKE dialect ({filterCap.LikeDialect}) does not match local ANSI-92={ansi92Like} LIKE semantics.");
                    localResiduals.Add("LocalLikeFilter");
                }
                if (!IsTextCollationCompatible(context, binding.Capabilities.Filter))
                {
                    AddUnique(discriminators, PushdownDiscriminator.CollationMismatch);
                    reasons.Add("LIKE text collation does not match local Access collation (F-170(a)).");
                    localResiduals.Add("LocalCollationLikeFilter");
                }
                break;

            case SyntaxKind.IsNull:
                if (!filterCap.SupportsNullPredicates)
                {
                    AddUnique(discriminators, PushdownDiscriminator.NullOrLikeSemanticsUnproven);
                    reasons.Add("Source does not support IS NULL / IS NOT NULL predicate delegation.");
                    localResiduals.Add("LocalIsNullFilter");
                }
                break;

            case SyntaxKind.Binary:
                if (node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual or ScalarOperation.Less
                    or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
                {
                    if (!filterCap.SupportedComparisons.Contains(node.Operation))
                    {
                        AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                        reasons.Add($"Comparison operator '{node.Operation}' is not supported by source filter capability.");
                        localResiduals.Add($"LocalComparison:{node.Operation}");
                    }
                    if (InvolvesTextOperand(node.Left, binding.Schema) || InvolvesTextOperand(node.Right, binding.Schema))
                    {
                        if (!IsTextCollationCompatible(context, filterCap))
                        {
                            AddUnique(discriminators, PushdownDiscriminator.CollationMismatch);
                            reasons.Add(
                                $"Text comparison '{node.Operation}' cannot be delegated: remote collation '{filterCap.ComparisonCollationIdentity ?? "<unknown>"}' " +
                                $"(caseSensitive={filterCap.CaseSensitiveTextComparison}) can exclude locally equal rows such as 'a' vs 'A' (F-170(a)).");
                            localResiduals.Add("LocalTextComparison");
                        }
                    }
                }
                break;

            case SyntaxKind.In:
                if (!filterCap.SupportedComparisons.Contains(ScalarOperation.Equal))
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add("IN predicate requires '=' comparison operator, which is not supported by source filter capability (II-14 §17).");
                    localResiduals.Add("LocalComparison:In");
                }
                if ((InvolvesTextOperand(node.Left, binding.Schema)
                        || InvolvesTextOperand(node.Right, binding.Schema)
                        || node.Items.Any(item => InvolvesTextOperand(item, binding.Schema)))
                    && !IsTextCollationCompatible(context, filterCap))
                {
                    AddUnique(discriminators, PushdownDiscriminator.CollationMismatch);
                    reasons.Add("Text In predicate cannot be delegated due to collation mismatch (II-14 §17, F-170(a), T-PLAT-32).");
                    localResiduals.Add("LocalTextIn");
                }
                break;

            case SyntaxKind.Between:
                if (!filterCap.SupportedComparisons.Contains(ScalarOperation.GreaterOrEqual)
                    || !filterCap.SupportedComparisons.Contains(ScalarOperation.LessOrEqual))
                {
                    AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                    reasons.Add("BETWEEN predicate requires '>=' and '<=' comparison operators, which are not supported by source filter capability (II-14 §17).");
                    localResiduals.Add("LocalComparison:Between");
                }
                if ((InvolvesTextOperand(node.Left, binding.Schema)
                        || InvolvesTextOperand(node.Right, binding.Schema)
                        || node.Items.Any(item => InvolvesTextOperand(item, binding.Schema)))
                    && !IsTextCollationCompatible(context, filterCap))
                {
                    AddUnique(discriminators, PushdownDiscriminator.CollationMismatch);
                    reasons.Add("Text Between predicate cannot be delegated due to collation mismatch (II-14 §17, F-170(a), T-PLAT-32).");
                    localResiduals.Add("LocalTextBetween");
                }
                break;

            case SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison:
                AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                reasons.Add($"Embedded subquery node '{node.Kind}' is not delegated to a single-table source scan.");
                localResiduals.Add($"LocalSubquery:{node.Kind}");
                break;

            case SyntaxKind.Call:
                if (node.Text is { } fn)
                {
                    if (BoundSelect.AggregateOf(node) is not null)
                    {
                        if (binding.AdapterFamily != SourceAdapterFamily.NativeAccess || !binding.Capabilities.Projection.SupportsExpressionProjection)
                        {
                            AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                            reasons.Add($"SQL aggregate '{fn}' is not proven equivalent outside qualified native source capability (II-14 §17).");
                            localResiduals.Add($"LocalAggregate:{fn}");
                        }
                    }
                    else if (ConversionFunctionNames.Contains(fn))
                    {
                        if (!binding.Capabilities.Projection.PreservesConversionPrecision
                            || !binding.Capabilities.Projection.QualifiedConversionLcids.Contains(context.Lcid))
                        {
                            AddUnique(discriminators, PushdownDiscriminator.TextConversionLocaleOrPrecision);
                            reasons.Add($"Conversion function '{fn}' depends on locale/precision and stays local (F-170(d)).");
                            localResiduals.Add($"LocalConversion:{fn}");
                        }
                    }
                    else if (!filterCap.QualifiedScalarFunctions.Contains(fn))
                    {
                        AddUnique(discriminators, PushdownDiscriminator.HostFunctionNonDelegable);
                        reasons.Add($"Function '{fn}' is not qualified in source filter capabilities and must run locally (F-170(e)).");
                        localResiduals.Add($"LocalCall:{fn}");
                    }
                }
                break;
        }

        if (node.Left is not null)
        {
            InspectExpressionSyntaxForEquivalence(node.Left, context, binding, discriminators, reasons, localResiduals, isFilterClause);
        }
        if (node.Right is not null)
        {
            InspectExpressionSyntaxForEquivalence(node.Right, context, binding, discriminators, reasons, localResiduals, isFilterClause);
        }
        foreach (SyntaxNode item in node.Items)
        {
            InspectExpressionSyntaxForEquivalence(item, context, binding, discriminators, reasons, localResiduals, isFilterClause);
        }
    }

    private static void InspectOrderingAndTop(
        DemandDescriptor demand,
        SourceBinding binding,
        List<PushdownDiscriminator> discriminators,
        List<string> reasons,
        List<string> localResiduals)
    {
        SourceScanCapability scan = binding.Capabilities.Scan;
        if (!scan.SupportsOrderedScan)
        {
            AddUnique(discriminators, PushdownDiscriminator.TopOrderTieOrCollationUnproven);
            reasons.Add("Source does not support ordered scan.");
            localResiduals.Add("LocalSort");
            return;
        }

        if (scan.NullSortOrder != SourceNullSortOrder.NullsFirst)
        {
            AddUnique(discriminators, PushdownDiscriminator.TopOrderTieOrCollationUnproven);
            reasons.Add($"Source Null sort order ({scan.NullSortOrder}) is not proven to match Access NullsFirst ordering (F-170(c), r-enc-link/pushdown-link-vs-local q3_LK).");
            localResiduals.Add("LocalSortNullOrder");
        }

        if (demand.OrderBy is not null)
        {
            foreach (OrderKeyDemand key in demand.OrderBy)
            {
                if (key.Bound is { } kb)
                {
                    if (kb.Portability.IsNonPortable || kb.BoundHostFunctions.Count > 0 || kb.UsesDomainFunctions)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.HostFunctionNonDelegable);
                        reasons.Add($"ORDER BY key '{key.Label}' invokes a host or domain function and must stay local (F-170(e)).");
                        localResiduals.Add($"LocalSortHost:{key.Label}");
                    }
                    if (kb.UsesSubqueries)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                        reasons.Add($"ORDER BY key '{key.Label}' contains an embedded subquery and is not delegated to a single-table source scan (II-14 §17).");
                        localResiduals.Add($"LocalSortSubquery:{key.Label}");
                    }
                    if (key.Syntax is null && kb.BareField is null && !binding.Capabilities.Projection.SupportsExpressionProjection)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                        reasons.Add($"Source does not support expression projection; evaluate computed ORDER BY key '{key.Label}' locally (II-14 §17).");
                        localResiduals.Add($"LocalSortExpression:{key.Label}");
                    }
                    foreach (ColumnBinding cb in kb.Fields)
                    {
                        if (!binding.Capabilities.Filter.SupportedNativeTypes.Contains(cb.Column.TypeCode))
                        {
                            AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                            reasons.Add($"ORDER BY field '{cb.Column.Name}' (native type {cb.Column.TypeCode}) is outside source supported types.");
                            localResiduals.Add($"LocalSortField:{cb.Column.Name}");
                        }
                    }
                }
                if (key.Syntax is not null)
                {
                    SyntaxNode? positionalSyntax = TryResolvePositionalOrderSyntax(key, demand);
                    SyntaxNode effectiveOrderSyntax = positionalSyntax ?? key.Syntax;
                    bool isDirectColumnOrder = effectiveOrderSyntax.Kind == SyntaxKind.Name
                        || (positionalSyntax is null
                            && key.Syntax is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number }
                            && key.Bound?.BareField is not null);
                    if (!binding.Capabilities.Projection.SupportsExpressionProjection && !isDirectColumnOrder)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.UnsupportedSourceCapability);
                        reasons.Add($"Source does not support expression projection; evaluate computed ORDER BY key '{key.Label}' locally (II-14 §17).");
                        localResiduals.Add($"LocalSortExpression:{key.Label}");
                    }
                    if (ContainsTextOrTypeConversion(effectiveOrderSyntax, out string convName)
                        && (!binding.Capabilities.Projection.PreservesConversionPrecision
                            || !binding.Capabilities.Projection.QualifiedConversionLcids.Contains(demand.SqlContext.Lcid)))
                    {
                        AddUnique(discriminators, PushdownDiscriminator.TextConversionLocaleOrPrecision);
                        reasons.Add($"ORDER BY conversion '{convName}' cannot be delegated: source locale/precision for LCID {demand.SqlContext.Lcid} is not qualified (F-170(d)).");
                        localResiduals.Add($"LocalSortConversion:{convName}");
                    }
                    if (ContainsPotentiallyErroringEvaluation(effectiveOrderSyntax) && !binding.Capabilities.Filter.PreservesShortCircuitAndErrorOrder)
                    {
                        AddUnique(discriminators, PushdownDiscriminator.ExpressionDemandAndErrorOrder);
                        reasons.Add($"ORDER BY key '{key.Label}' contains potentially-erroring expression and source does not guarantee Access short-circuit/error demand order (II-14 §17, F-170(b), T-PLAT-32).");
                        localResiduals.Add($"LocalSortErrorOrder:{key.Label}");
                    }
                    InspectExpressionSyntaxForEquivalence(effectiveOrderSyntax, demand.SqlContext, binding, discriminators, reasons, localResiduals, isFilterClause: false);
                }
                bool needsCollationCheck = key.Syntax is null
                    || InvolvesTextOperand(key.Syntax, binding.Schema)
                    || ExpressionProgramInvolvesText(key.Bound)
                    || IsPositionalTextOrderKey(key, demand, binding.Schema);
                if (needsCollationCheck)
                {
                    string expectedCollation = demand.SqlContext.SortOrderIdentity ?? "1033/1";
                    if (!scan.SupportedSortCollations.Any(c => string.Equals(c, expectedCollation, StringComparison.OrdinalIgnoreCase)))
                    {
                        AddUnique(discriminators, PushdownDiscriminator.TopOrderTieOrCollationUnproven);
                        reasons.Add($"ORDER BY key '{key.Label}' collation '{expectedCollation}' is not proven on source (F-170(c)).");
                        localResiduals.Add($"LocalSortCollation:{key.Label}");
                    }
                }
            }
        }

        if (demand.Top is { } top)
        {
            // Access TOP includes ties at the cutoff (r-enc-link/pushdown-link-vs-local q4_LK: TOP 2 returns 3 tied rows).
            // Only NativeAccess (or an explicitly qualified equivalent) proves cutoff + tie + collation together.
            if (binding.AdapterFamily != SourceAdapterFamily.NativeAccess
                || top.Percent
                || binding.Capabilities.Filter.CaseSensitiveTextComparison != false)
            {
                AddUnique(discriminators, PushdownDiscriminator.TopOrderTieOrCollationUnproven);
                reasons.Add($"TOP {top.Text} cutoff and tie-inclusion equivalence are unproven on remote source (F-170(c)).");
                localResiduals.Add("LocalTopCutoffWithTies");
            }
        }
    }

    private static bool IsTextCollationCompatible(ExpressionContext context, CandidateFilterCapability filter)
    {
        if (context.Compare == TextCompareMode.Binary)
        {
            return filter.CaseSensitiveTextComparison == true;
        }
        if (filter.CaseSensitiveTextComparison != false)
        {
            return false;
        }
        string expected = context.SortOrderIdentity ?? "1033/1";
        return filter.ComparisonCollationIdentity is not null
            && string.Equals(filter.ComparisonCollationIdentity, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ExpressionProgramInvolvesText(ExpressionProgram? bound)
    {
        if (bound is null)
        {
            return false;
        }
        foreach (ColumnBinding cb in bound.Fields)
        {
            if (cb.Column.TypeCode is NativeTypes.Text or NativeTypes.Memo
                || cb.Column.CalculatedResultType is NativeTypes.Text or NativeTypes.Memo)
            {
                return true;
            }
        }
        return false;
    }

    private static SyntaxNode? TryResolvePositionalOrderSyntax(OrderKeyDemand key, DemandDescriptor demand)
    {
        if (key.Syntax is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } lit)
        {
            return null;
        }
        int ordinal = (VarType)lit.Value.Vt switch
        {
            VarType.UI1 => (byte)lit.Value.Int64,
            VarType.I2 => (short)lit.Value.Int64,
            VarType.I4 => (int)lit.Value.Int64,
            VarType.I8 when lit.Value.Int64 is >= 1 and <= int.MaxValue => (int)lit.Value.Int64,
            _ => -1,
        };
        if (ordinal < 1)
        {
            return null;
        }
        int idx = ordinal - 1;
        return demand.ProjectedSyntaxes is not null && idx < demand.ProjectedSyntaxes.Count
            ? demand.ProjectedSyntaxes[idx]
            : null;
    }

    private static bool IsPositionalTextOrderKey(OrderKeyDemand key, DemandDescriptor demand, SourceSchema schema)
    {
        if (TryResolvePositionalOrderSyntax(key, demand) is { } projSyntax
            && (projSyntax.Kind == SyntaxKind.Star || InvolvesTextOperand(projSyntax, schema)))
        {
            return true;
        }
        if (key.Syntax is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } lit)
        {
            return false;
        }
        int ordinal = (VarType)lit.Value.Vt switch
        {
            VarType.UI1 => (byte)lit.Value.Int64,
            VarType.I2 => (short)lit.Value.Int64,
            VarType.I4 => (int)lit.Value.Int64,
            VarType.I8 when lit.Value.Int64 is >= 1 and <= int.MaxValue => (int)lit.Value.Int64,
            _ => -1,
        };
        int idx = ordinal - 1;
        return ordinal >= 1
            && demand.ProjectedBounds is not null
            && idx < demand.ProjectedBounds.Count
            && ExpressionProgramInvolvesText(demand.ProjectedBounds[idx]);
    }

    private static bool InvolvesTextOperand(SyntaxNode? node, SourceSchema schema)
    {
        if (node is null)
        {
            return false;
        }
        if (node.Kind == SyntaxKind.Literal && node.Literal == LiteralKind.Text)
        {
            return true;
        }
        if (node.Kind == SyntaxKind.Binary && node.Operation == ScalarOperation.Concatenate)
        {
            return true;
        }
        if (node.Kind == SyntaxKind.Name && node.Text is { } name)
        {
            string bare = ExtractBareColumnName(name);
            if (schema.TryGetColumn(bare, out SourceColumnSchema? col) && col is not null)
            {
                return col.LocalNativeType is NativeTypes.Text or NativeTypes.Memo || VarTypes.Base(col.VarType) == VarType.Bstr;
            }
        }
        if (node.Kind == SyntaxKind.Call && node.Text is { } fn && TextProducingFunctionNames.Contains(fn))
        {
            return true;
        }
        return InvolvesTextOperand(node.Left, schema)
            || InvolvesTextOperand(node.Right, schema)
            || node.Items.Any(item => InvolvesTextOperand(item, schema));
    }

    private static string ExtractBareColumnName(string rawName)
    {
        int dot = rawName.LastIndexOf('.');
        string bare = dot >= 0 && dot + 1 < rawName.Length ? rawName[(dot + 1)..] : rawName;
        return bare.Length >= 2 && bare[0] == '[' && bare[^1] == ']' ? bare[1..^1] : bare;
    }

    private static bool ContainsPotentiallyErroringEvaluation(SyntaxNode node)
    {
        // II-14 §17 / F-170(b) / T-PLAT-32: division/modulo/power, checked arithmetic (+, -, *, unary -) over
        // non-constant operands, conversions, and domain-checked built-ins (Left, Right, Mid, Chr, ChrW,
        // DateSerial, TimeSerial, Round, Abs, Space, String, plus $-suffixed variants) can raise observable
        // errors whose demand order cannot change unless PreservesShortCircuitAndErrorOrder is proven.
        if (node.Kind == SyntaxKind.Binary)
        {
            if (node.Operation is ScalarOperation.Divide or ScalarOperation.IntegerDivide or ScalarOperation.Modulo or ScalarOperation.Power)
            {
                return true;
            }
            if (node.Operation is ScalarOperation.Add or ScalarOperation.Subtract or ScalarOperation.Multiply
                && (HasNonConstantOperand(node.Left) || HasNonConstantOperand(node.Right)))
            {
                return true;
            }
        }
        if (node.Kind == SyntaxKind.Unary
            && node.Operation == ScalarOperation.Negate
            && HasNonConstantOperand(node.Left))
        {
            return true;
        }
        if (node.Kind == SyntaxKind.Call
            && node.Text is { } fn
            && (ConversionFunctionNames.Contains(fn) || DomainCheckedFunctionNames.Contains(fn)))
        {
            return true;
        }
        return (node.Left is not null && ContainsPotentiallyErroringEvaluation(node.Left))
            || (node.Right is not null && ContainsPotentiallyErroringEvaluation(node.Right))
            || node.Items.Any(ContainsPotentiallyErroringEvaluation);
    }

    private static bool HasNonConstantOperand(SyntaxNode? node)
    {
        if (node is null)
        {
            return false;
        }
        return node.Kind switch
        {
            SyntaxKind.Literal => false,
            SyntaxKind.Unary => HasNonConstantOperand(node.Left),
            SyntaxKind.Binary => HasNonConstantOperand(node.Left) || HasNonConstantOperand(node.Right),
            _ => true,
        };
    }

    private static bool ContainsTextOrTypeConversion(SyntaxNode node, out string functionName)
    {
        if (node.Kind == SyntaxKind.Call && node.Text is { } fn && ConversionFunctionNames.Contains(fn))
        {
            functionName = fn;
            return true;
        }
        if (node.Left is not null && ContainsTextOrTypeConversion(node.Left, out functionName))
        {
            return true;
        }
        if (node.Right is not null && ContainsTextOrTypeConversion(node.Right, out functionName))
        {
            return true;
        }
        foreach (SyntaxNode item in node.Items)
        {
            if (ContainsTextOrTypeConversion(item, out functionName))
            {
                return true;
            }
        }
        functionName = string.Empty;
        return false;
    }

    private static bool ContainsHostOrUnknownCall(SyntaxNode node, out string callName)
    {
        if (node.Kind == SyntaxKind.Call && node.Text is { } fn)
        {
            if (BoundSelect.AggregateOf(node) is null
                && (HostOrDomainFunctionNames.Contains(fn)
                    || (!ConversionFunctionNames.Contains(fn) && !BuiltinSafeScalarFunctions.Contains(fn))))
            {
                callName = fn;
                return true;
            }
        }
        if (node.Left is not null && ContainsHostOrUnknownCall(node.Left, out callName))
        {
            return true;
        }
        if (node.Right is not null && ContainsHostOrUnknownCall(node.Right, out callName))
        {
            return true;
        }
        foreach (SyntaxNode item in node.Items)
        {
            if (ContainsHostOrUnknownCall(item, out callName))
            {
                return true;
            }
        }
        callName = string.Empty;
        return false;
    }

    private static CandidateProof LocalOnlyProof(
        long proofId,
        SourceBinding binding,
        List<PushdownDiscriminator> discriminators,
        List<string> reasons,
        IReadOnlyList<string> localResiduals,
        string citation) =>
        new(
            proofId,
            CandidateProofKind.LocalOnly,
            binding.AdapterFamily,
            binding.CapabilityGeneration,
            binding.SchemaGeneration,
            binding.DefinitionGeneration,
            null,
            localResiduals,
            discriminators,
            reasons,
            citation);

    private static void AddUnique(List<PushdownDiscriminator> list, PushdownDiscriminator value)
    {
        if (!list.Contains(value))
        {
            list.Add(value);
        }
    }
}

/// <summary>How a parameter value is converted for external source submission (II-14 §17).</summary>
public enum SourceParameterConversionMode : byte
{
    LocalSharedEvaluator = 0,
    ExplicitSourceNativeEvidence = 1,
}

/// <summary>A typed bound parameter value ready for adapter transfer without blind locale-formatted stringification.</summary>
public sealed record BoundSourceParameter(
    int Index,
    string Name,
    SourceSqlTypeDescriptor SourceSqlType,
    VarType TransferVarType,
    bool IsNull,
    long Int64Bits,
    double DoubleBits,
    string? TextValue,
    bool FormattedAsLocaleString = false,
    ReadOnlyMemory<byte> BinaryBytes = default,
    DecimalValue? DecimalValue = null);

/// <summary>
/// Typed parameter binding conversion plan (II-14 §17): keeps source-declared SQL type, local expression type,
/// and transfer C/COM type separate, preserving precision, scale, time precision, and Null.
/// </summary>
public sealed record SourceParameterBinding(
    int Index,
    string Name,
    SourceSqlTypeDescriptor SourceSqlType,
    VarType LocalExpressionType,
    byte? LocalNativeType,
    VarType TransferVarType,
    SourceParameterConversionMode ConversionMode = SourceParameterConversionMode.LocalSharedEvaluator,
    bool AllowNull = true,
    int? Precision = null,
    int? Scale = null,
    int? TimePrecision = null)
{
    public unsafe bool TryBindValue(
        in NativeVariant localValue,
        ExpressionContext context,
        out BoundSourceParameter? bound,
        out SqlFailure? failure)
    {
        if (ConversionMode == SourceParameterConversionMode.ExplicitSourceNativeEvidence
            && string.IsNullOrWhiteSpace(SourceSqlType.SourceTypeName))
        {
            bound = null;
            failure = SqlFailure.Open(
                SqlPhase.Bind,
                "NotModelled.LinkedSource.MissingNativeParameterEvidence",
                $"Parameter '{Name}' requires explicit source native type evidence.");
            return false;
        }

        if ((localValue.Type & VarType.ByRef) != 0)
        {
            bound = null;
            failure = SqlFailure.Open(
                SqlPhase.Bind,
                "NotModelled.LinkedSource.ByRefParameter",
                $"ByRef VARIANT parameter '{Name}' ({localValue.Type}) is not modelled.");
            return false;
        }

        if ((localValue.Type & VarType.Array) != 0)
        {
            if (localValue.Type != (VarType.Array | VarType.UI1))
            {
                bound = null;
                failure = SqlFailure.Open(
                    SqlPhase.Bind,
                    "NotModelled.LinkedSource.ArrayParameter",
                    $"SafeArray VARIANT parameter '{Name}' ({localValue.Type}) is not modelled.");
                return false;
            }
            if (localValue.Pointer == 0)
            {
                bound = null;
                failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                return false;
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(localValue.Pointer);
            if (shape.Length != 1)
            {
                bound = null;
                failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                return false;
            }
            int len = shape[0].Count;
            if (SourceSqlType.MaxLength is int maxLen && len > maxLen)
            {
                bound = null;
                failure = SqlFailure.Ace(SqlPhase.Execute, 3382, SqlMessages.FieldSizeTooLong(Name));
                return false;
            }
            var bytes = new byte[len];
            if (len > 0)
            {
                new ReadOnlySpan<byte>((byte*)SafeArrays.ElementPointer(localValue.Pointer, shape[0].Lower), len).CopyTo(bytes);
            }
            if (TransferVarType == (VarType.Array | VarType.UI1) || VarTypes.Base(TransferVarType) == VarType.Variant)
            {
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, VarType.Array | VarType.UI1, false, 0, 0, null, BinaryBytes: bytes);
                failure = null;
                return true;
            }
            bound = null;
            failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
            return false;
        }

        if ((localValue.Type & ~(VarType.TypeMask | VarType.Array | VarType.ByRef)) != 0)
        {
            bound = null;
            failure = SqlFailure.Open(
                SqlPhase.Bind,
                "NotModelled.LinkedSource.UnsupportedParameterVarType",
                $"VARIANT parameter '{Name}' with modifier flags ({localValue.Type}) is not modelled.");
            return false;
        }

        VarType baseVt = VarTypes.Base(localValue.Type);
        if (VarTypes.IsObject(baseVt) || baseVt is VarType.Error or VarType.Record)
        {
            bound = null;
            failure = SqlFailure.Open(
                SqlPhase.Bind,
                "NotModelled.LinkedSource.UnsupportedParameterVarType",
                $"VARIANT parameter '{Name}' ({baseVt}) is not modelled.");
            return false;
        }
        if (baseVt is VarType.Null or VarType.Empty)
        {
            if (!AllowNull || !SourceSqlType.Nullable)
            {
                bound = null;
                failure = SqlFailure.Ace(SqlPhase.Bind, 3058, SqlMessages.NullInIndex);
                return false;
            }
            bound = new BoundSourceParameter(Index, Name, SourceSqlType, TransferVarType, IsNull: true, 0, 0, null);
            failure = null;
            return true;
        }

        if ((TransferVarType & (VarType.Array | VarType.ByRef)) != 0)
        {
            bound = null;
            failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
            return false;
        }

        VarType targetVt = VarTypes.Base(TransferVarType);

        // DateTime2 / ExtendedDateTime: preserve fractional precision without lossy VT_DECIMAL coercion
        // or truncation to zero TimePrecision (r-q49-dt2-draftprops).
        if (LocalNativeType == NativeTypes.ExtendedDateTime && baseVt == VarType.Decimal)
        {
            bound = null;
            failure = SqlFailure.Ace(SqlPhase.Execute, 3061, $"Parameter '{Name}': DECIMAL coercion cannot bind ExtendedDateTime parameter.");
            return false;
        }

        if (baseVt == VarType.Date)
        {
            double oaDate = localValue.Double;
            if (!double.IsFinite(oaDate) || oaDate <= -657435.0 || oaDate >= 2958466.0)
            {
                bound = null;
                failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                return false;
            }
            bool isDateOnlyTarget = string.Equals(SourceSqlType.SourceTypeName, "DATE", StringComparison.OrdinalIgnoreCase)
                || SourceSqlType.SourceSqlTypeCode == 91; // ODBC SQL_TYPE_DATE
            double absOa = Math.Abs(oaDate);
            double fracDay = absOa - Math.Truncate(absOa);
            if (isDateOnlyTarget)
            {
                if (fracDay > 0d)
                {
                    bound = null;
                    failure = SqlFailure.Open(
                        SqlPhase.Bind,
                        "NotModelled.LinkedSource.SubDayTimePrecisionTruncation",
                        $"Parameter '{Name}': DATE target would truncate sub-day time component.");
                    return false;
                }
            }
            else if ((TimePrecision ?? SourceSqlType.TimePrecision) is int timePrec)
            {
                // r-q49-dt2-draftprops: TimePrecision 0..7 specifies fractional-second digits (0 = whole seconds,
                // 7 = 100ns ticks), never day-only truncation. Evaluate directly from OA fractional days (without
                // DateTime.FromOADate's 1 ms quantization or upper-bound ArgumentException) using IEEE-754 ULP tolerance.
                if (timePrec is < 0 or > 7)
                {
                    bound = null;
                    failure = SqlFailure.Open(
                        SqlPhase.Bind,
                        "NotModelled.LinkedSource.TimePrecisionTruncation",
                        $"Parameter '{Name}': unsupported TimePrecision {timePrec}.");
                    return false;
                }
                if (timePrec < 7 && fracDay > 0d)
                {
                    double scale = timePrec switch
                    {
                        0 => 1d,
                        1 => 10d,
                        2 => 100d,
                        3 => 1_000d,
                        4 => 10_000d,
                        5 => 100_000d,
                        _ => 1_000_000d,
                    };
                    double scaledUnits = fracDay * 86_400.0 * scale;
                    double dist = Math.Abs(scaledUnits - Math.Round(scaledUnits));
                    double ulpDays = Math.BitIncrement(absOa) - absOa;
                    double tol = Math.Min(0.45, Math.Max(1e-9, 2.0 * ulpDays * 86_400.0 * scale));
                    if (dist > tol)
                    {
                        bound = null;
                        failure = SqlFailure.Open(
                            SqlPhase.Bind,
                            "NotModelled.LinkedSource.TimePrecisionTruncation",
                            $"Parameter '{Name}': time precision {timePrec} would truncate fractional seconds.");
                        return false;
                    }
                }
            }
        }

        if (baseVt == VarType.Decimal)
        {
            DecimalValue dv = OwnedVariant.ReadDecimal(localValue);
            if (dv.Scale > TargetDeclarations.WindowsX64.Decimal.MaxScale
                || (Precision is int decPrec && decPrec > 0 && ExceedsDecimalPrecision(dv, decPrec))
                || (Scale is int decScale && decScale >= 0 && dv.Scale > decScale))
            {
                bound = null;
                failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                return false;
            }
            if (targetVt == VarType.Decimal || targetVt == VarType.Variant)
            {
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, VarType.Decimal, false, 0, 0, null, DecimalValue: dv);
                failure = null;
                return true;
            }
            if (targetVt == VarType.R8)
            {
                const double TwoPow96Double = 79228162514264337593543950336.0;
                decimal decVal = dv.ToDecimal();
                double d = (double)decVal;
                if (!double.IsFinite(d) || Math.Abs(d) >= TwoPow96Double || (decimal)d != decVal)
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, VarType.R8, false, 0, d, null);
                failure = null;
                return true;
            }
            if (targetVt == VarType.R4)
            {
                const float TwoPow96Single = 79228162514264337593543950336.0f;
                decimal decVal = dv.ToDecimal();
                float f = (float)decVal;
                if (!float.IsFinite(f) || Math.Abs(f) >= TwoPow96Single || (decimal)f != decVal)
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, VarType.R4, false, 0, f, null);
                failure = null;
                return true;
            }
        }

        if (baseVt == VarType.Currency)
        {
            // II-02 / II-14 §17: VT_CY stores amount * 10,000 in Int64; unscale before converting to floating or
            // integer targets and reject fractional cents on integer targets rather than passing scaled 10,000x bits.
            long rawCy = localValue.Int64;
            if (targetVt == VarType.Currency || targetVt == VarType.Variant)
            {
                DecimalValue cyDv = NormalizedCurrencyDecimal(rawCy);
                if ((Precision is int cyPrec && cyPrec > 0 && ExceedsDecimalPrecision(cyDv, cyPrec))
                    || (Scale is int cyScale && cyScale >= 0 && cyDv.Scale > cyScale))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, VarType.Currency, false, rawCy, 0, null);
                failure = null;
                return true;
            }
            if (targetVt == VarType.Decimal)
            {
                DecimalValue cyDv = NormalizedCurrencyDecimal(rawCy);
                if ((Precision is int cyPrec && cyPrec > 0 && ExceedsDecimalPrecision(cyDv, cyPrec))
                    || (Scale is int cyScale && cyScale >= 0 && cyDv.Scale > cyScale))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, VarType.Decimal, false, 0, 0, null, DecimalValue: cyDv);
                failure = null;
                return true;
            }
            if (targetVt is VarType.I2 or VarType.I4 or VarType.I8)
            {
                if (rawCy % 10_000L != 0)
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                long whole = rawCy / 10_000L;
                bool outOfRange = targetVt switch
                {
                    VarType.I2 => whole < short.MinValue || whole > short.MaxValue,
                    VarType.I4 => whole < int.MinValue || whole > int.MaxValue,
                    _ => false,
                };
                if (outOfRange || ExceedsIntegerPrecision(whole, Precision))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, targetVt, false, whole, 0, null);
                failure = null;
                return true;
            }
            if (targetVt is VarType.R8 or VarType.R4)
            {
                decimal unscaled = decimal.FromOACurrency(rawCy);
                double d;
                if (targetVt == VarType.R4)
                {
                    float f = (float)unscaled;
                    if (!float.IsFinite(f) || (decimal)f != unscaled)
                    {
                        bound = null;
                        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                    d = f;
                }
                else
                {
                    d = (double)unscaled;
                    if (!double.IsFinite(d) || (decimal)d != unscaled)
                    {
                        bound = null;
                        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, targetVt, false, 0, d, null);
                failure = null;
                return true;
            }

            static DecimalValue NormalizedCurrencyDecimal(long cy)
            {
                bool negative = cy < 0;
                ulong mag = negative ? unchecked((ulong)(-cy)) : (ulong)cy;
                byte scale = 4;
                while (scale > 0 && mag % 10UL == 0UL)
                {
                    mag /= 10UL;
                    scale--;
                }
                return new DecimalValue(scale, negative && mag != 0UL, High32: 0, Low64: mag);
            }
        }

        if (targetVt is VarType.I2 or VarType.I4 or VarType.I8)
        {
            if (TryReadSignedScalarInt64(localValue, baseVt, out long scalarInt))
            {
                bool outOfRange = targetVt switch
                {
                    VarType.I2 => scalarInt < short.MinValue || scalarInt > short.MaxValue,
                    VarType.I4 => scalarInt < int.MinValue || scalarInt > int.MaxValue,
                    _ => false,
                };
                if (outOfRange || ExceedsIntegerPrecision(scalarInt, Precision))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, targetVt, false, scalarInt, 0, null);
                failure = null;
                return true;
            }
            if (baseVt == VarType.Bstr)
            {
                // Never blindly pass locale-formatted text to the remote source; convert locally or reject (3464).
                string text = Bstrs.Chars(localValue.Pointer).ToString();
                if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
                    || (targetVt == VarType.I2 && (parsed < short.MinValue || parsed > short.MaxValue))
                    || (targetVt == VarType.I4 && (parsed < int.MinValue || parsed > int.MaxValue))
                    || ExceedsIntegerPrecision(parsed, Precision))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, targetVt, false, parsed, 0, null);
                failure = null;
                return true;
            }
        }

        if (targetVt is VarType.R8 or VarType.R4)
        {
            if (baseVt is VarType.R4 or VarType.R8)
            {
                double d = baseVt == VarType.R4
                    ? BitConverter.Int32BitsToSingle(unchecked((int)localValue.Int64))
                    : localValue.Double;
                if (!double.IsFinite(d))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                if (targetVt == VarType.R4)
                {
                    float f = (float)d;
                    if (!float.IsFinite(f))
                    {
                        bound = null;
                        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                    d = f;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, targetVt, false, 0, d, null);
                failure = null;
                return true;
            }
            if (TryReadSignedScalarInt64(localValue, baseVt, out long intForFloat))
            {
                double d;
                if (targetVt == VarType.R4)
                {
                    float f = (float)intForFloat;
                    if (!IsExactInt64InSingle(intForFloat, f))
                    {
                        bound = null;
                        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                    d = f;
                }
                else
                {
                    d = (double)intForFloat;
                    if (!IsExactInt64InDouble(intForFloat, d))
                    {
                        bound = null;
                        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, targetVt, false, 0, d, null);
                failure = null;
                return true;
            }
        }

        if (targetVt == VarType.Bstr)
        {
            if (baseVt == VarType.Bstr)
            {
                string s = Bstrs.Chars(localValue.Pointer).ToString();
                if (SourceSqlType.MaxLength is int maxLen && s.Length > maxLen)
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3382, SqlMessages.FieldSizeTooLong(Name));
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, targetVt, false, 0, 0, s);
                failure = null;
                return true;
            }
            bound = null;
            failure = SqlFailure.Open(
                SqlPhase.Bind,
                "NotModelled.LinkedSource.ImplicitStringParameterFormat",
                $"Refusing blind locale stringification from {baseVt} to text parameter '{Name}' (LCID {context.Lcid}).");
            return false;
        }

        if (targetVt == baseVt || targetVt == VarType.Variant)
        {
            if (baseVt == VarType.Bstr)
            {
                string s = Bstrs.Chars(localValue.Pointer).ToString();
                if (SourceSqlType.MaxLength is int maxLen && s.Length > maxLen)
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3382, SqlMessages.FieldSizeTooLong(Name));
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, baseVt, false, 0, 0, s);
                failure = null;
                return true;
            }
            if (baseVt == VarType.R4)
            {
                float f = BitConverter.Int32BitsToSingle(unchecked((int)localValue.Int64));
                if (!float.IsFinite(f))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, baseVt, false, 0, f, null);
                failure = null;
                return true;
            }
            if (TryReadSignedScalarInt64(localValue, baseVt, out long exactInt))
            {
                if (ExceedsIntegerPrecision(exactInt, Precision))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, baseVt, false, exactInt, 0, null);
                failure = null;
                return true;
            }
            if (baseVt is VarType.R8 or VarType.Date)
            {
                if (!double.IsFinite(localValue.Double))
                {
                    bound = null;
                    failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
                    return false;
                }
                bound = new BoundSourceParameter(Index, Name, SourceSqlType, baseVt, false, localValue.Int64, localValue.Double, null);
                failure = null;
                return true;
            }
            bound = null;
            failure = SqlFailure.Open(
                SqlPhase.Bind,
                "NotModelled.LinkedSource.UnsupportedParameterVarType",
                $"VARIANT parameter '{Name}' ({baseVt}) is not modelled.");
            return false;
        }

        bound = null;
        failure = SqlFailure.Ace(SqlPhase.Execute, 3464, SqlMessages.DataTypeMismatch);
        return false;
    }

    private static bool IsExactInt64InSingle(long value, float single) =>
        float.IsFinite(single)
        && single >= -9223372036854775808.0f
        && single < 9223372036854775808.0f
        && (long)single == value;

    private static bool IsExactInt64InDouble(long value, double dbl) =>
        double.IsFinite(dbl)
        && dbl >= -9223372036854775808.0
        && dbl < 9223372036854775808.0
        && (long)dbl == value;

    private static bool TryReadSignedScalarInt64(in NativeVariant localValue, VarType baseVt, out long value)
    {
        switch (baseVt)
        {
            case VarType.I1:
                value = unchecked((sbyte)localValue.Int64);
                return true;
            case VarType.UI1:
                value = (byte)localValue.Int64;
                return true;
            case VarType.I2:
                value = unchecked((short)localValue.Int64);
                return true;
            case VarType.I4:
                value = unchecked((int)localValue.Int64);
                return true;
            case VarType.Bool:
                value = unchecked((short)localValue.Int64) == 0 ? 0L : -1L;
                return true;
            case VarType.I8:
                value = localValue.Int64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool ExceedsIntegerPrecision(long value, int? precision)
    {
        if (precision is not int p || p <= 0 || p >= 19)
        {
            return false;
        }
        long limit = 1;
        for (int i = 0; i < p; i++)
        {
            limit *= 10;
        }
        return value == long.MinValue || Math.Abs(value) >= limit;
    }

    private static bool ExceedsDecimalPrecision(DecimalValue dv, int precision)
    {
        if (precision >= 29)
        {
            return false;
        }
        UInt128 mag = ((UInt128)dv.High32 << 64) | dv.Low64;
        int digits = 0;
        while (mag > 0)
        {
            mag /= 10;
            digits++;
        }
        if (digits == 0)
        {
            digits = 1;
        }
        return digits > precision;
    }
}

/// <summary>Projected field in a <see cref="SourceScanPlan"/>, distinguishing visible outputs from hidden identity/conflict/residual columns.</summary>
public sealed record SourceProjectedField(
    string ExternalName,
    int SourceColumnId,
    VarType VarType,
    byte LocalNativeType,
    bool IsHiddenForIdentity = false,
    bool IsHiddenForConflict = false,
    bool IsHiddenForResidual = false)
{
    public bool IsHidden => IsHiddenForIdentity || IsHiddenForConflict || IsHiddenForResidual;
}

/// <summary>
/// Cost counters for linked-source execution (II-14 §17: exposes whether pushdown saves work or replaces
/// cheap local comparisons with expensive source calls).
/// </summary>
public sealed class SourceCostCounters
{
    public long SourceOpens { get; private set; }
    public long SourceRequests { get; private set; }
    public long RowsTransferred { get; private set; }
    public long BytesTransferred { get; private set; }
    public long DiscardedCandidates { get; private set; }
    public long Conversions { get; private set; }
    public long PeakBatchResidency { get; private set; }

    public void RecordSourceOpen() => SourceOpens++;

    public void RecordSourceRequest() => SourceRequests++;

    public void RecordBatch(int rowsTransferred, long bytesTransferred, long activeResidencyBytes)
    {
        if (rowsTransferred > 0)
        {
            RowsTransferred += rowsTransferred;
        }
        if (bytesTransferred > 0)
        {
            BytesTransferred += bytesTransferred;
        }
        if (activeResidencyBytes > PeakBatchResidency)
        {
            PeakBatchResidency = activeResidencyBytes;
        }
    }

    public void RecordDiscardedCandidate(long count = 1)
    {
        if (count > 0)
        {
            DiscardedCandidates += count;
        }
    }

    public void RecordConversion(long count = 1)
    {
        if (count > 0)
        {
            Conversions += count;
        }
    }
}

/// <summary>One lazily decoded row cell inside a <see cref="SourceBatchOwner"/>.</summary>
public readonly record struct SourceEncodedCell(
    int FieldIndex,
    VarType VarType,
    bool IsNull,
    long Int64Bits,
    double DoubleBits,
    string? TextValue,
    int EstimatedByteLength);

/// <summary>One row in a bounded source batch with its <see cref="SourceRowToken"/> and lazily decoded cells.</summary>
public sealed class SourceBatchRow
{
    private readonly SourceEncodedCell[] _cells;
    private readonly bool[] _decoded;

    public SourceBatchRow(SourceRowToken rowToken, SourceEncodedCell[] cells)
    {
        RowToken = rowToken;
        _cells = cells;
        _decoded = new bool[cells.Length];
    }

    public SourceRowToken RowToken { get; }

    public int FieldCount => _cells.Length;

    public bool IsFieldDecoded(int fieldIndex) => _decoded[fieldIndex];

    internal SourceEncodedCell DecodeCell(int fieldIndex)
    {
        _decoded[fieldIndex] = true;
        return _cells[fieldIndex];
    }
}

/// <summary>
/// Retained batch owner for bounded streaming (II-14 §17): borrowing a row or field cannot outlive the
/// adapter's next destructive fetch or batch disposal.
/// </summary>
public sealed class SourceBatchOwner : IDisposable
{
    private readonly SqlExecutionBudget? _budget;
    private BudgetLease _budgetLease;
    private SourceBatchRow[] _rows = Array.Empty<SourceBatchRow>();
    private long _batchGeneration;
    private long _currentResidencyBytes;
    private bool _disposed;

    public SourceBatchOwner(int maxBatchRows, long maxBatchBytes, SqlExecutionBudget? budget = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchBytes);
        MaxBatchRows = maxBatchRows;
        MaxBatchBytes = maxBatchBytes;
        _budget = budget;
    }

    public int MaxBatchRows { get; }

    public long MaxBatchBytes { get; }

    public long BatchGeneration => _batchGeneration;

    public int CurrentRowCount => _rows.Length;

    public long CurrentResidencyBytes => _currentResidencyBytes;

    public bool TryLoadNextBatch(
        SourceBatchRow[] rows,
        long batchBytes,
        SourceCostCounters counters,
        out SourceBatchLease? lease,
        out SqlFailure? failure)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(counters);

        if (rows.Length > MaxBatchRows || batchBytes > MaxBatchBytes)
        {
            lease = null;
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Fetch,
                "LinkedBatchResidencyExceeded",
                $"Source batch ({rows.Length} rows, {batchBytes} bytes) exceeds bounded limits ({MaxBatchRows} rows, {MaxBatchBytes} bytes).");
            return false;
        }

        if (_budget is not null)
        {
            _budget.Release(ref _budgetLease);
            if (!_budget.TryReserve(BudgetAccount.RowValueOwners, batchBytes, out _budgetLease))
            {
                _rows = Array.Empty<SourceBatchRow>();
                _currentResidencyBytes = 0;
                _batchGeneration++;
                lease = null;
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Fetch,
                    "LinkedBatchBudgetExhausted",
                    $"Execution budget exhausted while staging {batchBytes}-byte linked source batch.");
                return false;
            }
        }

        // Advancing destructively invalidates any prior SourceBatchLease generation.
        _batchGeneration++;
        _rows = rows;
        _currentResidencyBytes = batchBytes;
        counters.RecordBatch(rows.Length, batchBytes, batchBytes);
        lease = new SourceBatchLease(this, _batchGeneration);
        failure = null;
        return true;
    }

    internal bool IsDisposed => _disposed;

    internal bool TryDemandField(
        long expectedGeneration,
        int rowIndex,
        int fieldIndex,
        SourceCostCounters counters,
        out SourceEncodedCell cell,
        out string? staleReason)
    {
        if (_disposed || expectedGeneration <= 0 || expectedGeneration != _batchGeneration)
        {
            cell = default;
            staleReason = "Borrowed source batch was invalidated by a subsequent destructive fetch or Dispose.";
            return false;
        }
        if ((uint)rowIndex >= (uint)_rows.Length)
        {
            cell = default;
            staleReason = $"Row index {rowIndex} is out of range for batch of {_rows.Length} row(s).";
            return false;
        }
        SourceBatchRow row = _rows[rowIndex];
        if ((uint)fieldIndex >= (uint)row.FieldCount)
        {
            cell = default;
            staleReason = $"Field index {fieldIndex} is out of range for row with {row.FieldCount} field(s).";
            return false;
        }
        bool firstDecode = !row.IsFieldDecoded(fieldIndex);
        cell = row.DecodeCell(fieldIndex);
        if (firstDecode)
        {
            counters.RecordConversion(1);
        }
        staleReason = null;
        return true;
    }

    internal SourceRowToken? TryGetRowToken(long expectedGeneration, int rowIndex)
    {
        if (_disposed || expectedGeneration <= 0 || expectedGeneration != _batchGeneration || (uint)rowIndex >= (uint)_rows.Length)
        {
            return null;
        }
        return _rows[rowIndex].RowToken;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _batchGeneration++;
        _rows = Array.Empty<SourceBatchRow>();
        _currentResidencyBytes = 0;
        _budget?.Release(ref _budgetLease);
    }
}

/// <summary>
/// Lifetime lease over one active batch generation in <see cref="SourceBatchOwner"/> (II-14 §17).
/// </summary>
public sealed class SourceBatchLease
{
    private readonly SourceBatchOwner _owner;
    private readonly long _generation;

    internal SourceBatchLease(SourceBatchOwner owner, long generation)
    {
        _owner = owner;
        _generation = generation;
    }

    public long BatchGeneration => _generation;

    public bool IsLive => !_owner.IsDisposed && _generation > 0 && _owner.BatchGeneration == _generation;

    public int RowCount => IsLive ? _owner.CurrentRowCount : 0;

    public SourceEncodedCell DemandField(int rowIndex, int fieldIndex, SourceCostCounters counters)
    {
        if (!_owner.TryDemandField(_generation, rowIndex, fieldIndex, counters, out SourceEncodedCell cell, out string? reason))
        {
            throw new ObjectDisposedException(nameof(SourceBatchLease), reason);
        }
        return cell;
    }

    public SourceRowToken ReadRowToken(int rowIndex)
    {
        return _owner.TryGetRowToken(_generation, rowIndex)
            ?? throw new ObjectDisposedException(nameof(SourceBatchLease), "Batch lease expired after next destructive fetch.");
    }
}

/// <summary>
/// Physical plan for linked-source access (II-14 §17):
/// <c>SourceScan(projected_fields, qualified_candidate) -&gt; local residual -&gt; ordinary operators</c>.
/// </summary>
public sealed record SourceScanPlan(
    SourceBinding Binding,
    CandidateProof Proof,
    IReadOnlyList<SourceProjectedField> ProjectedFields,
    string? PushedCandidatePredicate,
    IReadOnlyList<string> LocalResiduals,
    IReadOnlyList<SourceParameterBinding> ParameterBindings,
    string OrdinaryOperatorsSummary,
    int MaxBatchRows = 128,
    long MaxBatchBytes = 256 * 1024)
{
    public string VisiblePlanText =>
        $"SourceScan({Binding.Schema.SourceTableName}[{string.Join(",", ProjectedFields.Select(static f => f.IsHidden ? f.ExternalName + "*" : f.ExternalName))}], " +
        $"proof={Proof.Kind}, capGen={Proof.CapabilityGeneration}, schemaGen={Proof.SchemaGeneration}, " +
        $"pushed={PushedCandidatePredicate ?? "<none>"}) -> " +
        $"LocalResidual({(LocalResiduals.Count == 0 ? "<none>" : string.Join(", ", LocalResiduals))}) -> " +
        $"{OrdinaryOperatorsSummary}";
}

/// <summary>
/// Executes a <see cref="SourceScanPlan"/> under the non-restart rule (II-14 §17, T-PLAT-32):
/// once execution starts or an external effect/prefix is observed, a mid-stream failure emits the prefix
/// and error occurrence and forbids discarding the prefix to restart locally. Local fallback is permitted
/// ONLY pre-execution or after an explicitly proven <c>NoEffectRejection</c>.
/// </summary>
public sealed class SourceScanExecutor
{
    private readonly List<SourceBatchRow> _emittedPrefix = [];

    public SourceScanExecutor(SourceScanPlan plan, SourceOperation operation, SourceCostCounters counters)
    {
        Plan = plan ?? throw new ArgumentNullException(nameof(plan));
        Operation = operation ?? throw new ArgumentNullException(nameof(operation));
        Counters = counters ?? throw new ArgumentNullException(nameof(counters));
    }

    public SourceScanPlan Plan { get; }

    public SourceOperation Operation { get; }

    public SourceCostCounters Counters { get; }

    public bool ExecutionStarted { get; private set; }

    public IReadOnlyList<SourceBatchRow> EmittedPrefix => _emittedPrefix;

    public SqlFailure? MidStreamFailure { get; private set; }

    /// <summary>
    /// Record an explicit pre-execution or zero-effect adapter rejection, which permits local fallback.
    /// </summary>
    public void RecordPreExecutionNoEffectRejection(SqlFailure rejection)
    {
        ArgumentNullException.ThrowIfNull(rejection);
        if (ExecutionStarted || _emittedPrefix.Count > 0)
        {
            throw new InvalidOperationException("Cannot record pre-execution no-effect rejection after execution has started.");
        }
        Operation.MarkFailedBeforeEffects(rejection, explicitNoEffectRejection: true, snapshot: "ExplicitNoEffectRejection");
        MidStreamFailure = rejection;
    }

    public void BeginRemoteExecution()
    {
        ExecutionStarted = true;
        Counters.RecordSourceOpen();
        Counters.RecordSourceRequest();
        Operation.MarkSubmitted();
    }

    public void AcceptPrefixRow(SourceBatchRow row, long rowBytes)
    {
        ArgumentNullException.ThrowIfNull(row);
        ExecutionStarted = true;
        _emittedPrefix.Add(row);
        Operation.RecordProgress(rowsObservedDelta: 1, bytesTransferredDelta: rowBytes, externalEffectAccepted: true);
    }

    public void RecordMidStreamFailure(SqlFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ExecutionStarted = true;
        MidStreamFailure = failure;
        Operation.MarkFailedAfterEffects(failure, snapshot: $"MidStreamFailureAfterPrefix={_emittedPrefix.Count}");
    }

    /// <summary>
    /// Check whether a local-plan fallback/restart is legal (II-14 §17, T-PLAT-32).
    /// Returns false after execution starts or any prefix/external effect was observed.
    /// </summary>
    public bool TryFallbackToLocal(out string? refusalReason)
    {
        if (ExecutionStarted || _emittedPrefix.Count > 0 || !Operation.CanFallbackToLocal)
        {
            refusalReason =
                $"NotModelled.LinkedSource.NonRestartAfterExecutionStarted: cannot discard {_emittedPrefix.Count} prefix row(s) " +
                $"and restart locally after execution started or external effects occurred (II-14 §17, T-PLAT-32).";
            return false;
        }
        refusalReason = null;
        return true;
    }
}
