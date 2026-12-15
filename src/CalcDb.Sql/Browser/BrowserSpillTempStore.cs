using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Sql.Browser;

/// <summary>
/// Bounded browser relational spill store implementing <see cref="ISqlTempStore"/> over
/// <see cref="BrowserSpillBackingPool"/> (<c>W-08/browser-query-write</c>, <c>W-06/relational-spill</c>,
/// <c>II-14 §§4, 10</c>, <c>R-WASM-1 WASM-SPILL, WASM-MEMORY</c>, <c>T-PLAT-06/16</c>).
/// Serves pre-prepared direct spill backing first and grows dynamically via the storage broker up to the pool's
/// declared ceiling; never falls back to unbounded RAM or uncommitted main-database spill, and deterministically
/// reclaims 100% of acquired spill backings on close, cancellation, or broker loss.
/// </summary>
public sealed class BrowserSpillTempStore : PositionedFileSqlTempStore, IDisposable
{
    private readonly Lock _gate = new();
    private readonly BrowserSpillBackingPool _pool;
    private readonly BrowserLifecycleSupervisor? _supervisor;
    private readonly bool _returnPreparedToPool;
    private readonly Dictionary<ulong, IPositionedFile> _acquiredByIncarnation = [];
    private int _backingsAcquiredCount;
    private int _backingsReleasedCount;
    private long _totalSpillBytesWritten;
    private long _totalSpillBytesRead;

    public BrowserSpillTempStore(
        BrowserSpillBackingPool pool,
        BrowserLifecycleSupervisor? supervisor = null,
        bool returnPreparedToPool = true)
        : this(pool, supervisor, returnPreparedToPool, new StateHolder())
    {
    }

    private sealed class StateHolder
    {
        public BrowserSpillTempStore? Owner;
    }

    private BrowserSpillTempStore(
        BrowserSpillBackingPool pool,
        BrowserLifecycleSupervisor? supervisor,
        bool returnPreparedToPool,
        StateHolder holder)
        : base(
            createBackend: (incarnation, role) => holder.Owner!.AcquireSpillFile(incarnation, role),
            deleteBackend: (owner, file) => holder.Owner!.ReleaseSpillFile(owner, file))
    {
        ArgumentNullException.ThrowIfNull(pool);
        _pool = pool;
        _supervisor = supervisor;
        _returnPreparedToPool = returnPreparedToPool;
        holder.Owner = this;
    }

    public BrowserSpillBackingPool Pool => _pool;

    public int BackingsAcquiredCount => Volatile.Read(ref _backingsAcquiredCount);

    public int BackingsReleasedCount => Volatile.Read(ref _backingsReleasedCount);

    public int ActiveBackingsCount
    {
        get
        {
            lock (_gate)
            {
                return _acquiredByIncarnation.Count;
            }
        }
    }

    public long TotalSpillBytesWritten => Volatile.Read(ref _totalSpillBytesWritten);

    public long TotalSpillBytesRead => Volatile.Read(ref _totalSpillBytesRead);

    public override bool TryCreateFile(TempFileOwner owner, out SqlFailure? failure)
    {
        if (_supervisor is { IsSessionFailed: true })
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "BrowserSpill.BrokerSessionFailed",
                _supervisor.FailureRecord?.Detail ?? "Storage broker cohort failed before temporary spill file creation (WASM-BROKER-LOSS).");
            owner.SetState(TempFileState.CreationFailed);
            owner.RecordError(failure);
            return false;
        }

        return base.TryCreateFile(owner, out failure);
    }

    public override TransferReceipt WriteAt(TempFileOwner owner, ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        if (_supervisor is { IsSessionFailed: true })
        {
            ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
            return new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = 0,
                RequestGeneration = 0,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                ProvenPrefixBytes = 0,
                PossibleEffect = attempted,
                NativeError = BrowserReceiptTranslator.CauseSessionRevoked,
            };
        }

        TransferReceipt receipt = base.WriteAt(owner, offset, buffer, cancellation);
        if (receipt.ProvenPrefixBytes > 0)
        {
            Interlocked.Add(ref _totalSpillBytesWritten, (long)receipt.ProvenPrefixBytes);
        }
        return receipt;
    }

    public override TransferReceipt ReadAt(TempFileOwner owner, ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
    {
        if (_supervisor is { IsSessionFailed: true })
        {
            ByteRange attempted = new(offset, checked(offset + (ulong)buffer.Length));
            return new TransferReceipt
            {
                FileIncarnation = owner.Incarnation,
                RequestId = 0,
                RequestGeneration = 0,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                ProvenPrefixBytes = 0,
                NativeError = BrowserReceiptTranslator.CauseSessionRevoked,
            };
        }

        TransferReceipt receipt = base.ReadAt(owner, offset, buffer, cancellation);
        if (receipt.ProvenPrefixBytes > 0)
        {
            Interlocked.Add(ref _totalSpillBytesRead, (long)receipt.ProvenPrefixBytes);
        }
        return receipt;
    }

    public override bool TryCloseAndDelete(TempFileOwner owner, out SqlFailure? failure)
    {
        bool closed = base.TryCloseAndDelete(owner, out failure);
        if (closed && !owner.HasUnsettledBuffers)
        {
            EnsureReleasedByIncarnation(owner.Incarnation);
        }
        return closed;
    }

    public new void Dispose()
    {
        try
        {
            base.Dispose();
        }
        finally
        {
            ReleaseAllTrackedBackings();
        }
    }

    void IDisposable.Dispose() => Dispose();

    private (IPositionedFile? File, SqlFailure? Failure) AcquireSpillFile(ulong incarnation, string role)
    {
        if (_supervisor is { IsSessionFailed: true })
        {
            return (null, SqlFailure.TempWork(
                SqlPhase.Open,
                "BrowserSpill.BrokerSessionFailed",
                _supervisor.FailureRecord?.Detail ?? "Storage broker cohort failed during spill backing acquisition (WASM-BROKER-LOSS)."));
        }

        BrowserSpillBackingResult acquired = _pool.AcquireBacking();
        if (!acquired.Succeeded || acquired.BackingFile is null)
        {
            string code = acquired.RefusalReason ?? "BrowserSpill.PoolLimitExhausted";
            if (code.StartsWith("NotModelled.", StringComparison.Ordinal))
            {
                return (null, SqlFailure.Open(SqlPhase.Open, code, acquired.Detail));
            }
            return (null, SqlFailure.ResourceExceeded(SqlPhase.Open, code, $"{role}: {acquired.Detail}"));
        }

        lock (_gate)
        {
            _acquiredByIncarnation[incarnation] = acquired.BackingFile;
        }
        Interlocked.Increment(ref _backingsAcquiredCount);

        // Wrap so base PositionedFileSqlTempStore.TryCloseAndDelete's file.Dispose() delegates reclamation cleanly
        // back to BrowserSpillBackingPool instead of prematurely disposing a reusable prepared backing!
        return (new PooledSpillFileAdapter(this, incarnation, acquired.BackingFile), null);
    }

    private SqlFailure? ReleaseSpillFile(TempFileOwner owner, IPositionedFile file)
    {
        _ = file;
        EnsureReleasedByIncarnation(owner.Incarnation);
        return null;
    }

    private void EnsureReleasedByIncarnation(ulong incarnation)
    {
        IPositionedFile? backing;
        lock (_gate)
        {
            if (!_acquiredByIncarnation.Remove(incarnation, out backing))
            {
                return;
            }
        }

        if (_pool.ReleaseBacking(backing, _returnPreparedToPool))
        {
            Interlocked.Increment(ref _backingsReleasedCount);
        }
    }

    private void ReleaseAllTrackedBackings()
    {
        IPositionedFile[] remaining;
        lock (_gate)
        {
            remaining = [.. _acquiredByIncarnation.Values];
            _acquiredByIncarnation.Clear();
        }

        foreach (IPositionedFile backing in remaining)
        {
            if (_pool.ReleaseBacking(backing, _returnPreparedToPool))
            {
                Interlocked.Increment(ref _backingsReleasedCount);
            }
        }
    }

    private sealed class PooledSpillFileAdapter(
        BrowserSpillTempStore owner,
        ulong incarnation,
        IPositionedFile inner) : IPositionedFile
    {
        public ulong Incarnation => inner.Incarnation;
        public FileIdentity Identity => inner.Identity;
        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);
        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            inner.WriteAt(offset, buffer, cancellation);
        public FileOperationResult Flush() => inner.Flush();
        public ulong GetExtent() => inner.GetExtent();
        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);
        public void Dispose() => owner.EnsureReleasedByIncarnation(incarnation);
    }
}
