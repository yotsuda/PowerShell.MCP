using System;
using System.IO;
using System.Text;

namespace PowerShell.MCP.Services;

/// <summary>
/// TextWriter that forwards every write to a primary writer (typically the
/// original Console.Out / Console.Error) AND captures the same bytes into a
/// StringBuilder for later retrieval. Used by the MCP polling engine to
/// observe output that bypasses PowerShell's stream system entirely:
/// <c>[Console]::WriteLine</c>, <c>[Console]::Error.WriteLine</c>, and
/// .NET libraries that write directly to the standard streams without
/// going through Write-Output / Write-Error. Pre-fix those bytes were
/// invisible to the AI side because <c>2&gt;&amp;1 | Tee-Object</c> only
/// taps the PowerShell pipeline; .NET-level direct writes never enter
/// it. The polling engine swaps Console.Out and Console.Error to
/// instances of this class for the duration of one user command, then
/// restores the originals — the visible terminal sees the writes in
/// real time (forwarded via the primary), and the AI gets them from
/// the StringBuilder.
/// </summary>
/// <remarks>
/// <para>
/// Only Write(char), Write(string), and WriteLine(string) are
/// overridden. The base TextWriter routes every other overload through
/// these eventually, so capture coverage is complete without
/// re-implementing the dozen-plus convenience overloads.
/// </para>
/// <para>
/// Encoding is delegated to the primary so the wrapped writer reports
/// the same encoding as what callers were already targeting (UTF-8 in
/// pwsh.exe under default configuration). Misreporting it would
/// confuse code that inspects <c>[Console]::Out.Encoding</c> for byte-
/// level work.
/// </para>
/// <para>
/// What the host itself renders is not a direct write. On Windows the
/// console host draws through Win32 calls that never reach this tee, but
/// on Linux and macOS it writes through Console.Out — every formatted
/// result, Write-Host line and prompt would be captured a second time and
/// come back to the AI as "direct" output. <see cref="TeePSHostUserInterface"/>
/// therefore opens a <see cref="Suppress"/> scope around each host write:
/// the text still reaches the console, it is just not captured.
/// </para>
/// <para>
/// Flush forwards to the primary; the StringBuilder doesn't need
/// flushing. Not thread-safe — the polling engine runs one command at a
/// time and the swap/restore happens around a single
/// <c>Invoke-Captured | Tee-Object | Out-Host</c> pipeline, so
/// concurrent writers are not a concern in practice.
/// </para>
/// </remarks>
public sealed class TeeTextWriter : TextWriter
{
    private readonly TextWriter _primary;
    private readonly StringBuilder _capture;

    // Per thread: the host writes on the pipeline thread, the same one a
    // user's [Console]::WriteLine runs on, and a scope there must not hide
    // a write from another thread.
    [ThreadStatic] private static int t_suppressed;

    public TeeTextWriter(TextWriter primary, StringBuilder capture)
    {
        _primary = primary;
        _capture = capture;
        // A tee is installed as a command starts, right after the command's
        // echo, which ends its line — not whatever the previous command left.
        _atLineStart = true;
    }

    /// <summary>
    /// Until the returned scope is disposed, writes on this thread reach
    /// the primary writer but are not captured. Scopes nest.
    /// </summary>
    public static IDisposable Suppress()
    {
        t_suppressed++;
        return new SuppressScope();
    }

    private sealed class SuppressScope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            t_suppressed--;
        }
    }

    private static bool Capturing => t_suppressed == 0;

    private static volatile bool _atLineStart = true;

    /// <summary>
    /// Whether the last text written through a tee ended a line. On Linux and
    /// macOS everything the console shows during a command goes through here,
    /// so the engine asks this before writing the next prompt instead of
    /// Console.CursorLeft — which there asks the terminal and reads the reply
    /// from the keyboard input, and after a cancelled command waited for that
    /// reply until the user pressed a key.
    /// </summary>
    public static bool AtLineStart => _atLineStart;

    private static void Track(string text)
    {
        // A colour reset or other control sequence after the newline does
        // not move the cursor off the line start: judge by what precedes it.
        var end = text.Length;
        while (end > 0)
        {
            var esc = text.LastIndexOf('\u001b', end - 1);
            if (esc < 0 || esc + 1 >= end || text[esc + 1] != '[' || !char.IsAsciiLetter(text[end - 1])) break;
            if (text.AsSpan(esc + 2, end - esc - 3).ContainsAnyExcept("0123456789;?")) break;
            end = esc;
        }
        if (end > 0) _atLineStart = text[end - 1] is '\n' or '\r';
    }

    public override Encoding Encoding => _primary.Encoding;

    public override void Write(char value)
    {
        _primary.Write(value);
        _atLineStart = value is '\n' or '\r';
        if (!Capturing) return;
        _capture.Append(value);
        RunningOutput.Append(value);
    }

    public override void Write(string? value)
    {
        if (value == null) return;
        _primary.Write(value);
        Track(value);
        if (!Capturing) return;
        _capture.Append(value);
        RunningOutput.Append(value);
    }

    public override void WriteLine(string? value)
    {
        _primary.WriteLine(value);
        _atLineStart = true;
        if (!Capturing) return;
        if (value != null) _capture.Append(value);
        _capture.Append(_primary.NewLine ?? "\n");
        RunningOutput.AppendLine(value);
    }

    public override void Flush() => _primary.Flush();
}
