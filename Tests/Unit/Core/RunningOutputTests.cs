using System.Text;
using PowerShell.MCP.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Core;

/// <summary>
/// RunningOutput keeps what the AI command running now has shown, so that
/// close_console can return it before killing the console (#61).
/// </summary>
[Collection("RunningOutput")]
public class RunningOutputTests : IDisposable
{
    public void Dispose() => RunningOutput.End();

    [Fact]
    public void NothingIsKeptOutsideACommand()
    {
        RunningOutput.End();
        RunningOutput.AppendLine("between commands");
        Assert.Null(RunningOutput.Snapshot());
    }

    [Fact]
    public void ACommandThatShowedNothing_IsEmptyNotNull()
    {
        RunningOutput.Begin();
        Assert.Equal("", RunningOutput.Snapshot());
    }

    [Fact]
    public void TheTapsFeedItInOrder_AndTheResultCaptureIsUnchanged()
    {
        RunningOutput.Begin();
        var hostCapture = new StringBuilder();
        var outCapture = new StringBuilder();
        var ui = new TeePSHostUserInterface(new SilentUI(), hostCapture);
        var console = new TeeTextWriter(TextWriter.Null, outCapture);

        ui.WriteLine("before pause");
        console.WriteLine("direct");
        ui.WriteWarningLine("careful");
        ui.WriteErrorLine("it failed");
        ui.Write("Press any key . . . ");

        Assert.Equal("before pause\ndirect\nWARNING: careful\nit failed\nPress any key . . .", RunningOutput.Snapshot()!.Replace("\r", ""));
        // The per-stream lines are captured for the result elsewhere: not here.
        Assert.Equal("before pause\nPress any key . . . ", hostCapture.ToString());
    }

    [Fact]
    public void EndedCommand_LeavesNothing()
    {
        RunningOutput.Begin();
        RunningOutput.AppendLine("done");
        RunningOutput.End();
        Assert.Null(RunningOutput.Snapshot());
    }

    [Fact]
    public void Clean_DropsControlCodesAndKeepsTheLastFrameOfARedrawnLine()
    {
        var raw = "\u001b[32mgreen\u001b[0m\r\n10%\r50%\r100%\nend   \r\n";
        Assert.Equal("green\n100%\nend", RunningOutput.Clean(raw));
    }

    [Fact]
    public void Shorten_KeepsTheEndFromALineStart()
    {
        var lines = string.Join("\n", Enumerable.Range(1, 5000).Select(i => $"line {i}"));
        var shown = RunningOutput.Shorten(lines, dropped: false);

        Assert.StartsWith("(earlier output not shown)\nline ", shown);
        Assert.EndsWith("line 5000", shown);
        Assert.True(shown.Length <= RunningOutput.ShownChars + 40);
    }

    [Fact]
    public void Shorten_SaysSoWhenTheStartWasAlreadyDropped()
    {
        Assert.Equal("short", RunningOutput.Shorten("short", dropped: false));
        Assert.Equal("(earlier output not shown)\nshort", RunningOutput.Shorten("short", dropped: true));
    }

    internal sealed class SilentUI : System.Management.Automation.Host.PSHostUserInterface
    {
        public override System.Management.Automation.Host.PSHostRawUserInterface RawUI => null!;
        public override string ReadLine() => "";
        public override System.Security.SecureString ReadLineAsSecureString() => new();
        public override void Write(string value) { }
        public override void Write(ConsoleColor foregroundColor, ConsoleColor backgroundColor, string value) { }
        public override void WriteLine(string value) { }
        public override void WriteErrorLine(string value) { }
        public override void WriteDebugLine(string message) { }
        public override void WriteVerboseLine(string message) { }
        public override void WriteWarningLine(string message) { }
        public override void WriteProgress(long sourceId, System.Management.Automation.ProgressRecord record) { }
        public override Dictionary<string, System.Management.Automation.PSObject> Prompt(string caption, string message, System.Collections.ObjectModel.Collection<System.Management.Automation.Host.FieldDescription> descriptions) => new();
        public override System.Management.Automation.PSCredential PromptForCredential(string caption, string message, string userName, string targetName) => null!;
        public override System.Management.Automation.PSCredential PromptForCredential(string caption, string message, string userName, string targetName, System.Management.Automation.PSCredentialTypes allowedCredentialTypes, System.Management.Automation.PSCredentialUIOptions options) => null!;
        public override int PromptForChoice(string caption, string message, System.Collections.ObjectModel.Collection<System.Management.Automation.Host.ChoiceDescription> choices, int defaultChoice) => 0;
    }
}
