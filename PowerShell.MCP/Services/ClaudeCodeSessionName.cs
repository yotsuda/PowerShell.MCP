using System.Diagnostics;
using System.Text.Json;

namespace PowerShell.MCP.Services;

/// <summary>
/// The name of a Claude Code conversation (as set with /rename, or shown in
/// its session list), for Get-MCPSession.
/// </summary>
/// <remarks>
/// Claude Code keeps one file per running conversation,
/// {config dir}/sessions/{claude PID}.json, with fields such as "pid",
/// "sessionId", "startedAt" (Unix ms) and "name". This is Claude Code's
/// internal state, not a documented interface: it may change or go away in
/// any version, so every failure here simply means "no name". Only that one
/// file is read; the other files in the folder (such as {pid}.{hex}.key)
/// are never opened.
/// </remarks>
internal static class ClaudeCodeSessionName
{
    /// <summary>
    /// Claude Code writes the file shortly after its process starts. A file
    /// that claims to have started well before the process did belongs to an
    /// earlier process that had the same PID.
    /// </summary>
    private static readonly TimeSpan StartSlack = TimeSpan.FromMinutes(5);

    public static string? Of(Process claude)
    {
        try
        {
            var path = Path.Combine(ConfigDirectory(), "sessions", $"{claude.Id}.json");
            if (!File.Exists(path)) return null;
            DateTime? started = null;
            try { started = claude.StartTime.ToUniversalTime(); } catch { }
            return Parse(File.ReadAllText(path), claude.Id, started);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>CLAUDE_CONFIG_DIR when set (Claude Code honors it), else ~/.claude.</summary>
    private static string ConfigDirectory() =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    internal static string? Parse(string json, int pid, DateTime? processStartUtc)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("pid", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var filePid) || filePid != pid)
                return null;
            if (processStartUtc is DateTime start
                && root.TryGetProperty("startedAt", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var ms)
                && DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime + StartSlack < start)
                return null;
            if (!root.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) return null;
            var name = n.GetString()?.Trim();
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch
        {
            return null;
        }
    }
}
