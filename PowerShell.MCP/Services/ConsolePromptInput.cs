using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PowerShell.MCP.Services;

/// <summary>
/// On Windows, hands the console's input to a prompt an AI command shows
/// (Read-Host, Get-Credential, a choice, a missing parameter) and gives it
/// back to PSReadLine when the prompt has been answered.
/// </summary>
/// <remarks>
/// <para>
/// An AI command runs inside the engine's timer event while PSReadLine's
/// ReadLine is still active (see docs/Console-Input-Starvation.md). A prompt in
/// it met two things a prompt in a command typed by the user never does:
/// </para>
/// <list type="number">
///   <item>
///     PSReadLine's key thread is blocked in Console.ReadKey, so one key typed
///     as the answer went to it, not to the prompt. With
///     <c>Read-Host -AsSecureString</c> a character of the secret was missing,
///     and appeared in clear text at the next prompt. Before the prompt reads,
///     that ReadKey is given a key that does nothing (F24, which has no
///     character). PSReadLine asks for the next key only after its own thread
///     has handled this one, which is after the command.
///   </item>
///   <item>
///     PSReadLine turns line input off but leaves echo on. Windows takes that
///     mode but answers ERROR_INVALID_PARAMETER. pwsh's secure read, putting
///     back the mode it found, therefore failed with "The Win32 internal error
///     'The parameter is incorrect.' 0x57 occurred while setting the console
///     mode" after the secret had been typed. The prompt now finds the mode
///     pwsh's prompts normally find, and PSReadLine gets its own back.
///   </item>
/// </list>
/// <para>
/// Every step is best effort: where the console cannot be reached (redirected
/// input) the prompt reads as it did before.
/// </para>
/// </remarks>
internal readonly struct ConsolePromptInput : IDisposable
{
    private const uint ENABLE_PROCESSED_INPUT = 0x0001;
    private const uint ENABLE_LINE_INPUT = 0x0002;
    private const uint ENABLE_ECHO_INPUT = 0x0004;
    private const uint CookedInput = ENABLE_PROCESSED_INPUT | ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT;

    private const int STD_INPUT_HANDLE = -10;
    private const ushort KEY_EVENT = 0x0001;
    private const ushort VK_F24 = 0x87;

    // How long PSReadLine's thread may take to pick the key up. It is blocked
    // on the read, so this takes about a millisecond; the limit is reached only
    // when nothing is reading.
    private const int HandOverMs = 100;

    private readonly IntPtr _input;
    private readonly uint _mode;
    private readonly bool _restore;

    private ConsolePromptInput(IntPtr input, uint mode)
    {
        _input = input;
        _mode = mode;
        _restore = true;
    }

    /// <summary>Call on the home thread, right before the prompt reads; dispose after it.</summary>
    public static ConsolePromptInput Take()
    {
        if (!OperatingSystem.IsWindows()) return default;
        try
        {
            var input = GetStdHandle(STD_INPUT_HANDLE);
            if (!GetConsoleMode(input, out var mode)) return default;

            ReleasePendingReadKey(input);

            var cooked = ModeForPrompt(mode);
            if (cooked == mode || !SetConsoleMode(input, cooked)) return default;
            return new ConsolePromptInput(input, mode);
        }
        catch
        {
            return default;
        }
    }

    public void Dispose()
    {
        // The result says "failed" for PSReadLine's mode, although Windows
        // sets it (see the remarks).
        if (_restore) SetConsoleMode(_input, _mode);
    }

    internal static uint ModeForPrompt(uint mode) => mode | CookedInput;

    private static void ReleasePendingReadKey(IntPtr input)
    {
        var records = new INPUT_RECORD[1];
        records[0].EventType = KEY_EVENT;
        records[0].KeyDown = 1;
        records[0].RepeatCount = 1;
        records[0].VirtualKeyCode = VK_F24;
        if (!WriteConsoleInputW(input, records, 1, out _)) return;

        for (var waited = 0; waited < HandOverMs; waited += 5)
        {
            if (!GetNumberOfConsoleInputEvents(input, out var pending) || pending == 0) return;
            Thread.Sleep(5);
        }

        // Nobody was reading: a second prompt in one command, say. Take the
        // key back if it is next in line, so that the prompt does not get it.
        // (Behind something the user typed ahead it stays, and a read of
        // characters passes over it.)
        if (PeekConsoleInputW(input, records, 1, out var peeked) && peeked == 1
            && records[0].EventType == KEY_EVENT && records[0].VirtualKeyCode == VK_F24)
        {
            ReadConsoleInputW(input, records, 1, out _);
        }
    }

    // INPUT_RECORD with its KEY_EVENT_RECORD; the other events are no larger.
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT_RECORD
    {
        public ushort EventType;
        public ushort Padding;
        public int KeyDown;
        public ushort RepeatCount;
        public ushort VirtualKeyCode;
        public ushort VirtualScanCode;
        public ushort UnicodeChar;
        public uint ControlKeyState;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNumberOfConsoleInputEvents(IntPtr hConsoleInput, out uint lpcNumberOfEvents);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteConsoleInputW(IntPtr hConsoleInput, INPUT_RECORD[] lpBuffer, uint nLength, out uint lpNumberOfEventsWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekConsoleInputW(IntPtr hConsoleInput, [Out] INPUT_RECORD[] lpBuffer, uint nLength, out uint lpNumberOfEventsRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadConsoleInputW(IntPtr hConsoleInput, [Out] INPUT_RECORD[] lpBuffer, uint nLength, out uint lpNumberOfEventsRead);
}
