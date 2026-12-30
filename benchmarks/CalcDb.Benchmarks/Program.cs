using System.Reflection;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;
using CalcDb.Benchmarks.Infrastructure;
using CalcDb.Benchmarks.Verification;
using CalcDb.Benchmarks.Workloads;

namespace CalcDb.Benchmarks;

public static class Program
{
    private static readonly Type[] AllBenchmarks =
    [
        typeof(DaoReadBenchmarks),
        typeof(JoinBenchmarks),
        typeof(QueryBenchmarks),
        typeof(ExpressionBenchmarks),
        typeof(LongValueReadBenchmarks),
        typeof(AdoBenchmarks),
        typeof(PreparedQueryLoopBenchmarks),
        typeof(WideGetRowsBenchmarks),
        typeof(LargeJoinAndSpillBenchmarks),
        typeof(LargeFileModeBenchmarks),
        typeof(PageCacheContentionBenchmarks),
        typeof(DaoWriteBenchmarks),
        typeof(TransactionBenchmarks),
        typeof(LongValueWriteBenchmarks),
        typeof(CatalogBenchmarks),
    ];

    [STAThread]
    public static int Main(string[] args)
    {
        DaoEngineFactory.EnsureSta();

        bool verify = false;
        bool fixturesOnly = false;
        bool listOnly = false;
        RunProfile profile = RunProfile.Quick;
        EngineSelection engines = EngineSelection.Both;
        string? nativeAotDir = null;
        string? filter = null;
        string? artifactsDir = null;
        var passthrough = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--verify":
                    verify = true;
                    break;
                case "--fixtures-only":
                    fixturesOnly = true;
                    break;
                case "--list":
                    listOnly = true;
                    break;
                case "--quick":
                    profile = RunProfile.Quick;
                    break;
                case "--full":
                    profile = RunProfile.Full;
                    break;
                case "--engine" when i + 1 < args.Length:
                    engines = args[++i].ToLowerInvariant() switch
                    {
                        "ace" => EngineSelection.Ace,
                        "calcdb" => EngineSelection.CalcDb,
                        "both" => EngineSelection.Both,
                        var other => throw new ArgumentException($"Unknown --engine '{other}'. Use Ace, CalcDb, or Both."),
                    };
                    break;
                case "--native-aot" when i + 1 < args.Length:
                    nativeAotDir = args[++i];
                    break;
                case "--filter" when i + 1 < args.Length:
                    filter = args[++i];
                    passthrough.Add("--filter");
                    passthrough.Add(filter);
                    break;
                case "--artifacts" when i + 1 < args.Length:
                    artifactsDir = args[++i];
                    break;
                default:
                    passthrough.Add(args[i]);
                    break;
            }
        }

        if (listOnly)
        {
            foreach (Type t in AllBenchmarks)
            {
                bool isMut = t.GetCustomAttribute<MutationBenchmarkAttribute>() is not null;
                Console.WriteLine($"{t.Name} ({(isMut ? "Mutation/Monitoring" : "Read/Throughput")})");
            }
            return 0;
        }

        if (fixturesOnly)
        {
            Console.WriteLine("Generating and validating all ACE benchmark fixtures...");
            PerfFixtureFactory.EnsureAllDefaultFixtures();
            Console.WriteLine("Fixtures ready.");
            return 0;
        }

        if (verify)
        {
            return BenchmarkVerifier.RunAll(filter);
        }

        if (!string.IsNullOrWhiteSpace(nativeAotDir))
        {
            Environment.SetEnvironmentVariable(DaoEngineFactory.NativeDirEnvVar, Path.GetFullPath(nativeAotDir));
        }

        var selectedEngines = new List<EngineKind>();
        if (engines is EngineSelection.Both or EngineSelection.Ace) selectedEngines.Add(EngineKind.Ace);
        if (engines is EngineSelection.Both or EngineSelection.CalcDb) selectedEngines.Add(EngineKind.CalcDb);
        if (!string.IsNullOrWhiteSpace(nativeAotDir)) selectedEngines.Add(EngineKind.NativeAot);
        DaoBenchmarkBase.ActiveEngines = [.. selectedEngines];

        string runId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        string baseArtifacts = artifactsDir ?? Path.Combine(
            Environment.CurrentDirectory,
            "BenchmarkDotNet.Artifacts",
            runId);

        Type[] readTypes = Array.FindAll(AllBenchmarks, t => t.GetCustomAttribute<MutationBenchmarkAttribute>() is null);
        Type[] mutationTypes = Array.FindAll(AllBenchmarks, t => t.GetCustomAttribute<MutationBenchmarkAttribute>() is not null);

        string[] bdnArgs = passthrough.Count > 0 ? [.. passthrough] : ["--filter", "*"];

        IConfig readConfig = BenchmarkConfigFactory.Create(profile, isMutation: false, Path.Combine(baseArtifacts, "read"));
        IConfig mutationConfig = BenchmarkConfigFactory.Create(profile, isMutation: true, Path.Combine(baseArtifacts, "mutation"));

        BenchmarkSwitcher.FromTypes(readTypes).Run(bdnArgs, readConfig);
        BenchmarkSwitcher.FromTypes(mutationTypes).Run(bdnArgs, mutationConfig);
        return 0;
    }
}
