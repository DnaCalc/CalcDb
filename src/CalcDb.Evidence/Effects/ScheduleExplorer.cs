namespace CalcDb.Evidence.Effects;

/// <summary>
/// Logical identity of one scheduling decision (II-15 §18, T-EVID-25, T-EVID-26).
/// Keyed by logical operation, kind, generation, resource, and argument digest — never a branch ordinal alone.
/// </summary>
public sealed record ScheduleChoiceIdentity(
    ulong OperationId,
    string Kind,
    ulong Generation,
    string ArgumentDigest,
    ulong ResourceId = 0)
{
    public bool IsPreemption { get; init; }

    public string FormatCompact() => $"{OperationId}:{Kind}:g{Generation}:r{ResourceId}:{ArgumentDigest}";
}

/// <summary>
/// Canonical full-sequence prefix of <see cref="ScheduleChoiceIdentity"/> values (II-15 §18).
/// Equality and hashing cover the entire choice sequence, not just the tail element.
/// </summary>
public sealed class SchedulePrefix : IEquatable<SchedulePrefix>
{
    public static SchedulePrefix Empty { get; } = new([]);

    private readonly ScheduleChoiceIdentity[] _choices;
    private readonly string _canonicalKey;

    private SchedulePrefix(ScheduleChoiceIdentity[] choices)
    {
        _choices = choices;
        var writer = new CanonicalWriter("calcdb.schedule-prefix/1");
        writer.Int32("count", choices.Length);
        foreach (ScheduleChoiceIdentity c in choices)
        {
            writer.Begin("choice")
                .Int64("op", unchecked((long)c.OperationId))
                .Text("kind", c.Kind)
                .Int64("gen", unchecked((long)c.Generation))
                .Int64("res", unchecked((long)c.ResourceId))
                .Text("arg", c.ArgumentDigest)
                .Bool("preempt", c.IsPreemption);
        }
        _canonicalKey = writer.Sha256Hex();
    }

    public IReadOnlyList<ScheduleChoiceIdentity> Choices => _choices;

    public int Count => _choices.Length;

    public int PreemptionCount
    {
        get
        {
            int count = 0;
            foreach (ScheduleChoiceIdentity c in _choices)
            {
                if (c.IsPreemption)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public string CanonicalKey => _canonicalKey;

    public SchedulePrefix Append(ScheduleChoiceIdentity choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        var next = new ScheduleChoiceIdentity[_choices.Length + 1];
        Array.Copy(_choices, next, _choices.Length);
        next[^1] = choice;
        return new SchedulePrefix(next);
    }

    public SchedulePrefix Slice(int length)
    {
        if (length < 0 || length > _choices.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }
        if (length == 0)
        {
            return Empty;
        }
        if (length == _choices.Length)
        {
            return this;
        }
        var slice = new ScheduleChoiceIdentity[length];
        Array.Copy(_choices, slice, length);
        return new SchedulePrefix(slice);
    }

    public static SchedulePrefix From(IEnumerable<ScheduleChoiceIdentity> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        ScheduleChoiceIdentity[] array = [.. choices];
        return array.Length == 0 ? Empty : new SchedulePrefix(array);
    }

    public bool Equals(SchedulePrefix? other)
    {
        if (other is null)
        {
            return false;
        }
        if (ReferenceEquals(this, other))
        {
            return true;
        }
        if (_choices.Length != other._choices.Length || !string.Equals(_canonicalKey, other._canonicalKey, StringComparison.Ordinal))
        {
            return false;
        }
        for (int i = 0; i < _choices.Length; i++)
        {
            if (!_choices[i].Equals(other._choices[i]))
            {
                return false;
            }
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is SchedulePrefix other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(_canonicalKey);

    public override string ToString() => _choices.Length == 0
        ? "<empty>"
        : string.Join(" -> ", _choices.Select(c => c.FormatCompact()));
}

/// <summary>
/// Scopes <c>seen_prefixes</c> to one frozen case, effect model, engine build, and prerequisite fault plan (II-15 §18, T-EVID-26).
/// </summary>
public sealed record ScheduleCampaignScope(
    string CaseId,
    string ModelRevision,
    string EngineBuild,
    string FaultPlanKey);

/// <summary>
/// One enabled branch point observed during a deterministic trial (II-15 §18).
/// <paramref name="ParentExecutedCount"/> is the count of executed choices preceding this branch.
/// </summary>
public sealed record EnabledBranchPoint(
    int ParentExecutedCount,
    ScheduleChoiceIdentity Chosen,
    IReadOnlyList<ScheduleChoiceIdentity> EnabledSet);

/// <summary>Outcome of executing one fresh deterministic trial under a requested prefix.</summary>
public sealed record ScheduleTrialResult
{
    /// <summary>All choices actually executed by this trial (both forced prefix steps and default continuations).</summary>
    public required IReadOnlyList<ScheduleChoiceIdentity> ExecutedChoices { get; init; }

    /// <summary>Branch points encountered during execution, with their full enabled choice sets.</summary>
    public required IReadOnlyList<EnabledBranchPoint> RecordedEnabledChoices { get; init; }

    public bool Diverged { get; init; }

    public int? DivergedAtStep { get; init; }

    public string? DivergenceReason { get; init; }

    public bool OwnershipPassed { get; init; } = true;

    public IReadOnlyList<string> OwnershipViolations { get; init; } = [];

    public string? OutcomeSummary { get; init; }

    public EffectTraceDecodeResult? Trace { get; init; }
}

public enum ScheduleExclusionReason
{
    DepthBound = 1,
    PreemptionBound = 2,
    TrialBound = 3,
    SeenBudgetExhausted = 4,
    QueueBudgetExhausted = 5,
}

/// <summary>
/// Per-prefix bookkeeping keeping <c>Admitted</c>, <c>Queued</c>, <c>Executed</c>, <c>Divergent</c>, and
/// <c>Excluded</c> dispositions strictly distinct (II-15 §18, T-EVID-25).
/// </summary>
public sealed record SchedulePrefixReceipt
{
    public required SchedulePrefix Prefix { get; init; }

    public bool Admitted { get; init; }

    public bool Queued { get; init; }

    public bool Executed { get; init; }

    public bool Divergent { get; init; }

    public bool Excluded { get; init; }

    public int? QueueOrder { get; init; }

    public int ExecutionCount { get; init; }

    public ScheduleExclusionReason? ExclusionReason { get; init; }

    public string? DivergenceReason { get; init; }

    public string? LastOutcomeSummary { get; init; }
}

public sealed record ScheduleExplorationLimits(
    int MaxTrials = 1024,
    int MaxDepth = 64,
    int MaxPreemptions = 16,
    int MaxSeenPrefixes = 8192,
    int MaxQueueItems = 4096,
    ulong? Seed = null);

public sealed record ScheduleTrialRecord(
    int TrialIndex,
    SchedulePrefix RequestedPrefix,
    SchedulePrefix ExecutedPrefix,
    ScheduleTrialResult Result);

public sealed record ExcludedPrefixRecord(
    SchedulePrefix Prefix,
    ScheduleExclusionReason Reason,
    string Detail);

public sealed record ScheduleExplorationResult
{
    public required ScheduleCampaignScope Scope { get; init; }

    public required ScheduleExplorationLimits Limits { get; init; }

    public required IReadOnlyList<ScheduleTrialRecord> Trials { get; init; }

    public required IReadOnlyDictionary<SchedulePrefix, SchedulePrefixReceipt> Receipts { get; init; }

    public required IReadOnlyList<SchedulePrefix> RemainingFrontier { get; init; }

    public required IReadOnlyList<ExcludedPrefixRecord> ExcludedCombinations { get; init; }

    public required IReadOnlyList<ScheduleTrialRecord> DivergentTrials { get; init; }

    public bool HitTrialLimit { get; init; }

    public bool EvidenceFailed { get; init; }

    public string? EvidenceFailureReason { get; init; }

    /// <summary>
    /// True only when the bounded model frontier emptied without hitting any bound, exclusion, divergence, or evidence failure.
    /// </summary>
    public bool ModelFrontierCompleted =>
        RemainingFrontier.Count == 0
        && ExcludedCombinations.Count == 0
        && DivergentTrials.Count == 0
        && !HitTrialLimit
        && !EvidenceFailed;

    /// <summary>
    /// A bounded deterministic run is never exhaustive over native OS/hardware instruction interleavings (II-15 §18).
    /// </summary>
    public bool IsExhaustiveOverNativeInterleavings => false;
}

/// <summary>
/// Canonical prefix schedule explorer implementing <c>ExploreSchedules</c> (II-15 §18, T-EVID-25, T-EVID-26).
/// </summary>
public static class ScheduleExplorer
{
    public static ScheduleExplorationResult ExploreSchedules(
        ScheduleCampaignScope scope,
        ScheduleExplorationLimits limits,
        Func<SchedulePrefix, ScheduleTrialResult> runFreshWithPrefix)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(runFreshWithPrefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxTrials, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(limits.MaxDepth);
        ArgumentOutOfRangeException.ThrowIfNegative(limits.MaxPreemptions);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxSeenPrefixes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxQueueItems, 1);

        HashSet<SchedulePrefix> seenPrefixes = [];
        Queue<SchedulePrefix> frontier = new();
        Dictionary<SchedulePrefix, SchedulePrefixReceipt> receipts = [];
        List<ScheduleTrialRecord> trials = [];
        List<ExcludedPrefixRecord> excluded = [];
        List<ScheduleTrialRecord> divergent = [];
        int queueSequence = 0;

        seenPrefixes.Add(SchedulePrefix.Empty);
        frontier.Enqueue(SchedulePrefix.Empty);
        receipts[SchedulePrefix.Empty] = new SchedulePrefixReceipt
        {
            Prefix = SchedulePrefix.Empty,
            Admitted = true,
            Queued = true,
            QueueOrder = queueSequence++,
        };

        bool hitTrialLimit = false;
        bool evidenceFailed = false;
        string? evidenceFailureReason = null;

        while (frontier.Count > 0)
        {
            if (trials.Count >= limits.MaxTrials)
            {
                hitTrialLimit = true;
                break;
            }

            SchedulePrefix requested = frontier.Dequeue();
            ScheduleTrialResult result = runFreshWithPrefix(requested);
            var actualExecuted = SchedulePrefix.From(result.ExecutedChoices);
            var trialRecord = new ScheduleTrialRecord(trials.Count, requested, actualExecuted, result);
            trials.Add(trialRecord);

            if (result.Diverged)
            {
                divergent.Add(trialRecord);
            }

            // Record every actually executed prefix (including default continuations) BEFORE admitting alternatives.
            // Empty prefix counts as executed on every run that entered the harness.
            if (!RecordExecutedPrefix(SchedulePrefix.Empty, result, seenPrefixes, receipts, limits, out string? emptyFail))
            {
                evidenceFailed = true;
                evidenceFailureReason = emptyFail;
                break;
            }

            SchedulePrefix executedSoFar = SchedulePrefix.Empty;
            foreach (ScheduleChoiceIdentity choice in result.ExecutedChoices)
            {
                executedSoFar = executedSoFar.Append(choice);
                if (!RecordExecutedPrefix(executedSoFar, result, seenPrefixes, receipts, limits, out string? execFail))
                {
                    evidenceFailed = true;
                    evidenceFailureReason = execFail;
                    break;
                }
            }

            if (evidenceFailed)
            {
                break;
            }

            // If a trial diverged before executing its full requested prefix, mark the requested prefix Divergent
            // WITHOUT granting Executed receipts to the unexecuted suffix (II-15 §18).
            if (result.Diverged)
            {
                SchedulePrefixReceipt reqReceipt = receipts.TryGetValue(requested, out SchedulePrefixReceipt? existingReq)
                    ? existingReq
                    : new SchedulePrefixReceipt { Prefix = requested };
                receipts[requested] = reqReceipt with
                {
                    Divergent = true,
                    DivergenceReason = result.DivergenceReason,
                    LastOutcomeSummary = result.OutcomeSummary,
                };
            }

            bool ownershipFailed = !result.OwnershipPassed || (result.OwnershipViolations is { Count: > 0 });
            if (ownershipFailed)
            {
                evidenceFailed = true;
                evidenceFailureReason = result.OwnershipViolations is { Count: > 0 }
                    ? $"Trial {trialRecord.TrialIndex} ownership check failed: {string.Join("; ", result.OwnershipViolations)}"
                    : $"Trial {trialRecord.TrialIndex} reported OwnershipPassed == false.";
                break;
            }

            // Admit alternatives from recorded enabled branch points.
            foreach (EnabledBranchPoint branch in result.RecordedEnabledChoices)
            {
                if (branch is null || branch.Chosen is null || branch.EnabledSet is null)
                {
                    evidenceFailed = true;
                    evidenceFailureReason = "Recorded enabled branch point contains a null branch, chosen identity, or enabled set.";
                    break;
                }

                if (branch.ParentExecutedCount < 0 || branch.ParentExecutedCount >= result.ExecutedChoices.Count)
                {
                    evidenceFailed = true;
                    evidenceFailureReason = $"Branch ParentExecutedCount {branch.ParentExecutedCount} is out of bounds for {result.ExecutedChoices.Count} executed choices.";
                    break;
                }

                ScheduleChoiceIdentity executedAtBranch = result.ExecutedChoices[branch.ParentExecutedCount];
                if (!executedAtBranch.Equals(branch.Chosen))
                {
                    evidenceFailed = true;
                    evidenceFailureReason = $"Branch at step {branch.ParentExecutedCount} recorded Chosen={branch.Chosen.FormatCompact()}, which does not match ExecutedChoices[{branch.ParentExecutedCount}]={executedAtBranch.FormatCompact()}.";
                    break;
                }

                bool chosenInEnabledSet = false;
                foreach (ScheduleChoiceIdentity enabled in branch.EnabledSet)
                {
                    if (enabled is null)
                    {
                        evidenceFailed = true;
                        evidenceFailureReason = $"Branch at step {branch.ParentExecutedCount} contains a null identity in EnabledSet.";
                        break;
                    }
                    if (enabled.Equals(branch.Chosen))
                    {
                        chosenInEnabledSet = true;
                    }
                }
                if (evidenceFailed)
                {
                    break;
                }
                if (!chosenInEnabledSet)
                {
                    evidenceFailed = true;
                    evidenceFailureReason = $"Branch at step {branch.ParentExecutedCount} recorded Chosen={branch.Chosen.FormatCompact()}, which is absent from EnabledSet.";
                    break;
                }

                SchedulePrefix parentPrefix = actualExecuted.Slice(branch.ParentExecutedCount);
                foreach (ScheduleChoiceIdentity alternative in branch.EnabledSet)
                {
                    if (alternative.Equals(branch.Chosen))
                    {
                        continue;
                    }

                    SchedulePrefix nextPrefix = parentPrefix.Append(alternative);
                    if (seenPrefixes.Contains(nextPrefix))
                    {
                        continue;
                    }
                    if (nextPrefix.Count > limits.MaxDepth)
                    {
                        RecordExcluded(nextPrefix, ScheduleExclusionReason.DepthBound, $"Depth {nextPrefix.Count} exceeds MaxDepth {limits.MaxDepth}.", receipts, excluded);
                        continue;
                    }
                    if (nextPrefix.PreemptionCount > limits.MaxPreemptions)
                    {
                        RecordExcluded(nextPrefix, ScheduleExclusionReason.PreemptionBound, $"Preemptions {nextPrefix.PreemptionCount} exceeds MaxPreemptions {limits.MaxPreemptions}.", receipts, excluded);
                        continue;
                    }

                    if (!AdmitPrefixOnce(nextPrefix, seenPrefixes, frontier, receipts, limits, ref queueSequence, out ScheduleExclusionReason? budgetReason, out string? budgetDetail))
                    {
                        if (budgetReason is not null)
                        {
                            RecordExcluded(nextPrefix, budgetReason.Value, budgetDetail!, receipts, excluded);
                        }
                    }
                }
            }

            if (evidenceFailed)
            {
                break;
            }
        }

        return new ScheduleExplorationResult
        {
            Scope = scope,
            Limits = limits,
            Trials = trials,
            Receipts = receipts,
            RemainingFrontier = [.. frontier],
            ExcludedCombinations = excluded,
            DivergentTrials = divergent,
            HitTrialLimit = hitTrialLimit,
            EvidenceFailed = evidenceFailed,
            EvidenceFailureReason = evidenceFailureReason,
        };
    }

    /// <summary>
    /// Retain execution receipt and insert canonical prefix into <paramref name="seenPrefixes"/> if absent,
    /// without enqueueing it and preserving any existing queue receipt (II-15 §18).
    /// </summary>
    public static bool RecordExecutedPrefix(
        SchedulePrefix executedPrefix,
        ScheduleTrialResult result,
        HashSet<SchedulePrefix> seenPrefixes,
        Dictionary<SchedulePrefix, SchedulePrefixReceipt> receipts,
        ScheduleExplorationLimits limits,
        out string? failureReason)
    {
        ArgumentNullException.ThrowIfNull(executedPrefix);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(seenPrefixes);
        ArgumentNullException.ThrowIfNull(receipts);
        ArgumentNullException.ThrowIfNull(limits);

        if (!seenPrefixes.Contains(executedPrefix))
        {
            if (seenPrefixes.Count >= limits.MaxSeenPrefixes)
            {
                failureReason = $"Seen-prefix budget exhausted ({seenPrefixes.Count} >= {limits.MaxSeenPrefixes}) while recording executed prefix {executedPrefix}.";
                return false;
            }
            seenPrefixes.Add(executedPrefix);
        }

        SchedulePrefixReceipt prior = receipts.TryGetValue(executedPrefix, out SchedulePrefixReceipt? existing)
            ? existing
            : new SchedulePrefixReceipt { Prefix = executedPrefix };

        receipts[executedPrefix] = prior with
        {
            Admitted = true,
            Executed = true,
            ExecutionCount = prior.ExecutionCount + 1,
            LastOutcomeSummary = result.OutcomeSummary,
        };

        failureReason = null;
        return true;
    }

    /// <summary>
    /// Atomically check canonical prefix identity, reserve both seen-set and queue capacity, then insert into
    /// <paramref name="seenPrefixes"/> and enqueue into <paramref name="frontier"/> (II-15 §18).
    /// </summary>
    public static bool AdmitPrefixOnce(
        SchedulePrefix nextPrefix,
        HashSet<SchedulePrefix> seenPrefixes,
        Queue<SchedulePrefix> frontier,
        Dictionary<SchedulePrefix, SchedulePrefixReceipt> receipts,
        ScheduleExplorationLimits limits,
        ref int queueSequence,
        out ScheduleExclusionReason? failureReason,
        out string? failureDetail)
    {
        ArgumentNullException.ThrowIfNull(nextPrefix);
        ArgumentNullException.ThrowIfNull(seenPrefixes);
        ArgumentNullException.ThrowIfNull(frontier);
        ArgumentNullException.ThrowIfNull(receipts);
        ArgumentNullException.ThrowIfNull(limits);

        if (seenPrefixes.Contains(nextPrefix))
        {
            failureReason = null;
            failureDetail = null;
            return false;
        }

        if (seenPrefixes.Count >= limits.MaxSeenPrefixes)
        {
            failureReason = ScheduleExclusionReason.SeenBudgetExhausted;
            failureDetail = $"Cannot admit {nextPrefix}: MaxSeenPrefixes ({limits.MaxSeenPrefixes}) reached.";
            return false;
        }

        if (frontier.Count >= limits.MaxQueueItems)
        {
            failureReason = ScheduleExclusionReason.QueueBudgetExhausted;
            failureDetail = $"Cannot admit {nextPrefix}: MaxQueueItems ({limits.MaxQueueItems}) reached.";
            return false;
        }

        seenPrefixes.Add(nextPrefix);
        frontier.Enqueue(nextPrefix);

        SchedulePrefixReceipt prior = receipts.TryGetValue(nextPrefix, out SchedulePrefixReceipt? existing)
            ? existing
            : new SchedulePrefixReceipt { Prefix = nextPrefix };

        receipts[nextPrefix] = prior with
        {
            Admitted = true,
            Queued = true,
            QueueOrder = prior.QueueOrder ?? queueSequence++,
        };

        failureReason = null;
        failureDetail = null;
        return true;
    }

    private static void RecordExcluded(
        SchedulePrefix prefix,
        ScheduleExclusionReason reason,
        string detail,
        Dictionary<SchedulePrefix, SchedulePrefixReceipt> receipts,
        List<ExcludedPrefixRecord> excluded)
    {
        excluded.Add(new ExcludedPrefixRecord(prefix, reason, detail));
        SchedulePrefixReceipt prior = receipts.TryGetValue(prefix, out SchedulePrefixReceipt? existing)
            ? existing
            : new SchedulePrefixReceipt { Prefix = prefix };

        receipts[prefix] = prior with
        {
            Excluded = true,
            ExclusionReason = reason,
        };
    }
}
