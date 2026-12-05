using CalcDb.Foundation.Diagnostics;

namespace CalcDb.Perf.Tests;

/// <summary>The comparison method of II-15 §29 and the accounting rules of §28 (T-EVID-35, T-EVID-39, T-EVID-41).</summary>
public sealed class AnalysisTests
{
    private static PerformanceCase Case(string body = "cached-field", int passes = 2) => new(
        PerformanceCase.CurrentSchema, "t", ["W-01/dao-cost"], "w-01-dao-cost/scan-big", new CaseFixture("f.accdb", "00", 4096, "test"),
        "Big", 1, "native-vtable/x64", body, "ID", 0, 1, "xor-clng", passes, 1_000_000, "test case");

    private static CostVector Counted(long entries) =>
        new("calcdb.cost-counters/1", [new CounterReading("com.vtable.entries", "calls", "exact", "thread", 100, 100 + entries)], []);

    private static CostVector Ace() => new(CostVector.NoCounters, [], ["engine work: unavailable"]);

    private static Sample S(int block, string variant, long ticksPerPass, long rows = 10, long sink = 7, long? entries = null, bool counted = false, string outcome = "completed")
    {
        PerformanceCase c = Case();
        long e = entries ?? c.DeclaredEntries(rows);
        var passes = Enumerable.Range(0, 2).Select(i => new Pass(i, new Interval(1000, 1000 + ticksPerPass), rows, sink, 0, e, 0, counted ? Counted(e) : Ace())).ToList();
        return new Sample(Sample.CurrentSchema, "r", "t", block, 0, variant, outcome, 10_000_000, 0, passes) { Open = new Interval(0, 10), Acquire = new Interval(0, 1), Close = new Interval(0, 5) };
    }

    private static RunPlan Plan(int blocks, params string[] variants) =>
        new(RunPlan.CurrentSchema, "r", "t", "00", 1, variants, Enumerable.Range(0, blocks).Select(_ => (IReadOnlyList<string>)variants).ToList(), "d", "now");

    [Fact]
    public void Geometric_mean_ratio_is_exp_of_mean_log_ratio_and_below_one_favors_the_candidate()
    {
        double r = Analysis.GeometricMeanRatio([(100, 50), (100, 200)]);
        Assert.Equal(1.0, r, 12); // log(0.5) + log(2) = 0
        Assert.True(Analysis.GeometricMeanRatio([(100, 80), (90, 72)]) < 1);
    }

    [Fact]
    public void Bootstrap_resamples_whole_blocks_is_reproducible_and_refuses_too_few_blocks()
    {
        var pairs = new List<(double, double)> { (100, 90), (100, 95), (110, 99), (105, 100), (98, 90), (101, 93) };
        (double Low, double High)? a = Analysis.BootstrapInterval(pairs, 2000, 42);
        (double Low, double High)? b = Analysis.BootstrapInterval(pairs, 2000, 42);
        Assert.Equal(a, b);
        Assert.True(a!.Value.Low <= Analysis.GeometricMeanRatio(pairs) && Analysis.GeometricMeanRatio(pairs) <= a.Value.High);
        Assert.Null(Analysis.BootstrapInterval(pairs.Take(Analysis.MinimumBlocksForInterval - 1).ToList(), 2000, 42));
    }

    [Fact]
    public void A_over_A_identical_samples_give_ratio_one()
    {
        var samples = Enumerable.Range(0, 6).SelectMany(b => new[] { S(b, "calcdb", 5000, counted: true), S(b, "calcdb~2", 5000, counted: true) }).ToList();
        Comparison c = Analysis.Compare(Case(), Plan(6, "calcdb", "calcdb~2"), samples, "calcdb", "calcdb~2", 1000, 1);
        Assert.All(c.Passes, p => Assert.Equal(1.0, p.Ratio!.Value, 12));
        Assert.Empty(c.Excluded);
    }

    [Fact]
    public void Failed_samples_and_wrong_consumption_are_excluded_with_their_reason_never_dropped_silently()
    {
        var samples = new List<Sample>
        {
            S(0, "ace", 5000), S(0, "calcdb", 4000, counted: true),
            S(1, "ace", 5000), S(1, "calcdb", 4000, rows: 9, counted: true),
            S(2, "ace", 5000, outcome: "failed"), S(2, "calcdb", 4000, counted: true),
        };
        Comparison c = Analysis.Compare(Case(), Plan(3, "ace", "calcdb"), samples, "ace", "calcdb", 1000, 1);
        Assert.Equal(2, c.Excluded.Count);
        Assert.Contains(c.Excluded, x => x.Contains("b1", StringComparison.Ordinal) && x.Contains("rows 9", StringComparison.Ordinal));
        Assert.Contains(c.Excluded, x => x.Contains("b2", StringComparison.Ordinal) && x.Contains("failed", StringComparison.Ordinal));
        Assert.Equal(1, c.Passes[0].EligibleBlocks);
        Assert.Contains("too few", c.Passes[0].Uncertainty, StringComparison.Ordinal);
    }

    [Fact]
    public void Expansion_is_checked_against_the_declared_body_and_against_CalcDb_s_own_entry_counter()
    {
        Assert.Equal(31, Case().DeclaredEntries(10));
        Assert.Equal(51, Case("named").DeclaredEntries(10));
        Assert.Equal(41, Case("cached-fields").DeclaredEntries(10));
        var samples = new List<Sample> { S(0, "ace", 5000), S(0, "calcdb", 4000, entries: 30, counted: true) };
        Comparison c = Analysis.Compare(Case(), Plan(1, "ace", "calcdb"), samples, "ace", "calcdb", 100, 1);
        Assert.Contains(c.Excluded, x => x.Contains("member entries", StringComparison.Ordinal));
    }

    [Fact]
    public void An_implementation_without_counters_reports_them_unavailable_not_zero()
    {
        var samples = new List<Sample> { S(0, "ace", 5000), S(0, "calcdb", 4000, counted: true) };
        Comparison c = Analysis.Compare(Case(), Plan(1, "ace", "calcdb"), samples, "ace", "calcdb", 100, 1);
        VariantSummary ace = c.Variants.Single(v => v.Variant == "ace");
        Assert.Null(ace.Passes[0].MedianCostPerRow);
        Assert.NotEmpty(samples[0].Passes[0].Cost.Unavailable);
        Assert.Equal(3.1, c.Variants.Single(v => v.Variant == "calcdb").Passes[0].MedianCostPerRow!["com.vtable.entries"], 12);
    }

    [Fact]
    public void The_counter_schema_declares_every_snapshot_value_once_with_unit_and_scope()
    {
        long[] values = new CostCounters().Snapshot();
        Assert.Equal(CostCounters.Declarations.Count, values.Length);
        Assert.Equal(CostCounters.Declarations.Count, CostCounters.Declarations.Select(d => d.Name).Distinct().Count());
        Assert.All(CostCounters.Declarations, d => Assert.False(string.IsNullOrWhiteSpace(d.Unit) || string.IsNullOrWhiteSpace(d.Scope)));
    }

    [Fact]
    public void T_obj_75_bulk_getrows_invalidation_requery_and_edit_loop_cases_validate_and_account_entries()
    {
        PerformanceCase getRows = Case("getrows") with { BatchSize = 64 };
        getRows.Validate();
        Assert.Equal(1, getRows.DeclaredEntries(0)); // final EOF only
        Assert.Equal(3, getRows.DeclaredEntries(64)); // 1 batch: EOF + GetRows + EOF
        Assert.Equal(7, getRows.DeclaredEntries(130)); // 3 batches (64, 64, 2) * 2 + 1
        Assert.Contains("GetRows(64)", getRows.DeclaredExpansion, StringComparison.Ordinal);

        PerformanceCase requery = Case("invalidation-requery");
        requery.Validate();
        Assert.Equal(30, requery.DeclaredEntries(10));
        Assert.Contains("Requery", requery.DeclaredExpansion, StringComparison.Ordinal);

        PerformanceCase editLoop = Case("edit-loop");
        editLoop.Validate();
        Assert.Equal(51, editLoop.DeclaredEntries(10));
        Assert.Contains("Update", editLoop.DeclaredExpansion, StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => (getRows with { BatchSize = 0 }).Validate());

        // Compatibility check: existing case JSON without BatchSize deserializes with default BatchSize = 100.
        string legacyJson = System.Text.Json.JsonSerializer.Serialize(Case("cached-field"));
        PerformanceCase? roundtripped = System.Text.Json.JsonSerializer.Deserialize<PerformanceCase>(legacyJson);
        Assert.NotNull(roundtripped);
        Assert.Equal(100, roundtripped!.BatchSize);
    }

    [Fact]
    public void T_evid_38_sql_plan_cost_counters_extend_schema_compatibly_and_reject_prior_estimates()
    {
        CostVector baseVec = Counted(31);
        var actualPlan = new SqlPlanCostMetrics(
            Graph: "IndexScan(IX_M2) -> Project(ID, V)",
            IsActualExecutedPath: true,
            DemandedRows: 10,
            DemandedBytes: 4096,
            SpillBytes: 512,
            SpillFiles: 1,
            Completion: "completed");

        CostVector extended = SqlPlanCostCounters.WithSqlPlan(baseVec, actualPlan);
        Assert.Equal("calcdb.cost-counters/1", extended.Schema);
        Assert.Equal(baseVec.Unavailable, extended.Unavailable);
        Assert.Equal(31, extended.Counters.Single(c => c.Name == "com.vtable.entries").Delta);
        Assert.Equal(10, extended.Counters.Single(c => c.Name == SqlPlanCostCounters.DemandedRowsName).Delta);
        Assert.Equal(4096, extended.Counters.Single(c => c.Name == SqlPlanCostCounters.DemandedBytesName).Delta);
        Assert.Equal(512, extended.Counters.Single(c => c.Name == SqlPlanCostCounters.SpillBytesName).Delta);
        Assert.Equal(1, extended.Counters.Single(c => c.Name == SqlPlanCostCounters.SpillFilesName).Delta);
        Assert.Same(actualPlan, extended.SqlPlan);

        // Compatible JSON roundtrip preserves both base counters and SqlPlan extension.
        string json = System.Text.Json.JsonSerializer.Serialize(extended);
        CostVector? decoded = System.Text.Json.JsonSerializer.Deserialize<CostVector>(json);
        Assert.NotNull(decoded);
        Assert.Equal(actualPlan, decoded!.SqlPlan);
        Assert.Equal(5, decoded.Counters.Count);

        // Actual plan path aggregates median SQL plan cost per row cleanly; a prior estimate is excluded.
        Sample WithPlan(int block, string variant, SqlPlanCostMetrics plan)
        {
            PerformanceCase c = Case();
            long e = c.DeclaredEntries(10);
            List<Pass> passes = Enumerable.Range(0, 2)
                .Select(i => new Pass(i, new Interval(1000, 5000), 10, 7, 0, e, 0, SqlPlanCostCounters.WithSqlPlan(Counted(e), plan)))
                .ToList();
            return new Sample(Sample.CurrentSchema, "r", "t", block, 0, variant, "completed", 10_000_000, 0, passes);
        }

        var priorEstimate = actualPlan with { IsActualExecutedPath = false, Graph = "EstimatedSeqScan" };
        var samples = new List<Sample>
        {
            WithPlan(0, "calcdb", actualPlan),
            WithPlan(0, "calcdb~2", actualPlan),
            WithPlan(1, "calcdb", actualPlan),
            WithPlan(1, "calcdb~2", priorEstimate),
        };
        Comparison cmp = Analysis.Compare(Case(), Plan(2, "calcdb", "calcdb~2"), samples, "calcdb", "calcdb~2", 500, 7);
        Assert.Contains(cmp.Excluded, x => x.Contains("b1", StringComparison.Ordinal) && x.Contains("T-EVID-38", StringComparison.Ordinal));
        Assert.Equal(1, cmp.Passes[0].EligibleBlocks);

        VariantSummary baseline = cmp.Variants.Single(v => v.Variant == "calcdb");
        Assert.Equal(51.2, baseline.Passes[0].MedianCostPerRow![SqlPlanCostCounters.SpillBytesName], 12);
        Assert.Equal(409.6, baseline.Passes[0].MedianCostPerRow![SqlPlanCostCounters.DemandedBytesName], 12);

        // Mixed samples within one variant (block 0 with SQL plan counters, block 1 without) do not throw and preserve SQL plan medians.
        var mixed = new List<Sample>
        {
            WithPlan(0, "calcdb", actualPlan),
            S(0, "calcdb~2", 4000, counted: true),
            S(1, "calcdb", 4000, counted: true),
            WithPlan(1, "calcdb~2", actualPlan),
        };
        Comparison mixedCmp = Analysis.Compare(Case(), Plan(2, "calcdb", "calcdb~2"), mixed, "calcdb", "calcdb~2", 200, 3);
        Assert.Equal(51.2, mixedCmp.Variants.Single(v => v.Variant == "calcdb").Passes[0].MedianCostPerRow![SqlPlanCostCounters.SpillBytesName], 12);
        Assert.Equal(51.2, mixedCmp.Variants.Single(v => v.Variant == "calcdb~2").Passes[0].MedianCostPerRow![SqlPlanCostCounters.SpillBytesName], 12);
    }

    [Fact]
    public void T_int_63_client_lane_records_separate_cold_warm_resources_and_bootstrap_by_block()
    {
        PerformanceCase c = Case("edit-loop", passes: 2);
        long entries = c.DeclaredEntries(10); // 5*10+1 = 51

        ClientLaneSample MakeLane(int block, string lane, long coldTicks, long warmTicks, long crossings, long allocs, long copyBytes, long pageWork, long peakMem, long? postCloseMem = 4096, bool wrongWarmColdFlag = false)
        {
            return new ClientLaneSample(
                ClientLaneSample.CurrentSchema,
                "r-lanes",
                c.Name,
                block,
                0,
                lane,
                "calcdb",
                "completed",
                10_000_000,
                [
                    new ClientLanePass(0, true, new Interval(0, coldTicks), 10, 7, entries, crossings, allocs, copyBytes, pageWork, peakMem, Counted(entries)),
                    new ClientLanePass(1, wrongWarmColdFlag, new Interval(0, warmTicks), 10, 7, entries, crossings / 2, allocs / 2, copyBytes / 2, Math.Max(1, pageWork / 4), peakMem, Counted(entries)),
                ],
                PostCloseRetainedBytes: postCloseMem);
        }

        var samples = new List<ClientLaneSample>();
        for (int b = 0; b < 6; b++)
        {
            samples.Add(MakeLane(b, ClientLaneNames.Net48, 8000 + (b * 100), 4000 + (b * 50), 100, 200, 2000, 20, 32768));
            samples.Add(MakeLane(b, ClientLaneNames.Net10, 6000 + (b * 75), 2000 + (b * 25), 100, 100, 1000, 10, 16384));
            samples.Add(MakeLane(b, ClientLaneNames.CalcVbaVm3, 9000 + (b * 80), 4500 + (b * 40), 100, 150, 1500, 20, 24576));
        }

        // Pairwise block-bootstrap comparing Net10 against Net48.
        ClientLaneComparison cmp = Analysis.CompareClientLanes(c, "r-lanes", samples, ClientLaneNames.Net48, ClientLaneNames.Net10, 2000, 42);
        Assert.Equal(ClientLaneComparison.CurrentSchema, cmp.Schema);
        Assert.Equal(2, cmp.ColdWarmPhases.Count);
        Assert.Equal("cold", cmp.ColdWarmPhases[0].Phase);
        Assert.Equal("warm", cmp.ColdWarmPhases[1].Phase);
        Assert.Equal(6, cmp.ColdWarmPhases[0].EligibleBlocks);
        Assert.Equal(6, cmp.ColdWarmPhases[1].EligibleBlocks);
        Assert.NotNull(cmp.ColdWarmPhases[0].IntervalLow);
        Assert.NotNull(cmp.ColdWarmPhases[1].IntervalLow);
        // Warm ratio (~0.5) differs from Cold ratio (~0.75), proving separate phase estimators.
        Assert.True(cmp.ColdWarmPhases[1].TimeRatio < cmp.ColdWarmPhases[0].TimeRatio);
        Assert.Equal(1.0, cmp.ColdWarmPhases[0].CrossingsRatio!.Value, 6);
        Assert.Equal(0.5, cmp.ColdWarmPhases[0].AllocationsRatio!.Value, 6);
        Assert.Equal(0.5, cmp.ColdWarmPhases[0].CopyBytesRatio!.Value, 6);
        Assert.Equal(0.5, cmp.ColdWarmPhases[0].PageWorkRatio!.Value, 6);
        Assert.Equal(0.5, cmp.ColdWarmPhases[0].PeakRetainedBytesRatio!.Value, 6);
        Assert.Contains(cmp.Checks, chk => chk.Contains("trace-arithmetic", StringComparison.Ordinal) && chk.Contains("not benchmark", StringComparison.OrdinalIgnoreCase));

        // All 3 lanes (Net48, Net10, CalcVBA vm3) appear in summary with distinct cold vs warm medians and post-close retained bytes.
        Assert.Equal(3, cmp.Lanes.Count);
        ClientLaneSummary net10 = cmp.Lanes.Single(l => l.Lane == ClientLaneNames.Net10);
        Assert.True(net10.WarmMedianNsPerRow < net10.ColdMedianNsPerRow);
        Assert.Equal(4096, net10.MedianPostCloseRetainedBytes!.Value, 6);

        // Violating cold/warm separation or too few blocks cleanly excludes/refuses interval without throwing.
        var badSamples = new List<ClientLaneSample>
        {
            MakeLane(0, ClientLaneNames.Net48, 8000, 4000, 100, 200, 2000, 20, 32768),
            MakeLane(0, ClientLaneNames.CalcVbaJit, 7000, 3500, 100, 150, 1500, 20, 24576, wrongWarmColdFlag: true),
        };
        ClientLaneComparison badCmp = Analysis.CompareClientLanes(c, "r-bad", badSamples, ClientLaneNames.Net48, ClientLaneNames.CalcVbaJit, 500, 9);
        Assert.Contains(badCmp.Excluded, x => x.Contains("IsColdPass", StringComparison.Ordinal));
        Assert.Equal(0, badCmp.ColdWarmPhases[0].EligibleBlocks);
        Assert.Null(badCmp.ColdWarmPhases[0].IntervalLow);
    }
}
