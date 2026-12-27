using System.Runtime.Versioning;

namespace CalcDb.Storage.Windows;

/// <summary>
/// Windows platform host opener producing <see cref="CompanionSessionHandles"/> (<see cref="WindowsFile"/> +
/// <see cref="LockFile"/>) for portable <c>NativeCompanionSession</c> instances (<c>W-12/portable-companion-session</c>,
/// <c>H-01</c>; fail-closed shared writable companion-lock admission matching <c>BUG-PEER-LOCK-ADMISSION</c>).
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsCompanionOpener
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorWriteProtect = 19;

    /// <summary>
    /// Open <paramref name="databasePath"/> with Windows <see cref="Admission"/> and join its companion
    /// <c>.laccdb</c>/<c>.ldb</c> <see cref="LockFile"/> when non-exclusive.
    /// Shared writable opens fail closed if <see cref="LockFile.Join"/> cannot acquire a slot; shared read-only opens
    /// tolerate a missing lock file only on <c>ERROR_ACCESS_DENIED (5)</c> or <c>ERROR_WRITE_PROTECT (19)</c>.
    /// </summary>
    public static CompanionOpenResult Open(
        string databasePath,
        bool readOnly = false,
        bool exclusive = false,
        string? computerName = null,
        string? userName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        string fullPath = Path.GetFullPath(databasePath);
        Admission admission = exclusive
            ? (readOnly ? Admission.ReaderOnly : Admission.Exclusive)
            : (readOnly ? Admission.SharedReadOnly : Admission.SharedReadWrite);

        OpenResult opened = WindowsFile.Open(fullPath, admission);
        if (opened.File is not { } file)
        {
            return new CompanionOpenResult(
                Handles: null,
                NativeError: opened.NativeError,
                SharingViolation: opened.SharingViolation,
                LockFileFailed: false,
                Detail: $"WindowsFile.Open({admission}) failed for '{fullPath}' (Win32 error={opened.NativeError}).");
        }

        if (exclusive)
        {
            return new CompanionOpenResult(new CompanionSessionHandles(file, lockFile: null, readOnly, exclusive: true, fullPath));
        }

        string host = string.IsNullOrWhiteSpace(computerName) ? Environment.MachineName : computerName;
        string user = string.IsNullOrWhiteSpace(userName) ? "Admin" : userName;

        LockFile? lockFile = LockFile.Join(fullPath, host, user, out int? lockError);
        if (lockFile is null)
        {
            if (readOnly && lockError is ErrorAccessDenied or ErrorWriteProtect)
            {
                return new CompanionOpenResult(new CompanionSessionHandles(file, lockFile: null, readOnly: true, exclusive: false, fullPath));
            }
            file.Dispose();
            return new CompanionOpenResult(
                Handles: null,
                NativeError: lockError,
                SharingViolation: lockError is 32 or 33,
                LockFileFailed: true,
                Detail: $"LockFile.Join failed for '{fullPath}' (Win32 error={lockError}).");
        }

        return new CompanionOpenResult(new CompanionSessionHandles(file, lockFile, readOnly, exclusive: false, fullPath));
    }
}
