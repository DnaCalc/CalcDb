using System.Text;

namespace CalcDb.Storage.Windows;

/// <summary>
/// The lock-file slot protocol as ACE uses it for shared sessions (W-10/native-readers-only; R-LOCK-2 RO-NATIVE and
/// RO-PAIR, observed in w-10-readers-only/lock-ranges-shared-readonly and lock-ranges-two-readers): the companion
/// file is the database name with <c>.laccdb</c> (ACCDB) or <c>.ldb</c> (MDB) beside it; a session holds a one-byte
/// lock at <see cref="SlotLockBase"/> + n for its slot n (from 1) and writes its 64-byte record at (n - 1) * 64: the
/// computer name and the user name, each a NUL-terminated ANSI string space-padded to 32 bytes. A departed session's
/// record stays and its slot is reused once its lock byte is free; the last session to leave deletes the file.
/// Exclusive opens use no lock file (R-LOCK-1 EX-PROBE). The database file itself carries no byte-range locks.
/// Not yet: the table and page locks a recordset adds (0x40005401 and 0x50005401 for a table-type recordset, one
/// observation), the MDB form (unobserved), and folder permissions (T-LOCK-11).
/// </summary>
public sealed class LockFile : IDisposable
{
    public const ulong SlotLockBase = 0x1000_0000;
    public const int RecordBytes = 64;
    public const int NameBytes = 32;

    /// <summary>The slots a session may take; the observed protocol counts from 1 and has no observed upper bound.</summary>
    public const int MaxSlots = 255;

    private readonly WindowsFile _file;
    private readonly LockReceipt _slotLock;
    private int _disposed;

    private LockFile(string path, WindowsFile file, int slot, LockReceipt slotLock)
    {
        Path = path;
        _file = file;
        Slot = slot;
        _slotLock = slotLock;
    }

    public string Path { get; }

    /// <summary>The underlying <see cref="WindowsFile"/> handle holding this session's lock-file slot.</summary>
    public WindowsFile File => _file;

    /// <summary>The slot this session holds, from 1.</summary>
    public int Slot { get; }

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
            if (!header[..4].SequenceEqual("\0\x01\0\0"u8))
            {
                return false;
            }
            ReadOnlySpan<byte> signature = header.Slice(4, 16);
            byte version = header[20];
            if (signature.SequenceEqual("Standard Jet DB\0"u8) && version == 1)
            {
                isJet4 = true;
                return true;
            }
            if (signature.SequenceEqual("Standard ACE DB\0"u8) && version is 2 or 3 or 5 or 6)
            {
                isJet4 = false;
                return true;
            }
            return false;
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
                if (slotRecord[0] == 0)
                {
                    continue;
                }
                int machineEnd = Array.IndexOf(slotRecord, (byte)0, 0, NameBytes);
                int userEnd = Array.IndexOf(slotRecord, (byte)0, NameBytes, NameBytes);
                string m = Encoding.Latin1.GetString(slotRecord, 0, machineEnd < 0 ? NameBytes : machineEnd).Trim();
                string u = Encoding.Latin1.GetString(slotRecord, NameBytes, userEnd < 0 ? NameBytes : userEnd - NameBytes).Trim();
                if (m.Length > 0 && u.Length > 0)
                {
                    machine = m;
                    user = u;
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Delete an orphaned companion <c>.laccdb</c>/<c>.ldb</c> lock file beside <paramref name="databasePath"/>
    /// only when it exists and no other handle has it open (verified via <see cref="Admission.Exclusive"/>),
    /// never disturbing a lock file held by a live session or marked read-only
    /// (R-CRASH-1 CRASH-KILL: <c>evidence/r-crash-1-kill/accdb-kill-addnew-pending-compact-first</c>,
    /// <c>mdb-kill-addnew-pending-compact-first</c>, <c>accdb-kill-txn-uncommitted-compact-first</c>,
    /// <c>mdb-kill-txn-uncommitted-compact-first</c>).
    /// </summary>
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
    /// Join the database's lock file: open or create it, take the first slot whose lock byte is free, and write this
    /// session's record there. Null with the Win32 error when the file cannot be opened or written, or no slot is free.
    /// </summary>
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
        for (int slot = 1; slot <= MaxSlots; slot++)
        {
            LockReceipt receipt = file.Lock(SlotLockBase + (ulong)slot, 1, exclusive: true, failImmediately: true);
            if (receipt.Outcome != LockOutcome.Granted)
            {
                continue;
            }
            byte[] record = Record(computerName, userName);
            TransferReceipt written = file.WriteAt((ulong)((slot - 1) * RecordBytes), record);
            if (written.Status != TransferStatus.Complete)
            {
                file.Unlock(receipt);
                file.Dispose();
                nativeError = written.NativeError ?? -1;
                return null;
            }
            return new LockFile(path, file, slot, receipt);
        }
        file.Dispose();
        nativeError = -1;
        return null;
    }

    /// <summary>The 64-byte record: two NUL-terminated ANSI names, each space-padded to 32 bytes (longer names are cut).</summary>
    public static byte[] Record(string computerName, string userName)
    {
        byte[] record = new byte[RecordBytes];
        Array.Fill(record, (byte)' ');
        Field(record.AsSpan(0, NameBytes), computerName);
        Field(record.AsSpan(NameBytes, NameBytes), userName);
        return record;
    }

    private static void Field(Span<byte> field, string name)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(name);
        int n = Math.Min(bytes.Length, field.Length - 1);
        bytes.AsSpan(0, n).CopyTo(field);
        field[n] = 0;
    }

    /// <summary>
    /// Leave: release the slot lock and close; when no other slot is held, delete the file, as the last ACE session does.
    /// A file that cannot be deleted (another opener holds it) is left in place.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _file.Unlock(_slotLock);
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
