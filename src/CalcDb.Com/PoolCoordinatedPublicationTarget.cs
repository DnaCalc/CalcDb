using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Com;

/// <summary>
/// Wraps a standalone OLE DB or ODBC <see cref="IPublicationTarget"/> (whose shared writable session opened under
/// <c>Admission.SharedReadWrite</c> with a mandatory companion lock file via <c>LockFile.Join</c>; Wave 206
/// <c>BUG-PEER-LOCK-ADMISSION</c>) so it never publishes uncoordinated writes over a separate <see cref="PageCache"/>
/// while an in-process DAO/ADO <see cref="FileSessionPool"/> coordinator holds the same database file.
/// </summary>
internal sealed class PoolCoordinatedPublicationTarget(string fullPath, IPublicationTarget inner, string providerLabel) : IPublicationTarget
{
    public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
    {
        if (FileSessionPool.FindCoordinator(fullPath) is not null)
        {
            failure = $"concurrent {providerLabel} write while an in-process DAO/ADO session holds '{fullPath}' is not coordinated";
            return null;
        }
        return inner.Writable(cache, pages, out failure);
    }

    public bool IsExclusiveSession(PageCache cache) => inner.IsExclusiveSession(cache);

    public bool IsSecondaryCommitSlot(PageCache cache) => inner.IsSecondaryCommitSlot(cache);
}
