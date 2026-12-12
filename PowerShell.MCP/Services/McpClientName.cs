using System.Diagnostics;
using System.Management.Automation;
using System.Text.RegularExpressions;

namespace PowerShell.MCP.Services;

/// <summary>
/// Best-effort name of the MCP client behind a proxy process (Claude Code,
/// Claude Desktop, VS Code, Cursor, else the proxy's process name), found by
/// walking the proxy and its parents. Used by Get-MCPOwner and Get-MCPSession.
/// </summary>
public static class McpClientName
{
    private const int MaxDepth = 5;

    public static string? Resolve(int proxyPid) => Find(proxyPid).Name;

    /// <summary>
    /// The client's name and the process it was recognized in (null when it
    /// was not recognized and the name is the proxy's own process name).
    /// </summary>
    internal readonly record struct Client(string? Name, Process? Process);

    internal static Client Find(int proxyPid)
    {
        Process? proxy;
        try { proxy = Process.GetProcessById(proxyPid); }
        catch { return default; }

        try
        {
            var current = proxy;
            for (int i = 0; current != null && i < MaxDepth; i++)
            {
                var name = SafeName(current);
                var path = SafePath(current);
                var match = Classify(name, path);
                if (match != null) return new Client(match, current);
                current = GetParent(current);
            }
        }
        catch
        {
            // Process lookup is best effort.
        }
        return new Client(SafeName(proxy) is { Length: > 0 } n ? n : null, null);
    }

    /// <summary>
    /// Claude Desktop and the Claude Code CLI are BOTH a process named
    /// 'claude' (Windows: claude.exe; macOS: Claude). Only the install path
    /// separates them — Desktop lives under ...\AnthropicClaude\... or
    /// /Applications/Claude.app/..., or for the Microsoft Store version
    /// C:\Program Files\WindowsApps\Claude_&lt;version&gt;_&lt;arch&gt;__&lt;id&gt;\,
    /// while the CLI is a standalone binary such as ~/.local/bin/claude. So the
    /// path test has to come first. (The Claude Code that Desktop bundles runs
    /// from its data folder, %LOCALAPPDATA%\Claude-Data\...\claude-code\, and
    /// is Claude Code.)
    /// </summary>
    internal static string? Classify(string name, string? path)
    {
        name = name.ToLowerInvariant();
        path ??= "";
        if (Regex.IsMatch(path, @"AnthropicClaude|Claude\.app|\\WindowsApps\\Claude_", RegexOptions.IgnoreCase)) return "Claude Desktop";
        // A Claude Code that updated itself while running keeps going as
        // "claude.exe.old.<n>" (Windows renames the busy exe aside), while its
        // path already names the new claude.exe.
        if (name is "claude" or "node" || name.StartsWith("claude.exe.old", StringComparison.Ordinal)
            || Regex.IsMatch(path, @"claude-code|claude_code|[\\/]claude(\.exe)?$", RegexOptions.IgnoreCase)) return "Claude Code";
        if (Regex.IsMatch(name, "^code$|^code - insiders$")) return "VS Code";
        if (name.Contains("cursor")) return "Cursor";
        return null;
    }

    private static string SafeName(Process p)
    {
        try { return p.ProcessName; } catch { return ""; }
    }

    private static string? SafePath(Process p)
    {
        try { return p.MainModule?.FileName; } catch { return null; }
    }

    /// <summary>
    /// PowerShell's own Process.Parent (a CodeProperty in its type data),
    /// which works on every platform PowerShell runs on.
    /// </summary>
    private static Process? GetParent(Process p)
    {
        try { return PSObject.AsPSObject(p).Properties["Parent"]?.Value as Process; }
        catch { return null; }
    }
}
