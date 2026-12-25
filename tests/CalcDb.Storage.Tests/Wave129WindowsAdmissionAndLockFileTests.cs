using System.Runtime.Versioning;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Windows OS sharing admission and companion lock-file parity tests (Wave 129 Track 1):
/// verifies <see cref="Admission.SharedReadOnly"/> (<c>GENERIC_READ</c> + <c>FILE_SHARE_READ | FILE_SHARE_WRITE</c>),
/// the full 4-mode ACE cross-process sharing matrix (R-LOCK-1 EX-OPEN, R-LOCK-2 RO-PAIR/RO-ACTUAL),
/// <see cref="LockFile.TryReadActiveSharedHolder"/> (active slot lock vs stale/unheld lock file), and
/// <see cref="LockFile.TryDeleteOrphaned"/> (deletes orphaned lock files, preserves live/read-only lock files).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Wave129WindowsAdmissionAndLockFileTests : IDisposable
{
    private readonly string _dir;

    public Wave129WindowsAdmissionAndLockFileTests()
    {
        _dir = Directory.CreateTempSubdirectory("calcdb-w129-storage-").FullName;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                foreach (string f in Directory.GetFiles(_dir))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                }
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string CreateSampleFile(string name)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[4096]);
        return path;
    }

    [WindowsOnlyTheory]
    // Holder = Exclusive (R|W, share=0): refuses every second mode
    [InlineData(Admission.Exclusive, Admission.Exclusive, false)]
    [InlineData(Admission.Exclusive, Admission.ReaderOnly, false)]
    [InlineData(Admission.Exclusive, Admission.SharedReadWrite, false)]
    [InlineData(Admission.Exclusive, Admission.SharedReadOnly, false)]
    // Holder = ReaderOnly / Exclusive RO (R, share=R): admits RO modes, refuses RW modes
    [InlineData(Admission.ReaderOnly, Admission.Exclusive, false)]
    [InlineData(Admission.ReaderOnly, Admission.ReaderOnly, true)]
    [InlineData(Admission.ReaderOnly, Admission.SharedReadWrite, false)]
    [InlineData(Admission.ReaderOnly, Admission.SharedReadOnly, true)]
    // Holder = SharedReadWrite (R|W, share=R|W): admits shared modes, refuses exclusive modes and native R|ShareRead
    [InlineData(Admission.SharedReadWrite, Admission.Exclusive, false)]
    [InlineData(Admission.SharedReadWrite, Admission.ReaderOnly, false)]
    [InlineData(Admission.SharedReadWrite, Admission.SharedReadWrite, true)]
    [InlineData(Admission.SharedReadWrite, Admission.SharedReadOnly, true)]
    // Holder = SharedReadOnly (R, share=R|W): admits all except Exclusive (R|W, share=0)
    [InlineData(Admission.SharedReadOnly, Admission.Exclusive, false)]
    [InlineData(Admission.SharedReadOnly, Admission.ReaderOnly, true)]
    [InlineData(Admission.SharedReadOnly, Admission.SharedReadWrite, true)]
    [InlineData(Admission.SharedReadOnly, Admission.SharedReadOnly, true)]
    public void Four_mode_OS_sharing_matrix_matches_ACE_EX_OPEN_and_RO_PAIR(
        Admission first,
        Admission second,
        bool expectedAdmitted)
    {
        string path = CreateSampleFile($"matrix-{first}-{second}.accdb");
        OpenResult open1 = WindowsFile.Open(path, first);
        Assert.True(open1.Succeeded, $"First open {first} failed (Win32 {open1.NativeError})");
        using WindowsFile holder = open1.File!;

        OpenResult open2 = WindowsFile.Open(path, second);
        try
        {
            Assert.Equal(expectedAdmitted, open2.Succeeded);
            if (!expectedAdmitted)
            {
                Assert.True(open2.SharingViolation);
                Assert.Equal(32, open2.NativeError);
            }
        }
        finally
        {
            open2.File?.Dispose();
        }
    }

    [WindowsOnlyFact]
    public void ReadOnly_file_admits_ReaderOnly_and_SharedReadOnly_and_denies_write_admissions_with_Win32_5()
    {
        string path = CreateSampleFile("readonly.accdb");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        OpenResult sharedRo = WindowsFile.Open(path, Admission.SharedReadOnly);
        Assert.True(sharedRo.Succeeded);
        using (sharedRo.File!)
        {
            OpenResult secondRo = WindowsFile.Open(path, Admission.SharedReadOnly);
            Assert.True(secondRo.Succeeded);
            secondRo.File!.Dispose();

            OpenResult exclRo = WindowsFile.Open(path, Admission.ReaderOnly);
            Assert.True(exclRo.Succeeded);
            exclRo.File!.Dispose();

            OpenResult sharedRw = WindowsFile.Open(path, Admission.SharedReadWrite);
            Assert.False(sharedRw.Succeeded);
            Assert.Equal(5, sharedRw.NativeError);

            OpenResult exclRw = WindowsFile.Open(path, Admission.Exclusive);
            Assert.False(exclRw.Succeeded);
            Assert.Equal(5, exclRw.NativeError);
        }
    }

    [WindowsOnlyFact]
    public void TryReadActiveSharedHolder_reads_active_slot_and_ignores_stale_unheld_lockfile()
    {
        string dbPath = CreateSampleFile("holder.accdb");
        string lockPath = LockFile.PathFor(dbPath);

        // Absent lock file -> false.
        Assert.False(LockFile.TryReadActiveSharedHolder(dbPath, out _, out _));

        // Active LockFile.Join holds OS slot lock -> returns recorded (user, machine).
        using (LockFile active = LockFile.Join(dbPath, "TESTBOX", "admin", out int? err)!)
        {
            Assert.Null(err);
            Assert.True(LockFile.TryReadActiveSharedHolder(dbPath, out string? user, out string? machine));
            Assert.Equal("admin", user);
            Assert.Equal("TESTBOX", machine);
        }

        // Stale unheld lock file written directly (simulating a terminated process) -> no OS lock held -> false.
        File.WriteAllBytes(lockPath, LockFile.Record("DEADBOX", "ghost"));
        Assert.False(LockFile.TryReadActiveSharedHolder(dbPath, out _, out _));
    }

    [WindowsOnlyFact]
    public void TryDeleteOrphaned_deletes_unheld_lockfile_and_preserves_live_or_readonly_lockfile()
    {
        // 1. Orphaned ACCDB .laccdb and MDB .ldb -> deleted.
        string accdb = CreateSampleFile("orphan.accdb");
        string laccdb = LockFile.PathFor(accdb);
        File.WriteAllBytes(laccdb, LockFile.Record("DEADBOX", "admin"));
        Assert.True(File.Exists(laccdb));
        LockFile.TryDeleteOrphaned(accdb);
        Assert.False(File.Exists(laccdb));

        string mdb = CreateSampleFile("orphan.mdb");
        string ldb = LockFile.PathFor(mdb);
        File.WriteAllBytes(ldb, LockFile.Record("DEADBOX", "admin"));
        Assert.True(File.Exists(ldb));
        LockFile.TryDeleteOrphaned(mdb);
        Assert.False(File.Exists(ldb));

        // 2. Live held .laccdb -> NEVER deleted.
        string liveDb = CreateSampleFile("live.accdb");
        string liveLock = LockFile.PathFor(liveDb);
        using (LockFile active = LockFile.Join(liveDb, "LIVEBOX", "admin", out _)!)
        {
            LockFile.TryDeleteOrphaned(liveDb);
            Assert.True(File.Exists(liveLock));
        }

        // 3. Read-only orphaned .laccdb -> preserved (Win32 5 on Admission.Exclusive).
        string roDb = CreateSampleFile("ro-lock.accdb");
        string roLock = LockFile.PathFor(roDb);
        File.WriteAllBytes(roLock, LockFile.Record("ROBOX", "admin"));
        File.SetAttributes(roLock, FileAttributes.ReadOnly);
        LockFile.TryDeleteOrphaned(roDb);
        Assert.True(File.Exists(roLock));
    }
}
