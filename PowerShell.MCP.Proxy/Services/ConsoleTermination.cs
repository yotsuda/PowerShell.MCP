using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PowerShell.MCP.Proxy.Services;

/// <summary>
/// Ends a console process for close_console.
/// </summary>
internal static class ConsoleTermination
{
    private const uint ProcessTerminate = 0x0001;

    /// <summary>
    /// Ends the process. On Windows with exit code 0: Process.Kill ends it with
    /// -1, and Windows Terminal keeps open the tab of a process that exits with
    /// anything but 0, with "[process exited with code 4294967295 (0xffffffff)]",
    /// so the window of a console close_console had closed stayed on screen. A
    /// console that closes itself when idle exits with 0 already.
    /// Throws as Process.GetProcessById does (ArgumentException) when the process
    /// is gone.
    /// </summary>
    public static void Terminate(int pid)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = OpenProcess(ProcessTerminate, false, pid);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    if (TerminateProcess(handle, 0)) return;
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
            // Gone (a process that has exited can still be opened while a
            // handle to it is held, and then refuses to terminate), or not ours
            // to open: Process reports either as before.
        }

        using var process = Process.GetProcessById(pid);
        process.Kill();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
