using System.Runtime.Versioning;

namespace CalcDb.Storage.Windows;

/// <summary>
/// The lock-file slot protocol as ACE uses it for shared sessions (W-10/native-readers-only; R-LOCK-2 RO-NATIVE and
/// RO-PAIR, observed in <c>evidence/w-10-readers-only/lock-ranges-shared-readonly</c> and <c>lock-ranges-two-readers</c>):
/// the companion file is the database name with <c>.laccdb</c> (ACCDB) or <c>.ldb</c> (MDB) beside it; a session holds a
/// one-byte lock at <see cref="SlotLockBase"/> + n for its slot n (from 1) and writes its 64-byte record at (n - 1) * 64:
/// the computer name and the user name, each a NUL-terminated ANSI string space-padded to 32 bytes. A departed session's
/// record stays and its slot is reused once its lock byte is free; the last session to leave deletes the file.
/// Exclusive opens use no lock file (R-LOCK-1 EX-PROBE). The database file itself carries no byte-range locks.
/// <para>
/// CalcDb-to-CalcDb multi-process coordination (W-11/W-12) also places per-table open locks in the
/// <see cref="TableReadLockBase"/> / <see cref="TableWriteIntentLockBase"/> bands (matching the single ACCDB slot-1
/// page-42 observation <c>0x40005401+1</c> and <c>0x50005401+1</c> in <c>34110f93a8.a1</c> event 15) and per-page write
/// locks in <see cref="PageLockBase"/>. Mixed CalcDb+ACE live co-access byte ranges for multi-slot table locks, MDB
/// <c>.ldb</c>, pessimistic page locks, and DDL range locks remain unprobed (<c>II-09 §20</c>, Open) and are not claimed
/// as ACE-qualified native offsets.
/// </para>
/// </summary>
public sealed class LockFile : ICompanionLockFile
{
    public const ulong SlotLockBase = CompanionLockOffsets.SlotLockBase;

    /// <summary>1-byte per-slot row-locking mode marker base (<c>0x1000_0100 + (slot - 1)</c>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong RowLockModeMarkerBase = CompanionLockOffsets.RowLockModeMarkerBase;

    /// <summary>
    /// ACE 16 page- and row-lock band base (<c>0x2000_0000</c>; <c>II-09 §20</c>, <c>P0.7</c>):
    /// page-mode lock <c>0x2000_0000 + (p &lt;&lt; 9) + 1</c> len <c>257</c>; row-mode lock <c>0x2000_0000 + (p &lt;&lt; 9) + 1 + r</c> len <c>1</c>.
    /// </summary>
    public const ulong PageLockBase = CompanionLockOffsets.PageLockBase;

    /// <summary>Length in bytes of an ACE 16 page-mode edit / <c>BeginTrans UPDATE</c> lock (<c>257</c>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong PageLockLength = CompanionLockOffsets.PageLockLength;

    /// <summary>Per-slot table-open read lock base (<c>0x4000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong TableReadLockBase = CompanionLockOffsets.TableReadLockBase;

    /// <summary>Per-slot table-open write-intent lock base (<c>0x5000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong TableWriteIntentLockBase = CompanionLockOffsets.TableWriteIntentLockBase;

    /// <summary>Per-slot <c>dbDenyWrite</c> table lock base (<c>0x6000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong TableDenyWriteLockBase = CompanionLockOffsets.TableDenyWriteLockBase;

    /// <summary>Length in bytes of an ACE 16 <c>dbDenyRead</c> / DDL exclusive table lock (<c>257</c>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong TableExclusiveRangeLength = CompanionLockOffsets.TableExclusiveRangeLength;

    /// <summary>Split-band page threshold (<c>524,288</c>; A-04 §4.3, <c>D-LARGE-4</c>).</summary>
    public const ulong HighBandThresholdPage = CompanionLockOffsets.HighBandThresholdPage;

    /// <summary>Maximum lockable 0-based page number (<c>16,777,215 = 0x00FF_FFFF</c>; A-04 §4.3).</summary>
    public const ulong MaxLockablePageNumber = CompanionLockOffsets.MaxLockablePageNumber;

    /// <summary>Transient exclusive Phase 1 seal coordination mutex (<c>0x6000_0003</c>; A-04 §4.3).</summary>
    public const ulong LargeFileSealMutexOffset = CompanionLockOffsets.LargeFileSealMutexOffset;

    /// <summary>Per-slot CalcDb identity sentinel base (<c>0x6000_0100 + slot</c>; A-04 §4.3).</summary>
    public const ulong CalcDbIdentitySentinelBase = CompanionLockOffsets.CalcDbIdentitySentinelBase;

    /// <summary>64-bit high-band page/row lock base (<c>0x0001_0000_0000</c>; A-04 §4.3).</summary>
    public const ulong PageLockHighBandBase = CompanionLockOffsets.PageLockHighBandBase;

    /// <summary>64-bit high-band table-open read lock base (<c>0x0005_0000_0000</c>; A-04 §4.3).</summary>
    public const ulong TableReadLockHighBandBase = CompanionLockOffsets.TableReadLockHighBandBase;

    /// <summary>64-bit high-band table-open write-intent lock base (<c>0x0007_0000_0000</c>; A-04 §4.3).</summary>
    public const ulong TableWriteIntentLockHighBandBase = CompanionLockOffsets.TableWriteIntentLockHighBandBase;

    /// <summary>64-bit high-band <c>dbDenyWrite</c> table lock base (<c>0x0009_0000_0000</c>; A-04 §4.3).</summary>
    public const ulong TableDenyWriteLockHighBandBase = CompanionLockOffsets.TableDenyWriteLockHighBandBase;

    public const int RecordBytes = CompanionLockOffsets.RecordBytes;
    public const int NameBytes = CompanionLockOffsets.NameBytes;

    /// <summary>The slots a session may take; the observed protocol counts from 1 and has no observed upper bound.</summary>
    public const int MaxSlots = CompanionLockOffsets.MaxSlots;

    private const int MaxSealWaitRetries = 32;

    public static bool IsHighBandPage(ulong pageNumber) =>
        CompanionLockOffsets.IsHighBandPage(pageNumber);

    public static ulong CalcDbIdentitySentinelOffset(int slot) =>
        CompanionLockOffsets.CalcDbIdentitySentinelOffset(slot);

    public static ulong RowLockModeMarkerOffset(int slot) =>
        CompanionLockOffsets.RowLockModeMarkerOffset(slot);

    public static ulong TableReadLockOffset(ulong tableDefPage, int slot) =>
        CompanionLockOffsets.TableReadLockOffset(tableDefPage, slot);

    public static ulong TableWriteIntentLockOffset(ulong tableDefPage, int slot) =>
        CompanionLockOffsets.TableWriteIntentLockOffset(tableDefPage, slot);

    public static ulong TableDenyWriteLockOffset(ulong tableDefPage, int slot) =>
        CompanionLockOffsets.TableDenyWriteLockOffset(tableDefPage, slot);

    public static ulong TableExclusiveRangeOffset(ulong tableDefPage) =>
        CompanionLockOffsets.TableExclusiveRangeOffset(tableDefPage);

    public static ulong PageLockOffset(ulong pageNumber) =>
        CompanionLockOffsets.PageLockOffset(pageNumber);

    public static ulong RowLockOffset(ulong pageNumber, int rowIndex) =>
        CompanionLockOffsets.RowLockOffset(pageNumber, rowIndex);

    private readonly WindowsFile _file;
    private readonly LockReceipt _slotLock;
    private readonly LockReceipt _identitySentinelLock;
    private int _disposed;

    [SupportedOSPlatform("windows")]
    private LockFile(string path, WindowsFile file, int slot, LockReceipt slotLock, LockReceipt identitySentinelLock)
    {
        Path = path;
        _file = file;
        Slot = slot;
        _slotLock = slotLock;
        _identitySentinelLock = identitySentinelLock;
    }

    public string Path { get; }

    /// <summary>The underlying <see cref="WindowsFile"/> handle holding this session's lock-file slot.</summary>
    [SupportedOSPlatform("windows")]
    public WindowsFile File => _file;

    /// <inheritdoc />
    [SupportedOSPlatform("windows")]
    public IPositionedFile BackingFile => _file;

    /// <summary>The slot this session holds, from 1.</summary>
    public int Slot { get; }

    /// <inheritdoc />
    [SupportedOSPlatform("windows")]
    public INativeRangeAdapter CreateRangeAdapter(string targetHandleOwner = "session", bool disposeLockFileWithAdapter = false)
    {
        var adapter = new WindowsNativeRangeAdapter();
        adapter.RegisterLockFile(this, targetHandleOwner, disposeWithAdapter: disposeLockFileWithAdapter);
        return adapter;
    }

    /// <summary>
    /// Companion lock-file path beside <paramref name="databasePath"/> (<c>.ldb</c> for Jet 4 MDB/MDE, <c>.laccdb</c>
    /// for ACE 12+ ACCDB/ACCDE; R-LOCK-2, II-09 §3, BUG-REV-006;
    /// <c>evidence/r-q80-ready-gate/lockfile-extension-mde-accde-and-custom-ext</c> <c>d3d754280a.a1</c>).
    /// Determined strictly by the database file's page-0 format header when the file exists and carries a recognized
    /// Jet 4 or ACE header, falling back to filename extension (<c>.mdb</c>/<c>.mde</c> -&gt; <c>.ldb</c>) otherwise.
    /// </summary>
    public static string PathFor(string databasePath) =>
        PathFor(
            databasePath,
            isJet4: TrySniffIsJet4Header(databasePath, out bool isJet4)
                ? isJet4
                : databasePath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase)
                    || databasePath.EndsWith(".mde", StringComparison.OrdinalIgnoreCase));

    /// <summary>Companion lock-file path beside <paramref name="databasePath"/> for an already-known format.</summary>
    public static string PathFor(string databasePath, bool isJet4) =>
        System.IO.Path.ChangeExtension(databasePath, isJet4 ? ".ldb" : ".laccdb");

    private static bool TrySniffIsJet4Header(string databasePath, out bool isJet4)
    {
        isJet4 = false;
        if (string.IsNullOrEmpty(databasePath) || !System.IO.File.Exists(databasePath))
        {
            return false;
        }
        try
        {
            using var stream = new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[24];
            int total = 0;
            while (total < header.Length)
            {
                int read = stream.Read(header[total..]);
                if (read == 0)
                {
                    return false;
                }
                total += read;
            }
            return CompanionLockOffsets.TrySniffIsJet4Header(header, out isJet4);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Probe the companion lock file for an actively locked slot (<see cref="SlotLockBase"/> + 1..<see cref="MaxSlots"/>)
    /// and return its recorded user and machine name. Returns false if the lock file is absent, unreadable, or stale
    /// (no active OS slot lock held) (R-LOCK-1 EX-OPEN: <c>evidence/r-lock-1-2/accdb-dao-shared-ro-then-dao-excl-rw</c>,
    /// <c>accdb-dao-shared-rw-then-dao-excl-rw</c>, <c>accdb-dao-shared-rw-then-dao-excl-ro</c>).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool TryReadActiveSharedHolder(string databasePath, out string? user, out string? machine)
    {
        user = null;
        machine = null;
        string lockPath = PathFor(databasePath);
        if (!System.IO.File.Exists(lockPath))
        {
            return false;
        }
        OpenResult opened = WindowsFile.Open(lockPath, Admission.SharedReadOnly);
        if (opened.File is not { } file)
        {
            return false;
        }
        using (file)
        {
            ulong extent = file.GetExtent();
            int maxReadableSlots = (int)Math.Min((ulong)MaxSlots, extent / RecordBytes);
            if (maxReadableSlots <= 0)
            {
                return false;
            }
            byte[] slotRecord = new byte[RecordBytes];
            for (int slot = 1; slot <= maxReadableSlots; slot++)
            {
                // Shared fail-immediately probe collides with any live session's exclusive slot lock at SlotLockBase + slot.
                LockReceipt probe = file.Lock(SlotLockBase + (ulong)slot, 1, exclusive: false, failImmediately: true);
                if (probe.Outcome == LockOutcome.Granted)
                {
                    file.Unlock(probe);
                    continue;
                }
                if (probe.Outcome != LockOutcome.Denied)
                {
                    continue;
                }
                TransferReceipt read = file.ReadAt((ulong)((slot - 1) * RecordBytes), slotRecord);
                if (read.Status != TransferStatus.Complete || read.ProvenPrefixBytes < RecordBytes)
                {
                    continue;
                }
                if (TryParseSlotRecord(slotRecord, out user, out machine))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Parse a 64-byte <c>.laccdb</c>/<c>.ldb</c> slot record (32-byte machine + 32-byte user, NUL-terminated Latin1).</summary>
    private static bool TryParseSlotRecord(ReadOnlySpan<byte> slotRecord, out string? user, out string? machine) =>
        CompanionLockOffsets.TryParseSlotRecord(slotRecord, out user, out machine);

    /// <summary>Read the recorded user and machine name at 1-based <paramref name="slot"/> from this open lock file.</summary>
    [SupportedOSPlatform("windows")]
    public bool TryReadSlotRecord(int slot, out string? user, out string? machine)
    {
        user = null;
        machine = null;
        if (Volatile.Read(ref _disposed) != 0 || slot < 1 || slot > MaxSlots)
        {
            return false;
        }
        byte[] slotRecord = new byte[RecordBytes];
        TransferReceipt read = _file.ReadAt((ulong)((slot - 1) * RecordBytes), slotRecord);
        return read.Status == TransferStatus.Complete
            && read.ProvenPrefixBytes >= RecordBytes
            && TryParseSlotRecord(slotRecord, out user, out machine);
    }

    /// <summary>
    /// Probe the companion lock file for another actively locked session slot (skipping <see cref="Slot"/>)
    /// and return its recorded user and machine name (<c>evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb</c>).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public bool TryReadOtherActiveHolder(out string? user, out string? machine)
    {
        user = null;
        machine = null;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }
        ulong extent = _file.GetExtent();
        int maxReadableSlots = (int)Math.Min((ulong)MaxSlots, extent / RecordBytes);
        for (int slot = 1; slot <= maxReadableSlots; slot++)
        {
            if (slot == Slot)
            {
                continue;
            }
            LockReceipt probe = _file.Lock(SlotLockBase + (ulong)slot, 1, exclusive: false, failImmediately: true);
            if (probe.Outcome == LockOutcome.Granted)
            {
                _file.Unlock(probe);
                continue;
            }
            if (probe.Outcome == LockOutcome.Denied && TryReadSlotRecord(slot, out user, out machine))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Probe per-slot table open locks on <paramref name="tableDefPage"/> (skipping <see cref="Slot"/>) to identify
    /// the peer session holding that table open for DAO <c>3262</c> attribution.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public bool TryFindTableLockHolder(ulong tableDefPage, out string? user, out string? machine)
    {
        user = null;
        machine = null;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }
        ulong extent = _file.GetExtent();
        int maxReadableSlots = (int)Math.Min((ulong)MaxSlots, extent / RecordBytes);
        // Probe strongest table lock band first (0x6000 dbDenyWrite -> 0x5000 write-intent -> 0x4000 read-open)
        // so a peer holding dbDenyWrite or RW open is never masked by a lower-slot read-only reader (II-09 §20).
        for (int band = 0; band < 3; band++)
        {
            for (int slot = 1; slot <= maxReadableSlots; slot++)
            {
                if (slot == Slot)
                {
                    continue;
                }
                ulong offset = band switch
                {
                    0 => TableDenyWriteLockOffset(tableDefPage, slot),
                    1 => TableWriteIntentLockOffset(tableDefPage, slot),
                    _ => TableReadLockOffset(tableDefPage, slot),
                };
                LockReceipt probe = _file.Lock(offset, 1, exclusive: true, failImmediately: true);
                if (probe.Outcome == LockOutcome.Granted)
                {
                    _file.Unlock(probe);
                    continue;
                }
                if (probe.Outcome == LockOutcome.Denied && TryReadSlotRecord(slot, out user, out machine))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <inheritdoc />
    [SupportedOSPlatform("windows")]
    public bool IsSlotHeldByCalcDb(int slot)
    {
        if (Volatile.Read(ref _disposed) != 0 || slot < 1 || slot > MaxSlots)
        {
            return false;
        }
        if (slot == Slot)
        {
            return true;
        }
        ulong offset = CalcDbIdentitySentinelOffset(slot);
        LockReceipt probe = _file.Lock(offset, 1, exclusive: false, failImmediately: true);
        if (probe.Outcome == LockOutcome.Granted)
        {
            _file.Unlock(probe);
            return false;
        }
        return probe.Outcome == LockOutcome.Denied;
    }

    /// <summary>
    /// Delete an orphaned companion <c>.laccdb</c>/<c>.ldb</c> lock file beside <paramref name="databasePath"/>
    /// only when it exists and no other handle has it open (verified via <see cref="Admission.Exclusive"/>),
    /// never disturbing a lock file held by a live session or marked read-only
    /// (R-CRASH-1 CRASH-KILL: <c>evidence/r-crash-1-kill/accdb-kill-addnew-pending-compact-first</c>,
    /// <c>mdb-kill-addnew-pending-compact-first</c>, <c>accdb-kill-txn-uncommitted-compact-first</c>,
    /// <c>mdb-kill-txn-uncommitted-compact-first</c>).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void TryDeleteOrphaned(string databasePath)
    {
        string lockPath = PathFor(databasePath);
        if (!System.IO.File.Exists(lockPath))
        {
            return;
        }
        OpenResult opened = WindowsFile.Open(lockPath, Admission.Exclusive);
        if (opened.File is not { } file)
        {
            return;
        }
        file.Dispose();
        try
        {
            System.IO.File.Delete(lockPath);
        }
        catch (IOException)
        {
            // Another opener raced between close and delete: keep their lock file.
        }
        catch (UnauthorizedAccessException)
        {
            // Read-only lock file or directory ACL: leave in place.
        }
    }

    /// <summary>
    /// Join the database's lock file: open or create it, wait briefly across any transient Phase 1
    /// <c>0x6000_0003</c> seal serialization, take the first slot whose CalcDb identity sentinel
    /// (<c>0x6000_0100 + slot</c>) and ACE slot byte (<c>0x1000_0000 + slot</c>) are both free (acquiring the
    /// identity sentinel BEFORE the slot lock per A-04 §4.3), and write this session's record there.
    /// Null with the Win32 error when the file cannot be opened or written, or no slot is free.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static LockFile? Join(string databasePath, string computerName, string userName, out int? nativeError)
    {
        nativeError = null;
        string path = PathFor(databasePath);
        OpenResult opened = WindowsFile.OpenOrCreate(path, Admission.SharedReadWrite);
        if (opened.File is not { } file)
        {
            nativeError = opened.NativeError;
            return null;
        }

        // A-04 §4.3, T-LARGE-18: bounded retry across transient Phase 1 0x6000_0003 seal serialization.
        for (int waitAttempt = 0; waitAttempt < MaxSealWaitRetries; waitAttempt++)
        {
            LockReceipt sealProbe = file.Lock(LargeFileSealMutexOffset, 1, exclusive: false, failImmediately: true);
            if (sealProbe.Outcome == LockOutcome.Granted)
            {
                file.Unlock(sealProbe);
                break;
            }
            if (sealProbe.Outcome != LockOutcome.Denied)
            {
                break;
            }
            if (waitAttempt < 4)
            {
                Thread.Yield();
            }
            else
            {
                Thread.Sleep(1);
            }
        }

        for (int slot = 1; slot <= MaxSlots; slot++)
        {
            // A-04 §4.3: acquire per-slot CalcDb identity sentinel (0x6000_0100 + slot) BEFORE slot lock (0x1000_0000 + slot).
            LockReceipt identityReceipt = file.Lock(CalcDbIdentitySentinelOffset(slot), 1, exclusive: true, failImmediately: true);
            if (identityReceipt.Outcome != LockOutcome.Granted)
            {
                continue;
            }
            LockReceipt receipt = file.Lock(SlotLockBase + (ulong)slot, 1, exclusive: true, failImmediately: true);
            if (receipt.Outcome != LockOutcome.Granted)
            {
                file.Unlock(identityReceipt);
                continue;
            }
            byte[] record = Record(computerName, userName);
            TransferReceipt written = file.WriteAt((ulong)((slot - 1) * RecordBytes), record);
            if (written.Status != TransferStatus.Complete)
            {
                // Strict unlock order (A-04 §4.3): unlock 0x1000_0000 + slot BEFORE 0x6000_0100 + slot.
                file.Unlock(receipt);
                file.Unlock(identityReceipt);
                file.Dispose();
                nativeError = written.NativeError ?? -1;
                return null;
            }
            return new LockFile(path, file, slot, receipt, identityReceipt);
        }
        file.Dispose();
        nativeError = -1;
        return null;
    }

    /// <summary>The 64-byte record: two NUL-terminated ANSI names, each space-padded to 32 bytes (longer names are cut).</summary>
    public static byte[] Record(string computerName, string userName) =>
        CompanionLockOffsets.EncodeSlotRecord(computerName, userName);

    /// <summary>
    /// Leave: release the slot lock BEFORE the per-slot CalcDb identity sentinel (strict A-04 §4.3 / T-LARGE-18
    /// unlock order) and close; when no other slot is held, delete the file, as the last ACE session does.
    /// A file that cannot be deleted (another opener holds it) is left in place.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _file.Unlock(_slotLock);
        _file.Unlock(_identitySentinelLock);
        bool othersHold = false;
        for (int slot = 1; slot <= MaxSlots && !othersHold; slot++)
        {
            LockReceipt probe = _file.Lock(SlotLockBase + (ulong)slot, 1, exclusive: true, failImmediately: true);
            if (probe.Outcome == LockOutcome.Granted)
            {
                _file.Unlock(probe);
            }
            else
            {
                othersHold = true;
            }
        }
        _file.Dispose();
        if (!othersHold)
        {
            try
            {
                System.IO.File.Delete(Path);
            }
            catch (IOException)
            {
                // Another session opened the file between the check and the delete: it stays, as theirs.
            }
            catch (UnauthorizedAccessException)
            {
                // A read-only lock file or folder: left in place (T-LOCK-11, EX-PERM).
            }
        }
    }
}
