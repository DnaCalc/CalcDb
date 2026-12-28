using System.Globalization;
using System.Runtime.InteropServices;

namespace CalcDb.Storage.Linux;

/// <summary>
/// Linux Open File Description (<c>F_OFD_SETLK</c>/<c>F_OFD_GETLK</c>) implementation of the ACE <c>.laccdb</c>/<c>.ldb</c>
/// companion lock-file slot protocol (W-10/native-readers-only, W-11/W-12, II-09 §§3, 20–28; mirrors
/// <c>CalcDb.Storage.Windows.LockFile</c>):
/// <list type="bullet">
///   <item>Companion path beside the database: <c>.ldb</c> for Jet 4 MDB/MDE, <c>.laccdb</c> for ACE 12+ ACCDB/ACCDE
///     (sniffed from the database file's page-0 header when readable, else extension fallback).</item>
///   <item>64-byte slot record at <c>(slot - 1) * 64</c>: 32-byte machine name + 32-byte user name, each NUL-terminated
///     Latin1 and space-padded to 32 bytes.</item>
///   <item>One-byte exclusive OFD lock at <see cref="SlotLockBase"/> + <c>slot</c> (<c>1..255</c>), lowest free slot
///     reused when a prior session departs; departed records remain in the file until overwritten.</item>
///   <item>On <see cref="Dispose"/>, acquires an exclusive sentinel+all-slots OFD lock covering
///     <c>[SlotLockBase, SlotLockBase + MaxSlots + 1)</c> and verifies path inode identity before unlinking so a
///     departing holder never deletes an active peer's lock file under POSIX <c>unlink(2)</c> semantics.</item>
/// </list>
/// </summary>
public sealed class PosixLockFile : ICompanionLockFile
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

    /// <summary>Per-slot table-open read lock base (<c>0x4000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>; mirrors Windows <c>LockFile</c>).</summary>
    public const ulong TableReadLockBase = CompanionLockOffsets.TableReadLockBase;

    /// <summary>Per-slot table-open write-intent lock base (<c>0x5000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>; mirrors Windows <c>LockFile</c>).</summary>
    public const ulong TableWriteIntentLockBase = CompanionLockOffsets.TableWriteIntentLockBase;

    /// <summary>Per-slot <c>dbDenyWrite</c> table lock base (<c>0x6000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>; mirrors Windows <c>LockFile</c>).</summary>
    public const ulong TableDenyWriteLockBase = CompanionLockOffsets.TableDenyWriteLockBase;

    /// <summary>Length in bytes of an ACE 16 <c>dbDenyRead</c> / DDL exclusive table lock (<c>257</c>; mirrors Windows <c>LockFile</c>).</summary>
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

    /// <summary>The slots a session may take (1-based, 1..255, matching Windows <c>LockFile.MaxSlots</c>).</summary>
    public const int MaxSlots = CompanionLockOffsets.MaxSlots;

    private const int MaxJoinRetries = 64;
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

    private readonly PosixFile _file;
    private readonly PosixLockReceipt _slotLock;
    private readonly PosixLockReceipt _identitySentinelLock;
    private int _disposed;

    private PosixLockFile(string path, PosixFile file, int slot, PosixLockReceipt slotLock, PosixLockReceipt identitySentinelLock)
    {
        Path = path;
        _file = file;
        Slot = slot;
        _slotLock = slotLock;
        _identitySentinelLock = identitySentinelLock;
    }

    public string Path { get; }

    /// <summary>The underlying <see cref="PosixFile"/> descriptor holding this session's OFD lock-file slot.</summary>
    public PosixFile File => _file;

    /// <inheritdoc />
    public IPositionedFile BackingFile => _file;

    /// <summary>The slot this session holds, from 1.</summary>
    public int Slot { get; }

    /// <inheritdoc />
    public INativeRangeAdapter CreateRangeAdapter(string targetHandleOwner = "session", bool disposeLockFileWithAdapter = false)
    {
        var adapter = new PosixNativeRangeAdapter();
        adapter.RegisterLockFile(this, targetHandleOwner, disposeWithAdapter: disposeLockFileWithAdapter);
        return adapter;
    }

    /// <summary>
    /// Companion lock-file path beside <paramref name="databasePath"/> (<c>.ldb</c> for Jet 4 MDB/MDE, <c>.laccdb</c>
    /// for ACE 12+ ACCDB/ACCDE; R-LOCK-2, II-09 §3, BUG-REV-006;
    /// <c>evidence/r-q80-ready-gate/lockfile-extension-mde-accde-and-custom-ext</c> <c>d3d754280a.a1</c>).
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
    /// and return its recorded user and machine name. Returns false if the lock file is absent, unreadable, or stale.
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
        PosixOpenResult opened = PosixFile.Open(lockPath, PosixAdmission.SharedReadOnly);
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
                // Shared fail-immediately OFD probe (F_RDLCK on O_RDONLY) collides with any live exclusive slot lock.
                PosixLockReceipt probe = file.TryLock(SlotLockBase + (ulong)slot, 1, exclusive: false, wait: false);
                if (probe.Outcome == PosixLockOutcome.Granted)
                {
                    file.Unlock(probe);
                    continue;
                }
                if (probe.Outcome != PosixLockOutcome.Denied)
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
    public static bool TryParseSlotRecord(ReadOnlySpan<byte> slotRecord, out string? user, out string? machine) =>
        CompanionLockOffsets.TryParseSlotRecord(slotRecord, out user, out machine);

    /// <summary>Read the recorded user and machine name at 1-based <paramref name="slot"/> from this open lock file.</summary>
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
    /// and return its recorded user and machine name.
    /// </summary>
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
            PosixLockReceipt probe = _file.TryLock(SlotLockBase + (ulong)slot, 1, exclusive: false, wait: false);
            if (probe.Outcome == PosixLockOutcome.Granted)
            {
                _file.Unlock(probe);
                continue;
            }
            if (probe.Outcome == PosixLockOutcome.Denied && TryReadSlotRecord(slot, out user, out machine))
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
                PosixLockReceipt probe = _file.TryLock(offset, 1, exclusive: true, wait: false);
                if (probe.Outcome == PosixLockOutcome.Granted)
                {
                    _file.Unlock(probe);
                    continue;
                }
                if (probe.Outcome == PosixLockOutcome.Denied && TryReadSlotRecord(slot, out user, out machine))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <inheritdoc />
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
        PosixLockReceipt probe = _file.TryLock(offset, 1, exclusive: false, wait: false);
        if (probe.Outcome == PosixLockOutcome.Granted)
        {
            _file.Unlock(probe);
            return false;
        }
        return probe.Outcome == PosixLockOutcome.Denied;
    }

    /// <summary>
    /// Delete an orphaned companion <c>.laccdb</c>/<c>.ldb</c> lock file beside <paramref name="databasePath"/>
    /// only when it exists and no live OFD holder owns any admission or slot lock on it.
    /// </summary>
    public static void TryDeleteOrphaned(string databasePath)
    {
        string lockPath = PathFor(databasePath);
        if (!System.IO.File.Exists(lockPath))
        {
            return;
        }
        _ = TryDeleteOrphanedCore(
            lockPath,
            static path => PosixFile.Open(path, PosixAdmission.Exclusive),
            statForTest: null,
            System.IO.File.Delete);
    }

    internal static bool TryDeleteOrphanedCore(
        string lockPath,
        Func<string, PosixOpenResult> openExclusive,
        PathStatForTestDelegate? statForTest,
        Action<string> deletePath)
    {
        PosixOpenResult opened = openExclusive(lockPath);
        if (opened.File is not { } file)
        {
            return false;
        }
        using (file)
        {
            PosixLockReceipt sentinel = file.TryLock(SlotLockBase, (ulong)(MaxSlots + 1), exclusive: true, wait: false);
            if (sentinel.Outcome != PosixLockOutcome.Granted)
            {
                return false;
            }
            try
            {
                // Verify the path on disk still resolves to this exact inode while we hold the sentinel+all-slots
                // exclusive OFD lock, matching Dispose() so we never unlink a live newly-created lock file.
                // PathMatchesInode opens O_RDONLY|O_CLOEXEC and calls fstat directly with zero PosixAdmission locks
                // so it never conflicts with our own PosixAdmission.Exclusive sentinel lock.
                if (PathMatchesInode(lockPath, file.Identity, statForTest))
                {
                    try
                    {
                        deletePath(lockPath);
                        return true;
                    }
                    catch (IOException)
                    {
                        // Another opener raced or directory prevented deletion: keep file.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Read-only directory ACL: leave in place.
                    }
                }
                return false;
            }
            finally
            {
                file.Unlock(sentinel);
            }
        }
    }

    /// <summary>
    /// Join the database's lock file: open or create it, take the lowest free slot (<c>1..255</c>), verify the path
    /// still resolves to the locked inode (preventing Linux <c>unlink</c> races against a concurrent last-holder
    /// <see cref="Dispose"/>), and write this session's 64-byte record at <c>(slot - 1) * 64</c>.
    /// </summary>
    public static PosixLockFile? Join(string databasePath, string computerName, string userName, out int? nativeError)
    {
        nativeError = null;
        string path = PathFor(databasePath);

        for (int attempt = 0; attempt < MaxJoinRetries; attempt++)
        {
            PosixOpenResult opened = PosixFile.OpenOrCreate(path, PosixAdmission.SharedReadWrite);
            if (opened.File is not { } file)
            {
                nativeError = opened.NativeError;
                return null;
            }

            bool unlinkedRace = false;
            bool hardError = false;
            int? hardErrno = null;

            // Fast-path sentinel probe: if a departing last holder currently owns the exclusive Dispose/orphan
            // sentinel at SlotLockBase, avoid scanning all 255 slots and retry after backoff.
            PosixLockReceipt initialSentinel = file.TryLock(SlotLockBase, 1, exclusive: false, wait: false);
            if (initialSentinel.Outcome == PosixLockOutcome.Granted)
            {
                file.Unlock(initialSentinel);
            }
            else if (initialSentinel.Outcome == PosixLockOutcome.Denied)
            {
                unlinkedRace = true;
            }
            else
            {
                hardError = true;
                hardErrno = initialSentinel.NativeError ?? -1;
            }

            if (!unlinkedRace && !hardError)
            {
                // A-04 §4.3, T-LARGE-18: bounded retry across transient Phase 1 0x6000_0003 seal serialization.
                for (int waitAttempt = 0; waitAttempt < MaxSealWaitRetries; waitAttempt++)
                {
                    PosixLockReceipt sealProbe = file.TryLock(LargeFileSealMutexOffset, 1, exclusive: false, wait: false);
                    if (sealProbe.Outcome == PosixLockOutcome.Granted)
                    {
                        file.Unlock(sealProbe);
                        break;
                    }
                    if (sealProbe.Outcome != PosixLockOutcome.Denied)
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
                    PosixLockReceipt identityReceipt = file.TryLock(CalcDbIdentitySentinelOffset(slot), 1, exclusive: true, wait: false);
                    if (identityReceipt.Outcome == PosixLockOutcome.Denied)
                    {
                        continue;
                    }
                    if (identityReceipt.Outcome != PosixLockOutcome.Granted)
                    {
                        hardError = true;
                        hardErrno = identityReceipt.NativeError ?? -1;
                        break;
                    }

                    PosixLockReceipt receipt = file.TryLock(SlotLockBase + (ulong)slot, 1, exclusive: true, wait: false);
                    if (receipt.Outcome == PosixLockOutcome.Denied)
                    {
                        file.Unlock(identityReceipt);
                        continue;
                    }
                    if (receipt.Outcome != PosixLockOutcome.Granted)
                    {
                        file.Unlock(identityReceipt);
                        hardError = true;
                        hardErrno = receipt.NativeError ?? -1;
                        break;
                    }

                    // Verify the path on disk still resolves to this exact inode while we hold our slot lock;
                    // once confirmed, no concurrent PosixLockFile.Dispose can acquire [SlotLockBase, MaxSlots + 1) to unlink it.
                    if (!PathMatchesInode(path, file.Identity))
                    {
                        file.Unlock(receipt);
                        file.Unlock(identityReceipt);
                        unlinkedRace = true;
                        break;
                    }

                    byte[] record = Record(computerName, userName);
                    TransferReceipt written = file.WriteAt((ulong)((slot - 1) * RecordBytes), record);
                    if (written.Status != TransferStatus.Complete || written.ProvenPrefixBytes < RecordBytes)
                    {
                        // Strict unlock order (A-04 §4.3): unlock 0x1000_0000 + slot BEFORE 0x6000_0100 + slot.
                        file.Unlock(receipt);
                        file.Unlock(identityReceipt);
                        file.Dispose();
                        nativeError = written.NativeError ?? -1;
                        return null;
                    }
                    return new PosixLockFile(path, file, slot, receipt, identityReceipt);
                }
            }

            if (hardError)
            {
                file.Dispose();
                nativeError = hardErrno;
                return null;
            }

            if (!unlinkedRace)
            {
                // If SlotLockBase (the Dispose unlink sentinel) became locked mid-scan, a departing last holder is
                // currently unlinking this inode; retry on the path rather than reporting all 255 slots full.
                PosixLockReceipt sentinelProbe = file.TryLock(SlotLockBase, 1, exclusive: false, wait: false);
                if (sentinelProbe.Outcome == PosixLockOutcome.Granted)
                {
                    file.Unlock(sentinelProbe);
                }
                else if (sentinelProbe.Outcome == PosixLockOutcome.Denied)
                {
                    unlinkedRace = true;
                }
            }

            file.Dispose();
            if (!unlinkedRace)
            {
                nativeError = -1;
                return null;
            }

            if (attempt < 4)
            {
                Thread.Yield();
            }
            else
            {
                Thread.Sleep(1);
            }
        }

        nativeError = LinuxErrno.Eagain;
        return null;
    }

    /// <summary>The 64-byte record: two NUL-terminated ANSI names, each space-padded to 32 bytes (longer names are cut).</summary>
    public static byte[] Record(string computerName, string userName) =>
        CompanionLockOffsets.EncodeSlotRecord(computerName, userName);

    internal delegate bool PathStatForTestDelegate(string path, out LinuxStatInfo stat);

    /// <summary>
    /// Verify that <paramref name="path"/> currently resolves to the same <c>(st_dev, st_ino)</c> as
    /// <paramref name="expectedIdentity"/> by opening <c>O_RDONLY | O_CLOEXEC</c> and calling <c>fstat(2)</c>
    /// directly without acquiring any <see cref="PosixAdmission"/> OFD locks (so callers holding
    /// <see cref="PosixAdmission.Exclusive"/> never self-conflict on <see cref="PosixFile.ExclusiveGateOffset"/>).
    /// </summary>
    internal static bool PathMatchesInode(
        string path,
        FileIdentity expectedIdentity,
        PathStatForTestDelegate? statForTest = null)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0'))
        {
            return false;
        }

        LinuxStatInfo stat;
        if (statForTest is not null)
        {
            if (!statForTest(path, out stat))
            {
                return false;
            }
        }
        else if (!TryReadPathStatNoLock(path, out stat))
        {
            return false;
        }

        var actualIdentity = new FileIdentity(
            stat.Device.ToString("x16", CultureInfo.InvariantCulture),
            stat.Inode.ToString("x16", CultureInfo.InvariantCulture),
            "posix-dev-ino");
        return actualIdentity == expectedIdentity;
    }

    private static bool TryReadPathStatNoLock(string path, out LinuxStatInfo stat)
    {
        stat = default;
        if (!OperatingSystem.IsLinux() || !LinuxStatLayout.IsSupportedArchitecture(RuntimeInformation.ProcessArchitecture))
        {
            return false;
        }

        int fd;
        while (true)
        {
            fd = LinuxLibc.Open(path, LinuxAbi.ORdonly | LinuxAbi.OCloexec, 0u);
            if (fd >= 0)
            {
                break;
            }
            int err = Marshal.GetLastPInvokeError();
            if (err == LinuxErrno.Eintr)
            {
                continue;
            }
            return false;
        }

        try
        {
            return LinuxLibc.ReadStat(fd, out stat, out _) == 0;
        }
        finally
        {
            // Per Linux close(2), close always releases the fd even on EINTR and must never be retried.
            _ = LinuxLibc.Close(fd);
        }
    }

    /// <summary>
    /// Leave: release the slot lock; when an exclusive sentinel+all-slots OFD probe proves no other holder exists on
    /// this inode and the path still points to this inode, unlink the companion file while holding that lock, then close.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Strict unlock order (A-04 §4.3, T-LARGE-18): unlock 0x1000_0000 + slot BEFORE 0x6000_0100 + slot.
        _file.Unlock(_slotLock);
        _file.Unlock(_identitySentinelLock);
        PosixLockReceipt allSlots = _file.TryLock(SlotLockBase, (ulong)(MaxSlots + 1), exclusive: true, wait: false);
        if (allSlots.Outcome == PosixLockOutcome.Granted)
        {
            try
            {
                if (PathMatchesInode(Path, _file.Identity))
                {
                    try
                    {
                        System.IO.File.Delete(Path);
                    }
                    catch (IOException)
                    {
                        // Concurrent deletion or filesystem restriction: leave cleanly.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Read-only folder ACL: leave in place (T-LOCK-11, EX-PERM).
                    }
                }
            }
            finally
            {
                _file.Unlock(allSlots);
            }
        }

        _file.Dispose();
    }
}
