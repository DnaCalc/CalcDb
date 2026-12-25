using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CalcDb.Storage.Linux;

/// <summary>Linux <c>errno</c> values shared by x86_64 and arm64 (<c>&lt;asm-generic/errno-base.h&gt;</c> / <c>&lt;asm-generic/errno.h&gt;</c>).</summary>
internal static class LinuxErrno
{
    public const int Enoent = 2;
    public const int Eintr = 4;
    public const int Eio = 5;
    public const int Ebadf = 9;
    public const int Eagain = 11;
    public const int Ewouldblock = Eagain;
    public const int Eacces = 13;
    public const int Eexist = 17;
    public const int Enotdir = 20;
    public const int Eisdir = 21;
    public const int Einval = 22;
    public const int Enospc = 28;
    public const int Erofs = 30;
    public const int Enosys = 38;
    public const int Eopnotsupp = 95;
}

/// <summary>Linux open/fcntl/seek ABI constants shared by x86_64 and arm64 (<c>&lt;asm-generic/fcntl.h&gt;</c>).</summary>
internal static class LinuxAbi
{
    public const int ORdonly = 0;
    public const int OWronly = 1;
    public const int ORdwr = 2;
    public const int OCreat = 0x40;
    public const int OExcl = 0x80;
    public const int OTrunc = 0x200;
    public const int OCloexec = 0x80000;

    /// <summary>Octal <c>0666</c> (<c>rw-rw-rw-</c>, masked by process <c>umask</c>).</summary>
    public const uint DefaultFileMode = 0x1B6u;

    public const int FOfdGetlk = 36;
    public const int FOfdSetlk = 37;
    public const int FOfdSetlkw = 38;

    public const short FRdlck = 0;
    public const short FWrlck = 1;
    public const short FUnlck = 2;

    public const short SeekSet = 0;

    public static unsafe int FlockByteSize => sizeof(LinuxFlock);
}

/// <summary>
/// Linux LP64 <c>struct flock</c> layout for x86_64 and arm64 (32 bytes):
/// <c>l_type</c> @ 0, <c>l_whence</c> @ 2, 4B pad, <c>l_start</c> @ 8, <c>l_len</c> @ 16, <c>l_pid</c> @ 24, 4B pad.
/// For <c>F_OFD_*</c> locks, Linux <c>fcntl(2)</c> requires <see cref="Pid"/> to be <c>0</c>.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct LinuxFlock
{
    [FieldOffset(0)]
    public short Type;

    [FieldOffset(2)]
    public short Whence;

    [FieldOffset(8)]
    public long Start;

    [FieldOffset(16)]
    public long Length;

    [FieldOffset(24)]
    public int Pid;
}

/// <summary>Extracted fields from Linux <c>struct stat</c> needed for file identity and extent.</summary>
internal readonly record struct LinuxStatInfo(ulong Device, ulong Inode, long Size);

/// <summary>
/// Verified Linux LP64 <c>struct stat</c> field offsets shared by x86_64 (144 bytes) and arm64 (128 bytes):
/// <c>st_dev</c> (<c>ulong</c>) @ 0, <c>st_ino</c> (<c>ulong</c>) @ 8, <c>st_size</c> (<c>long</c>) @ 48.
/// </summary>
internal static class LinuxStatLayout
{
    public const int BufferBytes = 256;
    public const int X64StructSize = 144;
    public const int Arm64StructSize = 128;

    public const int DevOffset = 0;
    public const int InoOffset = 8;
    public const int SizeOffset = 48;

    public static bool IsSupportedArchitecture(Architecture architecture) =>
        architecture is Architecture.X64 or Architecture.Arm64;

    public static LinuxStatInfo Parse(ReadOnlySpan<byte> statBuffer)
    {
        if (statBuffer.Length < SizeOffset + sizeof(long))
        {
            throw new ArgumentException($"Stat buffer must be at least {SizeOffset + sizeof(long)} bytes.", nameof(statBuffer));
        }
        ref byte origin = ref MemoryMarshal.GetReference(statBuffer);
        ulong dev = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, DevOffset));
        ulong ino = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, InoOffset));
        long size = Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref origin, SizeOffset));
        return new LinuxStatInfo(dev, ino, size);
    }
}

/// <summary>Direct Linux <c>libc</c> P/Invokes using AOT-friendly <see cref="LibraryImportAttribute"/>.</summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class LinuxLibc
{
    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Open(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "pread", SetLastError = true)]
    public static partial nint Pread(int fd, byte* buf, nuint count, long offset);

    [LibraryImport("libc", EntryPoint = "pwrite", SetLastError = true)]
    public static partial nint Pwrite(int fd, byte* buf, nuint count, long offset);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    public static partial int Fsync(int fd);

    [LibraryImport("libc", EntryPoint = "ftruncate", SetLastError = true)]
    public static partial int Ftruncate(int fd, long length);

    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    public static partial int Fstat(int fd, byte* statBuf);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    public static partial int FcntlFlock(int fd, int cmd, LinuxFlock* flockPtr);

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Link(string oldPath, string newPath);

    public static int ReadStat(int fd, out LinuxStatInfo info, out int error)
    {
        if (!LinuxStatLayout.IsSupportedArchitecture(RuntimeInformation.ProcessArchitecture))
        {
            info = default;
            error = LinuxErrno.Enosys;
            return -1;
        }

        byte* buf = stackalloc byte[LinuxStatLayout.BufferBytes];
        Span<byte> span = new(buf, LinuxStatLayout.BufferBytes);
        span.Clear();

        while (true)
        {
            int rc = Fstat(fd, buf);
            if (rc == 0)
            {
                info = LinuxStatLayout.Parse(span);
                error = 0;
                return 0;
            }
            int err = Marshal.GetLastPInvokeError();
            if (err == LinuxErrno.Eintr)
            {
                continue;
            }
            info = default;
            error = err;
            return -1;
        }
    }
}
