using System.Runtime.InteropServices;
using System.Text;

namespace PowerShell.MCP.Services;

/// <summary>
/// Writes down what a console looked like when it did not come back to its
/// prompt after a cancel, for a stall that has not been reproduced on demand.
/// </summary>
/// <remarks>
/// Seen twice (2026-11-19, lilypond; 2026-12-08, gh run watch; both native
/// programs that had waited on the console's input): after the cancel, the
/// cancelled command's result arrived, so the engine got as far as
/// NotifyResultReady, but the engine did not tick again for 11 minutes or
/// more, with no child process left. Cancelling cmd /c pause, python input(),
/// a raw-mode read or gh run watch itself returned at once (2026-12-08).
/// While the console is stuck, no PowerShell code of the engine runs, so the
/// watch is a timer on a thread-pool thread. It reads only what is safe from
/// there: the engine's own marks of how far it got (<see cref="Mark"/>),
/// the console's input mode and pending input, and the console's child
/// processes. One report per cancel, in
/// %TEMP%\PowerShell.MCP.Diagnostics\stall-{pid}-{time}.log, with a line
/// added when the console is back.
/// </remarks>
public static class StallWatch
{
    /// <summary>How long after a cancel the console may take to be back at its prompt before it is written down.</summary>
    internal static TimeSpan Threshold { get; set; } = TimeSpan.FromSeconds(30);

    private const int MarkCapacity = 32;
    private static readonly object _lock = new();
    private static readonly Queue<(DateTime Utc, string Where)> _marks = new();
    private static Timer? _timer;
    private static DateTime _reportedCancelUtc;
    private static string? _reportPath;
    private static DateTime _reportWrittenUtc;

    /// <summary>Directory the reports go to. Settable for tests.</summary>
    internal static string Directory { get; set; } = Path.Combine(Path.GetTempPath(), "PowerShell.MCP.Diagnostics");

    /// <summary>Starts the watch (once per process).</summary>
    public static void Start()
    {
        lock (_lock)
        {
            _timer ??= new Timer(_ => Check(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>Notes how far the engine (or the cancel) got. Cheap; keeps the last 32.</summary>
    public static void Mark(string where)
    {
        lock (_lock)
        {
            _marks.Enqueue((DateTime.UtcNow, where));
            while (_marks.Count > MarkCapacity) _marks.Dequeue();
        }
    }

    /// <summary>The console is back at its prompt after the cancel made at <paramref name="cancelUtc"/>.</summary>
    internal static void NoteBackAtPrompt(DateTime cancelUtc)
    {
        string? path;
        var text = new StringBuilder();
        lock (_lock)
        {
            if (_reportPath == null || _reportedCancelUtc != cancelUtc) return;
            path = _reportPath;
            _reportPath = null;
            // What the engine did between the report and now: where it was
            // held up shows as the gap before the last of these.
            text.AppendLine();
            text.AppendLine("Marks since the report (UTC):");
            var any = false;
            foreach (var (utc, where) in _marks)
            {
                if (utc <= _reportWrittenUtc) continue;
                text.AppendLine($"  {utc:HH:mm:ss.fff}  {where}");
                any = true;
            }
            if (!any) text.AppendLine("  (none)");
        }
        var seconds = (DateTime.UtcNow - cancelUtc).TotalSeconds;
        text.AppendLine();
        text.AppendLine($"Back at the prompt {seconds:F1}s after the cancel ({DateTime.Now:yyyy-MM-dd HH:mm:ss}, {DateTime.UtcNow:HH:mm:ss.fff} UTC).");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { File.AppendAllText(path, text.ToString()); }
            catch { }
        });
    }

    private static void Check()
    {
        try
        {
            if (ExecutionState.CancelledCommand is not { } cancelled || ExecutionState.CancelledAtUtc is not { } cancelUtc) return;
            if (cancelled.SecondsAgo < Threshold.TotalSeconds) return;
            lock (_lock)
            {
                if (_reportedCancelUtc == cancelUtc) return; // once per cancel
                _reportedCancelUtc = cancelUtc;
            }
            var writtenUtc = DateTime.UtcNow;
            var report = BuildReport(cancelled.Pipeline, cancelled.SecondsAgo);
            System.IO.Directory.CreateDirectory(Directory);
            var path = Path.Combine(Directory, $"stall-{Environment.ProcessId}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(path, report);
            lock (_lock)
            {
                if (_reportedCancelUtc == cancelUtc)
                {
                    _reportPath = path;
                    _reportWrittenUtc = writtenUtc;
                }
            }
        }
        catch
        {
            // Diagnostics only: never a reason for trouble.
        }
    }

    internal static string BuildReport(string pipeline, double secondsSinceCancel)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"PowerShell.MCP console stall after a cancel ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine($"pid {Environment.ProcessId}, PowerShell.MCP {MCPModuleInitializer.ServerVersion}, .NET {Environment.Version}, {RuntimeInformation.OSDescription}");
        sb.AppendLine($"cancelled command: {ConsoleObservation.Summarize(pipeline)}");
        sb.AppendLine($"seconds since the cancel: {secondsSinceCancel:F1}");
        sb.AppendLine($"status: {ExecutionState.Status}, seconds since the engine's last tick: {ExecutionState.SecondsSinceTick:F1}");
        sb.AppendLine($"awaiting input: {PowerShellCommunication.IsAwaitingInput}");

        sb.AppendLine();
        sb.AppendLine("Marks (UTC), oldest first:");
        lock (_lock)
        {
            foreach (var (utc, where) in _marks) sb.AppendLine($"  {utc:HH:mm:ss.fff}  {where}");
        }

        if (OperatingSystem.IsWindows())
        {
            sb.AppendLine();
            sb.AppendLine(ConsoleInputDescription());
            sb.AppendLine("Child processes:");
            var any = false;
            foreach (var (pid, name) in ChildProcesses(Environment.ProcessId))
            {
                sb.AppendLine($"  {pid} {name}");
                any = true;
            }
            if (!any) sb.AppendLine("  (none)");
        }
        return sb.ToString();
    }

    // ----- Windows: console input and child processes -----

    private const int STD_INPUT_HANDLE = -10;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNumberOfConsoleInputEvents(IntPtr hConsoleInput, out uint lpcNumberOfEvents);

    private static string ConsoleInputDescription()
    {
        try
        {
            var handle = GetStdHandle(STD_INPUT_HANDLE);
            var mode = GetConsoleMode(handle, out var m) ? $"0x{m:X4}" : $"unreadable (error {Marshal.GetLastWin32Error()})";
            var pending = GetNumberOfConsoleInputEvents(handle, out var n) ? n.ToString() : $"unreadable (error {Marshal.GetLastWin32Error()})";
            return $"console input mode: {mode}, pending input events: {pending}";
        }
        catch (Exception ex)
        {
            return $"console input: {ex.GetType().Name}";
        }
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static List<(int Pid, string Name)> ChildProcesses(int parentPid)
    {
        var children = new List<(int, string)>();
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return children;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry)) return children;
            do
            {
                if (entry.th32ParentProcessID == parentPid) children.Add(((int)entry.th32ProcessID, entry.szExeFile));
            } while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return children;
    }
}
