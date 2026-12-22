using System.Management.Automation;
using System.Text;
using PowerShell.MCP.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Core;

/// <summary>
/// RunningProgress keeps the open progress bars of the AI command running
/// now, for the proxy to pass on as MCP progress notifications.
/// </summary>
[Collection("RunningOutput")]
public class RunningProgressTests : IDisposable
{
    public RunningProgressTests() => RunningProgress.Begin();
    public void Dispose() => RunningProgress.End();

    private static ProgressRecord Record(int id, string activity, string status, int percent = -1, int parent = -1) =>
        new(id, activity, status) { PercentComplete = percent, ParentActivityId = parent };

    [Fact]
    public void NothingIsKeptOutsideACommand()
    {
        RunningProgress.End();
        RunningProgress.Update(1, Record(0, "Copy", "a.txt", 10));
        Assert.Null(RunningProgress.Snapshot());
    }

    [Fact]
    public void ACompletedBar_IsGone()
    {
        RunningProgress.Update(1, Record(0, "Copy", "a.txt", 10));
        Assert.Equal<(int?, string)?>((10, "Copy: a.txt"), RunningProgress.Snapshot());

        RunningProgress.Update(1, new ProgressRecord(0, "Copy", "done") { RecordType = ProgressRecordType.Completed });
        Assert.Null(RunningProgress.Snapshot());
    }

    [Fact]
    public void ANestedBar_ShowsItsParentsPercentage()
    {
        RunningProgress.Update(1, Record(1, "Install", "2 of 5", 40));
        RunningProgress.Update(1, Record(2, "Download", "x.zip", 90, parent: 1));
        Assert.Equal<(int?, string)?>((40, "Install: 2 of 5 > Download: x.zip"), RunningProgress.Snapshot());
    }

    [Fact]
    public void BarsNamingEachOtherAsParent_DoNotHang()
    {
        RunningProgress.Update(1, Record(1, "A", "a", 1, parent: 2));
        RunningProgress.Update(1, Record(2, "B", "b", 2, parent: 1));
        Assert.NotNull(RunningProgress.Snapshot());
    }

    [Fact]
    public void AnUnknownPercentage_IsNull_AndTheTextIsOnePlainLine()
    {
        RunningProgress.Update(1, Record(0, "\u001b[32mWork\u001b[0m", "line 1\r\nline 2"));
        Assert.Equal<(int?, string)?>((null, "Work: line 1 line 2"), RunningProgress.Snapshot());

        RunningProgress.Update(1, Record(0, new string('x', 500), "s"));
        Assert.Equal(200, RunningProgress.Snapshot()!.Value.Message.Length);
    }

    [Fact]
    public void TheHostTeeFeedsIt()
    {
        var ui = new TeePSHostUserInterface(new RunningOutputTests.SilentUI(), new StringBuilder());
        ui.WriteProgress(1, Record(0, "Copy", "a.txt", 25));
        Assert.Equal<(int?, string)?>((25, "Copy: a.txt"), RunningProgress.Snapshot());
    }
}
