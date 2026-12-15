namespace CalcDb.Sql.Specialization;

/// <summary>
/// The three required workload families measured separately by the cost model (II-11 §33, T-SQL-83, R-PAR-1/PAR-COST).
/// </summary>
public enum WorkloadFamily : byte
{
    /// <summary>Direct DAO movement/field access and repeated short prepared calls (e.g. single MoveNext).</summary>
    DirectDaoRowLoop = 0,

    /// <summary>Bulk scans, joins, sorting/grouping with resident and spilled states.</summary>
    BulkSqlResidentOrSpilled = 1,

    /// <summary>Constrained browser/WASM memory and synchronization crossing profile.</summary>
    ConstrainedWasm = 2,
}

/// <summary>
/// Estimated operation counts kept strictly separate from calibrated unit costs and retaining explicit uncertainty
/// (II-11 §33: "Store the estimated counts separately from calibrated unit costs").
/// </summary>
public sealed record EstimatedOperationCounts(
    double NativePageReads,
    double BytesDecodedOrCopied,
    double ScalarVisits,
    double ComparisonOrHashProbes,
    double TempIoBytes,
    double AllocationRetentionBytes,
    double SynchronizationCrossings,
    double PlanConstructionUnits,
    double UncertaintyFactor = 1.25)
{
    public double ValidatedUncertaintyFactor => UncertaintyFactor < 1.0 ? 1.0 : UncertaintyFactor;
}

/// <summary>
/// Calibrated unit cost coefficients per workload family / backend build (II-11 §33).
/// Constructed defaults honestly mark <see cref="IsObservedLiveHardwareBenchmark"/> as <c>false</c>.
/// </summary>
public sealed record CalibratedUnitCosts(
    WorkloadFamily Family,
    string CalibrationProfile,
    bool IsObservedLiveHardwareBenchmark,
    double NativePageReadCost,
    double ByteDecodedOrCopiedCost,
    double ScalarVisitCost,
    double ComparisonOrHashProbeCost,
    double TempIoByteCost,
    double AllocationRetentionCost,
    double SynchronizationCrossingCost,
    double PlanConstructionCost)
{
    public static CalibratedUnitCosts DefaultFor(WorkloadFamily family) => family switch
    {
        // Direct DAO single-row loops penalize plan construction and synchronization crossings heavily so
        // batch/worker setup overhead never wins a single MoveNext (II-11 §33, T-SQL-83).
        WorkloadFamily.DirectDaoRowLoop => new CalibratedUnitCosts(
            Family: WorkloadFamily.DirectDaoRowLoop,
            CalibrationProfile: "ConstructedDefault.DirectDaoRowLoop",
            IsObservedLiveHardwareBenchmark: false,
            NativePageReadCost: 40.0,
            ByteDecodedOrCopiedCost: 0.02,
            ScalarVisitCost: 1.0,
            ComparisonOrHashProbeCost: 1.5,
            TempIoByteCost: 0.25,
            AllocationRetentionCost: 0.05,
            SynchronizationCrossingCost: 2500.0,
            PlanConstructionCost: 200.0),

        // Bulk SQL amortizes setup across many rows while accounting for page I/O, decoding, temp spill, and crossings.
        WorkloadFamily.BulkSqlResidentOrSpilled => new CalibratedUnitCosts(
            Family: WorkloadFamily.BulkSqlResidentOrSpilled,
            CalibrationProfile: "ConstructedDefault.BulkSqlResidentOrSpilled",
            IsObservedLiveHardwareBenchmark: false,
            NativePageReadCost: 35.0,
            ByteDecodedOrCopiedCost: 0.015,
            ScalarVisitCost: 1.0,
            ComparisonOrHashProbeCost: 1.2,
            TempIoByteCost: 0.18,
            AllocationRetentionCost: 0.03,
            SynchronizationCrossingCost: 400.0,
            PlanConstructionCost: 120.0),

        // Constrained WASM penalizes retained memory, temporary I/O, and worker/mailbox crossings (II-11 §33, II-14).
        WorkloadFamily.ConstrainedWasm => new CalibratedUnitCosts(
            Family: WorkloadFamily.ConstrainedWasm,
            CalibrationProfile: "ConstructedDefault.ConstrainedWasm",
            IsObservedLiveHardwareBenchmark: false,
            NativePageReadCost: 60.0,
            ByteDecodedOrCopiedCost: 0.03,
            ScalarVisitCost: 1.5,
            ComparisonOrHashProbeCost: 2.0,
            TempIoByteCost: 0.45,
            AllocationRetentionCost: 0.20,
            SynchronizationCrossingCost: 4000.0,
            PlanConstructionCost: 250.0),

        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown workload family."),
    };
}

/// <summary>Itemized net cost breakdown for one candidate plan (II-11 §33).</summary>
public sealed record SqlCostBreakdown(
    WorkloadFamily Family,
    double PageReadCost,
    double DecodeCopyCost,
    double ScalarCost,
    double ComparisonHashCost,
    double TempIoCost,
    double RetentionCost,
    double CrossingCost,
    double PlanConstructionCost,
    double TotalNetCost,
    double LowerBoundCost,
    double UpperBoundCost);

/// <summary>Explicit small cost model evaluating admissible plans over separated counts and unit costs (II-11 §33).</summary>
public sealed class SqlCostModel
{
    public SqlCostBreakdown Estimate(EstimatedOperationCounts counts, CalibratedUnitCosts unitCosts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(unitCosts);

        double pageRead = Math.Max(0, counts.NativePageReads) * unitCosts.NativePageReadCost;
        double decodeCopy = Math.Max(0, counts.BytesDecodedOrCopied) * unitCosts.ByteDecodedOrCopiedCost;
        double scalar = Math.Max(0, counts.ScalarVisits) * unitCosts.ScalarVisitCost;
        double cmpHash = Math.Max(0, counts.ComparisonOrHashProbes) * unitCosts.ComparisonOrHashProbeCost;
        double tempIo = Math.Max(0, counts.TempIoBytes) * unitCosts.TempIoByteCost;
        double retention = Math.Max(0, counts.AllocationRetentionBytes) * unitCosts.AllocationRetentionCost;
        double crossings = Math.Max(0, counts.SynchronizationCrossings) * unitCosts.SynchronizationCrossingCost;
        double planBuild = Math.Max(0, counts.PlanConstructionUnits) * unitCosts.PlanConstructionCost;

        double total = pageRead + decodeCopy + scalar + cmpHash + tempIo + retention + crossings + planBuild;
        double u = counts.ValidatedUncertaintyFactor;
        return new SqlCostBreakdown(
            Family: unitCosts.Family,
            PageReadCost: pageRead,
            DecodeCopyCost: decodeCopy,
            ScalarCost: scalar,
            ComparisonHashCost: cmpHash,
            TempIoCost: tempIo,
            RetentionCost: retention,
            CrossingCost: crossings,
            PlanConstructionCost: planBuild,
            TotalNetCost: total,
            LowerBoundCost: total / u,
            UpperBoundCost: total * u);
    }

    public SqlCostBreakdown Estimate(EstimatedOperationCounts counts, WorkloadFamily family) =>
        Estimate(counts, CalibratedUnitCosts.DefaultFor(family));
}

/// <summary>
/// Incarnation tuple binding disposable statistics to a specific file/session, table descriptor, and population
/// generation (II-11 §33, R-SQL-1/SQL-PLAN).
/// </summary>
public readonly record struct StatisticsIncarnationKey(
    string FileIdentity,
    ulong TableIncarnation,
    long PopulationGeneration);

/// <summary>
/// Strictly advisory, disposable table statistics (II-11 §33, T-SQL-83, R-SQL-1/SQL-PLAN).
/// Never authoritative as a scan termination bound, never proves uniqueness, never preallocates unchecked buffers,
/// never invokes user expressions, and never writes private bytes into the native catalog.
/// </summary>
public sealed class DisposableTableStatistics
{
    public DisposableTableStatistics(
        StatisticsIncarnationKey incarnation,
        string tableName,
        long estimatedRowCount,
        long? estimatedDistinctKeyCount,
        int estimatedAverageRowBytes,
        int sampledNativePages)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        Incarnation = incarnation;
        TableName = tableName;
        EstimatedRowCount = Math.Max(0, estimatedRowCount);
        EstimatedDistinctKeyCount = estimatedDistinctKeyCount is long d ? Math.Max(0, d) : null;
        EstimatedAverageRowBytes = Math.Max(0, estimatedAverageRowBytes);
        SampledNativePages = Math.Max(0, sampledNativePages);
    }

    public StatisticsIncarnationKey Incarnation { get; }
    public string TableName { get; }
    public long EstimatedRowCount { get; }
    public long? EstimatedDistinctKeyCount { get; }
    public int EstimatedAverageRowBytes { get; }
    public int SampledNativePages { get; }

    /// <summary>Always false: estimated distinct counts never prove uniqueness (II-11 §33).</summary>
    public bool ProvesUniqueness => false;

    /// <summary>Always false: statistics never act as an authoritative scan termination bound (II-11 §33).</summary>
    public bool IsAuthoritativeScanBound => false;

    /// <summary>Always false: collecting statistics never invokes user expressions (II-11 §33).</summary>
    public bool InvokedUserExpressions => false;

    /// <summary>Always false: statistics are never persisted into unmodelled native catalog bytes (II-11 §33).</summary>
    public bool WrotePrivateCatalogBytes => false;

    public bool IsValidFor(StatisticsIncarnationKey current) => Incarnation == current;

    /// <summary>
    /// Computes a strictly bounded buffer reservation hint, clamped to <paramref name="maxAllowedBytes"/> so stale or
    /// wildly inflated statistics can NEVER cause an unchecked preallocation (II-11 §33, T-SQL-83).
    /// </summary>
    public long SafeBufferPreallocationHint(long maxAllowedBytes)
    {
        if (maxAllowedBytes <= 0 || EstimatedRowCount == 0 || EstimatedAverageRowBytes == 0)
        {
            return 0;
        }
        try
        {
            long raw = checked(EstimatedRowCount * EstimatedAverageRowBytes);
            return Math.Min(raw, maxAllowedBytes);
        }
        catch (OverflowException)
        {
            return maxAllowedBytes;
        }
    }
}

/// <summary>
/// Controlled A/A noise measurement separating cold/warm runs (II-15 §29 T-EVID-39, T-EVID-43, T-SQL-83).
/// </summary>
public sealed record AaNoiseControlResult(
    IReadOnlyList<double> ColdSamples,
    IReadOnlyList<double> WarmBaselineASamples,
    IReadOnlyList<double> WarmBaselineBSamples,
    bool IsObservedLiveHardwareBenchmark)
{
    public double MedianBaselineA => ComputeMedian(WarmBaselineASamples);
    public double MedianBaselineB => ComputeMedian(WarmBaselineBSamples);

    /// <summary>Relative difference between paired identical A/A baseline runs, quantifying measurement noise.</summary>
    public double AaControlDeltaRatio
    {
        get
        {
            double a = MedianBaselineA;
            double b = MedianBaselineB;
            double denom = Math.Max(Math.Abs(a), Math.Abs(b));
            if (denom <= 0.0)
            {
                return 0.0;
            }
            return Math.Abs(a - b) / denom;
        }
    }

    internal static double ComputeMedian(IReadOnlyList<double> values)
    {
        if (values is null || values.Count == 0)
        {
            return 0.0;
        }
        double[] copy = new double[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            copy[i] = values[i];
        }
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return (copy.Length & 1) == 1 ? copy[mid] : (copy[mid - 1] + copy[mid]) * 0.5;
    }
}

/// <summary>Named execution variant evaluated by <see cref="MeasuredSpecializationGate"/> (II-15 §30, R-PAR-1/PAR-COST).</summary>
public enum SpecializationCandidateVariant : byte
{
    Serial = 0,
    BatchedSerial = 1,
    OneWorker = 2,
    MultiWorker = 3,
}

/// <summary>Result of evaluating whether an optional specialization is admitted over the serial baseline (T-SQL-83, T-EVID-43).</summary>
public sealed record SpecializationGateDecision(
    bool Admitted,
    SpecializationCandidateVariant SelectedVariant,
    RewriteIneligibilityReason IneligibilityReason,
    double SerialNetCost,
    double CandidateNetCost,
    double NetGainRatio,
    double RequiredGainRatio,
    double AaNoiseFloorRatio,
    bool SerialEquivalenceCertified,
    bool IsObservedLiveHardwareBenchmark,
    string Rationale);

/// <summary>
/// Measured admission gate enforcing R-PAR-1/PAR-COST and T-EVID-43:
/// (1) exact serial equivalence is an independent mandatory precondition that cost thresholds can NEVER bypass;
/// (2) workload family constraints (e.g. DirectDaoRowLoop single MoveNext) are enforced;
/// (3) total net cost (planning, copies, retained pins, spill, crossings) must beat serial above BOTH
///     <see cref="MinNetGainRatio"/> and the controlled A/A noise floor.
/// </summary>
public sealed class MeasuredSpecializationGate
{
    public MeasuredSpecializationGate(double minNetGainRatio = 0.05, double aaNoiseFloorMultiplier = 2.0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minNetGainRatio);
        ArgumentOutOfRangeException.ThrowIfLessThan(aaNoiseFloorMultiplier, 1.0);
        MinNetGainRatio = minNetGainRatio;
        AaNoiseFloorMultiplier = aaNoiseFloorMultiplier;
    }

    public double MinNetGainRatio { get; }
    public double AaNoiseFloorMultiplier { get; }

    public SpecializationGateDecision Evaluate(
        WorkloadFamily family,
        SpecializationCandidateVariant candidateVariant,
        bool serialEquivalenceCertified,
        bool hasForeignOrHostCalls,
        SqlCostBreakdown serialCost,
        SqlCostBreakdown candidateCost,
        AaNoiseControlResult? aaControl = null,
        bool isObservedLiveHardwareBenchmark = false,
        bool isSingleRowMoveNext = false)
    {
        ArgumentNullException.ThrowIfNull(serialCost);
        ArgumentNullException.ThrowIfNull(candidateCost);

        double aaNoise = aaControl?.AaControlDeltaRatio ?? 0.0;
        bool nonFinite = !double.IsFinite(serialCost.TotalNetCost)
            || !double.IsFinite(candidateCost.TotalNetCost)
            || !double.IsFinite(aaNoise);
        if (nonFinite)
        {
            return new SpecializationGateDecision(
                Admitted: false,
                SelectedVariant: SpecializationCandidateVariant.Serial,
                IneligibilityReason: RewriteIneligibilityReason.CostBelowThreshold,
                SerialNetCost: serialCost.TotalNetCost,
                CandidateNetCost: candidateCost.TotalNetCost,
                NetGainRatio: double.NaN,
                RequiredGainRatio: MinNetGainRatio,
                AaNoiseFloorRatio: aaNoise,
                SerialEquivalenceCertified: serialEquivalenceCertified,
                IsObservedLiveHardwareBenchmark: isObservedLiveHardwareBenchmark,
                Rationale: "Non-finite cost or A/A noise reading cannot admit specialization; retaining serial path.");
        }

        double requiredGain = Math.Max(MinNetGainRatio, aaNoise * AaNoiseFloorMultiplier);
        double netGain = serialCost.TotalNetCost > 0.0
            ? (serialCost.TotalNetCost - candidateCost.TotalNetCost) / serialCost.TotalNetCost
            : 0.0;

        bool isWorker = candidateVariant is SpecializationCandidateVariant.OneWorker or SpecializationCandidateVariant.MultiWorker;

        // Precondition 1 (D-PAR-1): workers NEVER execute foreign/COM/UDF calls regardless of cost threshold.
        if (isWorker && hasForeignOrHostCalls)
        {
            return new SpecializationGateDecision(
                Admitted: false,
                SelectedVariant: SpecializationCandidateVariant.Serial,
                IneligibilityReason: RewriteIneligibilityReason.ForeignCallbackOnWorkerDisallowed,
                SerialNetCost: serialCost.TotalNetCost,
                CandidateNetCost: candidateCost.TotalNetCost,
                NetGainRatio: netGain,
                RequiredGainRatio: requiredGain,
                AaNoiseFloorRatio: aaNoise,
                SerialEquivalenceCertified: serialEquivalenceCertified,
                IsObservedLiveHardwareBenchmark: isObservedLiveHardwareBenchmark,
                Rationale: "D-PAR-1 forbids invoking host/COM/foreign callbacks on internal workers regardless of cost threshold.");
        }

        // Precondition 2 (T-EVID-43): exact serial equivalence must be established before interpreting cost.
        if (!serialEquivalenceCertified)
        {
            return new SpecializationGateDecision(
                Admitted: false,
                SelectedVariant: SpecializationCandidateVariant.Serial,
                IneligibilityReason: RewriteIneligibilityReason.UnprovedAssociativeFold,
                SerialNetCost: serialCost.TotalNetCost,
                CandidateNetCost: candidateCost.TotalNetCost,
                NetGainRatio: netGain,
                RequiredGainRatio: requiredGain,
                AaNoiseFloorRatio: aaNoise,
                SerialEquivalenceCertified: false,
                IsObservedLiveHardwareBenchmark: isObservedLiveHardwareBenchmark,
                Rationale: "Serial equivalence is not certified; cost threshold cannot admit an unproved alternative (T-EVID-43).");
        }

        // Workload family gate (II-11 §33, T-SQL-83): a batch/worker specialization is wrong for a single DAO MoveNext.
        if (family == WorkloadFamily.DirectDaoRowLoop
            && isSingleRowMoveNext
            && candidateVariant != SpecializationCandidateVariant.Serial)
        {
            return new SpecializationGateDecision(
                Admitted: false,
                SelectedVariant: SpecializationCandidateVariant.Serial,
                IneligibilityReason: RewriteIneligibilityReason.WorkloadFamilyDisallowed,
                SerialNetCost: serialCost.TotalNetCost,
                CandidateNetCost: candidateCost.TotalNetCost,
                NetGainRatio: netGain,
                RequiredGainRatio: requiredGain,
                AaNoiseFloorRatio: aaNoise,
                SerialEquivalenceCertified: true,
                IsObservedLiveHardwareBenchmark: isObservedLiveHardwareBenchmark,
                Rationale: "DirectDaoRowLoop single MoveNext keeps blocking scalar execution without batch/worker setup overhead.");
        }

        // Net gain check above both MinNetGainRatio and controlled A/A noise floor.
        if (!(netGain > requiredGain) || !(candidateCost.TotalNetCost < serialCost.TotalNetCost))
        {
            return new SpecializationGateDecision(
                Admitted: false,
                SelectedVariant: SpecializationCandidateVariant.Serial,
                IneligibilityReason: RewriteIneligibilityReason.CostBelowThreshold,
                SerialNetCost: serialCost.TotalNetCost,
                CandidateNetCost: candidateCost.TotalNetCost,
                NetGainRatio: netGain,
                RequiredGainRatio: requiredGain,
                AaNoiseFloorRatio: aaNoise,
                SerialEquivalenceCertified: true,
                IsObservedLiveHardwareBenchmark: isObservedLiveHardwareBenchmark,
                Rationale: $"Candidate net gain {netGain:P2} does not exceed required threshold {requiredGain:P2} (A/A noise {aaNoise:P2}); retaining serial path.");
        }

        return new SpecializationGateDecision(
            Admitted: true,
            SelectedVariant: candidateVariant,
            IneligibilityReason: RewriteIneligibilityReason.None,
            SerialNetCost: serialCost.TotalNetCost,
            CandidateNetCost: candidateCost.TotalNetCost,
            NetGainRatio: netGain,
            RequiredGainRatio: requiredGain,
            AaNoiseFloorRatio: aaNoise,
            SerialEquivalenceCertified: true,
            IsObservedLiveHardwareBenchmark: isObservedLiveHardwareBenchmark,
            Rationale: $"Admitted {candidateVariant} with certified serial equivalence and net gain {netGain:P2} > {requiredGain:P2} (A/A noise {aaNoise:P2}).");
    }
}
