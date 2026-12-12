using PowerShell.MCP.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Core;

/// <summary>
/// StallWatch writes down a console that does not come back to its prompt
/// after a cancel: the engine's marks, the console's input and its children.
/// </summary>
public class StallWatchTests
{
    [Fact]
    public void Report_names_the_cancelled_command_and_the_engines_marks()
    {
        StallWatch.Mark("command started");
        StallWatch.Mark("result sent");

        var report = StallWatch.BuildReport("gh run watch 1 --exit-status\nmore", 42.5);

        Assert.Contains("cancelled command: gh run watch 1 --exit-status ...", report);
        Assert.Contains("seconds since the cancel: 42.5", report);
        Assert.Contains("command started", report);
        Assert.Contains("result sent", report);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("Child processes:", report);
            Assert.Contains("console input", report);
        }
    }

    [Fact]
    public void Only_the_last_32_marks_are_kept()
    {
        for (int i = 0; i < 40; i++) StallWatch.Mark($"mark-{i:D2}");

        var report = StallWatch.BuildReport("x", 31);

        Assert.DoesNotContain("mark-07", report);
        Assert.Contains("mark-08", report);
        Assert.Contains("mark-39", report);
    }
}
