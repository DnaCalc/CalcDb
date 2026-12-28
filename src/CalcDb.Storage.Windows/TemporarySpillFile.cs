using System.Runtime.Versioning;

namespace CalcDb.Storage.Windows;

/// <summary>
/// The native realization of the spill workspace (II-03 §5.2): an owned temporary file opened exclusively through
/// <see cref="WindowsFile"/>, holding a <see cref="PositionedSpillStore"/>. It is live workspace, never the database
/// and never replayed: disposing closes and deletes it. A deferred store (<see cref="Deferred"/>) creates its file at the
/// first spill, so a session that never spills never touches the temporary folder; a file that cannot be created is a
/// failed spill write, which leaves the resident image authoritative.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TemporarySpillFile : ISpillStore, IDisposable
{
    private readonly Lock _lock = new();
    private WindowsFile? _file;
    private ISpillStore? _store;
    private bool _encrypt;
    private bool _disposed;

    private TemporarySpillFile(string path, int payloadSize, bool encrypt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(payloadSize, 1);
        Path = path;
        PayloadSize = payloadSize;
        _encrypt = encrypt;
    }

    /// <summary>The file's path, chosen at construction; the file exists from the first spill (or from <see cref="Create"/>).</summary>
    public string Path { get; }

    public int PayloadSize { get; }

    /// <summary>Whether spilled payloads are encrypted under an ephemeral per-session AES-256-GCM key (A-04 §6.2, N10, T-LARGE-18).</summary>
    public bool IsEncrypted
    {
        get
        {
            lock (_lock)
            {
                return _encrypt;
            }
        }
    }

    public int LiveRecords
    {
        get
        {
            lock (_lock)
            {
                return _store?.LiveRecords ?? 0;
            }
        }
    }

    /// <summary>A store whose file exists from now on.</summary>
    public static TemporarySpillFile Create(int payloadSize, string? directory = null, bool encrypt = false)
    {
        TemporarySpillFile spill = Deferred(payloadSize, directory, encrypt);
        if (spill.Open() is { } failure)
        {
            throw new IOException(failure);
        }
        return spill;
    }

    /// <summary>A store whose file is created at the first spill write.</summary>
    public static TemporarySpillFile Deferred(int payloadSize, string? directory = null, bool encrypt = false) =>
        new(System.IO.Path.Combine(directory ?? System.IO.Path.GetTempPath(), $"calcdb-spill-{Guid.NewGuid():N}.tmp"), payloadSize, encrypt);

    /// <summary>Enable ephemeral AES-256-GCM spill encryption if the deferred file has not been created yet (e.g. after in-place <c>NewPassword</c>).</summary>
    public void EnableEncryptionIfUnopened()
    {
        lock (_lock)
        {
            if (_store is null)
            {
                _encrypt = true;
            }
        }
    }

    public SpillWriteResult Write(in SpillRecordIdentity identity, ReadOnlyMemory<byte> payload)
    {
        ISpillStore store;
        lock (_lock)
        {
            if (Open() is { } failure)
            {
                return new SpillWriteResult(null, failure);
            }
            store = _store!;
        }
        return store.Write(identity, payload);
    }

    public SpillReadResult Read(SpillLocator locator, in SpillRecordIdentity expected, Memory<byte> payload)
    {
        ISpillStore? store;
        lock (_lock)
        {
            store = _store;
        }
        return store is null
            ? new SpillReadResult(SpillReadStatus.UnknownLocator, $"No live spill record at slot {locator.Slot}: the spill file was never created.")
            : store.Read(locator, expected, payload);
    }

    public void Release(SpillLocator locator)
    {
        ISpillStore? store;
        lock (_lock)
        {
            store = _store;
        }
        store?.Release(locator);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            bool storeDisposedFile = false;
            if (_store is IDisposable disposableStore)
            {
                storeDisposedFile = _store is PositionedSpillStore;
                disposableStore.Dispose();
                _store = null;
            }
            if (_file is not null)
            {
                if (!storeDisposedFile)
                {
                    _file.Dispose();
                }
                _file = null;
                try
                {
                    if (File.Exists(Path))
                    {
                        File.Delete(Path);
                    }
                }
                catch (IOException)
                {
                    // Transient share/indexer lock or concurrent removal on temp spill cleanup (BUG-CRB-052).
                }
                catch (UnauthorizedAccessException)
                {
                    // Read-only attribute or transient permission refusal on temp spill cleanup (BUG-CRB-052).
                }
            }
        }
    }

    /// <summary>Create the file if it does not exist yet; null on success, else the reason. Under the lock or before publication.</summary>
    private string? Open()
    {
        if (_disposed)
        {
            return "The spill file is disposed.";
        }
        if (_store is not null)
        {
            return null;
        }
        // A-04 §6.2 (N10, T-LARGE-18): open with FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE so OS
        // handle closure (including crash termination) automatically removes the temporary spill file.
        OpenResult opened = WindowsFile.CreateTemporary(Path, Admission.Exclusive, deleteOnClose: true);
        if (opened.File is not { } file)
        {
            return $"The spill file {Path} could not be created (native error {opened.NativeError}).";
        }
        _file = file;
        if (_encrypt)
        {
            var rawStore = new PositionedSpillStore(file, checked(PayloadSize + EncryptedSpillStore.OverheadBytes));
            _store = new EncryptedSpillStore(rawStore, PayloadSize, disposeInner: false);
        }
        else
        {
            _store = new PositionedSpillStore(file, PayloadSize);
        }
        return null;
    }
}
