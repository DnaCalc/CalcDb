using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Exporters.Csv;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Order;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Perfolizer.Horology;
using Perfolizer.Metrology;

namespace CalcDb.Benchmarks.Infrastructure;

public enum RunProfile
{
    Quick,
    Full,
}

public enum EngineSelection
{
    Both,
    Ace,
    CalcDb,
}

public static class BenchmarkConfigFactory
{
    public static IConfig Create(
        RunProfile profile,
        bool isMutation,
        string artifactsPath)
    {
        // Use InProcessEmitToolchain so benchmarks run directly on our .NET 11 x64 [STAThread] host with
        // full [MemoryDiagnoser] attribution and zero 380k-LOC child MSBuild recompilation overhead.
        Job job = Job.Default
            .WithId(isMutation ? "Mut" : "Read")
            .WithToolchain(InProcessEmitToolchain.Instance)
            .WithPlatform(Platform.X64);

        if (isMutation)
        {
            job = job
                .WithStrategy(RunStrategy.Monitoring)
                .WithInvocationCount(1)
                .WithUnrollFactor(1)
                .WithLaunchCount(1)
                .WithWarmupCount(profile == RunProfile.Quick ? 1 : 2)
                .WithIterationCount(profile == RunProfile.Quick ? 3 : 7);
        }
        else if (profile == RunProfile.Quick)
        {
            job = job
                .WithLaunchCount(1)
                .WithWarmupCount(1)
                .WithIterationCount(3)
                .WithIterationTime(TimeInterval.FromMilliseconds(250));
        }
        else
        {
            job = job
                .WithLaunchCount(1)
                .WithWarmupCount(3)
                .WithIterationCount(10);
        }

        return ManualConfig.CreateEmpty()
            .WithArtifactsPath(artifactsPath)
            .AddJob(job)
            .AddLogger(ConsoleLogger.Default)
            .AddDiagnoser(MemoryDiagnoser.Default)
            .AddColumnProvider(DefaultColumnProviders.Instance)
            .HideColumns(
                Column.Job,
                Column.EnvironmentVariables,
                Column.Runtime,
                Column.Platform,
                Column.Toolchain,
                Column.LaunchCount,
                Column.WarmupCount,
                Column.IterationCount,
                Column.IterationTime,
                Column.InvocationCount,
                Column.UnrollFactor,
                Column.RunStrategy,
                Column.RatioSD,
                Column.AllocRatio,
                Column.Arguments)
            .AddExporter(MarkdownExporter.GitHub)
            .AddExporter(CsvExporter.Default)
            .WithSummaryStyle(SummaryStyle.Default.WithSizeUnit(SizeUnit.KB))
            .WithOrderer(new DefaultOrderer(SummaryOrderPolicy.Declared, MethodOrderPolicy.Declared));
    }
}
