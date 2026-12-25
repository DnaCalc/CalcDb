namespace CalcDb.Corpus.Tests;

/// <summary>A test that requires Windows-specific OS or COM/ETW semantics; elsewhere it is reported as skipped, never as passed.</summary>
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute(string? reason = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = reason ?? "Requires Windows-specific OS semantics.";
        }
    }
}

/// <summary>A theory that requires Windows-specific OS or COM/ETW semantics; elsewhere it is reported as skipped, never as passed.</summary>
public sealed class WindowsOnlyTheoryAttribute : TheoryAttribute
{
    public WindowsOnlyTheoryAttribute(string? reason = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = reason ?? "Requires Windows-specific OS semantics.";
        }
    }
}
