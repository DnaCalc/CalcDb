using System.Text;

namespace CalcDb.Storage;

/// <summary>
/// Shared byte-range offset constants, 64-byte slot record codec, and layout helpers for the companion
/// <c>.laccdb</c>/<c>.ldb</c> lock-file protocol (<c>W-10/native-readers-only</c>, <c>W-11</c>, <c>W-12/portable-companion-session</c>;
/// <c>II-09 §§3, 20–28</c>; <c>H-01</c>). Shared by both <c>CalcDb.Storage.Windows.LockFile</c> and
/// <c>CalcDb.Storage.Linux.PosixLockFile</c> so Windows and Linux encodings never drift.
/// </summary>
public static class CompanionLockOffsets
{
    /// <summary>1-byte per-slot session lock base (<see cref="SlotLockBase"/> + slot, 1-based; <c>evidence/w-10-readers-only/lock-ranges-shared-readonly</c>).</summary>
    public const ulong SlotLockBase = 0x1000_0000;

    /// <summary>
    /// CalcDb-to-CalcDb multi-process per-page edit/write lock base (<see cref="PageLockBase"/> + pageNumber, 1 byte
    /// exclusive; <c>W-12</c>). Mixed CalcDb+ACE co-access page-lock ranges remain Open (<c>II-09 §20</c>).
    /// </summary>
    public const ulong PageLockBase = 0x2000_0000;

    /// <summary>CalcDb-to-CalcDb multi-process per-row edit lock base (<see cref="RowLockBase"/> + (pageNumber &lt;&lt; 9) + rowSlot).</summary>
    public const ulong RowLockBase = 0x3000_0000;

    /// <summary>
    /// Per-slot table-open read lock base (<c>0x4000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>), matching the single ACCDB
    /// slot-1 page-42 observation (<c>0x40005401+1</c>) in <c>evidence/w-10-readers-only/lock-ranges-shared-readonly</c>
    /// (<c>34110f93a8.a1</c> event 15) and used for CalcDb-to-CalcDb multi-process coordination.
    /// </summary>
    public const ulong TableReadLockBase = 0x4000_0000;

    /// <summary>
    /// Per-slot table-open write-intent lock base (<c>0x5000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>), matching the single
    /// ACCDB slot-1 page-42 observation (<c>0x50005401+1</c>) in <c>evidence/w-10-readers-only/lock-ranges-shared-readonly</c>
    /// (<c>34110f93a8.a1</c> event 15) and used for CalcDb-to-CalcDb multi-process coordination.
    /// </summary>
    public const ulong TableWriteIntentLockBase = 0x5000_0000;

    /// <summary>Bytes per companion lock-file session record (32-byte machine + 32-byte user).</summary>
    public const int RecordBytes = 64;

    /// <summary>Bytes per NUL-terminated Latin1 name field inside a 64-byte slot record.</summary>
    public const int NameBytes = 32;

    /// <summary>Maximum 1-based companion lock-file session slot (<c>1..255</c>).</summary>
    public const int MaxSlots = 255;

    public static ulong SlotLockOffset(int slot) =>
        checked(SlotLockBase + (ulong)slot);

    public static ulong PageLockOffset(ulong pageNumber) =>
        checked(PageLockBase + pageNumber);

    public static ulong RowLockOffset(ulong pageNumber, int rowSlot) =>
        checked(RowLockBase + (pageNumber << 9) + (ulong)(uint)rowSlot);

    public static ulong TableReadLockOffset(ulong tableDefPage, int slot) =>
        checked(TableReadLockBase + (tableDefPage << 9) + (ulong)slot);

    public static ulong TableWriteIntentLockOffset(ulong tableDefPage, int slot) =>
        checked(TableWriteIntentLockBase + (tableDefPage << 9) + (ulong)slot);

    public static ulong TableExclusiveRangeOffset(ulong tableDefPage) =>
        checked(TableReadLockBase + (tableDefPage << 9) + 1UL);

    public static ulong TableWriteIntentExclusiveRangeOffset(ulong tableDefPage) =>
        checked(TableWriteIntentLockBase + (tableDefPage << 9) + 1UL);

    /// <summary>Encode the 64-byte slot record: two NUL-terminated Latin1 names, each space-padded to 32 bytes (longer names truncated to 31 bytes).</summary>
    public static byte[] EncodeSlotRecord(string computerName, string userName)
    {
        byte[] record = new byte[RecordBytes];
        Array.Fill(record, (byte)' ');
        WriteNameField(record.AsSpan(0, NameBytes), computerName);
        WriteNameField(record.AsSpan(NameBytes, NameBytes), userName);
        return record;
    }

    /// <summary>Parse a 64-byte <c>.laccdb</c>/<c>.ldb</c> slot record (32-byte machine + 32-byte user, NUL-terminated Latin1).</summary>
    public static bool TryParseSlotRecord(ReadOnlySpan<byte> slotRecord, out string? user, out string? machine)
    {
        user = null;
        machine = null;
        if (slotRecord.Length < RecordBytes || slotRecord[0] == 0)
        {
            return false;
        }
        int machineEnd = slotRecord[..NameBytes].IndexOf((byte)0);
        int userEnd = slotRecord.Slice(NameBytes, NameBytes).IndexOf((byte)0);
        string m = Encoding.Latin1.GetString(slotRecord[..(machineEnd < 0 ? NameBytes : machineEnd)]).Trim();
        string u = Encoding.Latin1.GetString(slotRecord.Slice(NameBytes, userEnd < 0 ? NameBytes : userEnd)).Trim();
        if (m.Length > 0 && u.Length > 0)
        {
            machine = m;
            user = u;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Inspect the first 24 bytes of a database page-0 header to classify Jet 4 MDB/MDE (<c>isJet4 = true</c>)
    /// versus ACE 12+ ACCDB/ACCDE (<c>isJet4 = false</c>) (<c>R-LOCK-2</c>, <c>II-09 §3</c>, <c>BUG-REV-006</c>;
    /// <c>evidence/r-q80-ready-gate/lockfile-extension-mde-accde-and-custom-ext</c> <c>d3d754280a.a1</c>).
    /// </summary>
    public static bool TrySniffIsJet4Header(ReadOnlySpan<byte> headerBytes, out bool isJet4)
    {
        isJet4 = false;
        if (headerBytes.Length < 21 || !headerBytes[..4].SequenceEqual("\0\x01\0\0"u8))
        {
            return false;
        }
        ReadOnlySpan<byte> signature = headerBytes.Slice(4, 16);
        byte version = headerBytes[20];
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

    private static void WriteNameField(Span<byte> field, string name)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(name);
        int n = Math.Min(bytes.Length, field.Length - 1);
        bytes.AsSpan(0, n).CopyTo(field);
        field[n] = 0;
    }
}

/// <summary>
/// Unified portable companion lock-file contract (<c>W-12/portable-companion-session</c>, <c>H-01</c>; <c>II-09 §§3, 20–28</c>)
/// implemented by both <c>CalcDb.Storage.Windows.LockFile</c> (Win32 <c>LockFileEx</c>) and
/// <c>CalcDb.Storage.Linux.PosixLockFile</c> (Linux <c>F_OFD_SETLK</c>/<c>F_OFD_SETLKW</c>), allowing sessions to bind
/// byte-range locks and probe peer holders without naming platform-specific file or adapter types.
/// </summary>
public interface ICompanionLockFile : IDisposable
{
    /// <summary>Path of the companion <c>.laccdb</c>/<c>.ldb</c> file.</summary>
    string Path { get; }

    /// <summary>The 1-based companion lock-file slot (<c>1..255</c>) held by this session.</summary>
    int Slot { get; }

    /// <summary>The underlying positioned file backing this companion lock file.</summary>
    IPositionedFile BackingFile { get; }

    /// <summary>
    /// Create an <see cref="INativeRangeAdapter"/> bound to this companion lock file under
    /// <see cref="NativeResourceNamespace.LockFile"/> for <paramref name="targetHandleOwner"/>.
    /// Callers must dispose the returned adapter (if it implements <see cref="IDisposable"/>) before disposing
    /// this companion lock file when <paramref name="disposeLockFileWithAdapter"/> is <see langword="false"/>.
    /// </summary>
    INativeRangeAdapter CreateRangeAdapter(string targetHandleOwner = "session", bool disposeLockFileWithAdapter = false);

    /// <summary>Read the recorded user and machine name at 1-based <paramref name="slot"/> from this open lock file.</summary>
    bool TryReadSlotRecord(int slot, out string? user, out string? machine);

    /// <summary>
    /// Probe the companion lock file for another actively locked session slot (skipping <see cref="Slot"/>)
    /// and return its recorded user and machine name.
    /// </summary>
    bool TryReadOtherActiveHolder(out string? user, out string? machine);

    /// <summary>
    /// Probe per-slot table open locks on <paramref name="tableDefPage"/> (skipping <see cref="Slot"/>) to identify
    /// the peer session holding that table open.
    /// </summary>
    bool TryFindTableLockHolder(ulong tableDefPage, out string? user, out string? machine);
}

/// <summary>
/// Platform-opened database file and optional companion lock file ready to hand to a portable
/// <c>NativeCompanionSession</c> (<c>W-12/portable-companion-session</c>, <c>H-01</c>).
/// </summary>
public sealed class CompanionSessionHandles : IDisposable
{
    private int _disposed;

    public CompanionSessionHandles(
        IPositionedFile databaseFile,
        ICompanionLockFile? lockFile,
        bool readOnly,
        bool exclusive,
        string? databasePath = null)
    {
        DatabaseFile = databaseFile ?? throw new ArgumentNullException(nameof(databaseFile));
        LockFile = lockFile;
        ReadOnly = readOnly;
        Exclusive = exclusive;
        DatabasePath = databasePath;
    }

    public IPositionedFile DatabaseFile { get; }

    public ICompanionLockFile? LockFile { get; }

    public bool ReadOnly { get; }

    public bool Exclusive { get; }

    public string? DatabasePath { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Exception? first = null;
        if (LockFile is not null)
        {
            try
            {
                LockFile.Dispose();
            }
            catch (Exception ex)
            {
                first = ex;
            }
        }
        try
        {
            DatabaseFile.Dispose();
        }
        catch (Exception ex)
        {
            first = first is null ? ex : new AggregateException(first, ex);
        }
        if (first is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}

/// <summary>Outcome of opening a database file and companion lock file through a platform host opener.</summary>
public sealed record CompanionOpenResult(
    CompanionSessionHandles? Handles,
    int? NativeError = null,
    bool SharingViolation = false,
    bool LockFileFailed = false,
    string? Detail = null)
{
    public bool Succeeded => Handles is not null;
}
