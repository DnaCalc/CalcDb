using CalcDb.Storage;

namespace CalcDb.Storage.Tests;

internal sealed record TestCrashCutExportResult(
    string OutputDirectory,
    string ManifestPath,
    IReadOnlyList<string> ImageFiles,
    int DistinctImageCount,
    int TotalStateCount);

/// <summary>
/// Test-host directory writer over portable <see cref="CrashCutExporter.Export"/> (RQ-PORT-01, H-05).
/// </summary>
internal static class CrashCutHostExportHelper
{
    public static TestCrashCutExportResult ExportToDirectory(
        CrashCutEnumeration enumeration,
        string outputDirectory,
        string fileExtension = ".accdb")
    {
        Directory.CreateDirectory(outputDirectory);
        CrashCutExportBundle bundle = CrashCutExporter.Export(
            enumeration,
            (fileName, bytes) => File.WriteAllBytes(Path.Combine(outputDirectory, fileName), bytes.ToArray()),
            fileExtension);

        List<string> imageFiles = [.. bundle.ImageFiles.Select(f => Path.Combine(outputDirectory, f.FileName))];
        string manifestPath = Path.Combine(outputDirectory, bundle.ManifestFileName);
        return new TestCrashCutExportResult(
            outputDirectory,
            manifestPath,
            imageFiles,
            bundle.DistinctImageCount,
            bundle.TotalStateCount);
    }
}
