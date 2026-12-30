using System.Collections.Concurrent;

using CalcDb.Sql;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;

namespace CalcDb.Com;

/// <summary>
/// On-demand <see cref="SqlExecutionOptions"/> and OS temp-file <see cref="ISqlTempStore"/> factory shared by
/// native OLE DB and ODBC hosts in <c>CalcDb.Com</c> (W-L5, W-L6, W-14, II-11 §§17–21, Perf-6, Perf-7). Resident
/// queries stay on ACE-exact in-memory paths with zero temp files allocated; spilling operators lazily materialize
/// temp files in <see cref="Path.GetTempPath"/> and delete them deterministically on <see cref="ISqlTempStore.Dispose"/>.
/// </summary>
internal static class ComHostSqlExecution
{
    internal static SqlExecutionOptions CreateOnDemandOptions(
        PreparedPlanCache? planCache = null,
        long budgetBytes = SqlExecutionOptions.DefaultOnDemandBudgetBytes)
    {
        SqlExecutionOptions onDemand = SqlExecutionOptions.CreateOnDemand(
            budgetBytes: budgetBytes,
            lazyTempStoreFactory: CreateTempFileStore);
        return planCache is null
            ? onDemand
            : new SqlExecutionOptions
            {
                Budget = onDemand.Budget,
                TempStore = onDemand.TempStore,
                OnDemandSpillOnly = onDemand.OnDemandSpillOnly,
                PlanCache = planCache,
            };
    }

    internal static ISqlTempStore CreateTempFileStore()
    {
        var paths = new ConcurrentDictionary<ulong, string>();
        return new StreamSqlTempStore(
            createBackend: (incarnation, role) =>
            {
                string safeRole = SanitizeRole(role);
                string path = Path.Combine(
                    Path.GetTempPath(),
                    $"calcdb-com-spill-{safeRole}-{Environment.ProcessId}-{incarnation}-{Guid.NewGuid():N}.tmp");
                FileStream? stream = null;
                try
                {
                    stream = new FileStream(
                        path,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 4096,
                        FileOptions.RandomAccess);
                    var positioned = new StreamPositionedFile(stream, incarnation, $"{safeRole}-{incarnation}", ownsStream: true);
                    paths[incarnation] = path;
                    return (positioned, null);
                }
                catch (Exception ex)
                {
                    stream?.Dispose();
                    TryDeleteQuietly(path);
                    return (null, SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.CreateFailed",
                        $"failed to create COM spill temp file '{safeRole}': {ex.Message}"));
                }
            },
            deleteBackend: (owner, _file) =>
            {
                if (!paths.TryGetValue(owner.Incarnation, out string? path))
                {
                    return null;
                }
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                    paths.TryRemove(owner.Incarnation, out _);
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.DeleteDeferred",
                        $"deleting COM spill temp file '{owner.Role}' failed: {ex.Message}");
                }
            });
    }

    private static string SanitizeRole(string role)
    {
        if (string.IsNullOrEmpty(role))
        {
            return "spill";
        }
        Span<char> buffer = role.Length <= 32 ? stackalloc char[role.Length] : new char[32];
        int len = Math.Min(role.Length, buffer.Length);
        for (int i = 0; i < len; i++)
        {
            char c = role[i];
            buffer[i] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }
        return new string(buffer[..len]);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
