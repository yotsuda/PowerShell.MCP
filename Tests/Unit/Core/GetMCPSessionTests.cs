using PowerShell.MCP.Cmdlets;
using PowerShell.MCP.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Core;

/// <summary>
/// Get-MCPSession reads ownership from control pipe names, never opening
/// them, and what a console is doing from its read-only status pipe.
/// </summary>
public class GetMCPSessionTests
{
    [Fact]
    public void Parse_OwnedPipe_YieldsProxyAgentAndConsole()
    {
        var e = ConsolePipes.Parse("PSMCP.53024.default.11444", "PSMCP");
        Assert.Equal(new ConsolePipes.Entry(11444, 53024, "default"), e);
    }

    [Fact]
    public void Parse_UnownedPipe_HasNoOwner()
    {
        var e = ConsolePipes.Parse("PSMCP.50264", "PSMCP");
        Assert.Equal(new ConsolePipes.Entry(50264, null, null), e);
    }

    [Theory]
    [InlineData("PSMCPDEV.1.default.2")] // another namespace that starts the same way
    [InlineData("PSMCP-status.2")]       // a status pipe, not a console
    [InlineData("PSMCP.1.default")]      // three segments
    [InlineData("PSMCP.x.default.2")]
    [InlineData("PSMCP.1..2")]
    [InlineData("PSMCP")]
    public void Parse_RejectsWhatIsNotAConsoleOfThisNamespace(string name)
    {
        Assert.Null(ConsolePipes.Parse(name, "PSMCP"));
    }

    [Fact]
    public void StatusPipeName_IsOutsideTheControlPipePattern()
    {
        // The proxy lists "{base}.*"; the status pipe must never be mistaken
        // for a console it could claim.
        var name = StatusPipeServer.PipeNameFor(1234);
        Assert.Equal(NamedPipeServer.BasePipeName + "-status.1234", name);
        Assert.Null(ConsolePipes.Parse(name, NamedPipeServer.BasePipeName));
    }

    [Theory]
    [InlineData("standby", "Standby")]
    [InlineData("busy", "Busy")]
    [InlineData("awaiting_input", "AwaitingInput")]
    [InlineData("completed", "Completed")]
    [InlineData("user_command", "UserCommand")]
    [InlineData("remote", "Remote")]
    [InlineData("engine_stopped", "EngineStopped")]
    [InlineData("something_new", "Unknown")]
    [InlineData(null, "Unknown")]
    public void MapStatus(string? wire, string shown)
    {
        Assert.Equal(shown, GetMCPSessionCmdlet.MapStatus(wire));
    }

    [Fact]
    public void ApplyStatus_FillsTheConsoleFromTheStatusMessage()
    {
        var s = new ConsoleSession { Pid = 7 };
        GetMCPSessionCmdlet.ApplyStatus(s, """
            {"pid":7,"version":"1.17.1.0","pipe":"PSMCP.1.default.7","name":"Rosemary",
             "cwd":"C:\\work","status":"busy","pipeline":"Invoke-Pester","duration":192.4}
            """);

        Assert.Equal("Busy", s.Status);
        Assert.Equal("Rosemary", s.Name);
        Assert.Equal("1.17.1.0", s.Version);
        Assert.Equal(@"C:\work", s.Cwd);
        Assert.Equal("Invoke-Pester", s.Command);
        Assert.Equal(TimeSpan.FromSeconds(192), s.Duration);
    }

    [Fact]
    public void Describe_TurnsTheSharedConsoleStateIntoTheStatusMessage()
    {
        var cases = new (ConsoleState State, string Status, string? Pipeline, string? Note, double? Duration)[]
        {
            (new(ConsoleStateKind.Running, "Invoke-Pester", 3.04), "busy", "Invoke-Pester", null, 3.0),
            (new(ConsoleStateKind.Running, "Invoke-Pester", 3, Cancelled: ("Invoke-Pester", 1)), "busy", "Invoke-Pester", "cancelling", 3.0),
            (new(ConsoleStateKind.AwaitingInput, "Read-Host 'Go?'", 19, PromptText: "Go?"), "awaiting_input", "Read-Host 'Go?'", "Go?", 19.0),
            (new(ConsoleStateKind.CancelUnwinding, "npm test", 5, Cancelled: ("npm test", 5)), "busy", "npm test", "cancelling", 5.0),
            (new(ConsoleStateKind.Completed, CachedCount: 2), "completed", null, "2 result(s) not yet read", null),
            (new(ConsoleStateKind.Ready), "standby", null, null, null),
            (new(ConsoleStateKind.UserCommand, Duration: 42.26), "user_command", null, null, 42.3),
        };

        foreach (var c in cases)
        {
            var info = new Dictionary<string, object?>();
            ConsoleObservation.Describe(c.State, info);

            Assert.Equal(c.Status, info["status"]);
            Assert.Equal(c.Pipeline, info.GetValueOrDefault("pipeline"));
            Assert.Equal(c.Note, info.GetValueOrDefault("note"));
            Assert.Equal(c.Duration, info.GetValueOrDefault("duration") as double?);
            // Every status the pipe sends is one Get-MCPSession knows.
            Assert.NotEqual("Unknown", GetMCPSessionCmdlet.MapStatus(c.Status));
        }
    }

    [Fact]
    public void Order_GroupsByClientThenSessionThenConsole_UnownedLast()
    {
        ConsoleSession S(int pid, string? client, int? proxy, string? agent = "default", string? name = null) =>
            new() { Pid = pid, Client = client, ProxyPid = proxy, AgentId = proxy is null ? null : agent, SessionName = name };

        var ordered = GetMCPSessionCmdlet.Order(new[]
        {
            S(1, null, null),                               // unowned
            S(2, "VS Code", 300),
            S(3, "Claude Code", 200),                       // unnamed session
            S(4, "Claude Code", 100, name: "shosa"),
            S(5, "Claude Code", 400, name: "Cantoria"),
            S(6, "Claude Code", 100, "sa-1", "shosa"),      // sub-agent of shosa
            S(7, "Claude Code", 100, name: "shosa"),
        }).Select(s => s.Pid);

        Assert.Equal(new[] { 5, 4, 7, 6, 3, 2, 1 }, ordered);
    }

    [Fact]
    public void Summarize_KeepsPipesAndMarksWhatWasLeftOut()
    {
        Assert.Equal("Get-ChildItem | Sort-Object Length", ConsoleObservation.Summarize("Get-ChildItem | Sort-Object Length"));
        Assert.Equal("$a = 1 ...", ConsoleObservation.Summarize("$a = 1\r\n$b = 2"));
        var longLine = new string('x', 200);
        var summary = ConsoleObservation.Summarize(longLine);
        Assert.Equal(120, summary.Length);
        Assert.EndsWith("...", summary);
        Assert.Equal("", ConsoleObservation.Summarize(""));
    }

    private static readonly DateTime Started = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();

    [Fact]
    public void SessionName_FromClaudeCodesSessionFile()
    {
        var json = $$"""{"pid":33900,"sessionId":"x","startedAt":{{Ms(Started.AddSeconds(2))}},"name":"Shosa","nameSource":"user"}""";
        Assert.Equal("Shosa", ClaudeCodeSessionName.Parse(json, 33900, Started));
        Assert.Equal("Shosa", ClaudeCodeSessionName.Parse(json, 33900, null));
    }

    [Fact]
    public void SessionName_FileOfAnEarlierProcessWithTheSamePid_IsIgnored()
    {
        var json = $$"""{"pid":33900,"startedAt":{{Ms(Started.AddDays(-3))}},"name":"Old"}""";
        Assert.Null(ClaudeCodeSessionName.Parse(json, 33900, Started));
    }

    [Theory]
    [InlineData("""{"pid":1,"name":"A"}""")]       // another pid
    [InlineData("""{"pid":33900}""")]              // no name
    [InlineData("""{"pid":33900,"name":"  "}""")]  // blank name
    [InlineData("""{"pid":33900,"name":7}""")]     // not a string
    [InlineData("""["pid",33900]""")]              // not an object
    [InlineData("not json")]
    public void SessionName_IsEmptyWhenTheFileSaysNothingUsable(string json)
    {
        Assert.Null(ClaudeCodeSessionName.Parse(json, 33900, Started));
    }

    [Theory]
    [InlineData("claude", @"C:\Users\u\AppData\Local\AnthropicClaude\app-1.0\claude.exe", "Claude Desktop")]
    [InlineData("claude", @"C:\Users\u\.local\bin\claude.exe", "Claude Code")]
    [InlineData("claude.exe.old.1795204750946.33900", @"C:\Users\u\.local\bin\claude.exe", "Claude Code")]
    [InlineData("Claude", "/Applications/Claude.app/Contents/MacOS/Claude", "Claude Desktop")]
    [InlineData("claude", "/home/u/.local/bin/claude", "Claude Code")]
    [InlineData("node", null, "Claude Code")]
    [InlineData("Code", @"C:\Program Files\Microsoft VS Code\Code.exe", "VS Code")]
    [InlineData("Cursor", null, "Cursor")]
    [InlineData("cmd", @"C:\WINDOWS\System32\cmd.exe", null)]
    public void ClientName_Classify(string name, string? path, string? expected)
    {
        Assert.Equal(expected, McpClientName.Classify(name, path));
    }
}
