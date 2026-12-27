using CalcDb.Catalog;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

internal sealed record TestCrashCutExportResult(
    string OutputDirectory,
    string ManifestPath,
    IReadOnlyList<string> ImageFiles,
    int DistinctImageCount,
    int TotalStateCount);

/// <summary>
/// Test-host filesystem adapters over portable <see cref="AttachmentBlobCodec"/> and <see cref="CrashCutExporter"/>
/// (RQ-PORT-01, H-05).
/// </summary>
internal static class HostEffectTestHelpers
{
    public static byte[] EncodeAttachmentFromFile(string filePath, out string fileName, out string fileType)
    {
        fileName = Path.GetFileName(filePath);
        fileType = Path.GetExtension(filePath).TrimStart('.');
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return AttachmentBlobCodec.EncodeFromStream(stream, fileName, fileType);
    }

    public static TestCrashCutExportResult ExportCrashCutsToDirectory(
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
