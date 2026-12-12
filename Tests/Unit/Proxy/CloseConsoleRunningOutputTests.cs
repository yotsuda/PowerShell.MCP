using PowerShell.MCP.Proxy.Tools;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Proxy;

/// <summary>
/// close_console returns what a command it ends had shown, under its own
/// heading so it is not taken for a finished result (#61).
/// </summary>
public class CloseConsoleRunningOutputTests
{
    [Fact]
    public void ShownOutput_ComesUnderAHeadingNamingTheCommand()
    {
        var text = PowerShellTools.FormatRunningOutput("'before pause'; cmd /c pause", "before pause\nPress any key to continue . . .");
        Assert.Equal(
            "⚠ What the command still running had shown in its console when the console was closed | Pipeline: 'before pause'; cmd /c pause\n" +
            "before pause\nPress any key to continue . . .",
            text);
    }

    [Fact]
    public void NothingShown_IsSaid()
    {
        var text = PowerShellTools.FormatRunningOutput(null, "");
        Assert.EndsWith("when the console was closed\nIt had shown nothing.", text);
    }
}
