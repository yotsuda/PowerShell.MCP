using System.IO.Pipes;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace PowerShell.MCP.Proxy.Services;

/// <summary>
/// Passes the progress bar of the command a tool call waits for on to the MCP
/// client, as progress notifications for that call.
/// </summary>
/// <remarks>
/// The bar is read once a second from the console's status pipe, which takes
/// no input and leaves the control pipe to the command. A command that ends
/// within the first second is never asked about. One relay serves one tool
/// call: the notifications of a call must have ever larger values, whichever
/// console they come from.
/// </remarks>
public sealed class ProgressRelay
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    // How much a notification without a percentage of its own adds: small
    // enough to stay below the next real percentage.
    private const float Step = 0.001f;

    // Sent in place of a bar that went away while the command goes on.
    internal const string Running = "Running...";

    internal readonly record struct Bar(int? Percent, string Message);

    private readonly Func<ProgressNotificationValue, Task> _send;
    private readonly Func<int, CancellationToken, Task<Bar?>> _read;
    private readonly TimeSpan _interval;
    private float _last = -1;
    private Bar? _lastBar;

    internal ProgressRelay(Func<ProgressNotificationValue, Task> send, Func<int, CancellationToken, Task<Bar?>>? read = null, TimeSpan? interval = null)
    {
        _send = send;
        _read = read ?? ReadBarAsync;
        _interval = interval ?? DefaultInterval;
    }

    /// <summary>Null when the client did not ask for progress on this call.</summary>
    public static ProgressRelay? For(McpServer? server, ProgressToken? token)
    {
        if (server == null || token is not { } progressToken) return null;
        // Not cancellable: a notification cut off half-written would break
        // the message stream.
        return new ProgressRelay(value => server.NotifyProgressAsync(progressToken, value, cancellationToken: CancellationToken.None));
    }

    /// <summary>
    /// Relays the console's progress until disposed. Disposing waits for a
    /// notification being sent, so that none follows the call's response.
    /// </summary>
    public IAsyncDisposable Follow(string pipeName, CancellationToken cancellationToken) =>
        new Following(this, ConsoleSessionManager.GetPidFromPipeName(pipeName), cancellationToken);

    private sealed class Following : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Task _loop;

        public Following(ProgressRelay relay, int? pid, CancellationToken cancellationToken)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _loop = pid is int p ? relay.RunAsync(p, _stop.Token) : Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop;
            _stop.Dispose();
        }
    }

    private async Task RunAsync(int pid, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_interval, cancellationToken);
                Bar? bar;
                try { bar = await _read(pid, cancellationToken); }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    continue; // busy with another reader, or the console is gone: not the end of the bar
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (Next(bar) is { } value) await _send(value);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // Progress is an extra: never let it fail the command.
            Console.Error.WriteLine($"[WARN] Progress relay stopped: {ex.Message}");
        }
    }

    /// <summary>
    /// The notification for a bar, or null when nothing changed. MCP wants
    /// every value above the one before, but a bar may start over (the next
    /// activity) or have no percentage: then only the text goes out, with the
    /// percentage in it if there is one, and no total.
    /// <para>
    /// MCP has no way to take progress back, and a client keeps showing the
    /// last text until the call ends. So when the bar goes away, Running takes
    /// its place. An empty text would not do: Claude Code then shows the bare
    /// value ("Processing... 100.005", or "16%" with a total).
    /// </para>
    /// </summary>
    internal ProgressNotificationValue? Next(Bar? current)
    {
        if (current == _lastBar) return null;
        _lastBar = current;
        var bar = current ?? new Bar(null, Running);

        if (bar.Percent is int percent && percent > _last)
        {
            _last = percent;
            return new ProgressNotificationValue { Progress = percent, Total = 100, Message = bar.Message };
        }

        _last = Math.Max(_last, 0) + Step;
        return new ProgressNotificationValue
        {
            Progress = _last,
            Message = bar.Percent is int p ? $"{bar.Message} ({p}%)" : bar.Message,
        };
    }

    private static async Task<Bar?> ReadBarAsync(int pid, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        using var pipe = new NamedPipeClientStream(".",
            ConsoleSessionManager.StatusPipeNameFor(ConsoleSessionManager.DefaultPipeName, pid),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token);

        var length = new byte[4];
        await pipe.ReadExactlyAsync(length, timeout.Token);
        var size = BitConverter.ToInt32(length);
        if (size is <= 0 or > 64 * 1024) throw new InvalidDataException($"Status message of {size} bytes.");
        var message = new byte[size];
        await pipe.ReadExactlyAsync(message, timeout.Token);
        return Parse(message);
    }

    /// <summary>The bar in a status message; null when no command has one open.</summary>
    internal static Bar? Parse(ReadOnlyMemory<byte> statusMessage)
    {
        using var doc = JsonDocument.Parse(statusMessage);
        if (!doc.RootElement.TryGetProperty("progress", out var progress) || progress.ValueKind != JsonValueKind.Object) return null;
        var message = progress.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "";
        int? percent = progress.TryGetProperty("percent", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
        return new Bar(percent, message);
    }
}
