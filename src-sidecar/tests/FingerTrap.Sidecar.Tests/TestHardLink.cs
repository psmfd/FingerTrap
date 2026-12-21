using Xunit;

namespace FingerTrap.Sidecar.Tests;

internal static class TestHardLink
{
    public static async Task CreateAsync(string source, string target, CancellationToken cancellationToken)
    {
        var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows() ? "fsutil.exe" : "/bin/ln")
        {
            UseShellExecute = false,
        };
        if (OperatingSystem.IsWindows())
        {
            start.ArgumentList.Add("hardlink");
            start.ArgumentList.Add("create");
            start.ArgumentList.Add(target);
            start.ArgumentList.Add(source);
        }
        else
        {
            start.ArgumentList.Add(source);
            start.ArgumentList.Add(target);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync(cancellationToken);
        Assert.Equal(0, process.ExitCode);
    }
}
