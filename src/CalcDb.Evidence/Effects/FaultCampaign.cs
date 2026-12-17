namespace CalcDb.Evidence.Effects;

public enum FaultResourceClass
{
    Allocation = 1,
    StorageIo = 2,
    TempIo = 3,
    Lock = 4,
    Callback = 5,
    ForeignCall = 6,
    Flush = 7,
    Extent = 8,
    Close = 9,
}

public enum FaultActionKind
{
    ReserveDenial = 1,
    AllocatorFailureAfterReservation = 2,
    DiagnosticConstructionFailure = 3,
    RejectBeforeSubmission = 4,
    ShortProgress = 5,
    ExceptionalCompletionWithPossibleEffect = 6,
    LostTerminalDelivery = 7,
    FlushFailure = 8,
    ExtentUncertainty = 9,
    CloseFailure = 10,
    Custom = 11,
}

public enum FaultMode
{
    Once = 1,
    Continuing = 2,
}

/// <summary>
/// Typed failure target site scoped to logical operation, occurrence, and argument digest (II-15 §19).
/// </summary>
public sealed record FaultSite(
    string SiteId,
    FaultResourceClass ResourceClass,
    FaultActionKind ActionKind,
    string LogicalOperation,
    int Occurrence,
    string ArgumentDigest);

public sealed record FaultTarget(FaultSite Site, FaultMode Mode);

public sealed record ScheduleConstraint(int StepIndex, ScheduleChoiceIdentity Choice);

/// <summary>
/// Prerequisite-retaining fault plan in the <c>SweepFaults</c> frontier (II-15 §19, T-EVID-26).
/// Keyed by prerequisite faults, schedule constraints, next site, occurrence, argument digest, and mode.
/// </summary>
public sealed record FaultPlan
{
    public static FaultPlan Healthy { get; } = new()
    {
        PrerequisiteFaults = [],
        ScheduleConstraints = [],
        NextTarget = null,
        ContextKey = ComputeContextKey([], [], null),
    };

    public required IReadOnlyList<FaultTarget> PrerequisiteFaults { get; init; }

    public required IReadOnlyList<ScheduleConstraint> ScheduleConstraints { get; init; }

    public FaultTarget? NextTarget { get; init; }

    public required string ContextKey { get; init; }

    public int FaultDepth => PrerequisiteFaults.Count + (NextTarget is null ? 0 : 1);

    public bool IsHealthyBaseline => PrerequisiteFaults.Count == 0 && NextTarget is null;

    public static FaultPlan CreateSingleton(
        FaultSite site,
        FaultMode mode,
        IReadOnlyList<ScheduleConstraint>? scheduleConstraints = null)
    {
        ArgumentNullException.ThrowIfNull(site);
        IReadOnlyList<ScheduleConstraint> constraints = scheduleConstraints ?? [];
        var target = new FaultTarget(site, mode);
        return new FaultPlan
        {
            PrerequisiteFaults = [],
            ScheduleConstraints = constraints,
            NextTarget = target,
            ContextKey = ComputeContextKey([], constraints, target),
        };
    }

    public FaultPlan Extend(
        IReadOnlyList<ScheduleConstraint> observedConstraints,
        FaultSite nextSite,
        FaultMode nextMode)
    {
        ArgumentNullException.ThrowIfNull(observedConstraints);
        ArgumentNullException.ThrowIfNull(nextSite);
        if (NextTarget is null)
        {
            return CreateSingleton(nextSite, nextMode, observedConstraints);
        }

        FaultTarget[] nextPrerequisites = [.. PrerequisiteFaults, NextTarget];
        var mergedConstraints = new SortedDictionary<int, ScheduleConstraint>();
        foreach (ScheduleConstraint c in ScheduleConstraints)
        {
            mergedConstraints[c.StepIndex] = c;
        }
        foreach (ScheduleConstraint c in observedConstraints)
        {
            mergedConstraints[c.StepIndex] = c;
        }
        ScheduleConstraint[] combinedConstraints = [.. mergedConstraints.Values];
        var nextTarget = new FaultTarget(nextSite, nextMode);
        return new FaultPlan
        {
            PrerequisiteFaults = nextPrerequisites,
            ScheduleConstraints = combinedConstraints,
            NextTarget = nextTarget,
            ContextKey = ComputeContextKey(nextPrerequisites, combinedConstraints, nextTarget),
        };
    }

    public static string ComputeContextKey(
        IReadOnlyList<FaultTarget> prerequisites,
        IReadOnlyList<ScheduleConstraint> constraints,
        FaultTarget? nextTarget)
    {
        var writer = new CanonicalWriter("calcdb.fault-plan/1");
        writer.List("prerequisites", prerequisites, static (w, t) => WriteTarget(w, t));
        writer.List("constraints", constraints, static (w, c) =>
        {
            w.Begin("constraint")
                .Int32("step", c.StepIndex)
                .Int64("op", unchecked((long)c.Choice.OperationId))
                .Text("kind", c.Choice.Kind)
                .Int64("gen", unchecked((long)c.Choice.Generation))
                .Int64("res", unchecked((long)c.Choice.ResourceId))
                .Text("arg", c.Choice.ArgumentDigest);
        });
        writer.Bool("hasNext", nextTarget is not null);
        if (nextTarget is not null)
        {
            WriteTarget(writer, nextTarget);
        }
        return writer.Sha256Hex();
    }

    private static void WriteTarget(CanonicalWriter w, FaultTarget t)
    {
        w.Begin("faultTarget")
            .Text("site", t.Site.SiteId)
            .Int32("class", (int)t.Site.ResourceClass)
            .Int32("action", (int)t.Site.ActionKind)
            .Text("op", t.Site.LogicalOperation)
            .Int32("occ", t.Site.Occurrence)
            .Text("arg", t.Site.ArgumentDigest)
            .Int32("mode", (int)t.Mode);
    }
}

/// <summary>
/// Explicit residual ownership at an unresolved native outcome (II-15 §19, T-EVID-29).
/// Intentional residual owners are asserted with their retained bytes and permitted next actions rather than hidden or
/// treated as leaks.
/// </summary>
public sealed record ResidualOwner(
    string OwnerId,
    string ResourceKind,
    ulong RetainedBytes,
    IReadOnlyList<string> PermittedNextActions,
    bool IsIntentionalResidual = true);

/// <summary>Boundary conservation counts checked after a trial (II-15 §19).</summary>
public sealed record ConservationSnapshot
{
    public bool IsUnresolvedOutcome { get; init; }

    public int UnexplainedPins { get; init; }

    public int UnaccountedAllocations { get; init; }

    public int PendingEffectsWithoutSourceBuffer { get; init; }

    public int UnbackedRetainedOldPages { get; init; }

    public int StaleGenerationResults { get; init; }

    public IReadOnlyList<ResidualOwner> ResidualOwners { get; init; } = [];

    public ConservationVerdict Check()
    {
        List<string> violations = [];
        if (UnexplainedPins > 0)
        {
            violations.Add($"Unexplained pins: {UnexplainedPins}.");
        }
        if (UnaccountedAllocations > 0)
        {
            violations.Add($"Unaccounted allocations: {UnaccountedAllocations}.");
        }
        if (PendingEffectsWithoutSourceBuffer > 0)
        {
            violations.Add($"Submitted effects missing source buffer retention: {PendingEffectsWithoutSourceBuffer}.");
        }
        if (UnbackedRetainedOldPages > 0)
        {
            violations.Add($"Retained old pages without valid backing: {UnbackedRetainedOldPages}.");
        }
        if (StaleGenerationResults > 0)
        {
            violations.Add($"Late results mismatched generation: {StaleGenerationResults}.");
        }

        if (!IsUnresolvedOutcome && ResidualOwners.Count > 0)
        {
            violations.Add($"Clean shutdown left {ResidualOwners.Count} residual owner(s).");
        }
        else
        {
            foreach (ResidualOwner owner in ResidualOwners)
            {
                if (!owner.IsIntentionalResidual)
                {
                    violations.Add($"Unintentional residual owner '{owner.OwnerId}' ({owner.ResourceKind}).");
                }
                else if (owner.PermittedNextActions.Count == 0)
                {
                    violations.Add($"Residual owner '{owner.OwnerId}' declares no permitted next actions.");
                }
            }
        }

        return new ConservationVerdict(violations.Count == 0, violations);
    }
}

public sealed record ConservationVerdict(bool Passed, IReadOnlyList<string> Violations);

/// <summary>
/// Commit-survival evidence for crash/fault inspection (II-15 §21, T-EVID-29).
/// Preserves required, allowed, and forbidden survivors separately from any opener "clean" status.
/// </summary>
public sealed record CommitSurvivalEvidence
{
    public required string ProposedRelationVersion { get; init; }

    public required IReadOnlyList<string> RequiredSurvivors { get; init; }

    public IReadOnlyList<string> AllowedSurvivors { get; init; } = [];

    public IReadOnlyList<string> ForbiddenSurvivors { get; init; } = [];

    public required IReadOnlyList<string> ObservedAfterOrdinaryOpen { get; init; }

    public required IReadOnlyList<string> ObservedAfterRepair { get; init; }

    public bool OrdinaryOpenClaimedClean { get; init; }

    public bool RepairClaimedClean { get; init; }

    public bool HasUnknownCorrespondence { get; init; }

    public string? CorrespondenceLimitationNote { get; init; }

    public CommitSurvivalVerdict Evaluate()
    {
        HashSet<string> ordSet = new(ObservedAfterOrdinaryOpen, StringComparer.Ordinal);
        HashSet<string> repSet = new(ObservedAfterRepair, StringComparer.Ordinal);

        List<string> missingOrdinary = [];
        List<string> missingRepair = [];
        foreach (string req in RequiredSurvivors)
        {
            if (!ordSet.Contains(req))
            {
                missingOrdinary.Add(req);
            }
            if (!repSet.Contains(req))
            {
                missingRepair.Add(req);
            }
        }

        List<string> forbiddenObserved = [];
        foreach (string forb in ForbiddenSurvivors)
        {
            if (ordSet.Contains(forb) || repSet.Contains(forb))
            {
                forbiddenObserved.Add(forb);
            }
        }

        bool passes = missingOrdinary.Count == 0
            && missingRepair.Count == 0
            && forbiddenObserved.Count == 0
            && !HasUnknownCorrespondence;

        return new CommitSurvivalVerdict(
            Passes: passes,
            ProposedRelationVersion: ProposedRelationVersion,
            MissingRequiredInOrdinaryOpen: missingOrdinary,
            MissingRequiredInRepair: missingRepair,
            ForbiddenSurvivorsObserved: forbiddenObserved,
            HasUnknownCorrespondence: HasUnknownCorrespondence,
            OrdinaryOpenClaimedClean: OrdinaryOpenClaimedClean,
            RepairClaimedClean: RepairClaimedClean);
    }
}

public sealed record CommitSurvivalVerdict(
    bool Passes,
    string ProposedRelationVersion,
    IReadOnlyList<string> MissingRequiredInOrdinaryOpen,
    IReadOnlyList<string> MissingRequiredInRepair,
    IReadOnlyList<string> ForbiddenSurvivorsObserved,
    bool HasUnknownCorrespondence,
    bool OrdinaryOpenClaimedClean,
    bool RepairClaimedClean);

public enum FaultTrialStatus
{
    ReachedAndExecuted = 1,
    TargetUnreachableInReplay = 2,
    Divergent = 3,
    EvidenceFailed = 4,
}

public sealed record FaultTrialResult
{
    public required FaultTrialStatus Status { get; init; }

    public required IReadOnlyList<FaultSite> DiscoveredSites { get; init; }

    public IReadOnlyList<ScheduleConstraint> ObservedScheduleConstraints { get; init; } = [];

    public ConservationSnapshot? Conservation { get; init; }

    public CommitSurvivalEvidence? Survival { get; init; }

    public EffectTraceDecodeResult? Trace { get; init; }

    public string? PublicError { get; init; }

    public string? ObservationSummary { get; init; }

    public string? FailureReason { get; init; }
}

public sealed record FaultCampaignLimits(
    int MaxTrials = 512,
    int MaxFaultDepth = 2,
    int MaxRepeatedSiteOccurrences = 2,
    bool EnableOnceMode = true,
    bool EnableContinuingMode = true,
    bool AllowCrossClassCombinations = true);

public sealed record InventorySiteEntry
{
    public required FaultSite Site { get; init; }

    public required bool ReachableFromHealthy { get; init; }

    public required string FirstDiscoveredByContextKey { get; init; }

    public IReadOnlyList<string> VisitedInContextKeys { get; init; } = [];

    public IReadOnlyList<string> UnreachableInContextKeys { get; init; } = [];
}

public sealed record FaultPlanExecution(
    FaultPlan Plan,
    FaultTrialResult Result,
    ConservationVerdict? ConservationVerdict,
    CommitSurvivalVerdict? SurvivalVerdict);

public sealed record ExcludedFaultPlan(FaultPlan Plan, string Reason);

public sealed record FaultCampaignReport
{
    public required FaultTrialResult HealthyBaseline { get; init; }

    public required IReadOnlyList<FaultPlanExecution> VisitedPlans { get; init; }

    public required IReadOnlyList<FaultPlanExecution> UnreachableInReplay { get; init; }

    public required IReadOnlyList<FaultPlanExecution> DivergentContexts { get; init; }

    public required IReadOnlyList<FaultPlanExecution> EvidenceFailedContexts { get; init; }

    public required IReadOnlyList<FaultPlan> RemainingFrontier { get; init; }

    public required IReadOnlyList<ExcludedFaultPlan> ExcludedByPolicy { get; init; }

    public required IReadOnlyList<InventorySiteEntry> DiscoveredInventory { get; init; }

    public bool HitTrialLimit { get; init; }

    public bool IsExhaustive =>
        RemainingFrontier.Count == 0
        && ExcludedByPolicy.Count == 0
        && !HitTrialLimit
        && EvidenceFailedContexts.Count == 0;
}

/// <summary>
/// Prerequisite-preserving fault campaign engine implementing <c>SweepFaults</c> (II-15 §19, T-EVID-26, T-EVID-29).
/// Keeps discovered target inventory separate from the executable frontier.
/// </summary>
public static class FaultCampaign
{
    public static FaultCampaignReport SweepFaults(
        FaultCampaignLimits limits,
        Func<FaultPlan, FaultTrialResult> runFreshWithPlan)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(runFreshWithPlan);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxTrials, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxFaultDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxRepeatedSiteOccurrences, 1);
        if (!limits.EnableOnceMode && !limits.EnableContinuingMode)
        {
            throw new ArgumentException("At least one fault mode (Once or Continuing) must be enabled.", nameof(limits));
        }

        FaultTrialResult healthy = runFreshWithPlan(FaultPlan.Healthy);
        ConservationVerdict? healthyConservation = healthy.Conservation?.Check();
        CommitSurvivalVerdict? healthySurvival = healthy.Survival?.Evaluate();

        Dictionary<string, InventorySiteEntry> inventory = new(StringComparer.Ordinal);
        HashSet<string> seenContextKeys = new(StringComparer.Ordinal);
        Queue<FaultPlan> todo = new();
        List<ExcludedFaultPlan> excluded = [];

        foreach (FaultSite site in healthy.DiscoveredSites)
        {
            RegisterSite(inventory, site, reachableFromHealthy: true, FaultPlan.Healthy.ContextKey);
            foreach (FaultMode mode in AllowedModes(limits))
            {
                EnqueueIfAdmitted(
                    FaultPlan.CreateSingleton(site, mode, healthy.ObservedScheduleConstraints),
                    limits,
                    seenContextKeys,
                    todo,
                    excluded);
            }
        }

        List<FaultPlanExecution> visited = [];
        List<FaultPlanExecution> unreachable = [];
        List<FaultPlanExecution> divergent = [];
        List<FaultPlanExecution> evidenceFailed = [];
        bool hitTrialLimit = false;

        bool healthyVerdictFailed = healthyConservation is { Passed: false } || healthySurvival is { Passes: false };
        if (healthy.Status != FaultTrialStatus.ReachedAndExecuted || healthyVerdictFailed)
        {
            var healthyExec = new FaultPlanExecution(FaultPlan.Healthy, healthy, healthyConservation, healthySurvival);
            if (healthy.Status == FaultTrialStatus.TargetUnreachableInReplay)
            {
                unreachable.Add(healthyExec);
            }
            else if (healthy.Status == FaultTrialStatus.Divergent)
            {
                divergent.Add(healthyExec);
            }
            evidenceFailed.Add(healthyExec);
        }

        while (todo.Count > 0)
        {
            if (visited.Count >= limits.MaxTrials)
            {
                hitTrialLimit = true;
                break;
            }

            FaultPlan plan = todo.Dequeue();
            FaultTrialResult result = runFreshWithPlan(plan);
            ConservationVerdict? conservation = result.Conservation?.Check();
            CommitSurvivalVerdict? survival = result.Survival?.Evaluate();
            var exec = new FaultPlanExecution(plan, result, conservation, survival);
            visited.Add(exec);

            if (plan.NextTarget is { } target)
            {
                string targetKey = SiteInventoryKey(target.Site);
                if (inventory.TryGetValue(targetKey, out InventorySiteEntry? entry))
                {
                    inventory[targetKey] = result.Status == FaultTrialStatus.TargetUnreachableInReplay
                        ? entry with { UnreachableInContextKeys = [.. entry.UnreachableInContextKeys, plan.ContextKey] }
                        : entry with { VisitedInContextKeys = [.. entry.VisitedInContextKeys, plan.ContextKey] };
                }
            }

            bool verdictFailed = conservation is { Passed: false } || survival is { Passes: false };
            if (result.Status == FaultTrialStatus.TargetUnreachableInReplay)
            {
                unreachable.Add(exec);
            }
            else if (result.Status == FaultTrialStatus.Divergent)
            {
                divergent.Add(exec);
            }
            if (result.Status == FaultTrialStatus.EvidenceFailed || verdictFailed)
            {
                evidenceFailed.Add(exec);
            }

            // Record every newly discovered site in the inventory (never erased even if an earlier fault failed)
            // and extend the prerequisite-preserving frontier rather than creating false prerequisite-free singletons.
            foreach (FaultSite site in result.DiscoveredSites)
            {
                RegisterSite(inventory, site, reachableFromHealthy: false, plan.ContextKey);

                foreach (FaultMode mode in AllowedModes(limits))
                {
                    if (plan.NextTarget is { } prior)
                    {
                        if (ShouldExtend(plan, prior, site, mode, limits, out string? skipReason))
                        {
                            FaultPlan extended = plan.Extend(result.ObservedScheduleConstraints, site, mode);
                            EnqueueIfAdmitted(extended, limits, seenContextKeys, todo, excluded);
                        }
                        else if (skipReason is not null)
                        {
                            FaultPlan omitted = plan.Extend(result.ObservedScheduleConstraints, site, mode);
                            excluded.Add(new ExcludedFaultPlan(omitted, skipReason));
                        }
                    }
                }
            }
        }

        return new FaultCampaignReport
        {
            HealthyBaseline = healthy,
            VisitedPlans = visited,
            UnreachableInReplay = unreachable,
            DivergentContexts = divergent,
            EvidenceFailedContexts = evidenceFailed,
            RemainingFrontier = [.. todo],
            ExcludedByPolicy = excluded,
            DiscoveredInventory = [.. inventory.Values],
            HitTrialLimit = hitTrialLimit,
        };
    }

    private static IEnumerable<FaultMode> AllowedModes(FaultCampaignLimits limits)
    {
        if (limits.EnableOnceMode)
        {
            yield return FaultMode.Once;
        }
        if (limits.EnableContinuingMode)
        {
            yield return FaultMode.Continuing;
        }
    }

    private static bool ShouldExtend(
        FaultPlan current,
        FaultTarget prior,
        FaultSite nextSite,
        FaultMode nextMode,
        FaultCampaignLimits limits,
        out string? reason)
    {
        // If any active prerequisite or the prior fault is already Continuing on the exact (SiteId, Occurrence),
        // both Continuing and Once extensions on that target are already covered (not a policy exclusion).
        if ((prior.Mode == FaultMode.Continuing
                && string.Equals(prior.Site.SiteId, nextSite.SiteId, StringComparison.Ordinal)
                && prior.Site.Occurrence == nextSite.Occurrence)
            || current.PrerequisiteFaults.Any(t =>
                t.Mode == FaultMode.Continuing
                && string.Equals(t.Site.SiteId, nextSite.SiteId, StringComparison.Ordinal)
                && t.Site.Occurrence == nextSite.Occurrence))
        {
            reason = null;
            return false;
        }

        if (current.FaultDepth + 1 > limits.MaxFaultDepth)
        {
            reason = $"Fault depth {current.FaultDepth + 1} exceeds MaxFaultDepth {limits.MaxFaultDepth}.";
            return false;
        }

        if (!limits.AllowCrossClassCombinations && prior.Site.ResourceClass != nextSite.ResourceClass)
        {
            reason = $"Cross-class fault combination ({prior.Site.ResourceClass} -> {nextSite.ResourceClass}) disabled by campaign policy.";
            return false;
        }

        int sameSiteCount = 0;
        foreach (FaultTarget t in current.PrerequisiteFaults)
        {
            if (string.Equals(t.Site.SiteId, nextSite.SiteId, StringComparison.Ordinal))
            {
                sameSiteCount++;
            }
        }
        if (string.Equals(prior.Site.SiteId, nextSite.SiteId, StringComparison.Ordinal))
        {
            sameSiteCount++;
        }
        if (sameSiteCount >= limits.MaxRepeatedSiteOccurrences)
        {
            reason = $"Repeated site '{nextSite.SiteId}' reached MaxRepeatedSiteOccurrences ({limits.MaxRepeatedSiteOccurrences}).";
            return false;
        }

        reason = null;
        return true;
    }

    private static void EnqueueIfAdmitted(
        FaultPlan candidate,
        FaultCampaignLimits limits,
        HashSet<string> seenContextKeys,
        Queue<FaultPlan> todo,
        List<ExcludedFaultPlan> excluded)
    {
        if (candidate.FaultDepth > limits.MaxFaultDepth)
        {
            excluded.Add(new ExcludedFaultPlan(candidate, $"Fault depth {candidate.FaultDepth} exceeds MaxFaultDepth {limits.MaxFaultDepth}."));
            return;
        }
        if (seenContextKeys.Add(candidate.ContextKey))
        {
            todo.Enqueue(candidate);
        }
    }

    private static void RegisterSite(
        Dictionary<string, InventorySiteEntry> inventory,
        FaultSite site,
        bool reachableFromHealthy,
        string discoveredByContextKey)
    {
        string key = SiteInventoryKey(site);
        if (!inventory.TryGetValue(key, out InventorySiteEntry? existing))
        {
            inventory[key] = new InventorySiteEntry
            {
                Site = site,
                ReachableFromHealthy = reachableFromHealthy,
                FirstDiscoveredByContextKey = discoveredByContextKey,
            };
        }
        else if (reachableFromHealthy && !existing.ReachableFromHealthy)
        {
            inventory[key] = existing with { ReachableFromHealthy = true };
        }
    }

    private static string SiteInventoryKey(FaultSite s) =>
        $"{s.SiteId}|{(int)s.ResourceClass}|{(int)s.ActionKind}|{s.LogicalOperation}|{s.Occurrence}|{s.ArgumentDigest}";
}
