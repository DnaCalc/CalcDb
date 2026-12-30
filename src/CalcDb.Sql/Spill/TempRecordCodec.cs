using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Spill;

/// <summary>Portable IEEE 802.3 CRC-32 helper for temporary run headers, chunks, and payload validation.</summary>
internal static class TempCrc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data, uint seed = 0)
    {
        uint crc = ~seed;
        foreach (byte b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    public static uint Update(uint runningCrc, ReadOnlySpan<byte> data) => Compute(data, runningCrc);
}

/// <summary>How a serialized cell in <see cref="TempRecordCodec"/> stores its payload (II-11 §17, F-109).</summary>
public enum TempCellPayloadKind : ushort
{
    Inline = 0,
    NullPointer = 1,
    OwnerTableHandle = 2,
    ChunkExtent = 3,
}

/// <summary>Generation-checked execution-local handle into a <see cref="TempOwnerTable"/> (T-SQL-55).</summary>
public readonly record struct TempOwnerHandle(uint TableIncarnation, uint SlotIndex, uint Generation)
{
    public const int EncodedBytes = 12;

    public void Write(Span<byte> dest)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest, TableIncarnation);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..], SlotIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..], Generation);
    }

    public static TempOwnerHandle Read(ReadOnlySpan<byte> src) =>
        new(
            BinaryPrimitives.ReadUInt32LittleEndian(src),
            BinaryPrimitives.ReadUInt32LittleEndian(src[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(src[8..]));
}

/// <summary>Descriptor for a large value payload written to an owned chunk extent (II-11 §17, T-SQL-55).</summary>
public readonly record struct TempChunkExtent(
    ulong FileIncarnation,
    ulong Offset,
    uint ByteLength,
    int ArrayLowerBound,
    uint PayloadCrc32)
{
    public const int EncodedBytes = 28;

    public void Write(Span<byte> dest)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dest, FileIncarnation);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..], Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[16..], ByteLength);
        BinaryPrimitives.WriteInt32LittleEndian(dest[20..], ArrayLowerBound);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[24..], PayloadCrc32);
    }

    public static TempChunkExtent Read(ReadOnlySpan<byte> src) =>
        new(
            BinaryPrimitives.ReadUInt64LittleEndian(src),
            BinaryPrimitives.ReadUInt64LittleEndian(src[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(src[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(src[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(src[24..]));
}

/// <summary>Retained metadata for an unspillable / interface-valued object inside <see cref="TempOwnerTable"/>.</summary>
public readonly record struct TempOwnedObject(
    VarType VarType,
    nint NativePointer,
    object? ManagedObject,
    long ChargedBytes,
    int OwningThreadId);

/// <summary>
/// Execution-local generation-checked owner table for non-spillable and interface-valued payloads (II-11 §17, T-SQL-55).
/// Charges retained memory against <see cref="SqlExecutionBudget"/> without pretending handles make objects spillable,
/// validates table incarnation and slot generation on lookup, and runs foreign release callbacks strictly outside
/// internal locks so reentrant <see cref="TryRelease"/> calls are safe.
/// </summary>
public sealed class TempOwnerTable : IDisposable
{
    private struct SlotEntry
    {
        public uint Generation;
        public bool Active;
        public VarType VarType;
        public nint NativePointer;
        public object? ManagedObject;
        public long ChargedBytes;
        public int OwningThreadId;
        public Action<nint>? ReleaseCallback;
        public BudgetLease Lease;
    }

    private readonly Lock _lock = new();
    private readonly List<SlotEntry> _slots = [];
    private readonly Stack<uint> _freeSlots = new();
    private readonly SqlExecutionBudget? _budget;
    private bool _disposed;

    public TempOwnerTable(uint tableIncarnation, int maxEntries = 4096, SqlExecutionBudget? budget = null)
    {
        if (tableIncarnation == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tableIncarnation), "Table incarnation must be non-zero.");
        }
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "MaxEntries must be positive.");
        }
        TableIncarnation = tableIncarnation;
        MaxEntries = maxEntries;
        _budget = budget;
    }

    public uint TableIncarnation { get; }

    public int MaxEntries { get; }

    public int ActiveCount
    {
        get
        {
            lock (_lock)
            {
                return _slots.Count - _freeSlots.Count;
            }
        }
    }

    /// <summary>
    /// Register a non-spillable or interface-valued payload under this execution owner.
    /// Fails cleanly with <see cref="SqlFailureKind.ResourceLimit"/> when capacity or budget is exceeded.
    /// </summary>
    public bool TryRegister(
        VarType varType,
        nint nativePointer,
        object? managedObject,
        long chargedBytes,
        Action<nint>? releaseCallback,
        out TempOwnerHandle handle,
        out SqlFailure? failure)
    {
        handle = default;
        failure = null;
        if (chargedBytes < 0)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidOwnerCharge", "negative owner charge");
            return false;
        }

        const long SlotOverheadBytes = 64;
        long totalCharge = checked(chargedBytes + SlotOverheadBytes);
        BudgetLease lease = default;
        if (_budget is not null && !_budget.TryReserve(BudgetAccount.RowValueOwners, totalCharge, out lease))
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.OwnerTableBudget",
                $"owner table budget exhausted reserving {totalCharge} bytes for non-spillable {varType}");
            return false;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                _budget?.Release(ref lease);
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.OwnerTableDisposed", "owner table is already disposed");
                return false;
            }

            uint slotIndex;
            if (_freeSlots.Count > 0)
            {
                slotIndex = _freeSlots.Pop();
            }
            else
            {
                if (_slots.Count >= MaxEntries)
                {
                    _budget?.Release(ref lease);
                    failure = SqlFailure.ResourceExceeded(
                        SqlPhase.Open,
                        "Resource.OwnerTableCapacity",
                        $"owner table capacity ({MaxEntries}) exceeded for non-spillable {varType}");
                    return false;
                }
                slotIndex = (uint)_slots.Count;
                _slots.Add(new SlotEntry { Generation = 1 });
            }

            SlotEntry entry = _slots[(int)slotIndex];
            uint gen = entry.Generation == 0 ? 1u : entry.Generation;
            entry.Generation = gen;
            entry.Active = true;
            entry.VarType = varType;
            entry.NativePointer = nativePointer;
            entry.ManagedObject = managedObject;
            entry.ChargedBytes = totalCharge;
            entry.OwningThreadId = Environment.CurrentManagedThreadId;
            entry.ReleaseCallback = releaseCallback;
            entry.Lease = lease;
            _slots[(int)slotIndex] = entry;

            handle = new TempOwnerHandle(TableIncarnation, slotIndex, gen);
            return true;
        }
    }

    public bool TryLookup(TempOwnerHandle handle, out TempOwnedObject owned, out SqlFailure? failure)
    {
        owned = default;
        failure = null;
        if (handle.TableIncarnation != TableIncarnation)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.OwnerTableMismatch",
                $"owner handle belongs to table incarnation {handle.TableIncarnation}, expected {TableIncarnation}");
            return false;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.OwnerTableDisposed", "owner table has been disposed");
                return false;
            }
            if (handle.SlotIndex >= (uint)_slots.Count)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidOwnerSlot", $"owner slot {handle.SlotIndex} out of bounds");
                return false;
            }
            SlotEntry entry = _slots[(int)handle.SlotIndex];
            if (!entry.Active || entry.Generation != handle.Generation)
            {
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    "TempWork.StaleOwnerGeneration",
                    $"owner slot {handle.SlotIndex} generation mismatch (handle {handle.Generation}, current {entry.Generation}, active={entry.Active})");
                return false;
            }
            owned = new TempOwnedObject(entry.VarType, entry.NativePointer, entry.ManagedObject, entry.ChargedBytes, entry.OwningThreadId);
            return true;
        }
    }

    /// <summary>
    /// Deactivates the slot and advances its generation under the internal lock, then invokes any foreign release
    /// callback strictly outside the lock so reentrant calls never deadlock or observe stale ownership (T-SQL-55).
    /// </summary>
    public bool TryRelease(TempOwnerHandle handle, out SqlFailure? failure)
    {
        failure = null;
        if (handle.TableIncarnation != TableIncarnation)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.OwnerTableMismatch",
                $"owner handle belongs to table incarnation {handle.TableIncarnation}, expected {TableIncarnation}");
            return false;
        }

        Action<nint>? callback;
        nint ptr;
        BudgetLease lease;
        lock (_lock)
        {
            if (handle.SlotIndex >= (uint)_slots.Count)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidOwnerSlot", $"owner slot {handle.SlotIndex} out of bounds");
                return false;
            }
            SlotEntry entry = _slots[(int)handle.SlotIndex];
            if (!entry.Active || entry.Generation != handle.Generation)
            {
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    "TempWork.StaleOwnerGeneration",
                    $"owner slot {handle.SlotIndex} generation mismatch on release");
                return false;
            }

            callback = entry.ReleaseCallback;
            ptr = entry.NativePointer;
            lease = entry.Lease;

            entry.Active = false;
            entry.Generation = unchecked(entry.Generation + 1);
            if (entry.Generation == 0)
            {
                entry.Generation = 1;
            }
            entry.NativePointer = 0;
            entry.ManagedObject = null;
            entry.ReleaseCallback = null;
            entry.Lease = default;
            _slots[(int)handle.SlotIndex] = entry;
            _freeSlots.Push(handle.SlotIndex);
        }

        // Release budget and invoke foreign release outside _lock.
        _budget?.Release(ref lease);
        if (callback is not null && ptr != 0)
        {
            callback(ptr);
        }
        return true;
    }

    public void Dispose()
    {
        List<(Action<nint>? Callback, nint Ptr, BudgetLease Lease)> pending = [];
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            for (int i = 0; i < _slots.Count; i++)
            {
                SlotEntry entry = _slots[i];
                if (entry.Active)
                {
                    pending.Add((entry.ReleaseCallback, entry.NativePointer, entry.Lease));
                    entry.Active = false;
                    entry.Generation = unchecked(entry.Generation + 1);
                    if (entry.Generation == 0)
                    {
                        entry.Generation = 1;
                    }
                    entry.NativePointer = 0;
                    entry.ManagedObject = null;
                    entry.ReleaseCallback = null;
                    entry.Lease = default;
                    _slots[i] = entry;
                }
            }
            _freeSlots.Clear();
        }

        foreach ((Action<nint>? cb, nint ptr, BudgetLease lease) in pending)
        {
            BudgetLease l = lease;
            _budget?.Release(ref l);
            if (cb is not null && ptr != 0)
            {
                cb(ptr);
            }
        }
    }
}

/// <summary>32-byte header of a Figure F-109 temporary value-spool record.</summary>
public readonly record struct TempRecordHeader(
    uint TotalLength,
    ushort CodecVersion,
    ushort CellCount,
    long OrderToken,
    uint ProvenanceHandle,
    uint KeyDescriptorId,
    uint Flags,
    uint Reserved);

/// <summary>Lifecycle state of a published or in-progress run in <see cref="TempRunManifest"/>.</summary>
public enum TempRunState : byte
{
    Writing = 0,
    Published = 1,
    Retired = 2,
    Abandoned = 3,
}

/// <summary>Kind of temporary run stored in a run file.</summary>
public enum TempRunKind : ushort
{
    ValueSpool = 1,
    SortRun = 2,
    AggregateStateRun = 3,
    HashSpillRun = 4,
}

/// <summary>
/// Fixed 64-byte header written at offset 0 of a temporary run file once all payload bytes are proven complete
/// (II-11 §17, §18; T-SQL-54, T-SQL-57).
/// </summary>
public readonly record struct TempRunHeader(
    uint Magic,
    uint FormatVersion,
    ushort CodecVersion,
    TempRunKind RunKind,
    uint KeyDescriptorId,
    ulong ExecutionIncarnation,
    uint RunId,
    uint SchemaVersion,
    ulong RecordCount,
    ulong PayloadStartOffset,
    ulong ValidPayloadEndOffset,
    uint PayloadCrc32,
    uint HeaderCrc32)
{
    public const uint ExpectedMagic = 0x52424443u; // "CDBR"
    public const uint ExpectedFormatVersion = 1u;
    public const int HeaderBytes = 64;

    public void Write(Span<byte> dest)
    {
        if (dest.Length < HeaderBytes)
        {
            throw new ArgumentException($"Destination must be at least {HeaderBytes} bytes.", nameof(dest));
        }
        BinaryPrimitives.WriteUInt32LittleEndian(dest[0..], Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..], FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[8..], CodecVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[10..], (ushort)RunKind);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], KeyDescriptorId);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..], ExecutionIncarnation);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[24..], RunId);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[28..], SchemaVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[32..], RecordCount);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[40..], PayloadStartOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[48..], ValidPayloadEndOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[56..], PayloadCrc32);
        uint crc = TempCrc32.Compute(dest[..60]);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[60..], crc);
    }

    public static bool TryReadValidated(
        ReadOnlySpan<byte> src,
        ulong readableExtent,
        ulong expectedIncarnation,
        uint expectedKeyDescriptorId,
        uint expectedSchemaVersion,
        TempRunKind? expectedKind,
        out TempRunHeader header,
        out SqlFailure? failure)
    {
        header = default;
        failure = null;
        if (src.Length < HeaderBytes)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedRunHeader", $"run header truncated ({src.Length} < {HeaderBytes} bytes)");
            return false;
        }
        uint storedHeaderCrc = BinaryPrimitives.ReadUInt32LittleEndian(src[60..]);
        uint computedHeaderCrc = TempCrc32.Compute(src[..60]);
        if (storedHeaderCrc != computedHeaderCrc)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CorruptRunHeader", "run header CRC mismatch");
            return false;
        }
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(src[0..]);
        uint formatVersion = BinaryPrimitives.ReadUInt32LittleEndian(src[4..]);
        ushort codecVersion = BinaryPrimitives.ReadUInt16LittleEndian(src[8..]);
        var runKind = (TempRunKind)BinaryPrimitives.ReadUInt16LittleEndian(src[10..]);
        uint keyDescId = BinaryPrimitives.ReadUInt32LittleEndian(src[12..]);
        ulong execInc = BinaryPrimitives.ReadUInt64LittleEndian(src[16..]);
        uint runId = BinaryPrimitives.ReadUInt32LittleEndian(src[24..]);
        uint schemaVersion = BinaryPrimitives.ReadUInt32LittleEndian(src[28..]);
        ulong recordCount = BinaryPrimitives.ReadUInt64LittleEndian(src[32..]);
        ulong payloadStart = BinaryPrimitives.ReadUInt64LittleEndian(src[40..]);
        ulong payloadEnd = BinaryPrimitives.ReadUInt64LittleEndian(src[48..]);
        uint payloadCrc = BinaryPrimitives.ReadUInt32LittleEndian(src[56..]);

        if (magic != ExpectedMagic || formatVersion != ExpectedFormatVersion || codecVersion != TempRecordCodec.CodecVersion)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedRunVersion", $"invalid run header magic/version (0x{magic:X8}, fmt={formatVersion}, codec={codecVersion})");
            return false;
        }
        if (expectedKind is { } ek && runKind != ek)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.RunKindMismatch", $"unexpected run kind {runKind}, expected {ek}");
            return false;
        }
        if (execInc != expectedIncarnation)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.IncarnationMismatch", $"run incarnation {execInc} does not match execution {expectedIncarnation}");
            return false;
        }
        if (expectedKeyDescriptorId != 0 && keyDescId != expectedKeyDescriptorId)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.KeyDescriptorMismatch", $"run key descriptor {keyDescId} != expected {expectedKeyDescriptorId}");
            return false;
        }
        if (expectedSchemaVersion != 0 && schemaVersion != expectedSchemaVersion)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.SchemaVersionMismatch", $"run schema version {schemaVersion} != expected {expectedSchemaVersion}");
            return false;
        }
        if (payloadStart < HeaderBytes || payloadEnd < payloadStart || payloadEnd > readableExtent)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.InvalidRunExtent",
                $"run payload extent [{payloadStart}, {payloadEnd}) exceeds readable extent {readableExtent}");
            return false;
        }

        header = new TempRunHeader(
            magic,
            formatVersion,
            codecVersion,
            runKind,
            keyDescId,
            execInc,
            runId,
            schemaVersion,
            recordCount,
            payloadStart,
            payloadEnd,
            payloadCrc,
            storedHeaderCrc);
        return true;
    }
}

/// <summary>Manifest entry tracking one run file's published readable bounds and reference lifetime (II-11 §§17–18).</summary>
public sealed class TempRunManifest
{
    public TempRunManifest(
        uint runId,
        TempFileOwner fileOwner,
        TempRunKind kind,
        ulong executionIncarnation,
        uint keyDescriptorId,
        uint schemaVersion)
    {
        RunId = runId;
        FileOwner = fileOwner;
        Kind = kind;
        ExecutionIncarnation = executionIncarnation;
        KeyDescriptorId = keyDescriptorId;
        SchemaVersion = schemaVersion;
        State = TempRunState.Writing;
    }

    public uint RunId { get; }

    public TempFileOwner FileOwner { get; }

    public TempRunKind Kind { get; }

    public ulong ExecutionIncarnation { get; }

    public uint KeyDescriptorId { get; }

    public uint SchemaVersion { get; }

    public TempRunState State { get; private set; }

    public ulong RecordCount { get; private set; }

    public ulong PayloadStartOffset { get; private set; }

    public ulong ValidPayloadEndOffset { get; private set; }

    public uint PayloadCrc32 { get; private set; }

    public void Publish(ulong recordCount, ulong payloadStartOffset, ulong validPayloadEndOffset, uint payloadCrc32)
    {
        if (State != TempRunState.Writing)
        {
            throw new InvalidOperationException($"Cannot publish run {RunId} in state {State}.");
        }
        if (validPayloadEndOffset > FileOwner.ReadableExtent)
        {
            throw new InvalidOperationException(
                $"Cannot publish run {RunId} extent {validPayloadEndOffset} beyond file readable extent {FileOwner.ReadableExtent}.");
        }
        RecordCount = recordCount;
        PayloadStartOffset = payloadStartOffset;
        ValidPayloadEndOffset = validPayloadEndOffset;
        PayloadCrc32 = payloadCrc32;
        FileOwner.AddRunReference();
        State = TempRunState.Published;
    }

    public void Retire(ISqlTempStore? store)
    {
        if (State == TempRunState.Published)
        {
            State = TempRunState.Retired;
            if (FileOwner.ReleaseRunReference() == 0 && store is not null)
            {
                _ = store.TryCloseAndDelete(FileOwner, out _);
            }
        }
        else if (State == TempRunState.Writing)
        {
            State = TempRunState.Abandoned;
            if (store is not null)
            {
                _ = store.TryCloseAndDelete(FileOwner, out _);
            }
        }
    }

    public void Abandon(ISqlTempStore? store)
    {
        if (State == TempRunState.Published)
        {
            Retire(store);
            return;
        }
        State = TempRunState.Abandoned;
        if (store is not null)
        {
            _ = store.TryCloseAndDelete(FileOwner, out _);
        }
    }
}

/// <summary>
/// Context for resolving chunked large-value payloads and execution-local owner handles during
/// <see cref="TempRecordCodec"/> encode/decode.
/// </summary>
public sealed class TempCodecContext
{
    public const int DefaultMaxRecordFrameBytes = 16 * 1024 * 1024;
    public const int DefaultMaxChunkBytes = 64 * 1024 * 1024;
    private readonly Dictionary<ulong, TempFileOwner> _chunkFiles = [];

    public TempCodecContext(
        ISqlTempStore? tempStore = null,
        TempOwnerTable? ownerTable = null,
        int chunkThresholdBytes = int.MaxValue,
        int maxRecordFrameBytes = DefaultMaxRecordFrameBytes,
        int? maxChunkBytes = null)
    {
        if (maxRecordFrameBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRecordFrameBytes), "MaxRecordFrameBytes must be positive.");
        }
        int resolvedMaxChunkBytes = maxChunkBytes ?? Math.Max(DefaultMaxChunkBytes, maxRecordFrameBytes);
        if (resolvedMaxChunkBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkBytes), "MaxChunkBytes must be positive.");
        }
        TempStore = tempStore;
        OwnerTable = ownerTable;
        ChunkThresholdBytes = chunkThresholdBytes;
        MaxRecordFrameBytes = maxRecordFrameBytes;
        MaxChunkBytes = resolvedMaxChunkBytes;
    }

    public ISqlTempStore? TempStore { get; }

    public TempOwnerTable? OwnerTable { get; }

    public int ChunkThresholdBytes { get; }

    public int MaxRecordFrameBytes { get; }

    public int MaxChunkBytes { get; }

    public TempFileOwner? ChunkFileOwner { get; private set; }

    private ulong _chunkOffset;

    public bool TryWriteChunk(
        ReadOnlySpan<byte> payload,
        int arrayLowerBound,
        CancellationToken cancellation,
        out TempChunkExtent extent,
        out SqlFailure? failure)
    {
        extent = default;
        failure = null;
        if (TempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.NoTempStoreForChunk", "chunked large-value spill requires an ISqlTempStore");
            return false;
        }
        if (payload.Length > MaxChunkBytes)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.TempChunkTooLarge",
                $"chunk payload length {payload.Length} exceeds limit {MaxChunkBytes}");
            return false;
        }
        if (ChunkFileOwner is null)
        {
            TempFileOwner owner = TempStore.RegisterFile("chunk-extents");
            if (!TempStore.TryCreateFile(owner, out failure))
            {
                return false;
            }
            owner.AddRunReference();
            ChunkFileOwner = owner;
            _chunkFiles[owner.Incarnation] = owner;
            _chunkOffset = 0;
        }

        ulong offset = _chunkOffset;
        byte[] copy = payload.ToArray();
        if (!TempStoreIo.TryWriteExact(TempStore, ChunkFileOwner, offset, copy, cancellation, out failure))
        {
            return false;
        }
        _chunkOffset = checked(offset + (ulong)copy.Length);
        uint crc = TempCrc32.Compute(copy);
        extent = new TempChunkExtent(ChunkFileOwner.Incarnation, offset, checked((uint)copy.Length), arrayLowerBound, crc);
        return true;
    }

    public bool TryReadChunk(TempChunkExtent extent, out byte[] payload, out SqlFailure? failure)
    {
        payload = [];
        failure = null;
        if (TempStore is null || !_chunkFiles.TryGetValue(extent.FileIncarnation, out TempFileOwner? owner))
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.UnknownChunkFile",
                $"chunk extent references unknown file incarnation {extent.FileIncarnation}");
            return false;
        }
        ulong end;
        try
        {
            end = checked(extent.Offset + extent.ByteLength);
        }
        catch (OverflowException)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.ChunkOffsetOverflow", "chunk extent offset + length overflows");
            return false;
        }
        if (extent.ByteLength > (uint)MaxChunkBytes || end > owner.ReadableExtent)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.ChunkOutOfBounds",
                $"chunk extent [{extent.Offset}, {end}) exceeds readable extent {owner.ReadableExtent} or chunk bound {MaxChunkBytes}");
            return false;
        }
        byte[] buffer = new byte[extent.ByteLength];
        if (!TempStoreIo.TryReadExact(TempStore, owner, extent.Offset, buffer, CancellationToken.None, out failure))
        {
            return false;
        }
        uint actualCrc = TempCrc32.Compute(buffer);
        if (actualCrc != extent.PayloadCrc32)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.CorruptChunkPayload",
                $"chunk extent CRC mismatch (expected 0x{extent.PayloadCrc32:X8}, got 0x{actualCrc:X8})");
            return false;
        }
        payload = buffer;
        return true;
    }

    public void RegisterExistingChunkFile(TempFileOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (_chunkFiles.TryAdd(owner.Incarnation, owner))
        {
            owner.AddRunReference();
        }
    }

    public void ReleaseChunkFiles()
    {
        foreach (TempFileOwner owner in _chunkFiles.Values)
        {
            if (owner.ReleaseRunReference() == 0 && TempStore is not null)
            {
                _ = TempStore.TryCloseAndDelete(owner, out _);
            }
        }
        _chunkFiles.Clear();
        ChunkFileOwner = null;
    }
}

/// <summary>
/// Bounded canonical temporary-record codec implementing the exact 58-byte Figure F-109 layout (II-11 §17,
/// T-SQL-53, T-SQL-54, T-SQL-55). Writes only active canonical little-endian payloads without platform pointers or
/// inactive VARIANT padding, preserves exact BSTR byte counts (including odd lengths and embedded NULs), and
/// validates framing/counts/bounds/tags before allocating decoded arrays or cells.
/// </summary>
public static unsafe class TempRecordCodec
{
    public const int HeaderBytes = 32;
    public const int CellHeaderBytes = 8;
    public const ushort CodecVersion = 1;

    /// <summary>
    /// Encode <paramref name="cells"/> into <paramref name="destination"/> according to Figure F-109.
    /// </summary>
    public static bool TryEncode(
        ReadOnlySpan<NativeVariant> cells,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        List<byte> destination,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default) =>
        TryEncodeCore(
            cells,
            orderToken,
            provenanceHandle,
            keyDescriptorId,
            flags,
            destination,
            context?.MaxRecordFrameBytes ?? TempCodecContext.DefaultMaxRecordFrameBytes,
            out failure,
            context,
            cancellation);

    internal static bool TryEncodeCore(
        ReadOnlySpan<NativeVariant> cells,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        List<byte> destination,
        int maxFrame,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default)
    {
        failure = null;
        if (cells.Length > ushort.MaxValue)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TooManyCells", $"cell count {cells.Length} exceeds ushort.MaxValue");
            return false;
        }
        if (maxFrame < HeaderBytes)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.TempRecordFrameTooLarge",
                $"encoded temporary record minimum length {HeaderBytes} exceeds limit {maxFrame}");
            return false;
        }

        int startPos = destination.Count;
        CollectionsMarshal.SetCount(destination, startPos + HeaderBytes);
        Span<byte> hdr = CollectionsMarshal.AsSpan(destination)[startPos..];
        hdr.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..], CodecVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[6..], (ushort)cells.Length);
        BinaryPrimitives.WriteInt64LittleEndian(hdr[8..], orderToken);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..], provenanceHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[20..], keyDescriptorId);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[24..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[28..], 0u);

        List<TempOwnerHandle>? registeredHandles = null;
        bool committed = false;
        try
        {
            for (int i = 0; i < cells.Length; i++)
            {
                if (!TryEncodeCell(cells[i], destination, context, cancellation, ref registeredHandles, out failure))
                {
                    return false;
                }
                int currentFrameLen = destination.Count - startPos;
                if (currentFrameLen > maxFrame)
                {
                    failure = SqlFailure.ResourceExceeded(
                        SqlPhase.Open,
                        "Resource.TempRecordFrameTooLarge",
                        $"encoded temporary record length {currentFrameLen} exceeds limit {maxFrame}");
                    return false;
                }
            }

            uint totalLength = checked((uint)(destination.Count - startPos));
            BinaryPrimitives.WriteUInt32LittleEndian(CollectionsMarshal.AsSpan(destination)[startPos..], totalLength);
            committed = true;
            return true;
        }
        finally
        {
            if (!committed)
            {
                ReleaseRegisteredHandles(context, registeredHandles);
                CollectionsMarshal.SetCount(destination, startPos);
            }
        }
    }

    public static bool TryEncode(
        ReadOnlySpan<NativeVariant> cells,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        out byte[] recordBytes,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default)
    {
        var buffer = new List<byte>(HeaderBytes + (cells.Length * 16));
        if (!TryEncode(cells, orderToken, provenanceHandle, keyDescriptorId, flags, buffer, out failure, context, cancellation))
        {
            recordBytes = [];
            return false;
        }
        recordBytes = [.. buffer];
        return true;
    }

    /// <summary>
    /// Computes the exact encoded byte length of <paramref name="cells"/> without allocating or performing
    /// chunk/owner-table side effects (Perf-5 / H-2).
    /// </summary>
    public static bool TryMeasureEncodedLength(
        ReadOnlySpan<NativeVariant> cells,
        out int encodedBytes,
        out SqlFailure? failure,
        TempCodecContext? context = null) =>
        TryMeasureEncodedLength(cells, ReadOnlySpan<NativeVariant>.Empty, out encodedBytes, out failure, context);

    /// <summary>
    /// Computes the exact encoded byte length of two contiguous logical cell segments
    /// (<paramref name="firstCells"/> followed by <paramref name="secondCells"/>) without allocating or performing
    /// chunk/owner-table side effects (Perf-5 / H-2).
    /// </summary>
    public static bool TryMeasureEncodedLength(
        ReadOnlySpan<NativeVariant> firstCells,
        ReadOnlySpan<NativeVariant> secondCells,
        out int encodedBytes,
        out SqlFailure? failure,
        TempCodecContext? context = null)
    {
        encodedBytes = 0;
        failure = null;
        int totalCells = checked(firstCells.Length + secondCells.Length);
        if (totalCells > ushort.MaxValue)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TooManyCells", $"cell count {totalCells} exceeds ushort.MaxValue");
            return false;
        }
        int maxFrame = context?.MaxRecordFrameBytes ?? TempCodecContext.DefaultMaxRecordFrameBytes;
        if (maxFrame < HeaderBytes)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.TempRecordFrameTooLarge",
                $"encoded temporary record minimum length {HeaderBytes} exceeds limit {maxFrame}");
            return false;
        }

        long total = HeaderBytes;
        for (int i = 0; i < firstCells.Length; i++)
        {
            if (!TryMeasureCellLength(in firstCells[i], context, out int cellBytes, out failure))
            {
                return false;
            }
            total += cellBytes;
            if (total > maxFrame)
            {
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.TempRecordFrameTooLarge",
                    $"encoded temporary record length {total} exceeds limit {maxFrame}");
                return false;
            }
        }
        for (int i = 0; i < secondCells.Length; i++)
        {
            if (!TryMeasureCellLength(in secondCells[i], context, out int cellBytes, out failure))
            {
                return false;
            }
            total += cellBytes;
            if (total > maxFrame)
            {
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.TempRecordFrameTooLarge",
                    $"encoded temporary record length {total} exceeds limit {maxFrame}");
                return false;
            }
        }

        encodedBytes = (int)total;
        return true;
    }

    /// <summary>
    /// Encodes <paramref name="cells"/> directly into <paramref name="destination"/> without allocating.
    /// When <paramref name="destination"/> is too small, returns <c>false</c> with <paramref name="bufferTooSmall"/>
    /// set to <c>true</c>, <paramref name="bytesWritten"/> set to the exact required byte length, <paramref name="failure"/>
    /// set to <c>null</c>, and zero side effects on <paramref name="context"/> (Perf-5 / H-2).
    /// </summary>
    public static bool TryEncode(
        ReadOnlySpan<NativeVariant> cells,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        Span<byte> destination,
        out int bytesWritten,
        out bool bufferTooSmall,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default) =>
        TryEncode(
            cells,
            ReadOnlySpan<NativeVariant>.Empty,
            orderToken,
            provenanceHandle,
            keyDescriptorId,
            flags,
            destination,
            out bytesWritten,
            out bufferTooSmall,
            out failure,
            context,
            cancellation);

    /// <summary>
    /// Encodes two cell spans (<paramref name="firstCells"/> followed by <paramref name="secondCells"/>) directly into
    /// <paramref name="destination"/> without intermediate <see cref="NativeVariant"/> or <see cref="byte"/> array
    /// allocations. When <paramref name="destination"/> is too small, returns <c>false</c> with
    /// <paramref name="bufferTooSmall"/> set to <c>true</c>, <paramref name="bytesWritten"/> set to the exact required
    /// byte length, <paramref name="failure"/> set to <c>null</c>, and zero side effects on <paramref name="context"/>
    /// (Perf-5 / H-2).
    /// </summary>
    public static bool TryEncode(
        ReadOnlySpan<NativeVariant> firstCells,
        ReadOnlySpan<NativeVariant> secondCells,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        Span<byte> destination,
        out int bytesWritten,
        out bool bufferTooSmall,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default)
    {
        bytesWritten = 0;
        bufferTooSmall = false;
        if (!TryMeasureEncodedLength(firstCells, secondCells, out int totalBytes, out failure, context))
        {
            return false;
        }
        if (totalBytes > destination.Length)
        {
            bytesWritten = totalBytes;
            bufferTooSmall = true;
            return false;
        }
        if (!TryEncodeMeasuredIntoSpan(
            firstCells,
            secondCells,
            totalBytes,
            orderToken,
            provenanceHandle,
            keyDescriptorId,
            flags,
            destination[..totalBytes],
            out failure,
            context,
            cancellation))
        {
            return false;
        }
        bytesWritten = totalBytes;
        return true;
    }

    /// <summary>
    /// Encodes <paramref name="cells"/> directly into an <see cref="IBufferWriter{T}"/> without intermediate
    /// <see cref="byte"/> array allocation (Perf-5 / H-2).
    /// </summary>
    public static bool TryEncode(
        ReadOnlySpan<NativeVariant> cells,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        IBufferWriter<byte> destination,
        out int bytesWritten,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default) =>
        TryEncode(
            cells,
            ReadOnlySpan<NativeVariant>.Empty,
            orderToken,
            provenanceHandle,
            keyDescriptorId,
            flags,
            destination,
            out bytesWritten,
            out failure,
            context,
            cancellation);

    /// <summary>
    /// Encodes two cell spans (<paramref name="firstCells"/> followed by <paramref name="secondCells"/>) directly into
    /// an <see cref="IBufferWriter{T}"/> without intermediate array allocations (Perf-5 / H-2).
    /// </summary>
    public static bool TryEncode(
        ReadOnlySpan<NativeVariant> firstCells,
        ReadOnlySpan<NativeVariant> secondCells,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        IBufferWriter<byte> destination,
        out int bytesWritten,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        bytesWritten = 0;
        if (!TryMeasureEncodedLength(firstCells, secondCells, out int totalBytes, out failure, context))
        {
            return false;
        }
        Span<byte> target = destination.GetSpan(totalBytes);
        if (!TryEncodeMeasuredIntoSpan(
            firstCells,
            secondCells,
            totalBytes,
            orderToken,
            provenanceHandle,
            keyDescriptorId,
            flags,
            target[..totalBytes],
            out failure,
            context,
            cancellation))
        {
            return false;
        }
        destination.Advance(totalBytes);
        bytesWritten = totalBytes;
        return true;
    }

    private static bool TryMeasureCellLength(
        in NativeVariant cell,
        TempCodecContext? context,
        out int cellBytes,
        out SqlFailure? failure)
    {
        cellBytes = 0;
        failure = null;
        ushort tag = cell.Vt;
        VarType vt = (VarType)tag;

        switch (vt)
        {
            case VarType.Empty or VarType.Null:
                cellBytes = CellHeaderBytes;
                return true;

            case VarType.I1 or VarType.UI1:
                cellBytes = CellHeaderBytes + 1;
                return true;

            case VarType.I2 or VarType.UI2 or VarType.Bool:
                cellBytes = CellHeaderBytes + 2;
                return true;

            case VarType.I4 or VarType.UI4 or VarType.Error or VarType.Int or VarType.UInt or VarType.R4:
                cellBytes = CellHeaderBytes + 4;
                return true;

            case VarType.I8 or VarType.UI8 or VarType.Currency or VarType.R8 or VarType.Date:
                cellBytes = CellHeaderBytes + 8;
                return true;

            case VarType.Decimal:
            {
                DecimalValue dec = OwnedVariant.ReadDecimal(cell);
                if (dec.Scale > TargetDeclarations.WindowsX64.Decimal.MaxScale)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidDecimalScale", $"invalid Decimal scale {dec.Scale}");
                    return false;
                }
                cellBytes = CellHeaderBytes + 14;
                return true;
            }

            case VarType.Bstr:
            {
                if (cell.Pointer == 0)
                {
                    cellBytes = CellHeaderBytes;
                    return true;
                }
                int len = Bstrs.Bytes(cell.Pointer).Length;
                cellBytes = context is not null && context.TempStore is not null && len > context.ChunkThresholdBytes
                    ? CellHeaderBytes + TempChunkExtent.EncodedBytes
                    : checked(CellHeaderBytes + len);
                return true;
            }

            case VarType.Array | VarType.UI1:
            {
                if (cell.Pointer == 0)
                {
                    cellBytes = CellHeaderBytes;
                    return true;
                }
                (int Lower, int Count)[] shape = SafeArrays.Shape(cell.Pointer);
                if (shape.Length != 1 || shape[0].Count < 0)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedArrayShape", "only 1D non-negative UI1 SAFEARRAYs are supported by TempRecordCodec");
                    return false;
                }
                int count = shape[0].Count;
                cellBytes = context is not null && context.TempStore is not null && count > context.ChunkThresholdBytes
                    ? CellHeaderBytes + TempChunkExtent.EncodedBytes
                    : checked(CellHeaderBytes + 8 + count);
                return true;
            }

            case VarType.Unknown or VarType.Dispatch:
            {
                if (cell.Pointer == 0)
                {
                    cellBytes = CellHeaderBytes;
                    return true;
                }
                if (context?.OwnerTable is null)
                {
                    failure = SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.NonSpillableWithoutOwnerTable",
                        $"non-spillable {vt} value requires a TempOwnerTable");
                    return false;
                }
                cellBytes = CellHeaderBytes + TempOwnerHandle.EncodedBytes;
                return true;
            }

            default:
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedVarType", $"unsupported VARIANT tag {vt} (0x{tag:X4}) in TempRecordCodec");
                return false;
        }
    }

    private static bool TryEncodeMeasuredIntoSpan(
        ReadOnlySpan<NativeVariant> firstCells,
        ReadOnlySpan<NativeVariant> secondCells,
        int totalBytes,
        long orderToken,
        uint provenanceHandle,
        uint keyDescriptorId,
        uint flags,
        Span<byte> destination,
        out SqlFailure? failure,
        TempCodecContext? context,
        CancellationToken cancellation)
    {
        failure = null;
        int totalCells = firstCells.Length + secondCells.Length;
        Span<byte> hdr = destination[..HeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..], (uint)totalBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..], CodecVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[6..], (ushort)totalCells);
        BinaryPrimitives.WriteInt64LittleEndian(hdr[8..], orderToken);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..], provenanceHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[20..], keyDescriptorId);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[24..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[28..], 0u);

        int pos = HeaderBytes;
        List<TempOwnerHandle>? registeredHandles = null;
        bool committed = false;
        try
        {
            for (int i = 0; i < firstCells.Length; i++)
            {
                if (!TryEncodeCellToSpan(in firstCells[i], destination, ref pos, context, cancellation, ref registeredHandles, out failure))
                {
                    return false;
                }
            }
            for (int i = 0; i < secondCells.Length; i++)
            {
                if (!TryEncodeCellToSpan(in secondCells[i], destination, ref pos, context, cancellation, ref registeredHandles, out failure))
                {
                    return false;
                }
            }
            committed = true;
            return true;
        }
        finally
        {
            if (!committed)
            {
                ReleaseRegisteredHandles(context, registeredHandles);
            }
        }
    }

    private static bool TryEncodeCellToSpan(
        in NativeVariant cell,
        Span<byte> destination,
        ref int pos,
        TempCodecContext? context,
        CancellationToken cancellation,
        ref List<TempOwnerHandle>? registeredHandles,
        out SqlFailure? failure)
    {
        failure = null;
        ushort tag = cell.Vt;
        VarType vt = (VarType)tag;

        switch (vt)
        {
            case VarType.Empty or VarType.Null:
                WriteCellHeader(destination.Slice(pos, CellHeaderBytes), tag, TempCellPayloadKind.Inline, 0);
                pos += CellHeaderBytes;
                return true;

            case VarType.I1 or VarType.UI1:
            {
                Span<byte> span = destination.Slice(pos, CellHeaderBytes + 1);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 1);
                span[CellHeaderBytes] = (byte)cell.Int64;
                pos += CellHeaderBytes + 1;
                return true;
            }

            case VarType.I2 or VarType.UI2 or VarType.Bool:
            {
                Span<byte> span = destination.Slice(pos, CellHeaderBytes + 2);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 2);
                BinaryPrimitives.WriteInt16LittleEndian(span[CellHeaderBytes..], (short)cell.Int64);
                pos += CellHeaderBytes + 2;
                return true;
            }

            case VarType.I4 or VarType.UI4 or VarType.Error or VarType.Int or VarType.UInt or VarType.R4:
            {
                Span<byte> span = destination.Slice(pos, CellHeaderBytes + 4);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 4);
                BinaryPrimitives.WriteInt32LittleEndian(span[CellHeaderBytes..], (int)cell.Int64);
                pos += CellHeaderBytes + 4;
                return true;
            }

            case VarType.I8 or VarType.UI8 or VarType.Currency or VarType.R8 or VarType.Date:
            {
                Span<byte> span = destination.Slice(pos, CellHeaderBytes + 8);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 8);
                BinaryPrimitives.WriteInt64LittleEndian(span[CellHeaderBytes..], cell.Int64);
                pos += CellHeaderBytes + 8;
                return true;
            }

            case VarType.Decimal:
            {
                DecimalValue dec = OwnedVariant.ReadDecimal(cell);
                if (dec.Scale > TargetDeclarations.WindowsX64.Decimal.MaxScale)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidDecimalScale", $"invalid Decimal scale {dec.Scale}");
                    return false;
                }
                Span<byte> span = destination.Slice(pos, CellHeaderBytes + 14);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 14);
                span[CellHeaderBytes] = dec.Scale;
                span[CellHeaderBytes + 1] = dec.Negative ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteUInt32LittleEndian(span[(CellHeaderBytes + 2)..], dec.High32);
                BinaryPrimitives.WriteUInt64LittleEndian(span[(CellHeaderBytes + 6)..], dec.Low64);
                pos += CellHeaderBytes + 14;
                return true;
            }

            case VarType.Bstr:
            {
                if (cell.Pointer == 0)
                {
                    WriteCellHeader(destination.Slice(pos, CellHeaderBytes), tag, TempCellPayloadKind.NullPointer, 0);
                    pos += CellHeaderBytes;
                    return true;
                }
                ReadOnlySpan<byte> bytes = Bstrs.Bytes(cell.Pointer);
                if (context is not null && context.TempStore is not null && bytes.Length > context.ChunkThresholdBytes)
                {
                    if (!context.TryWriteChunk(bytes, arrayLowerBound: 0, cancellation, out TempChunkExtent extent, out failure))
                    {
                        return false;
                    }
                    int chunkTotal = CellHeaderBytes + TempChunkExtent.EncodedBytes;
                    Span<byte> cspan = destination.Slice(pos, chunkTotal);
                    WriteCellHeader(cspan, tag, TempCellPayloadKind.ChunkExtent, TempChunkExtent.EncodedBytes);
                    extent.Write(cspan[CellHeaderBytes..]);
                    pos += chunkTotal;
                    return true;
                }
                int total = checked(CellHeaderBytes + bytes.Length);
                Span<byte> span = destination.Slice(pos, total);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, (uint)bytes.Length);
                bytes.CopyTo(span[CellHeaderBytes..]);
                pos += total;
                return true;
            }

            case VarType.Array | VarType.UI1:
            {
                if (cell.Pointer == 0)
                {
                    WriteCellHeader(destination.Slice(pos, CellHeaderBytes), tag, TempCellPayloadKind.NullPointer, 0);
                    pos += CellHeaderBytes;
                    return true;
                }
                (int Lower, int Count)[] shape = SafeArrays.Shape(cell.Pointer);
                if (shape.Length != 1 || shape[0].Count < 0)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedArrayShape", "only 1D non-negative UI1 SAFEARRAYs are supported by TempRecordCodec");
                    return false;
                }
                (int lower, int count) = shape[0];
                ReadOnlySpan<byte> elemBytes = count == 0
                    ? default
                    : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(cell.Pointer, lower), count);

                if (context is not null && context.TempStore is not null && elemBytes.Length > context.ChunkThresholdBytes)
                {
                    if (!context.TryWriteChunk(elemBytes, lower, cancellation, out TempChunkExtent extent, out failure))
                    {
                        return false;
                    }
                    int chunkTotal = CellHeaderBytes + TempChunkExtent.EncodedBytes;
                    Span<byte> cspan = destination.Slice(pos, chunkTotal);
                    WriteCellHeader(cspan, tag, TempCellPayloadKind.ChunkExtent, TempChunkExtent.EncodedBytes);
                    extent.Write(cspan[CellHeaderBytes..]);
                    pos += chunkTotal;
                    return true;
                }

                int payloadLen = checked(8 + count);
                int total = checked(CellHeaderBytes + payloadLen);
                Span<byte> span = destination.Slice(pos, total);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, (uint)payloadLen);
                BinaryPrimitives.WriteInt32LittleEndian(span[CellHeaderBytes..], lower);
                BinaryPrimitives.WriteInt32LittleEndian(span[(CellHeaderBytes + 4)..], count);
                if (count > 0)
                {
                    elemBytes.CopyTo(span[(CellHeaderBytes + 8)..]);
                }
                pos += total;
                return true;
            }

            case VarType.Unknown or VarType.Dispatch:
            {
                if (cell.Pointer == 0)
                {
                    WriteCellHeader(destination.Slice(pos, CellHeaderBytes), tag, TempCellPayloadKind.NullPointer, 0);
                    pos += CellHeaderBytes;
                    return true;
                }
                if (context?.OwnerTable is null)
                {
                    failure = SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.NonSpillableWithoutOwnerTable",
                        $"non-spillable {vt} value requires a TempOwnerTable");
                    return false;
                }
                // I-02 / D-VALUE-1 / K-VALUE / T-SQL-55 (BUG-CRB-015): grow tracking list BEFORE retaining
                // COM reference / registering in TempOwnerTable so OOM cannot strand an active handle.
                int cellBytes = CellHeaderBytes + TempOwnerHandle.EncodedBytes;
                registeredHandles ??= [];
                registeredHandles.EnsureCapacity(registeredHandles.Count + 1);

                _ = SelectValues.AddRefUnknown(cell.Pointer);
                if (!context.OwnerTable.TryRegister(
                        vt,
                        cell.Pointer,
                        null,
                        chargedBytes: 256,
                        releaseCallback: static p => _ = SelectValues.ReleaseUnknown(p),
                        out TempOwnerHandle handle,
                        out failure))
                {
                    _ = SelectValues.ReleaseUnknown(cell.Pointer);
                    return false;
                }
                registeredHandles.Add(handle);
                Span<byte> span = destination.Slice(pos, cellBytes);
                WriteCellHeader(span, tag, TempCellPayloadKind.OwnerTableHandle, TempOwnerHandle.EncodedBytes);
                handle.Write(span[CellHeaderBytes..]);
                pos += cellBytes;
                return true;
            }

            default:
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedVarType", $"unsupported VARIANT tag {vt} (0x{tag:X4}) in TempRecordCodec");
                return false;
        }
    }

    private static Span<byte> AppendSpan(List<byte> destination, int byteCount)
    {
        int offset = destination.Count;
        CollectionsMarshal.SetCount(destination, checked(offset + byteCount));
        return CollectionsMarshal.AsSpan(destination).Slice(offset, byteCount);
    }

    private static void ReleaseRegisteredHandles(TempCodecContext? context, List<TempOwnerHandle>? handles)
    {
        if (handles is null || context?.OwnerTable is null)
        {
            return;
        }
        for (int i = handles.Count - 1; i >= 0; i--)
        {
            _ = context.OwnerTable.TryRelease(handles[i], out _);
        }
    }

    private static bool TryEncodeCell(
        in NativeVariant cell,
        List<byte> destination,
        TempCodecContext? context,
        CancellationToken cancellation,
        ref List<TempOwnerHandle>? registeredHandles,
        out SqlFailure? failure)
    {
        failure = null;
        ushort tag = cell.Vt;
        VarType vt = (VarType)tag;

        switch (vt)
        {
            case VarType.Empty or VarType.Null:
                WriteCellHeader(AppendSpan(destination, CellHeaderBytes), tag, TempCellPayloadKind.Inline, 0);
                return true;

            case VarType.I1 or VarType.UI1:
            {
                Span<byte> span = AppendSpan(destination, CellHeaderBytes + 1);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 1);
                span[CellHeaderBytes] = (byte)cell.Int64;
                return true;
            }

            case VarType.I2 or VarType.UI2 or VarType.Bool:
            {
                Span<byte> span = AppendSpan(destination, CellHeaderBytes + 2);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 2);
                BinaryPrimitives.WriteInt16LittleEndian(span[CellHeaderBytes..], (short)cell.Int64);
                return true;
            }

            case VarType.I4 or VarType.UI4 or VarType.Error or VarType.Int or VarType.UInt:
            {
                Span<byte> span = AppendSpan(destination, CellHeaderBytes + 4);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 4);
                BinaryPrimitives.WriteInt32LittleEndian(span[CellHeaderBytes..], (int)cell.Int64);
                return true;
            }

            case VarType.R4:
            {
                Span<byte> span = AppendSpan(destination, CellHeaderBytes + 4);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 4);
                BinaryPrimitives.WriteInt32LittleEndian(span[CellHeaderBytes..], (int)cell.Int64);
                return true;
            }

            case VarType.I8 or VarType.UI8 or VarType.Currency or VarType.R8 or VarType.Date:
            {
                Span<byte> span = AppendSpan(destination, CellHeaderBytes + 8);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 8);
                BinaryPrimitives.WriteInt64LittleEndian(span[CellHeaderBytes..], cell.Int64);
                return true;
            }

            case VarType.Decimal:
            {
                DecimalValue dec = OwnedVariant.ReadDecimal(cell);
                if (dec.Scale > TargetDeclarations.WindowsX64.Decimal.MaxScale)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidDecimalScale", $"invalid Decimal scale {dec.Scale}");
                    return false;
                }
                Span<byte> span = AppendSpan(destination, CellHeaderBytes + 14);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, 14);
                span[CellHeaderBytes] = dec.Scale;
                span[CellHeaderBytes + 1] = dec.Negative ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteUInt32LittleEndian(span[(CellHeaderBytes + 2)..], dec.High32);
                BinaryPrimitives.WriteUInt64LittleEndian(span[(CellHeaderBytes + 6)..], dec.Low64);
                return true;
            }

            case VarType.Bstr:
            {
                if (cell.Pointer == 0)
                {
                    WriteCellHeader(AppendSpan(destination, CellHeaderBytes), tag, TempCellPayloadKind.NullPointer, 0);
                    return true;
                }
                ReadOnlySpan<byte> bytes = Bstrs.Bytes(cell.Pointer);
                if (context is not null && context.TempStore is not null && bytes.Length > context.ChunkThresholdBytes)
                {
                    if (!context.TryWriteChunk(bytes, arrayLowerBound: 0, cancellation, out TempChunkExtent extent, out failure))
                    {
                        return false;
                    }
                    Span<byte> cspan = AppendSpan(destination, CellHeaderBytes + TempChunkExtent.EncodedBytes);
                    WriteCellHeader(cspan, tag, TempCellPayloadKind.ChunkExtent, TempChunkExtent.EncodedBytes);
                    extent.Write(cspan[CellHeaderBytes..]);
                    return true;
                }
                int total = checked(CellHeaderBytes + bytes.Length);
                Span<byte> span = AppendSpan(destination, total);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, (uint)bytes.Length);
                bytes.CopyTo(span[CellHeaderBytes..]);
                return true;
            }

            case VarType.Array | VarType.UI1:
            {
                if (cell.Pointer == 0)
                {
                    WriteCellHeader(AppendSpan(destination, CellHeaderBytes), tag, TempCellPayloadKind.NullPointer, 0);
                    return true;
                }
                (int Lower, int Count)[] shape = SafeArrays.Shape(cell.Pointer);
                if (shape.Length != 1 || shape[0].Count < 0)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedArrayShape", "only 1D non-negative UI1 SAFEARRAYs are supported by TempRecordCodec");
                    return false;
                }
                (int lower, int count) = shape[0];
                ReadOnlySpan<byte> elemBytes = count == 0
                    ? default
                    : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(cell.Pointer, lower), count);

                if (context is not null && context.TempStore is not null && elemBytes.Length > context.ChunkThresholdBytes)
                {
                    if (!context.TryWriteChunk(elemBytes, lower, cancellation, out TempChunkExtent extent, out failure))
                    {
                        return false;
                    }
                    Span<byte> cspan = AppendSpan(destination, CellHeaderBytes + TempChunkExtent.EncodedBytes);
                    WriteCellHeader(cspan, tag, TempCellPayloadKind.ChunkExtent, TempChunkExtent.EncodedBytes);
                    extent.Write(cspan[CellHeaderBytes..]);
                    return true;
                }

                int payloadLen = checked(8 + count);
                int total = checked(CellHeaderBytes + payloadLen);
                Span<byte> span = AppendSpan(destination, total);
                WriteCellHeader(span, tag, TempCellPayloadKind.Inline, (uint)payloadLen);
                BinaryPrimitives.WriteInt32LittleEndian(span[CellHeaderBytes..], lower);
                BinaryPrimitives.WriteInt32LittleEndian(span[(CellHeaderBytes + 4)..], count);
                if (count > 0)
                {
                    elemBytes.CopyTo(span[(CellHeaderBytes + 8)..]);
                }
                return true;
            }

            case VarType.Unknown or VarType.Dispatch:
            {
                if (cell.Pointer == 0)
                {
                    WriteCellHeader(AppendSpan(destination, CellHeaderBytes), tag, TempCellPayloadKind.NullPointer, 0);
                    return true;
                }
                if (context?.OwnerTable is null)
                {
                    failure = SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.NonSpillableWithoutOwnerTable",
                        $"non-spillable {vt} value requires a TempOwnerTable");
                    return false;
                }
                // I-02 / D-VALUE-1 / K-VALUE / T-SQL-55 (BUG-CRB-015): grow destination and tracking list BEFORE
                // retaining the COM reference / registering in TempOwnerTable so OOM or OverflowException cannot
                // strand an active handle or COM refcount.
                int cellBytes = CellHeaderBytes + TempOwnerHandle.EncodedBytes;
                int cellOffset = destination.Count;
                CollectionsMarshal.SetCount(destination, checked(cellOffset + cellBytes));
                registeredHandles ??= [];
                registeredHandles.EnsureCapacity(registeredHandles.Count + 1);

                _ = SelectValues.AddRefUnknown(cell.Pointer);
                if (!context.OwnerTable.TryRegister(
                        vt,
                        cell.Pointer,
                        null,
                        chargedBytes: 256,
                        releaseCallback: static p => _ = SelectValues.ReleaseUnknown(p),
                        out TempOwnerHandle handle,
                        out failure))
                {
                    _ = SelectValues.ReleaseUnknown(cell.Pointer);
                    CollectionsMarshal.SetCount(destination, cellOffset);
                    return false;
                }
                registeredHandles.Add(handle);
                Span<byte> span = CollectionsMarshal.AsSpan(destination).Slice(cellOffset, cellBytes);
                WriteCellHeader(span, tag, TempCellPayloadKind.OwnerTableHandle, TempOwnerHandle.EncodedBytes);
                handle.Write(span[CellHeaderBytes..]);
                return true;
            }

            default:
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedVarType", $"unsupported VARIANT tag {vt} (0x{tag:X4}) in TempRecordCodec");
                return false;
        }
    }

    private static void WriteCellHeader(Span<byte> span, ushort tag, TempCellPayloadKind kind, uint payloadBytes)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(span[0..], tag);
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..], (ushort)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], payloadBytes);
    }

    /// <summary>
    /// Validate header and framing bounds BEFORE allocating <paramref name="cells"/> or decoding payloads (T-SQL-54).
    /// On failure after partial cell decoding, releases only initialized owners.
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> frame,
        out TempRecordHeader header,
        out NativeVariant[] cells,
        out int bytesConsumed,
        out SqlFailure? failure,
        uint? expectedKeyDescriptorId = null,
        int? expectedCellCount = null,
        TempCodecContext? context = null)
    {
        cells = [];
        bytesConsumed = 0;
        if (!TryValidateFrame(frame, out header, out failure, expectedKeyDescriptorId, expectedCellCount, context))
        {
            return false;
        }
        if (header.CellCount == 0)
        {
            cells = [];
            bytesConsumed = (int)header.TotalLength;
            return true;
        }

        NativeVariant[] decoded = new NativeVariant[header.CellCount];
        if (!TryDecodeCellsInto(frame, in header, decoded, Span<NativeVariant>.Empty, context, out failure))
        {
            header = default;
            return false;
        }
        cells = decoded;
        bytesConsumed = (int)header.TotalLength;
        return true;
    }

    /// <summary>
    /// Validates and decodes <paramref name="frame"/> directly into caller-supplied <paramref name="destination"/>
    /// without allocating a per-row <see cref="NativeVariant"/> array (Perf-5 / H-2, T-SQL-54).
    /// On failure after partial cell decoding, releases only initialized cells written by this call.
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> frame,
        Span<NativeVariant> destination,
        out TempRecordHeader header,
        out int cellCount,
        out int bytesConsumed,
        out SqlFailure? failure,
        uint? expectedKeyDescriptorId = null,
        int? expectedCellCount = null,
        TempCodecContext? context = null)
    {
        cellCount = 0;
        bytesConsumed = 0;
        if (!TryValidateFrame(frame, out header, out failure, expectedKeyDescriptorId, expectedCellCount, context))
        {
            return false;
        }
        if (destination.Length < header.CellCount)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.DecodeDestinationTooSmall",
                $"decode destination length {destination.Length} is smaller than record cell count {header.CellCount}");
            header = default;
            return false;
        }
        if (header.CellCount > 0
            && !TryDecodeCellsInto(frame, in header, destination[..header.CellCount], Span<NativeVariant>.Empty, context, out failure))
        {
            header = default;
            return false;
        }
        cellCount = header.CellCount;
        bytesConsumed = (int)header.TotalLength;
        return true;
    }

    /// <summary>
    /// Validates and decodes <paramref name="frame"/> directly into two caller-supplied reusable
    /// <see cref="NativeVariant"/> destination spans (<paramref name="firstDestination"/> followed by
    /// <paramref name="secondDestination"/>) without allocating per-row arrays (Perf-5 / H-2, T-SQL-54).
    /// On failure after partial cell decoding, releases only initialized cells written by this call.
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> frame,
        Span<NativeVariant> firstDestination,
        Span<NativeVariant> secondDestination,
        out TempRecordHeader header,
        out int bytesConsumed,
        out SqlFailure? failure,
        uint? expectedKeyDescriptorId = null,
        TempCodecContext? context = null)
    {
        bytesConsumed = 0;
        int expectedCells = checked(firstDestination.Length + secondDestination.Length);
        if (!TryValidateFrame(frame, out header, out failure, expectedKeyDescriptorId, expectedCells, context))
        {
            return false;
        }
        if (expectedCells > 0
            && !TryDecodeCellsInto(frame, in header, firstDestination, secondDestination, context, out failure))
        {
            header = default;
            return false;
        }
        bytesConsumed = (int)header.TotalLength;
        return true;
    }

    private static bool TryValidateFrame(
        ReadOnlySpan<byte> frame,
        out TempRecordHeader header,
        out SqlFailure? failure,
        uint? expectedKeyDescriptorId,
        int? expectedCellCount,
        TempCodecContext? context)
    {
        header = default;
        failure = null;

        int maxFrame = context?.MaxRecordFrameBytes ?? TempCodecContext.DefaultMaxRecordFrameBytes;
        if (frame.Length < HeaderBytes)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedRecordHeader", $"record truncated ({frame.Length} < {HeaderBytes} bytes)");
            return false;
        }

        uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(frame[0..]);
        ushort codecVersion = BinaryPrimitives.ReadUInt16LittleEndian(frame[4..]);
        ushort cellCount = BinaryPrimitives.ReadUInt16LittleEndian(frame[6..]);
        long orderToken = BinaryPrimitives.ReadInt64LittleEndian(frame[8..]);
        uint provenanceHandle = BinaryPrimitives.ReadUInt32LittleEndian(frame[16..]);
        uint keyDescriptorId = BinaryPrimitives.ReadUInt32LittleEndian(frame[20..]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(frame[24..]);
        uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(frame[28..]);

        if (totalLength < HeaderBytes || totalLength > (uint)maxFrame)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidRecordLength", $"record length {totalLength} outside [32, {maxFrame}]");
            return false;
        }
        if ((uint)frame.Length < totalLength)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedRecordFrame", $"record frame truncated ({frame.Length} < {totalLength} bytes)");
            return false;
        }
        if (codecVersion != CodecVersion)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CodecVersionMismatch", $"unsupported codec version {codecVersion}");
            return false;
        }
        if (reserved != 0)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.NonZeroReservedHeader", $"non-zero reserved header field 0x{reserved:X8}");
            return false;
        }
        if (expectedKeyDescriptorId is { } expKey && keyDescriptorId != expKey)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.KeyDescriptorMismatch", $"record key descriptor {keyDescriptorId} != expected {expKey}");
            return false;
        }
        if (expectedCellCount is { } expCells && cellCount != expCells)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CellCountMismatch", $"record cell count {cellCount} != expected {expCells}");
            return false;
        }

        ulong minBytes;
        try
        {
            minBytes = checked((ulong)HeaderBytes + ((ulong)cellCount * CellHeaderBytes));
        }
        catch (OverflowException)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.FrameOverflow", "cell header byte sum overflow");
            return false;
        }
        if (minBytes > totalLength)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InconsistentCellCount", $"cell headers need {minBytes} bytes, exceeding record totalLength {totalLength}");
            return false;
        }

        // Pre-allocation framing scan: validate all cell offsets and payload lengths before decoding any cell.
        int scan = HeaderBytes;
        for (int i = 0; i < cellCount; i++)
        {
            if (scan + CellHeaderBytes > (int)totalLength)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedCellHeader", $"cell {i} header overflows record length {totalLength}");
                return false;
            }
            ushort cellTag = BinaryPrimitives.ReadUInt16LittleEndian(frame[scan..]);
            var payloadKind = (TempCellPayloadKind)BinaryPrimitives.ReadUInt16LittleEndian(frame[(scan + 2)..]);
            uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(frame[(scan + 4)..]);
            ulong cellEnd;
            try
            {
                cellEnd = checked((ulong)scan + CellHeaderBytes + payloadLen);
            }
            catch (OverflowException)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CellLengthOverflow", $"cell {i} payload length {payloadLen} overflows offset");
                return false;
            }
            if (cellEnd > totalLength)
            {
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    "TempWork.CellPayloadExceedsFrame",
                    $"cell {i} payload end {cellEnd} exceeds record totalLength {totalLength}");
                return false;
            }
            if (!IsCellEnvelopeValid((VarType)cellTag, payloadKind, payloadLen))
            {
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    "TempWork.InvalidCellEnvelope",
                    $"cell {i} invalid envelope (vt={(VarType)cellTag}, kind={payloadKind}, len={payloadLen})");
                return false;
            }
            scan = (int)cellEnd;
        }
        if (scan != (int)totalLength)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.FrameLengthMismatch",
                $"cells ended at {scan}, expected totalLength {totalLength}");
            return false;
        }

        header = new TempRecordHeader(totalLength, codecVersion, cellCount, orderToken, provenanceHandle, keyDescriptorId, flags, reserved);
        return true;
    }

    private static bool TryDecodeCellsInto(
        ReadOnlySpan<byte> frame,
        in TempRecordHeader header,
        Span<NativeVariant> firstDestination,
        Span<NativeVariant> secondDestination,
        TempCodecContext? context,
        out SqlFailure? failure)
    {
        failure = null;
        int cellCount = header.CellCount;
        int firstLen = firstDestination.Length;
        int initialized = 0;
        int pos = HeaderBytes;
        try
        {
            for (int i = 0; i < cellCount; i++)
            {
                ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(frame[pos..]);
                var kind = (TempCellPayloadKind)BinaryPrimitives.ReadUInt16LittleEndian(frame[(pos + 2)..]);
                uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(frame[(pos + 4)..]);
                ReadOnlySpan<byte> payload = frame.Slice(pos + CellHeaderBytes, (int)payloadLen);
                ref NativeVariant target = ref (i < firstLen ? ref firstDestination[i] : ref secondDestination[i - firstLen]);
                if (!TryDecodeCell((VarType)tag, kind, payload, context, out target, out failure))
                {
                    ReleaseInitialized(firstDestination, secondDestination, initialized);
                    return false;
                }
                initialized++;
                pos += CellHeaderBytes + (int)payloadLen;
            }
            return true;
        }
        catch (Exception ex)
        {
            ReleaseInitialized(firstDestination, secondDestination, initialized);
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.DecodeException", $"failed to decode temporary record: {ex.Message}");
            return false;
        }
    }

    private static bool IsCellEnvelopeValid(VarType vt, TempCellPayloadKind kind, uint len)
    {
        if (kind is > TempCellPayloadKind.ChunkExtent)
        {
            return false;
        }
        return (vt, kind) switch
        {
            (VarType.Empty or VarType.Null, TempCellPayloadKind.Inline) => len == 0,
            (VarType.I1 or VarType.UI1, TempCellPayloadKind.Inline) => len == 1,
            (VarType.I2 or VarType.UI2 or VarType.Bool, TempCellPayloadKind.Inline) => len == 2,
            (VarType.I4 or VarType.UI4 or VarType.Error or VarType.Int or VarType.UInt or VarType.R4, TempCellPayloadKind.Inline) => len == 4,
            (VarType.I8 or VarType.UI8 or VarType.Currency or VarType.R8 or VarType.Date, TempCellPayloadKind.Inline) => len == 8,
            (VarType.Decimal, TempCellPayloadKind.Inline) => len == 14,
            (VarType.Bstr, TempCellPayloadKind.Inline) => true,
            (VarType.Bstr, TempCellPayloadKind.NullPointer) => len == 0,
            (VarType.Bstr, TempCellPayloadKind.ChunkExtent) => len == TempChunkExtent.EncodedBytes,
            (VarType.Array | VarType.UI1, TempCellPayloadKind.Inline) => len >= 8,
            (VarType.Array | VarType.UI1, TempCellPayloadKind.NullPointer) => len == 0,
            (VarType.Array | VarType.UI1, TempCellPayloadKind.ChunkExtent) => len == TempChunkExtent.EncodedBytes,
            (VarType.Unknown or VarType.Dispatch, TempCellPayloadKind.NullPointer) => len == 0,
            (VarType.Unknown or VarType.Dispatch, TempCellPayloadKind.OwnerTableHandle) => len == TempOwnerHandle.EncodedBytes,
            _ => false,
        };
    }

    private static bool TryDecodeCell(
        VarType vt,
        TempCellPayloadKind kind,
        ReadOnlySpan<byte> payload,
        TempCodecContext? context,
        out NativeVariant value,
        out SqlFailure? failure)
    {
        value = default;
        failure = null;

        switch (vt)
        {
            case VarType.Empty:
                value = default;
                return true;
            case VarType.Null:
                value = new NativeVariant { Vt = (ushort)VarType.Null };
                return true;
            case VarType.I1:
                value = new NativeVariant { Vt = (ushort)vt, Int64 = (sbyte)payload[0] };
                return true;
            case VarType.UI1:
                value = new NativeVariant { Vt = (ushort)vt, Int64 = payload[0] };
                return true;
            case VarType.I2 or VarType.Bool:
                value = new NativeVariant { Vt = (ushort)vt, Int64 = unchecked((ushort)BinaryPrimitives.ReadInt16LittleEndian(payload)) };
                return true;
            case VarType.UI2:
                value = new NativeVariant { Vt = (ushort)vt, Int64 = BinaryPrimitives.ReadUInt16LittleEndian(payload) };
                return true;
            case VarType.I4 or VarType.UI4 or VarType.Error or VarType.Int or VarType.UInt or VarType.R4:
                value = new NativeVariant { Vt = (ushort)vt, Int64 = BinaryPrimitives.ReadUInt32LittleEndian(payload) };
                return true;
            case VarType.I8 or VarType.UI8 or VarType.Currency or VarType.R8 or VarType.Date:
                value = new NativeVariant { Vt = (ushort)vt, Int64 = BinaryPrimitives.ReadInt64LittleEndian(payload) };
                return true;
            case VarType.Decimal:
            {
                byte scale = payload[0];
                byte sign = payload[1];
                if (scale > TargetDeclarations.WindowsX64.Decimal.MaxScale || sign > 1)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CorruptDecimalPayload", $"invalid Decimal scale={scale} or sign={sign}");
                    return false;
                }
                uint hi = BinaryPrimitives.ReadUInt32LittleEndian(payload[2..]);
                ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(payload[6..]);
                value = OwnedVariant.DecimalCell(new DecimalValue(scale, sign == 1, hi, lo));
                return true;
            }
            case VarType.Bstr:
            {
                if (kind == TempCellPayloadKind.NullPointer)
                {
                    value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = 0 };
                    return true;
                }
                ReadOnlySpan<byte> bstrBytes;
                if (kind == TempCellPayloadKind.ChunkExtent)
                {
                    if (context is null)
                    {
                        failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.MissingChunkContext", "chunked BSTR requires TempCodecContext");
                        return false;
                    }
                    TempChunkExtent ext = TempChunkExtent.Read(payload);
                    if (!context.TryReadChunk(ext, out byte[] loaded, out failure))
                    {
                        return false;
                    }
                    bstrBytes = loaded;
                }
                else
                {
                    bstrBytes = payload;
                }
                using OwnedVariant bstr = OwnedVariant.FromBstrBytes(bstrBytes);
                NativeVariant cell = default;
                bstr.TransferTo(&cell);
                value = cell;
                return true;
            }
            case VarType.Array | VarType.UI1:
            {
                if (kind == TempCellPayloadKind.NullPointer)
                {
                    value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
                    return true;
                }
                int lower;
                int count;
                ReadOnlySpan<byte> data;
                if (kind == TempCellPayloadKind.ChunkExtent)
                {
                    if (context is null)
                    {
                        failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.MissingChunkContext", "chunked array requires TempCodecContext");
                        return false;
                    }
                    TempChunkExtent ext = TempChunkExtent.Read(payload);
                    if (!context.TryReadChunk(ext, out byte[] loaded, out failure))
                    {
                        return false;
                    }
                    lower = ext.ArrayLowerBound;
                    count = loaded.Length;
                    data = loaded;
                }
                else
                {
                    lower = BinaryPrimitives.ReadInt32LittleEndian(payload[0..]);
                    uint uCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
                    if (uCount > int.MaxValue || checked(8UL + uCount) != (ulong)payload.Length)
                    {
                        failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CorruptArrayPayload", $"invalid UI1 array length {uCount} in {payload.Length}-byte payload");
                        return false;
                    }
                    count = (int)uCount;
                    data = payload[8..];
                }
                nint psa = SafeArrays.Create(VarType.UI1, (lower, count));
                if (count > 0)
                {
                    data.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, lower), count));
                }
                value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = psa };
                return true;
            }
            case VarType.Unknown or VarType.Dispatch:
            {
                if (kind == TempCellPayloadKind.NullPointer)
                {
                    value = new NativeVariant { Vt = (ushort)vt, Pointer = 0 };
                    return true;
                }
                if (context?.OwnerTable is null)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.MissingOwnerTable", "OwnerTableHandle requires TempOwnerTable");
                    return false;
                }
                TempOwnerHandle handle = TempOwnerHandle.Read(payload);
                if (!context.OwnerTable.TryLookup(handle, out TempOwnedObject owned, out failure))
                {
                    return false;
                }
                if (owned.VarType != vt)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.OwnerTypeMismatch", $"owner table holds {owned.VarType}, record expected {vt}");
                    return false;
                }
                if (owned.NativePointer != 0)
                {
                    // I-02 / D-VALUE-1 / K-VALUE / T-SQL-55 (BUG-CRB-015): decoded VARIANT owns its own COM reference.
                    _ = SelectValues.AddRefUnknown(owned.NativePointer);
                }
                value = new NativeVariant { Vt = (ushort)vt, Pointer = owned.NativePointer };
                return true;
            }
            default:
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnsupportedVarType", $"unsupported VARIANT tag {vt}");
                return false;
        }
    }

    /// <summary>Estimates active resident bytes of an array of <see cref="NativeVariant"/> cells for budget accounting.</summary>
    public static long EstimateOwnedBytes(ReadOnlySpan<NativeVariant> cells)
    {
        long total = 24L * cells.Length;
        foreach (NativeVariant v in cells)
        {
            if (v.Vt == (ushort)VarType.Bstr && v.Pointer != 0)
            {
                total = checked(total + Bstrs.Bytes(v.Pointer).Length + 16L);
            }
            else if (v.Vt == (ushort)(VarType.Array | VarType.UI1) && v.Pointer != 0)
            {
                (int _, int count)[] shape = SafeArrays.Shape(v.Pointer);
                if (shape.Length == 1)
                {
                    total = checked(total + shape[0].count + 32L);
                }
            }
        }
        return total;
    }

    private static void ReleaseInitialized(Span<NativeVariant> first, Span<NativeVariant> second, int count)
    {
        int firstCount = Math.Min(count, first.Length);
        for (int i = 0; i < firstCount; i++)
        {
            SelectValues.Clear(ref first[i]);
        }
        int secondCount = count - firstCount;
        for (int i = 0; i < secondCount; i++)
        {
            SelectValues.Clear(ref second[i]);
        }
    }
}
