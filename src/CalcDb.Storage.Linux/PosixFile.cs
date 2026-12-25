using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Storage.Linux;

/// <summary>
/// How a Linux file session is admitted (II-03 §§2.1, 2.5, II-09), mirroring the 5-mode Windows share-mode matrix
/// via advisory Linux Open File Description (<c>F_OFD_SETLK</c>/<c>F_OFD_GETLK</c>) locks on a dedicated sentinel region.
/// Advisory locks enforce admission among cooperating OFD-aware callers; unlike Windows share modes, they cannot block
/// an arbitrary non-participating process (II-03 §2.5).
/// </summary>
public enum PosixAdmission
{
    /// <summary>Exclusion: RW descriptor; conflicts with every other admission mode.</summary>
    Exclusive,

    /// <summary>Single-writer lease with read sharing: RW descriptor; denies all other writers and <see cref="ReaderOnly"/> while admitting <see cref="SharedReadOnly"/>.</summary>
    SingleWriterShareRead,

    /// <summary>Reader-only sharing: RO descriptor; admits <see cref="ReaderOnly"/> and <see cref="SharedReadOnly"/>, denies all writers.</summary>
    ReaderOnly,

    /// <summary>Shared read/write: RW descriptor; admits <see cref="SharedReadWrite"/> and <see cref="SharedReadOnly"/>, denies exclusive, single-writer, and <see cref="ReaderOnly"/>.</summary>
    SharedReadWrite,

    /// <summary>Shared read-only: RO descriptor; admits every mode except <see cref="Exclusive"/>.</summary>
    SharedReadOnly,
}

/// <summary>An opened Linux file, or the native <c>errno</c> with sharing-conflict and existing-file classifications.</summary>
public sealed record PosixOpenResult(PosixFile? File, int? NativeError, bool SharingViolation, bool AlreadyExists)
{
    public bool Succeeded => File is not null;

    public bool PathNotFound => NativeError is LinuxErrno.Enoent or LinuxErrno.Enotdir;
}

/// <summary>The outcome of a Linux OFD byte-range lock request (II-03 §2.4, K-LOCK).</summary>
public enum PosixLockOutcome
{
    Granted,
    Denied,
    Cancelled,
    Failed,
}

/// <summary>A settled byte-range lock receipt; a granted range is held on this open file description until <see cref="PosixFile.Unlock"/> or <see cref="PosixFile.Dispose"/>.</summary>
public sealed record PosixLockReceipt(PosixLockOutcome Outcome, ulong Offset, ulong Length, bool Exclusive, int? NativeError)
{
    /// <summary>The grant arrived although cancellation had been requested (the lock is held, like any grant).</summary>
    public bool GrantedAfterCancellation { get; init; }
}

/// <summary>
/// The blocking Linux positioned native storage adapter (W-03/positioned-native, II-03 §§2.4-2.5, K-IO, K-LOCK).
/// Uses <c>pread</c>/<c>pwrite</c> without <c>O_APPEND</c>, explicit <c>fsync</c> and <c>ftruncate</c>, <c>fstat</c>
/// device/inode identity, request admission with close-drain settlement, and Linux Open File Description
/// (<c>F_OFD_*</c>) locks for both 5-mode session admission and explicit byte-range locks.
/// </summary>
public sealed unsafe class PosixFile : IPositionedFile
{
    /// <summary>
    /// High signed 64-bit <c>off_t</c> sentinel region reserved exclusively for <see cref="PosixAdmission"/> OFD locks,
    /// completely disjoint from database payload bytes and Access <c>.laccdb</c> lock offsets (<c>0x1000_0000</c>/<c>0x4000_0000</c>).
    /// Layout (4 bytes):
    /// <list type="bullet">
    ///   <item><c>+0</c> (<see cref="ExclusiveGateOffset"/>): <c>Exclusive</c> holds <c>F_WRLCK</c>; all other 4 modes hold <c>F_RDLCK</c>.</item>
    ///   <item><c>+1</c> (<see cref="SingleWriterGateOffset"/>): <c>SingleWriterShareRead</c> holds <c>F_WRLCK</c>; <c>ReaderOnly</c> and <c>SharedReadWrite</c> hold <c>F_RDLCK</c>; <c>SharedReadOnly</c> leaves unlocked.</item>
    ///   <item><c>+2</c> (<see cref="ReaderOnlyPresentOffset"/>): <c>ReaderOnly</c> holds <c>F_RDLCK</c>; <c>SharedReadWrite</c> probes via <c>F_OFD_GETLK(F_WRLCK)</c> before and after acquiring <c>+3</c>.</item>
    ///   <item><c>+3</c> (<see cref="SharedWriterPresentOffset"/>): <c>SharedReadWrite</c> holds <c>F_RDLCK</c>; <c>ReaderOnly</c> probes via <c>F_OFD_GETLK(F_WRLCK)</c> before and after acquiring <c>+2</c>.</item>
    /// </list>
    /// Every <c>O_RDONLY</c> mode (<see cref="PosixAdmission.ReaderOnly"/>, <see cref="PosixAdmission.SharedReadOnly"/>)
    /// requests only <c>F_RDLCK</c> (and <c>F_OFD_GETLK</c>), never <c>F_WRLCK</c>, avoiding <c>EBADF</c>.
    /// </summary>
    internal const long SentinelBase = 0x7FFF_FFFF_0000_0000L;
    internal const long ExclusiveGateOffset = SentinelBase + 0;
    internal const long SingleWriterGateOffset = SentinelBase + 1;
    internal const long ReaderOnlyPresentOffset = SentinelBase + 2;
    internal const long SharedWriterPresentOffset = SentinelBase + 3;
    internal const long SentinelLength = 4;

    private static long s_incarnations;
    private static long s_requests;

    private readonly SafePosixFd? _handle;
    private readonly int _fd;
    private readonly object _admission = new();
    private long _generations;
    private int _outstanding;
    private bool _closing;
    private bool _closed;

    private PosixFile(SafePosixFd? handle, int fd, string path, PosixAdmission admission, FileIdentity identity)
    {
        _handle = handle;
        _fd = fd;
        Path = path;
        Admission = admission;
        Incarnation = (ulong)Interlocked.Increment(ref s_incarnations);
        Identity = identity;
    }

    public string Path { get; }

    public PosixAdmission Admission { get; }

    public ulong Incarnation { get; }

    public FileIdentity Identity { get; }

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

    internal delegate (nint Result, int Error) PreadDelegate(int fd, Span<byte> destination, long offset);
    internal delegate (nint Result, int Error) PwriteDelegate(int fd, ReadOnlySpan<byte> source, long offset);
    internal delegate (int Result, int Error) FsyncDelegate(int fd);
    internal delegate (int Result, int Error) FtruncateDelegate(int fd, long length);
    internal delegate (int Result, LinuxStatInfo Stat, int Error) FstatDelegate(int fd);
    internal delegate (int Result, int Error) FcntlDelegate(int fd, int cmd, ref LinuxFlock flock);

    /// <summary>Test-only override for <c>pread</c> to verify EINTR, short reads, EOF, and EIO deterministically on any OS.</summary>
    internal PreadDelegate? PreadForTest { get; set; }

    /// <summary>Test-only override for <c>pwrite</c> to verify EINTR, short writes, EIO, and PossibleEffect deterministically on any OS.</summary>
    internal PwriteDelegate? PwriteForTest { get; set; }

    /// <summary>Test-only override for <c>fsync</c>.</summary>
    internal FsyncDelegate? FsyncForTest { get; set; }

    /// <summary>Test-only override for <c>ftruncate</c>.</summary>
    internal FtruncateDelegate? FtruncateForTest { get; set; }

    /// <summary>Test-only override for <c>fstat</c>.</summary>
    internal FstatDelegate? FstatForTest { get; set; }

    /// <summary>Test-only override for <c>fcntl</c>.</summary>
    internal FcntlDelegate? FcntlForTest { get; set; }

    /// <summary>Construct a synthetic <see cref="PosixFile"/> backed only by internal test hooks (portable across OSes).</summary>
    internal static PosixFile CreateForTest(string path, PosixAdmission admission, FileIdentity? identity = null) =>
        new(
            handle: null,
            fd: -1,
            path,
            admission,
            identity ?? new FileIdentity("0000000000000001", "0000000000000002", "posix-dev-ino"));

    internal static int CreateHardLinkForTest(string existingPath, string newPath)
    {
        EnsureSupportedLinuxHost();
        if (OperatingSystem.IsLinux())
        {
            return LinuxLibc.Link(existingPath, newPath) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        return LinuxErrno.Enosys;
    }

    /// <summary>Open an existing file under <paramref name="admission"/>.</summary>
    public static PosixOpenResult Open(string path, PosixAdmission admission) =>
        OpenCore(path, admission, create: false, exclusiveCreate: false, truncateAfterLock: false);

    /// <summary>Open an existing file or create it empty when absent, under <paramref name="admission"/>.</summary>
    public static PosixOpenResult OpenOrCreate(string path, PosixAdmission admission) =>
        OpenCore(path, admission, create: true, exclusiveCreate: false, truncateAfterLock: false);

    /// <summary>
    /// Create or truncate a file under <paramref name="admission"/>.
    /// Never passes <c>O_TRUNC</c> to <c>open(2)</c>: acquires the OFD admission lock first and calls
    /// <c>ftruncate(fd, 0)</c> only after admission succeeds, so a conflicting open never truncates a live file.
    /// </summary>
    public static PosixOpenResult Create(string path, PosixAdmission admission) =>
        OpenCore(path, admission, create: true, exclusiveCreate: false, truncateAfterLock: true);

    /// <summary>Atomically create a new file (<c>O_CREAT | O_EXCL</c>), returning <see cref="PosixOpenResult.AlreadyExists"/> when the path already exists.</summary>
    public static PosixOpenResult CreateFresh(string path, PosixAdmission admission) =>
        OpenCore(path, admission, create: true, exclusiveCreate: true, truncateAfterLock: false);

    private static PosixOpenResult OpenCore(
        string path,
        PosixAdmission admission,
        bool create,
        bool exclusiveCreate,
        bool truncateAfterLock)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Contains('\0'))
        {
            return new PosixOpenResult(null, LinuxErrno.Einval, SharingViolation: false, AlreadyExists: false);
        }

        if (truncateAfterLock && admission is PosixAdmission.ReaderOnly or PosixAdmission.SharedReadOnly)
        {
            return new PosixOpenResult(null, LinuxErrno.Einval, SharingViolation: false, AlreadyExists: false);
        }

        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("PosixFile native libc operations require Linux.");
        }
        EnsureSupportedLinuxArchitecture();

        int access = admission switch
        {
            PosixAdmission.Exclusive or PosixAdmission.SingleWriterShareRead or PosixAdmission.SharedReadWrite => LinuxAbi.ORdwr,
            PosixAdmission.ReaderOnly or PosixAdmission.SharedReadOnly => LinuxAbi.ORdonly,
            _ => throw new ArgumentOutOfRangeException(nameof(admission), admission, "Unknown PosixAdmission value."),
        };

        // Never set O_APPEND (II-03 §2.5) and never set O_TRUNC before holding the OFD admission lock.
        int flags = access | LinuxAbi.OCloexec;
        if (create)
        {
            flags |= LinuxAbi.OCreat;
        }
        if (exclusiveCreate)
        {
            flags |= LinuxAbi.OExcl;
        }

        uint mode = create ? LinuxAbi.DefaultFileMode : 0u;
        int rawFd;
        while (true)
        {
            rawFd = LinuxLibc.Open(path, flags, mode);
            if (rawFd >= 0)
            {
                break;
            }
            int openErr = Marshal.GetLastPInvokeError();
            if (openErr == LinuxErrno.Eintr)
            {
                continue;
            }
            return new PosixOpenResult(
                null,
                openErr,
                SharingViolation: false,
                AlreadyExists: openErr == LinuxErrno.Eexist);
        }

        SafePosixFd? handle = new(rawFd);
        try
        {
            if (!AcquireAdmission(rawFd, admission, out int lockErr, out bool sharingViolation))
            {
                return new PosixOpenResult(null, lockErr, sharingViolation, AlreadyExists: false);
            }

            if (truncateAfterLock)
            {
                while (LinuxLibc.Ftruncate(rawFd, 0) < 0)
                {
                    int truncErr = Marshal.GetLastPInvokeError();
                    if (truncErr == LinuxErrno.Eintr)
                    {
                        continue;
                    }
                    return new PosixOpenResult(null, truncErr, SharingViolation: false, AlreadyExists: false);
                }
            }

            if (LinuxLibc.ReadStat(rawFd, out LinuxStatInfo stat, out int statErr) < 0)
            {
                return new PosixOpenResult(null, statErr, SharingViolation: false, AlreadyExists: false);
            }

            var identity = new FileIdentity(
                stat.Device.ToString("x16", CultureInfo.InvariantCulture),
                stat.Inode.ToString("x16", CultureInfo.InvariantCulture),
                "posix-dev-ino");

            SafePosixFd owned = handle;
            handle = null;
            return new PosixOpenResult(new PosixFile(owned, rawFd, path, admission, identity), null, SharingViolation: false, AlreadyExists: false);
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static bool AcquireAdmission(int fd, PosixAdmission admission, out int error, out bool sharingViolation)
    {
        error = 0;
        sharingViolation = false;

        switch (admission)
        {
            case PosixAdmission.Exclusive:
                return TrySetAdmissionLock(fd, LinuxAbi.FWrlck, ExclusiveGateOffset, SentinelLength, out error, out sharingViolation);

            case PosixAdmission.SingleWriterShareRead:
                return TrySetAdmissionLock(fd, LinuxAbi.FRdlck, ExclusiveGateOffset, 1, out error, out sharingViolation)
                    && TrySetAdmissionLock(fd, LinuxAbi.FWrlck, SingleWriterGateOffset, 1, out error, out sharingViolation);

            case PosixAdmission.ReaderOnly:
                // Fast-reject against an already-open SharedReadWrite before touching +2, then acquire [+0, +3)
                // and re-probe +3 (Dekker ordering guarantees mutual exclusion against simultaneous SharedReadWrite opens).
                if (!TryVerifyNoConflict(fd, SharedWriterPresentOffset, 1, out error, out sharingViolation))
                {
                    return false;
                }
                if (!TrySetAdmissionLock(fd, LinuxAbi.FRdlck, ExclusiveGateOffset, 3, out error, out sharingViolation))
                {
                    return false;
                }
                return TryVerifyNoConflict(fd, SharedWriterPresentOffset, 1, out error, out sharingViolation);

            case PosixAdmission.SharedReadWrite:
                // Fast-reject against an already-open ReaderOnly before touching +3, then acquire [+0, +2) and +3,
                // and re-probe +2 (Dekker ordering guarantees mutual exclusion against simultaneous ReaderOnly opens).
                if (!TryVerifyNoConflict(fd, ReaderOnlyPresentOffset, 1, out error, out sharingViolation))
                {
                    return false;
                }
                if (!TrySetAdmissionLock(fd, LinuxAbi.FRdlck, ExclusiveGateOffset, 2, out error, out sharingViolation))
                {
                    return false;
                }
                if (!TrySetAdmissionLock(fd, LinuxAbi.FRdlck, SharedWriterPresentOffset, 1, out error, out sharingViolation))
                {
                    return false;
                }
                return TryVerifyNoConflict(fd, ReaderOnlyPresentOffset, 1, out error, out sharingViolation);

            case PosixAdmission.SharedReadOnly:
                return TrySetAdmissionLock(fd, LinuxAbi.FRdlck, ExclusiveGateOffset, 1, out error, out sharingViolation);

            default:
                error = LinuxErrno.Einval;
                return false;
        }
    }

    private static bool TrySetAdmissionLock(int fd, short lockType, long offset, long length, out int error, out bool sharingViolation)
    {
        var fl = new LinuxFlock
        {
            Type = lockType,
            Whence = LinuxAbi.SeekSet,
            Start = offset,
            Length = length,
            Pid = 0,
        };

        while (true)
        {
            if (OperatingSystem.IsLinux())
            {
                if (LinuxLibc.FcntlFlock(fd, LinuxAbi.FOfdSetlk, &fl) == 0)
                {
                    error = 0;
                    sharingViolation = false;
                    return true;
                }
                int err = Marshal.GetLastPInvokeError();
                if (err == LinuxErrno.Eintr)
                {
                    continue;
                }
                error = err;
                sharingViolation = err is LinuxErrno.Eagain or LinuxErrno.Eacces;
                return false;
            }
            error = LinuxErrno.Enosys;
            sharingViolation = false;
            return false;
        }
    }

    private static bool TryVerifyNoConflict(int fd, long offset, long length, out int error, out bool sharingViolation)
    {
        var fl = new LinuxFlock
        {
            Type = LinuxAbi.FWrlck,
            Whence = LinuxAbi.SeekSet,
            Start = offset,
            Length = length,
            Pid = 0,
        };

        while (true)
        {
            if (OperatingSystem.IsLinux())
            {
                if (LinuxLibc.FcntlFlock(fd, LinuxAbi.FOfdGetlk, &fl) == 0)
                {
                    if (fl.Type != LinuxAbi.FUnlck)
                    {
                        error = LinuxErrno.Eagain;
                        sharingViolation = true;
                        return false;
                    }
                    error = 0;
                    sharingViolation = false;
                    return true;
                }
                int err = Marshal.GetLastPInvokeError();
                if (err == LinuxErrno.Eintr)
                {
                    continue;
                }
                error = err;
                sharingViolation = false;
                return false;
            }
            error = LinuxErrno.Enosys;
            sharingViolation = false;
            return false;
        }
    }

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
        Transfer(offset, buffer, write: false, cancellation);

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
        Transfer(offset, buffer, write: true, cancellation);

    private TransferReceipt Transfer(ulong offset, ReadOnlyMemory<byte> buffer, bool write, CancellationToken cancellation)
    {
        var attempted = new ByteRange(offset, checked(offset + (ulong)buffer.Length));
        ulong requestId = (ulong)Interlocked.Increment(ref s_requests);

        if (!Admit())
        {
            return Receipt(requestId, 0, attempted, TransferStatus.Failed, null, 0, null, LinuxErrno.Ebadf);
        }

        try
        {
            ulong generation = (ulong)Interlocked.Increment(ref _generations);

            if (offset > (ulong)long.MaxValue || (ulong)buffer.Length > (ulong)long.MaxValue - offset)
            {
                return Receipt(requestId, generation, attempted, TransferStatus.Failed, null, 0, null, LinuxErrno.Einval);
            }

            if (cancellation.IsCancellationRequested)
            {
                return Receipt(requestId, generation, attempted, TransferStatus.Cancelled, null, 0, null, null);
            }

            if (buffer.Length == 0)
            {
                return Receipt(requestId, generation, attempted, TransferStatus.Complete, 0, 0, null, null);
            }

            using MemoryHandle pinned = buffer.Pin();
            byte* ptr = (byte*)pinned.Pointer;
            nuint count = (nuint)buffer.Length;
            long signedOffset = (long)offset;

            while (true)
            {
                (nint result, int err) = write
                    ? InvokePwrite(ptr, count, signedOffset)
                    : InvokePread(ptr, count, signedOffset);

                if (result < 0 && err == LinuxErrno.Eintr)
                {
                    if (cancellation.IsCancellationRequested)
                    {
                        return ClassifyTransfer(requestId, generation, attempted, write, result, err, cancelledDuringSyscall: true);
                    }
                    continue;
                }

                return ClassifyTransfer(requestId, generation, attempted, write, result, err, cancelledDuringSyscall: false);
            }
        }
        finally
        {
            Settle();
        }
    }

    private (nint Result, int Error) InvokePread(byte* ptr, nuint count, long offset)
    {
        if (PreadForTest is { } testPread)
        {
            return testPread(_fd, new Span<byte>(ptr, checked((int)count)), offset);
        }
        EnsureSupportedLinuxHost();
        if (OperatingSystem.IsLinux())
        {
            nint n = LinuxLibc.Pread(_fd, ptr, count, offset);
            return n < 0 ? (n, Marshal.GetLastPInvokeError()) : (n, 0);
        }
        return (-1, LinuxErrno.Enosys);
    }

    private (nint Result, int Error) InvokePwrite(byte* ptr, nuint count, long offset)
    {
        if (PwriteForTest is { } testPwrite)
        {
            return testPwrite(_fd, new ReadOnlySpan<byte>(ptr, checked((int)count)), offset);
        }
        EnsureSupportedLinuxHost();
        if (OperatingSystem.IsLinux())
        {
            nint n = LinuxLibc.Pwrite(_fd, ptr, count, offset);
            return n < 0 ? (n, Marshal.GetLastPInvokeError()) : (n, 0);
        }
        return (-1, LinuxErrno.Enosys);
    }

    /// <summary>
    /// Classify a settled <c>pread</c>/<c>pwrite</c> outcome into the shared <see cref="TransferReceipt"/> shape
    /// (II-03 §§2.2, 2.5): matches <c>WindowsFile.Classify</c> so <see cref="FilePageSource"/>, <see cref="PageReads"/>,
    /// and <see cref="NativeProgramExecutor"/> behave identically on Linux and Windows.
    /// </summary>
    internal TransferReceipt ClassifyTransfer(
        ulong requestId,
        ulong generation,
        ByteRange attempted,
        bool write,
        nint result,
        int error,
        bool cancelledDuringSyscall)
    {
        if (result > 0)
        {
            ulong transferred = (ulong)result;
            return Receipt(requestId, generation, attempted, TransferStatus.Complete, transferred, transferred, null, null);
        }

        if (result == 0)
        {
            if (!write)
            {
                // POSIX pread returning 0 on count > 0 means end-of-file (errno is not set).
                return Receipt(requestId, generation, attempted, TransferStatus.EndOfFile, 0, 0, null, null);
            }
            // POSIX pwrite returning 0 on count > 0 made no progress and cannot prove no side effect.
            return Receipt(requestId, generation, attempted, TransferStatus.Failed, 0, 0, attempted, null);
        }

        TransferStatus status = cancelledDuringSyscall ? TransferStatus.Cancelled : TransferStatus.Failed;
        // A failed or interrupted write proves nothing and may have changed any byte of the attempted range (II-03 §2.2).
        return write
            ? Receipt(requestId, generation, attempted, status, 0, 0, attempted, error)
            : Receipt(requestId, generation, attempted, status, 0, 0, null, error);
    }

    private TransferReceipt Receipt(
        ulong requestId,
        ulong generation,
        ByteRange attempted,
        TransferStatus status,
        ulong? reported,
        ulong proven,
        ByteRange? effect,
        int? error) => new()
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
            return new FileOperationResult(false, LinuxErrno.Ebadf, "fsync");
        }
        try
        {
            while (true)
            {
                (int rc, int err) = InvokeFsync();
                if (rc == 0)
                {
                    return FileOperationResult.Ok("fsync");
                }
                if (err == LinuxErrno.Eintr)
                {
                    continue;
                }
                return new FileOperationResult(false, err, "fsync");
            }
        }
        finally
        {
            Settle();
        }
    }

    private (int Result, int Error) InvokeFsync()
    {
        if (FsyncForTest is { } testFsync)
        {
            return testFsync(_fd);
        }
        EnsureSupportedLinuxHost();
        if (OperatingSystem.IsLinux())
        {
            int rc = LinuxLibc.Fsync(_fd);
            return rc < 0 ? (rc, Marshal.GetLastPInvokeError()) : (0, 0);
        }
        return (-1, LinuxErrno.Enosys);
    }

    public ulong GetExtent()
    {
        if (!Admit())
        {
            throw new IOException($"fstat failed ({LinuxErrno.Ebadf}): the file descriptor is closing or disposed.");
        }
        try
        {
            (int rc, LinuxStatInfo stat, int err) = InvokeFstat();
            if (rc < 0)
            {
                throw new IOException($"fstat failed ({err}).");
            }
            if (stat.Size < 0)
            {
                throw new IOException($"fstat reported a negative file size ({stat.Size}).");
            }
            return (ulong)stat.Size;
        }
        finally
        {
            Settle();
        }
    }

    private (int Result, LinuxStatInfo Stat, int Error) InvokeFstat()
    {
        if (FstatForTest is { } testFstat)
        {
            return testFstat(_fd);
        }
        EnsureSupportedLinuxHost();
        if (OperatingSystem.IsLinux())
        {
            int rc = LinuxLibc.ReadStat(_fd, out LinuxStatInfo stat, out int err);
            return (rc, stat, err);
        }
        return (-1, default, LinuxErrno.Enosys);
    }

    public FileOperationResult SetExtent(ulong extent)
    {
        if (!Admit())
        {
            return new FileOperationResult(false, LinuxErrno.Ebadf, "ftruncate");
        }
        try
        {
            if (extent > (ulong)long.MaxValue)
            {
                return new FileOperationResult(false, LinuxErrno.Einval, "ftruncate");
            }
            long signedExtent = (long)extent;
            while (true)
            {
                (int rc, int err) = InvokeFtruncate(signedExtent);
                if (rc == 0)
                {
                    return FileOperationResult.Ok("ftruncate");
                }
                if (err == LinuxErrno.Eintr)
                {
                    continue;
                }
                return new FileOperationResult(false, err, "ftruncate");
            }
        }
        finally
        {
            Settle();
        }
    }

    private (int Result, int Error) InvokeFtruncate(long length)
    {
        if (FtruncateForTest is { } testFtruncate)
        {
            return testFtruncate(_fd, length);
        }
        EnsureSupportedLinuxHost();
        if (OperatingSystem.IsLinux())
        {
            int rc = LinuxLibc.Ftruncate(_fd, length);
            return rc < 0 ? (rc, Marshal.GetLastPInvokeError()) : (0, 0);
        }
        return (-1, LinuxErrno.Enosys);
    }

    /// <summary>
    /// Request a Linux OFD byte-range lock (<c>F_OFD_SETLK</c> when <paramref name="wait"/> is false,
    /// <c>F_OFD_SETLKW</c> when <paramref name="wait"/> is true and uncancellable, or cancellable retry over
    /// <c>F_OFD_SETLK</c> when <paramref name="wait"/> is true with a cancellable token).
    /// Refuses zero-length ranges (which mean "to infinity" in POSIX <c>fcntl</c>) and any range overlapping the
    /// reserved <see cref="SentinelBase"/> admission region.
    /// </summary>
    public PosixLockReceipt TryLock(
        ulong offset,
        ulong length,
        bool exclusive,
        bool wait = false,
        CancellationToken cancellation = default)
    {
        if (!Admit())
        {
            return new PosixLockReceipt(PosixLockOutcome.Failed, offset, length, exclusive, LinuxErrno.Ebadf);
        }

        try
        {
            if (!IsValidUserLockRange(offset, length))
            {
                return new PosixLockReceipt(PosixLockOutcome.Failed, offset, length, exclusive, LinuxErrno.Einval);
            }

            if (cancellation.IsCancellationRequested)
            {
                return new PosixLockReceipt(PosixLockOutcome.Cancelled, offset, length, exclusive, null);
            }

            var fl = new LinuxFlock
            {
                Type = exclusive ? LinuxAbi.FWrlck : LinuxAbi.FRdlck,
                Whence = LinuxAbi.SeekSet,
                Start = (long)offset,
                Length = (long)length,
                Pid = 0,
            };

            if (!wait)
            {
                while (true)
                {
                    (int rc, int err) = InvokeFcntl(LinuxAbi.FOfdSetlk, ref fl);
                    if (rc == 0)
                    {
                        return new PosixLockReceipt(PosixLockOutcome.Granted, offset, length, exclusive, null);
                    }
                    if (err == LinuxErrno.Eintr)
                    {
                        if (cancellation.IsCancellationRequested)
                        {
                            return new PosixLockReceipt(PosixLockOutcome.Cancelled, offset, length, exclusive, LinuxErrno.Eintr);
                        }
                        continue;
                    }
                    PosixLockOutcome outcome = err is LinuxErrno.Eagain or LinuxErrno.Eacces
                        ? PosixLockOutcome.Denied
                        : PosixLockOutcome.Failed;
                    return new PosixLockReceipt(outcome, offset, length, exclusive, err);
                }
            }

            if (!cancellation.CanBeCanceled)
            {
                while (true)
                {
                    (int rc, int err) = InvokeFcntl(LinuxAbi.FOfdSetlkw, ref fl);
                    if (rc == 0)
                    {
                        return new PosixLockReceipt(PosixLockOutcome.Granted, offset, length, exclusive, null);
                    }
                    if (err == LinuxErrno.Eintr)
                    {
                        continue;
                    }
                    return new PosixLockReceipt(PosixLockOutcome.Failed, offset, length, exclusive, err);
                }
            }

            // Cancellable wait: Linux F_OFD_SETLKW does not observe managed CancellationTokens without a signal,
            // so retry non-blocking F_OFD_SETLK with short backoff on cancellation.WaitHandle (wakes immediately on cancel).
            int delayMs = 1;
            while (true)
            {
                (int rc, int err) = InvokeFcntl(LinuxAbi.FOfdSetlk, ref fl);
                if (rc == 0)
                {
                    return new PosixLockReceipt(PosixLockOutcome.Granted, offset, length, exclusive, null)
                    {
                        GrantedAfterCancellation = cancellation.IsCancellationRequested,
                    };
                }
                if (err == LinuxErrno.Eintr)
                {
                    if (cancellation.IsCancellationRequested)
                    {
                        return new PosixLockReceipt(PosixLockOutcome.Cancelled, offset, length, exclusive, LinuxErrno.Eintr);
                    }
                    continue;
                }
                if (err is not (LinuxErrno.Eagain or LinuxErrno.Eacces))
                {
                    return new PosixLockReceipt(PosixLockOutcome.Failed, offset, length, exclusive, err);
                }
                if (cancellation.WaitHandle.WaitOne(delayMs))
                {
                    return new PosixLockReceipt(PosixLockOutcome.Cancelled, offset, length, exclusive, null);
                }
                if (delayMs < 10)
                {
                    delayMs = Math.Min(10, delayMs * 2);
                }
            }
        }
        finally
        {
            Settle();
        }
    }

    /// <summary>Release exactly the byte range covered by a granted <see cref="PosixLockReceipt"/> via <c>F_OFD_SETLK</c> (<c>F_UNLCK</c>).</summary>
    public bool Unlock(PosixLockReceipt grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.Outcome != PosixLockOutcome.Granted)
        {
            throw new InvalidOperationException("Only a granted range is released.");
        }
        if (!Admit())
        {
            Marshal.SetLastPInvokeError(LinuxErrno.Ebadf);
            return false;
        }
        int error = 0;
        bool ok = false;
        try
        {
            if (!IsValidUserLockRange(grant.Offset, grant.Length))
            {
                error = LinuxErrno.Einval;
            }
            else
            {
                var fl = new LinuxFlock
                {
                    Type = LinuxAbi.FUnlck,
                    Whence = LinuxAbi.SeekSet,
                    Start = (long)grant.Offset,
                    Length = (long)grant.Length,
                    Pid = 0,
                };

                while (true)
                {
                    (int rc, int err) = InvokeFcntl(LinuxAbi.FOfdSetlk, ref fl);
                    if (rc == 0)
                    {
                        ok = true;
                        break;
                    }
                    if (err == LinuxErrno.Eintr)
                    {
                        continue;
                    }
                    error = err;
                    break;
                }
            }
        }
        finally
        {
            Settle();
        }
        if (!ok)
        {
            Marshal.SetLastPInvokeError(error);
        }
        return ok;
    }

    internal static bool IsValidUserLockRange(ulong offset, ulong length) =>
        length > 0 && offset < (ulong)SentinelBase && length <= (ulong)SentinelBase - offset;

    private (int Result, int Error) InvokeFcntl(int cmd, ref LinuxFlock flock)
    {
        if (FcntlForTest is { } testFcntl)
        {
            return testFcntl(_fd, cmd, ref flock);
        }
        EnsureSupportedLinuxHost();
        if (OperatingSystem.IsLinux())
        {
            fixed (LinuxFlock* ptr = &flock)
            {
                int rc = LinuxLibc.FcntlFlock(_fd, cmd, ptr);
                return rc < 0 ? (rc, Marshal.GetLastPInvokeError()) : (0, 0);
            }
        }
        return (-1, LinuxErrno.Enosys);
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

    /// <summary>Stop admitting new operations, wait for all outstanding calls to settle, then close the file descriptor idempotently.</summary>
    public void Dispose()
    {
        lock (_admission)
        {
            _closing = true;
            while (_outstanding > 0)
            {
                Monitor.Wait(_admission);
            }
            if (!_closed)
            {
                try
                {
                    _handle?.Dispose();
                }
                finally
                {
                    _closed = true;
                }
            }
        }
    }

    private static void EnsureSupportedLinuxArchitecture()
    {
        if (!LinuxStatLayout.IsSupportedArchitecture(RuntimeInformation.ProcessArchitecture))
        {
            throw new PlatformNotSupportedException(
                $"PosixFile requires Linux x86_64 or arm64; architecture '{RuntimeInformation.ProcessArchitecture}' is not supported.");
        }
    }

    private static void EnsureSupportedLinuxHost()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("PosixFile native libc operations require Linux.");
        }
        EnsureSupportedLinuxArchitecture();
    }

    /// <summary>
    /// Owned Linux file descriptor. Per Linux <c>close(2)</c>, <c>close</c> always releases the descriptor even on
    /// <c>EINTR</c> and must never be retried (retrying could close a descriptor already reused by another thread).
    /// </summary>
    private sealed class SafePosixFd : SafeHandleMinusOneIsInvalid
    {
        public SafePosixFd(int fd)
            : base(ownsHandle: true)
        {
            SetHandle((nint)fd);
        }

        protected override bool ReleaseHandle()
        {
            if (OperatingSystem.IsLinux())
            {
                _ = LinuxLibc.Close((int)handle);
            }
            return true;
        }
    }
}
