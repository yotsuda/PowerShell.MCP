using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;
using PowerShell.MCP.Services;

namespace PowerShell.MCP.Tests;

/// <summary>
/// Tests for the idle-standby auto-reap decision logic (#53). ConsoleLiveness is
/// a process-global static with a real clock and real marker files, so these
/// tests: (a) run serially — the [Collection] plus the fact that they all touch
/// the same statics; (b) drive time through the injected <c>UtcNow</c> seam so
/// warn/grace elapse instantly and deterministically; (c) reset state and delete
/// the on-disk group dir in Dispose. The whole feature is deliberately biased
/// toward NOT reaping (any doubt keeps the console), so most tests assert that a
/// guard returns <see cref="ReapAction.None"/>.
/// </summary>
[Collection("ConsoleLiveness serial")]
public class ConsoleLivenessTests : IDisposable
{
    // Real values, so the tests exercise the same thresholds as production; the
    // clock seam lets us cross them without waiting.
    private const int Warn = 600;
    private const int Grace = 60;

    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly int _ownPid = Process.GetCurrentProcess().Id;
    private readonly string _liveRoot =
        Path.Combine(Path.GetTempPath(), "PowerShell.MCP.Tests", Guid.NewGuid().ToString("N"));
    private string? _groupDir;
    private Process? _sleeper;

    public ConsoleLivenessTests()
    {
        ConsoleLiveness.ResetForTests();
        ConsoleLiveness.UtcNow = () => _now;
        // Isolate marker files in a private root: the shared LocalApplicationData
        // root is scanned and pruned by every SetOwned (ours and any concurrent
        // test process's), which would delete our planted markers mid-test.
        ConsoleLiveness.LiveRootForTests = _liveRoot;
    }

    public void Dispose()
    {
        ConsoleLiveness.SetUnowned();
        ConsoleLiveness.ResetForTests(); // restores the real clock
        ConsoleLiveness.LiveRootForTests = null;
        if (_sleeper != null) { try { if (!_sleeper.HasExited) _sleeper.Kill(); _sleeper.Dispose(); } catch { } }
        try { Directory.Delete(_liveRoot, recursive: true); } catch { }
    }

    private void Advance(double seconds) => _now = _now.AddSeconds(seconds);

    // Claims this console under a throwaway session and records the on-disk group
    // dir for sibling-planting and cleanup. A large random proxyPid guarantees we
    // never share a group dir with a real PowerShell.MCP console on this machine.
    // The main agent is "default" — the id the proxy gives the session's own
    // consoles — so these tests exercise the keeper election; OwnAsSubAgent below
    // covers the sub-agent path, which has no keeper.
    private int _proxyPid;

    private void Own(string agentId = "default")
    {
        _proxyPid = 1_000_000_000 + Math.Abs(Guid.NewGuid().GetHashCode() % 100_000_000);
        ConsoleLiveness.SetOwned(_proxyPid, agentId);
        _groupDir = ConsoleLiveness.GroupDirForTests(_proxyPid, agentId);
    }

    // Same shape as the ids ConsoleSessionManager.AllocateSubAgentId hands out.
    private void OwnAsSubAgent() => Own("sa-" + Guid.NewGuid().ToString("N")[..8]);

    // The ids it hands out under --require-agent-id, one per conversation.
    private static string ConversationId() => ConsoleLiveness.ConversationIdPrefix + Guid.NewGuid().ToString("N")[..8];

    // Plants another conversation of the given proxy whose console is live and was
    // used at the given time.
    private void PlantConversation(int proxyPid, long ticks)
    {
        _sleeper ??= StartSleeper();
        var dir = ConsoleLiveness.GroupDirForTests(proxyPid, ConversationId());
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, _sleeper.Id.ToString()), ticks.ToString());
    }

    // Plants a sibling marker that is strictly newer than our last activity and
    // owned by a genuinely-live process, so IsKeeper elects the sibling and this
    // console becomes reapable. We spawn our own sleeper for the live PID rather
    // than borrowing an arbitrary one, so the sibling can't vanish mid-test.
    private void MakeReapableByNewerSibling() => PlantLiveSibling(_now.Ticks + TimeSpan.TicksPerSecond);

    // Plants a sibling marker that is strictly OLDER than our last activity, so
    // under the keeper rule this console would win the election and survive.
    private void PlantOlderSibling() => PlantLiveSibling(_now.Ticks - TimeSpan.TicksPerSecond);

    private void PlantLiveSibling(long ticks)
    {
        Assert.NotNull(_groupDir);
        _sleeper = StartSleeper();
        File.WriteAllText(Path.Combine(_groupDir!, _sleeper.Id.ToString()), ticks.ToString());
    }

    private static Process StartSleeper()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1")
            : new ProcessStartInfo("sleep", "60");
        psi.CreateNoWindow = true;
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        return Process.Start(psi)!;
    }

    // ── Guards: none of these may ever reap ──────────────────────────────────

    [Fact]
    public void Reap_Disabled_WhenWarnSecondsNonPositive()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(0, Grace, runspaceAvailable: true, statusStandby: true));
    }

    [Fact]
    public void Reap_None_WhenNotOwned()
    {
        // No Own() call: a window the user opened and no AI ever used never reaps.
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: true, statusStandby: true));
    }

    // ── A console its session left behind ────────────────────────────────────

    // The owned import path, then the proxy exits.
    private void LaunchAndAbandon()
    {
        ConsoleLiveness.MarkLaunchedByProxy();
        Own();
        ConsoleLiveness.SetUnowned();
    }

    [Fact]
    public void Abandoned_WarnsThenCloses()
    {
        // The only console of a session is its keeper while the session lives;
        // once the proxy is gone nothing else would ever close it.
        LaunchAndAbandon();
        Assert.True(ConsoleLiveness.IsAbandoned);

        // Closes at Warn after the disconnect, as the notice says: the warning
        // comes one grace period before that, not at Warn.
        Advance(Warn - Grace - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(1);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(Grace - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(1);
        Assert.Equal(ReapAction.Close, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Abandoned_GraceLongerThanThreshold_StillWarnsBeforeClosing()
    {
        LaunchAndAbandon();
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(60, 120, true, true));
        Advance(119);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(60, 120, true, true));
        Advance(1);
        Assert.Equal(ReapAction.Close, ConsoleLiveness.EvaluateReap(60, 120, true, true));
    }

    [Fact]
    public void Abandoned_IdleClockStartsAtTheDisconnect()
    {
        // Idle for hours under its session: the disconnect still gets a full period.
        ConsoleLiveness.MarkLaunchedByProxy();
        Own();
        Advance(Warn * 10);
        ConsoleLiveness.SetUnowned();

        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(Warn - Grace);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Released_WindowTheUserOpened_NeverCloses()
    {
        // Own() without MarkLaunchedByProxy is a claim: the window is the user's.
        Own();
        ConsoleLiveness.SetUnowned();
        Assert.False(ConsoleLiveness.IsAbandoned);

        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Abandoned_UserRanACommand_NeverCloses()
    {
        LaunchAndAbandon();
        Advance(Warn + 1);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        ConsoleLiveness.RecordHostPrompt();
        Assert.False(ConsoleLiveness.IsAbandoned);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.False(ConsoleLiveness.IsReapPending, "the pending close is withdrawn");

        Advance(Warn * 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Abandoned_HostPromptBeforeTheDisconnect_DoesNotCount()
    {
        // Every console renders a first prompt at startup, under its session.
        ConsoleLiveness.MarkLaunchedByProxy();
        Own();
        ConsoleLiveness.RecordHostPrompt();
        ConsoleLiveness.SetUnowned();
        Assert.True(ConsoleLiveness.IsAbandoned);
    }

    [Fact]
    public void Abandoned_ClaimedByANewSession_FollowsOwnedRulesAgain()
    {
        LaunchAndAbandon();
        Advance(Warn + 1);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        Own();
        Assert.False(ConsoleLiveness.IsAbandoned);
        Assert.False(ConsoleLiveness.IsReapPending);
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true)); // keeper

        // ...and that session leaving abandons it again.
        ConsoleLiveness.SetUnowned();
        Assert.True(ConsoleLiveness.IsAbandoned);
    }

    [Fact]
    public void Abandoned_GuardsStillApply()
    {
        LaunchAndAbandon();
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(0, Grace, true, true));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: false, statusStandby: true));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: true, statusStandby: false));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: true));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, jobsRunning: true));
    }

    [Fact]
    public void Abandoned_CloseLeavesNoNote()
    {
        // No proxy is left to read it, and no group dir to put it in.
        LaunchAndAbandon();
        ConsoleLiveness.RecordSelfClose("whatever");
        Assert.False(File.Exists(Path.Combine(_groupDir!, _ownPid + ConsoleLiveness.ClosedNoteSuffix)));
    }

    [Fact]
    public void Reap_None_WhenRunspaceBusy()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: false, statusStandby: true));
    }

    [Fact]
    public void Reap_None_WhenNotStandby()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: true, statusStandby: false));
    }

    [Fact]
    public void Reap_None_WhenIdleBelowThreshold()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: true, statusStandby: true));
    }

    [Fact]
    public void Reap_None_LoneConsoleIsAlwaysKeeper()
    {
        // The single-survivor guarantee: with no siblings, an idle standby console
        // is its own keeper and must never reap itself.
        Own();
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: true, statusStandby: true));
    }

    [Fact]
    public void Reap_None_WhenTypedTextPresent()
    {
        // A console the user is mid-typing in stays open even though it is idle,
        // standby, and out-ranked by a newer sibling.
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: true));
    }

    [Fact]
    public void Reap_TypedTextVetoesWithoutCountingAsActivity()
    {
        // Regression for the keeper-theft bug: the buffer check used to call
        // RecordActivity, which ALSO re-stamped the marker on every ~2s tick. A
        // console left with a half-typed line therefore became the permanent
        // keeper and reaped every sibling — including the console the AI was
        // actively working in. The veto must keep THIS console alive without
        // making it look recently used.
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5);

        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: true));
        Assert.True(ConsoleLiveness.IdleSeconds >= Warn,
            "typed text must not reset the idle clock — that is what would steal the keeper election");
        // Only the closing clock restarts at the text (ReapIdleSeconds); the
        // election's (IdleSeconds, the marker) does not, as asserted above.
        Assert.True(ConsoleLiveness.ReapIdleSeconds < 1);
    }

    [Fact]
    public void Reap_ResumesOnceTypedTextIsCleared_AFullWarnPeriodLater()
    {
        // The veto is a live condition, not a latch: clearing the line (Esc,
        // Ctrl+C, backspace) makes the console reapable again. But someone was
        // at the window until then, so the idle clock for closing restarts at
        // the text last seen: it warns a full warn period later, not on the next
        // tick (seen 2026-11-19: it closed ~10 s after Esc, 3 min after the last
        // command, where the test procedure expects about warn + grace).
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5);

        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: true));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: false));
        Assert.True(ConsoleLiveness.ReapIdleSeconds < 1);

        Advance(Warn - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(2);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(Grace);
        Assert.Equal(ReapAction.Close, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        // The close note's minutes come from the same clock: the text, not the last command.
        Assert.True(ConsoleLiveness.ReapIdleSeconds < ConsoleLiveness.IdleSeconds);
    }

    [Fact]
    public void Reap_TypedTextDuringGraceCancelsClose()
    {
        // The warning's own promise — "just start typing to keep it open".
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5);

        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.True(ConsoleLiveness.IsReapPending);

        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: true));
        Assert.False(ConsoleLiveness.IsReapPending);

        // Still held open well past what would have been the close deadline.
        Advance(Grace + 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: true));
    }

    // ── The warn → grace → close state machine ───────────────────────────────

    [Fact]
    public void Reap_FirstEligibleTickWarns_ThenClosesAfterGrace()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5); // idle past threshold

        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.True(ConsoleLiveness.IsReapPending);

        Advance(Grace - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true)); // still in grace

        Advance(2); // now past the grace window
        Assert.Equal(ReapAction.Close, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_GraceRunsFromWarning_NotFromThreshold()
    {
        // Regression for the bug fixed in EvaluateReap: a console that only becomes
        // eligible LONG after the idle threshold (it was busy / holding output the
        // whole time) must still get the FULL grace after its warning — not close
        // on the very next tick because idle already exceeds warn+grace.
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + Grace + 10_000); // eligible only now, idle already >> warn+grace

        // First eligible evaluation warns; it must NOT jump straight to Close.
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        // Immediately after the warning, no time has passed since it — still in grace.
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        // Only a further `grace` from the WARNING closes it.
        Advance(Grace + 1);
        Assert.Equal(ReapAction.Close, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_ActivityDuringGraceCancelsClose()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5);

        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.True(ConsoleLiveness.IsReapPending);

        // Use the console mid-grace: idle resets, so the next evaluation returns
        // to None and the pending close is cancelled. (Recording activity also
        // makes this the most-recently-active console — the keeper — which is the
        // correct reason a just-used console stops being a reap candidate.)
        ConsoleLiveness.RecordActivity();
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.False(ConsoleLiveness.IsReapPending);
    }

    [Fact]
    public void Reap_LeavingStandbyDuringGraceResetsWarning()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        // A command starts during grace (runspace busy): the warning is cleared,
        // so when the console goes idle again it gets a fresh full warning first.
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: false, statusStandby: true));
        Assert.False(ConsoleLiveness.IsReapPending);

        Advance(Grace + 100); // even well past the old grace...
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true)); // ...it warns, not closes
    }

    // ── Sub-agent consoles: no keeper ────────────────────────────────────────

    [Fact]
    public void Reap_SubAgent_LoneConsoleIsNotKeeper()
    {
        // Regression: a sub-agent's console sits alone in its own per-agent
        // group, so under the keeper rule it was always its own keeper and never
        // closed — one leaked window per sub-agent, forever. It must warn and
        // then close like any stale standby console.
        OwnAsSubAgent();
        Advance(Warn + 5);

        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.True(ConsoleLiveness.IsReapPending);

        Advance(Grace - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true)); // still in grace

        Advance(2);
        Assert.Equal(ReapAction.Close, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_SubAgent_MostRecentlyActiveConsoleStillReaps()
    {
        // Even when this console WOULD win a keeper election (its only sibling is
        // older), a sub-agent's console gets no exemption.
        OwnAsSubAgent();
        PlantOlderSibling();
        Advance(Warn + 5);

        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_SubAgent_OtherGuardsStillApply()
    {
        // Dropping the keeper exemption must not weaken any other guard: a
        // sub-agent console that is busy, not yet idle, or being typed in stays.
        OwnAsSubAgent();

        Advance(Warn - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        Advance(Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: false, statusStandby: true));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, runspaceAvailable: true, statusStandby: false));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, typedTextPresent: true));
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(0, Grace, true, true));
    }

    [Fact]
    public void Reap_SubAgent_ActivityDuringGraceCancelsClose()
    {
        // A sub-agent that comes back mid-grace keeps its console.
        OwnAsSubAgent();
        Advance(Warn + 5);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        ConsoleLiveness.RecordActivity();
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.False(ConsoleLiveness.IsReapPending);

        // And the idle clock restarted: it takes a full threshold to warn again.
        Advance(Warn - 1);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(2);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    // ── A conversation's consoles (--require-agent-id) ───────────────────────

    [Fact]
    public void Reap_Conversation_LoneConsoleIsKept()
    {
        // The user comes back to a conversation: unlike a sub-agent's, its last
        // console stays, with its variables and location.
        Own(ConversationId());
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_Conversation_StaleSiblingStillReaps()
    {
        // Only its most recently used console is kept, as for the main agent.
        Own(ConversationId());
        MakeReapableByNewerSibling();
        Advance(Warn + 5);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_Conversation_KeptWhileAmongTheMostRecent()
    {
        Own(ConversationId());
        for (int i = 0; i < ConsoleLiveness.KeptConversations - 1; i++)
            PlantConversation(_proxyPid, _now.Ticks + TimeSpan.TicksPerSecond);
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_Conversation_OlderThanTheKeptOnesCloses()
    {
        // Nothing says when a conversation is over: once enough others have been
        // used since, its console closes when idle, as a sub-agent's does.
        Own(ConversationId());
        for (int i = 0; i < ConsoleLiveness.KeptConversations; i++)
            PlantConversation(_proxyPid, _now.Ticks + TimeSpan.TicksPerSecond);
        Advance(Warn + 5);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Advance(Grace + 1);
        Assert.Equal(ReapAction.Close, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_Conversation_OlderConversationsAndOtherProxiesDoNotCount()
    {
        Own(ConversationId());
        for (int i = 0; i < ConsoleLiveness.KeptConversations; i++)
        {
            PlantConversation(_proxyPid, _now.Ticks - TimeSpan.TicksPerSecond);     // used before this one
            PlantConversation(_proxyPid + 1, _now.Ticks + TimeSpan.TicksPerSecond); // another Claude Desktop
        }
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    [Fact]
    public void Reap_MainAgent_LoneConsoleIsKeeper_WhetherIdIsDefaultOrUnset()
    {
        // The proxy passes "default" for the main agent; a console that was
        // claimed with no id at all must be treated the same, not as a sub-agent.
        Own("default");
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        ConsoleLiveness.SetUnowned();
        int proxyPid = 1_000_000_000 + Math.Abs(Guid.NewGuid().GetHashCode() % 100_000_000);
        ConsoleLiveness.SetOwned(proxyPid, null);
        _groupDir = ConsoleLiveness.GroupDirForTests(proxyPid, null);
        Advance(Warn + Grace + 100);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
    }

    // ── Marker file lifecycle ────────────────────────────────────────────────

    [Fact]
    public void Owning_WritesMarker_Unowning_DeletesIt()
    {
        Own();
        var marker = Path.Combine(_groupDir!, _ownPid.ToString());
        Assert.True(File.Exists(marker));
        Assert.Equal(_now.Ticks, long.Parse(File.ReadAllText(marker)));

        ConsoleLiveness.SetUnowned();
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void RecordActivity_RefreshesMarkerTimestamp()
    {
        Own();
        var marker = Path.Combine(_groupDir!, _ownPid.ToString());
        long first = long.Parse(File.ReadAllText(marker));

        Advance(123);
        ConsoleLiveness.RecordActivity();

        long second = long.Parse(File.ReadAllText(marker));
        Assert.True(second > first);
        Assert.Equal(_now.Ticks, second);
    }

    [Fact]
    public void IdleSeconds_TracksTheInjectedClock()
    {
        Own();
        ConsoleLiveness.RecordActivity();
        Assert.True(ConsoleLiveness.IdleSeconds < 1);

        Advance(300);
        Assert.Equal(300, ConsoleLiveness.IdleSeconds, precision: 1);
    }

    // ── Running jobs ─────────────────────────────────────────────────────────

    [Fact]
    public void Reap_None_WhileJobsRunning()
    {
        // The 2026-10-23 incident: a standby console whose only work was a
        // 20-minute Start-Job read as idle from the moment the Start-Job line
        // returned, and closed itself — job and all — 11 minutes later. A
        // console with an unfinished job is not idle.
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + Grace + 100);

        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, jobsRunning: true));
        Assert.False(ConsoleLiveness.IsReapPending);
    }

    [Fact]
    public void Reap_JobsVetoWithoutCountingAsActivity_AndResumeWhenJobsFinish()
    {
        // Same shape as the typed-text veto: local only. The job must not make
        // this console look recently used (it would steal keeper from the console
        // the AI is working in), and once the job is gone the reap resumes.
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5);

        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, jobsRunning: true));
        Assert.True(ConsoleLiveness.IdleSeconds >= Warn, "a running job must not reset the idle clock");
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, jobsRunning: false));
    }

    [Fact]
    public void Reap_JobStartedDuringGraceCancelsClose()
    {
        Own();
        MakeReapableByNewerSibling();
        Advance(Warn + 5);
        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));

        Advance(Grace + 5);
        Assert.Equal(ReapAction.None, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true, jobsRunning: true));
        Assert.False(ConsoleLiveness.IsReapPending, "the warning is withdrawn; a later reap warns afresh");
    }

    // ── Self-close note ──────────────────────────────────────────────────────

    [Fact]
    public void RecordSelfClose_LeavesNoteForProxyAndDeletesMarker()
    {
        Own();
        var marker = Path.Combine(_groupDir!, _ownPid.ToString());
        Assert.True(File.Exists(marker));

        ConsoleLiveness.RecordSelfClose("closed itself after 10 min without use");

        Assert.False(File.Exists(marker), "the marker must go so no sibling counts a closed console");
        var note = marker + ConsoleLiveness.ClosedNoteSuffix;
        Assert.True(File.Exists(note));
        Assert.Equal("closed itself after 10 min without use", File.ReadAllText(note));
    }

    [Fact]
    public void RecordSelfClose_NoOpWhenUnowned()
    {
        // An unowned console has no group dir to write into and nothing to say
        // to any proxy. Must not throw.
        ConsoleLiveness.RecordSelfClose("whatever");
    }

    [Fact]
    public void KeeperElection_IgnoresClosedNotes_AndLeavesThemForTheProxy()
    {
        // A note sits in the same directory as the markers. The sweep that
        // removes dead peers' markers must neither count it as a peer nor delete
        // it — the proxy, not a sibling console, consumes notes.
        Own();
        MakeReapableByNewerSibling();
        var note = Path.Combine(_groupDir!, "424242" + ConsoleLiveness.ClosedNoteSuffix);
        File.WriteAllText(note, "closed itself after 10 min without use");
        Advance(Warn + 5);

        Assert.Equal(ReapAction.Warn, ConsoleLiveness.EvaluateReap(Warn, Grace, true, true));
        Assert.True(File.Exists(note));
    }
}
