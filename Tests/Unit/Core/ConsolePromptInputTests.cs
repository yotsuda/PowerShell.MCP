using PowerShell.MCP.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Core;

/// <summary>
/// A prompt in an AI command reads while PSReadLine's ReadLine is active. It
/// has to find the input mode pwsh's prompts expect. The reading itself needs a
/// real console with a key thread waiting, and is not covered here.
/// </summary>
public class ConsolePromptInputTests
{
    private const uint Line = 0x0002;
    private const uint Echo = 0x0004;

    [Theory]
    [InlineData(0x01E4u)] // PSReadLine's: echo on, line input off
    [InlineData(0x01E0u)]
    [InlineData(0x01F7u)] // the console's own default
    public void ThePromptFindsAModeThatCanBeRestored(uint mode)
    {
        var prompt = ConsolePromptInput.ModeForPrompt(mode);

        // Windows answers ERROR_INVALID_PARAMETER to echo without line input,
        // so pwsh's secure read failed when it put such a mode back.
        Assert.True((prompt & Echo) == 0 || (prompt & Line) != 0);
        Assert.Equal(mode & ~7u, prompt & ~7u); // quick edit, insert, ... unchanged
        Assert.Equal(7u, prompt & 7u);
    }

    [Fact]
    public void WithoutAConsole_DisposingDoesNothing()
    {
        default(ConsolePromptInput).Dispose();
    }
}
