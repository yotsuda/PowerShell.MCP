using System.IO.Pipes;
using System.Text.Json;

namespace PowerShell.MCP.Services;

/// <summary>
/// A read-only pipe that tells whoever opens it what this console is doing,
/// for Get-MCPSession. It is kept apart from the control pipe on purpose:
/// <list type="bullet">
/// <item>It takes no input. On connect it writes one status message and
/// closes, so nothing sent to it can run a command, claim the console or
/// change its state.</item>
/// <item>Probing the control pipe is not side-effect free: its get_status
/// marks a running command's output for caching, and a console that does
/// not know a request name runs Get-MCPProxyPath in its runspace on the way
/// to a version error. Consoles of older versions simply have no status
/// pipe, so an observer cannot disturb them.</item>
/// <item>It does not take one of the control pipe's two instances away
/// from the owning proxy.</item>
/// </list>
/// Its name carries only the pwsh PID, so it stays the same while the
/// console changes owners; the owner is read from the control pipe's name.
/// <para>
/// TODO before merging: on Linux/macOS a pwsh that is killed leaves this
/// pipe's socket file (CoreFxPipe_{base}-status.{pid}) behind in the temp
/// directory. The proxy's ConsoleSessionManager.SweepOrphanedSockets removes
/// only control pipe sockets (names of four or more segments), so these are
/// never removed. Get-MCPSession is not misled by them (it probes only
/// consoles whose control pipe exists), but they pile up. Fix: have the
/// sweep also remove "{base}-status.{pid}" when that pid is dead.
/// </para>
/// </summary>
internal sealed class StatusPipeServer : IDisposable
{
    private const int Instances = 2;
    private readonly CancellationTokenSource _cts = new();

    public static string PipeNameFor(int pwshPid) => $"{NamedPipeServer.BasePipeName}-status.{pwshPid}";

    public string PipeName { get; } = PipeNameFor(Environment.ProcessId);

    public void Start()
    {
        var token = _cts.Token;
        for (int i = 0; i < Instances; i++)
            _ = Task.Run(() => RunInstanceAsync(token), token);
    }

    private async Task RunInstanceAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServer.CreateUserOnlyPipe(PipeName);
                await pipe.WaitForConnectionAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await NamedPipeServer.SendMessageAsync(pipe, ConsoleObservation.Capture(), timeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // A client that went away mid-write, or a transient pipe error:
                // pause briefly and serve the next observer.
                try { await Task.Delay(500, cancellationToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
    }
}

/// <summary>
/// Builds the status message the status pipe sends. Reads the same state the
/// control pipe's get_status reads, from the pipe thread and without the
/// runspace, but changes none of it.
/// </summary>
internal static class ConsoleObservation
{
    public static string Capture()
    {
        var info = new Dictionary<string, object?>
        {
            ["pid"] = Environment.ProcessId,
            ["version"] = MCPModuleInitializer.ServerVersion,
            ["pipe"] = MCPModuleInitializer.GetPipeName(),
            ["name"] = ConsoleTitle.Name,
        };

        // A console under remote control belongs to that session: say so, and
        // nothing about what runs in it, as the control pipe does for a local
        // client.
        if (RemoteControl.IsActive)
        {
            info["status"] = "remote";
            info["note"] = RemoteControl.Describe();
            return JsonSerializer.Serialize(info);
        }

        try { info["cwd"] = ExecutionState.CurrentAiCwd ?? Directory.GetCurrentDirectory(); }
        catch { info["cwd"] = null; }

        if (!MCPModuleInitializer.EngineReady)
        {
            info["status"] = "engine_stopped";
            return JsonSerializer.Serialize(info);
        }

        switch (ExecutionState.Status)
        {
            case "busy":
                info["pipeline"] = Summarize(ExecutionState.CurrentPipeline);
                info["duration"] = Math.Round(ExecutionState.ElapsedSeconds, 1);
                if (PowerShellCommunication.IsAwaitingInput)
                {
                    info["status"] = "awaiting_input";
                    info["note"] = PowerShellCommunication.AwaitingPromptText;
                }
                else
                {
                    info["status"] = "busy";
                    if (ExecutionState.CancelledCommand is not null) info["note"] = "cancelling";
                }
                break;

            case "completed":
                // The AI's command finished while it was away; its output waits
                // to be picked up.
                info["status"] = "completed";
                info["note"] = $"{ExecutionState.PeekCachedOutputs().Count} result(s) not yet read";
                break;

            default:
                if (ExecutionState.IsRunspaceAvailable)
                {
                    info["status"] = "standby";
                }
                else if (ExecutionState.CancelledCommand is { } cancelled)
                {
                    info["status"] = "busy";
                    info["pipeline"] = Summarize(cancelled.Pipeline);
                    info["duration"] = Math.Round(ExecutionState.UserCommandElapsedSeconds, 1);
                    info["note"] = "cancelling";
                }
                else
                {
                    // No heartbeat: the user is running something at the prompt.
                    info["status"] = "user_command";
                    info["duration"] = Math.Round(ExecutionState.UserCommandElapsedSeconds, 1);
                }
                break;
        }

        return JsonSerializer.Serialize(info);
    }

    private const int MaxCommandLength = 120;

    /// <summary>
    /// The command's first line, pipes included, up to 120 characters, with
    /// "..." where anything was left out. Longer than the control pipe's
    /// status line allows, since this is the point of the listing.
    /// </summary>
    internal static string Summarize(string pipeline)
    {
        if (string.IsNullOrEmpty(pipeline)) return "";
        var lines = pipeline.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var first = (lines.FirstOrDefault() ?? "").Trim();
        if (first.Length > MaxCommandLength) return first[..(MaxCommandLength - 3)] + "...";
        return lines.Length > 1 ? first + " ..." : first;
    }
}
