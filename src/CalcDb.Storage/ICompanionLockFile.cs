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
    /// <summary>1-byte per-slot session lock base (<see cref="SlotLockBase"/> + slot, 1-based; <c>evidence/w-10-readers-only/lock-ranges-shared-readonly</c>, <c>evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb</c> <c>a01f22e1fc.a1</c>).</summary>
    public const ulong SlotLockBase = 0x1000_0000;

    /// <summary>
    /// 1-byte per-slot row-locking mode marker base (<c>0x1000_0100 + (slot - 1)</c>, len <c>1</c>, exclusive;
    /// ADO <c>Jet OLEDB:Database Locking Mode = 1</c>; <c>II-09 §20</c>, <c>P0.7</c>;
    /// <c>evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb</c> <c>a01f22e1fc.a1</c>,
    /// <c>evidence/r-large-1-supplement/lfm-lock-near2g-ado-row-vs-page-accdb</c> <c>8dcaf07f98.a1</c>).
    /// </summary>
    public const ulong RowLockModeMarkerBase = 0x1000_0100;

    /// <summary>
    /// ACE 16 page- and row-lock band base (<c>0x2000_0000</c>; <c>II-09 §20</c>, <c>P0.7</c>; identical across ACCDB
    /// <c>.laccdb</c> and Jet 4 MDB <c>.ldb</c>; <c>evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb</c>
    /// <c>a01f22e1fc.a1</c>, <c>lock-mixed-write-fail-kill-accdb</c> <c>4600a9f55f.a1</c>,
    /// <c>evidence/r-large-1/lfm-lock-near2g-accdb</c> <c>69cab90338.a1</c>):
    /// page-mode edit / <c>BeginTrans UPDATE</c> lock on data page <c>p</c> locks <c>[0x2000_0000 + (p &lt;&lt; 9) + 1, +257)</c>,
    /// and row-mode edit lock on row slot <c>r</c> (0-based <c>0..255</c>) locks <c>[0x2000_0000 + (p &lt;&lt; 9) + 1 + r, +1)</c>.
    /// </summary>
    public const ulong PageLockBase = 0x2000_0000;

    /// <summary>Length in bytes of an ACE 16 page-mode edit / <c>BeginTrans UPDATE</c> lock (<c>257</c> bytes covering row slots <c>0..255</c> plus the page-lock sentinel byte at <c>+256</c>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong PageLockLength = 257UL;

    /// <summary>Maximum number of 0-based per-page row lock slots (<c>0..255</c>) inside a page-lock span before the page-lock sentinel byte.</summary>
    public const int MaxRowSlotsPerPage = 256;

    /// <summary>
    /// Per-slot table-open read lock base (<c>0x4000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>, len <c>1</c>, exclusive),
    /// identical across ACCDB <c>.laccdb</c> and Jet 4 MDB <c>.ldb</c> (<c>II-09 §20</c>, <c>P0.7</c>;
    /// <c>evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb</c> <c>a01f22e1fc.a1</c>).
    /// </summary>
    public const ulong TableReadLockBase = 0x4000_0000;

    /// <summary>
    /// Per-slot table-open write-intent lock base (<c>0x5000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>, len <c>1</c>, exclusive),
    /// identical across ACCDB <c>.laccdb</c> and Jet 4 MDB <c>.ldb</c> (<c>II-09 §20</c>, <c>P0.7</c>;
    /// <c>evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb</c> <c>a01f22e1fc.a1</c>).
    /// </summary>
    public const ulong TableWriteIntentLockBase = 0x5000_0000;

    /// <summary>
    /// Per-slot <c>dbDenyWrite</c> table lock base (<c>0x6000_0000 + (tableDefPage &lt;&lt; 9) + slot</c>, len <c>1</c>, exclusive),
    /// identical across ACCDB <c>.laccdb</c> and Jet 4 MDB <c>.ldb</c> (<c>II-09 §20</c>, <c>P0.7</c>;
    /// <c>evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb</c> <c>a01f22e1fc.a1</c>).
    /// </summary>
    public const ulong TableDenyWriteLockBase = 0x6000_0000;

    /// <summary>Length in bytes of an ACE 16 <c>dbDenyRead</c> / DDL exclusive table lock (<c>257</c> bytes at <see cref="TableExclusiveRangeOffset"/>; <c>II-09 §20</c>, <c>P0.7</c>).</summary>
    public const ulong TableExclusiveRangeLength = 257UL;

    /// <summary>
    /// Page-number threshold separating ACE 16's 32-bit <c>.laccdb</c> lock bands (<c>0..524,287</c>,
    /// <c>LargeFileMode.StandardMaxPages</c> = <c>524,287</c> pages, max valid low page <c>524,286</c>) from
    /// CalcDb's disjoint 64-bit high-band lock offsets (<c>524,288..16,777,215</c>; Book v1.2 Extension Addendum A-04
    /// §4.3, <c>D-LARGE-4</c>, <c>RQ-LARGE-05</c>; collision at <c>524,288</c> proved by
    /// <c>evidence/r-large-1/lfm-lock-near2g-accdb</c> <c>69cab90338.a1</c>).
    /// </summary>
    public const ulong HighBandThresholdPage = 524_288UL;

    /// <summary>
    /// Maximum 0-based page number addressable by 24-bit <c>RowLocator</c> and supported by split-band locking
    /// (<c>16,777,215 = 0x00FF_FFFF</c>, 64 GiB - 4 KiB; A-04 §§1.2, 4.3).
    /// </summary>
    public const ulong MaxLockablePageNumber = 16_777_215UL;

    /// <summary>
    /// Transient exclusive coordination mutex (<c>0x6000_0003</c>, len <c>1</c>) serializing Phase 1
    /// <c>LargeCapable -&gt; LargeActive</c> Page 0 seal transitions across CalcDb peers (A-04 §4.3, <c>D-LARGE-4</c>).
    /// Occupies <c>tableDefPage = 0</c> space (never collides with any real table <c>tableDefPage &gt;= 2</c> at
    /// <c>&gt;= 0x6000_0400</c>, nor with the <c>0x6000_0000</c> lock-mode init mutex).
    /// </summary>
    public const ulong LargeFileSealMutexOffset = 0x6000_0003UL;

    /// <summary>
    /// Per-slot CalcDb identity sentinel base (<c>0x6000_0100 + slot</c>, len <c>1</c>, exclusive, <c>slot in 1..255</c>;
    /// A-04 §4.3, <c>D-LARGE-4</c>, <c>RQ-LARGE-05</c>). Acquired BEFORE <c>SlotLockBase + slot</c> in <c>Join</c> and
    /// unlocked AFTER <c>SlotLockBase + slot</c> in <c>Dispose</c>, letting CalcDb peers distinguish live CalcDb slots
    /// from ACE 16 slots without colliding with <c>dbDenyWrite</c> locks on any real table (<c>tableDefPage &gt;= 2</c>
    /// starts at <c>0x6000_0400</c>).
    /// </summary>
    public const ulong CalcDbIdentitySentinelBase = 0x6000_0100UL;

    /// <summary>
    /// Disjoint 64-bit high-band page- and row-lock base for pages <c>524,288..16,777,215</c> (<c>0x0001_0000_0000</c>,
    /// 8 GiB span <c>[0x0001_0000_0000, 0x0003_0000_0000)</c>; A-04 §4.3, <c>II-09 §20</c>): page lock at
    /// <c>base + (p &lt;&lt; 9) + 1</c> len <c>257</c>, row lock at <c>base + (p &lt;&lt; 9) + 1 + r</c> len <c>1</c>,
    /// preserving exact page-vs-row mutual exclusion across 64 GiB.
    /// </summary>
    public const ulong PageLockHighBandBase = 0x0001_0000_0000UL;

    /// <summary>Disjoint 64-bit high-band table-open read lock base for <c>tableDefPage &gt;= 524,288</c> (<c>0x0005_0000_0000</c>, 8 GiB span; A-04 §4.3).</summary>
    public const ulong TableReadLockHighBandBase = 0x0005_0000_0000UL;

    /// <summary>Disjoint 64-bit high-band table-open write-intent lock base for <c>tableDefPage &gt;= 524,288</c> (<c>0x0007_0000_0000</c>, 8 GiB span; A-04 §4.3).</summary>
    public const ulong TableWriteIntentLockHighBandBase = 0x0007_0000_0000UL;

    /// <summary>Disjoint 64-bit high-band <c>dbDenyWrite</c> table lock base for <c>tableDefPage &gt;= 524,288</c> (<c>0x0009_0000_0000</c>, 8 GiB span; A-04 §4.3, <c>II-09 §20</c>).</summary>
    public const ulong TableDenyWriteLockHighBandBase = 0x0009_0000_0000UL;

    /// <summary>Bytes per companion lock-file session record (32-byte machine + 32-byte user).</summary>
    public const int RecordBytes = 64;

    /// <summary>Bytes per NUL-terminated Latin1 name field inside a 64-byte slot record.</summary>
    public const int NameBytes = 32;

    /// <summary>Maximum 1-based companion lock-file session slot (<c>1..255</c>).</summary>
    public const int MaxSlots = 255;

    public static bool IsHighBandPage(ulong pageNumber) => pageNumber >= HighBandThresholdPage;

    public static ulong SlotLockOffset(int slot) =>
        checked(SlotLockBase + (ulong)slot);

    public static ulong CalcDbIdentitySentinelOffset(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slot, MaxSlots);
        return checked(CalcDbIdentitySentinelBase + (ulong)slot);
    }

    public static ulong RowLockModeMarkerOffset(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
        return checked(RowLockModeMarkerBase + (ulong)(slot - 1));
    }

    public static ulong PageLockOffset(ulong pageNumber)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageNumber, MaxLockablePageNumber);
        ulong bandBase = pageNumber < HighBandThresholdPage ? PageLockBase : PageLockHighBandBase;
        return checked(bandBase + (pageNumber << 9) + 1UL);
    }

    /// <summary>The 257th byte of a page-mode lock (<c>PageLockOffset(pageNumber) + 256</c>), locked by page locks and never by row locks (<c>0..255</c>).</summary>
    public static ulong PageLockSentinelOffset(ulong pageNumber) =>
        checked(PageLockOffset(pageNumber) + (PageLockLength - 1UL));

    public static ulong RowLockOffset(ulong pageNumber, int rowIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rowIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rowIndex, MaxRowSlotsPerPage);
        return checked(PageLockOffset(pageNumber) + (ulong)(uint)rowIndex);
    }

    public static ulong TableReadLockOffset(ulong tableDefPage, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tableDefPage, MaxLockablePageNumber);
        ulong bandBase = tableDefPage < HighBandThresholdPage ? TableReadLockBase : TableReadLockHighBandBase;
        return checked(bandBase + (tableDefPage << 9) + (ulong)slot);
    }

    public static ulong TableWriteIntentLockOffset(ulong tableDefPage, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tableDefPage, MaxLockablePageNumber);
        ulong bandBase = tableDefPage < HighBandThresholdPage ? TableWriteIntentLockBase : TableWriteIntentLockHighBandBase;
        return checked(bandBase + (tableDefPage << 9) + (ulong)slot);
    }

    public static ulong TableDenyWriteLockOffset(ulong tableDefPage, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tableDefPage, MaxLockablePageNumber);
        ulong bandBase = tableDefPage < HighBandThresholdPage ? TableDenyWriteLockBase : TableDenyWriteLockHighBandBase;
        return checked(bandBase + (tableDefPage << 9) + (ulong)slot);
    }

    public static ulong TableExclusiveRangeOffset(ulong tableDefPage)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tableDefPage, MaxLockablePageNumber);
        ulong bandBase = tableDefPage < HighBandThresholdPage ? TableReadLockBase : TableReadLockHighBandBase;
        return checked(bandBase + (tableDefPage << 9) + 1UL);
    }

    public static ulong TableWriteIntentExclusiveRangeOffset(ulong tableDefPage)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tableDefPage, MaxLockablePageNumber);
        ulong bandBase = tableDefPage < HighBandThresholdPage ? TableWriteIntentLockBase : TableWriteIntentLockHighBandBase;
        return checked(bandBase + (tableDefPage << 9) + 1UL);
    }

    public static ulong TableDenyWriteExclusiveRangeOffset(ulong tableDefPage)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tableDefPage, MaxLockablePageNumber);
        ulong bandBase = tableDefPage < HighBandThresholdPage ? TableDenyWriteLockBase : TableDenyWriteLockHighBandBase;
        return checked(bandBase + (tableDefPage << 9) + 1UL);
    }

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
        if (signature.SequenceEqual("Standard ACE DB\0"u8) && (version & 0x7F) is 2 or 3 or 5 or 6)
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

    /// <summary>
    /// Probe the per-slot CalcDb identity sentinel (<see cref="CompanionLockOffsets.CalcDbIdentitySentinelOffset"/>;
    /// <c>0x6000_0100 + slot</c>, A-04 §4.3) to determine whether <paramref name="slot"/> is actively held by a CalcDb
    /// session rather than an ACE 16 peer (or free).
    /// </summary>
    bool IsSlotHeldByCalcDb(int slot) => false;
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
