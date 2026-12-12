using System.Diagnostics;
using PowerShell.MCP.Proxy.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Proxy;

public class ConsoleTerminationTests
{
    private static Process StartSleeper()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1")
            : new ProcessStartInfo("sleep", "60");
        psi.CreateNoWindow = true;
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        return Process.Start(psi)!;
    }

    [Fact]
    public void Terminate_EndsTheProcess_WithExitCodeZeroOnWindows()
    {
        // Windows Terminal closes the tab of a process that exits with 0 and
        // keeps any other open, so close_console must not leave -1 behind.
        using var process = StartSleeper();
        try
        {
            ConsoleTermination.Terminate(process.Id);

            Assert.True(process.WaitForExit(5000));
            if (OperatingSystem.IsWindows())
                Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    [Fact]
    public void Terminate_AProcessThatIsGone_ThrowsAsProcessDoes()
    {
        using var process = StartSleeper();
        var pid = process.Id;
        process.Kill();
        process.WaitForExit(5000);

        Assert.Throws<ArgumentException>(() => ConsoleTermination.Terminate(pid));
    }
}
