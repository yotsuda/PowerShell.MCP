using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Linq;
using System.Text;
using PowerShell.MCP.Proxy.Services;
using PowerShell.MCP.Proxy.Models;
using System.Text.Json;
using PowerShell.MCP.Proxy.Helpers;

namespace PowerShell.MCP.Proxy.Tools;

[McpServerToolType]
public class PowerShellTools
{
    /// <summary>
    /// Finds a ready pipe. Delegates to PipeDiscoveryService.
    /// </summary>
    private static async Task<(string? readyPipeName, bool consoleSwitched, IReadOnlyList<string> closedConsoleMessages, string? allPipesStatusInfo, string? liveCwd, string? activeNotFree, bool aiResultCached)> FindReadyPipeAsync(
        IPipeDiscoveryService pipeDiscoveryService,
        string agentId,
        CancellationToken cancellationToken)
    {
        var result = await pipeDiscoveryService.FindReadyPipeAsync(agentId, cancellationToken);
        return (result.ReadyPipeName, result.ConsoleSwitched, result.ClosedConsoleMessages, result.AllPipesStatusInfo, result.LiveCwd, result.ActiveNotFree, result.AiResultCached);
    }

    /// <summary>
    /// The clause that goes with a "started a new console" / "switched" notice
    /// when the console the AI was using was passed over: which console and
    /// why (<see cref="PipeDiscoveryResult.ActiveNotFree"/>), plus the one
    /// thing a new console appearing does not say — the old one is still this
    /// session's. Kept to a clause: the AI reads it on every such call, and
    /// what to do about a busy console of its own it already knows.
    /// </summary>
    private static string NotFreeClause(string activeNotFree)
        => $"{activeNotFree} and stays with this session.";

    /// <summary>Standalone form, for responses that have no start / switch line to attach it to.</summary>
    private static string? NotFreeNotice(string? activeNotFree)
        => activeNotFree == null ? null : "ℹ️ " + NotFreeClause(activeNotFree);

    /// <summary>
    /// Records a console location the AI was just given (start_console,
    /// get_current_location) as the AI's place on that console, so the
    /// location check in execute_command does not stop the next command to
    /// report it again. No-op when the pipe or the location is unknown.
    /// </summary>
    private static void RecordToldLocation(string agentId, string? pipeName, string? cwd)
    {
        var pid = ConsoleSessionManager.GetPidFromPipeName(pipeName);
        if (pid.HasValue && !string.IsNullOrEmpty(cwd))
            ConsoleSessionManager.Instance.SetLastAiCwd(agentId, pid.Value, cwd);
    }

    /// <summary>
    /// Whether two paths name the same directory. False when either is
    /// missing. Separators are normalized (GetFullPath) and a trailing one
    /// ignored (TrimEndingDirectorySeparator — GetFullPath alone keeps it), so
    /// "C:\Project" and "C:\Project\" match; drive roots ("C:\", "/") keep
    /// theirs. Case-insensitive on Windows, case-sensitive elsewhere. A path
    /// GetFullPath rejects (a provider path such as HKLM:\) is compared as is.
    /// </summary>
    private static bool SameDirectory(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static string Normalize(string path)
        {
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch { return path; }
        }
        return string.Equals(Normalize(a), Normalize(b), comparison);
    }

    private static string FormatBusyStatus(GetStatusResponse status)
        => PipelineHelper.FormatBusyStatus(status.StatusLine, status.Pid, status.Pipeline, status.Duration ?? 0);

    /// <summary>
    /// Collects cached outputs and busy status from all pipes (via
    /// PipeDiscoveryService) and from the remote consoles with a result
    /// pending (via RemoteConsoleTools). Every response that carries other
    /// consoles' results goes through here, so a remote command that outran
    /// its timeout comes back with the next tool call of any kind — local or
    /// remote — exactly as a local console's cached output does.
    /// </summary>
    private static async Task<(string completedOutput, string busyStatusInfo)> CollectAllCachedOutputsAsync(
        IPipeDiscoveryService pipeDiscoveryService,
        string agentId,
        string? excludePipeName,
        CancellationToken cancellationToken)
    {
        var result = await pipeDiscoveryService.CollectAllCachedOutputsAsync(agentId, excludePipeName, cancellationToken);
        var (remoteCompleted, remoteBusy) = await RemoteConsoleTools.CollectPendingAsync(agentId, cancellationToken);
        // A console found dead while collecting is reported with the
        // collected results: it is news about another console, like them.
        return (PipelineHelper.JoinBlocks(result.ClosedConsoles, result.CompletedOutput, remoteCompleted),
                PipelineHelper.JoinBlocks(result.BusyStatusInfo, remoteBusy));
    }

    private static string GetConsoleName(string? pipeName)
        => ConsoleSessionManager.Instance.GetConsoleDisplayName(pipeName);

    /// <summary>
    /// The "console was closed" line for a pipe that is gone, with the reason
    /// the console noted if it closed itself (see <see cref="ClosedConsoleNotices"/>).
    /// Call BEFORE ClearDeadPipe, which forgets the display name.
    /// </summary>
    private static string DescribeClosedPipe(string agentId, string? pipeName)
    {
        var name = GetConsoleName(pipeName);
        var pid = ConsoleSessionManager.GetPidFromPipeName(pipeName);
        var reason = pid.HasValue
            ? ClosedConsoleNotices.TakeReason(ConsoleSessionManager.Instance.ProxyPid, agentId, pid.Value)
            : null;
        var alive = reason == null && pid.HasValue && ClosedConsoleNotices.IsProcessAlive(pid.Value);
        return ClosedConsoleNotices.Describe(name, reason, alive);
    }

    /// <summary>
    /// Sets the console window title if not already set. A console gets its name
    /// here exactly once: when this proxy started it (<paramref name="launched"/>,
    /// from StartConsoleInternal) or when it took over an unnamed console (a
    /// user's Import-Module, a prior session's). Either way the user is told,
    /// through the AI, which console it now works in (see TakeUserReportBlock).
    /// </summary>
    private static async Task SetConsoleTitleAsync(IPowerShellService powerShellService, string pipeName, string agentId, CancellationToken cancellationToken, bool launched = false)
    {
        var pid = ConsoleSessionManager.GetPidFromPipeName(pipeName);
        if (pid == null) return;

        var title = ConsoleSessionManager.Instance.TryAssignNameToPid(pid.Value);
        if (title == null) return;
        await powerShellService.SetWindowTitleAsync(pipeName, title, cancellationToken);
        ConsoleSessionManager.Instance.QueueUserReport(agentId, launched
            ? $"Started a new console {title}."
            : $"Named an existing console {title} and attached to it.");
    }

    /// <summary>
    /// The 📣 block for the agent's queued reports, or null when there are none.
    /// The user watches the consoles but cannot tell from them which one the AI
    /// is working in, so passing these on is required, not optional.
    /// </summary>
    internal static string? TakeUserReportBlock(string agentId)
    {
        var reports = ConsoleSessionManager.Instance.TakeUserReports(agentId);
        if (reports.Count == 0) return null;
        return "📣 Required: tell the user this in your reply, in their language (they cannot otherwise tell which console you work in): "
            + string.Join(" ", reports);
    }

    /// <summary>
    /// Shows the green claim notice on a console that was just claimed — the
    /// visible counterpart to the yellow "AI session disconnected" notice the
    /// polling engine prints when a console loses its owner. Uses the
    /// caller-supplied banner when present, otherwise the default
    /// "AI session connected." line, so a custom banner naturally REPLACES
    /// (never doubles) the generic notice. Rendered as a silent command (no
    /// command echo) with a trailing prompt so the console is left ready.
    /// </summary>
    internal static async Task ShowClaimNoticeAsync(IPowerShellService powerShellService, string pipeName, string? banner, CancellationToken cancellationToken)
    {
        var message = string.IsNullOrEmpty(banner) ? "AI session connected." : banner;
        var escaped = message.Replace("'", "''");
        await powerShellService.ExecuteSilentAsync(
            pipeName,
            $"[Console]::WriteLine(); [Console]::WriteLine(); Write-Host '{escaped}' -ForegroundColor Green; [Console]::WriteLine(); try {{ $p = (& {{ prompt }}) -join ''; if (-not $p) {{ $p = 'PS> ' }}; [Console]::Write($p + \"`e[0K\") }} catch {{ [Console]::Write(\"PS $((Get-Location).Path)> `e[0K\") }}",
            cancellationToken);
    }

    /// <summary>
    /// Resolves the agent ID from is_subagent and agent_id parameters.
    /// If is_subagent=true and agent_id is empty, allocates a new ID.
    /// Returns (agentId, isNewlyAllocated, errorMessage).
    /// </summary>
    private static (string agentId, bool isNewlyAllocated, string? error) ResolveAgentId(bool isSubAgent, string? agentId)
        => ResolveAgentId(isSubAgent, agentId, ConsoleSessionManager.RequireAgentId);

    /// <param name="requireAgentId">--require-agent-id: the shared "default" agent is refused.</param>
    internal static (string agentId, bool isNewlyAllocated, string? error) ResolveAgentId(bool isSubAgent, string? agentId, bool requireAgentId)
    {
        if (!string.IsNullOrEmpty(agentId))
        {
            // Validate provided agent_id
            var resolved = agentId!;
            if (resolved == "default" && requireAgentId)
                return (resolved, false, AgentIdRequiredError);
            if (!ConsoleSessionManager.Instance.IsValidAgentId(resolved))
                return (resolved, false, InvalidAgentIdError(resolved, requireAgentId));
            return (resolved, false, null);
        }

        if (isSubAgent)
        {
            // Allocate new agent ID: under --require-agent-id it stands for a
            // conversation, whose last console is kept (see ConversationIdPrefix).
            var newId = ConsoleSessionManager.Instance.AllocateSubAgentId(forConversation: requireAgentId);
            return (newId, true, null);
        }

        if (requireAgentId)
            return ("default", false, AgentIdRequiredError);
        return ("default", false, null);
    }

    /// <summary>
    /// Checks the agent_id of a wait_for_completion call, which never allocates
    /// one: it needs an id that an earlier call returned.
    /// </summary>
    internal static (string agentId, string? error) ValidateWaitAgentId(string? agentId, bool isSubAgent, bool requireAgentId)
    {
        if (isSubAgent && string.IsNullOrEmpty(agentId))
            return ("default", requireAgentId
                ? "❌ wait_for_completion needs the agent_id returned by start_console: call start_console with is_subagent=true first, then pass that agent_id."
                : "❌ Sub-agents must obtain an agent_id by calling start_console, get_current_location, or execute_command with is_subagent=true before calling wait_for_completion.");

        var id = string.IsNullOrEmpty(agentId) ? "default" : agentId!;
        if (id == "default" && requireAgentId)
            return (id, AgentIdRequiredError);
        if (!ConsoleSessionManager.Instance.IsValidAgentId(id))
            return (id, InvalidAgentIdError(id, requireAgentId));
        return (id, null);
    }

    internal const string AgentIdRequiredError = "❌ No agent_id: this server runs with --require-agent-id, so the shared default console pool is disabled. Call start_console with is_subagent=true once, then pass the returned agent_id on every call (wait_for_completion and close_console included).";

    // With --require-agent-id every conversation holds an agent_id, so the
    // message must not talk about sub-agents only.
    internal static string InvalidAgentIdError(string agentId, bool requireAgentId) => requireAgentId
        ? $"❌ Invalid agent_id '{agentId}'. Call start_console with is_subagent=true to obtain a valid agent_id (a restarted proxy forgets the ones it issued), then pass it on every call. Do not pass arbitrary strings as agent_id."
        : $"❌ Invalid agent_id '{agentId}'. Sub-agents must first call start_console with is_subagent=true to obtain a valid agent_id. Do not pass arbitrary strings as agent_id.";

    /// <summary>
    /// Prepends the 🔑 agent_id notice to a tool response when a new sub-agent
    /// ID was just allocated. No-op for the common case (isNewlyAllocated=false),
    /// so this can be applied unconditionally to every return path of a tool method.
    /// Centralizing the emit here is what guarantees the notice can't be dropped by
    /// timeout / cached-completed / error / busy-route / drift-bail / auto-start
    /// branches the way it was when each branch had to remember to add it.
    /// </summary>
    private static string PrependAgentIdNoticeIfNew(string body, bool isNewlyAllocated, string agentId)
    {
        // Every return path of a console tool comes through here, so this is also
        // where the queued 📣 console reports are guaranteed to reach the AI.
        var report = TakeUserReportBlock(agentId);
        if (report != null) body = $"{report}\n\n{body}";
        if (!isNewlyAllocated) return body;
        return $"🔑 Your agent_id is: {agentId} — pass this in all subsequent tool calls.\n\n{body}";
    }

    [McpServerTool]
    [Description("Retrieves the current location and all available drives (providers) from the PowerShell session. Returns a JSON document with a system section (OS, PowerShell version, host, user, culture, timezone) and an available_drives array (each drive's name, provider, root, and current path). Call this when you need to understand the current PowerShell context, as users may change location during the session. When executing multiple execute_command commands in succession, calling once at the beginning is sufficient.")]
    public static async Task<string> GetCurrentLocation(
        IPowerShellService powerShellService,
        IPipeDiscoveryService pipeDiscoveryService,
        [Description("Agent ID for sub-agent console isolation. Obtain this by calling start_console with is_subagent=true. Do not pass arbitrary strings.")]
        string? agent_id = null,
        [Description("Set to true if you are a sub-agent. A unique agent_id will be allocated and returned in the response. Use that agent_id for all subsequent tool calls.")]
        bool is_subagent = false,
        CancellationToken cancellationToken = default)
    {
        var (agentId, isNewlyAllocated, error) = ResolveAgentId(is_subagent, agent_id);
        // Wrap every return so the 🔑 notice can never be dropped on a sub-agent's
        // first call regardless of which branch builds the response.
        string Wrap(string r) => PrependAgentIdNoticeIfNew(r, isNewlyAllocated, agentId);
        if (error != null)
            return Wrap(error);

        // Find a ready pipe
        var (readyPipeName, consoleSwitched, closedConsoleMessages, allPipesStatusInfo, liveCwd, activeNotFree, _) = await FindReadyPipeAsync(pipeDiscoveryService, agentId, cancellationToken);

        if (readyPipeName == null)
        {
            // No ready pipe - auto-start (StartConsole includes busy info collection).
            // Pass is_subagent: false because the sub-agent ID was already allocated
            // here; if we passed it as true the inner StartConsole would skip its own
            // ResolveAgentId allocation but our Wrap would still add the notice. Either
            // shape works; passing false makes the inner call's intent explicit.
            // StartConsole runs its own discovery, which no longer sees the
            // moment that sent us here, so the reason is added from this one.
            Console.Error.WriteLine($"[INFO] No ready PowerShell console found, auto-starting... Reason: {allPipesStatusInfo}");
            return Wrap(PipelineHelper.JoinBlocks(
                NotFreeNotice(activeNotFree),
                await StartConsole(powerShellService, pipeDiscoveryService, agent_id: agentId, is_subagent: false, cancellationToken: cancellationToken)));
        }

        try
        {
            // Set console window title if this was a newly claimed (unowned) console.
            // Without this, get_current_location as the first tool call after the user
            // ran Import-Module PowerShell.MCP would leave the title as the placeholder
            // "#PID ____" until some other tool that handles consoleSwitched runs.
            if (consoleSwitched)
            {
                await SetConsoleTitleAsync(powerShellService, readyPipeName, agentId, cancellationToken);
                await ShowClaimNoticeAsync(powerShellService, readyPipeName, null, cancellationToken);
            }

            // First attach for this agent (resume / cold-start). Unlike
            // execute_command, get_current_location is a query — its whole job
            // is to report where the console is, so we PRESERVE the (possibly
            // user-prepared) cwd and do not move to $HOME. We only surface the
            // "new server session" notice so the AI knows prior variables/modules
            // may not be present. Only fires on a genuine first reclaim
            // (consoleSwitched); mid-session switches return false.
            string? newSessionNotice = null;
            if (consoleSwitched && ConsoleSessionManager.Instance.TryMarkFirstAttach(agentId))
            {
                newSessionNotice = BuildNewSessionNotice(GetConsoleName(readyPipeName), liveCwd ?? "the console's current location", null);
            }

            // Get location (DLL will include its own cached outputs automatically)
            var result = await powerShellService.GetCurrentLocationFromPipeAsync(readyPipeName, cancellationToken);

            // The AI has just been told where this console is: that is its
            // place now, so the next execute_command runs there rather than
            // stopping to say the same thing again.
            RecordToldLocation(agentId, readyPipeName, liveCwd);

            // Collect completed outputs and busy status info from other pipes
            var (completedOutputs, busyStatusInfo) = await CollectAllCachedOutputsAsync(pipeDiscoveryService, agentId, readyPipeName, cancellationToken);

            // The active console was passed over for another of the agent's
            // consoles: say so, as execute_command does. Only the branch that
            // starts a new console said it (seen 2026-11-19: the location came
            // from another console with no word on why).
            var switchNotice = activeNotFree != null && newSessionNotice == null
                ? $"ℹ️ Switched to existing console {GetConsoleName(readyPipeName)}. {NotFreeClause(activeNotFree)}"
                : null;

            // Build response: closedConsoles + busyStatusInfo + switch notice + completedOutputs + agentId info + result
            return Wrap(PipelineHelper.JoinBlocks(
                string.Join("\n", closedConsoleMessages),
                newSessionNotice,
                busyStatusInfo,
                switchNotice,
                completedOutputs,
                result));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] GetCurrentLocation failed: {ex.Message}");
            return Wrap($"Failed to get current location: {ex.Message}\n\nPlease try again. A new console will be started automatically if needed.");
        }
    }

    [McpServerTool]
    [Description(@"Interrupt the command currently running in the agent's active console. Stops a runaway/long-running PowerShell pipeline (Start-Sleep, a loop, a slow cmdlet) by stopping the running pipeline, AND sends Ctrl+C to break a native CLI that is looping or waiting on stdin (git, npm, ssh, ping, etc.). A command stuck in a non-cooperative blocking call (e.g. [Threading.Thread]::Sleep, a blocking socket/read) may NOT stop — use close_console for that. It also does NOT cancel a PowerShell host prompt (Read-Host, a missing mandatory parameter, Get-Credential) — those are reported as 'awaiting_input', recovered by answering at the console or close_console. Targets the agent's active console directly — it does NOT route to a different console.")]
    public static async Task<string> Cancel(
        IPowerShellService powerShellService,
        [Description("Agent ID for sub-agent console isolation. Obtain this by calling start_console with is_subagent=true.")]
        string? agent_id = null,
        [Description("Set to true if you are a sub-agent.")]
        bool is_subagent = false,
        CancellationToken cancellationToken = default)
    {
        var (agentId, isNewlyAllocated, resolveError) = ResolveAgentId(is_subagent, agent_id);
        string Wrap(string r) => PrependAgentIdNoticeIfNew(r, isNewlyAllocated, agentId);
        if (resolveError != null)
            return Wrap(resolveError);

        var pipeName = ConsoleSessionManager.Instance.GetActivePipeName(agentId);
        if (pipeName == null)
            return Wrap("No active console to cancel. Run a command first with execute_command.");

        var ack = await powerShellService.CancelAsync(pipeName, cancellationToken);
        if (ack == null || ack.Status != "success")
            return Wrap($"Cancel request to console {GetConsoleName(pipeName)} failed or was not acknowledged. The console may have already finished or been closed.");

        var endedNote = ack.Ended is { Count: > 0 }
            ? $" Still running 2 s after the Ctrl+C, so ended: {string.Join(", ", ack.Ended)} — anything it was writing may be incomplete."
            : "";
        return Wrap($"✓ Interrupt sent to console {GetConsoleName(pipeName)} (Ctrl+C + pipeline stop).{endedNote} A running PowerShell pipeline or native CLI should now be stopped and the console back to ready; a command stuck in a non-cooperative blocking call may still be running (use close_console). Call execute_command (or get_current_location) to confirm and to drain any output the cancelled command produced.");
    }

    /// <summary>
    /// Refusal text for a close_console PID this session holds no pipe for.
    /// "Not owned" used to be the only answer, and it reads as an ownership
    /// fault even when the console is simply gone: typically an idle standby
    /// console that closed itself minutes earlier. The three cases call for
    /// different follow-ups, so each gets its own message.
    /// </summary>
    internal static string BuildCloseRefusal(int pid, string ownedList, bool processRunning, bool isMcpConsole)
    {
        if (!processRunning)
        {
            return $"PID {pid} is no longer running, so there is nothing to close: the console has already exited " +
                   "(for example, an idle standby console that closed itself after a period without use). " +
                   $"Consoles owned by this session: {ownedList}.";
        }

        if (isMcpConsole)
        {
            return $"PID {pid} is a PowerShell.MCP console, but it belongs to another session or agent, or was started by a user " +
                   $"(owned by this session: {ownedList}). Refusing to close it.";
        }

        return $"PID {pid} is not a PowerShell.MCP console owned by this session (owned: {ownedList}). Refusing to close it.";
    }

    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [McpServerTool]
    [Description(@"Forcibly close (kill) a PowerShell console by its PID. Use to abandon a console paused at an interactive prompt (see the awaiting-input notice) or stuck on a runaway command. The PID is the number shown in tool output as '#<pid> <name>'. Only consoles owned by this session can be closed. Any undrained output the console still holds from an already-finished command — including on a busy console that is running a new command while an earlier result sits uncollected — is harvested and returned in this response before the console is killed, and so is what a command still running there has shown so far. The next command auto-starts a fresh console.

If the target has unsubmitted text at its prompt, a human is typing in it: the first call REFUSES, closes nothing, and leaves its pending output untouched. Call close_console for the same pid again to close it anyway — the retry is the confirmation, so only repeat it if you actually intend to kill a console someone is using. A console that is merely awaiting_input (a program waiting on Read-Host, not a human mid-keystroke) closes on the first call as usual.")]
    public static async Task<string> CloseConsole(
        IPowerShellService powerShellService,
        [Description("PID of the console to close (the number in '#<pid> <name>').")]
        int pid,
        [Description("Agent ID for sub-agent console isolation. Obtain this by calling start_console with is_subagent=true.")]
        string? agent_id = null,
        [Description("Set to true if you are a sub-agent.")]
        bool is_subagent = false,
        CancellationToken cancellationToken = default)
    {
        var (agentId, isNewlyAllocated, resolveError) = ResolveAgentId(is_subagent, agent_id);
        string Wrap(string r) => PrependAgentIdNoticeIfNew(r, isNewlyAllocated, agentId);
        if (resolveError != null)
            return Wrap(resolveError);

        var sessionManager = ConsoleSessionManager.Instance;

        // Safety: only kill a pwsh that this proxy/agent actually owns a pipe
        // for — never an arbitrary PID.
        var ownedPids = sessionManager.EnumeratePipes(sessionManager.ProxyPid, agentId)
            .Select(ConsoleSessionManager.GetPidFromPipeName)
            .Where(p => p.HasValue)
            .Select(p => p!.Value)
            .ToHashSet();

        if (!ownedPids.Contains(pid))
        {
            var known = ownedPids.Count > 0 ? string.Join(", ", ownedPids.OrderBy(p => p)) : "none";
            var isMcpConsole = sessionManager.EnumeratePipes()
                .Select(ConsoleSessionManager.GetPidFromPipeName)
                .Any(p => p == pid);
            return Wrap(BuildCloseRefusal(pid, known, IsProcessRunning(pid), isMcpConsole));
        }

        var pipeName = ConsoleSessionManager.GetPipeNameForPids(sessionManager.ProxyPid, agentId, pid);

        // Human-presence gate. Probe with get_status FIRST — it has no side
        // effects, unlike the drain below, which consumes the console's cached
        // output. Draining before a possible refusal would swallow that output
        // on a console we then leave alive, and it would look to the AI like the
        // result simply vanished.
        bool probeOk = false;
        bool typedText = false;
        double sampleAge = -1;
        GetStatusResponse? status = null;
        try
        {
            var st = await powerShellService.GetStatusFromPipeAsync(pipeName, cancellationToken);
            if (st != null)
            {
                probeOk = true;
                typedText = st.TypedText;
                sampleAge = st.TypedTextAgeSeconds;
                status = st;
            }
        }
        catch (Exception ex)
        {
            // Fail open — see CloseConsoleGuard: an unreachable console is
            // precisely what close_console exists to deal with.
            Console.Error.WriteLine($"[WARN] CloseConsole presence probe for #{pid} failed: {ex.Message}");
        }

        if (CloseConsoleGuard.Evaluate(pipeName, typedText, sampleAge, probeOk) == CloseDecision.Refuse)
        {
            // Deliberately a normal successful result, never an error: the retry
            // is the confirmation, so anything that auto-retries errors would
            // turn a refusal into a kill.
            return Wrap(
                $"⚠ Console #{pid} has unsubmitted text at its prompt — a human appears to be typing there. " +
                $"NOT closed, and its pending output was left untouched.\n\n" +
                $"If you still need to close it, call close_console for the same pid again within " +
                $"{CloseConsoleGuard.ArmTtlSeconds}s and it will close without this check.");
        }

        // Before killing, harvest any undrained output the console is still
        // holding, REGARDLESS of its current status. A console that finished a
        // command while the AI wasn't listening parks the result in the DLL's
        // local cache — and this is not limited to the "completed" status: a
        // BUSY console (running a new command) can still be holding an earlier
        // command's undrained output, because ExecutionState.Status reports
        // "busy" and masks the pending cache. consume_output only pulls
        // already-cached completed results — it never touches the running
        // command and returns empty when there is nothing — so it is safe in
        // every state. Killing without this would silently discard that output.
        // Best-effort: a console mid-teardown or an unreachable pipe must never
        // block the close, so any failure here just proceeds to kill.
        string? drainedOutput = null;
        try
        {
            var output = await powerShellService.ConsumeOutputFromPipeAsync(pipeName, cancellationToken);
            if (!string.IsNullOrEmpty(output))
                drainedOutput = output;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] CloseConsole drain for #{pid} failed: {ex.Message}");
        }

        // The command the close is about to end never finishes, so its result
        // is never built: what it has shown so far is read now, or it dies
        // with the process (#61). Often that is what tells the AI why it hung.
        // Read from the pipe thread, which answers while the command runs; a
        // console that does not answer in time is closed anyway.
        string? runningOutput = null;
        if (status?.Status is "busy" or "awaiting_input")
        {
            try
            {
                var shown = await powerShellService.ReadRunningOutputFromPipeAsync(pipeName, cancellationToken)
                    .WaitAsync(RunningOutputTimeout, cancellationToken);
                if (shown != null)
                    runningOutput = FormatRunningOutput(status.Pipeline, shown);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[WARN] CloseConsole running output for #{pid} failed: {ex.Message}");
            }
        }

        try
        {
            ConsoleTermination.Terminate(pid);
        }
        catch (ArgumentException)
        {
            // Process already gone — fall through to clear tracking.
        }
        catch (Exception ex)
        {
            return Wrap($"Failed to close console #{pid}: {ex.Message}");
        }

        sessionManager.ClearDeadPipe(agentId, pipeName);
        CloseConsoleGuard.Disarm(pipeName);

        return Wrap(PipelineHelper.JoinBlocks(
            drainedOutput,
            runningOutput,
            $"✓ Closed console #{pid}. The next command will auto-start a fresh console."));
    }

    private static readonly TimeSpan RunningOutputTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// What the command close_console ended had shown, under its own heading so
    /// it is not taken for a finished result. "In its console": output that
    /// PowerShell had not written yet is not there — chiefly a table, which
    /// Out-Host holds back until more objects arrive or the pipeline ends.
    /// </summary>
    internal static string FormatRunningOutput(string? pipeline, string shown)
    {
        var heading = "⚠ What the command still running had shown in its console when the console was closed";
        if (!string.IsNullOrEmpty(pipeline)) heading += $" | Pipeline: {pipeline}";
        return string.IsNullOrWhiteSpace(shown)
            ? heading + "\nIt had shown nothing."
            : heading + "\n" + shown;
    }

    /// <summary>
    /// Carries the resolved agent id back out of a handler that allocates it
    /// internally, so the [McpServerTool] shell knows which console to stash
    /// an undelivered response on.
    /// </summary>
    private sealed class AgentIdBox
    {
        public string? Value;
    }

    /// <summary>
    /// Tells a caller of ExecuteCommandCore whether the pipeline was refused
    /// by the location check — so the busy auto-route does not announce
    /// "executed automatically" over a reply that says it was not.
    /// </summary>
    private sealed class CallOutcome
    {
        public bool NotExecuted;
    }

    // The stash keeps whatever the response was, including a timeout notice
    // whose "use wait_for_completion / cancel / close_console" guidance was
    // true when written and may well be obsolete by the time it is read. It is
    // kept anyway — a timeout response also carries output drained from other
    // consoles, which dropping it would destroy — so the banner has to warn
    // that this is a snapshot rather than the current state.
    private const string UndeliveredResultNotice =
        "⚠ Result of an earlier tool call that the client had already given up on (timeout or cancel), delivered here instead. "
        + "It is a snapshot from that moment: any instruction inside it (wait_for_completion, cancel, close_console) may no longer apply — check the current state before acting on it.";

    /// <summary>
    /// Delivery guard for a response the MCP client may no longer be
    /// listening for.
    ///
    /// When a client cancels a call — Claude Code sends
    /// <c>notifications/cancelled</c> on its tool timeout, which the MCP SDK
    /// turns into the cancellation of this token — the JSON-RPC response we
    /// are about to return is dropped: nothing is registered against its id
    /// any more. For a pipeline that finished normally that is not a delay
    /// but a loss, because the DLL already emptied the console's cache into
    /// this very response (NamedPipeServer's "success" branch calls
    /// ConsumeCachedOutputs). Nobody holds a second copy.
    ///
    /// So push the response back into the console's cache. Every existing
    /// drain point picks it up on the next tool call — execute_command's
    /// Completed branch, wait_for_completion, CollectAllCachedOutputsAsync —
    /// and ExecutionState.Status flips to "completed", so the console
    /// advertises that it is holding something.
    ///
    /// This is a net, not the primary defence: a client that abandons a call
    /// WITHOUT sending notifications/cancelled leaves the token unsignalled
    /// and this never fires. Keeping the DLL-side execute_command timeout
    /// below the client's tool timeout stays the mechanism that actually
    /// guarantees delivery.
    /// </summary>
    private static async Task<string> StashIfCancelledAsync(
        IPowerShellService powerShellService,
        string? agentId,
        string response,
        CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(response))
            return response;

        if (string.IsNullOrEmpty(agentId))
        {
            Console.Error.WriteLine("[WARN] Client cancelled the call before an agent was resolved - response could not be preserved.");
            return response;
        }

        var sessionManager = ConsoleSessionManager.Instance;

        // Any of the agent's live consoles will do. The response can hold
        // output drained from several of them at once (CollectAllCachedOutputs),
        // so it does not belong to one console in particular, and the active
        // pipe name can be stale — the console may have been closed between the
        // pipeline finishing and this pushback, which is exactly the case
        // wait_for_completion's closed-console branch reports. Falling back
        // keeps the text alive on a console that is still there instead of
        // discarding it with the one that went away.
        var active = sessionManager.GetActivePipeName(agentId);
        var candidates = new List<string>();
        if (active != null) candidates.Add(active);
        candidates.AddRange(sessionManager.EnumeratePipes(sessionManager.ProxyPid, agentId)
            .Where(p => p != active));

        var payload = UndeliveredResultNotice + "\n\n" + response;
        foreach (var pipeName in candidates)
        {
            try
            {
                if (await powerShellService.CacheOutputToPipeAsync(pipeName, payload))
                {
                    Console.Error.WriteLine($"[INFO] Client cancelled the call; response re-cached on console {sessionManager.GetConsoleDisplayName(pipeName)} for delivery on the next tool call.");
                    return response;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WARN] Re-cache attempt on {pipeName} threw: {ex.Message}");
            }
        }

        // The DLL already emptied its cache into the response we are holding,
        // so with no console left to take it back there is no other copy.
        Console.Error.WriteLine($"[WARN] Client cancelled the call and none of the agent's {candidates.Count} console(s) accepted the pushback - the result is lost.");
        return response;
    }

    [McpServerTool]
    // Keep this under 2048 characters: Claude Code truncates longer tool
    // descriptions there (it logged "truncated from 3680 to 2048 chars"),
    // and whatever falls past the cut never reaches the AI. Most important
    // guidance first, in case another client cuts shorter.
    [Description(@"Execute PowerShell cmdlets and CLI tools (git, dotnet, npm, ...) in a persistent pwsh console shared with the user. This is your primary tool for any shell task: navigation, git, build/test, files, processes, environment. Modules, variables, functions, cwd and authentication persist across calls; install any PowerShell Gallery module and learn it via Get-Help.

⚠️ Variable scope: each call runs in its own scope, so $x = ... is gone by the next call. Use $script:x (or $global:x) to keep a value.

⚠️ Double-quoted strings expand: ""$var"", ""$(expr)"". Use single quotes for literal text.

📝 Text files: ALWAYS use these cmdlets, and prefer them over the host application's own file read/edit/search tools. NEVER use Set-Content, Out-File or [IO.File]::Write*.
Show-TextFiles (view; -Pattern/-Contains search, -Recurse; -Context 0 lists matching lines only), Add-LinesToFile (insert, or create a new file), Update-LinesInFile, Update-MatchInFile, Remove-LinesFromFile.
Pass every -Content / -OldText / -Replacement through var1...var8: literal strings injected as $var1...$var8, untouched by the parser, so $, backtick and quotes in source code stay intact. Eight slots let one call carry several edits. Example: Update-MatchInFile app.cs -OldText $var1 -Replacement $var2
Details: Get-Help <cmdlet> -Examples

⚠️ A native command that prints nothing and never returns, with its CPU idle, is not slow: it is queued behind this console's input read and will not return on its own. Re-run it detached with stdin from NUL:
cmd /d /s /c ""<command> < NUL > out.log 2>&1""
Rare: git, node, npm, python, dotnet, curl, ssh are unaffected; programs that probe the console at startup (e.g. LilyPond) hit it.")]
    public static async Task<string> ExecuteCommand(
        IPowerShellService powerShellService,
        IPipeDiscoveryService pipeDiscoveryService,
        McpServer mcpServer,
        [Description("The PowerShell command or pipeline to execute. Multi-line commands (if, loops, try-catch, etc.) are supported.")]
        string pipeline,
        [Description("Timeout in seconds (default: as long as the connected MCP client is known to wait — up to 30 minutes for a client that moves a long call to the background and delivers its result when it ends, as Claude Code does). Automatically capped to that, so a longer value is silently reduced. On timeout, execution continues in background and result is cached for retrieval on next tool call. PowerShell host prompts (Read-Host, Get-Credential, a missing mandatory parameter) return control immediately as awaiting_input regardless of this value. Use 0 for native CLIs that wait on stdin (e.g., cmd /c pause, ssh, npm login) so the call returns at once instead of waiting out the timeout.")]
        int timeout_seconds = TimeoutCeiling.UseCeiling,
        [Description("Literal string value injected as $var1 in the pipeline, bypassing the PowerShell parser.")]
        string? var1 = null,
        [Description("Literal string value injected as $var2 in the pipeline, bypassing the PowerShell parser.")]
        string? var2 = null,
        [Description("Literal string value injected as $var3 in the pipeline, bypassing the PowerShell parser.")]
        string? var3 = null,
        [Description("Literal string value injected as $var4 in the pipeline, bypassing the PowerShell parser.")]
        string? var4 = null,
        [Description("Literal string value injected as $var5 in the pipeline, bypassing the PowerShell parser.")]
        string? var5 = null,
        [Description("Literal string value injected as $var6 in the pipeline, bypassing the PowerShell parser.")]
        string? var6 = null,
        [Description("Literal string value injected as $var7 in the pipeline, bypassing the PowerShell parser.")]
        string? var7 = null,
        [Description("Literal string value injected as $var8 in the pipeline, bypassing the PowerShell parser.")]
        string? var8 = null,
        [Description("Agent ID for sub-agent console isolation. Obtain this by calling start_console with is_subagent=true. Do not pass arbitrary strings.")]
        string? agent_id = null,
        [Description("Set to true if you are a sub-agent. A unique agent_id will be allocated and returned in the response. Use that agent_id for all subsequent tool calls.")]
        bool is_subagent = false,
        RequestContext<CallToolRequestParams>? request = null,
        CancellationToken cancellationToken = default)
    {
        // How long we may block before the DLL has to hand back a timeout
        // depends on how long THIS client is willing to wait, which we can
        // only infer from the identity it gave in the MCP handshake.
        TimeoutCeiling.ObserveClient(mcpServer?.ClientInfo?.Name, mcpServer?.ClientInfo?.Version);

        // Build the variables dictionary from the var1…var8 slots. Numbered
        // slots rather than an array: $var3 reads unambiguously in a pipeline
        // and in a conversation, the var1/var2 requirement of the editing
        // cmdlets stays checkable by name, and plain string parameters are
        // what every MCP client handles reliably.
        var variables = BuildVariables(var1, var2, var3, var4, var5, var6, var7, var8);

        // Thin delivery-guard shell around the real handler. The busy
        // auto-route recursion inside re-enters ExecuteCommandCore directly,
        // so a nested call never stashes its own slice of a response the
        // outer call is about to stash whole.
        var agentIdBox = new AgentIdBox();
        // Clock the whole call, not just the pipeline: everything before
        // dispatch (console discovery, claim, a cold spawn) is spent out of
        // the same budget the client is counting down. See
        // TimeoutCeiling.RemainingFor.
        var callClock = System.Diagnostics.Stopwatch.StartNew();
        var response = await ExecuteCommandCore(
            powerShellService, pipeDiscoveryService, pipeline, timeout_seconds,
            variables, agent_id, is_subagent, agentIdBox, callClock, cancellationToken,
            progress: ProgressRelay.For(mcpServer, request?.Params?.ProgressToken));
        return await StashIfCancelledAsync(powerShellService, agentIdBox.Value, response, cancellationToken);
    }

    /// <summary>
    /// The var1…varN slots as the dictionary the console injects; null when
    /// no slot was given. Exposed for tests.
    /// </summary>
    internal static Dictionary<string, string>? BuildVariables(params string?[] slots)
    {
        Dictionary<string, string>? variables = null;
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i] == null) continue;
            variables ??= new Dictionary<string, string>();
            variables[$"var{i + 1}"] = slots[i]!;
        }
        return variables;
    }

    /// <summary>
    /// The execute_command handler proper. Split out from the
    /// [McpServerTool] entry point above so the busy auto-route recursion
    /// re-enters here rather than through the cancellation stash.
    /// </summary>
    private static async Task<string> ExecuteCommandCore(
        IPowerShellService powerShellService,
        IPipeDiscoveryService pipeDiscoveryService,
        string pipeline,
        int timeout_seconds,
        Dictionary<string, string>? parsedVariables,
        string? agent_id,
        bool is_subagent,
        AgentIdBox? agentIdBox,
        System.Diagnostics.Stopwatch callClock,
        CancellationToken cancellationToken,
        CallOutcome? outcome = null,
        bool autoRouteRetry = false,
        ProgressRelay? progress = null)
    {
        // Clamp to the ceiling in force for the connected client (see
        // TimeoutCeiling): blocking past what the client will wait for turns
        // a completed pipeline's output into something only a cancellation
        // notification can rescue.
        timeout_seconds = TimeoutCeiling.Clamp(TimeoutCeiling.Requested(timeout_seconds), 0);

        var var1 = parsedVariables?.GetValueOrDefault("var1");
        var var2 = parsedVariables?.GetValueOrDefault("var2");

        var (agentId, isNewlyAllocated, resolveError) = ResolveAgentId(is_subagent, agent_id);
        // Hand the resolved id to the [McpServerTool] shell: for a sub-agent's
        // first call the id is minted here, and the shell needs it to pick the
        // console that an undelivered response gets stashed on.
        if (agentIdBox != null) agentIdBox.Value = agentId;
        // Wrap every return so the 🔑 notice can never be dropped on a sub-agent's
        // first call regardless of which branch builds the response. It also
        // puts in front, once, the earlier result drained from this console
        // before the location check (see below): that result is older than
        // anything this call produces, so it comes first, whichever branch returns.
        // The busy auto-route's retry (autoRouteRetry) leaves the 📣 reports to
        // the outer call, which puts its own blocks in front of this answer: taken
        // here, the 📣 line landed in the middle of the response (seen 2026-11-19).
        string? drainedBeforeRun = null;
        string Wrap(string r)
        {
            var earlier = drainedBeforeRun;
            drainedBeforeRun = null;
            var body = PipelineHelper.JoinBlocks(earlier, r);
            return autoRouteRetry ? body : PrependAgentIdNoticeIfNew(body, isNewlyAllocated, agentId);
        }
        if (resolveError != null)
            return Wrap(resolveError);

        var sessionManager = ConsoleSessionManager.Instance;
        // Find a ready pipe
        var (readyPipeName, consoleSwitched, closedConsoleMessages, allPipesStatusInfo, liveCwd, activeNotFree, aiResultCached) = await FindReadyPipeAsync(pipeDiscoveryService, agentId, cancellationToken);

        // The startup notice surfaces "spawned a new console" / "switched
        // to a sibling" context to the AI. A spawn or switch runs the
        // pipeline in the same call when the console is where the AI's last
        // command ended; otherwise the location check below bails, with the
        // startup notice folded into its response.
        string? startupNotice = null;
        var newConsole = false;

        if (readyPipeName == null)
        {
            // No ready pipe - auto-start, then fall through to the location
            // check, which runs the pipeline in the same tool call when the
            // new console is where the AI was. Pick the start_location the same way busy-route does: prefer
            // the agent's session-scoped LastAiCwd so the new console
            // resumes where the AI was working, falling back to UserProfile
            // when this agent has no recorded cwd (first call, fresh agent).
            // Validate Directory.Exists so a since-deleted folder doesn't
            // wedge the spawn.
            var sessionAiCwd = sessionManager.GetSessionLastAiCwd(agentId);
            var autoStartLocation = (!string.IsNullOrEmpty(sessionAiCwd) && Directory.Exists(sessionAiCwd))
                ? sessionAiCwd
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Console.Error.WriteLine($"[INFO] No ready PowerShell console found, auto-starting at {autoStartLocation}... Reason: {allPipesStatusInfo}");
            // Spawning a console for the AI's pipeline is a new attach, so show
            // the default green "AI session connected." notice at startup (same
            // lifecycle marker as a claim).
            var (success, locationResult) = await StartConsoleInternal(powerShellService, agentId, BuildStartupCommands(null, null), autoStartLocation, cancellationToken);
            if (!success)
            {
                return Wrap(locationResult); // Error message
            }

            // Pick up the freshly-spawned pipe so the rest of this call
            // executes against it. GetActivePipeName returns the newly
            // attached pipe because StartConsoleInternal wires SetActivePipeName.
            readyPipeName = sessionManager.GetActivePipeName(agentId);
            if (readyPipeName == null)
            {
                return Wrap("Failed to acquire newly-started console pipe.");
            }

            await SetConsoleTitleAsync(powerShellService, readyPipeName, agentId, cancellationToken);

            // Probe the new console for its live cwd — fresh pwsh starts at
            // home, but a future StartConsoleInternal might honor an explicit
            // start_location. The location check below depends on this value.
            var newStatus = await powerShellService.GetStatusFromPipeAsync(readyPipeName, cancellationToken);
            liveCwd = newStatus?.Cwd;

            startupNotice = $"ℹ️ Started new console {GetConsoleName(readyPipeName)} with PowerShell.MCP module imported."
                + (activeNotFree != null ? " " + NotFreeClause(activeNotFree) : "");
            newConsole = true;
        }
        else if (consoleSwitched)
        {
            // Console switched (active died → sibling owned pipe, or
            // unowned pipe claimed). Set the title and fall through; the
            // location check below decides whether the pipeline runs there.
            await SetConsoleTitleAsync(powerShellService, readyPipeName, agentId, cancellationToken);
            await ShowClaimNoticeAsync(powerShellService, readyPipeName, null, cancellationToken);
            startupNotice = $"ℹ️ Switched to existing console {GetConsoleName(readyPipeName)}."
                + (activeNotFree != null ? " " + NotFreeClause(activeNotFree) : "");
            newConsole = true;
        }

        // A Start-Process that redirects output into a new console writes
        // that file in the OEM code page, not UTF-8. Judged on the AI's own
        // pipeline; shown on every call it applies to, because it is a
        // correctness problem each time and the pattern is rare.
        var startProcessHint = PipelineHelper.CheckStartProcessNewConsole(pipeline);

        // First console attach for this agent in the proxy's lifetime — the
        // resume / cold-start boundary. The proxy is fresh but the AI may carry
        // a stale cwd/state assumption from earlier in the conversation, and the
        // console we just spawned/reclaimed could be sitting anywhere. Normalize
        // to $HOME as a predictable baseline, and replace the plain spawn/switch
        // notice with the "new server session" notice. The move is a silent
        // command of its own — not prepended to the pipeline, which made it the
        // command the console echoed and the one the status line's `Pipeline:`
        // summary named. A reclaim's prior cwd is surfaced as a restore hint.
        // The pipeline itself does not run on this call: this server has no
        // record of where the AI was (the location check below). Mid-session
        // re-attaches (TryMarkFirstAttach == false) keep the existing notices.
        if (readyPipeName != null && sessionManager.TryMarkFirstAttach(agentId))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var priorCwd = !string.IsNullOrEmpty(liveCwd) && !SameDirectory(liveCwd, home) ? liveCwd : null;
            await powerShellService.ExecuteSilentAsync(readyPipeName, $"Set-Location -LiteralPath '{home.Replace("'", "''")}'", cancellationToken);
            liveCwd = home;
            startupNotice = BuildNewSessionNotice(GetConsoleName(readyPipeName), home, priorCwd);
            newConsole = true;
        }

        // Run only where the AI's last command ended. The pipeline was written
        // for that place; run anywhere else, it could act on the wrong files
        // (Remove-Item *.tmp in the wrong folder). The console is elsewhere when
        // the user typed `cd` in it, or when this call started, switched to or
        // first attached to a console that is not there; and this server may
        // not know the place at all — its records start empty when it starts
        // (a restart included), while the AI may still have an earlier location
        // in mind. In each case the pipeline is not run and the response says
        // where the console is. The live cwd is recorded as the AI's, so a
        // re-issue runs there; to go back, the AI prepends Set-Location. With no
        // live cwd to compare (a failed status probe) the pipeline runs.
        // The AI's place is the console's own record while it stays on that
        // console, but the session's latest for a console it just started,
        // switched to or attached to: an older console's record is where the AI
        // was before it moved on, not where it is now.
        var cwdPid = ConsoleSessionManager.GetPidFromPipeName(readyPipeName);
        // The console still holds the result of an AI pipeline that outran its
        // timeout and finished (or was cancelled) since. Drain it now, before
        // the check: where that pipeline ended — its status line's Location —
        // is the AI's place, so a `cd` inside it is not taken for one typed in
        // the console (the check used to refuse the next command over it). A
        // `cd` typed after that pipeline ended is still caught. The drained
        // result goes out in front of whatever this call returns (Wrap), so it
        // is never held back by a refusal and stays in time order.
        if (aiResultCached && !newConsole && readyPipeName != null)
        {
            var drained = await powerShellService.ConsumeOutputFromPipeAsync(readyPipeName, cancellationToken);
            if (!string.IsNullOrEmpty(drained))
            {
                drainedBeforeRun = drained;
                var endedAt = PipelineHelper.LastResultLocation(drained);
                if (endedAt != null && cwdPid.HasValue)
                    sessionManager.SetLastAiCwd(agentId, cwdPid.Value, endedAt);
            }
        }
        var consoleAiCwd = cwdPid.HasValue ? sessionManager.GetLastAiCwd(cwdPid.Value) : null;
        var agentAiCwd = sessionManager.GetSessionLastAiCwd(agentId);
        var expectedCwd = newConsole ? agentAiCwd ?? consoleAiCwd : consoleAiCwd ?? agentAiCwd;
        if (readyPipeName != null && !string.IsNullOrEmpty(liveCwd) && !SameDirectory(expectedCwd, liveCwd))
        {
            if (cwdPid.HasValue)
                sessionManager.SetLastAiCwd(agentId, cwdPid.Value, liveCwd);
            if (outcome != null) outcome.NotExecuted = true;

            var consoleName = GetConsoleName(readyPipeName);
            string notice;
            if (string.IsNullOrEmpty(expectedCwd))
            {
                notice = $"ℹ️ Location check, routine at the start of a session: console {consoleName} is at '{liveCwd}', and this server has no record yet of where the AI's earlier commands ran (it has just started, or the AI's console was closed).\n"
                    + $"Pipeline NOT executed — nothing ran. Re-issue it as is to run at '{liveCwd}' (no need to involve the user), or prepend `Set-Location -LiteralPath '<folder>';` to run elsewhere.";
            }
            else
            {
                var revert = $"prepend `Set-Location -LiteralPath '{expectedCwd.Replace("'", "''")}';` to revert.";
                notice = consoleAiCwd != null && !newConsole
                    ? $"ℹ️ Location check: cwd in console {consoleName} changed from '{expectedCwd}' to '{liveCwd}' outside the AI's commands (e.g. a `cd` typed in the console).\n"
                        + $"Pipeline NOT executed — nothing ran. Re-issue to run at '{liveCwd}', or {revert}"
                    : $"ℹ️ Location check: console {consoleName} is at '{liveCwd}', not at '{expectedCwd}' where the AI's last command ended.\n"
                        + $"Pipeline NOT executed — nothing ran. Re-issue to run at '{liveCwd}', or {revert}";
            }
            return Wrap(PipelineHelper.JoinBlocks(
                string.Join("\n", closedConsoleMessages),
                startupNotice,
                notice));
        }

        // Running a command in a console contradicts the intent to abandon it,
        // so a pending close confirmation for it is dropped: the next
        // close_console starts over with a fresh human-presence check rather
        // than killing on a single call.
        // Every path above either resolved a pipe or returned; this makes
        // that invariant explicit for the rest of the method.
        if (readyPipeName == null)
            return Wrap("Failed to acquire a console pipe.");

        CloseConsoleGuard.Disarm(readyPipeName);

        // Execute the command
        try
        {
            // Charge the console work already done against the ceiling, so a
            // cold spawn cannot push the response past the client's timeout.
            timeout_seconds = TimeoutCeiling.RemainingFor(timeout_seconds, callClock.Elapsed);
            string result;
            await using (progress?.Follow(readyPipeName, cancellationToken))
                result = await powerShellService.ExecuteCommandToPipeAsync(readyPipeName, pipeline, parsedVariables, timeout_seconds, cancellationToken);
            // Parse response: header JSON (first line) + "\n\n" + body
            var separatorIndex = result.IndexOf("\n\n");
            var jsonHeader = separatorIndex >= 0 ? result.Substring(0, separatorIndex) : result;
            var body = separatorIndex >= 0 ? result.Substring(separatorIndex + 2) : "";

            if (jsonHeader.StartsWith('{'))
            {
                try
                {
                    var jsonResponse = JsonSerializer.Deserialize(jsonHeader, GetStatusResponseContext.Default.GetStatusResponse);
                    if (jsonResponse != null)
                    {
                        switch (jsonResponse.Status)
                        {
                            case PipeStatus.Busy:
                                // Mark this pipe as busy for tracking
                                if (jsonResponse.Pid > 0) sessionManager.MarkPipeBusy(agentId, jsonResponse.Pid);

                                if (jsonResponse.Reason is "user_command" or "mcp_command" or PipeStatus.CancelledCommand)
                                {
                                    // Auto-route: spawn a new console at AI's intended cwd and
                                    // re-run the pipeline there in the same tool call. Pre-fix
                                    // we returned a "Pipeline NOT executed - verify location
                                    // and re-execute" message and the AI had to re-send the
                                    // exact same call, with the new console at HOME (= losing
                                    // the cwd the user/AI had been working in).
                                    //
                                    // Preference order for the spawn location:
                                    //   1. LastAiCwd[busyPid] — where the AI thinks it left
                                    //      the source console. The user may have typed `cd`
                                    //      interactively in the busy console, but the AI's
                                    //      pipeline is built on AI's mental model, not the
                                    //      user's interactive state.
                                    //   2. jsonResponse.Cwd — the busy console's live cwd,
                                    //      used when AI has no recorded intent yet (first
                                    //      tool call after spawning, busy race).
                                    //   3. UserProfile — last-resort fallback if cwd is
                                    //      unreachable (deleted folder, disconnected drive).
                                    var lastAiCwd = jsonResponse.Pid > 0
                                        ? sessionManager.GetLastAiCwd(jsonResponse.Pid)
                                        : null;
                                    var atAiCwd = !string.IsNullOrEmpty(lastAiCwd) && Directory.Exists(lastAiCwd);
                                    var startLoc = atAiCwd
                                        ? lastAiCwd!
                                        : (!string.IsNullOrEmpty(jsonResponse.Cwd) && Directory.Exists(jsonResponse.Cwd))
                                            ? jsonResponse.Cwd
                                            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                                    Console.Error.WriteLine($"[INFO] Runspace busy ({jsonResponse.Reason}), auto-routing to new console at {startLoc}...");
                                    var (startSuccess, startError) = await StartConsoleInternal(powerShellService, agentId, null, startLoc, cancellationToken);
                                    if (!startSuccess)
                                    {
                                        return Wrap(startError);
                                    }

                                    // Set console window title
                                    var activeAfterBusy = sessionManager.GetActivePipeName(agentId);
                                    if (activeAfterBusy != null)
                                    {
                                        await SetConsoleTitleAsync(powerShellService, activeAfterBusy, agentId, cancellationToken);
                                    }

                                    var newConsoleName = GetConsoleName(activeAfterBusy);

                                    // Started where the AI left the busy console: that
                                    // is its place on the new one too, so the location
                                    // check lets the pipeline run there. Started anywhere
                                    // else (no record, or that folder is gone), the check
                                    // refuses and says where the console is.
                                    var newPid = ConsoleSessionManager.GetPidFromPipeName(activeAfterBusy);
                                    if (newPid.HasValue && atAiCwd)
                                        sessionManager.SetLastAiCwd(agentId, newPid.Value, startLoc);

                                    // Recurse: the new console is now the active standby,
                                    // so FindReadyPipeAsync on the recursive call sees it
                                    // as ready and the pipeline runs cleanly. Recursion
                                    // depth is bounded in practice — StartConsoleInternal
                                    // just spawned a fresh console that hasn't been handed
                                    // out as a user-input target yet, so a second
                                    // back-to-back busy would require a sub-millisecond
                                    // race that's effectively impossible at AI tool-call
                                    // cadence. If it ever happens, the recursion would
                                    // spawn one more console and run there; no infinite
                                    // loop, just one extra console.
                                    // Same clock: the spawn we just paid for
                                    // comes out of the caller's budget too.
                                    var retryOutcome = new CallOutcome();
                                    var retryResult = await ExecuteCommandCore(
                                        powerShellService, pipeDiscoveryService, pipeline,
                                        timeout_seconds, parsedVariables,
                                        agentId, is_subagent: false,
                                        agentIdBox: null,
                                        callClock: callClock,
                                        cancellationToken: cancellationToken,
                                        outcome: retryOutcome,
                                        autoRouteRetry: true,
                                        progress: progress);
                                    if (outcome != null && retryOutcome.NotExecuted) outcome.NotExecuted = true;

                                    // Surface the auto-route notice + closed-console
                                    // messages collected by THIS outer call (the recursive
                                    // call's FindReadyPipeAsync runs fresh and won't
                                    // re-report them). Drop the previous bulky
                                    // get_current_location JSON (system info / drives) — the
                                    // recursive call delivers the actual pipeline output and
                                    // the AI no longer needs the OS / drive-list block to
                                    // verify cwd because we already preserved it.
                                    // What the source console was doing, said as it
                                    // is: a cancelled command is neither "user_command"
                                    // nor one still running as such.
                                    var busyWith = jsonResponse.CancelledSecondsAgo is double cancelledAgo
                                        ? jsonResponse.Reason == PipeStatus.CancelledCommand
                                            ? $"not back at its prompt yet after the command cancelled {cancelledAgo:F1}s ago"
                                            : $"still stopping the command cancelled {cancelledAgo:F1}s ago"
                                        : $"busy with {jsonResponse.Reason}";
                                    // The source console the pipeline did NOT run on. The
                                    // retry's own harvest lists it too (another console
                                    // there), with a fresher status: added here as well,
                                    // it showed twice, 10 s and 14 s old (seen 2026-11-19).
                                    var sourceBlock = jsonResponse.Pid > 0 && retryResult.Contains($"#{jsonResponse.Pid} ", StringComparison.Ordinal)
                                        ? null
                                        : PipelineHelper.MarkOtherConsole(FormatBusyStatus(jsonResponse));
                                    return Wrap(PipelineHelper.JoinBlocks(
                                        string.Join("\n", closedConsoleMessages),
                                        sourceBlock,
                                        retryOutcome.NotExecuted
                                            ? $"ℹ️ Source console {busyWith}; started {newConsoleName} at {startLoc}."
                                            : $"ℹ️ Auto-routed to {newConsoleName} at {startLoc} (source console {busyWith}). Pipeline executed automatically — no re-send needed.",
                                        retryResult));
                                }
                                break;

                            case "timeout":
                                // Mark this pipe as busy for tracking
                                if (jsonResponse.Pid > 0) sessionManager.MarkPipeBusy(agentId, jsonResponse.Pid);
                                // Snapshot AI-intended cwd so a later switch / busy-route
                                // can resume there. The timeout cwd is mid-execution but
                                // is still the place AI's pipeline was operating from.
                                if (jsonResponse.Pid > 0 && !string.IsNullOrEmpty(jsonResponse.Cwd))
                                    sessionManager.SetLastAiCwd(agentId, jsonResponse.Pid, jsonResponse.Cwd);

                                // Consume cached output from current pipe (if any)
                                var currentPipeCachedOutput = await powerShellService.ConsumeOutputFromPipeAsync(readyPipeName, cancellationToken);

                                // Collect completed outputs and busy status from other pipes
                                var (timeoutCompletedOutput, timeoutBusyStatusInfo) = await CollectAllCachedOutputsAsync(pipeDiscoveryService, agentId, readyPipeName, cancellationToken);

                                // Build timeout response: busy status first + closedConsoleInfo + cachedOutput + completedOutput + timeout message + hints
                                var timeoutStatusLine = !string.IsNullOrEmpty(jsonResponse.StatusLine)
                                    ? jsonResponse.StatusLine
                                    : $"⧗ Pipeline is running | {ConsoleSessionManager.Instance.GetConsoleDisplayName(jsonResponse.Pid)} | Status: Busy | Pipeline: {jsonResponse.Pipeline} | Duration: {jsonResponse.Duration:F2}s";
                                // A stalled child is a diagnosis, not a guess, so it
                                // leads — it tells the AI both that waiting is futile
                                // and exactly how to re-run. The generic "it might be
                                // stuck" advice follows for every other case. The
                                // Start-Process hint at the end: the log the AI is
                                // about to wait for is the one being garbled.
                                return Wrap(PipelineHelper.JoinBlocks(
                                    string.Join("\n", closedConsoleMessages),
                                    timeoutBusyStatusInfo,
                                    startupNotice,
                                    currentPipeCachedOutput,
                                    timeoutCompletedOutput,
                                    timeoutStatusLine,
                                    jsonResponse.StalledChild,
                                    "Use wait_for_completion to wait for the result.\n"
                                        + $"If it is instead STUCK — a native CLI (git/npm/ssh) waiting on stdin, or a runaway command — use cancel to interrupt it (Ctrl+C; works on native/running commands but not on PowerShell host prompts), or close_console {jsonResponse.Pid} to abandon the console.",
                                    startProcessHint));

                            case PipeStatus.AwaitingInput:
                                // Command is parked at an interactive prompt. It will
                                // NOT finish on its own and a PowerShell prompt cannot be
                                // cancelled programmatically, so steer the AI to the only
                                // two real moves: let the user answer it, or abandon the
                                // console. (Marked busy for tracking; cwd snapshotted so a
                                // later auto-route can resume where the AI was working.)
                                if (jsonResponse.Pid > 0) sessionManager.MarkPipeBusy(agentId, jsonResponse.Pid);
                                if (jsonResponse.Pid > 0 && !string.IsNullOrEmpty(jsonResponse.Cwd))
                                    sessionManager.SetLastAiCwd(agentId, jsonResponse.Pid, jsonResponse.Cwd);

                                var awaitingConsole = ConsoleSessionManager.Instance.GetConsoleDisplayName(jsonResponse.Pid);
                                var awaitingPromptInfo = string.IsNullOrEmpty(jsonResponse.Message) ? "" : $" — {jsonResponse.Message}";

                                return Wrap(PipelineHelper.JoinBlocks(
                                    string.Join("\n", closedConsoleMessages),
                                    startupNotice,
                                    jsonResponse.StatusLine,
                                    $"⌨ Console {awaitingConsole} is paused at a PowerShell HOST prompt{awaitingPromptInfo} — issued by a cmdlet/function (Read-Host, a missing mandatory parameter, Get-Credential, a confirmation). It will NOT finish on its own. NOTE: `cancel` does NOT work on a PowerShell host prompt (only on native CLIs / runaway commands), so do not call it here. Choose one:\n"
                                        + $"  • Ask the user to type the answer directly in console {awaitingConsole}.\n"
                                        + $"  • Abandon it with close_console {jsonResponse.Pid} (the next command auto-starts a fresh console)."));

                            case PipeStatus.Completed:
                                // Snapshot AI-intended cwd from the cached completion.
                                if (jsonResponse.Pid > 0 && !string.IsNullOrEmpty(jsonResponse.Cwd))
                                    sessionManager.SetLastAiCwd(agentId, jsonResponse.Pid, jsonResponse.Cwd);

                                // Drain the current pipe's cache inline so the client sees
                                // the result on THIS tool call instead of having to make a
                                // follow-up call. The DLL's shouldCache branch fires when a
                                // new pipe request arrived while this invoke's command was
                                // still running — MarkForCaching gets set, NotifyResultReady
                                // sees the flag and routes the result to the console's local
                                // cache, and the DLL returns a metadata-only "completed"
                                // response assuming the original caller was no longer
                                // listening. In practice the original ExecuteCommand
                                // handler IS still running (this switch case is inside it)
                                // and can still deliver the response through the pipe that
                                // is currently being serviced. Same mechanism the "timeout"
                                // case above already uses. Without this, the client
                                // had to issue a second tool call just to see an already-
                                // completed result — observable as a "Result cached. Will
                                // be returned on next tool call." placeholder in place of
                                // the actual output.
                                var currentPipeCachedCompleted = await powerShellService.ConsumeOutputFromPipeAsync(readyPipeName, cancellationToken);

                                // Collect busy status + other consoles' cached outputs
                                var (cachedCompletedOutput, cachedBusyStatusInfo) = await CollectAllCachedOutputsAsync(pipeDiscoveryService, agentId, readyPipeName, cancellationToken);

                                // Status line first (same shape as success / timeout cases).
                                var cachedStatusLine = !string.IsNullOrEmpty(jsonResponse.StatusLine)
                                    ? jsonResponse.StatusLine
                                    : $"✓ Pipeline executed successfully | {ConsoleSessionManager.Instance.GetConsoleDisplayName(jsonResponse.Pid)} | Status: Completed | Pipeline: {jsonResponse.Pipeline} | Duration: {jsonResponse.Duration:F2}s";
                                // Then the drained content. Defensive fallback for a race
                                // where another drainer got there first (e.g. a concurrent
                                // wait_for_completion call) — keep the old placeholder so
                                // the AI still knows the result is being delivered
                                // somewhere, rather than staring at an empty response.
                                return Wrap(PipelineHelper.JoinBlocks(
                                    string.Join("\n", closedConsoleMessages),
                                    cachedBusyStatusInfo,
                                    startupNotice,
                                    cachedCompletedOutput,
                                    cachedStatusLine,
                                    !string.IsNullOrEmpty(currentPipeCachedCompleted)
                                        ? currentPipeCachedCompleted
                                        : "Result cached. Will be returned on next tool call."));

                            case "error":
                                return Wrap(jsonResponse.Message ?? $"Error from PowerShell.MCP module: {jsonResponse.Error}");

                            case "success":
                                // Snapshot AI-intended cwd at successful completion. This
                                // is the post-execution cwd — where AI's pipeline left the
                                // shell — so the next execute_command's location check
                                // compares against the place AI actually finished at.
                                if (jsonResponse.Pid > 0 && !string.IsNullOrEmpty(jsonResponse.Cwd))
                                    sessionManager.SetLastAiCwd(agentId, jsonResponse.Pid, jsonResponse.Cwd);

                                // Normal completion - use body as result
                                var (completedOutput, busyStatusInfo) = await CollectAllCachedOutputsAsync(pipeDiscoveryService, agentId, readyPipeName, cancellationToken);

                                // Redundant leading cd hint: liveCwd is the
                                // pre-execution cwd (the location check guarantees it
                                // matches the AI's last cwd), jsonResponse.Cwd
                                // the post-execution one.
                                var redundantCdHint = PipelineHelper.CheckRedundantLeadingCd(pipeline, liveCwd, jsonResponse.Cwd, newConsole);
                                // Nested `pwsh -Command` / `-File` hint: judged on
                                // the AI's own pipeline as well, deduped per agent.
                                var nestedPwshHint = PipelineHelper.CheckNestedPwsh(pipeline, agentId);
                                // TODO: Uncomment when JsonDuo is published to PS Gallery
                                // var jsonHint = PipelineHelper.CheckJsonFileHint(pipeline, agentId)
                                //     ?? PipelineHelper.CheckJsonFileHint(body, agentId);
                                // (then pass jsonHint as the last block below)

                                // body is this console's status line + its output
                                // (the console appends its own scope warning to it).
                                // Hints go at the end (after output for better
                                // readability). allPipesStatusInfo
                                // is deliberately left out of every response (only
                                // logged to stderr at auto-start): it is the discovery-
                                // time snapshot of the same consoles busyStatusInfo
                                // reports fresh, under raw pipe names.
                                return Wrap(PipelineHelper.JoinBlocks(
                                    string.Join("\n", closedConsoleMessages),
                                    busyStatusInfo,
                                    startupNotice,
                                    completedOutput,
                                    body,
                                    redundantCdHint,
                                    nestedPwshHint,
                                    startProcessHint));
                        }
                    }
                }
                catch
                {
                    // Not valid JSON or parsing failed, return as-is
                }
            }

            // Fallback: return result as-is (shouldn't happen with new DLL)
            return Wrap(result);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] ExecuteCommand failed: {ex.Message}");
            // Detect and report closed consoles (the failed pipe + any others)
            var failedLine = DescribeClosedPipe(agentId, readyPipeName);
            sessionManager.ClearDeadPipe(agentId, readyPipeName);
            var otherClosed = pipeDiscoveryService.DetectClosedConsoles(agentId);
            var closedMessages = new List<string> { failedLine };
            closedMessages.AddRange(otherClosed);
            return Wrap($"Command execution failed: {ex.Message}\n{string.Join("\n", closedMessages)}\nIf the user closed the console while this command ran, they may have done it to stop this command: do not run it again before asking the user. Otherwise, try again; a new console will be started automatically if needed.");
        }
    }

    [McpServerTool]
    [Description("Wait for busy console(s) — on this machine or on a remote machine (execute_remote_command) — to complete and retrieve cached results. Use this after receiving a 'Pipeline is running' response instead of executing Start-Sleep (which would open a new console). Returns as soon as any one of them completes; a result that is ready also arrives with your next tool call of any kind.")]
    public static async Task<string> WaitForCompletion(
        IPowerShellService powerShellService,
        IPipeDiscoveryService pipeDiscoveryService,
        McpServer mcpServer,
        [Description("Maximum seconds to wait for completion (default: 30). Automatically capped to what the connected MCP client is known to wait for. Returns early if a console completes.")]
        int timeout_seconds = 30,
        [Description("Agent ID for sub-agent console isolation. Obtain this by calling start_console with is_subagent=true. Do not pass arbitrary strings.")]
        string? agent_id = null,
        [Description("Set to true if you are a sub-agent. A unique agent_id will be allocated and returned in the response. Use that agent_id for all subsequent tool calls.")]
        bool is_subagent = false,
        RequestContext<CallToolRequestParams>? request = null,
        CancellationToken cancellationToken = default)
    {
        TimeoutCeiling.ObserveClient(mcpServer?.ClientInfo?.Name, mcpServer?.ClientInfo?.Version);

        // Same delivery guard as execute_command: this tool's whole job is to
        // drain caches, so a response the client no longer listens for takes
        // the drained output down with it.
        var response = await WaitForCompletionCore(
            powerShellService, pipeDiscoveryService, timeout_seconds, agent_id, is_subagent,
            ProgressRelay.For(mcpServer, request?.Params?.ProgressToken), cancellationToken);
        return await StashIfCancelledAsync(
            powerShellService,
            string.IsNullOrEmpty(agent_id) ? "default" : agent_id,
            response,
            cancellationToken);
    }

    private static async Task<string> WaitForCompletionCore(
        IPowerShellService powerShellService,
        IPipeDiscoveryService pipeDiscoveryService,
        int timeout_seconds,
        string? agent_id,
        bool is_subagent,
        ProgressRelay? progress,
        CancellationToken cancellationToken)
    {
        var sessionManager = ConsoleSessionManager.Instance;

        var (agentId, waitAgentIdError) = ValidateWaitAgentId(agent_id, is_subagent, ConsoleSessionManager.RequireAgentId);
        if (waitAgentIdError != null)
            return waitAgentIdError;

        timeout_seconds = TimeoutCeiling.Clamp(timeout_seconds, 1);

        const int pollIntervalMs = 1000;
        var endTime = DateTime.UtcNow.AddSeconds(timeout_seconds);

        // Detect externally closed consoles - return immediately if any previously busy pipe is gone
        var closedConsoleMessages = new List<string>();
        var previouslyBusyPids = sessionManager.ConsumeKnownBusyPids(agentId);
        var currentPipes = sessionManager.EnumeratePipes(sessionManager.ProxyPid, agentId).ToList();
        var currentPids = currentPipes
            .Select(ConsoleSessionManager.GetPidFromPipeName)
            .OfType<int>()
            .ToHashSet();

        foreach (var pid in previouslyBusyPids)
        {
            if (!currentPids.Contains(pid))
            {
                var line = DescribeClosedPipe(agentId, ConsoleSessionManager.GetPipeNameForPids(sessionManager.ProxyPid, agentId, pid));
                sessionManager.ClearDeadPipe(agentId, ConsoleSessionManager.GetPipeNameForPids(sessionManager.ProxyPid, agentId, pid));
                closedConsoleMessages.Add(line);
            }
        }

        // If any previously busy pipe was closed, collect all cached outputs and return
        if (closedConsoleMessages.Count > 0)
        {
            return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
        }


        // First pass: identify busy pipes and check for completed/dead
        var busyPipes = new List<string>();

        foreach (var pipeName in currentPipes)
        {
            var status = await powerShellService.GetStatusFromPipeAsync(pipeName, cancellationToken);

            if (status == null)
            {
                // Dead pipe detected - describe (display name, reason) before clearing
                var line = DescribeClosedPipe(agentId, pipeName);
                sessionManager.ClearDeadPipe(agentId, pipeName);
                closedConsoleMessages.Add(line);

                return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
            }

            if (status.Status == PipeStatus.Completed)
            {
                // Completed - collect all cached outputs (including this one) and return
                return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
            }

            // IsBusy covers AwaitingInput (a command parked at a host prompt)
            // as well as Busy, so wait_for_completion polls it until the human
            // answers (→ Completed, drained) or the timeout elapses — the same
            // contract as a normal timed-out command. Without this an
            // awaiting-input console matched no branch, was never added to
            // busyPipes, and wait_for_completion returned "No commands to wait
            // for" at once.
            if (PipeStatus.IsBusy(status.Status))
            {
                if (status.Pid > 0) sessionManager.MarkPipeBusy(agentId, status.Pid);
                // Only track MCP-initiated commands, not user commands
                if (status.Pipeline != "(user command)")
                {
                    busyPipes.Add(pipeName);
                }
            }
            else if (status.Status == PipeStatus.Standby)
            {
                if (status.Pid > 0) sessionManager.UnmarkPipeBusy(agentId, status.Pid);
            }
        }

        // Remote consoles with a result pending that are not free yet are
        // waited on alongside the local busy pipes. One that is already free
        // has its result ready: return with it now, as for a local console
        // found completed above — CollectAllCachedOutputsAsync collects it.
        var (busyRemotes, remoteReady) = await RemoteConsoleTools.PartitionPendingAsync(agentId, cancellationToken);
        if (remoteReady)
        {
            return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
        }

        // No MCP-initiated busy pipes, nothing running remotely - collect any cached outputs and return
        if (busyPipes.Count == 0 && busyRemotes.Count == 0)
        {
            // Nothing running, nothing cached, nothing closed: NothingToWaitForMessage.
            return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
        }


        // The progress bar of the console waited for. Not with several: their
        // bars would alternate in the one line the client shows.
        await using var following = busyPipes.Count == 1 ? progress?.Follow(busyPipes[0], cancellationToken) : null;

        // Poll only the busy pipes until timeout or completion/dead
        while (DateTime.UtcNow < endTime)
        {
            // Wait before next poll
            var remainingMs = (int)(endTime - DateTime.UtcNow).TotalMilliseconds;
            if (remainingMs <= 0) break;
            await Task.Delay(Math.Min(pollIntervalMs, remainingMs), cancellationToken);

            foreach (var pipeName in busyPipes.ToList())
            {
                var status = await powerShellService.GetStatusFromPipeAsync(pipeName, cancellationToken);

                if (status == null)
                {
                    // Dead pipe detected - describe (display name, reason) before clearing
                    var line = DescribeClosedPipe(agentId, pipeName);
                    sessionManager.ClearDeadPipe(agentId, pipeName);
                    busyPipes.Remove(pipeName);
                    closedConsoleMessages.Add(line);

                    return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
                }

                if (status.Status == PipeStatus.Completed)
                {
                    // Completed - collect all cached outputs (including this one) and return
                    return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
                }


                if (status.Status == PipeStatus.Standby)
                {
                    if (status.Pid > 0) sessionManager.UnmarkPipeBusy(agentId, status.Pid);
                    // Back to standby without caching: the command finished and
                    // its result went to the execute_command call that was still
                    // waiting on this pipe (a call the client moved to the
                    // background, typically). That call delivers it; repeating
                    // it here would only spend the tokens twice.
                    busyPipes.Remove(pipeName);
                }
            }

            // A remote console that has finished (or answered a prompt): its
            // result is collected with everything else.
            foreach (var client in busyRemotes.ToList())
            {
                if (await RemoteConsoleTools.IsFreeAsync(client, cancellationToken))
                {
                    return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
                }
            }

            // All busy pipes became standby or dead, and nothing remote is running
            if (busyPipes.Count == 0 && busyRemotes.Count == 0)
            {
                break;
            }
        }

        // Timeout - collect final status
        return await CollectWaitResponseAsync(pipeDiscoveryService, agentId, closedConsoleMessages, cancellationToken);
    }

    // wait_for_completion's answer when nothing is running and nothing is cached.
    // The bare "No commands to wait for completion." read as if a command still
    // in progress had been lost, typically right after the MCP client moved a long
    // call to the background. That call is still in flight in this proxy and
    // receives its own result, so there is genuinely nothing to collect here.
    internal const string NothingToWaitForMessage =
        "No commands to wait for completion. Nothing is running in this session's consoles and no results are waiting to be collected. " +
        "If your MCP client moved an earlier call to the background, that call receives the result itself when the command finishes.";

    // Follows the local consoles still running in a wait_for_completion answer.
    // A remote console's block carries its own "Still running. wait_for_completion
    // waits for it …" (RemoteConsoleTools.HarvestAsync); a local one's status line
    // does not, so this line speaks for them.
    internal const string LocalStillRunningHint =
        "The consoles above are still running; wait_for_completion again returns as soon as the next one finishes.";

    // Collects what every console of the agent has (local and remote) and builds
    // wait_for_completion's answer from it.
    private static async Task<string> CollectWaitResponseAsync(
        IPipeDiscoveryService pipeDiscoveryService, string agentId, List<string> closedConsoleMessages, CancellationToken cancellationToken)
    {
        var local = await pipeDiscoveryService.CollectAllCachedOutputsAsync(agentId, null, cancellationToken);
        var (remoteCompleted, remoteBusy) = await RemoteConsoleTools.CollectPendingAsync(agentId, cancellationToken);
        return BuildWaitResponse(closedConsoleMessages,
            PipelineHelper.JoinBlocks(local.ClosedConsoles, local.CompletedOutput, remoteCompleted),
            local.BusyStatusInfo, remoteBusy);
    }

    // The consoles still running come first, each followed by what to do about it,
    // and only then the closed consoles and the results. The hint used to close the
    // whole answer, after the results, where it read as being about the result just
    // above it (seen 2026-11-19 with four consoles: after every result but the last).
    internal static string BuildWaitResponse(List<string> closedConsoleMessages, string completedOutput, string localBusy, string remoteBusy)
    {
        var response = PipelineHelper.JoinBlocks(
            localBusy,
            localBusy.Length > 0 ? LocalStillRunningHint : null,
            remoteBusy,
            string.Join("\n", closedConsoleMessages),
            completedOutput);

        return response.Length == 0 ? NothingToWaitForMessage : response;
    }

    [McpServerTool]
    [Description(@"Ensure a PowerShell console is available, or launch a new one. When reason is empty or omitted, reuses an existing standby console if one is available. When reason is provided, always launches a new console regardless of existing ones.

📌 Calling this first is optional — execute_command auto-starts or reuses a console as needed. Call it explicitly to pre-warm a console at a specific start_location, to show a startup banner, or (with reason) to force an additional console.

🔐 Consoles started here are never elevated. For admin work on this machine, first close_console all your own consoles, then ask the user to open PowerShell 7 as Administrator and run Import-Module PowerShell.MCP: with none of yours free, the next execute_command goes to that console (its title shows 'Administrator:').")]
    public static async Task<string> StartConsole(
        IPowerShellService powerShellService,
        IPipeDiscoveryService pipeDiscoveryService,
        [Description("Do NOT specify unless you need a separate console. Forces a new console launch. Omit to reuse an existing standby console (preferred).")]
        string? reason = null,
        [Description("Message displayed at console startup (e.g. greeting, joke, fun fact). Be creative and make the user smile!")]
        string? banner = null,
        [Description("Optional starting directory path. If relative, resolved from home directory. Defaults to home directory if not specified.")]
        string? start_location = null,
        [Description("Agent ID for sub-agent console isolation. Obtain this by calling start_console with is_subagent=true. Do not pass arbitrary strings.")]
        string? agent_id = null,
        [Description("Set to true if you are a sub-agent. A unique agent_id will be allocated and returned in the response. Use that agent_id for all subsequent tool calls.")]
        bool is_subagent = false,
        CancellationToken cancellationToken = default)
    {
        var (agentId, isNewlyAllocated, resolveError) = ResolveAgentId(is_subagent, agent_id);
        // Wrap every return so the 🔑 notice can never be dropped on a sub-agent's
        // first call regardless of which branch builds the response.
        string Wrap(string r) => PrependAgentIdNoticeIfNew(r, isNewlyAllocated, agentId);
        if (resolveError != null)
            return Wrap(resolveError);

        var forceNew = !string.IsNullOrEmpty(reason);

        // Reuse first to keep the desktop from filling up with console windows:
        // when no reason is given we reclaim ANY available console — an already
        // owned standby OR an unowned one (a prior session's released console or
        // a user-started one) — and only spawn a fresh one when nothing is
        // available. The cwd a reclaimed console happens to sit at no longer
        // needs an opt-in (the old start_location gate): the first-attach
        // treatment below normalizes it (move to $HOME for execution) and the
        // "new server session" notice tells the AI its prior context may differ.
        var includeUnowned = true;
        // Why the AI's console was passed over, if discovery ran and found it busy.
        string? notFreeNotice = null;

        // When no reason is given, try to reuse an existing standby console
        if (!forceNew)
        {
            var discoveryResult = await pipeDiscoveryService.FindReadyPipeAsync(agentId, cancellationToken, includeUnowned);
            notFreeNotice = NotFreeNotice(discoveryResult.ActiveNotFree);
            if (discoveryResult.ReadyPipeName != null)
            {
                // Set console window title if this was a newly claimed (unowned) console
                if (discoveryResult.ConsoleSwitched)
                {
                    await SetConsoleTitleAsync(powerShellService, discoveryResult.ReadyPipeName, agentId, cancellationToken);
                    // Newly claimed: show the caller's banner, or the default
                    // "AI session connected." notice when none was given.
                    await ShowClaimNoticeAsync(powerShellService, discoveryResult.ReadyPipeName, banner, cancellationToken);
                }
                else if (!string.IsNullOrEmpty(banner))
                {
                    // Reused an already-owned standby console with an explicit
                    // banner — still surface the AI's banner (a greeting / joke),
                    // but no generic "connected" notice since nothing was claimed.
                    await ShowClaimNoticeAsync(powerShellService, discoveryResult.ReadyPipeName, banner, cancellationToken);
                }

                var reuseLocationResult = await powerShellService.GetCurrentLocationFromPipeAsync(discoveryResult.ReadyPipeName, cancellationToken);
                RecordToldLocation(agentId, discoveryResult.ReadyPipeName, discoveryResult.LiveCwd);

                // First attach for this agent (resume / cold-start). Mark it so a
                // following execute_command treats this console as owned-active
                // (no second $HOME normalization). Like get_current_location,
                // start_console is non-executing, so we preserve the console's cwd
                // and only surface the "new server session" notice when we reclaimed
                // an existing (unowned) console that may carry a prior session's state.
                string? reuseNewSessionNotice = null;
                if (ConsoleSessionManager.Instance.TryMarkFirstAttach(agentId) && discoveryResult.ConsoleSwitched)
                {
                    reuseNewSessionNotice = BuildNewSessionNotice(GetConsoleName(discoveryResult.ReadyPipeName), discoveryResult.LiveCwd ?? "the console's current location", null);
                }

                // Always collect cached outputs - any console may have completed work
                var (reuseCompletedOutput, reuseBusyStatusInfo) = await CollectAllCachedOutputsAsync(pipeDiscoveryService, agentId, discoveryResult.ReadyPipeName, cancellationToken);
                return Wrap(PipelineHelper.JoinBlocks(
                    reuseNewSessionNotice,
                    // Closed consoles detected during discovery
                    string.Join("\n", discoveryResult.ClosedConsoleMessages),
                    reuseBusyStatusInfo,
                    reuseCompletedOutput,
                    "ℹ️ Did not launch a new console. An existing standby console is available and will be reused. To force a new console, provide the reason parameter.",
                    notFreeNotice,
                    reuseLocationResult));
            }
            // No standby console found, fall through to create a new one
        }

        var (resolvedPath, warningMessage) = ResolveStartLocation(start_location);
        var startupCommands = BuildStartupCommands(banner, reason);
        var (success, startResult) = await StartConsoleInternal(powerShellService, agentId, startupCommands, resolvedPath, cancellationToken);
        if (!success)
        {
            return Wrap(startResult); // Error message
        }

        // Mark first attach so a following execute_command sees an owned-active
        // console and does not re-normalize to $HOME. No "new server session"
        // notice here: a freshly spawned console is clean (nothing carried over)
        // and starts at the resolved start_location / $HOME the AI asked for.
        ConsoleSessionManager.Instance.TryMarkFirstAttach(agentId);

        // Set console window title
        var newPipeName = ConsoleSessionManager.Instance.GetActivePipeName(agentId);
        if (newPipeName != null)
        {
            await SetConsoleTitleAsync(powerShellService, newPipeName, agentId, cancellationToken);
        }
        // Started where the AI asked (or $HOME): its place on this console.
        RecordToldLocation(agentId, newPipeName, resolvedPath);

        // Collect busy status from Proxy side
        var (completedOutput, busyStatusInfo) = await CollectAllCachedOutputsAsync(pipeDiscoveryService, agentId, newPipeName, cancellationToken);

        // Build response: busy status first + completed output + start message + location
        return Wrap(PipelineHelper.JoinBlocks(
            busyStatusInfo,
            completedOutput,
            warningMessage,
            "PowerShell console started successfully with PowerShell.MCP module imported.",
            notFreeNotice,
            startResult));
    }

    /// <summary>
    /// Builds the "new server session" notice shown on the proxy's FIRST
    /// console attach for an agent (the resume / cold-start boundary). The proxy
    /// restarted (or just started), so its runtime state is fresh, but the AI may
    /// still carry intent from earlier in the conversation — variables, modules,
    /// and cwd it set before are NOT guaranteed on this console. <paramref
    /// name="currentCwd"/> is where the console now sits (for execute_command we
    /// move it to $HOME; get_current_location reports it as-is). When the console
    /// was reclaimed from a prior session/user and we moved away from its cwd,
    /// <paramref name="priorCwdToRestore"/> carries that cwd as a one-line restore
    /// hint (null when nothing was displaced, e.g. a fresh spawn or a preserved cwd).
    /// </summary>
    internal static string BuildNewSessionNotice(string consoleName, string currentCwd, string? priorCwdToRestore)
    {
        var sb = new StringBuilder();
        sb.Append($"🔄 New server session — attached to console {consoleName}, now at {currentCwd}. ");
        sb.Append("Variables, modules, functions, and cwd from earlier in this conversation are not carried over to this console.");
        if (!string.IsNullOrEmpty(priorCwdToRestore))
        {
            sb.Append($" The console was at '{priorCwdToRestore}' — run Set-Location -LiteralPath '{priorCwdToRestore.Replace("'", "''")}' to resume there.");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Builds PowerShell commands to display the startup notice on a newly
    /// spawned console. A spawned console is a new AI attach, so it always
    /// shows a green line — the caller's banner when given, otherwise the
    /// default "AI session connected." (mirroring the claim path's
    /// ShowClaimNoticeAsync, so a custom banner replaces rather than doubles
    /// the generic notice). The optional reason is appended in dark yellow.
    /// </summary>
    internal static string BuildStartupCommands(string? banner, string? reason)
    {
        var parts = new List<string>();

        // Green lifecycle line — banner if supplied, else the default notice.
        var greenLine = string.IsNullOrEmpty(banner) ? "AI session connected." : banner;
        parts.Add($"Write-Host '{greenLine.Replace("'", "''")}' -ForegroundColor Green");

        if (!string.IsNullOrEmpty(reason))
        {
            parts.Add("Write-Host ''");  // blank line between notice and reason
            parts.Add($"Write-Host 'Reason: {reason.Replace("'", "''")}' -ForegroundColor DarkYellow");
        }
        parts.Add("Write-Host ''");  // blank line before prompt
        return string.Join("; ", parts);
    }

    /// <summary>
    /// Internal method to start PowerShell console.
    /// Returns (success, result) where result is locationResult on success, or error message on failure.
    /// </summary>
    private static async Task<(bool success, string result)> StartConsoleInternal(
        IPowerShellService powerShellService,
        string agentId,
        string? startupCommands,
        string startLocation,
        CancellationToken cancellationToken)
    {
        try
        {
            var sessionManager = ConsoleSessionManager.Instance;

            Console.Error.WriteLine("[INFO] Starting PowerShell console...");
            // Start new console
            var (success, pipeName) = await PowerShellProcessManager.StartPowerShellWithModuleAndPipeNameAsync(agentId, startupCommands, startLocation);

            if (!success)
            {
                return (false, "Failed to start PowerShell console or establish Named Pipe connection.\n\nPossible causes:\n- No supported terminal emulator found (gnome-terminal, konsole, xfce4-terminal, xterm, etc.)\n- Terminal emulator failed to start\n- PowerShell.MCP module failed to initialize\n\nPlease ensure a terminal emulator is installed and try again.");
            }

            // Register the new console
            sessionManager.SetActivePipeName(agentId, pipeName);

            Console.Error.WriteLine($"[INFO] PowerShell console started successfully (pipe={pipeName}), setting title and getting current location...");

            // Set console title before getting location (so title appears in status line)
            await SetConsoleTitleAsync(powerShellService, pipeName, agentId, cancellationToken, launched: true);

            // Get current location from new console
            var locationResult = await powerShellService.GetCurrentLocationFromPipeAsync(pipeName, cancellationToken);

            Console.Error.WriteLine("[INFO] PowerShell console startup completed");

            return (true, locationResult);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] StartConsole failed: {ex.Message}");
            return (false, $"Failed to start PowerShell console: {ex.Message}\n\nPlease check if a terminal emulator is available and try again.");
        }
    }
    /// <summary>
    /// Resolves start location path and validates it.
    /// Returns (resolvedPath, warningMessage).
    /// If directory doesn't exist, returns home directory and a warning message.
    /// </summary>
    private static (string resolvedPath, string? warningMessage) ResolveStartLocation(string? startLocation)
    {
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (string.IsNullOrEmpty(startLocation))
        {
            return (homeDir, null);
        }

        string resolvedPath;
        if (Path.IsPathRooted(startLocation))
        {
            // Absolute path
            resolvedPath = startLocation;
        }
        else
        {
            // Relative path - resolve from home directory
            resolvedPath = Path.Combine(homeDir, startLocation);
        }

        if (!Directory.Exists(resolvedPath))
        {
            var warning = $"⚠️ Warning: Specified start_location does not exist: {resolvedPath}\nConsole started in default location (home directory) instead.\n";
            return (homeDir, warning);
        }

        return (resolvedPath, null);
    }

}
