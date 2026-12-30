using CalcDb.Evidence;

namespace CalcDb.Perf.Tests;

/// <summary>
/// Wave W221-Win unit tests for the 10 paired ACE 16 SQL/VBA/ADO performance cases, synthetic fixture recipe
/// validation, pre-pass uptime delay, and new body entry accounting (<c>II-15</c>, <c>W-01</c>, <c>W-14</c>).
/// </summary>
public sealed class Wave221PerfCaseAndBodyTests
{
    private static readonly string[] ExpectedNewCaseNames =
    [
        "sql-dynaset-movenext-loop-100k",
        "sql-snapshot-movenext-loop-100k",
        "sql-dynaset-getrows-uptime-100k",
        "sql-snapshot-getrows-wide-100k",
        "sql-derived-join-pk-880x447k",
        "sql-star-join-4way-200k",
        "sql-top50-ordered-500k",
        "sql-groupby-highcard-500k",
        "qdf-param-loop-1000",
        "ado-getrows-getstring-100k",
    ];

    private static PerformanceCase MakeCase(
        string body,
        string surface = "native-vtable/x64",
        string consumer = "xor-mixed",
        int columnCount = 10,
        int prePassDelayMs = 0,
        string? recipe = SyntheticFixtures.Wide100k,
        string? queryText = "SELECT Id FROM Wide100k") => new(
        PerformanceCase.CurrentSchema,
        "test-" + body,
        ["II-15", "W-01", "W-14"],
        "w-01-dao-cost/test",
        new CaseFixture("test.accdb", "", 0, "synthetic", recipe),
        "Wide100k",
        4,
        surface,
        body,
        "Id",
        0,
        1,
        consumer,
        2,
        1000,
        "test case",
        BatchSize: 100,
        PrePassDelayMs: prePassDelayMs,
        ColumnCount: columnCount,
        QueryText: queryText);

    [Fact]
    public void All_perf_case_files_including_legacy_7_and_new_10_deserialize_and_validate()
    {
        string casesDir = Path.Combine(Program.RepositoryRoot(), "perf", "cases");
        string[] files = Directory.GetFiles(casesDir, "*.case.json").Order(StringComparer.Ordinal).ToArray();
        Assert.True(files.Length >= 17, $"Expected at least 17 case files (7 legacy + 10 new), found {files.Length}.");

        var byName = new Dictionary<string, PerformanceCase>(StringComparer.Ordinal);
        foreach (string file in files)
        {
            PerformanceCase c = SampleRun.ReadCase(file);
            Assert.Equal(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file)), c.Name);
            byName.Add(c.Name, c);
        }

        // Verify all 10 new cases are present with their expected recipe, uptime delay, surface, and body.
        foreach (string name in ExpectedNewCaseNames)
        {
            Assert.True(byName.TryGetValue(name, out PerformanceCase? c), $"Missing new case file '{name}.case.json'.");
            Assert.NotNull(c!.Fixture.Recipe);
            Assert.True(SyntheticFixtures.IsKnownRecipe(c.Fixture.Recipe!));
        }

        Assert.Equal(6000, byName["sql-dynaset-movenext-loop-100k"].PrePassDelayMs);
        Assert.Equal(2, byName["sql-dynaset-movenext-loop-100k"].RecordsetType);
        Assert.Equal(10, byName["sql-dynaset-movenext-loop-100k"].ColumnCount);

        Assert.Equal(0, byName["sql-snapshot-movenext-loop-100k"].PrePassDelayMs);
        Assert.Equal(4, byName["sql-snapshot-movenext-loop-100k"].RecordsetType);

        Assert.Equal(6000, byName["sql-dynaset-getrows-uptime-100k"].PrePassDelayMs);
        Assert.Equal("open-movelast-getrows", byName["sql-dynaset-getrows-uptime-100k"].Body);

        Assert.Equal(0, byName["sql-snapshot-getrows-wide-100k"].PrePassDelayMs);
        Assert.Equal("open-movelast-getrows", byName["sql-snapshot-getrows-wide-100k"].Body);

        Assert.Equal("sql-open-drain", byName["sql-derived-join-pk-880x447k"].Body);
        Assert.Equal("sql-open-drain", byName["sql-star-join-4way-200k"].Body);
        Assert.Equal("sql-open-drain", byName["sql-top50-ordered-500k"].Body);
        Assert.Equal("sql-open-drain", byName["sql-groupby-highcard-500k"].Body);

        Assert.Equal("qdf-param-loop", byName["qdf-param-loop-1000"].Body);
        Assert.Equal(1000, byName["qdf-param-loop-1000"].MaxRows);

        Assert.Equal("ado-getrows-getstring", byName["ado-getrows-getstring-100k"].Body);
        Assert.Equal("native-idispatch/x64", byName["ado-getrows-getstring-100k"].Surface);

        // Legacy case compatibility: pre-existing JSON without recipe/prePassDelayMs/columnCount/queryText keeps defaults.
        PerformanceCase legacy = byName["big-id-cached-field-vtable"];
        Assert.Null(legacy.Fixture.Recipe);
        Assert.Equal(0, legacy.PrePassDelayMs);
        Assert.Equal(1, legacy.ColumnCount);
        Assert.Null(legacy.QueryText);
        Assert.Equal("Big", legacy.EffectiveSource);
    }

    [Fact]
    public void New_bodies_declare_exact_member_entries_and_validate_boundaries()
    {
        PerformanceCase rowLoop = MakeCase("row-loop-all-cols", columnCount: 10, prePassDelayMs: 6000);
        rowLoop.Validate();
        Assert.Equal((12 * 100_000L) + 1, rowLoop.DeclaredEntries(100_000));
        Assert.Contains("10 cached Field.Value", rowLoop.DeclaredExpansion, StringComparison.Ordinal);

        PerformanceCase openGetRows = MakeCase("open-movelast-getrows", columnCount: 10, prePassDelayMs: 6000);
        openGetRows.Validate();
        Assert.Equal(6, openGetRows.DeclaredEntries(100_000));
        Assert.Contains("GetRows(RecordCount)", openGetRows.DeclaredExpansion, StringComparison.Ordinal);

        PerformanceCase sqlDrain = MakeCase("sql-open-drain", columnCount: 3);
        sqlDrain.Validate();
        Assert.Equal(4 + 3 + (5 * 880L), sqlDrain.DeclaredEntries(880));
        Assert.Contains("OpenRecordset", sqlDrain.DeclaredExpansion, StringComparison.Ordinal);

        PerformanceCase qdfLoop = MakeCase("qdf-param-loop", columnCount: 3, recipe: SyntheticFixtures.QdfParam1000, queryText: null);
        qdfLoop.Validate();
        Assert.Equal(6000, qdfLoop.DeclaredEntries(1000));
        Assert.Contains("Parameters, Item(0)", qdfLoop.DeclaredExpansion, StringComparison.Ordinal);

        PerformanceCase ado = MakeCase("ado-getrows-getstring", surface: "native-idispatch/x64", columnCount: 10);
        ado.Validate();
        Assert.Equal(5, ado.DeclaredEntries(100_000));
        Assert.Contains("GetString", ado.DeclaredExpansion, StringComparison.Ordinal);

        // Negative validation checks.
        Assert.Throws<InvalidDataException>(() => (rowLoop with { PrePassDelayMs = -1 }).Validate());
        Assert.Throws<InvalidDataException>(() => (rowLoop with { ColumnCount = 0 }).Validate());
        Assert.Throws<InvalidDataException>(() => (rowLoop with { Consumer = "xor-bad" }).Validate());
        Assert.Throws<InvalidDataException>(() => (rowLoop with { Fixture = rowLoop.Fixture with { Recipe = "unknown-recipe-v99" } }).Validate());
        Assert.Throws<InvalidDataException>(() => (ado with { Surface = "native-vtable/x64" }).Validate());
        Assert.Throws<InvalidDataException>(() => (openGetRows with { Surface = "native-idispatch/x64" }).Validate());
        Assert.Throws<InvalidDataException>(() => (sqlDrain with { Surface = "native-idispatch/x64" }).Validate());
        Assert.Throws<InvalidDataException>(() => (qdfLoop with { Surface = "native-idispatch/x64" }).Validate());
        Assert.Throws<InvalidDataException>(() => MakeCase("edit-loop", consumer: "xor-mixed").Validate());
    }

    [Fact]
    public void Analysis_compare_accepts_new_bodies_when_client_and_engine_entries_match()
    {
        PerformanceCase ado = MakeCase("ado-getrows-getstring", surface: "native-idispatch/x64", columnCount: 10);
        CostVector AceVec() => new(CostVector.NoCounters, [], ["unavailable"]);
        CostVector CalcDbVec(long invokes) => new(
            "calcdb.cost-counters/1",
            [new CounterReading("com.dispatch.invokes", "calls", "exact", "thread", 10, 10 + invokes)],
            []);

        Sample MakeSample(int block, string variant, long ticks, bool counted) => new(
            Sample.CurrentSchema,
            "run-w221",
            ado.Name,
            block,
            variant == "ace" ? 0 : 1,
            variant,
            "completed",
            10_000_000,
            0,
            [
                new Pass(0, new Interval(0, ticks), 100_000, 123456, 8_000_000, 5, 0, counted ? CalcDbVec(5) : AceVec()),
                new Pass(1, new Interval(0, ticks), 100_000, 123456, 8_000_000, 5, 0, counted ? CalcDbVec(5) : AceVec()),
            ]);

        var plan = new RunPlan(
            RunPlan.CurrentSchema,
            "run-w221",
            ado.Name,
            "00",
            20261230,
            ["ace", "calcdb"],
            [["ace", "calcdb"], ["calcdb", "ace"], ["ace", "calcdb"]],
            "rel-v130",
            "2026-12-30T00:00:00Z");

        var samples = new List<Sample>
        {
            MakeSample(0, "ace", 5_000_000, counted: false),
            MakeSample(0, "calcdb", 10_000_000, counted: true),
            MakeSample(1, "ace", 5_000_000, counted: false),
            MakeSample(1, "calcdb", 10_000_000, counted: true),
            MakeSample(2, "ace", 5_000_000, counted: false),
            MakeSample(2, "calcdb", 10_000_000, counted: true),
        };

        Comparison cmp = Analysis.Compare(ado, plan, samples, "ace", "calcdb", 1000, 20261230);
        Assert.Empty(cmp.Excluded);
        Assert.Equal(3, cmp.Passes[0].EligibleBlocks);
        Assert.Equal(2.0, cmp.Passes[0].Ratio!.Value, 6);
    }
}
