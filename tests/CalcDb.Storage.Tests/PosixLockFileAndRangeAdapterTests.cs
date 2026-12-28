using System.Text;
using CalcDb.Storage.Linux;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 200 Track 2 (<c>W-10</c>, <c>W-11</c>, <c>W-12</c>; <c>II-03 §2.5</c>, <c>II-09 §§3, 7–9, 20–28</c>):
/// <list type="bullet">
///   <item>Portable cross-platform parity tests (run on both Windows and Linux) verifying
///     <see cref="PosixLockFile"/> constants, 64-byte slot record layout, header-sniffed <c>.laccdb</c>/<c>.ldb</c>
///     extension rules, and byte-range offset formulas match <see cref="LockFile"/> bit-for-bit, plus portable
///     <see cref="PosixNativeRangeAdapter"/> acquisition/denial/alias/release/dispose semantics over
///     <see cref="PosixFile.FcntlForTest"/>.</item>
///   <item>Live Linux <c>[LinuxOnlyFact]</c> tests exercising independent <see cref="PosixLockFile"/> open file
///     descriptions and <see cref="PosixNativeRangeAdapter"/> <c>F_OFD_SETLK</c> leases: <c>64B -&gt; 128B -&gt; slot reuse
///     -&gt; deletion on last close</c>, exclusive vs shared page/table range lock conflicts &amp; release, holder
///     attribution, and orphaned lockfile cleanup.</item>
/// </list>
/// </summary>
public sealed class PosixLockFileAndRangeAdapterTests : IDisposable
{
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w200-posix-lock-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static NativeRangeRequest MakeRequest(
        ulong requestId,
        LockerId owner,
        string handleOwner,
        NativeResourceNamespace ns,
        ulong offset,
        ulong length,
        NativeLockMode mode,
        NativeWaitIntent waitIntent = NativeWaitIntent.Immediate) =>
        new()
        {
            RequestId = requestId,
            Generation = 1,
            LogicalOwnerId = owner,
            FileSessionIncarnation = 1,
            TargetHandleOwner = handleOwner,
            ResourceNamespace = ns,
            Offset = offset,
            Length = length,
            SharedOrExclusive = mode,
            WaitIntent = waitIntent,
        };

    private static byte[] ReadShared(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buffer = new byte[s.Length];
        s.ReadExactly(buffer);
        return buffer;
    }

    // -------------------------------------------------------------------------
    // Portable cross-platform parity & adapter tests (run on Windows + Linux)
    // -------------------------------------------------------------------------

    [Fact]
    public void PosixLockFile_constants_slot_layout_extension_rules_and_offsets_match_Windows_LockFile_bit_for_bit()
    {
        // Constants match Windows LockFile identically.
        Assert.Equal(LockFile.SlotLockBase, PosixLockFile.SlotLockBase);
        Assert.Equal(LockFile.RowLockModeMarkerBase, PosixLockFile.RowLockModeMarkerBase);
        Assert.Equal(LockFile.PageLockBase, PosixLockFile.PageLockBase);
        Assert.Equal(LockFile.PageLockLength, PosixLockFile.PageLockLength);
        Assert.Equal(LockFile.TableReadLockBase, PosixLockFile.TableReadLockBase);
        Assert.Equal(LockFile.TableWriteIntentLockBase, PosixLockFile.TableWriteIntentLockBase);
        Assert.Equal(LockFile.TableDenyWriteLockBase, PosixLockFile.TableDenyWriteLockBase);
        Assert.Equal(LockFile.TableExclusiveRangeLength, PosixLockFile.TableExclusiveRangeLength);
        Assert.Equal(LockFile.RecordBytes, PosixLockFile.RecordBytes);
        Assert.Equal(LockFile.NameBytes, PosixLockFile.NameBytes);
        Assert.Equal(LockFile.MaxSlots, PosixLockFile.MaxSlots);

        // All lockfile offsets stay strictly below PosixFile.SentinelBase so OFD admission never collides.
        Assert.True(PosixLockFile.SlotLockBase + (ulong)PosixLockFile.MaxSlots + 1UL < (ulong)PosixFile.SentinelBase);
        Assert.True(PosixLockFile.TableDenyWriteLockOffset(0xFFFFUL, PosixLockFile.MaxSlots) < (ulong)PosixFile.SentinelBase);

        // Offset formulas match LockFile across representative pages and slots (including 34110f93a8.a1 page 42, slot 1
        // and r-lock-mixed-engine 87ff383cba.a1 / e1c4869c22.a1 II-09 §20 page/row/deny-write ranges).
        foreach (ulong page in new ulong[] { 2UL, 42UL, 128UL, 4095UL })
        {
            Assert.Equal(LockFile.PageLockOffset(page), PosixLockFile.PageLockOffset(page));
            Assert.Equal(LockFile.RowLockOffset(page, 0), PosixLockFile.RowLockOffset(page, 0));
            Assert.Equal(LockFile.RowLockOffset(page, 7), PosixLockFile.RowLockOffset(page, 7));
            Assert.Equal(LockFile.TableExclusiveRangeOffset(page), PosixLockFile.TableExclusiveRangeOffset(page));
            foreach (int slot in new[] { 1, 2, 17, 255 })
            {
                Assert.Equal(LockFile.RowLockModeMarkerOffset(slot), PosixLockFile.RowLockModeMarkerOffset(slot));
                Assert.Equal(LockFile.TableReadLockOffset(page, slot), PosixLockFile.TableReadLockOffset(page, slot));
                Assert.Equal(LockFile.TableWriteIntentLockOffset(page, slot), PosixLockFile.TableWriteIntentLockOffset(page, slot));
                Assert.Equal(LockFile.TableDenyWriteLockOffset(page, slot), PosixLockFile.TableDenyWriteLockOffset(page, slot));
            }
        }

        // 64-byte record layout (computerName + userName padded to 32+32 bytes, NUL-terminated Latin1) matches LockFile.
        byte[] rec = PosixLockFile.Record("GOVERT-OMEN", "Admin");
        Assert.Equal(LockFile.Record("GOVERT-OMEN", "Admin"), rec);
        Assert.Equal(64, rec.Length);
        Assert.True(PosixLockFile.TryParseSlotRecord(rec, out string? parsedUser, out string? parsedMachine));
        Assert.Equal(("Admin", "GOVERT-OMEN"), (parsedUser, parsedMachine));

        // Names longer than 31 bytes truncate cleanly with NUL at byte 31.
        string longHost = new('H', 40);
        string longUser = new('U', 40);
        byte[] truncated = PosixLockFile.Record(longHost, longUser);
        Assert.Equal(LockFile.Record(longHost, longUser), truncated);
        Assert.Equal((byte)0, truncated[31]);
        Assert.Equal((byte)0, truncated[63]);
        Assert.True(PosixLockFile.TryParseSlotRecord(truncated, out string? truncUser, out string? truncMachine));
        Assert.Equal((new string('U', 31), new string('H', 31)), (truncUser, truncMachine));

        // Extension rules match LockFile for non-existent paths and header-sniffed custom extensions (r-q80 d3d754280a.a1).
        Assert.Equal(LockFile.PathFor(Path.Combine(_dir, "a.accdb")), PosixLockFile.PathFor(Path.Combine(_dir, "a.accdb")));
        Assert.Equal(LockFile.PathFor(Path.Combine(_dir, "a.mdb")), PosixLockFile.PathFor(Path.Combine(_dir, "a.mdb")));
        Assert.Equal(LockFile.PathFor(Path.Combine(_dir, "a.mde")), PosixLockFile.PathFor(Path.Combine(_dir, "a.mde")));
        Assert.Equal(LockFile.PathFor(Path.Combine(_dir, "a.accde")), PosixLockFile.PathFor(Path.Combine(_dir, "a.accde")));

        string customMdb = Path.Combine(_dir, "custom.dat");
        byte[] jet4Header = new byte[4096];
        "\0\x01\0\0Standard Jet DB\0"u8.CopyTo(jet4Header);
        jet4Header[20] = 1;
        File.WriteAllBytes(customMdb, jet4Header);
        Assert.Equal(Path.Combine(_dir, "custom.ldb"), PosixLockFile.PathFor(customMdb));
        Assert.Equal(LockFile.PathFor(customMdb), PosixLockFile.PathFor(customMdb));

        string customAccdb = Path.Combine(_dir, "custom-ace.dat");
        byte[] aceHeader = new byte[4096];
        "\0\x01\0\0Standard ACE DB\0"u8.CopyTo(aceHeader);
        aceHeader[20] = 2;
        File.WriteAllBytes(customAccdb, aceHeader);
        Assert.Equal(Path.Combine(_dir, "custom-ace.laccdb"), PosixLockFile.PathFor(customAccdb));
        Assert.Equal(LockFile.PathFor(customAccdb), PosixLockFile.PathFor(customAccdb));
    }

    [Fact]
    public void Portable_PosixNativeRangeAdapter_handles_grant_deny_alias_borrow_release_failure_and_dispose()
    {
        using PosixFile fakeLock = PosixFile.CreateForTest("synthetic.laccdb", PosixAdmission.SharedReadWrite);

        int fcntlCalls = 0;
        var recordedOps = new List<(int Cmd, short Type, long Start, long Len)>();
        bool denyNext = false;
        int denyErrno = LinuxErrno.Eagain;
        bool failUnlock = false;

        fakeLock.FcntlForTest = (int _, int cmd, ref LinuxFlock fl) =>
        {
            fcntlCalls++;
            recordedOps.Add((cmd, fl.Type, fl.Start, fl.Length));
            if (fl.Type == LinuxAbi.FUnlck && failUnlock)
            {
                return (-1, LinuxErrno.Eio);
            }
            if (fl.Type != LinuxAbi.FUnlck && denyNext)
            {
                return (-1, denyErrno);
            }
            return (0, 0);
        };

        using var adapter = new PosixNativeRangeAdapter(databaseFile: null, lockFile: fakeLock, targetHandleOwner: "s1");

        // 1. Shared F_RDLCK acquisition + canonical alias borrowing (second borrower reuses grant without extra fcntl).
        ulong tableOffset = PosixLockFile.TableReadLockOffset(42UL, 1);
        NativeRangeAcquireResult shared1 = adapter.Acquire(
            MakeRequest(1, LockerA, "s1", NativeResourceNamespace.LockFile, tableOffset, 1, NativeLockMode.Shared),
            canonicalAliasGroup: "tbl-42");
        Assert.True(shared1.Granted);
        Assert.False(shared1.BorrowedExisting);
        Assert.Equal(1, fcntlCalls);
        Assert.Equal((LinuxAbi.FOfdSetlk, LinuxAbi.FRdlck, (long)tableOffset, 1L), recordedOps[^1]);

        NativeRangeAcquireResult shared2 = adapter.Acquire(
            MakeRequest(2, LockerB, "s1", NativeResourceNamespace.LockFile, tableOffset, 1, NativeLockMode.Shared),
            canonicalAliasGroup: "tbl-42");
        Assert.True(shared2.Granted);
        Assert.True(shared2.BorrowedExisting);
        Assert.Same(shared1.Grant, shared2.Grant);
        Assert.Equal(1, fcntlCalls);

        // Releasing first borrower keeps grant active; releasing second issues F_UNLCK.
        NativeRangeReleaseResult relA = adapter.Release(shared1.Grant!, LockerA);
        Assert.True(relA.Succeeded);
        Assert.Equal(NativeGrantReleaseState.Active, relA.State);
        Assert.Equal(1, fcntlCalls);

        NativeRangeReleaseResult relB = adapter.Release(shared1.Grant!, LockerB);
        Assert.True(relB.Succeeded);
        Assert.Equal(NativeGrantReleaseState.Released, relB.State);
        Assert.Equal(2, fcntlCalls);
        Assert.Equal((LinuxAbi.FOfdSetlk, LinuxAbi.FUnlck, (long)tableOffset, 1L), recordedOps[^1]);
        Assert.Empty(adapter.ActiveGrants);

        // 2. Exclusive F_WRLCK denial on EAGAIN and EACCES surfaces accurate Denied detail and errno.
        ulong pageOffset = PosixLockFile.PageLockOffset(7UL);
        denyNext = true;
        denyErrno = LinuxErrno.Eagain;
        NativeRangeAcquireResult deniedAgain = adapter.Acquire(
            MakeRequest(3, LockerA, "s1", NativeResourceNamespace.LockFile, pageOffset, 1, NativeLockMode.Exclusive));
        Assert.False(deniedAgain.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, deniedAgain.Outcome);
        Assert.Equal(LinuxErrno.Eagain, deniedAgain.NativeError);
        Assert.Contains("Denied", deniedAgain.FailureDetail, StringComparison.Ordinal);

        denyErrno = LinuxErrno.Eacces;
        NativeRangeAcquireResult deniedAcces = adapter.Acquire(
            MakeRequest(4, LockerA, "s1", NativeResourceNamespace.LockFile, pageOffset, 1, NativeLockMode.Exclusive));
        Assert.False(deniedAcces.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, deniedAcces.Outcome);
        Assert.Equal(LinuxErrno.Eacces, deniedAcces.NativeError);
        Assert.Contains("Denied", deniedAcces.FailureDetail, StringComparison.Ordinal);

        // 3. Exclusive grant whose unlock fails stays ReleaseFailedRetained until a retry succeeds.
        denyNext = false;
        NativeRangeAcquireResult excl = adapter.Acquire(
            MakeRequest(5, LockerA, "s1", NativeResourceNamespace.LockFile, pageOffset, 1, NativeLockMode.Exclusive));
        Assert.True(excl.Granted);
        Assert.Equal((LinuxAbi.FOfdSetlk, LinuxAbi.FWrlck, (long)pageOffset, 1L), recordedOps[^1]);

        failUnlock = true;
        NativeRangeReleaseResult failedRel = adapter.Release(excl.Grant!);
        Assert.False(failedRel.Succeeded);
        Assert.Equal(NativeGrantReleaseState.ReleaseFailedRetained, failedRel.State);
        Assert.Equal(LinuxErrno.Eio, failedRel.NativeError);
        Assert.Single(adapter.ActiveGrants);

        failUnlock = false;
        NativeRangeReleaseResult retryRel = adapter.Release(excl.Grant!);
        Assert.True(retryRel.Succeeded);
        Assert.Equal(NativeGrantReleaseState.Released, retryRel.State);
        Assert.Empty(adapter.ActiveGrants);

        // 4. Missing owner handle fails cleanly with EBADF; Dispose releases any remaining active grants in LIFO order.
        NativeRangeAcquireResult missingOwner = adapter.Acquire(
            MakeRequest(6, LockerA, "unknown", NativeResourceNamespace.LockFile, pageOffset, 1, NativeLockMode.Exclusive));
        Assert.False(missingOwner.Granted);
        Assert.Equal(LinuxErrno.Ebadf, missingOwner.NativeError);

        NativeRangeAcquireResult g1 = adapter.Acquire(MakeRequest(7, LockerA, "s1", NativeResourceNamespace.LockFile, PosixLockFile.PageLockOffset(10UL), 1, NativeLockMode.Exclusive));
        NativeRangeAcquireResult g2 = adapter.Acquire(MakeRequest(8, LockerA, "s1", NativeResourceNamespace.LockFile, PosixLockFile.PageLockOffset(11UL), 1, NativeLockMode.Exclusive));
        Assert.True(g1.Granted && g2.Granted);
        recordedOps.Clear();
        adapter.Dispose();
        Assert.Equal(2, recordedOps.Count);
        Assert.Equal((long)PosixLockFile.PageLockOffset(11UL), recordedOps[0].Start);
        Assert.Equal((long)PosixLockFile.PageLockOffset(10UL), recordedOps[1].Start);
        Assert.Equal(NativeGrantReleaseState.Released, g1.Grant!.ReleaseState);
        Assert.Equal(NativeGrantReleaseState.Released, g2.Grant!.ReleaseState);
    }

    [Fact]
    public void PosixNativeRangeAdapter_same_OFD_coalescing_prevents_downgrade_premature_unlock_and_cross_owner_bypass()
    {
        // 1. Pure interval algebra checks (portable across Windows & Linux).
        var existingExclSameOwner = new[] { new PosixNativeRangeAdapter.ActiveOfdInterval(100, 110, NativeLockMode.Exclusive, SameOwner: true) };
        Assert.False(PosixNativeRangeAdapter.HasSameOfdCrossOwnerConflict(existingExclSameOwner, 102, 108, NativeLockMode.Shared));
        // Same-owner Shared over existing Exclusive must emit ZERO ops (never downgrade F_WRLCK -> F_RDLCK).
        Assert.Empty(PosixNativeRangeAdapter.ComputeOfdAcquireDelta(existingExclSameOwner, 102, 108, NativeLockMode.Shared));
        // Same-owner Shared partially overlapping [100, 110) only acquires F_RDLCK on uncovered [110, 115).
        List<PosixNativeRangeAdapter.OfdRangeOp> partialShared = PosixNativeRangeAdapter.ComputeOfdAcquireDelta(existingExclSameOwner, 105, 115, NativeLockMode.Shared);
        Assert.Single(partialShared);
        Assert.Equal(new PosixNativeRangeAdapter.OfdRangeOp(110, 5, NativeLockMode.Shared), partialShared[0]);

        // Cross-owner Exclusive vs Shared conflicts on the same OFD; cross-owner Shared vs Shared does not.
        var existingExclOtherOwner = new[] { new PosixNativeRangeAdapter.ActiveOfdInterval(100, 110, NativeLockMode.Exclusive, SameOwner: false) };
        Assert.True(PosixNativeRangeAdapter.HasSameOfdCrossOwnerConflict(existingExclOtherOwner, 105, 106, NativeLockMode.Shared));
        Assert.True(PosixNativeRangeAdapter.HasSameOfdCrossOwnerConflict(existingExclOtherOwner, 105, 106, NativeLockMode.Exclusive));
        var existingSharedOtherOwner = new[] { new PosixNativeRangeAdapter.ActiveOfdInterval(100, 110, NativeLockMode.Shared, SameOwner: false) };
        Assert.False(PosixNativeRangeAdapter.HasSameOfdCrossOwnerConflict(existingSharedOtherOwner, 105, 106, NativeLockMode.Shared));
        Assert.True(PosixNativeRangeAdapter.HasSameOfdCrossOwnerConflict(existingSharedOtherOwner, 105, 106, NativeLockMode.Exclusive));

        // Release delta: releasing Exclusive [100, 110) while Shared [102, 106) remains -> F_UNLCK [100,102), F_RDLCK [102,106), F_UNLCK [106,110).
        var remainingShared = new[] { new PosixNativeRangeAdapter.ActiveOfdInterval(102, 106, NativeLockMode.Shared, SameOwner: true) };
        List<PosixNativeRangeAdapter.OfdRangeOp> releaseDelta = PosixNativeRangeAdapter.ComputeOfdReleaseDelta(remainingShared, 100, 110, NativeLockMode.Exclusive);
        Assert.Equal(3, releaseDelta.Count);
        Assert.Equal(new PosixNativeRangeAdapter.OfdRangeOp(100, 2, null), releaseDelta[0]);
        Assert.Equal(new PosixNativeRangeAdapter.OfdRangeOp(102, 4, NativeLockMode.Shared), releaseDelta[1]);
        Assert.Equal(new PosixNativeRangeAdapter.OfdRangeOp(106, 4, null), releaseDelta[2]);

        // 2. Adapter-level fake-OFD verification of overlapping release and cross-owner protection.
        var recordedOps = new List<(int Cmd, short LockType, long Start, long Len)>();
        using PosixFile fakeLockFile = PosixFile.CreateForTest("same-ofd.laccdb", PosixAdmission.SharedReadWrite);
        fakeLockFile.FcntlForTest = (int _, int cmd, ref LinuxFlock flock) =>
        {
            recordedOps.Add((cmd, flock.Type, flock.Start, flock.Length));
            return (0, 0);
        };
        using var adapter = new PosixNativeRangeAdapter(databaseFile: null, lockFile: fakeLockFile, targetHandleOwner: "s1");

        // Owner A acquires Exclusive [200, 210).
        NativeRangeAcquireResult exclA = adapter.Acquire(
            MakeRequest(1, LockerA, "s1", NativeResourceNamespace.LockFile, 200, 10, NativeLockMode.Exclusive));
        Assert.True(exclA.Granted);
        Assert.Single(recordedOps);
        Assert.Equal((LinuxAbi.FWrlck, 200L, 10L), (recordedOps[0].LockType, recordedOps[0].Start, recordedOps[0].Len));

        // Cross-owner B Immediate Shared overlapping [200, 210) on the SAME OFD -> Denied without touching fcntl!
        recordedOps.Clear();
        NativeRangeAcquireResult crossOwnerB = adapter.Acquire(
            MakeRequest(2, LockerB, "s1", NativeResourceNamespace.LockFile, 202, 4, NativeLockMode.Shared));
        Assert.False(crossOwnerB.Granted);
        Assert.Equal(LinuxErrno.Eagain, crossOwnerB.NativeError);
        Assert.Empty(recordedOps);

        // Same-owner A acquires overlapping non-aliased Shared [204, 212): only uncovered [210, 212) issues F_RDLCK (never downgrades [204, 210)).
        NativeRangeAcquireResult sharedA = adapter.Acquire(
            MakeRequest(3, LockerA, "s1", NativeResourceNamespace.LockFile, 204, 8, NativeLockMode.Shared));
        Assert.True(sharedA.Granted);
        Assert.Single(recordedOps);
        Assert.Equal((LinuxAbi.FRdlck, 210L, 2L), (recordedOps[0].LockType, recordedOps[0].Start, recordedOps[0].Len));

        // Releasing sharedA must unlock ONLY uncovered [210, 212), leaving exclA's [200, 210) untouched!
        recordedOps.Clear();
        Assert.True(adapter.Release(sharedA.Grant!).Succeeded);
        Assert.Single(recordedOps);
        Assert.Equal((LinuxAbi.FUnlck, 210L, 2L), (recordedOps[0].LockType, recordedOps[0].Start, recordedOps[0].Len));

        // Acquire another overlapping Shared [202, 206) for Owner A (zero syscalls), then release exclA:
        // [200, 202) -> F_UNLCK, [202, 206) -> F_RDLCK downgrade, [206, 210) -> F_UNLCK.
        recordedOps.Clear();
        NativeRangeAcquireResult innerSharedA = adapter.Acquire(
            MakeRequest(4, LockerA, "s1", NativeResourceNamespace.LockFile, 202, 4, NativeLockMode.Shared));
        Assert.True(innerSharedA.Granted);
        Assert.Empty(recordedOps);

        Assert.True(adapter.Release(exclA.Grant!).Succeeded);
        Assert.Equal(3, recordedOps.Count);
        Assert.Equal((LinuxAbi.FUnlck, 200L, 2L), (recordedOps[0].LockType, recordedOps[0].Start, recordedOps[0].Len));
        Assert.Equal((LinuxAbi.FRdlck, 202L, 4L), (recordedOps[1].LockType, recordedOps[1].Start, recordedOps[1].Len));
        Assert.Equal((LinuxAbi.FUnlck, 206L, 4L), (recordedOps[2].LockType, recordedOps[2].Start, recordedOps[2].Len));

        // Final release of innerSharedA unlocks [202, 206).
        recordedOps.Clear();
        Assert.True(adapter.Release(innerSharedA.Grant!).Succeeded);
        Assert.Single(recordedOps);
        Assert.Equal((LinuxAbi.FUnlck, 202L, 4L), (recordedOps[0].LockType, recordedOps[0].Start, recordedOps[0].Len));
        Assert.Empty(adapter.ActiveGrants);
    }

    // -------------------------------------------------------------------------
    // Live Linux kernel tests (execute on Linux / kode-fi; skip cleanly elsewhere)
    // -------------------------------------------------------------------------

    [LinuxOnlyTheory]
    [InlineData("demo.accdb", "demo.laccdb")]
    [InlineData("demo.mdb", "demo.ldb")]
    public void Linux_PosixLockFile_64B_to_128B_slot_reuse_attribution_and_delete_on_last_close(
        string dbFileName,
        string expectedLockFileName)
    {
        string dbPath = Path.Combine(_dir, dbFileName);
        byte[] header = new byte[4096];
        if (dbFileName.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase))
        {
            "\0\x01\0\0Standard Jet DB\0"u8.CopyTo(header);
            header[20] = 1;
        }
        else
        {
            "\0\x01\0\0Standard ACE DB\0"u8.CopyTo(header);
            header[20] = 2;
        }
        File.WriteAllBytes(dbPath, header);
        string expectedLockPath = Path.Combine(_dir, expectedLockFileName);

        // 1 user -> 64 bytes, slot 1.
        PosixLockFile a = PosixLockFile.Join(dbPath, "HOST-A", "Admin", out int? errA)!;
        Assert.NotNull(a);
        Assert.Null(errA);
        Assert.Equal(1, a.Slot);
        Assert.Equal(expectedLockPath, a.Path);
        Assert.Equal(64, ReadShared(expectedLockPath).Length);
        Assert.Equal(PosixLockFile.Record("HOST-A", "Admin"), ReadShared(expectedLockPath));

        // External probe finds ("Admin", "HOST-A").
        Assert.True(PosixLockFile.TryReadActiveSharedHolder(dbPath, out string? holderUser, out string? holderMachine));
        Assert.Equal(("Admin", "HOST-A"), (holderUser, holderMachine));

        // 2 users -> 128 bytes, slot 2.
        PosixLockFile b = PosixLockFile.Join(dbPath, "HOST-B", "Admin", out int? errB)!;
        Assert.NotNull(b);
        Assert.Null(errB);
        Assert.Equal(2, b.Slot);
        byte[] twoUsers = ReadShared(expectedLockPath);
        Assert.Equal(128, twoUsers.Length);
        Assert.Equal(PosixLockFile.Record("HOST-A", "Admin"), twoUsers[..64]);
        Assert.Equal(PosixLockFile.Record("HOST-B", "Admin"), twoUsers[64..]);

        // Cross-holder attribution skips own slot.
        Assert.True(b.TryReadOtherActiveHolder(out string? bPeerUser, out string? bPeerMachine));
        Assert.Equal(("Admin", "HOST-A"), (bPeerUser, bPeerMachine));
        Assert.True(a.TryReadOtherActiveHolder(out string? aPeerUser, out string? aPeerMachine));
        Assert.Equal(("Admin", "HOST-B"), (aPeerUser, aPeerMachine));

        // Session A leaves -> file MUST STAY (session B still active) and remains 128 bytes.
        a.Dispose();
        Assert.True(File.Exists(expectedLockPath));
        Assert.Equal(128, ReadShared(expectedLockPath).Length);

        // Session C joins -> reuses lowest free slot 1, overwriting [0..64) while keeping [64..128).
        PosixLockFile c = PosixLockFile.Join(dbPath, "HOST-C", "alice", out int? errC)!;
        Assert.NotNull(c);
        Assert.Null(errC);
        Assert.Equal(1, c.Slot);
        byte[] reused = ReadShared(expectedLockPath);
        Assert.Equal(128, reused.Length);
        Assert.Equal(PosixLockFile.Record("HOST-C", "alice"), reused[..64]);
        Assert.Equal(PosixLockFile.Record("HOST-B", "Admin"), reused[64..]);

        // Session B leaves -> file stays (C still active).
        b.Dispose();
        Assert.True(File.Exists(expectedLockPath));

        // Last holder C leaves -> file deleted cleanly.
        c.Dispose();
        Assert.False(File.Exists(expectedLockPath));
    }

    [LinuxOnlyFact]
    public void Linux_PosixNativeRangeAdapter_enforces_shared_vs_exclusive_OFD_page_and_table_locks_and_orphan_cleanup()
    {
        string dbPath = Path.Combine(_dir, "ofd-range.accdb");
        byte[] header = new byte[4096];
        "\0\x01\0\0Standard ACE DB\0"u8.CopyTo(header);
        header[20] = 2;
        File.WriteAllBytes(dbPath, header);

        using PosixLockFile lockA = PosixLockFile.Join(dbPath, "HOST-A", "alice", out _)!;
        using PosixLockFile lockB = PosixLockFile.Join(dbPath, "HOST-B", "bob", out _)!;
        Assert.Equal((1, 2), (lockA.Slot, lockB.Slot));

        using var adapterA = new PosixNativeRangeAdapter(databaseFile: null, lockFile: lockA, targetHandleOwner: "a");
        using var adapterB = new PosixNativeRangeAdapter(databaseFile: null, lockFile: lockB, targetHandleOwner: "b");

        // 1. Shared vs Shared on same range -> both granted; Exclusive overlapping Shared -> Denied (EAGAIN).
        ulong sharedCoord = PosixLockFile.TableWriteIntentLockOffset(42UL, 1);
        NativeRangeAcquireResult sA = adapterA.Acquire(MakeRequest(1, LockerA, "a", NativeResourceNamespace.LockFile, sharedCoord, 1, NativeLockMode.Shared));
        NativeRangeAcquireResult sB = adapterB.Acquire(MakeRequest(2, LockerB, "b", NativeResourceNamespace.LockFile, sharedCoord, 1, NativeLockMode.Shared));
        Assert.True(sA.Granted);
        Assert.True(sB.Granted);

        NativeRangeAcquireResult exWhileShared = adapterB.Acquire(MakeRequest(3, LockerB, "b", NativeResourceNamespace.LockFile, sharedCoord, 1, NativeLockMode.Exclusive));
        Assert.False(exWhileShared.Granted);
        Assert.Equal(NativeRangeOutcome.Failed, exWhileShared.Outcome);
        Assert.Equal(LinuxErrno.Eagain, exWhileShared.NativeError);

        Assert.True(adapterA.Release(sA.Grant!).Succeeded);
        Assert.True(adapterB.Release(sB.Grant!).Succeeded);

        // 2. Exclusive page lock conflicts across OFD handles until released.
        ulong page7 = PosixLockFile.PageLockOffset(7UL);
        NativeRangeAcquireResult pageGrantA = adapterA.Acquire(MakeRequest(4, LockerA, "a", NativeResourceNamespace.LockFile, page7, 1, NativeLockMode.Exclusive));
        Assert.True(pageGrantA.Granted);

        NativeRangeAcquireResult pageDeniedB = adapterB.Acquire(MakeRequest(5, LockerB, "b", NativeResourceNamespace.LockFile, page7, 1, NativeLockMode.Exclusive));
        Assert.False(pageDeniedB.Granted);
        Assert.Equal(LinuxErrno.Eagain, pageDeniedB.NativeError);

        // Table read lock attribution on slot 1 via TryFindTableLockHolder.
        ulong tblReadSlot1 = PosixLockFile.TableReadLockOffset(42UL, lockA.Slot);
        NativeRangeAcquireResult tblGrantA = adapterA.Acquire(MakeRequest(6, LockerA, "a", NativeResourceNamespace.LockFile, tblReadSlot1, 1, NativeLockMode.Exclusive));
        Assert.True(tblGrantA.Granted);
        Assert.True(lockB.TryFindTableLockHolder(42UL, out string? tblUser, out string? tblMachine));
        Assert.Equal(("alice", "HOST-A"), (tblUser, tblMachine));
        Assert.False(lockA.TryFindTableLockHolder(42UL, out _, out _));

        // Exclusive table range lock [TableExclusiveRangeOffset, TableExclusiveRangeLength=257) collides with slot 1 read lock until released.
        NativeRangeAcquireResult tblExclDenied = adapterB.Acquire(
            MakeRequest(7, LockerB, "b", NativeResourceNamespace.LockFile, PosixLockFile.TableExclusiveRangeOffset(42UL), PosixLockFile.TableExclusiveRangeLength, NativeLockMode.Exclusive));
        Assert.False(tblExclDenied.Granted);
        Assert.Equal(LinuxErrno.Eagain, tblExclDenied.NativeError);

        Assert.True(adapterA.Release(tblGrantA.Grant!).Succeeded);
        Assert.True(adapterA.Release(pageGrantA.Grant!).Succeeded);

        NativeRangeAcquireResult pageGrantB = adapterB.Acquire(MakeRequest(8, LockerB, "b", NativeResourceNamespace.LockFile, page7, 1, NativeLockMode.Exclusive));
        Assert.True(pageGrantB.Granted);
        Assert.True(adapterB.Release(pageGrantB.Grant!).Succeeded);

        // 2b. Same-OFD overlapping grant release preserves sibling kernel lock against peer OFD adapterB,
        // and cross-owner same-OFD Shared request never downgrades kernel F_WRLCK.
        ulong page8 = PosixLockFile.PageLockOffset(8UL);
        NativeRangeAcquireResult dup1 = adapterA.Acquire(MakeRequest(9, LockerA, "a", NativeResourceNamespace.LockFile, page8, 1, NativeLockMode.Exclusive));
        NativeRangeAcquireResult dup2 = adapterA.Acquire(MakeRequest(10, LockerA, "a", NativeResourceNamespace.LockFile, page8, 1, NativeLockMode.Shared));
        Assert.True(dup1.Granted && dup2.Granted);
        NativeRangeAcquireResult crossSameOfd = adapterA.Acquire(MakeRequest(11, LockerB, "a", NativeResourceNamespace.LockFile, page8, 1, NativeLockMode.Shared));
        Assert.False(crossSameOfd.Granted);
        Assert.Equal(LinuxErrno.Eagain, crossSameOfd.NativeError);
        // Peer OFD must still be denied Shared (proving F_WRLCK was not downgraded).
        Assert.False(adapterB.Acquire(MakeRequest(12, LockerB, "b", NativeResourceNamespace.LockFile, page8, 1, NativeLockMode.Shared)).Granted);
        // Releasing dup2 must NOT unlock page8 while dup1 remains active!
        Assert.True(adapterA.Release(dup2.Grant!).Succeeded);
        Assert.False(adapterB.Acquire(MakeRequest(13, LockerB, "b", NativeResourceNamespace.LockFile, page8, 1, NativeLockMode.Shared)).Granted);
        // Releasing dup1 finally unlocks page8.
        Assert.True(adapterA.Release(dup1.Grant!).Succeeded);
        NativeRangeAcquireResult peerAfter = adapterB.Acquire(MakeRequest(14, LockerB, "b", NativeResourceNamespace.LockFile, page8, 1, NativeLockMode.Exclusive));
        Assert.True(peerAfter.Granted);
        Assert.True(adapterB.Release(peerAfter.Grant!).Succeeded);

        // 3. TryDeleteOrphaned must NOT delete a live lockfile while lockA/lockB hold it.
        PosixLockFile.TryDeleteOrphaned(dbPath);
        Assert.True(File.Exists(lockA.Path));

        // 4. After simulating a crashed/orphaned .laccdb file on disk (no live OFD locks), TryDeleteOrphaned cleans it up.
        string orphanDb = Path.Combine(_dir, "orphan.accdb");
        File.WriteAllBytes(orphanDb, header);
        string orphanLock = PosixLockFile.PathFor(orphanDb);
        File.WriteAllBytes(orphanLock, PosixLockFile.Record("DEAD-HOST", "Admin"));
        Assert.False(PosixLockFile.TryReadActiveSharedHolder(orphanDb, out _, out _));

        // 4a. Live Linux check: PathMatchesInode succeeds while holding PosixAdmission.Exclusive (zero sentinel lock self-conflict)
        // and returns false once the path is unlinked and replaced with a new inode.
        string exclProbePath = Path.Combine(_dir, "excl-inode-probe.laccdb");
        File.WriteAllBytes(exclProbePath, PosixLockFile.Record("DEAD-HOST", "Admin"));
        PosixOpenResult exclOpen = PosixFile.Open(exclProbePath, PosixAdmission.Exclusive);
        Assert.True(exclOpen.Succeeded);
        using (PosixFile exclFile = exclOpen.File!)
        {
            Assert.True(PosixLockFile.PathMatchesInode(exclProbePath, exclFile.Identity));
            File.Delete(exclProbePath);
            File.WriteAllBytes(exclProbePath, PosixLockFile.Record("NEW-HOST", "Admin"));
            Assert.False(PosixLockFile.PathMatchesInode(exclProbePath, exclFile.Identity));
        }

        // 4b. TryDeleteOrphaned removes the orphaned .laccdb while holding PosixAdmission.Exclusive + sentinel lock.
        PosixLockFile.TryDeleteOrphaned(orphanDb);
        Assert.False(File.Exists(orphanLock));
    }

    [Fact]
    public void Portable_PosixLockFile_PathMatchesInode_and_TryDeleteOrphaned_succeed_while_holding_Exclusive_admission()
    {
        var expectedIdentity = new FileIdentity("0000000000000011", "0000000000000022", "posix-dev-ino");
        var mismatchedIdentity = new FileIdentity("0000000000000011", "0000000000000099", "posix-dev-ino");

        // 1. PathMatchesInode compares (st_dev, st_ino) directly without taking any PosixAdmission locks.
        Assert.True(PosixLockFile.PathMatchesInode(
            "orphan.laccdb",
            expectedIdentity,
            static (string _, out LinuxStatInfo stat) =>
            {
                stat = new LinuxStatInfo(0x11UL, 0x22UL, 64L);
                return true;
            }));
        Assert.False(PosixLockFile.PathMatchesInode(
            "orphan.laccdb",
            mismatchedIdentity,
            static (string _, out LinuxStatInfo stat) =>
            {
                stat = new LinuxStatInfo(0x11UL, 0x22UL, 64L);
                return true;
            }));
        Assert.False(PosixLockFile.PathMatchesInode(
            "orphan.laccdb",
            expectedIdentity,
            static (string _, out LinuxStatInfo stat) =>
            {
                stat = default;
                return false;
            }));
        Assert.False(PosixLockFile.PathMatchesInode("", expectedIdentity));
        Assert.False(PosixLockFile.PathMatchesInode("bad\0path", expectedIdentity));

        // 2. TryDeleteOrphanedCore holding PosixAdmission.Exclusive acquires [SlotLockBase, MaxSlots + 1),
        // verifies inode via stat hook (zero admission locks), deletes the orphan path, and unlocks sentinel.
        var fcntlOps = new List<(short Type, long Start, long Len)>();
        bool deleted = false;
        int statCalls = 0;

        bool result = PosixLockFile.TryDeleteOrphanedCore(
            "orphan.laccdb",
            openExclusive: p =>
            {
                PosixFile fakeExclusive = PosixFile.CreateForTest(p, PosixAdmission.Exclusive, expectedIdentity);
                fakeExclusive.FcntlForTest = (int _, int _, ref LinuxFlock fl) =>
                {
                    fcntlOps.Add((fl.Type, fl.Start, fl.Length));
                    return (0, 0);
                };
                return new PosixOpenResult(fakeExclusive, NativeError: null, SharingViolation: false, AlreadyExists: false);
            },
            statForTest: (string _, out LinuxStatInfo stat) =>
            {
                statCalls++;
                stat = new LinuxStatInfo(0x11UL, 0x22UL, 64L);
                return true;
            },
            deletePath: _ => deleted = true);

        Assert.True(result);
        Assert.True(deleted);
        Assert.Equal(1, statCalls);
        Assert.Equal(2, fcntlOps.Count);
        Assert.Equal((LinuxAbi.FWrlck, (long)PosixLockFile.SlotLockBase, PosixLockFile.MaxSlots + 1L), fcntlOps[0]);
        Assert.Equal((LinuxAbi.FUnlck, (long)PosixLockFile.SlotLockBase, PosixLockFile.MaxSlots + 1L), fcntlOps[1]);

        // 3. Inode mismatch (raced unlink/recreate) must NOT delete and must still unlock sentinel.
        fcntlOps.Clear();
        deleted = false;
        bool mismatchResult = PosixLockFile.TryDeleteOrphanedCore(
            "orphan.laccdb",
            openExclusive: p =>
            {
                PosixFile fakeExclusive = PosixFile.CreateForTest(p, PosixAdmission.Exclusive, expectedIdentity);
                fakeExclusive.FcntlForTest = (int _, int _, ref LinuxFlock fl) =>
                {
                    fcntlOps.Add((fl.Type, fl.Start, fl.Length));
                    return (0, 0);
                };
                return new PosixOpenResult(fakeExclusive, NativeError: null, SharingViolation: false, AlreadyExists: false);
            },
            statForTest: (string _, out LinuxStatInfo stat) =>
            {
                stat = new LinuxStatInfo(0x11UL, 0x99UL, 64L);
                return true;
            },
            deletePath: _ => deleted = true);

        Assert.False(mismatchResult);
        Assert.False(deleted);
        Assert.Equal(2, fcntlOps.Count);
        Assert.Equal(LinuxAbi.FUnlck, fcntlOps[1].Type);

        // 4. Denied sentinel lock (active slot holder) must neither stat nor delete.
        deleted = false;
        statCalls = 0;
        bool deniedSentinel = PosixLockFile.TryDeleteOrphanedCore(
            "orphan.laccdb",
            openExclusive: p =>
            {
                PosixFile fakeExclusive = PosixFile.CreateForTest(p, PosixAdmission.Exclusive, expectedIdentity);
                fakeExclusive.FcntlForTest = (int _, int _, ref LinuxFlock _) => (-1, LinuxErrno.Eagain);
                return new PosixOpenResult(fakeExclusive, NativeError: null, SharingViolation: false, AlreadyExists: false);
            },
            statForTest: (string _, out LinuxStatInfo stat) =>
            {
                statCalls++;
                stat = new LinuxStatInfo(0x11UL, 0x22UL, 64L);
                return true;
            },
            deletePath: _ => deleted = true);

        Assert.False(deniedSentinel);
        Assert.False(deleted);
        Assert.Equal(0, statCalls);

        // 5. Exclusive admission conflict (SharingViolation) must return false without touching disk.
        bool sharingDenied = PosixLockFile.TryDeleteOrphanedCore(
            "orphan.laccdb",
            openExclusive: _ => new PosixOpenResult(null, LinuxErrno.Eagain, SharingViolation: true, AlreadyExists: false),
            statForTest: (string _, out LinuxStatInfo stat) =>
            {
                statCalls++;
                stat = default;
                return false;
            },
            deletePath: _ => deleted = true);

        Assert.False(sharingDenied);
        Assert.False(deleted);
        Assert.Equal(0, statCalls);
    }
}
