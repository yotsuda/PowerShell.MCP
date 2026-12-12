using System.Diagnostics;

namespace PowerShell.MCP.Services;

/// <summary>
/// Result of an idle-standby reap evaluation. Drives the polling engine:
/// <see cref="Warn"/> prints the one-minute warning, <see cref="Close"/> means
/// the grace elapsed with no use and the console should close itself.
/// </summary>
public enum ReapAction { None, Warn, Close }

/// <summary>
/// Cross-process liveness coordination for standby-console auto-reaping.
///
/// <para>Each OWNED console publishes its own last-activity timestamp into a
/// small per-(proxy, agent) directory of marker files — one file per console
/// PID, whose content is <c>DateTime.UtcNow.Ticks</c>. A console only ever
/// writes its OWN file and reads the others', so there is no write contention
/// and no lock file is needed. This shared directory is the "shared memory":
/// the ONLY channel used to coordinate reaping — there is no round-trip to the
/// proxy.</para>
///
/// <para>The polling engine uses <see cref="EvaluateReap"/> to decide, purely
/// locally, whether an idle standby console should close itself. The console
/// whose marker is the most recent (the de-facto active one) is the "keeper"
/// and always survives; the stale siblings reap. This guarantees exactly one
/// survivor per session with no proxy involvement.</para>
///
/// <para>The keeper rule applies to the session's main agent only. A
/// sub-agent's consoles live in their own group (one per <c>agent_id</c>),
/// and a sub-agent is transient: it finishes and is never heard from again,
/// with nothing to tell its console so. Electing a keeper there would keep
/// one console per sub-agent open forever — a group of one is always its own
/// keeper. So a sub-agent-owned console gets no keeper exemption: idle past
/// the threshold, it warns and closes like any stale sibling. A sub-agent
/// that does come back simply gets a fresh console from the proxy.</para>
///
/// <para>A conversation's consoles (a "cv-" agent, allocated under the proxy's
/// --require-agent-id for a client such as Claude Desktop that serves several
/// conversations from one proxy) are kept like the main agent's: the user comes
/// back to a conversation, and expects its variables and location still there.
/// Nothing says when a conversation is over, though, so only the
/// <see cref="KeptConversations"/> most recently used conversations of a proxy
/// keep their keeper; an older one's console closes when idle, as a sub-agent's
/// does.</para>
///
/// <para>The marker directory is resolved under the per-user
/// <see cref="Environment.SpecialFolder.LocalApplicationData"/> (writable
/// without admin on every OS), NOT the system temp dir or the current
/// directory. Everything here is best-effort: any I/O failure leaves the
/// console alive (<see cref="EvaluateReap"/> never returns Close when the
/// group directory can't be read), so a locked-down or unwritable data dir
/// degrades to "never auto-reap" rather than to a wrongful close.</para>
/// </summary>
public static class ConsoleLiveness
{
    private static readonly object _lock = new();
    private static readonly int _pid = Process.GetCurrentProcess().Id;

    // Clock seam: overridable only from tests (via InternalsVisibleTo) so idle
    // and grace timing can be advanced deterministically instead of with real
    // waits. Production always runs on the real UTC clock. Declared before any
    // field whose initializer reads it so static init order stays correct.
    internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;
    private static long NowTicks() => UtcNow().Ticks;

    private static long _lastActivityTicks = NowTicks();

    // Identity of the owning session; null when this console is unowned.
    // Unowned consoles (user-started, or released after a disconnect) never
    // publish a marker and take no part in any keeper election.
    private static int? _proxyPid;
    private static string? _agentId;
    private static string? _markerPath;

    // A console a proxy started and whose session has gone away has nobody left
    // to close it: no AI remembers it and the user did not open it, so it would
    // otherwise sit there for good. It closes once idle, unless the user has run
    // a command in it since (then it is theirs). A window the user opened and an
    // AI merely claimed goes back to being the user's on release, and stays.
    private static bool _launchedByProxy;
    private static bool _hostPromptSinceRelease;

    // Whether the one-minute close warning has already been shown for the
    // current idle stretch, and when it was shown. Single console per process,
    // so one flag suffices. The grace is measured from _warnedAtTicks rather
    // than from the idle threshold: a console can first become eligible to reap
    // long after the threshold has passed (it was busy, or holding undrained
    // output, the whole time), and measuring from the threshold would then
    // close it on the very next poll — the user would see "closing in 60s"
    // and lose the window a second later.
    private static bool _warned;
    private static long _warnedAtTicks;

    /// <summary>
    /// Stamps "used just now" and refreshes this console's marker. Called for
    /// every deliberate, console-targeting request (execute_command,
    /// get_current_location, cancel) and once per user command via the polling
    /// engine's prompt hook. NOT called for get_status / consume_output — those
    /// are the proxy's discovery probes, which hit every sibling and would
    /// otherwise keep a standby console alive forever.
    /// </summary>
    public static void RecordActivity()
    {
        long ticks = NowTicks();
        string? path;
        lock (_lock)
        {
            _lastActivityTicks = ticks;
            path = _markerPath;
        }
        if (path != null) TryWriteMarker(path, ticks);
    }

    /// <summary>Seconds since the last recorded activity.</summary>
    public static double IdleSeconds
    {
        get
        {
            long ticks;
            lock (_lock) { ticks = _lastActivityTicks; }
            return (NowTicks() - ticks) / (double)TimeSpan.TicksPerSecond;
        }
    }

    // When EvaluateReap last saw text half-typed at the prompt. Someone was at
    // this window then, so the idle clock for closing it restarts there: the
    // console closes a full warn period after the text is gone, not at once
    // because the last command was long ago (seen 2026-11-19: Esc on "Get-" left
    // 3 min after the last command, and the console closed within ~10 s).
    // Local only, like the typed-text veto itself: the keeper election
    // (IsKeeper, the markers) keeps using _lastActivityTicks, or a console with
    // text once typed in it would count itself the newest and never close.
    private static long _typedTextLastSeenTicks;

    /// <summary>
    /// Seconds the console has gone unused for closing it: since the last
    /// recorded activity or the last time text was seen half-typed at its prompt,
    /// whichever is later.
    /// </summary>
    public static double ReapIdleSeconds
    {
        get
        {
            long ticks;
            lock (_lock) { ticks = Math.Max(_lastActivityTicks, _typedTextLastSeenTicks); }
            return (NowTicks() - ticks) / (double)TimeSpan.TicksPerSecond;
        }
    }

    /// <summary>True while a proxy session owns this console.</summary>
    public static bool IsOwned { get { lock (_lock) { return _proxyPid.HasValue; } } }

    /// <summary>True once the close warning has been shown (i.e. in the grace
    /// window); the engine uses this to arm keypress-cancel only then.</summary>
    public static bool IsReapPending { get { lock (_lock) { return _warned; } } }

    /// <summary>
    /// Marks this console as owned by a proxy session and starts publishing a
    /// marker. Called on the owned import path and on every claim/reclaim.
    /// </summary>
    public static void SetOwned(int proxyPid, string? agentId)
    {
        string? path = null;
        long ticks = NowTicks();
        lock (_lock)
        {
            _proxyPid = proxyPid;
            _agentId = agentId;
            _lastActivityTicks = ticks;
            _warned = false;
            _hostPromptSinceRelease = false;
            try
            {
                var dir = GroupDir(proxyPid, agentId);
                Directory.CreateDirectory(dir);
                _markerPath = Path.Combine(dir, _pid.ToString());
                path = _markerPath;
            }
            catch { _markerPath = null; }
        }
        if (path != null) TryWriteMarker(path, ticks);
        // Opportunistically sweep marker directories left by prior proxy
        // sessions whose process is gone, so LocalApplicationData doesn't
        // accumulate one dead group dir per proxy restart.
        PruneDeadGroups(proxyPid);
    }

    /// <summary>
    /// Records that a proxy started this console (the owned import path), as
    /// opposed to a user importing the module into a window of their own. A claim
    /// does not count: a claimed window is still the user's.
    /// </summary>
    public static void MarkLaunchedByProxy()
    {
        lock (_lock) { _launchedByProxy = true; }
    }

    /// <summary>
    /// The host rendered a prompt, which means a command the user entered has
    /// finished (AI commands and the engine's own notices render it flagged, and
    /// do not get here). Once the session is gone that makes the window the
    /// user's: it is not closed for being idle after that, since closing it would
    /// take their session state with it.
    /// </summary>
    public static void RecordHostPrompt()
    {
        lock (_lock)
        {
            if (!_proxyPid.HasValue) _hostPromptSinceRelease = true;
        }
    }

    /// <summary>
    /// True for a console left behind by its session: released, started by a
    /// proxy, and not used by the user since. Only this kind of unowned console
    /// closes when idle.
    /// </summary>
    public static bool IsAbandoned
    {
        get { lock (_lock) { return !_proxyPid.HasValue && _launchedByProxy && !_hostPromptSinceRelease; } }
    }

    // ── Human-presence sampling (close_console's guard) ──────────────────────
    // Only PowerShell can read the readline buffer; only C# is reachable from
    // the pipe thread. These fields are the hand-off between them: the polling
    // engine samples the buffer every ~2s and pushes the result here, and the
    // pipe thread serves it to the proxy without needing the runspace — which
    // matters because close_console's whole point is a console whose runspace
    // may be wedged.
    private static bool _typedTextPresent;
    private static long _typedTextSampledAtTicks;

    /// <summary>
    /// Records whether the user has unsubmitted text sitting at the prompt.
    /// Called from the polling engine's tick INDEPENDENTLY of whether auto-reap
    /// is enabled: close_console's human-presence guard needs this sample even
    /// when <c>POWERSHELL_MCP_STANDBY_REAP_MINUTES=0</c> switches reaping off.
    /// </summary>
    public static void SetTypedTextPresent(bool present)
    {
        lock (_lock)
        {
            _typedTextPresent = present;
            _typedTextSampledAtTicks = NowTicks();
        }
    }

    /// <summary>True when the most recent sample saw text half-typed at the prompt.</summary>
    public static bool TypedTextPresent { get { lock (_lock) { return _typedTextPresent; } } }

    /// <summary>
    /// Age of the typed-text sample, or <see cref="double.MaxValue"/> when the
    /// engine has never reported one. A consumer that cannot get a fresh sample
    /// must treat presence as UNKNOWN and fail open (proceed with the close) —
    /// close_console is the escape hatch for a wedged console and must never be
    /// blocked by a detection failure. Note this is the opposite default from
    /// <see cref="EvaluateReap"/>, which fails toward keeping a console alive.
    /// </summary>
    public static double TypedTextSampleAgeSeconds
    {
        get
        {
            lock (_lock)
            {
                if (_typedTextSampledAtTicks == 0) return double.MaxValue;
                return (NowTicks() - _typedTextSampledAtTicks) / (double)TimeSpan.TicksPerSecond;
            }
        }
    }

    /// <summary>
    /// Marks this console unowned (released after a disconnect, or never owned):
    /// deletes its marker and takes it out of the session's keeper election. The
    /// idle clock restarts here, so a console left behind closes a full idle
    /// period after the disconnect, not on the next tick because its session had
    /// not used it for a while.
    /// </summary>
    public static void SetUnowned()
    {
        string? path;
        lock (_lock)
        {
            path = _markerPath;
            _proxyPid = null;
            _agentId = null;
            _markerPath = null;
            _warned = false;
            _hostPromptSinceRelease = false;
            _lastActivityTicks = NowTicks();
        }
        TryDelete(path);
    }

    /// <summary>
    /// Decides whether this idle standby console should warn or close itself.
    /// Only an OWNED, idle, genuinely-standby console with nothing typed at its
    /// prompt and no job running that is NOT its group's most-recently-active
    /// member is ever reaped.
    /// Returns <see cref="ReapAction.Close"/> only after the warning has been
    /// shown and the grace has elapsed with no intervening activity.
    ///
    /// <para>Survivors are therefore the keeper PLUS any console the user has left
    /// text in — not exactly one. That is intentional: the keeper rule alone could
    /// not protect a console the human is mid-typing in without letting it steal
    /// keeper from the console the AI is actually using.</para>
    ///
    /// <para>A console owned by a sub-agent has no keeper: see the class remarks.
    /// Every other guard (busy, not standby, typed text, running jobs, idle below
    /// threshold, the warn-then-grace sequence) applies to it unchanged. The same
    /// goes for a console its session left behind (<see cref="IsAbandoned"/>):
    /// with the session gone, no keeper is left to elect.</para>
    /// </summary>
    /// <param name="warnSeconds">Idle seconds before warning (0 disables reaping).</param>
    /// <param name="graceSeconds">Seconds after the warning before closing.</param>
    /// <param name="runspaceAvailable"><c>ExecutionState.IsRunspaceAvailable</c> — false while a user command runs.</param>
    /// <param name="statusStandby">True when <c>ExecutionState.Status == "standby"</c> (not busy, no undrained output).</param>
    /// <param name="typedTextPresent">
    /// True when the user has text sitting at the prompt, unsubmitted. This is a
    /// LOCAL veto only: it keeps this console alive without touching the marker,
    /// so a half-typed line can no longer win the keeper election and reap every
    /// sibling — including the console the AI is actively working in. Contrast
    /// with <see cref="RecordActivity"/>, which both resets idle AND re-stamps
    /// the marker; the buffer check deliberately wants the former, not the latter.
    /// </param>
    /// <param name="jobsRunning">
    /// True while the console has unfinished PowerShell jobs (<c>Start-Job</c>,
    /// <c>&amp;</c>). A job runs in a child process that dies with this console,
    /// so the console is not idle while one is running, whatever its prompt
    /// says. Also a LOCAL veto: the AI's attention is elsewhere, so this console
    /// must not become the keeper and reap the one the AI is actually using.
    /// Without this guard a standby console whose only work was a 20-minute
    /// Start-Job closed itself after 10 minutes and took the job with it.
    /// </param>
    public static ReapAction EvaluateReap(int warnSeconds, int graceSeconds, bool runspaceAvailable, bool statusStandby, bool typedTextPresent = false, bool jobsRunning = false)
    {
        if (warnSeconds <= 0) { lock (_lock) { _warned = false; } return ReapAction.None; }

        bool owned;
        lock (_lock) { owned = _markerPath != null; }

        // Only reap an owned or abandoned console that is idle AND truly standby:
        // a running user command (runspace unavailable), a busy AI pipeline,
        // awaiting input, undrained completed output, text half-typed at the
        // prompt, or a background job still running all keep it alive.
        if ((!owned && !IsAbandoned) || !runspaceAvailable || !statusStandby || typedTextPresent || jobsRunning)
        {
            lock (_lock)
            {
                _warned = false;
                if (typedTextPresent) _typedTextLastSeenTicks = NowTicks();
            }
            return ReapAction.None;
        }

        // An abandoned console closes warnSeconds after the disconnect, as its
        // disconnect notice says, so its warning comes one grace period earlier.
        // An owned console warns at warnSeconds and closes one grace period later.
        // (A grace longer than warnSeconds warns at once and closes after the grace.)
        int warnAfter = owned ? warnSeconds : Math.Max(0, warnSeconds - graceSeconds);
        if (ReapIdleSeconds < warnAfter)
        {
            lock (_lock) { _warned = false; }
            return ReapAction.None;
        }

        // Idle past the threshold. For the main agent, the most-recently-active
        // console (or the only one, or any console when the marker dir can't be
        // read) is the keeper and never reaps. A sub-agent's console is exempt
        // from nothing: its group would otherwise keep one window alive per
        // sub-agent, long after the sub-agent itself is gone. A conversation's
        // keeper is kept while the conversation is among the proxy's most recently
        // used. An abandoned console is not in any group, and its session is gone
        // as well.
        if (owned && !IsSubAgentOwned() && IsKeeper() &&
            (!IsConversationOwned() || IsRecentConversation()))
        {
            lock (_lock) { _warned = false; }
            return ReapAction.None;
        }

        long warnedAt;
        lock (_lock)
        {
            if (!_warned)
            {
                _warned = true;
                _warnedAtTicks = NowTicks();
                return ReapAction.Warn;
            }
            warnedAt = _warnedAtTicks;
        }

        // Grace runs from the warning, not from the idle threshold, so the user
        // always gets the full window they were promised.
        if ((NowTicks() - warnedAt) / (double)TimeSpan.TicksPerSecond >= graceSeconds)
            return ReapAction.Close;

        return ReapAction.None; // warned, still within grace
    }

    /// <summary>
    /// True when the owning agent is a sub-agent rather than the session's main
    /// agent or a conversation. The proxy names the main agent "default" (a null /
    /// empty id is normalized to it on the pipe name and in <see cref="GroupDir"/>),
    /// a conversation "cv-...", and every sub-agent a distinct id of its own.
    /// </summary>
    private static bool IsSubAgentOwned()
    {
        string? agentId;
        lock (_lock) { agentId = _agentId; }
        return !string.IsNullOrEmpty(agentId) && !string.Equals(agentId, "default", StringComparison.Ordinal) &&
               !agentId.StartsWith(ConversationIdPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Prefix of the agent IDs the proxy allocates under --require-agent-id, one
    /// per conversation. Mirrored in the proxy's
    /// <c>ConsoleSessionManager.ConversationIdPrefix</c> — keep in sync.
    /// </summary>
    internal const string ConversationIdPrefix = "cv-";

    /// <summary>
    /// How many of a proxy's conversations keep their last console open when
    /// idle: the ones used most recently. Bounds the windows left open by
    /// conversations nobody returns to.
    /// </summary>
    internal const int KeptConversations = 3;

    private static bool IsConversationOwned()
    {
        string? agentId;
        lock (_lock) { agentId = _agentId; }
        return agentId != null && agentId.StartsWith(ConversationIdPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// True when this console's conversation is among the
    /// <see cref="KeptConversations"/> most recently used conversations of its
    /// proxy. Called on the group's keeper, whose own marker is its group's
    /// newest, so each other conversation counts by its newest live marker.
    /// Fails toward keeping the console, like <see cref="IsKeeper"/>.
    /// </summary>
    private static bool IsRecentConversation()
    {
        int proxyPid; string? agentId; long myTicks;
        lock (_lock)
        {
            if (_markerPath == null || _proxyPid == null) return true;
            proxyPid = _proxyPid.Value;
            agentId = _agentId;
            myTicks = _lastActivityTicks;
        }

        try
        {
            var myDir = GroupDir(proxyPid, agentId);
            int newer = 0;
            foreach (var dir in Directory.EnumerateDirectories(LiveRoot(), $"{proxyPid}.{ConversationIdPrefix}*"))
            {
                if (string.Equals(dir, myDir, StringComparison.OrdinalIgnoreCase)) continue;

                long newest = 0;
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (!int.TryParse(Path.GetFileName(file), out var pid) || !IsProcessAlive(pid)) continue;
                    try
                    {
                        if (long.TryParse(File.ReadAllText(file).Trim(), out var ticks) && ticks > newest) newest = ticks;
                    }
                    catch { }
                }

                // Ties go by directory name, so every conversation agrees.
                if (newest > myTicks ||
                    (newest == myTicks && newest != 0 && string.CompareOrdinal(Path.GetFileName(dir), Path.GetFileName(myDir)) > 0))
                {
                    newer++;
                }
            }
            return newer < KeptConversations;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Deletes this console's own marker — called just before self-close.</summary>
    public static void DeleteOwnMarker()
    {
        string? path;
        lock (_lock) { path = _markerPath; }
        TryDelete(path);
    }

    /// <summary>
    /// Suffix of the note a console leaves behind when it closes itself, next
    /// to where its marker was: <c>&lt;pid&gt;.closed</c>, content = the reason.
    /// The proxy (which cannot see the window's farewell line) picks the note up
    /// on its next tool call, reports "console #N was closed: &lt;reason&gt;" to
    /// the AI and deletes it. A marker sweep ignores these files (their name is
    /// not a bare PID); a dead proxy's group dir is pruned with them inside.
    /// Mirrored in the proxy's <c>ClosedConsoleNotices</c> — keep in sync.
    /// </summary>
    public const string ClosedNoteSuffix = ".closed";

    /// <summary>
    /// Commits a self-close: leaves the closed note for the proxy, then deletes
    /// this console's marker. Called once, right before <c>[Environment]::Exit</c>.
    /// Best-effort like everything here — the console exits either way.
    /// </summary>
    public static void RecordSelfClose(string reason)
    {
        string? path;
        lock (_lock) { path = _markerPath; }
        if (path == null) return;
        try { File.WriteAllText(path + ClosedNoteSuffix, reason); } catch { }
        TryDelete(path);
    }

    /// <summary>
    /// True if this console should survive: it has the most recent activity of
    /// its group, it is the only member, or the group directory can't be read
    /// (fail-safe — never reap on an I/O error). False only when a peer marker
    /// is strictly newer, i.e. we are a stale standby safe to reap.
    /// </summary>
    private static bool IsKeeper()
    {
        int proxyPid; string? agentId; long myTicks; string? myPath;
        lock (_lock)
        {
            if (_markerPath == null) return true; // unowned -> never reaped
            proxyPid = _proxyPid!.Value;
            agentId = _agentId;
            myTicks = _lastActivityTicks;
            myPath = _markerPath;
        }

        try
        {
            var dir = GroupDir(proxyPid, agentId);
            long bestTicks = myTicks;
            int bestPid = _pid;

            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (string.Equals(file, myPath, StringComparison.OrdinalIgnoreCase)) continue;

                var name = Path.GetFileName(file);
                if (!int.TryParse(name, out var otherPid)) continue;

                // Sweep markers left by processes that are gone (hard-killed, or
                // closed via close_console) so a dead peer never blocks reaping
                // or clutters the group directory.
                if (!IsProcessAlive(otherPid)) { TryDelete(file); continue; }

                long otherTicks;
                try
                {
                    if (!long.TryParse(File.ReadAllText(file).Trim(), out otherTicks)) continue;
                }
                catch { continue; }

                // Newest wins; deterministic tie-break on PID so every process
                // in the group elects the same keeper.
                if (otherTicks > bestTicks || (otherTicks == bestTicks && otherPid > bestPid))
                {
                    bestTicks = otherTicks;
                    bestPid = otherPid;
                }
            }

            return bestPid == _pid;
        }
        catch
        {
            return true; // fail-safe: unreadable group dir -> keep this console
        }
    }

    /// <summary>
    /// Per-user root holding all sessions' marker directories. Uses
    /// LocalApplicationData (%LOCALAPPDATA% on Windows, $XDG_DATA_HOME /
    /// ~/.local/share on Unix) — writable without admin on every platform,
    /// deliberately NOT the system temp dir or the current directory. Falls
    /// back to temp only if the per-user path is unavailable.
    /// </summary>
    // Test seam: an isolated marker root. Tests point this at a private temp dir
    // so concurrent test processes never share — and so PruneDeadGroups (which
    // deletes any group whose proxy PID is dead) can't reap a peer test's markers,
    // whose synthetic proxy PIDs always look dead. Null in production.
    internal static string? LiveRootForTests;

    private static string LiveRoot()
    {
        if (LiveRootForTests != null) return LiveRootForTests;

        string root;
        try { root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
        catch { root = ""; }
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        return Path.Combine(root, "PowerShell.MCP", "live");
    }

    private static string GroupDir(int proxyPid, string? agentId)
    {
        var agent = string.IsNullOrEmpty(agentId) ? "default" : Sanitize(agentId);
        return Path.Combine(LiveRoot(), $"{proxyPid}.{agent}");
    }

    /// <summary>
    /// Deletes marker directories whose owning proxy process is gone. Skips the
    /// current proxy and any still-alive one. Best-effort; never throws.
    /// </summary>
    private static void PruneDeadGroups(int currentProxyPid)
    {
        try
        {
            var root = LiveRoot();
            if (!Directory.Exists(root)) return;

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                var dot = name.IndexOf('.');
                var pidPart = dot >= 0 ? name.Substring(0, dot) : name;
                if (!int.TryParse(pidPart, out var groupProxyPid)) continue;
                if (groupProxyPid == currentProxyPid) continue;
                if (IsProcessAlive(groupProxyPid)) continue;
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch { }
    }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            s = s.Replace(c, '_');
        return s;
    }

    private static void TryWriteMarker(string path, long ticks)
    {
        try { File.WriteAllText(path, ticks.ToString()); } catch { }
    }

    private static void TryDelete(string? path)
    {
        if (path == null) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static bool IsProcessAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    /// <summary>Test-only: the on-disk marker directory for a session, so a test
    /// can plant sibling markers or clean up after itself.</summary>
    internal static string GroupDirForTests(int proxyPid, string? agentId) => GroupDir(proxyPid, agentId);

    /// <summary>Test-only: restore pristine static state and the real clock so
    /// one test's ownership / warn flag / fake time can't leak into the next.</summary>
    internal static void ResetForTests()
    {
        lock (_lock)
        {
            _proxyPid = null;
            _agentId = null;
            _markerPath = null;
            _warned = false;
            _warnedAtTicks = 0;
            _typedTextPresent = false;
            _typedTextSampledAtTicks = 0;
            _typedTextLastSeenTicks = 0;
            _launchedByProxy = false;
            _hostPromptSinceRelease = false;
        }
        UtcNow = () => DateTime.UtcNow;
        lock (_lock) { _lastActivityTicks = NowTicks(); }
    }
}
