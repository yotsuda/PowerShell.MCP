using System.Management.Automation;

namespace PowerShell.MCP.Services;

/// <summary>
/// The progress bars (Write-Progress) the AI command running now has open,
/// so that the proxy can pass them on to the MCP client as progress
/// notifications. The status pipe reads it (<see cref="ConsoleObservation"/>).
/// </summary>
/// <remarks>
/// Fed by <see cref="TeePSHostUserInterface"/>, which every progress record
/// goes through. Read from the pipe thread while the command runs, with no
/// runspace. Between commands there is nothing to read.
/// </remarks>
public static class RunningProgress
{
    private const int MaxMessageLength = 200;

    // A cmdlet that never completes its record leaves a bar behind for every
    // call; pwsh drops old ones too.
    private const int MaxBars = 64;

    private readonly record struct Key(long SourceId, int ActivityId);

    private sealed record Bar(int ParentId, string Activity, string Status, string Operation, int Percent, long Order);

    private static readonly object _lock = new();
    private static Dictionary<Key, Bar>? _bars;
    private static long _order;

    public static void Begin()
    {
        lock (_lock) { _bars = new Dictionary<Key, Bar>(); }
    }

    public static void End()
    {
        lock (_lock) { _bars = null; }
    }

    public static void Update(long sourceId, ProgressRecord? record)
    {
        if (record == null) return;
        lock (_lock)
        {
            if (_bars == null) return;
            var key = new Key(sourceId, record.ActivityId);
            if (record.RecordType == ProgressRecordType.Completed)
            {
                _bars.Remove(key);
                return;
            }
            _bars[key] = new Bar(record.ParentActivityId, record.Activity ?? "", record.StatusDescription ?? "",
                record.CurrentOperation ?? "", record.PercentComplete, ++_order);
            if (_bars.Count > MaxBars) _bars.Remove(_bars.MinBy(b => b.Value.Order).Key);
        }
    }

    /// <summary>
    /// What to show of the open bars, or null when there is none: the bar
    /// updated last, under its outermost parent. The percentage is that
    /// parent's, the part that covers the whole operation; null if unknown.
    /// </summary>
    public static (int? Percent, string Message)? Snapshot()
    {
        Bar latest, root;
        lock (_lock)
        {
            if (_bars == null || _bars.Count == 0) return null;
            var (key, bar) = _bars.MaxBy(b => b.Value.Order);
            latest = root = bar;
            // Bounded: records can name each other as parents.
            for (var depth = 0; depth < MaxBars && root.ParentId >= 0; depth++)
            {
                if (!_bars.TryGetValue(key with { ActivityId = root.ParentId }, out var parent)) break;
                root = parent;
            }
        }

        var message = Describe(root);
        if (!ReferenceEquals(root, latest)) message += " > " + Describe(latest);
        if (message.Length > MaxMessageLength) message = message[..(MaxMessageLength - 3)] + "...";
        return (root.Percent is >= 0 and <= 100 ? root.Percent : null, message);
    }

    private static string Describe(Bar bar)
    {
        var detail = string.Join(" ", new[] { OneLine(bar.Status), OneLine(bar.Operation) }.Where(s => s.Length > 0));
        var activity = OneLine(bar.Activity);
        return detail.Length == 0 ? activity : activity.Length == 0 ? detail : $"{activity}: {detail}";
    }

    private static string OneLine(string text) => RunningOutput.Clean(text).Replace('\n', ' ').Trim();
}
