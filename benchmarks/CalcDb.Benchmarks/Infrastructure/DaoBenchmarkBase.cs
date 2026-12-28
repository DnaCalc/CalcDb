using BenchmarkDotNet.Attributes;

namespace CalcDb.Benchmarks.Infrastructure;

public abstract class DaoBenchmarkBase
{
    public static EngineKind[] ActiveEngines { get; set; } = [EngineKind.Ace, EngineKind.CalcDb];

    [ParamsSource(nameof(GetEngines))]
    public EngineKind Engine { get; set; }

    public static IEnumerable<EngineKind> GetEngines() => ActiveEngines;
}
