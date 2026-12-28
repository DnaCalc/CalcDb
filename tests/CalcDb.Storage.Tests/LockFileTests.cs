using System.Runtime.Versioning;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// W-10/native-readers-only: the lock-file slot protocol ACE's shared sessions use (w-10-readers-only/lock-ranges-*):
/// slot bytes at 0x10000000 + n, 64-byte records, departed records kept, the last leaver deletes the file.
/// </summary>
public sealed class LockFileTests
{
    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void Two_sessions_take_slots_one_and_two_and_the_last_to_leave_deletes_the_file()
    {
        string dir = Path.Combine(Path.GetTempPath(), "calcdb-lockfile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string database = Path.Combine(dir, "t.accdb");
        File.WriteAllBytes(database, new byte[4096]);
        try
        {
            LockFile a = LockFile.Join(database, "HOST-A", "admin", out _)!;
            LockFile b = LockFile.Join(database, "HOST-B", "admin", out _)!;
            Assert.Equal((1, 2), (a.Slot, b.Slot));
            Assert.Equal(Path.Combine(dir, "t.laccdb"), a.Path);
            byte[] image = ReadShared(a.Path);
            Assert.Equal(128, image.Length);
            Assert.Equal(LockFile.Record("HOST-A", "admin"), image[..64]);
            Assert.Equal(LockFile.Record("HOST-B", "admin"), image[64..]);
            b.Dispose();
            Assert.True(File.Exists(a.Path)); // a still holds its slot; b's record stays
            Assert.Equal(128, ReadShared(a.Path).Length);
            a.Dispose();
            Assert.False(File.Exists(a.Path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_record_is_two_nul_terminated_space_padded_32_byte_names()
    {
        byte[] r = LockFile.Record("GOVERT-OMEN", "admin");
        Assert.Equal("474F564552542D4F4D454E00" + string.Concat(Enumerable.Repeat("20", 20)) + "61646D696E00" + string.Concat(Enumerable.Repeat("20", 26)), Convert.ToHexString(r));
    }

    [Fact]
    public void Recorded_table_and_page_lock_offsets_match_34110f93a8_and_do_not_overlap()
    {
        // evidence/w-10-readers-only/lock-ranges-shared-readonly 34110f93a8.a1 event 15 &
        // evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb 87ff383cba.a1, e1c4869c22.a1 (II-09 §20):
        // TableDef page 42 (0x2A), slot 1 -> 0x40005401, 0x50005401, 0x60005401;
        // Data page 42 -> page lock 0x20005401 len 257, row 0 -> 0x20005401 len 1, row 5 -> 0x20005406 len 1.
        Assert.Equal(0x1000_0100UL, LockFile.RowLockModeMarkerOffset(1));
        Assert.Equal(0x1000_0101UL, LockFile.RowLockModeMarkerOffset(2));
        Assert.Equal(0x4000_5401UL, LockFile.TableReadLockOffset(42UL, 1));
        Assert.Equal(0x5000_5401UL, LockFile.TableWriteIntentLockOffset(42UL, 1));
        Assert.Equal(0x6000_5401UL, LockFile.TableDenyWriteLockOffset(42UL, 1));
        Assert.Equal(0x4000_5402UL, LockFile.TableReadLockOffset(42UL, 2));
        Assert.Equal(0x4000_5401UL, LockFile.TableExclusiveRangeOffset(42UL));
        Assert.Equal(257UL, LockFile.TableExclusiveRangeLength);
        Assert.Equal(0x2000_5401UL, LockFile.PageLockOffset(42UL));
        Assert.Equal(257UL, LockFile.PageLockLength);
        Assert.Equal(0x2000_5401UL, LockFile.RowLockOffset(42UL, 0));
        Assert.Equal(0x2000_5406UL, LockFile.RowLockOffset(42UL, 5));
        Assert.Equal(0x2000_5501UL, CompanionLockOffsets.PageLockSentinelOffset(42UL));
    }

    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void Peer_holder_and_table_lock_holder_skip_own_slot_and_attribute_active_peer()
    {
        string dir = Path.Combine(Path.GetTempPath(), "calcdb-lockfile-peer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string database = Path.Combine(dir, "t.accdb");
        File.WriteAllBytes(database, new byte[4096]);
        try
        {
            using LockFile a = LockFile.Join(database, "HOST-A", "alice", out _)!;
            using LockFile b = LockFile.Join(database, "HOST-B", "bob", out _)!;

            // Each session identifies the OTHER active slot, never itself.
            Assert.True(b.TryReadOtherActiveHolder(out string? bPeerUser, out string? bPeerMachine));
            Assert.Equal(("alice", "HOST-A"), (bPeerUser, bPeerMachine));
            Assert.True(a.TryReadOtherActiveHolder(out string? aPeerUser, out string? aPeerMachine));
            Assert.Equal(("bob", "HOST-B"), (aPeerUser, aPeerMachine));

            // Table lock held on slot 1 (TableDef page 42) is attributed by session B to ("alice", "HOST-A").
            LockReceipt tableLock = a.File.Lock(LockFile.TableReadLockOffset(42UL, a.Slot), 1UL, exclusive: true, failImmediately: true);
            Assert.Equal(LockOutcome.Granted, tableLock.Outcome);
            try
            {
                Assert.True(b.TryFindTableLockHolder(42UL, out string? tblUser, out string? tblMachine));
                Assert.Equal(("alice", "HOST-A"), (tblUser, tblMachine));
                // Session A skips its own slot and sees no other table holder.
                Assert.False(a.TryFindTableLockHolder(42UL, out _, out _));
            }
            finally
            {
                a.File.Unlock(tableLock);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static byte[] ReadShared(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buffer = new byte[s.Length];
        s.ReadExactly(buffer);
        return buffer;
    }
}
