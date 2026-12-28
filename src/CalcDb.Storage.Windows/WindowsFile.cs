using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.Versioning;

namespace CalcDb.Storage.Windows;

/// <summary>
/// How a file session is admitted (II-03 §2.1, II-09; R-LOCK-1/2 decide whether these candidates admit the native
/// callers). The handle is held for the session and is not inheritable.
/// </summary>
public enum Admission
{
    /// <summary>Exclusion: read and write access, share flags zero.</summary>
    Exclusive,

    /// <summary>Single-writer lease with read sharing (II-09 §3, gp86): RW access with FILE_SHARE_READ, denying all external writers and FILE_SHARE_READ-only readers while permitting read-only observers declaring R|W share.</summary>
    SingleWriterShareRead,

    /// <summary>Reader-only sharing: read access, FILE_SHARE_READ alone, which denies a writer while it is held.</summary>
    ReaderOnly,

    /// <summary>Read/write with read and write sharing: only for later shared-writing work and byte-range lock tests.</summary>
    SharedReadWrite,

    /// <summary>Shared read-only (R-LOCK-1 EX-OPEN, R-LOCK-2 RO-PAIR/RO-ACTUAL): read access with FILE_SHARE_READ | FILE_SHARE_WRITE, admitting concurrent readers and shared writers while denying exclusive opens.</summary>
    SharedReadOnly,
}

/// <summary>The outcome of a byte-range lock request (T-LOCK-13, EX-RANGE).</summary>
public enum LockOutcome
{
    Granted,
    Denied,
    Cancelled,
    Failed,
}

/// <summary>A byte-range lock request's settled result; a grant is held until <see cref="WindowsFile.Unlock"/>.</summary>
public sealed record LockReceipt(LockOutcome Outcome, ulong Offset, ulong Length, bool Exclusive, int? NativeError)
{
    /// <summary>The grant arrived although cancellation had been requested (it is held, like any grant).</summary>
    public bool GrantedAfterCancellation { get; init; }
}

/// <summary>
/// The blocking Windows positioned adapter (W-03/positioned-native, II-03 §2.4). The handle is overlapped and never
/// associated with a completion port; each transfer owns a pooled request slot (OVERLAPPED and event, with a
/// generation) for exactly its lifetime and returns only after terminal settlement. Cancellation calls CancelIoEx and
/// still waits: success can win. Close stops admission, waits for outstanding requests, then ends the handle's lease.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WindowsFile : IPositionedFile
{
    private static long s_incarnations;
    private static long s_requests;

    private readonly SafeFileHandle _handle;
    private readonly ConcurrentBag<RequestSlot> _slots = [];
    // A plain monitor: Close waits on it (Monitor.Wait) until outstanding requests settle.
    private readonly object _admission = new();
    private int _outstanding;
    private bool _closing;

    private WindowsFile(SafeFileHandle handle, string path, Admission admission)
    {
        _handle = handle;
        Path = path;
        Admission = admission;
        Incarnation = (ulong)Interlocked.Increment(ref s_incarnations);
        Identity = ReadIdentity(handle);
    }

    public string Path { get; }

    public Admission Admission { get; }

    public ulong Incarnation { get; }

    public FileIdentity Identity { get; }

    /// <summary>Open an existing file with the admission's access and share flags; a sharing conflict is a typed failure.</summary>
    public static OpenResult Open(string path, Admission admission) => OpenCore(path, admission, Kernel32.OpenExisting);

    /// <summary>Wrap an already-opened <c>FILE_FLAG_OVERLAPPED</c> handle (unassociated with any IOCP) for tests.</summary>
    internal static WindowsFile FromOverlappedHandle(SafeFileHandle handle, string path, Admission admission)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.IsInvalid)
        {
            throw new ArgumentException("An overlapped handle must be valid.", nameof(handle));
        }
        return new WindowsFile(handle, path, admission);
    }

    /// <summary>Open an overlapped Win32 handle directly via <c>CreateFileW</c> for tests (unassociated with any IOCP).</summary>
    internal static SafeFileHandle CreateOverlappedHandleForTest(string path)
    {
        SafeFileHandle handle = Kernel32.CreateFile(
            path,
            Kernel32.GenericRead | Kernel32.GenericWrite,
            0,
            0,
            Kernel32.OpenExisting,
            Kernel32.FileAttributeNormal | Kernel32.FileFlagOverlapped,
            0);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"CreateFileW on '{path}' failed with Win32 error {err}.");
        }
        return handle;
    }

    /// <summary>Test hook invoked on the submitting thread immediately after <c>ERROR_IO_PENDING</c> before waiting.</summary>
    internal Action<ulong>? OnIoPending { get; set; }

    /// <summary>Test-only override for <c>CreateEventW</c> in <see cref="RequestSlot"/> (BUG-CRB-025).</summary>
    internal Func<nint>? CreateEventForTest { get; set; }

    /// <summary>Test-only override for <c>UnlockFileEx</c> submission to test <c>ERROR_IO_PENDING</c> settlement (BUG-CRB-052).</summary>
    internal Func<SafeFileHandle, ulong, nint, (bool Ok, int Error)>? UnlockFileExForTest { get; set; }

    /// <summary>Test-only override for <c>GetOverlappedResult</c> in <see cref="Unlock"/> (BUG-CRB-052).</summary>
    internal Func<SafeFileHandle, nint, (bool Ok, int Error)>? UnlockGetOverlappedResultForTest { get; set; }

    internal int OutstandingCount
    {
        get
        {
            lock (_admission)
            {
                return _outstanding;
            }
        }
    }

    internal bool IsClosing
    {
        get
        {
            lock (_admission)
            {
                return _closing;
            }
        }
    }

    private const uint FileAttributeTemporary = 0x0000_0100u;
    private const uint FileFlagDeleteOnClose = 0x0400_0000u;

    /// <summary>Open the file, creating it empty when it does not exist (a lock file, W-10/native-readers-only).</summary>
    public static OpenResult OpenOrCreate(string path, Admission admission) => OpenCore(path, admission, Kernel32.OpenAlways);

    /// <summary>Create (or truncate) a file for tests and new-database work, under the admission's share flags.</summary>
    public static OpenResult Create(string path, Admission admission) => OpenCore(path, admission, Kernel32.CreateAlways);

    /// <summary>Create an ephemeral temporary workspace file (A-04 §6.2 N10: <c>FILE_ATTRIBUTE_TEMPORARY</c> + optional <c>FILE_FLAG_DELETE_ON_CLOSE</c>).</summary>
    public static OpenResult CreateTemporary(string path, Admission admission = Admission.Exclusive, bool deleteOnClose = true) =>
        OpenCore(path, admission, Kernel32.CreateAlways, deleteOnClose ? (FileAttributeTemporary | FileFlagDeleteOnClose) : FileAttributeTemporary);

    /// <summary>Atomically create a fresh file (CREATE_NEW), failing with <see cref="OpenResult.AlreadyExists"/> when the destination exists.</summary>
    public static OpenResult CreateFresh(string path, Admission admission) => OpenCore(path, admission, Kernel32.CreateNew);

    private static OpenResult OpenCore(string path, Admission admission, uint disposition, uint extraFlags = 0)
    {
        (uint access, uint share) = admission switch
        {
            Admission.Exclusive => (Kernel32.GenericRead | Kernel32.GenericWrite, 0u),
            Admission.SingleWriterShareRead => (Kernel32.GenericRead | Kernel32.GenericWrite, Kernel32.FileShareRead),
            Admission.ReaderOnly => (Kernel32.GenericRead, Kernel32.FileShareRead),
            Admission.SharedReadOnly => (Kernel32.GenericRead, Kernel32.FileShareRead | Kernel32.FileShareWrite),
            _ => (Kernel32.GenericRead | Kernel32.GenericWrite, Kernel32.FileShareRead | Kernel32.FileShareWrite),
        };
        uint flags = (extraFlags == 0 ? Kernel32.FileAttributeNormal : extraFlags) | Kernel32.FileFlagOverlapped;
        SafeFileHandle handle = Kernel32.CreateFile(path, access, share, 0, disposition, flags, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return new OpenResult(null, error, error == Kernel32.ErrorSharingViolation);
        }
        return new OpenResult(new WindowsFile(handle, path, admission), null, false);
    }

    private static FileIdentity ReadIdentity(SafeFileHandle handle)
    {
        Kernel32.FileIdInfo id;
        if (Kernel32.GetFileInformationByHandleEx(handle, Kernel32.FileIdInfoClass, &id, (uint)sizeof(Kernel32.FileIdInfo)))
        {
            string fileId = Convert.ToHexStringLower(new ReadOnlySpan<byte>(id.FileId, 16));
            return new FileIdentity(id.VolumeSerialNumber.ToString("x16", CultureInfo.InvariantCulture), fileId, "FileIdInfo (128-bit)");
        }
        Kernel32.ByHandleFileInformation info;
        if (Kernel32.GetFileInformationByHandle(handle, &info))
        {
            ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            return new FileIdentity(info.VolumeSerialNumber.ToString("x8", CultureInfo.InvariantCulture), index.ToString("x16", CultureInfo.InvariantCulture), "file index (64-bit)")
            {
                Limitation = "FileIdInfo unavailable; a 64-bit index is not unique on every filesystem.",
            };
        }
        return new FileIdentity("", "", "unavailable") { Limitation = $"No identity from the handle (error {Marshal.GetLastPInvokeError()})." };
    }

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) => Transfer(offset, buffer, write: false, cancellation);

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
        Transfer(offset, buffer, write: true, cancellation);

    private TransferReceipt Transfer(ulong offset, ReadOnlyMemory<byte> buffer, bool write, CancellationToken cancellation)
    {
        var attempted = new ByteRange(offset, checked(offset + (ulong)buffer.Length));
        ulong requestId = (ulong)Interlocked.Increment(ref s_requests);
        if (!Admit())
        {
            return Receipt(requestId, 0, attempted, TransferStatus.Failed, null, 0, null, error: Kernel32.ErrorInvalidHandle /* closing */);
        }
        RequestSlot? slot = null;
        try
        {
            slot = _slots.TryTake(out RequestSlot? idle) ? idle : new RequestSlot(CreateEventForTest);
            ulong generation = slot.Begin(offset);
            using MemoryHandle pinned = buffer.Pin();
            bool ok = write
                ? Kernel32.WriteFile(_handle, (byte*)pinned.Pointer, (uint)buffer.Length, 0, slot.Overlapped)
                : Kernel32.ReadFile(_handle, (byte*)pinned.Pointer, (uint)buffer.Length, 0, slot.Overlapped);
            int error = ok ? 0 : Marshal.GetLastPInvokeError();
            uint count = 0;
            bool pending = ok || error == Kernel32.ErrorIoPending;
            bool settled = !pending;
            if (pending)
            {
                CancellationTokenRegistration reg = default;
                try
                {
                    if (!ok && error == Kernel32.ErrorIoPending)
                    {
                        OnIoPending?.Invoke(requestId);
                    }
                    // Pending or immediate: either way the same request settles through GetOverlappedResult. The
                    // registration is disposed before the slot is reused, so a late cancel cannot hit another request.
                    if (cancellation.CanBeCanceled)
                    {
                        reg = cancellation.Register(() => Kernel32.CancelIoEx(_handle, slot.Overlapped));
                    }
                    ok = Kernel32.GetOverlappedResult(_handle, slot.Overlapped, out count, wait: true);
                    error = ok ? 0 : Marshal.GetLastPInvokeError();
                    settled = true;
                }
                finally
                {
                    reg.Dispose();
                    if (!settled)
                    {
                        // Never unpin the buffer or return the Overlapped slot while a kernel IRP may still be in flight.
                        Kernel32.CancelIoEx(_handle, slot.Overlapped);
                        Kernel32.GetOverlappedResult(_handle, slot.Overlapped, out _, wait: true);
                    }
                }
            }
            return Classify(requestId, generation, attempted, write, ok, error, count);
        }
        finally
        {
            if (slot is not null)
            {
                _slots.Add(slot);
            }
            Settle();
        }
    }

    private TransferReceipt Classify(ulong requestId, ulong generation, ByteRange attempted, bool write, bool ok, int error, uint count)
    {
        if (ok)
        {
            return Receipt(requestId, generation, attempted, TransferStatus.Complete, count, count, null, null);
        }
        if (!write && error == Kernel32.ErrorHandleEof)
        {
            return Receipt(requestId, generation, attempted, TransferStatus.EndOfFile, count, count, null, error);
        }
        TransferStatus status = error == Kernel32.ErrorOperationAborted ? TransferStatus.Cancelled : TransferStatus.Failed;
        // A failed or cancelled read proves the bytes it reported; a failed write proves nothing and may have changed
        // any byte of the attempted range (II-03 §2.2: no "no effect" claim from a zero count).
        return write
            ? Receipt(requestId, generation, attempted, status, count, 0, attempted, error)
            : Receipt(requestId, generation, attempted, status, count, count, null, error);
    }

    private TransferReceipt Receipt(ulong requestId, ulong generation, ByteRange attempted, TransferStatus status, ulong? reported, ulong proven, ByteRange? effect, int? error) => new()
    {
        FileIncarnation = Incarnation,
        RequestId = requestId,
        RequestGeneration = generation,
        Attempted = attempted,
        Status = status,
        BackendReportedCount = reported,
        ProvenPrefixBytes = proven,
        PossibleEffect = effect,
        NativeError = error,
    };

    public FileOperationResult Flush()
    {
        if (!Admit())
        {
            return new FileOperationResult(false, Kernel32.ErrorInvalidHandle, "FlushFileBuffers");
        }
        try
        {
            return Kernel32.FlushFileBuffers(_handle)
                ? FileOperationResult.Ok("FlushFileBuffers")
                : new FileOperationResult(false, Marshal.GetLastPInvokeError(), "FlushFileBuffers");
        }
        finally
        {
            Settle();
        }
    }

    private static readonly long s_maxFileTimeUtc = DateTime.MaxValue.ToFileTimeUtc();

    /// <summary>
    /// Query both file extent and last-write UTC timestamp in one handle-based <c>GetFileInformationByHandle</c> call
    /// without NTFS path resolution (W-01/perf Wave 15). Returns <see langword="true"/> only when the handle query
    /// succeeded; <paramref name="lastWriteUtc"/> is <see langword="default"/> if the filesystem returned an unavailable
    /// or out-of-range FILETIME so callers can fall back explicitly (Astra Minor 6).
    /// </summary>
    public bool TryGetExtentAndLastWriteUtc(out ulong extentBytes, out DateTime lastWriteUtc)
    {
        extentBytes = 0;
        lastWriteUtc = default;
        if (!Admit())
        {
            return false;
        }
        try
        {
            Kernel32.ByHandleFileInformation info;
            if (!Kernel32.GetFileInformationByHandle(_handle, &info))
            {
                return false;
            }
            extentBytes = ((ulong)info.FileSizeHigh << 32) | info.FileSizeLow;
            if (info.LastWriteTime > 0 && info.LastWriteTime <= s_maxFileTimeUtc)
            {
                lastWriteUtc = DateTime.FromFileTimeUtc(info.LastWriteTime);
            }
            return true;
        }
        finally
        {
            Settle();
        }
    }

    public ulong GetExtent()
    {
        if (!Admit())
        {
            throw new IOException($"GetFileSizeEx failed ({Kernel32.ErrorInvalidHandle}): the file handle is closing or disposed.");
        }
        try
        {
            return Kernel32.GetFileSizeEx(_handle, out long size)
                ? (ulong)size
                : throw new IOException($"GetFileSizeEx failed ({Marshal.GetLastPInvokeError()}).");
        }
        finally
        {
            Settle();
        }
    }

    /// <summary>Set the end of file through FileEndOfFileInfo (II-03 §2.4); new bytes are undefined until initialized.</summary>
    public FileOperationResult SetExtent(ulong extent)
    {
        if (!Admit())
        {
            return new FileOperationResult(false, Kernel32.ErrorInvalidHandle, "SetFileInformationByHandle(FileEndOfFileInfo)");
        }
        try
        {
            long value = checked((long)extent);
            return Kernel32.SetFileInformationByHandle(_handle, Kernel32.FileEndOfFileInfoClass, &value, sizeof(long))
                ? FileOperationResult.Ok("SetFileInformationByHandle(FileEndOfFileInfo)")
                : new FileOperationResult(false, Marshal.GetLastPInvokeError(), "SetFileInformationByHandle(FileEndOfFileInfo)");
        }
        finally
        {
            Settle();
        }
    }

    /// <summary>
    /// Request a byte-range lock (T-LOCK-13). The request is registered (its slot owned) before submission; it settles
    /// before returning. A grant that arrives after cancellation was asked is still a grant and is held.
    /// </summary>
    public LockReceipt Lock(ulong offset, ulong length, bool exclusive, bool failImmediately, CancellationToken cancellation = default)
    {
        if (!Admit())
        {
            return new LockReceipt(LockOutcome.Failed, offset, length, exclusive, Kernel32.ErrorInvalidHandle);
        }
        RequestSlot? slot = null;
        try
        {
            slot = _slots.TryTake(out RequestSlot? idle) ? idle : new RequestSlot(CreateEventForTest);
            slot.Begin(offset);
            uint flags = (exclusive ? Kernel32.LockfileExclusiveLock : 0) | (failImmediately ? Kernel32.LockfileFailImmediately : 0);
            bool ok = Kernel32.LockFileEx(_handle, flags, 0, (uint)length, (uint)(length >> 32), slot.Overlapped);
            int error = ok ? 0 : Marshal.GetLastPInvokeError();
            bool cancelAsked = false;
            bool pending = ok || error == Kernel32.ErrorIoPending;
            bool settled = !pending;
            if (pending)
            {
                CancellationTokenRegistration reg = default;
                try
                {
                    if (cancellation.CanBeCanceled)
                    {
                        reg = cancellation.Register(() =>
                        {
                            Volatile.Write(ref cancelAsked, true);
                            Kernel32.CancelIoEx(_handle, slot.Overlapped);
                        });
                    }
                    ok = Kernel32.GetOverlappedResult(_handle, slot.Overlapped, out _, wait: true);
                    error = ok ? 0 : Marshal.GetLastPInvokeError();
                    settled = true;
                }
                finally
                {
                    reg.Dispose();
                    if (!settled)
                    {
                        Kernel32.CancelIoEx(_handle, slot.Overlapped);
                        if (Kernel32.GetOverlappedResult(_handle, slot.Overlapped, out _, wait: true))
                        {
                            // A cancelled lock that still succeeded before CancelIoEx took effect would leak without a receipt.
                            slot.Begin(offset);
                            _ = UnlockOverlapped(slot, length, out _);
                        }
                    }
                }
            }
            if (ok)
            {
                return new LockReceipt(LockOutcome.Granted, offset, length, exclusive, null) { GrantedAfterCancellation = Volatile.Read(ref cancelAsked) };
            }
            LockOutcome outcome = error switch
            {
                Kernel32.ErrorLockViolation => LockOutcome.Denied,
                Kernel32.ErrorOperationAborted => LockOutcome.Cancelled,
                _ => LockOutcome.Failed,
            };
            return new LockReceipt(outcome, offset, length, exclusive, error);
        }
        finally
        {
            if (slot is not null)
            {
                _slots.Add(slot);
            }
            Settle();
        }
    }

    /// <summary>Release exactly the range a grant covered.</summary>
    public bool Unlock(LockReceipt grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.Outcome != LockOutcome.Granted)
        {
            throw new InvalidOperationException("Only a granted range is released.");
        }
        if (!Admit())
        {
            Marshal.SetLastPInvokeError(Kernel32.ErrorInvalidHandle);
            return false;
        }
        RequestSlot? slot = null;
        bool ok = false;
        int error = 0;
        try
        {
            slot = _slots.TryTake(out RequestSlot? idle) ? idle : new RequestSlot(CreateEventForTest);
            slot.Begin(grant.Offset);
            ok = UnlockOverlapped(slot, grant.Length, out error);
        }
        finally
        {
            if (slot is not null)
            {
                _slots.Add(slot);
            }
            Settle();
        }
        if (!ok)
        {
            Marshal.SetLastPInvokeError(error);
        }
        return ok;
    }

    private bool UnlockOverlapped(RequestSlot slot, ulong length, out int error)
    {
        bool ok;
        if (UnlockFileExForTest is { } testUnlock)
        {
            (ok, error) = testUnlock(_handle, length, (nint)slot.Overlapped);
        }
        else
        {
            ok = Kernel32.UnlockFileEx(_handle, 0, (uint)length, (uint)(length >> 32), slot.Overlapped);
            error = ok ? 0 : Marshal.GetLastPInvokeError();
        }

        // On an overlapped handle, UnlockFileEx may settle asynchronously via ERROR_IO_PENDING; wait for settlement
        // via GetOverlappedResult before recycling the OVERLAPPED slot (II-03 §2.4, T-LOCK-13, BUG-CRB-052).
        if (!ok && error == Kernel32.ErrorIoPending)
        {
            if (UnlockGetOverlappedResultForTest is { } testWait)
            {
                (ok, error) = testWait(_handle, (nint)slot.Overlapped);
            }
            else
            {
                ok = Kernel32.GetOverlappedResult(_handle, slot.Overlapped, out _, wait: true);
                error = ok ? 0 : Marshal.GetLastPInvokeError();
            }
        }

        return ok;
    }

    private bool Admit()
    {
        lock (_admission)
        {
            if (_closing)
            {
                return false;
            }
            _outstanding++;
            return true;
        }
    }

    private void Settle()
    {
        lock (_admission)
        {
            _outstanding--;
            if (_outstanding == 0)
            {
                Monitor.PulseAll(_admission);
            }
        }
    }

    /// <summary>Stop admitting requests, wait for every outstanding one to settle, then close the handle and free the slots.</summary>
    public void Dispose()
    {
        lock (_admission)
        {
            _closing = true;
            while (_outstanding > 0)
            {
                Monitor.Wait(_admission);
            }
        }
        _handle.Dispose();
        while (_slots.TryTake(out RequestSlot? slot))
        {
            slot.Dispose();
        }
    }

    /// <summary>One reusable request: an OVERLAPPED in native memory with its own manual-reset event and a generation.</summary>
    private sealed class RequestSlot : IDisposable
    {
        public RequestSlot(Func<nint>? createEvent = null)
        {
            Overlapped = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
            nint ev = createEvent is not null
                ? createEvent()
                : Kernel32.CreateEvent(0, manualReset: true, initialState: false, 0);
            if (ev == 0)
            {
                int error = Marshal.GetLastPInvokeError();
                NativeMemory.Free(Overlapped);
                throw new Win32Exception(error);
            }
            Event = ev;
        }

        public NativeOverlapped* Overlapped { get; }

        public nint Event { get; }

        public ulong Generation { get; private set; }

        public ulong Begin(ulong offset)
        {
            Generation++;
            *Overlapped = default;
            Overlapped->OffsetLow = (int)(uint)offset;
            Overlapped->OffsetHigh = (int)(uint)(offset >> 32);
            Overlapped->EventHandle = Event;
            _ = Kernel32.ResetEvent(Event);
            return Generation;
        }

        public void Dispose()
        {
            _ = Kernel32.CloseHandle(Event);
            NativeMemory.Free(Overlapped);
        }
    }
}

/// <summary>An opened file, or the native error (with sharing conflicts and existing-file refusals named, T-LOCK-01/67).</summary>
[SupportedOSPlatform("windows")]
public sealed record OpenResult(WindowsFile? File, int? NativeError, bool SharingViolation)
{
    public bool Succeeded => File is not null;

    public bool AlreadyExists => NativeError is Kernel32.ErrorFileExists or Kernel32.ErrorAlreadyExists;

    public bool PathNotFound => NativeError == Kernel32.ErrorPathNotFound;
}