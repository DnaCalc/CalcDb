using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Storage.Linux;

namespace CalcDb.Storage.Tests;

/// <summary>
/// W-03/positioned-native Linux adapter tests (II-03 §§2.4-2.5, K-IO, K-LOCK):
/// portable ABI layout, receipt classification, EINTR/partial-I/O/close-drain hook tests run on every OS,
/// and live Linux <c>libc</c> / <c>F_OFD_*</c> admission, lock, extent, identity, and I/O tests run on Linux.
/// </summary>
public sealed class PosixFileTests : IDisposable
{
    private const int PageSize = 4096;
    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w03-posix-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    foreach (string f in Directory.GetFiles(_dir))
                    {
                        File.SetUnixFileMode(
                            f,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    }
                }
            }
            catch
            {
            }
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string NewFile(string name, int bytes)
    {
        string path = Path.Combine(_dir, name);
        byte[] content = new byte[bytes];
        for (int i = 0; i < bytes; i++)
        {
            content[i] = (byte)(i * 31);
        }
        File.WriteAllBytes(path, content);
        return path;
    }

    private static PosixFile OpenOk(string path, PosixAdmission admission)
    {
        PosixOpenResult r = PosixFile.Open(path, admission);
        Assert.True(r.Succeeded, $"PosixFile.Open({admission}) failed with errno {r.NativeError} (SharingViolation={r.SharingViolation})");
        return r.File!;
    }

    // -------------------------------------------------------------------------
    // Portable tests (execute on both Windows and Linux)
    // -------------------------------------------------------------------------

    [Fact]
    public void Linux_flock_struct_size_field_offsets_and_ABI_constants_match_LP64_specification()
    {
        // Linux LP64 (x86_64 and arm64) struct flock: 32 bytes total.
        Assert.Equal(32, LinuxAbi.FlockByteSize);
        Assert.Equal(32, Marshal.SizeOf<LinuxFlock>());
        Assert.Equal(0, (int)Marshal.OffsetOf<LinuxFlock>(nameof(LinuxFlock.Type)));
        Assert.Equal(2, (int)Marshal.OffsetOf<LinuxFlock>(nameof(LinuxFlock.Whence)));
        Assert.Equal(8, (int)Marshal.OffsetOf<LinuxFlock>(nameof(LinuxFlock.Start)));
        Assert.Equal(16, (int)Marshal.OffsetOf<LinuxFlock>(nameof(LinuxFlock.Length)));
        Assert.Equal(24, (int)Marshal.OffsetOf<LinuxFlock>(nameof(LinuxFlock.Pid)));

        // Open flags (<asm-generic/fcntl.h> on x86_64 and arm64).
        Assert.Equal(0, LinuxAbi.ORdonly);
        Assert.Equal(1, LinuxAbi.OWronly);
        Assert.Equal(2, LinuxAbi.ORdwr);
        Assert.Equal(0x40, LinuxAbi.OCreat);
        Assert.Equal(0x80, LinuxAbi.OExcl);
        Assert.Equal(0x200, LinuxAbi.OTrunc);
        Assert.Equal(0x80000, LinuxAbi.OCloexec);
        Assert.Equal(0x1B6u, LinuxAbi.DefaultFileMode); // octal 0666 == 438

        // F_OFD_* and flock lock type constants.
        Assert.Equal(36, LinuxAbi.FOfdGetlk);
        Assert.Equal(37, LinuxAbi.FOfdSetlk);
        Assert.Equal(38, LinuxAbi.FOfdSetlkw);
        Assert.Equal((short)0, LinuxAbi.FRdlck);
        Assert.Equal((short)1, LinuxAbi.FWrlck);
        Assert.Equal((short)2, LinuxAbi.FUnlck);
        Assert.Equal((short)0, LinuxAbi.SeekSet);

        // Sentinel region is strictly positive signed 64-bit off_t and above Access .laccdb offsets.
        Assert.True(PosixFile.SentinelBase > 0x4000_0000L);
        Assert.True(PosixFile.SentinelBase + PosixFile.SentinelLength <= long.MaxValue);
    }

    [Fact]
    public void Linux_stat_offsets_and_architecture_gate_match_x86_64_and_arm64()
    {
        Assert.Equal(0, LinuxStatLayout.DevOffset);
        Assert.Equal(8, LinuxStatLayout.InoOffset);
        Assert.Equal(48, LinuxStatLayout.SizeOffset);
        Assert.Equal(144, LinuxStatLayout.X64StructSize);
        Assert.Equal(128, LinuxStatLayout.Arm64StructSize);
        Assert.True(LinuxStatLayout.BufferBytes >= LinuxStatLayout.X64StructSize);
        Assert.True(LinuxStatLayout.BufferBytes >= LinuxStatLayout.Arm64StructSize);

        Assert.True(LinuxStatLayout.IsSupportedArchitecture(Architecture.X64));
        Assert.True(LinuxStatLayout.IsSupportedArchitecture(Architecture.Arm64));
        Assert.False(LinuxStatLayout.IsSupportedArchitecture(Architecture.X86));
        Assert.False(LinuxStatLayout.IsSupportedArchitecture(Architecture.Arm));
        Assert.False(LinuxStatLayout.IsSupportedArchitecture(Architecture.Wasm));

        byte[] buf = new byte[LinuxStatLayout.BufferBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(LinuxStatLayout.DevOffset, 8), 0x0102_0304_0506_0708UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(LinuxStatLayout.InoOffset, 8), 0x1122_3344_5566_7788UL);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(LinuxStatLayout.SizeOffset, 8), 0x0000_0001_0004_0000L);

        LinuxStatInfo parsed = LinuxStatLayout.Parse(buf);
        Assert.Equal(0x0102_0304_0506_0708UL, parsed.Device);
        Assert.Equal(0x1122_3344_5566_7788UL, parsed.Inode);
        Assert.Equal(0x0000_0001_0004_0000L, parsed.Size);
    }

    [Fact]
    public void Open_factories_reject_embedded_nul_characters_cleanly()
    {
        string badPath = Path.Combine(_dir, "bad\0name.accdb");
        foreach (PosixOpenResult result in new[]
        {
            PosixFile.Open(badPath, PosixAdmission.ReaderOnly),
            PosixFile.OpenOrCreate(badPath, PosixAdmission.Exclusive),
            PosixFile.Create(badPath, PosixAdmission.Exclusive),
            PosixFile.CreateFresh(badPath, PosixAdmission.Exclusive),
        })
        {
            Assert.False(result.Succeeded);
            Assert.Null(result.File);
            Assert.Equal(LinuxErrno.Einval, result.NativeError);
            Assert.False(result.SharingViolation);
            Assert.False(result.AlreadyExists);
        }

        // Create (truncate-after-lock) requires a writable admission and refuses read-only modes without touching disk.
        string roCreatePath = Path.Combine(_dir, "ro-create-refused.accdb");
        foreach (PosixAdmission roMode in new[] { PosixAdmission.ReaderOnly, PosixAdmission.SharedReadOnly })
        {
            PosixOpenResult roCreate = PosixFile.Create(roCreatePath, roMode);
            Assert.False(roCreate.Succeeded);
            Assert.Equal(LinuxErrno.Einval, roCreate.NativeError);
            Assert.False(File.Exists(roCreatePath));
        }
    }

    [Fact]
    public void Portable_read_classification_handles_eintr_short_read_eof_eio_and_cancellation()
    {
        using PosixFile f = PosixFile.CreateForTest("synthetic.bin", PosixAdmission.ReaderOnly);

        // 1. EINTR retries transparently when not cancelled, then returns short read as Complete with exact proven prefix.
        int attempts = 0;
        f.PreadForTest = (_, dst, offset) =>
        {
            Assert.Equal(4096L, offset);
            attempts++;
            if (attempts == 1)
            {
                return (-1, LinuxErrno.Eintr);
            }
            dst[..1000].Fill(0xAB);
            return (1000, 0);
        };
        byte[] buf = new byte[PageSize];
        TransferReceipt shortRead = f.ReadAt(4096, buf);
        Assert.Equal(2, attempts);
        Assert.Equal(TransferStatus.Complete, shortRead.Status);
        Assert.Equal(1000UL, shortRead.BackendReportedCount);
        Assert.Equal(1000UL, shortRead.ProvenPrefixBytes);
        Assert.Null(shortRead.PossibleEffect);
        Assert.Null(shortRead.NativeError);
        Assert.Equal(0xAB, buf[999]);

        // 2. pread returning 0 on non-empty buffer -> EndOfFile with 0 proven bytes and null PossibleEffect.
        f.PreadForTest = (_, _, _) => (0, 0);
        TransferReceipt eof = f.ReadAt(8192, buf);
        Assert.Equal(TransferStatus.EndOfFile, eof.Status);
        Assert.Equal(0UL, eof.BackendReportedCount);
        Assert.Equal(0UL, eof.ProvenPrefixBytes);
        Assert.Null(eof.PossibleEffect);
        Assert.Null(eof.NativeError);

        // 3. EIO failure -> Failed, zero proven, PossibleEffect null for read.
        f.PreadForTest = (_, _, _) => (-1, LinuxErrno.Eio);
        TransferReceipt ioErr = f.ReadAt(0, buf);
        Assert.Equal(TransferStatus.Failed, ioErr.Status);
        Assert.Equal(0UL, ioErr.ProvenPrefixBytes);
        Assert.Null(ioErr.PossibleEffect);
        Assert.Equal(LinuxErrno.Eio, ioErr.NativeError);

        // 4. Pre-cancelled token never invokes pread -> Cancelled with null NativeError.
        int preCancelledCalls = 0;
        f.PreadForTest = (_, _, _) => { preCancelledCalls++; return (0, 0); };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        TransferReceipt preCancelled = f.ReadAt(0, buf, cts.Token);
        Assert.Equal(0, preCancelledCalls);
        Assert.Equal(TransferStatus.Cancelled, preCancelled.Status);
        Assert.Equal(0UL, preCancelled.ProvenPrefixBytes);
        Assert.Null(preCancelled.PossibleEffect);
        Assert.Null(preCancelled.NativeError);

        // 5. EINTR while cancellation triggers mid-syscall -> Cancelled with EINTR.
        using var midCts = new CancellationTokenSource();
        f.PreadForTest = (_, _, _) =>
        {
            midCts.Cancel();
            return (-1, LinuxErrno.Eintr);
        };
        TransferReceipt midCancelled = f.ReadAt(0, buf, midCts.Token);
        Assert.Equal(TransferStatus.Cancelled, midCancelled.Status);
        Assert.Equal(LinuxErrno.Eintr, midCancelled.NativeError);
        Assert.Equal(0UL, midCancelled.ProvenPrefixBytes);
        Assert.Null(midCancelled.PossibleEffect);

        // 6. Zero-length read succeeds without calling pread (never misclassified as EndOfFile).
        int zeroCalls = 0;
        f.PreadForTest = (_, _, _) => { zeroCalls++; return (0, 0); };
        TransferReceipt zero = f.ReadAt(0, Memory<byte>.Empty);
        Assert.Equal(0, zeroCalls);
        Assert.Equal(TransferStatus.Complete, zero.Status);
        Assert.Equal(0UL, zero.ProvenPrefixBytes);

        // 7. Offset > long.MaxValue refused cleanly with EINVAL and zero syscalls.
        TransferReceipt hugeOffset = f.ReadAt((ulong)long.MaxValue + 1UL, buf);
        Assert.Equal(TransferStatus.Failed, hugeOffset.Status);
        Assert.Equal(LinuxErrno.Einval, hugeOffset.NativeError);
        Assert.Null(hugeOffset.PossibleEffect);
    }

    [Fact]
    public void Portable_write_classification_and_NativeProgramExecutor_preserve_PossibleEffect_and_eintr_retry()
    {
        using PosixFile f = PosixFile.CreateForTest("synthetic-w.bin", PosixAdmission.Exclusive);
        byte[] page = new byte[PageSize];
        Array.Fill(page, (byte)0x5C);

        // 1. EINTR retries transparently when not cancelled.
        int calls = 0;
        f.PwriteForTest = (_, src, offset) =>
        {
            calls++;
            return calls == 1 ? (-1, LinuxErrno.Eintr) : (src.Length, 0);
        };
        TransferReceipt ok = f.WriteAt(4096, page);
        Assert.Equal(2, calls);
        Assert.Equal(TransferStatus.Complete, ok.Status);
        Assert.Equal((ulong)PageSize, ok.ProvenPrefixBytes);
        Assert.Null(ok.PossibleEffect);

        // 2. EIO on pwrite sets ProvenPrefixBytes = 0 and PossibleEffect = full attempted range (II-03 §2.2).
        f.PwriteForTest = (_, _, _) => (-1, LinuxErrno.Eio);
        TransferReceipt failed = f.WriteAt(8192, page);
        Assert.Equal(TransferStatus.Failed, failed.Status);
        Assert.Equal(0UL, failed.ProvenPrefixBytes);
        Assert.Equal(new ByteRange(8192, 8192 + PageSize), failed.PossibleEffect);
        Assert.Equal(LinuxErrno.Eio, failed.NativeError);

        // 3. Zero-byte pwrite on non-empty buffer -> Failed with PossibleEffect = attempted.
        f.PwriteForTest = (_, _, _) => (0, 0);
        TransferReceipt zeroProgress = f.WriteAt(4096, page);
        Assert.Equal(TransferStatus.Failed, zeroProgress.Status);
        Assert.Equal(new ByteRange(4096, 4096 + PageSize), zeroProgress.PossibleEffect);

        // 4. Short write (1536 bytes) followed by EIO through NativeProgramExecutor leaves exact Uncertain suffix.
        int writeStep = 0;
        f.PwriteForTest = (_, _, _) => writeStep++ == 0 ? (1536, 0) : (-1, LinuxErrno.Enospc);
        var unit = new PreparedUnit(PageSize, [new PreparedRevision(0, 2, page)]);
        NativeProgram program = NativeProgram.Compile(unit, ProgramPolicy.CrashOrderData, f.Incarnation, 4UL * PageSize).Program!;
        NativeOutcome outcome = NativeProgramExecutor.Run(program, f);
        Assert.Equal(NativeOutcomeKind.Uncertain, outcome.Kind);
        Assert.Equal(1536UL, program.Progress[0].ProvenBytes);
        Assert.Equal(new ByteRange((2UL * PageSize) + 1536UL, 3UL * PageSize), program.Progress[0].PossibleEffect);
        Assert.Equal(LinuxErrno.Enospc, program.Progress[0].NativeError);
        ProgramConservation.Settled(program);

        // 5. fsync and ftruncate retry EINTR cleanly, and SetExtent rejects > long.MaxValue with EINVAL.
        int fsyncCalls = 0;
        f.FsyncForTest = _ => fsyncCalls++ == 0 ? (-1, LinuxErrno.Eintr) : (0, 0);
        Assert.True(f.Flush().Succeeded);
        Assert.Equal(2, fsyncCalls);

        int truncCalls = 0;
        f.FtruncateForTest = (_, _) => truncCalls++ == 0 ? (-1, LinuxErrno.Eintr) : (0, 0);
        Assert.True(f.SetExtent(16384).Succeeded);
        Assert.Equal(2, truncCalls);

        FileOperationResult badExtent = f.SetExtent((ulong)long.MaxValue + 1UL);
        Assert.False(badExtent.Succeeded);
        Assert.Equal(LinuxErrno.Einval, badExtent.NativeError);
    }

    [Fact]
    public async Task Portable_sentinel_guard_and_close_drain_work_deterministically()
    {
        using PosixFile f = PosixFile.CreateForTest("synthetic-drain.bin", PosixAdmission.SharedReadWrite);

        int fcntlCalls = 0;
        f.FcntlForTest = (int _, int _, ref LinuxFlock _) =>
        {
            fcntlCalls++;
            return (0, 0);
        };

        // Zero-length (POSIX EOF-infinity lock!), >= SentinelBase, and overlapping SentinelBase are all refused before fcntl.
        Assert.Equal(LinuxErrno.Einval, f.TryLock(0, 0, exclusive: true).NativeError);
        Assert.Equal(LinuxErrno.Einval, f.TryLock((ulong)PosixFile.SentinelBase, 1, exclusive: true).NativeError);
        Assert.Equal(LinuxErrno.Einval, f.TryLock((ulong)PosixFile.SentinelBase - 4, 8, exclusive: false).NativeError);
        Assert.Equal(LinuxErrno.Einval, f.TryLock(100, ulong.MaxValue, exclusive: true).NativeError);
        Assert.Equal(0, fcntlCalls);

        // Forged grant touching sentinel region is refused by Unlock before fcntl and reports EINVAL.
        var forged = new PosixLockReceipt(PosixLockOutcome.Granted, (ulong)PosixFile.SentinelBase, 1, Exclusive: true, NativeError: null);
        Marshal.SetLastPInvokeError(0);
        Assert.False(f.Unlock(forged));
        Assert.Equal(LinuxErrno.Einval, Marshal.GetLastPInvokeError());
        Assert.Equal(0, fcntlCalls);

        // Dispose drains an active transfer before completing and refuses subsequent calls with EBADF.
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        f.PreadForTest = (_, dst, _) =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            dst.Fill(0x77);
            return (dst.Length, 0);
        };

        byte[] readBuf = new byte[64];
        Task<TransferReceipt> activeRead = Task.Run(() => f.ReadAt(0, readBuf));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, f.OutstandingCount);

        Task disposeTask = Task.Run(() => f.Dispose());
        Assert.True(SpinWait.SpinUntil(() => f.IsClosing, TimeSpan.FromSeconds(10)));
        Assert.False(disposeTask.IsCompleted);

        // While Dispose is draining, new operations are refused immediately with EBADF.
        TransferReceipt refusedRead = f.ReadAt(0, new byte[16]);
        Assert.Equal(TransferStatus.Failed, refusedRead.Status);
        Assert.Equal(LinuxErrno.Ebadf, refusedRead.NativeError);
        Assert.Equal(LinuxErrno.Ebadf, f.Flush().NativeError);
        Assert.Equal(LinuxErrno.Ebadf, f.SetExtent(0).NativeError);
        Assert.Equal(LinuxErrno.Ebadf, f.TryLock(0, 16, exclusive: true).NativeError);
        Assert.Throws<IOException>(() => f.GetExtent());

        release.Set();
        TransferReceipt completed = await activeRead.WaitAsync(TimeSpan.FromSeconds(10));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TransferStatus.Complete, completed.Status);
        Assert.Equal(64UL, completed.ProvenPrefixBytes);
        Assert.Equal(0, f.OutstandingCount);

        // Double Dispose is idempotent.
        f.Dispose();
    }

    // -------------------------------------------------------------------------
    // Live Linux kernel tests (execute on Linux / kode-fi; skip cleanly elsewhere)
    // -------------------------------------------------------------------------

    [LinuxOnlyTheory]
    // Held = Exclusive: conflicts with all 5 modes
    [InlineData(PosixAdmission.Exclusive, PosixAdmission.Exclusive, false)]
    [InlineData(PosixAdmission.Exclusive, PosixAdmission.SingleWriterShareRead, false)]
    [InlineData(PosixAdmission.Exclusive, PosixAdmission.ReaderOnly, false)]
    [InlineData(PosixAdmission.Exclusive, PosixAdmission.SharedReadWrite, false)]
    [InlineData(PosixAdmission.Exclusive, PosixAdmission.SharedReadOnly, false)]
    // Held = SingleWriterShareRead: admits only SharedReadOnly
    [InlineData(PosixAdmission.SingleWriterShareRead, PosixAdmission.Exclusive, false)]
    [InlineData(PosixAdmission.SingleWriterShareRead, PosixAdmission.SingleWriterShareRead, false)]
    [InlineData(PosixAdmission.SingleWriterShareRead, PosixAdmission.ReaderOnly, false)]
    [InlineData(PosixAdmission.SingleWriterShareRead, PosixAdmission.SharedReadWrite, false)]
    [InlineData(PosixAdmission.SingleWriterShareRead, PosixAdmission.SharedReadOnly, true)]
    // Held = ReaderOnly: admits ReaderOnly and SharedReadOnly, denies all writers
    [InlineData(PosixAdmission.ReaderOnly, PosixAdmission.Exclusive, false)]
    [InlineData(PosixAdmission.ReaderOnly, PosixAdmission.SingleWriterShareRead, false)]
    [InlineData(PosixAdmission.ReaderOnly, PosixAdmission.ReaderOnly, true)]
    [InlineData(PosixAdmission.ReaderOnly, PosixAdmission.SharedReadWrite, false)]
    [InlineData(PosixAdmission.ReaderOnly, PosixAdmission.SharedReadOnly, true)]
    // Held = SharedReadWrite: admits SharedReadWrite and SharedReadOnly
    [InlineData(PosixAdmission.SharedReadWrite, PosixAdmission.Exclusive, false)]
    [InlineData(PosixAdmission.SharedReadWrite, PosixAdmission.SingleWriterShareRead, false)]
    [InlineData(PosixAdmission.SharedReadWrite, PosixAdmission.ReaderOnly, false)]
    [InlineData(PosixAdmission.SharedReadWrite, PosixAdmission.SharedReadWrite, true)]
    [InlineData(PosixAdmission.SharedReadWrite, PosixAdmission.SharedReadOnly, true)]
    // Held = SharedReadOnly: admits all except Exclusive
    [InlineData(PosixAdmission.SharedReadOnly, PosixAdmission.Exclusive, false)]
    [InlineData(PosixAdmission.SharedReadOnly, PosixAdmission.SingleWriterShareRead, true)]
    [InlineData(PosixAdmission.SharedReadOnly, PosixAdmission.ReaderOnly, true)]
    [InlineData(PosixAdmission.SharedReadOnly, PosixAdmission.SharedReadWrite, true)]
    [InlineData(PosixAdmission.SharedReadOnly, PosixAdmission.SharedReadOnly, true)]
    public void Linux_all_25_admission_pairs_enforce_OFD_per_handle_compatibility_in_same_process(
        PosixAdmission first,
        PosixAdmission second,
        bool expectedCoexist)
    {
        string path = NewFile($"admit-{first}-{second}.bin", PageSize);
        using PosixFile holder = OpenOk(path, first);
        PosixOpenResult secondOpen = PosixFile.Open(path, second);
        try
        {
            Assert.Equal(expectedCoexist, secondOpen.Succeeded);
            if (!expectedCoexist)
            {
                Assert.True(secondOpen.SharingViolation);
                Assert.Equal(LinuxErrno.Eagain, secondOpen.NativeError);
            }
        }
        finally
        {
            secondOpen.File?.Dispose();
        }
    }

    [LinuxOnlyFact]
    public void Linux_Create_does_not_truncate_an_exclusively_held_file_and_truncates_once_released()
    {
        string path = NewFile("no-trunc-while-locked.bin", 2 * PageSize);
        byte[] original = File.ReadAllBytes(path);

        using (PosixFile holder = OpenOk(path, PosixAdmission.Exclusive))
        {
            PosixOpenResult conflictingCreate = PosixFile.Create(path, PosixAdmission.Exclusive);
            Assert.False(conflictingCreate.Succeeded);
            Assert.True(conflictingCreate.SharingViolation);
            Assert.Equal((ulong)original.Length, holder.GetExtent());
            Assert.Equal(original, File.ReadAllBytes(path));
        }

        PosixOpenResult recreated = PosixFile.Create(path, PosixAdmission.Exclusive);
        Assert.True(recreated.Succeeded, $"Create after release failed with errno {recreated.NativeError}");
        using (PosixFile fresh = recreated.File!)
        {
            Assert.Equal(0UL, fresh.GetExtent());
        }
        Assert.Empty(File.ReadAllBytes(path));
    }

    [LinuxOnlyFact]
    public void Linux_CreateFresh_OpenOrCreate_missing_and_readonly_file_semantics()
    {
        string existing = NewFile("existing.accdb", 128);
        byte[] before = File.ReadAllBytes(existing);

        PosixOpenResult collision = PosixFile.CreateFresh(existing, PosixAdmission.Exclusive);
        Assert.False(collision.Succeeded);
        Assert.True(collision.AlreadyExists);
        Assert.Equal(LinuxErrno.Eexist, collision.NativeError);
        Assert.Equal(before, File.ReadAllBytes(existing));

        string freshPath = Path.Combine(_dir, "fresh.accdb");
        PosixOpenResult fresh = PosixFile.CreateFresh(freshPath, PosixAdmission.Exclusive);
        Assert.True(fresh.Succeeded, $"CreateFresh failed with errno {fresh.NativeError}");
        using (PosixFile h = fresh.File!)
        {
            Assert.Equal(PosixAdmission.Exclusive, h.Admission);
            PosixOpenResult blocked = PosixFile.Open(freshPath, PosixAdmission.SharedReadOnly);
            Assert.False(blocked.Succeeded);
            Assert.True(blocked.SharingViolation);
        }

        string missing = Path.Combine(_dir, "does-not-exist.accdb");
        PosixOpenResult notFound = PosixFile.Open(missing, PosixAdmission.ReaderOnly);
        Assert.False(notFound.Succeeded);
        Assert.True(notFound.PathNotFound);
        Assert.Equal(LinuxErrno.Enoent, notFound.NativeError);

        PosixOpenResult created = PosixFile.OpenOrCreate(missing, PosixAdmission.Exclusive);
        Assert.True(created.Succeeded);
        created.File!.Dispose();
        Assert.True(File.Exists(missing));

        // Read-only (0444) file admits ReaderOnly and SharedReadOnly; denies writable opens with EACCES when non-root.
        string roPath = NewFile("readonly.accdb", PageSize);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(roPath, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            using PosixFile ro1 = OpenOk(roPath, PosixAdmission.ReaderOnly);
            using PosixFile ro2 = OpenOk(roPath, PosixAdmission.SharedReadOnly);
            Assert.Equal((ulong)PageSize, ro1.GetExtent());
            Assert.Equal((ulong)PageSize, ro2.GetExtent());
            if (!string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            {
                PosixOpenResult rwDenied = PosixFile.Open(roPath, PosixAdmission.Exclusive);
                Assert.False(rwDenied.Succeeded);
                Assert.False(rwDenied.SharingViolation);
                Assert.Equal(LinuxErrno.Eacces, rwDenied.NativeError);
            }
        }
    }

    [LinuxOnlyFact]
    public void Linux_positioned_ReadAt_WriteAt_EOF_and_write_error_PossibleEffect()
    {
        string path = NewFile("rw.bin", (3 * PageSize) + 1000);
        using (PosixFile f = OpenOk(path, PosixAdmission.Exclusive))
        {
            byte[] page = new byte[PageSize];
            Array.Fill(page, (byte)0x5A);
            TransferReceipt w = f.WriteAt(PageSize, page);
            Assert.Equal(TransferStatus.Complete, w.Status);
            Assert.Equal((ulong)PageSize, w.ProvenPrefixBytes);
            Assert.Null(w.PossibleEffect);

            byte[] back = new byte[PageSize];
            TransferReceipt r = f.ReadAt(PageSize, back);
            Assert.Equal(TransferStatus.Complete, r.Status);
            Assert.Equal(page, back);

            // Reading offset 0 afterward confirms no shared file-pointer drift.
            byte[] first = new byte[16];
            Assert.Equal(TransferStatus.Complete, f.ReadAt(0, first).Status);
            Assert.Equal((byte)31, first[1]);
            Assert.Equal(f.Incarnation, r.FileIncarnation);
            Assert.NotEqual(w.RequestId, r.RequestId);

            // Straddling EOF and past EOF match WindowsFile classification.
            TransferReceipt straddle = f.ReadAt(3 * PageSize, new byte[PageSize]);
            Assert.Equal(TransferStatus.Complete, straddle.Status);
            Assert.Equal(1000UL, straddle.ProvenPrefixBytes);

            TransferReceipt past = f.ReadAt(4 * PageSize, new byte[PageSize]);
            Assert.Equal(TransferStatus.EndOfFile, past.Status);
            Assert.Equal(0UL, past.ProvenPrefixBytes);

            PageReadResult full = PageReads.ReadFullPage(f, new ByteRange(3 * PageSize, 4 * PageSize), new byte[PageSize]);
            Assert.Equal(PageReadOutcome.Truncated, full.Outcome);
            Assert.Equal(1000UL, full.BytesReceived);
        }

        // WriteAt on an O_RDONLY descriptor fails with EBADF and sets PossibleEffect = attempted.
        using (PosixFile ro = OpenOk(path, PosixAdmission.ReaderOnly))
        {
            TransferReceipt failedWrite = ro.WriteAt(0, new byte[64]);
            Assert.Equal(TransferStatus.Failed, failedWrite.Status);
            Assert.Equal(0UL, failedWrite.ProvenPrefixBytes);
            Assert.Equal(new ByteRange(0, 64), failedWrite.PossibleEffect);
            Assert.Equal(LinuxErrno.Ebadf, failedWrite.NativeError);
        }
    }

    [LinuxOnlyFact]
    public void Linux_Flush_GetExtent_SetExtent_and_Identity_across_hardlink_and_rename()
    {
        string path = NewFile("extent-id.bin", PageSize);
        string twin = NewFile("twin.bin", PageSize);
        string hardlink = Path.Combine(_dir, "extent-id-hardlink.bin");
        string renamed = Path.Combine(_dir, "extent-id-renamed.bin");

        Assert.Equal(0, PosixFile.CreateHardLinkForTest(path, hardlink));

        FileIdentity originalId;
        using (PosixFile a = OpenOk(path, PosixAdmission.SharedReadWrite))
        using (PosixFile linkHandle = OpenOk(hardlink, PosixAdmission.SharedReadOnly))
        using (PosixFile other = OpenOk(twin, PosixAdmission.SharedReadOnly))
        {
            originalId = a.Identity;
            Assert.Equal("posix-dev-ino", a.Identity.IdentityKind);
            Assert.Equal(a.Identity, linkHandle.Identity);
            Assert.NotEqual(a.Incarnation, linkHandle.Incarnation);
            Assert.NotEqual(a.Identity, other.Identity);

            // Grow, flush, shrink.
            Assert.True(a.SetExtent(3UL * PageSize).Succeeded);
            Assert.Equal(3UL * PageSize, a.GetExtent());
            Assert.True(a.Flush().Succeeded);
            Assert.True(a.SetExtent(PageSize / 2).Succeeded);
            Assert.Equal((ulong)(PageSize / 2), a.GetExtent());

            // SetExtent on read-only descriptor fails cleanly.
            FileOperationResult roTrunc = linkHandle.SetExtent(0);
            Assert.False(roTrunc.Succeeded);
            Assert.NotNull(roTrunc.NativeError);
        }

        File.Move(path, renamed);
        using (PosixFile afterRename = OpenOk(renamed, PosixAdmission.ReaderOnly))
        {
            Assert.Equal(originalId, afterRename.Identity);
        }
    }

    [LinuxOnlyFact]
    public async Task Linux_OFD_byte_range_locks_grant_deny_cancel_unlock_and_survive_sibling_fd_close()
    {
        string path = NewFile("ofd-locks.bin", PageSize);
        using PosixFile a = OpenOk(path, PosixAdmission.SharedReadWrite);
        using PosixFile b = OpenOk(path, PosixAdmission.SharedReadWrite);

        // Shared + shared on overlapping range -> both granted.
        PosixLockReceipt s1 = a.TryLock(0, 64, exclusive: false, wait: false);
        PosixLockReceipt s2 = b.TryLock(32, 64, exclusive: false, wait: false);
        Assert.Equal(PosixLockOutcome.Granted, s1.Outcome);
        Assert.Equal(PosixLockOutcome.Granted, s2.Outcome);

        // Exclusive overlapping shared -> Denied.
        PosixLockReceipt deniedByShared = a.TryLock(40, 8, exclusive: true, wait: false);
        Assert.Equal(PosixLockOutcome.Denied, deniedByShared.Outcome);
        Assert.Equal(LinuxErrno.Eagain, deniedByShared.NativeError);

        Assert.True(a.Unlock(s1));
        Assert.True(b.Unlock(s2));

        // Exclusive + overlapping exclusive -> Denied; disjoint -> Granted.
        PosixLockReceipt held = a.TryLock(100, 10, exclusive: true, wait: false);
        Assert.Equal(PosixLockOutcome.Granted, held.Outcome);
        Assert.Equal(PosixLockOutcome.Denied, b.TryLock(105, 1, exclusive: true, wait: false).Outcome);
        PosixLockReceipt disjoint = b.TryLock(200, 10, exclusive: true, wait: false);
        Assert.Equal(PosixLockOutcome.Granted, disjoint.Outcome);
        Assert.True(b.Unlock(disjoint));

        // Cancellable waiting lock settles cleanly as Cancelled.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        PosixLockReceipt cancelled = await Task.Run(() => b.TryLock(100, 10, exclusive: true, wait: true, cancel.Token));
        Assert.Equal(PosixLockOutcome.Cancelled, cancelled.Outcome);

        // OFD isolation: closing a sibling fd (`sibling`) in the SAME process must NOT drop `a`'s held lock!
        using (PosixFile sibling = OpenOk(path, PosixAdmission.SharedReadWrite))
        {
            Assert.Equal(PosixLockOutcome.Denied, sibling.TryLock(100, 10, exclusive: true, wait: false).Outcome);
        }
        Assert.Equal(PosixLockOutcome.Denied, b.TryLock(100, 10, exclusive: true, wait: false).Outcome);

        // Unlock releases the lock so `b` can acquire it.
        Assert.True(a.Unlock(held));
        PosixLockReceipt acquired = b.TryLock(100, 10, exclusive: true, wait: false);
        Assert.Equal(PosixLockOutcome.Granted, acquired.Outcome);
        Assert.True(b.Unlock(acquired));

        // Sentinel region guard live on Linux.
        Assert.Equal(LinuxErrno.Einval, a.TryLock((ulong)PosixFile.SentinelBase, 1, exclusive: true).NativeError);
        Assert.Equal(LinuxErrno.Einval, a.TryLock(0, 0, exclusive: true).NativeError);
    }

    [LinuxOnlyFact]
    public async Task Linux_Dispose_drains_active_reads_and_refuses_subsequent_calls_with_EBADF()
    {
        string path = NewFile("drain-live.bin", 64 * PageSize);
        PosixFile f = OpenOk(path, PosixAdmission.ReaderOnly);
        var receipts = new List<TransferReceipt>();
        Task reader = Task.Run(() =>
        {
            byte[] buffer = new byte[PageSize];
            for (int i = 0; i < 2000; i++)
            {
                TransferReceipt r = f.ReadAt((ulong)(i % 64) * PageSize, buffer);
                lock (receipts)
                {
                    receipts.Add(r);
                }
                if (r.Status == TransferStatus.Failed)
                {
                    break;
                }
            }
        });
        await Task.Delay(5);
        f.Dispose();
        await reader.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(receipts, r => Assert.True(r.Status is TransferStatus.Complete or TransferStatus.Failed));
        TransferReceipt afterClose = f.ReadAt(0, new byte[16]);
        Assert.Equal(TransferStatus.Failed, afterClose.Status);
        Assert.Equal(LinuxErrno.Ebadf, afterClose.NativeError);
        Assert.Equal(0, f.OutstandingCount);
    }

    [Fact]
    public void Portable_fcntl_and_fstat_hooks_cover_lock_retry_cancel_unlock_and_extent_errors()
    {
        using PosixFile f = PosixFile.CreateForTest("synthetic-locks-stat.bin", PosixAdmission.SharedReadWrite);

        // 1. FstatForTest: valid extent, negative size, and fstat error.
        f.FstatForTest = _ => (0, new LinuxStatInfo(1, 2, 12288), 0);
        Assert.Equal(12288UL, f.GetExtent());

        f.FstatForTest = _ => (0, new LinuxStatInfo(1, 2, -1), 0);
        Assert.Throws<IOException>(() => f.GetExtent());

        f.FstatForTest = _ => (-1, default, LinuxErrno.Eio);
        Assert.Throws<IOException>(() => f.GetExtent());

        // 2. Non-blocking TryLock: EINTR retry -> Granted, EAGAIN/EACCES -> Denied, EBADF -> Failed, Pid == 0 verified.
        int calls = 0;
        f.FcntlForTest = (int _, int cmd, ref LinuxFlock fl) =>
        {
            Assert.Equal(LinuxAbi.FOfdSetlk, cmd);
            Assert.Equal(0, fl.Pid);
            Assert.Equal(LinuxAbi.SeekSet, fl.Whence);
            calls++;
            return calls == 1 ? (-1, LinuxErrno.Eintr) : (0, 0);
        };
        PosixLockReceipt granted = f.TryLock(64, 16, exclusive: true, wait: false);
        Assert.Equal(2, calls);
        Assert.Equal(PosixLockOutcome.Granted, granted.Outcome);
        Assert.Null(granted.NativeError);

        f.FcntlForTest = (int _, int _, ref LinuxFlock _) => (-1, LinuxErrno.Eagain);
        PosixLockReceipt deniedAgain = f.TryLock(64, 16, exclusive: true, wait: false);
        Assert.Equal(PosixLockOutcome.Denied, deniedAgain.Outcome);
        Assert.Equal(LinuxErrno.Eagain, deniedAgain.NativeError);

        f.FcntlForTest = (int _, int _, ref LinuxFlock _) => (-1, LinuxErrno.Eacces);
        PosixLockReceipt deniedAcces = f.TryLock(64, 16, exclusive: false, wait: false);
        Assert.Equal(PosixLockOutcome.Denied, deniedAcces.Outcome);
        Assert.Equal(LinuxErrno.Eacces, deniedAcces.NativeError);

        f.FcntlForTest = (int _, int _, ref LinuxFlock _) => (-1, LinuxErrno.Ebadf);
        PosixLockReceipt failed = f.TryLock(64, 16, exclusive: true, wait: false);
        Assert.Equal(PosixLockOutcome.Failed, failed.Outcome);
        Assert.Equal(LinuxErrno.Ebadf, failed.NativeError);

        // 3. Uncancellable blocking TryLock uses F_OFD_SETLKW and retries EINTR.
        int waitCalls = 0;
        f.FcntlForTest = (int _, int cmd, ref LinuxFlock fl) =>
        {
            Assert.Equal(LinuxAbi.FOfdSetlkw, cmd);
            Assert.Equal(0, fl.Pid);
            waitCalls++;
            return waitCalls == 1 ? (-1, LinuxErrno.Eintr) : (0, 0);
        };
        PosixLockReceipt waitedGrant = f.TryLock(128, 32, exclusive: true, wait: true);
        Assert.Equal(2, waitCalls);
        Assert.Equal(PosixLockOutcome.Granted, waitedGrant.Outcome);

        // 4. Cancellable wait: cancels cleanly on EAGAIN and sets GrantedAfterCancellation when grant wins race.
        using (var cancelOnContention = new CancellationTokenSource())
        {
            int contentionCalls = 0;
            f.FcntlForTest = (int _, int cmd, ref LinuxFlock _) =>
            {
                Assert.Equal(LinuxAbi.FOfdSetlk, cmd);
                if (++contentionCalls == 2)
                {
                    cancelOnContention.Cancel();
                }
                return (-1, LinuxErrno.Eagain);
            };
            PosixLockReceipt cancelled = f.TryLock(256, 8, exclusive: true, wait: true, cancelOnContention.Token);
            Assert.Equal(PosixLockOutcome.Cancelled, cancelled.Outcome);
            Assert.Equal(2, contentionCalls);
        }

        using (var grantWinsRace = new CancellationTokenSource())
        {
            f.FcntlForTest = (int _, int _, ref LinuxFlock _) =>
            {
                grantWinsRace.Cancel();
                return (0, 0);
            };
            PosixLockReceipt raceGrant = f.TryLock(256, 8, exclusive: true, wait: true, grantWinsRace.Token);
            Assert.Equal(PosixLockOutcome.Granted, raceGrant.Outcome);
            Assert.True(raceGrant.GrantedAfterCancellation);
        }

        // 5. Unlock: EINTR retry succeeds, non-Granted throws InvalidOperationException, post-Dispose sets EBADF.
        int unlockCalls = 0;
        f.FcntlForTest = (int _, int cmd, ref LinuxFlock fl) =>
        {
            Assert.Equal(LinuxAbi.FOfdSetlk, cmd);
            Assert.Equal(LinuxAbi.FUnlck, fl.Type);
            Assert.Equal(0, fl.Pid);
            unlockCalls++;
            return unlockCalls == 1 ? (-1, LinuxErrno.Eintr) : (0, 0);
        };
        Assert.True(f.Unlock(granted));
        Assert.Equal(2, unlockCalls);

        Assert.Throws<InvalidOperationException>(() => f.Unlock(deniedAgain));

        f.Dispose();
        Marshal.SetLastPInvokeError(0);
        Assert.False(f.Unlock(granted));
        Assert.Equal(LinuxErrno.Ebadf, Marshal.GetLastPInvokeError());
    }
}
