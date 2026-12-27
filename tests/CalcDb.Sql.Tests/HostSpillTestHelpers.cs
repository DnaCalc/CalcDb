using System.Collections.Concurrent;
using CalcDb.Catalog;
using CalcDb.Sql;
using CalcDb.Sql.Spill;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Test-host filesystem adapters over portable <see cref="StreamSqlTempStore"/> and
/// <see cref="AttachmentBlobCodec"/> (RQ-PORT-01, H-05, BUG-REV-011).
/// </summary>
internal static class HostSpillTestHelpers
{
    public static StreamSqlTempStore CreateDirectoryTempStore(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        Directory.CreateDirectory(directoryPath);
        var paths = new ConcurrentDictionary<ulong, string>();

        return new StreamSqlTempStore(
            createBackend: (inc, role) =>
            {
                string safeRole = string.Concat(role.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
                string path = Path.Combine(directoryPath, $"calcdb-spill-{safeRole}-{inc}-{Guid.NewGuid():N}.tmp");
                try
                {
                    var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.None);
                    paths[inc] = path;
                    return (new StreamPositionedFile(fs, inc, path, ownsStream: true), null);
                }
                catch (Exception ex)
                {
                    return (null, SqlFailure.TempWork(SqlPhase.Open, "TempWork.CreateFailed", $"cannot create temp file '{path}': {ex.Message}"));
                }
            },
            deleteBackend: (owner, _) =>
            {
                if (paths.TryGetValue(owner.Incarnation, out string? path))
                {
                    if (File.Exists(path))
                    {
                        try
                        {
                            File.Delete(path);
                        }
                        catch (Exception ex)
                        {
                            return SqlFailure.TempWork(SqlPhase.Open, "TempWork.DeleteDeferred", $"deleting temp file '{path}' failed: {ex.Message}");
                        }
                    }
                    paths.TryRemove(owner.Incarnation, out string? _);
                }
                return null;
            });
    }

    public static byte[] EncodeAttachmentFromFile(string filePath, out string fileName, out string fileType)
    {
        fileName = Path.GetFileName(filePath);
        fileType = Path.GetExtension(filePath).TrimStart('.');
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return AttachmentBlobCodec.EncodeFromStream(stream, fileName, fileType);
    }
}
