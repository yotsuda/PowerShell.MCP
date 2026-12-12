namespace PowerShell.MCP.Services;

/// <summary>What a console is doing, as the control pipe's get_status and the status pipe both report it.</summary>
internal enum ConsoleStateKind
{
    /// <summary>Under remote control (listening for, or driven by, a remote proxy).</summary>
    Remote,
    /// <summary>An AI command is running (it may be a cancelled one still unwinding).</summary>
    Running,
    /// <summary>An AI command is parked at an interactive prompt such as Read-Host.</summary>
    AwaitingInput,
    /// <summary>An AI command finished while its proxy was away; its output is cached.</summary>
    Completed,
    /// <summary>At the prompt, idle.</summary>
    Ready,
    /// <summary>Not back at its prompt since a cancelled command.</summary>
    CancelUnwinding,
    /// <summary>The user is running something at the prompt (no heartbeat).</summary>
    UserCommand,
}

/// <summary>
/// One reading of what this console is doing, taken from the pipe thread
/// without the runspace. Reading it changes nothing: whatever a caller does
/// about it (get_status marking a running command's output for caching) is
/// the caller's own. Both pipes classify through here, so the control pipe
/// and Get-MCPSession cannot come to tell different stories.
/// </summary>
internal readonly record struct ConsoleState(
    ConsoleStateKind Kind,
    string? Pipeline = null,
    double Duration = 0,
    string? PromptText = null,
    (string Pipeline, double SecondsAgo)? Cancelled = null,
    int CachedCount = 0,
    string? RemoteReason = null)
{
    /// <param name="remoteApplies">
    /// False for a request that comes from the remote proxy itself, which is
    /// told what the console does rather than that it is under remote control.
    /// </param>
    public static ConsoleState Read(bool remoteApplies = true)
    {
        if (remoteApplies && RemoteControl.IsActive)
            return new ConsoleState(ConsoleStateKind.Remote, RemoteReason: RemoteControl.Describe());

        switch (ExecutionState.Status)
        {
            case "busy":
                var pipeline = ExecutionState.CurrentPipeline;
                var elapsed = ExecutionState.ElapsedSeconds;
                // The command may be busy specifically because it is parked at
                // an interactive prompt.
                if (PowerShellCommunication.IsAwaitingInput)
                    return new ConsoleState(ConsoleStateKind.AwaitingInput, pipeline, elapsed,
                        PromptText: PowerShellCommunication.AwaitingPromptText);
                // A cancelled command unwinding (a native child still shutting
                // down) is busy too, but not "running".
                return new ConsoleState(ConsoleStateKind.Running, pipeline, elapsed,
                    Cancelled: ExecutionState.CancelledCommand);

            case "completed":
                return new ConsoleState(ConsoleStateKind.Completed,
                    CachedCount: ExecutionState.PeekCachedOutputs().Count);

            default:
                // Standby, but the runspace is available only with a heartbeat.
                if (ExecutionState.IsRunspaceAvailable)
                    return new ConsoleState(ConsoleStateKind.Ready);
                if (ExecutionState.CancelledCommand is { } cancelled)
                    return new ConsoleState(ConsoleStateKind.CancelUnwinding, cancelled.Pipeline,
                        ExecutionState.UserCommandElapsedSeconds, Cancelled: cancelled);
                return new ConsoleState(ConsoleStateKind.UserCommand,
                    Duration: ExecutionState.UserCommandElapsedSeconds);
        }
    }
}
