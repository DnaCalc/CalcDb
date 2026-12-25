namespace CalcDb.Storage.Tests;

/// <summary>A test that requires Linux POSIX <c>libc</c> positioned I/O or OFD locks; elsewhere it is reported as skipped, never as passed.</summary>
public sealed class LinuxOnlyFactAttribute : FactAttribute
{
    public LinuxOnlyFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Requires Linux POSIX / OFD locks.";
        }
    }
}

/// <summary>A theory that requires Linux POSIX <c>libc</c> positioned I/O or OFD locks; elsewhere it is reported as skipped, never as passed.</summary>
public sealed class LinuxOnlyTheoryAttribute : TheoryAttribute
{
    public LinuxOnlyTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Requires Linux POSIX / OFD locks.";
        }
    }
}
