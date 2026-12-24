namespace CalcDb.Evidence.Tests;

/// <summary>A test that requires Windows-specific OS semantics; elsewhere it is reported as skipped, never as passed.</summary>
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Requires Windows file-sharing violation semantics.";
        }
    }
}
