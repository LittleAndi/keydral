namespace Keydral.CLI.Tests;

/// <summary>
/// A test that only runs on Linux and macOS.
/// </summary>
internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Requires Linux or macOS.";
    }
}

/// <summary>
/// A test that only runs on Linux.
/// </summary>
internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Requires Linux.";
    }
}

/// <summary>
/// A test that only runs on Windows.
/// </summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Requires Windows.";
    }
}
