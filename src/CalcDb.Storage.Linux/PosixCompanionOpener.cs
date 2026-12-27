namespace CalcDb.Storage.Linux;

/// <summary>
/// Linux Open File Description (<c>F_OFD_*</c>) platform host opener producing <see cref="CompanionSessionHandles"/>
/// (<see cref="PosixFile"/> + <see cref="PosixLockFile"/>) for portable <c>NativeCompanionSession</c> instances
/// (<c>W-12/portable-companion-session</c>, <c>H-01</c>; mirrors <c>WindowsCompanionOpener</c> with fail-closed
/// shared writable companion-lock admission).
/// </summary>
public static class PosixCompanionOpener
{
    /// <summary>
    /// Open <paramref name="databasePath"/> with Linux <see cref="PosixAdmission"/> and join its companion
    /// <c>.laccdb</c>/<c>.ldb</c> <see cref="PosixLockFile"/> when non-exclusive.
    /// Shared writable opens fail closed if <see cref="PosixLockFile.Join"/> cannot acquire a slot; shared read-only
    /// opens tolerate a missing lock file only on <c>EACCES</c> or <c>EROFS</c> (matching Windows
    /// <c>ERROR_ACCESS_DENIED</c> / <c>ERROR_WRITE_PROTECT</c>).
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
        PosixAdmission admission = exclusive
            ? (readOnly ? PosixAdmission.ReaderOnly : PosixAdmission.Exclusive)
            : (readOnly ? PosixAdmission.SharedReadOnly : PosixAdmission.SharedReadWrite);

        PosixOpenResult opened = PosixFile.Open(fullPath, admission);
        if (opened.File is not { } file)
        {
            return new CompanionOpenResult(
                Handles: null,
                NativeError: opened.NativeError,
                SharingViolation: opened.SharingViolation,
                LockFileFailed: false,
                Detail: $"PosixFile.Open({admission}) failed for '{fullPath}' (errno={opened.NativeError}).");
        }

        if (exclusive)
        {
            return new CompanionOpenResult(new CompanionSessionHandles(file, lockFile: null, readOnly, exclusive: true, fullPath));
        }

        string host = string.IsNullOrWhiteSpace(computerName) ? Environment.MachineName : computerName;
        string user = string.IsNullOrWhiteSpace(userName) ? "Admin" : userName;

        PosixLockFile? lockFile = PosixLockFile.Join(fullPath, host, user, out int? lockError);
        if (lockFile is null)
        {
            if (readOnly && lockError is LinuxErrno.Eacces or LinuxErrno.Erofs)
            {
                return new CompanionOpenResult(new CompanionSessionHandles(file, lockFile: null, readOnly: true, exclusive: false, fullPath));
            }
            file.Dispose();
            return new CompanionOpenResult(
                Handles: null,
                NativeError: lockError,
                SharingViolation: lockError is LinuxErrno.Eagain,
                LockFileFailed: true,
                Detail: $"PosixLockFile.Join failed for '{fullPath}' (errno={lockError}).");
        }

        return new CompanionOpenResult(new CompanionSessionHandles(file, lockFile, readOnly, exclusive: false, fullPath));
    }
}
