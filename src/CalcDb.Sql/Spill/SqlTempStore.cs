using System.Buffers;
using System.Collections.Concurrent;
using CalcDb.Storage;

namespace CalcDb.Sql.Spill;

/// <summary>Lifecycle state of a registered disposable temporary file (II-11 §21, T-SQL-57, T-SQL-61).</summary>
public enum TempFileState : byte
{
    Registered = 0,
    Creating = 1,
    Open = 2,
    CreationFailed = 3,
    Closing = 4,
    Closed = 5,
    Deleted = 6,
    DeferredCleanup = 7,
}

/// <summary>
/// Tracks one in-flight or unsettled I/O transfer buffer on a <see cref="TempFileOwner"/> so buffer release never
/// relies on file disappearance (II-11 §21, T-SQL-57, T-SQL-61).
/// </summary>
public sealed class PendingTransferHandle
{
    private readonly Lock _lock = new();
    private bool _settled;
    private TransferReceipt? _receipt;

    internal PendingTransferHandle(ulong transferId, ulong fileIncarnation, ByteRange attempted, bool isWrite)
    {
        TransferId = transferId;
        FileIncarnation = fileIncarnation;
        Attempted = attempted;
        IsWrite = isWrite;
    }

    public ulong TransferId { get; }

    public ulong FileIncarnation { get; }

    public ByteRange Attempted { get; }

    public bool IsWrite { get; }

    public bool IsSettled
    {
        get
        {
            lock (_lock)
            {
                return _settled;
            }
        }
    }

    public TransferReceipt? Receipt
    {
        get
        {
            lock (_lock)
            {
                return _receipt;
            }
        }
    }

    internal void MarkSettled(TransferReceipt receipt)
    {
        lock (_lock)
        {
            _receipt = receipt;
            _settled = true;
        }
    }
}

/// <summary>
/// Execution-owned registration and lifetime record for one disposable temporary file (II-11 §21).
/// Registered before creation or I/O submission; tracks incarnation, proven readable extent, pending transfer
/// buffers, active published run references, and close/delete obligations.
/// </summary>
public sealed class TempFileOwner
{
    private readonly Lock _lock = new();
    internal Lock CleanupLock { get; } = new();
    private readonly Dictionary<ulong, PendingTransferHandle> _pendingTransfers = [];
    private readonly List<SqlFailure> _errors = [];
    private ulong _nextTransferId = 1;

    internal TempFileOwner(ulong fileId, ulong incarnation, string role)
    {
        FileId = fileId;
        Incarnation = incarnation;
        Role = role;
        State = TempFileState.Registered;
    }

    public ulong FileId { get; }

    public ulong Incarnation { get; }

    public string Role { get; }

    public TempFileState State { get; private set; }

    /// <summary>Exact byte offset proven readable on this file; short or failed writes never advance past proven bytes.</summary>
    public ulong ReadableExtent { get; private set; }

    /// <summary>Highest byte offset allocated or attempted in the backend.</summary>
    public ulong AllocatedExtent { get; private set; }

    public int ActiveRunReferences
    {
        get
        {
            lock (_lock)
            {
                return _activeRunReferences;
            }
        }
    }

    private int _activeRunReferences;

    public bool DeleteRequested
    {
        get
        {
            lock (_lock)
            {
                return _deleteRequested;
            }
        }
    }

    private bool _deleteRequested;

    public bool FileDisappeared
    {
        get
        {
            lock (_lock)
            {
                return _fileDisappeared;
            }
        }
    }

    private bool _fileDisappeared;

    public bool CancelRequested
    {
        get
        {
            lock (_lock)
            {
                return _cancelRequested;
            }
        }
    }

    private bool _cancelRequested;

    public int PendingTransferCount
    {
        get
        {
            lock (_lock)
            {
                return _pendingTransfers.Count;
            }
        }
    }

    /// <summary>True when any pending transfer buffer is still unsettled, even if the underlying file disappeared.</summary>
    public bool HasUnsettledBuffers => PendingTransferCount > 0;

    public IReadOnlyList<SqlFailure> Errors
    {
        get
        {
            lock (_lock)
            {
                return [.. _errors];
            }
        }
    }

    internal void SetState(TempFileState state)
    {
        lock (_lock)
        {
            State = state;
        }
    }

    internal PendingTransferHandle BeginTransfer(ByteRange attempted, bool isWrite)
    {
        lock (_lock)
        {
            ulong id = _nextTransferId++;
            var handle = new PendingTransferHandle(id, Incarnation, attempted, isWrite);
            _pendingTransfers[id] = handle;
            if (isWrite && attempted.End > AllocatedExtent)
            {
                AllocatedExtent = attempted.End;
            }
            return handle;
        }
    }

    internal void SettleTransfer(PendingTransferHandle handle, TransferReceipt receipt, bool keepBufferUnsettled = false)
    {
        lock (_lock)
        {
            if (handle.IsWrite && receipt.ProvenPrefixBytes > 0)
            {
                ulong provenEnd = checked(receipt.Attempted.Start + receipt.ProvenPrefixBytes);
                if (provenEnd > ReadableExtent)
                {
                    ReadableExtent = provenEnd;
                }
            }
            if (!keepBufferUnsettled)
            {
                handle.MarkSettled(receipt);
                _pendingTransfers.Remove(handle.TransferId);
            }
        }
    }

    public bool TryResolveUnsettledTransfer(ulong transferId, TransferReceipt settledReceipt)
    {
        lock (_lock)
        {
            if (!_pendingTransfers.TryGetValue(transferId, out PendingTransferHandle? handle))
            {
                return false;
            }
            handle.MarkSettled(settledReceipt);
            _pendingTransfers.Remove(transferId);
            return true;
        }
    }

    internal void SetReadableExtent(ulong extent)
    {
        lock (_lock)
        {
            ReadableExtent = extent;
        }
    }

    public void AddRunReference()
    {
        lock (_lock)
        {
            _activeRunReferences++;
        }
    }

    public int ReleaseRunReference()
    {
        lock (_lock)
        {
            if (_activeRunReferences > 0)
            {
                _activeRunReferences--;
            }
            return _activeRunReferences;
        }
    }

    internal void RequestDelete()
    {
        lock (_lock)
        {
            _deleteRequested = true;
        }
    }

    internal void RequestCancel()
    {
        lock (_lock)
        {
            _cancelRequested = true;
        }
    }

    public void MarkFileDisappeared()
    {
        lock (_lock)
        {
            // T-SQL-61: file disappearance never clears _pendingTransfers / unsettled buffer ownership.
            _fileDisappeared = true;
        }
    }

    internal void RecordError(SqlFailure failure)
    {
        lock (_lock)
        {
            _errors.Add(failure);
        }
    }
}

/// <summary>Summary of a cancellation or close settlement across all temporary files under an <see cref="ISqlTempStore"/> (T-SQL-61).</summary>
public sealed record TempSettlementReport(
    bool CleanTeardown,
    int TotalFiles,
    int UnresolvedFiles,
    int UnsettledBufferCount,
    IReadOnlyList<SqlFailure> SecondaryFailures);

/// <summary>
/// Portable disposable temporary storage contract for relational spilling (II-11 §21). Implementations wrap
/// <see cref="IPositionedFile"/>, portable <see cref="Stream"/>s, or in-memory fault-injectable buffers.
/// </summary>
public interface ISqlTempStore : IDisposable
{
    /// <summary>Register a temporary file owner before creation or I/O submission.</summary>
    TempFileOwner RegisterFile(string role);

    /// <summary>Attempt to materialize the registered temporary file backend.</summary>
    bool TryCreateFile(TempFileOwner owner, out SqlFailure? failure);

    /// <summary>Write <paramref name="buffer"/> at <paramref name="offset"/>, returning a transfer receipt and settling buffer ownership when complete.</summary>
    TransferReceipt WriteAt(TempFileOwner owner, ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default);

    /// <summary>Read into <paramref name="buffer"/> at <paramref name="offset"/>.</summary>
    TransferReceipt ReadAt(TempFileOwner owner, ulong offset, Memory<byte> buffer, CancellationToken cancellation = default);

    /// <summary>Explicitly flush buffers if needed by the backend.</summary>
    FileOperationResult Flush(TempFileOwner owner);

    /// <summary>Mark <paramref name="owner"/> for deletion and close/delete it once run references and pending transfers allow.</summary>
    bool TryCloseAndDelete(TempFileOwner owner, out SqlFailure? failure);

    /// <summary>Cancel future demand and settle all registered temporary files safely (idempotent and reentrant-safe).</summary>
    TempSettlementReport CancelAndSettle();

    /// <summary>Snapshot of all registered file owners under this store.</summary>
    IReadOnlyList<TempFileOwner> RegisteredFiles { get; }
}

/// <summary>
/// Portable helper that writes an entire buffer through <see cref="ISqlTempStore.WriteAt"/>, continuing authorized
/// suffixes on short writes and failing cleanly without advancing past proven bytes on failed or uncertain transfers (T-SQL-57).
/// </summary>
public static class TempStoreIo
{
    public static bool TryWriteExact(
        ISqlTempStore store,
        TempFileOwner owner,
        ulong offset,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellation,
        out SqlFailure? failure)
    {
        failure = null;
        int pos = 0;
        while (pos < data.Length)
        {
            if (cancellation.IsCancellationRequested || owner.CancelRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            TransferReceipt receipt = store.WriteAt(owner, checked(offset + (ulong)pos), data[pos..], cancellation);
            if (receipt.Status == TransferStatus.Cancelled)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            if (receipt.Status == TransferStatus.Failed)
            {
                string detail = receipt.PossibleEffect is { } range
                    ? $"temporary spill write failed at {range} (native error {receipt.NativeError?.ToString() ?? "none"})"
                    : $"temporary spill write failed at offset {offset + (ulong)pos}";
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.WriteFailed", detail);
                return false;
            }
            if (receipt.ProvenPrefixBytes == 0)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.ZeroProgressWrite", $"temporary spill write made zero proven progress at offset {offset + (ulong)pos}");
                return false;
            }
            pos = checked(pos + (int)receipt.ProvenPrefixBytes);
        }
        return true;
    }

    public static bool TryReadExact(
        ISqlTempStore store,
        TempFileOwner owner,
        ulong offset,
        Memory<byte> destination,
        CancellationToken cancellation,
        out SqlFailure? failure)
    {
        failure = null;
        int pos = 0;
        while (pos < destination.Length)
        {
            if (cancellation.IsCancellationRequested || owner.CancelRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            TransferReceipt receipt = store.ReadAt(owner, checked(offset + (ulong)pos), destination[pos..], cancellation);
            if (receipt.Status == TransferStatus.Cancelled)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            if (receipt.Status is TransferStatus.Failed or TransferStatus.EndOfFile)
            {
                if (receipt.Status == TransferStatus.EndOfFile && receipt.ProvenPrefixBytes > 0)
                {
                    pos = checked(pos + (int)receipt.ProvenPrefixBytes);
                    if (pos == destination.Length)
                    {
                        return true;
                    }
                }
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    receipt.Status == TransferStatus.EndOfFile ? "TempWork.TruncatedRead" : "TempWork.ReadFailed",
                    $"temporary spill read failed ({receipt.Status}) at offset {offset + (ulong)pos}");
                return false;
            }
            if (receipt.ProvenPrefixBytes == 0)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.ZeroProgressRead", $"temporary spill read made zero proven progress at offset {offset + (ulong)pos}");
                return false;
            }
            pos = checked(pos + (int)receipt.ProvenPrefixBytes);
        }
        return true;
    }
}

/// <summary>
/// <see cref="ISqlTempStore"/> backed by injected <see cref="IPositionedFile"/> instances (portable VFS seam, II-11 §21).
/// </summary>
public class PositionedFileSqlTempStore : ISqlTempStore
{
    private readonly Lock _lock = new();
    private readonly Func<ulong, string, (IPositionedFile? File, SqlFailure? Failure)> _createBackend;
    private readonly Func<TempFileOwner, IPositionedFile, SqlFailure?>? _deleteBackend;
    private readonly List<TempFileOwner> _owners = [];
    private readonly Dictionary<ulong, IPositionedFile> _files = [];
    private readonly Dictionary<ulong, (IPositionedFile File, bool HandleClosed)> _deferredDeletes = [];
    private ulong _nextFileId = 1;
    private ulong _nextIncarnation = 1;
    private bool _disposed;

    public PositionedFileSqlTempStore(
        Func<ulong, string, IPositionedFile?> fileFactory,
        Action<ulong>? deleteCallback = null)
    {
        ArgumentNullException.ThrowIfNull(fileFactory);
        _createBackend = (incarnation, role) =>
        {
            IPositionedFile? file = fileFactory(incarnation, role);
            return file is not null
                ? (file, null)
                : (null, SqlFailure.TempWork(SqlPhase.Open, "TempWork.CreateFailed", $"failed to create temporary file '{role}'"));
        };
        _deleteBackend = deleteCallback is null ? null : (owner, _) =>
        {
            deleteCallback(owner.Incarnation);
            return null;
        };
    }

    protected PositionedFileSqlTempStore(
        Func<ulong, string, (IPositionedFile? File, SqlFailure? Failure)> createBackend,
        Func<TempFileOwner, IPositionedFile, SqlFailure?>? deleteBackend)
    {
        ArgumentNullException.ThrowIfNull(createBackend);
        _createBackend = createBackend;
        _deleteBackend = deleteBackend;
    }

    public IReadOnlyList<TempFileOwner> RegisteredFiles
    {
        get
        {
            lock (_lock)
            {
                return [.. _owners];
            }
        }
    }

    public TempFileOwner RegisterFile(string role)
    {
        ArgumentException.ThrowIfNullOrEmpty(role);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var owner = new TempFileOwner(_nextFileId++, _nextIncarnation++, role);
            _owners.Add(owner);
            return owner;
        }
    }

    public virtual bool TryCreateFile(TempFileOwner owner, out SqlFailure? failure)
    {
        failure = null;
        if (owner.CancelRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            return false;
        }
        owner.SetState(TempFileState.Creating);
        (IPositionedFile? file, SqlFailure? createFailure) = _createBackend(owner.Incarnation, owner.Role);
        if (file is null || createFailure is not null)
        {
            failure = createFailure ?? SqlFailure.TempWork(SqlPhase.Open, "TempWork.CreateFailed", $"failed to create temporary file '{owner.Role}'");
            owner.SetState(TempFileState.CreationFailed);
            owner.RecordError(failure);
            return false;
        }
        bool canceled;
        lock (_lock)
        {
            canceled = _disposed || owner.CancelRequested;
            if (canceled)
            {
                _deferredDeletes[owner.FileId] = (file, HandleClosed: false);
            }
            else
            {
                _files[owner.FileId] = file;
                owner.SetState(TempFileState.Open);
            }
        }
        if (canceled)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            _ = TryCloseAndDelete(owner, out _);
            return false;
        }
        return true;
    }

    public virtual TransferReceipt WriteAt(TempFileOwner owner, ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
        if (cancellation.IsCancellationRequested || owner.CancelRequested)
        {
            return new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = 0,
                RequestGeneration = 0,
                Attempted = attempted,
                Status = TransferStatus.Cancelled,
                ProvenPrefixBytes = 0,
            };
        }
        IPositionedFile? file;
        lock (_lock)
        {
            _files.TryGetValue(owner.FileId, out file);
        }
        if (file is null || owner.State != TempFileState.Open)
        {
            return new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = 0,
                RequestGeneration = 0,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                ProvenPrefixBytes = 0,
            };
        }

        PendingTransferHandle pending = owner.BeginTransfer(attempted, isWrite: true);
        TransferReceipt receipt;
        try
        {
            receipt = file.WriteAt(offset, buffer, cancellation);
        }
        catch (Exception)
        {
            receipt = new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = pending.TransferId,
                RequestGeneration = 1,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                ProvenPrefixBytes = 0,
                PossibleEffect = attempted,
            };
        }
        bool keepPending = ShouldKeepBufferUnsettled(owner, pending, receipt);
        owner.SettleTransfer(pending, receipt, keepPending);
        return receipt;
    }

    public virtual TransferReceipt ReadAt(TempFileOwner owner, ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
    {
        ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
        if (cancellation.IsCancellationRequested || owner.CancelRequested)
        {
            return new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = 0,
                RequestGeneration = 0,
                Attempted = attempted,
                Status = TransferStatus.Cancelled,
                ProvenPrefixBytes = 0,
            };
        }
        IPositionedFile? file;
        lock (_lock)
        {
            _files.TryGetValue(owner.FileId, out file);
        }
        if (file is null || owner.State != TempFileState.Open)
        {
            return new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = 0,
                RequestGeneration = 0,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                ProvenPrefixBytes = 0,
            };
        }

        PendingTransferHandle pending = owner.BeginTransfer(attempted, isWrite: false);
        TransferReceipt receipt;
        try
        {
            receipt = file.ReadAt(offset, buffer, cancellation);
        }
        catch (Exception)
        {
            receipt = new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = pending.TransferId,
                RequestGeneration = 1,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                ProvenPrefixBytes = 0,
            };
        }
        owner.SettleTransfer(pending, receipt);
        return receipt;
    }

    public virtual FileOperationResult Flush(TempFileOwner owner)
    {
        IPositionedFile? file;
        lock (_lock)
        {
            _files.TryGetValue(owner.FileId, out file);
        }
        return file is null
            ? new FileOperationResult(false, null, "flush")
            : file.Flush();
    }

    public virtual bool TryCloseAndDelete(TempFileOwner owner, out SqlFailure? failure)
    {
        failure = null;
        // Serialize close/delete per owner outside _lock (lock order: owner.CleanupLock -> _lock) so concurrent
        // TryCloseAndDelete / CancelAndSettle / TryCreateFile cancel-race calls never double-dispose handles,
        // duplicate _deleteBackend invocations, or observe an absent entry mid-close/delete (BUG-REV-011, T-SQL-61).
        lock (owner.CleanupLock)
        {
            owner.RequestDelete();
            if (owner.State is TempFileState.Deleted or TempFileState.CreationFailed)
            {
                return true;
            }
            if (owner.HasUnsettledBuffers)
            {
                owner.SetState(TempFileState.DeferredCleanup);
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    "TempWork.UnsettledBuffers",
                    $"cannot complete deletion of temporary file '{owner.Role}' while {owner.PendingTransferCount} transfer buffer(s) remain unsettled");
                owner.RecordError(failure);
                return false;
            }

            IPositionedFile? file;
            bool handleClosed;
            lock (_lock)
            {
                if (_files.Remove(owner.FileId, out file))
                {
                    handleClosed = false;
                }
                else if (_deferredDeletes.TryGetValue(owner.FileId, out (IPositionedFile File, bool HandleClosed) deferred))
                {
                    file = deferred.File;
                    handleClosed = deferred.HandleClosed;
                }
                else
                {
                    file = null;
                    handleClosed = false;
                }
            }
            if (file is null)
            {
                owner.SetState(owner.State == TempFileState.Registered ? TempFileState.Deleted : TempFileState.Closed);
                return true;
            }

            if (!handleClosed)
            {
                owner.SetState(TempFileState.Closing);
                try
                {
                    file.Dispose();
                }
                catch (Exception ex)
                {
                    lock (_lock)
                    {
                        _deferredDeletes[owner.FileId] = (file, HandleClosed: false);
                    }
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CloseFailed", $"closing temporary file '{owner.Role}' failed: {ex.Message}");
                    owner.SetState(TempFileState.DeferredCleanup);
                    owner.RecordError(failure);
                    return false;
                }
            }

            if (_deleteBackend is not null)
            {
                SqlFailure? delFailure;
                try
                {
                    delFailure = _deleteBackend(owner, file);
                }
                catch (Exception ex)
                {
                    delFailure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.DeleteDeferred", $"deleting temporary file '{owner.Role}' failed: {ex.Message}");
                }
                if (delFailure is not null)
                {
                    lock (_lock)
                    {
                        _deferredDeletes[owner.FileId] = (file, HandleClosed: true);
                    }
                    failure = delFailure;
                    owner.SetState(TempFileState.DeferredCleanup);
                    owner.RecordError(failure);
                    return false;
                }
            }
            lock (_lock)
            {
                _deferredDeletes.Remove(owner.FileId);
            }
            owner.SetState(TempFileState.Deleted);
            return true;
        }
    }

    public TempSettlementReport CancelAndSettle()
    {
        List<TempFileOwner> snapshot;
        lock (_lock)
        {
            snapshot = [.. _owners];
        }
        var secondary = new List<SqlFailure>();
        int unresolvedFiles = 0;
        int unsettledBuffers = 0;
        foreach (TempFileOwner owner in snapshot)
        {
            owner.RequestCancel();
            if (!TryCloseAndDelete(owner, out SqlFailure? closeFail) && closeFail is not null)
            {
                secondary.Add(closeFail);
            }
            if (owner.State is not (TempFileState.Deleted or TempFileState.CreationFailed))
            {
                unresolvedFiles++;
            }
            unsettledBuffers += owner.PendingTransferCount;
        }
        return new TempSettlementReport(
            CleanTeardown: unresolvedFiles == 0 && unsettledBuffers == 0 && secondary.Count == 0,
            TotalFiles: snapshot.Count,
            UnresolvedFiles: unresolvedFiles,
            UnsettledBufferCount: unsettledBuffers,
            SecondaryFailures: secondary);
    }

    protected virtual bool ShouldKeepBufferUnsettled(TempFileOwner owner, PendingTransferHandle pending, TransferReceipt receipt) => false;

    public void Dispose()
    {
        bool already;
        lock (_lock)
        {
            already = _disposed;
            _disposed = true;
        }
        if (!already)
        {
            _ = CancelAndSettle();
        }
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Portable <see cref="IPositionedFile"/> adapter over a seekable <see cref="Stream"/> (no platform-specific P/Invokes).
/// </summary>
public sealed class StreamPositionedFile : IPositionedFile
{
    private readonly Lock _lock = new();
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private ulong _requestId;
    private bool _disposed;

    public StreamPositionedFile(Stream stream, ulong incarnation, string name, bool ownsStream = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek || !stream.CanRead || !stream.CanWrite)
        {
            throw new ArgumentException("Positioned file stream must support Seek, Read, and Write.", nameof(stream));
        }
        _stream = stream;
        _ownsStream = ownsStream;
        Incarnation = incarnation;
        Identity = new FileIdentity("stream", name, "portable-stream");
    }

    public ulong Incarnation { get; }

    public FileIdentity Identity { get; }

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
    {
        ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
        lock (_lock)
        {
            if (_disposed)
            {
                return FailedReceipt(attempted, 0);
            }
            if (cancellation.IsCancellationRequested)
            {
                return CancelledReceipt(attempted);
            }
            ulong req = ++_requestId;
            try
            {
                if (offset > (ulong)_stream.Length)
                {
                    return new TransferReceipt
                    {
                        FileIncarnation = Incarnation,
                        RequestId = req,
                        RequestGeneration = 1,
                        Attempted = attempted,
                        Status = TransferStatus.EndOfFile,
                        BackendReportedCount = 0,
                        ProvenPrefixBytes = 0,
                    };
                }
                _stream.Position = checked((long)offset);
                int totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    int n = _stream.Read(buffer.Span[totalRead..]);
                    if (n == 0)
                    {
                        break;
                    }
                    totalRead += n;
                }
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = req,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = totalRead == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                    BackendReportedCount = (ulong)totalRead,
                    ProvenPrefixBytes = (ulong)totalRead,
                };
            }
            catch (Exception)
            {
                return FailedReceipt(attempted, req);
            }
        }
    }

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
        lock (_lock)
        {
            if (_disposed)
            {
                return FailedReceipt(attempted, 0);
            }
            if (cancellation.IsCancellationRequested)
            {
                return CancelledReceipt(attempted);
            }
            ulong req = ++_requestId;
            try
            {
                _stream.Position = checked((long)offset);
                _stream.Write(buffer.Span);
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = req,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Complete,
                    BackendReportedCount = (ulong)buffer.Length,
                    ProvenPrefixBytes = (ulong)buffer.Length,
                };
            }
            catch (Exception)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = req,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    PossibleEffect = attempted,
                };
            }
        }
    }

    public FileOperationResult Flush()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return new FileOperationResult(false, null, "flush");
            }
            _stream.Flush();
            return FileOperationResult.Ok("flush");
        }
    }

    public ulong GetExtent()
    {
        lock (_lock)
        {
            return _disposed ? 0 : (ulong)_stream.Length;
        }
    }

    public FileOperationResult SetExtent(ulong extent)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return new FileOperationResult(false, null, "set-extent");
            }
            _stream.SetLength(checked((long)extent));
            return FileOperationResult.Ok("set-extent");
        }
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
            if (_ownsStream)
            {
                _stream.Dispose();
            }
        }
    }

    private TransferReceipt CancelledReceipt(ByteRange attempted) => new()
    {
        FileIncarnation = Incarnation,
        RequestId = ++_requestId,
        RequestGeneration = 1,
        Attempted = attempted,
        Status = TransferStatus.Cancelled,
        ProvenPrefixBytes = 0,
    };

    private TransferReceipt FailedReceipt(ByteRange attempted, ulong req) => new()
    {
        FileIncarnation = Incarnation,
        RequestId = req,
        RequestGeneration = 1,
        Attempted = attempted,
        Status = TransferStatus.Failed,
        ProvenPrefixBytes = 0,
    };
}

/// <summary>
/// Portable <see cref="Stream"/>-backed or host-factory-backed <see cref="ISqlTempStore"/> (RQ-PORT-01, II-11 §21;
/// zero direct OS filesystem calls inside <c>CalcDb.Sql</c>). Host adapters supply temp-file creation and deferred
/// deletion callbacks through the factory constructor while retaining full <c>BUG-REV-011</c> retryable cleanup.
/// </summary>
public sealed class StreamSqlTempStore : PositionedFileSqlTempStore
{
    public StreamSqlTempStore(Func<ulong, string, Stream> streamFactory)
        : base(
            (inc, role) =>
            {
                ArgumentNullException.ThrowIfNull(streamFactory);
                Stream s = streamFactory(inc, role);
                return (new StreamPositionedFile(s, inc, $"{role}-{inc}"), null);
            },
            null)
    {
        ArgumentNullException.ThrowIfNull(streamFactory);
    }

    public StreamSqlTempStore(
        Func<ulong, string, (IPositionedFile? File, SqlFailure? Failure)> createBackend,
        Func<TempFileOwner, IPositionedFile, SqlFailure?>? deleteBackend = null)
        : base(createBackend, deleteBackend)
    {
    }
}

/// <summary>
/// Portable in-memory, fault-injectable <see cref="ISqlTempStore"/> for tests and bounded in-process spill
/// (supports short writes, failed/uncertain writes, delayed buffer settlement, file disappearance, and corruption injection).
/// </summary>
public sealed class MemorySqlTempStore : PositionedFileSqlTempStore
{
    private readonly FaultConfig _faults;
    private readonly ConcurrentDictionary<ulong, MemorySpillFile> _backing = new();

    public MemorySqlTempStore()
        : this(new FaultConfig())
    {
    }

    private MemorySqlTempStore(FaultConfig faults)
        : base(
            (inc, role) => faults.Create(inc, role),
            (owner, _) => faults.Delete(owner))
    {
        _faults = faults;
        _faults.Backing = _backing;
    }

    public int CreatedCount => _faults.CreatedCount;

    public int DeletedCount => _faults.DeletedCount;

    public long TotalBytesWritten => _faults.TotalBytesWritten;

    public int? FailCreateAfterCount
    {
        get => _faults.FailCreateAfterCount;
        set => _faults.FailCreateAfterCount = value;
    }

    public int? ShortWriteMaxBytes
    {
        get => _faults.ShortWriteMaxBytes;
        set => _faults.ShortWriteMaxBytes = value;
    }

    public long? FailWriteAfterTotalBytes
    {
        get => _faults.FailWriteAfterTotalBytes;
        set => _faults.FailWriteAfterTotalBytes = value;
    }

    public int? UncertainWriteAfterCount
    {
        get => _faults.UncertainWriteAfterCount;
        set => _faults.UncertainWriteAfterCount = value;
    }

    public bool DeferBufferSettlementOnFailedWrite
    {
        get => _faults.DeferBufferSettlementOnFailedWrite;
        set => _faults.DeferBufferSettlementOnFailedWrite = value;
    }

    public bool FailDelete
    {
        get => _faults.FailDelete;
        set => _faults.FailDelete = value;
    }

    public byte[]? SnapshotBytes(ulong fileIncarnation) =>
        _backing.TryGetValue(fileIncarnation, out MemorySpillFile? f) ? f.Snapshot() : null;

    public bool CorruptByte(ulong fileIncarnation, ulong offset, byte newValue) =>
        _backing.TryGetValue(fileIncarnation, out MemorySpillFile? f) && f.TryCorruptByte(offset, newValue);

    public bool TruncateFile(ulong fileIncarnation, ulong newLength) =>
        _backing.TryGetValue(fileIncarnation, out MemorySpillFile? f) && f.TryTruncate(newLength);

    protected override bool ShouldKeepBufferUnsettled(TempFileOwner owner, PendingTransferHandle pending, TransferReceipt receipt) =>
        _faults.DeferBufferSettlementOnFailedWrite && receipt.Status == TransferStatus.Failed;

    private sealed class FaultConfig
    {
        private readonly Lock _lock = new();
        public ConcurrentDictionary<ulong, MemorySpillFile>? Backing { get; set; }
        public int CreatedCount;
        public int DeletedCount;
        public int WriteCallCount;
        public long TotalBytesWritten;
        public int? FailCreateAfterCount { get; set; }
        public int? ShortWriteMaxBytes { get; set; }
        public long? FailWriteAfterTotalBytes { get; set; }
        public int? UncertainWriteAfterCount { get; set; }
        public bool DeferBufferSettlementOnFailedWrite { get; set; }
        public bool FailDelete { get; set; }

        public (IPositionedFile? File, SqlFailure? Failure) Create(ulong inc, string role)
        {
            lock (_lock)
            {
                if (FailCreateAfterCount is int cap && CreatedCount >= cap)
                {
                    return (null, SqlFailure.TempWork(SqlPhase.Open, "TempWork.InjectedCreateFailure", $"injected creation failure for '{role}'"));
                }
                CreatedCount++;
                var file = new MemorySpillFile(inc, this);
                Backing![inc] = file;
                return (file, null);
            }
        }

        public SqlFailure? Delete(TempFileOwner owner)
        {
            lock (_lock)
            {
                if (FailDelete)
                {
                    return SqlFailure.TempWork(SqlPhase.Open, "TempWork.DeleteDeferred", $"injected delete deferral on '{owner.Role}'");
                }
                Backing?.TryRemove(owner.Incarnation, out _);
                DeletedCount++;
                return null;
            }
        }

        public TransferReceipt WriteTo(MemorySpillFile file, ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation)
        {
            ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
            lock (_lock)
            {
                if (cancellation.IsCancellationRequested)
                {
                    return new TransferReceipt
                    {
                        FileIncarnation = file.Incarnation,
                        RequestId = file.NextRequestId(),
                        RequestGeneration = 1,
                        Attempted = attempted,
                        Status = TransferStatus.Cancelled,
                        ProvenPrefixBytes = 0,
                    };
                }
                WriteCallCount++;
                if (UncertainWriteAfterCount is int uw && WriteCallCount > uw)
                {
                    return new TransferReceipt
                    {
                        FileIncarnation = file.Incarnation,
                        RequestId = file.NextRequestId(),
                        RequestGeneration = 1,
                        Attempted = attempted,
                        Status = TransferStatus.Failed,
                        ProvenPrefixBytes = 0,
                        PossibleEffect = attempted,
                    };
                }
                if (FailWriteAfterTotalBytes is long maxTotal && TotalBytesWritten >= maxTotal)
                {
                    return new TransferReceipt
                    {
                        FileIncarnation = file.Incarnation,
                        RequestId = file.NextRequestId(),
                        RequestGeneration = 1,
                        Attempted = attempted,
                        Status = TransferStatus.Failed,
                        ProvenPrefixBytes = 0,
                        PossibleEffect = attempted,
                    };
                }
                int chunk = buffer.Length;
                if (ShortWriteMaxBytes is int shortMax && shortMax > 0 && chunk > shortMax)
                {
                    chunk = shortMax;
                }
                if (FailWriteAfterTotalBytes is long totalCap && TotalBytesWritten + chunk > totalCap)
                {
                    chunk = (int)Math.Max(0, totalCap - TotalBytesWritten);
                    if (chunk == 0)
                    {
                        return new TransferReceipt
                        {
                            FileIncarnation = file.Incarnation,
                            RequestId = file.NextRequestId(),
                            RequestGeneration = 1,
                            Attempted = attempted,
                            Status = TransferStatus.Failed,
                            ProvenPrefixBytes = 0,
                            PossibleEffect = attempted,
                        };
                    }
                }
                file.WriteDirect(offset, buffer.Span[..chunk]);
                TotalBytesWritten += chunk;
                return new TransferReceipt
                {
                    FileIncarnation = file.Incarnation,
                    RequestId = file.NextRequestId(),
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Complete,
                    BackendReportedCount = (ulong)chunk,
                    ProvenPrefixBytes = (ulong)chunk,
                };
            }
        }
    }

    private sealed class MemorySpillFile(ulong incarnation, FaultConfig faults) : IPositionedFile
    {
        private readonly Lock _lock = new();
        private byte[] _bytes = [];
        private ulong _reqId;
        private bool _disposed;

        public ulong Incarnation => incarnation;

        public FileIdentity Identity { get; } = new("memory-spill", $"spill-{incarnation}", "memory");

        public ulong NextRequestId() => ++_reqId;

        public byte[] Snapshot()
        {
            lock (_lock)
            {
                return [.. _bytes];
            }
        }

        public bool TryCorruptByte(ulong offset, byte newValue)
        {
            lock (_lock)
            {
                if (offset >= (ulong)_bytes.Length)
                {
                    return false;
                }
                _bytes[(int)offset] = newValue;
                return true;
            }
        }

        public bool TryTruncate(ulong newLength)
        {
            lock (_lock)
            {
                if (newLength > (ulong)_bytes.Length)
                {
                    return false;
                }
                Array.Resize(ref _bytes, (int)newLength);
                return true;
            }
        }

        public void WriteDirect(ulong offset, ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                long end = checked((long)offset + data.Length);
                if (end > _bytes.Length)
                {
                    Array.Resize(ref _bytes, (int)end);
                }
                data.CopyTo(_bytes.AsSpan((int)offset));
            }
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
            lock (_lock)
            {
                if (_disposed)
                {
                    return new TransferReceipt
                    {
                        FileIncarnation = Incarnation,
                        RequestId = NextRequestId(),
                        RequestGeneration = 1,
                        Attempted = attempted,
                        Status = TransferStatus.Failed,
                        ProvenPrefixBytes = 0,
                    };
                }
                int available = (int)Math.Clamp((long)_bytes.Length - (long)offset, 0, buffer.Length);
                if (available > 0)
                {
                    _bytes.AsSpan((int)offset, available).CopyTo(buffer.Span);
                }
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = NextRequestId(),
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = available == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                    BackendReportedCount = (ulong)available,
                    ProvenPrefixBytes = (ulong)available,
                };
            }
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            faults.WriteTo(this, offset, buffer, cancellation);

        public FileOperationResult Flush() => FileOperationResult.Ok("flush");

        public ulong GetExtent()
        {
            lock (_lock)
            {
                return (ulong)_bytes.Length;
            }
        }

        public FileOperationResult SetExtent(ulong extent)
        {
            lock (_lock)
            {
                Array.Resize(ref _bytes, checked((int)extent));
                return FileOperationResult.Ok("set-extent");
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
            }
        }
    }
}

/// <summary>
/// Lazy <see cref="ISqlTempStore"/> wrapper that defers constructing the underlying temp store (and creating any
/// temp files/directories) until a spilling operator actually registers a temporary file (W-14 C-4).
/// </summary>
public sealed class LazySqlTempStore : ISqlTempStore
{
    private readonly Lock _lock = new();
    private readonly Func<ISqlTempStore> _factory;
    private ISqlTempStore? _inner;
    private bool _disposed;

    public LazySqlTempStore(Func<ISqlTempStore> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    /// <summary>True only after an operator has actually triggered temporary file registration/materialization.</summary>
    public bool IsMaterialized
    {
        get
        {
            lock (_lock)
            {
                return _inner is not null;
            }
        }
    }

    private ISqlTempStore EnsureMaterialized()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _inner ??= _factory() ?? throw new InvalidOperationException("Lazy temp store factory returned null.");
        }
    }

    public TempFileOwner RegisterFile(string role) => EnsureMaterialized().RegisterFile(role);

    public bool TryCreateFile(TempFileOwner owner, out SqlFailure? failure) => EnsureMaterialized().TryCreateFile(owner, out failure);

    public TransferReceipt WriteAt(TempFileOwner owner, ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
        EnsureMaterialized().WriteAt(owner, offset, buffer, cancellation);

    public TransferReceipt ReadAt(TempFileOwner owner, ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
        EnsureMaterialized().ReadAt(owner, offset, buffer, cancellation);

    public FileOperationResult Flush(TempFileOwner owner) => EnsureMaterialized().Flush(owner);

    public bool TryCloseAndDelete(TempFileOwner owner, out SqlFailure? failure) =>
        EnsureMaterialized().TryCloseAndDelete(owner, out failure);

    public TempSettlementReport CancelAndSettle()
    {
        ISqlTempStore? inner;
        lock (_lock)
        {
            inner = _inner;
        }
        return inner is null
            ? new TempSettlementReport(CleanTeardown: true, TotalFiles: 0, UnresolvedFiles: 0, UnsettledBufferCount: 0, SecondaryFailures: [])
            : inner.CancelAndSettle();
    }

    public IReadOnlyList<TempFileOwner> RegisteredFiles
    {
        get
        {
            ISqlTempStore? inner;
            lock (_lock)
            {
                inner = _inner;
            }
            return inner is null ? [] : inner.RegisteredFiles;
        }
    }

    public void Dispose()
    {
        ISqlTempStore? inner;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            inner = _inner;
            _inner = null;
        }
        inner?.Dispose();
    }
}

