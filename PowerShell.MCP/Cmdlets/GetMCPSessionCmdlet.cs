using System.IO.Pipes;
using System.Management.Automation;
using System.Runtime.InteropServices;
using System.Text.Json;
using PowerShell.MCP.Services;

namespace PowerShell.MCP.Cmdlets;

/// <summary>
/// Get-MCPSession: every PowerShell.MCP console on this machine, which AI
/// session owns it, and what it is doing.
/// </summary>
/// <remarks>
/// Ownership comes from the control pipes' names
/// ({base}.{proxyPid}.{agentId}.{pwshPid}, or {base}.{pwshPid} while
/// unowned), which are listed but never opened. What a console is doing
/// comes from its read-only status pipe (StatusPipeServer), which takes no
/// input. So this cmdlet cannot disturb a console, and anything it may show
/// is already readable by the same user. Only consoles of this pipe
/// namespace are listed (PSMCP, or POWERSHELL_MCP_PIPE_NAME).
/// </remarks>
[Cmdlet(VerbsCommon.Get, "MCPSession")]
[OutputType(typeof(ConsoleSession))]
public sealed class GetMCPSessionCmdlet : PSCmdlet
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);

    protected override void EndProcessing()
    {
        var consoles = ConsolePipes.Enumerate(NamedPipeServer.BasePipeName).ToList();

        var withStatusPipe = ConsolePipes.StatusPipePids(NamedPipeServer.BasePipeName);
        var probes = consoles
            .Select(c => withStatusPipe.Contains(c.Pid) ? ProbeAsync(c.Pid) : Task.FromResult<string?>(null))
            .ToArray();
        try { Task.WaitAll(probes); } catch { /* each probe handles its own failure */ }

        var clients = new Dictionary<int, (string? Client, string? SessionName)>();
        var sessions = new List<ConsoleSession>();
        for (int i = 0; i < consoles.Count; i++)
        {
            var c = consoles[i];
            var session = new ConsoleSession
            {
                Pid = c.Pid,
                ProxyPid = c.ProxyPid,
                AgentId = c.AgentId,
                IsCurrent = c.Pid == Environment.ProcessId,
            };
            if (c.ProxyPid is int proxyPid)
            {
                if (!clients.TryGetValue(proxyPid, out var client))
                    clients[proxyPid] = client = ResolveClient(proxyPid);
                session.Client = client.Client;
                session.SessionName = client.SessionName;
            }
            var json = probes[i].IsCompletedSuccessfully ? probes[i].Result : null;
            if (json != null) ApplyStatus(session, json);
            sessions.Add(session);
        }

        foreach (var s in Order(sessions)) WriteObject(s);
    }

    /// <summary>
    /// The order the table view groups by: owned consoles by client, then by
    /// session (named ones by name, then unnamed ones by ProxyPid), the main
    /// agent before its sub-agents, then by console PID; unowned ones last.
    /// The view's GroupBy only starts a new group where the value changes, so
    /// the grouping has to be the order of the output.
    /// </summary>
    internal static IEnumerable<ConsoleSession> Order(IEnumerable<ConsoleSession> sessions) => sessions
        .OrderBy(s => s.Owned ? 0 : 1)
        .ThenBy(s => s.Client ?? "", StringComparer.OrdinalIgnoreCase)
        .ThenBy(s => s.SessionName is null ? 1 : 0)
        .ThenBy(s => s.SessionName ?? "", StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(s => s.ProxyPid)
        .ThenBy(s => s.AgentId == "default" ? "" : s.AgentId, StringComparer.Ordinal)
        .ThenBy(s => s.Pid);

    /// <summary>The client behind a proxy and, for Claude Code, the conversation's name.</summary>
    private static (string? Client, string? SessionName) ResolveClient(int proxyPid)
    {
        var client = McpClientName.Find(proxyPid);
        var sessionName = client is { Name: "Claude Code", Process: { } process }
            ? ClaudeCodeSessionName.Of(process)
            : null;
        return (client.Name, sessionName);
    }

    /// <summary>Reads the one message a console's status pipe sends; null when there is none.</summary>
    private static async Task<string?> ProbeAsync(int pwshPid)
    {
        try
        {
            using var cts = new CancellationTokenSource(ProbeTimeout);
            using var pipe = new NamedPipeClientStream(".", StatusPipeServer.PipeNameFor(pwshPid), PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cts.Token);
            return await NamedPipeServer.ReceiveMessageAsync(pipe, cts.Token, 64 * 1024);
        }
        catch
        {
            return null;
        }
    }

    internal static void ApplyStatus(ConsoleSession session, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        session.Status = MapStatus(Str("status"));
        session.Name = Str("name");
        session.Version = Str("version");
        session.Cwd = Str("cwd");
        session.Command = Str("pipeline");
        session.Note = Str("note");
        if (root.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
            session.Duration = TimeSpan.FromSeconds(Math.Round(d.GetDouble()));
    }

    internal static string MapStatus(string? status) => status switch
    {
        "standby" => "Standby",
        "busy" => "Busy",
        "awaiting_input" => "AwaitingInput",
        "completed" => "Completed",
        "user_command" => "UserCommand",
        "remote" => "Remote",
        "engine_stopped" => "EngineStopped",
        _ => "Unknown",
    };
}

/// <summary>Lists the control pipes of one namespace and reads ownership from their names.</summary>
internal static class ConsolePipes
{
    internal readonly record struct Entry(int Pid, int? ProxyPid, string? AgentId);

    public static IEnumerable<Entry> Enumerate(string baseName)
    {
        var seen = new HashSet<int>();
        foreach (var name in ListPipeNames($"{baseName}.*"))
        {
            if (Parse(name, baseName) is { } entry && seen.Add(entry.Pid))
                yield return entry;
        }
    }

    /// <summary>
    /// PIDs of the consoles that have a status pipe, so the consoles of older
    /// versions are not waited on for a connection that cannot come.
    /// </summary>
    public static HashSet<int> StatusPipePids(string baseName)
    {
        var prefix = StatusPipeServer.PipeNameFor(0)[..^1]; // "{base}-status."
        var pids = new HashSet<int>();
        foreach (var name in ListPipeNames($"{prefix}*"))
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(name[prefix.Length..], out var pid))
                pids.Add(pid);
        }
        return pids;
    }

    /// <summary>
    /// {base}.{pwshPid} (unowned) or {base}.{proxyPid}.{agentId}.{pwshPid}
    /// (owned); anything else, including another namespace that starts the
    /// same way (PSMCPDEV against PSMCP), is not a console of this one.
    /// </summary>
    internal static Entry? Parse(string pipeName, string baseName)
    {
        var parts = pipeName.Split('.');
        if (parts[0] != baseName) return null;
        if (parts.Length == 2 && int.TryParse(parts[1], out var unownedPid))
            return new Entry(unownedPid, null, null);
        if (parts.Length == 4 && int.TryParse(parts[1], out var proxyPid) && parts[2].Length > 0 && int.TryParse(parts[3], out var pid))
            return new Entry(pid, proxyPid, parts[2]);
        return null;
    }

    /// <summary>
    /// Windows lists pipes under \\.\pipe\; .NET elsewhere makes them Unix
    /// sockets named CoreFxPipe_{name} in the temp folder (/tmp, or $TMPDIR
    /// on macOS). Same scan as the proxy's ConsoleSessionManager.EnumeratePipes.
    /// </summary>
    private static IEnumerable<string> ListPipeNames(string pattern)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string[] files;
            try { files = Directory.GetFiles(@"\\.\pipe\", pattern); }
            catch { yield break; }
            foreach (var f in files) yield return Path.GetFileName(f);
            yield break;
        }

        var dirs = new List<string> { "/tmp" };
        var tmpDir = Environment.GetEnvironmentVariable("TMPDIR")?.TrimEnd('/');
        if (!string.IsNullOrEmpty(tmpDir) && tmpDir != "/tmp") dirs.Add(tmpDir);
        foreach (var dir in dirs)
        {
            string[] files;
            try { files = Directory.Exists(dir) ? Directory.GetFiles(dir, $"CoreFxPipe_{pattern}") : []; }
            catch { continue; }
            foreach (var f in files) yield return Path.GetFileName(f)["CoreFxPipe_".Length..];
        }
    }
}
