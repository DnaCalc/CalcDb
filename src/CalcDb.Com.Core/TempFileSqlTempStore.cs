using System.Runtime.Versioning;
using CalcDb.Sql;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Storage.Windows;

namespace CalcDb.Com;

/// <summary>
/// Windows temporary-file <see cref="ISqlTempStore"/> backed by exclusive <see cref="WindowsFile"/> handles opened
/// with <c>FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE</c> (II-11 §21, Master Plan <c>Perf-6</c>).
/// Wrap inside <see cref="LazySqlTempStore"/> via <see cref="ComDatabaseSession.CreateOnDemandExecutionOptions"/> so
/// zero OS temporary files are created unless an operator actually overflows its resident budget.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TempFileSqlTempStore : PositionedFileSqlTempStore
{
    public TempFileSqlTempStore(string? directory = null)
        : base(
            (incarnation, role) => CreateTempFile(directory, incarnation, role),
            DeleteTempFile)
    {
    }

    private static (IPositionedFile? File, SqlFailure? Failure) CreateTempFile(string? directory, ulong incarnation, string role)
    {
        string root = string.IsNullOrWhiteSpace(directory) ? Path.GetTempPath() : directory;
        string safeRole = SanitizeRole(role);
        string path = Path.Combine(root, $"calcdb-sql-spill-{safeRole}-{incarnation}-{Guid.NewGuid():N}.tmp");
        OpenResult opened = WindowsFile.CreateTemporary(path, Admission.Exclusive, deleteOnClose: true);
        if (opened.File is { } file)
        {
            return (file, null);
        }
        return (null, SqlFailure.TempWork(
            SqlPhase.Open,
            "TempWork.CreateFailed",
            $"failed to create temporary spill file '{path}' (native error {opened.NativeError})"));
    }

    private static SqlFailure? DeleteTempFile(TempFileOwner owner, IPositionedFile file)
    {
        if (file is WindowsFile wf && wf.Path.Length > 0)
        {
            try
            {
                if (File.Exists(wf.Path))
                {
                    File.Delete(wf.Path);
                }
            }
            catch (IOException)
            {
                // FILE_FLAG_DELETE_ON_CLOSE already scheduled kernel removal on handle close.
            }
            catch (UnauthorizedAccessException)
            {
                // Transient share/indexer lock; FILE_FLAG_DELETE_ON_CLOSE completes removal on close.
            }
        }
        return null;
    }

    private static string SanitizeRole(string role)
    {
        if (string.IsNullOrEmpty(role))
        {
            return "spill";
        }
        Span<char> buf = stackalloc char[Math.Min(role.Length, 24)];
        int n = 0;
        for (int i = 0; i < role.Length && n < buf.Length; i++)
        {
            char c = role[i];
            buf[n++] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }
        return new string(buf[..n]);
    }
}
