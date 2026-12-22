using System.Management.Automation;
using System.Reflection;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using PowerShell.MCP.Proxy.Services;
using PowerShell.MCP.Proxy.Tools;
using PowerShell.MCP.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Proxy;

/// <summary>
/// ProgressRelay turns the console's progress bar into MCP progress
/// notifications for the tool call that waits for the command.
/// </summary>
[Collection("RunningOutput")] // one test uses the console side's static state
public class ProgressRelayTests
{
    private static ProgressRelay.Bar Bar(int? percent, string message) => new(percent, message);

    [Fact]
    public void ValuesAlwaysGrow_AndABarThatStartsOverGoesOutAsText()
    {
        var relay = new ProgressRelay(_ => Task.CompletedTask);
        var sent = new ProgressRelay.Bar?[] { Bar(0, "a"), Bar(50, "a"), Bar(50, "a"), Bar(10, "b"), Bar(null, "c"), Bar(60, "b") }
            .Select(relay.Next).OfType<ProgressNotificationValue>().ToList();

        // The unchanged bar is not sent again.
        Assert.Equal(new[] { "a", "a", "b (10%)", "c", "b" }, sent.Select(v => v.Message));
        Assert.Equal(new float?[] { 100, 100, null, null, 100 }, sent.Select(v => (float?)v.Total));
        for (var i = 1; i < sent.Count; i++) Assert.True(sent[i].Progress > sent[i - 1].Progress);
    }

    [Fact]
    public void ABarThatGoesAway_IsReplacedOnce_AndCanComeBack()
    {
        var relay = new ProgressRelay(_ => Task.CompletedTask);
        Assert.Null(relay.Next(null)); // no bar yet: nothing to replace

        var sent = new ProgressRelay.Bar?[] { Bar(100, "a"), null, null, Bar(100, "a") }
            .Select(relay.Next).OfType<ProgressNotificationValue>().ToList();

        Assert.Equal(new[] { "a", ProgressRelay.Running, "a (100%)" }, sent.Select(v => v.Message));
        Assert.Null(sent[1].Total);
        for (var i = 1; i < sent.Count; i++) Assert.True(sent[i].Progress > sent[i - 1].Progress);
    }

    [Fact]
    public async Task AFailedRead_IsNotTheEndOfTheBar()
    {
        var sent = new List<string?>();
        var reads = 0;
        var done = new TaskCompletionSource();
        var relay = new ProgressRelay(
            v => { sent.Add(v.Message); return Task.CompletedTask; },
            (_, _) =>
            {
                switch (++reads)
                {
                    case 1: return Task.FromResult<ProgressRelay.Bar?>(Bar(10, "a"));
                    case 2: throw new TimeoutException();
                    case 3: return Task.FromResult<ProgressRelay.Bar?>(Bar(20, "a"));
                    default: done.TrySetResult(); return Task.FromResult<ProgressRelay.Bar?>(Bar(20, "a"));
                }
            },
            TimeSpan.FromMilliseconds(5));

        await using (relay.Follow(ConsoleSessionManager.GetPipeNameForPids(1, "default", 1234), CancellationToken.None))
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { "a", "a" }, sent);
    }

    [Fact]
    public void Parse_IsNullWithoutABar()
    {
        Assert.Null(ProgressRelay.Parse("{\"status\":\"busy\"}"u8.ToArray()));
        Assert.Equal(Bar(null, "x"), ProgressRelay.Parse("{\"progress\":{\"percent\":null,\"message\":\"x\"}}"u8.ToArray()));
    }

    [Fact]
    public void Parse_ReadsWhatTheConsoleWrites()
    {
        RunningProgress.Begin();
        try
        {
            RunningProgress.Update(1, new ProgressRecord(0, "Copy", "a.txt") { PercentComplete = 25 });
            var info = new Dictionary<string, object?>();
            ConsoleObservation.AddProgress(info);
            Assert.Equal(Bar(25, "Copy: a.txt"), ProgressRelay.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(info)));
        }
        finally { RunningProgress.End(); }
    }

    [Fact]
    public async Task Follow_SendsWhileFollowing_AndNothingAfterDispose()
    {
        var sent = 0;
        var percent = 0;
        var enough = new TaskCompletionSource();
        var relay = new ProgressRelay(
            _ => { if (Interlocked.Increment(ref sent) == 3) enough.TrySetResult(); return Task.CompletedTask; },
            (pid, _) => { Assert.Equal(1234, pid); return Task.FromResult<ProgressRelay.Bar?>(Bar(++percent, "x")); },
            TimeSpan.FromMilliseconds(5));

        await using (relay.Follow(ConsoleSessionManager.GetPipeNameForPids(1, "default", 1234), CancellationToken.None))
            await enough.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var atEnd = sent;
        await Task.Delay(50);
        Assert.Equal(atEnd, sent);
    }

    [Theory]
    [InlineData(nameof(PowerShellTools.ExecuteCommand))]
    [InlineData(nameof(PowerShellTools.WaitForCompletion))]
    public void TheRequestParameter_IsNotInTheToolSchema(string method)
    {
        var tool = McpServerTool.Create(typeof(PowerShellTools).GetMethod(method, BindingFlags.Public | BindingFlags.Static)!);
        Assert.DoesNotContain("\"request\"", tool.ProtocolTool.InputSchema.GetRawText());
    }
}
