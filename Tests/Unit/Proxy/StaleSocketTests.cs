using PowerShell.MCP.Proxy.Services;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Proxy;

/// <summary>
/// On Linux and macOS a named pipe is a Unix domain socket file
/// (CoreFxPipe_{name} in /tmp) that outlives its console. Every scan found the
/// dead console's socket again and reported the console closed again, in each
/// response. The socket is now removed once its process is gone, and a dead
/// pipe is reported once.
/// </summary>
public class StaleSocketTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "psmcp-stale-" + Guid.NewGuid().ToString("N")[..8]);

    public StaleSocketTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Socket(string pipeName)
    {
        var path = Path.Combine(_dir, "CoreFxPipe_" + pipeName);
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public void The_socket_of_a_dead_console_is_removed()
    {
        var path = Socket("PSMCP.100.default.200");

        ConsoleSessionManager.RemoveStaleSocket("PSMCP.100.default.200", 200, _ => false, isUnix: true, directories: [_dir]);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_live_process_keeps_its_socket()
    {
        // Module removed or console stuck: the pipe is silent, the process is there.
        var path = Socket("PSMCP.100.default.201");

        ConsoleSessionManager.RemoveStaleSocket("PSMCP.100.default.201", 201, _ => true, isUnix: true, directories: [_dir]);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Windows_touches_nothing()
    {
        var path = Socket("PSMCP.100.default.202");

        ConsoleSessionManager.RemoveStaleSocket("PSMCP.100.default.202", 202, _ => false, isUnix: false, directories: [_dir]);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Only_the_named_pipe_is_removed()
    {
        var other = Socket("PSMCP.100.default.204");
        Socket("PSMCP.100.default.203");

        ConsoleSessionManager.RemoveStaleSocket("PSMCP.100.default.203", 203, _ => false, isUnix: true, directories: [_dir]);

        Assert.True(File.Exists(other));
    }

    [Fact]
    public void A_missing_socket_or_directory_is_not_an_error()
    {
        ConsoleSessionManager.RemoveStaleSocket("PSMCP.100.default.205", 205, _ => false, isUnix: true,
            directories: [_dir, Path.Combine(_dir, "does-not-exist")]);
    }

    // ---- SweepOrphanedSockets: earlier sessions' leftovers ----

    [Fact]
    public void A_dead_proxy_and_a_dead_console_lose_their_socket()
    {
        var path = Socket("PSMCP.300.default.301");

        ConsoleSessionManager.SweepOrphanedSockets(["PSMCP.300.default.301"], ownProxyPid: 999,
            isProcessAlive: _ => false, isUnix: true, directories: [_dir]);

        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(300)] // the other session's proxy is still running
    [InlineData(301)] // its console is still running
    public void Another_sessions_pipe_with_anything_alive_is_left_alone(int alivePid)
    {
        var path = Socket("PSMCP.300.default.301");

        ConsoleSessionManager.SweepOrphanedSockets(["PSMCP.300.default.301"], ownProxyPid: 999,
            isProcessAlive: pid => pid == alivePid, isUnix: true, directories: [_dir]);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Own_and_unowned_pipes_are_not_swept_here()
    {
        // Own pipes go through ClearDeadPipe (and are reported); unowned ones
        // are looked at by the discovery.
        var own = Socket("PSMCP.999.default.302");
        var unowned = Socket("PSMCP.303");

        ConsoleSessionManager.SweepOrphanedSockets(["PSMCP.999.default.302", "PSMCP.303"], ownProxyPid: 999,
            isProcessAlive: _ => false, isUnix: true, directories: [_dir]);

        Assert.True(File.Exists(own));
        Assert.True(File.Exists(unowned));
    }

    // ---- The status pipe (Get-MCPSession) goes with its console ----

    [Fact]
    public void A_dead_consoles_status_socket_goes_with_its_control_socket()
    {
        var control = Socket("PSMCP.100.default.400");
        var status = Socket("PSMCP-status.400");
        var otherStatus = Socket("PSMCP-status.401");

        ConsoleSessionManager.RemoveStaleSocket("PSMCP.100.default.400", 400, _ => false, isUnix: true, directories: [_dir]);

        Assert.False(File.Exists(control));
        Assert.False(File.Exists(status));
        Assert.True(File.Exists(otherStatus));
    }

    [Fact]
    public void A_status_socket_left_alone_is_swept_once_its_console_is_dead()
    {
        // Its control socket was removed by an earlier proxy version, which
        // knew nothing of status pipes.
        var dead = Socket("PSMCP-status.410");
        var alive = Socket("PSMCP-status.411");

        ConsoleSessionManager.SweepOrphanedSockets(["PSMCP-status.410", "PSMCP-status.411"], ownProxyPid: 999,
            isProcessAlive: pid => pid == 411, isUnix: true, directories: [_dir]);

        Assert.False(File.Exists(dead));
        Assert.True(File.Exists(alive));
    }

    [Fact]
    public void Status_pipe_name_matches_the_module()
    {
        Assert.Equal(
            PowerShell.MCP.Services.StatusPipeServer.PipeNameFor(1234),
            ConsoleSessionManager.StatusPipeNameFor(PowerShell.MCP.Services.NamedPipeServer.BasePipeName, 1234));
    }

    [Fact]
    public void A_dead_pipe_is_reported_once_until_it_is_in_use_again()
    {
        var manager = ConsoleSessionManager.Instance;
        var agentId = manager.AllocateSubAgentId();
        var pipe = ConsoleSessionManager.GetPipeNameForPids(manager.ProxyPid, agentId, 92001);

        Assert.True(manager.TryMarkDeadPipeReported(pipe));
        Assert.False(manager.TryMarkDeadPipeReported(pipe));

        manager.SetActivePipeName(agentId, pipe);
        Assert.True(manager.TryMarkDeadPipeReported(pipe));

        manager.ClearDeadPipe(agentId, pipe);
    }
}
