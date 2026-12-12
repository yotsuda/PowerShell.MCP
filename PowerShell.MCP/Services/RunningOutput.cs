using System.Text;
using System.Text.RegularExpressions;

namespace PowerShell.MCP.Services;

/// <summary>
/// What the AI command running now has shown in its console so far, in the
/// order it appeared, so that close_console can return it before killing the
/// console (#61). The result of a command is built only when it finishes;
/// a command that close_console ends never finishes, and without this its
/// output would die with the process.
/// </summary>
/// <remarks>
/// Fed by the same taps that capture a command's result: the host UI
/// (<see cref="TeePSHostUserInterface"/>, which also sees Out-Host's
/// rendering of the pipeline output and the per-stream lines) and
/// Console.Out / Console.Error (<see cref="TeeTextWriter"/>). It holds the
/// text, not objects, so it can be read from the pipe thread while the
/// command runs, with no runspace. Only an AI command records (the engine
/// calls <see cref="Begin"/> for it, not for its silent probes); between
/// commands there is nothing to read.
/// </remarks>
public static class RunningOutput
{
    /// <summary>The most a snapshot returns: the end of the output, where a command stopped.</summary>
    internal const int ShownChars = 16 * 1024;

    // Raw text is kept up to KeepChars; past that the start is dropped. Raw
    // text carries colour codes and redrawn lines, hence more than ShownChars.
    private const int KeepChars = 128 * 1024;

    private static readonly object _lock = new();
    private static StringBuilder? _text;
    private static bool _dropped;

    public static void Begin()
    {
        lock (_lock) { _text = new StringBuilder(); _dropped = false; }
    }

    public static void End()
    {
        lock (_lock) { _text = null; _dropped = false; }
    }

    public static void Append(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        lock (_lock)
        {
            if (_text == null) return;
            _text.Append(value);
            Trim();
        }
    }

    public static void Append(char value)
    {
        lock (_lock)
        {
            if (_text == null) return;
            _text.Append(value);
            Trim();
        }
    }

    public static void AppendLine(string? value)
    {
        lock (_lock)
        {
            if (_text == null) return;
            if (value != null) _text.Append(value);
            _text.Append('\n');
            Trim();
        }
    }

    private static void Trim()
    {
        if (_text!.Length <= KeepChars * 2) return;
        _text.Remove(0, _text.Length - KeepChars);
        _dropped = true;
    }

    /// <summary>
    /// The plain text shown so far, or null when no AI command is running.
    /// Only its end, up to <see cref="ShownChars"/>, when there is more.
    /// </summary>
    public static string? Snapshot()
    {
        string raw;
        bool dropped;
        lock (_lock)
        {
            if (_text == null) return null;
            raw = _text.ToString();
            dropped = _dropped;
        }
        return Shorten(Clean(raw), dropped);
    }

    internal static string Shorten(string text, bool dropped)
    {
        if (text.Length > ShownChars)
        {
            text = text[^ShownChars..];
            var lineStart = text.IndexOf('\n');
            if (lineStart >= 0 && lineStart < text.Length - 1) text = text[(lineStart + 1)..];
            dropped = true;
        }
        return dropped && text.Length > 0 ? "(earlier output not shown)\n" + text : text;
    }

    // Same as the engine's cleanup of captured console text
    // (MCPPollingEngine.ps1, $progressOverlayPattern and $vtPattern): the
    // redraw of pwsh's Minimal progress view, then colour and cursor codes.
    private static readonly Regex ProgressOverlay = new("\u001b\\[\\d+(?:;\\d+)*m[^\u001b]*?\\[\u001b\\[7m[^\u001b]*?\u001b\\[27m[^\u001b]*?\\]\u001b\\[0m", RegexOptions.Compiled);
    private static readonly Regex Vt = new("\u001b\\[[\\d;?]*[a-zA-Z]", RegexOptions.Compiled);

    /// <summary>
    /// Plain text as the console shows it: no control codes, and of a line
    /// redrawn with carriage returns (a spinner, a counter) only its last frame.
    /// </summary>
    internal static string Clean(string raw)
    {
        var text = Vt.Replace(ProgressOverlay.Replace(raw, ""), "");
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            lines[i] = line[(line.LastIndexOf('\r') + 1)..].TrimEnd();
        }
        return string.Join("\n", lines).Trim('\n');
    }
}
