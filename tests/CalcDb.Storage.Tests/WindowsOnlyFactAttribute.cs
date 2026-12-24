namespace CalcDb.Storage.Tests;

/// <summary>A test that requires Windows kernel32 overlapped I/O or LockFileEx; elsewhere it is reported as skipped, never as passed.</summary>
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Requires Windows kernel32 overlapped I/O / LockFileEx.";
        }
    }
}

/// <summary>A theory that requires Windows kernel32 overlapped I/O or LockFileEx; elsewhere it is reported as skipped, never as passed.</summary>
public sealed class WindowsOnlyTheoryAttribute : TheoryAttribute
{
    public WindowsOnlyTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Requires Windows kernel32 overlapped I/O / LockFileEx.";
        }
    }
}
