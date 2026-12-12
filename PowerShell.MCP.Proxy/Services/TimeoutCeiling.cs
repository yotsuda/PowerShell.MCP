namespace PowerShell.MCP.Proxy.Services;

/// <summary>
/// The longest a blocking tool call may run before the DLL returns a timeout
/// response instead of the result.
///
/// This has to stay BELOW the connected client's own tool timeout. If the
/// client gives up first, a pipeline that then finishes normally has its
/// output drained into a response nobody is listening for
/// (NamedPipeServer's "success" branch consumes the console's cache), and
/// only clients that send notifications/cancelled let us put it back.
///
/// The client's timeout cannot be discovered — it lives in client config we
/// cannot read, and no protocol message carries it. So the ceiling is chosen
/// from what the client identifies itself as in the MCP handshake:
///
/// - <b>50s</b> by default. The MCP TypeScript SDK ships
///   DEFAULT_REQUEST_TIMEOUT_MSEC = 60000, so a client that has not
///   overridden it aborts at 60s. 50 leaves room for the pre-command
///   overhead the ceiling does not cover (console claim or spawn, measured
///   at ~3s) plus response assembly afterwards.
/// - <b>170s</b> for Claude Code. The number comes from the MCP timeout of
///   the Claude Code versions this was built against, 180s: a server cannot
///   see the client's timeout, so the ceiling sits a little under it. Later
///   versions were measured not to abort at all in their default
///   configuration (a long call is moved to a background task at 120s and
///   its result is still delivered — seen in the client logs as "still
///   running (120s elapsed)" followed by "completed successfully in 2m 50s"),
///   and they send notifications/cancelled when they do abort, so the
///   re-cache path catches what the ceiling would otherwise have to prevent.
///   170 stays right for both.
/// - <b>1800s</b> for Claude Code 2.1.337 and later, measured to move a call
///   still running at 120s to a background task and hand the AI the result
///   when the call returns. Under the 170s ceiling that result was a
///   "⧗ Pipeline is running" body the client then announced as the task
///   having completed, and the AI had to call wait_for_completion to get
///   what it was told it already had. With the longer ceiling the
///   background task finishes when the command does, carrying its output,
///   and the AI goes on with other work meanwhile.
///
/// An unrecognised or absent client name falls to 50: the failure direction
/// is one extra round trip, never a lost result.
/// </summary>
public static class TimeoutCeiling
{
    /// <summary>Ceiling for clients whose tolerance we have not measured.</summary>
    public const int ConservativeSeconds = 50;

    /// <summary>Ceiling for clients measured to tolerate a long blocking call.</summary>
    public const int RelaxedSeconds = 170;

    /// <summary>Ceiling for clients that move a long call to the background and deliver its result.</summary>
    public const int BackgroundingSeconds = 1800;

    /// <summary>The DLL's own upper bound; nothing may exceed it.</summary>
    public const int HardMaxSeconds = 1800;

    /// <summary>The first Claude Code measured to move a long call to the background (2.1.337, 2026-12-06).</summary>
    private static readonly Version ClaudeCodeBackgrounding = new(2, 1, 337);

    /// <summary>
    /// A tool's timeout_seconds left unset: the ceiling in force, so a call
    /// waits as long as its client does (see <see cref="Requested"/>).
    /// </summary>
    public const int UseCeiling = -1;

    /// <summary>The timeout a call asked for, the unset default read as the ceiling.</summary>
    public static int Requested(int timeoutSeconds) => timeoutSeconds < 0 ? _current : timeoutSeconds;

    /// <summary>Escape hatch for an operator who knows their client's timeout.</summary>
    public const string EnvVarName = "POWERSHELL_MCP_TIMEOUT_CEILING";

    /// <summary>
    /// clientInfo.name as sent in the MCP initialize request. Verified
    /// against Claude Code 2.1.234, which reports
    /// name="claude-code" / title="Claude Code".
    /// </summary>
    private const string ClaudeCodeClientName = "claude-code";

    private static volatile int _current = ConservativeSeconds;

    /// <summary>The ceiling in force for the connected client.</summary>
    public static int Seconds => _current;

    /// <summary>
    /// Records the client identity from the MCP handshake and fixes the
    /// ceiling. Called on every blocking tool call; the answer cannot change
    /// within a session, so repeat calls are just cheap re-resolution.
    /// </summary>
    public static void ObserveClient(string? clientName, string? clientVersion)
    {
        _current = Resolve(clientName, clientVersion, Environment.GetEnvironmentVariable(EnvVarName));
    }

    /// <summary>
    /// The ceiling decision, as a pure function of its inputs, so it can
    /// be tested without a live server or a mutated environment.
    /// </summary>
    public static int Resolve(string? clientName, string? clientVersion, string? envValue)
    {
        // An explicit operator override wins over anything we infer, but is
        // still held to the DLL's hard maximum. A malformed value is ignored
        // rather than treated as zero.
        if (int.TryParse(envValue, out var configured) && configured > 0)
            return Math.Min(configured, HardMaxSeconds);

        if (string.Equals(clientName, ClaudeCodeClientName, StringComparison.OrdinalIgnoreCase))
            return Version.TryParse(clientVersion, out var v) && v >= ClaudeCodeBackgrounding ? BackgroundingSeconds : RelaxedSeconds;

        return ConservativeSeconds;
    }

    /// <summary>
    /// Clamps a caller-requested timeout to the ceiling in force. The ceiling
    /// wins over the caller's floor: Math.Clamp throws when min exceeds max,
    /// and a future ceiling lower than some caller's minimum must not turn a
    /// tool call into a crash.
    /// </summary>
    public static int Clamp(int requestedSeconds, int minimumSeconds)
        => Math.Clamp(requestedSeconds, Math.Min(minimumSeconds, _current), _current);

    /// <summary>
    /// Never dispatch with less than this, even when the ceiling is already
    /// spent: a pipeline given zero budget would time out before it could
    /// possibly finish, and the caller asked for a command, not a refusal.
    /// </summary>
    public const int MinimumDispatchSeconds = 5;

    /// <summary>
    /// How long the pipeline itself may run, given how much of the ceiling
    /// this call has already spent getting to the point of dispatch.
    ///
    /// The ceiling is a deadline measured from when the client started
    /// waiting, not a duration for the pipeline alone. Console discovery,
    /// claiming, and above all a cold console spawn happen first and are
    /// invisible to the DLL's own timer — a spawn was measured at ~15s, which
    /// is enough to push a 50s-capped command's response past a 60s client
    /// timeout. Subtracting the elapsed time keeps the whole call inside the
    /// ceiling instead of just its last leg.
    /// </summary>
    public static int RemainingFor(int requestedSeconds, TimeSpan alreadyElapsed)
        => Remaining(requestedSeconds, alreadyElapsed, _current);

    /// <summary>
    /// <see cref="RemainingFor"/> against an explicit ceiling, so the budget
    /// arithmetic can be tested without the process-wide ceiling.
    /// </summary>
    public static int Remaining(int requestedSeconds, TimeSpan alreadyElapsed, int ceilingSeconds)
    {
        var budget = ceilingSeconds - (int)alreadyElapsed.TotalSeconds;
        if (budget < MinimumDispatchSeconds)
            budget = MinimumDispatchSeconds;

        return Math.Clamp(requestedSeconds, 0, budget);
    }
}
