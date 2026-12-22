# MCPPollingEngine.ps1

# ===== Main Timer Setup =====

if (-not (Test-Path Variable:global:McpTimer)) {
    $global:McpTimer = New-Object System.Timers.Timer 100
    $global:McpTimer.AutoReset = $false

    # Hand C# the home runspace and the poll timer (captured here on the home
    # thread, where DefaultRunspace is the module's runspace). The cancel tool,
    # which runs on a pipe-server background thread, uses these to stop a
    # running PowerShell command and to re-arm the engine through the stop.
    try { [PowerShell.MCP.Services.ConsoleControl]::RegisterEngine([System.Management.Automation.Runspaces.Runspace]::DefaultRunspace, $global:McpTimer) } catch {}

    # Linux/macOS: PSReadLine's key thread must not hold the stdin lock while it
    # waits, or its idle loop -- which runs this engine -- stops at the first
    # cursor query until a key is pressed (see ReadKeyPolling). Here, on the home
    # thread inside a command, no key is being read, so the next one uses it.
    try { [void][PowerShell.MCP.Services.ReadKeyPolling]::Install() } catch {}

    # Trim PSReadLine history file if it exceeds 1MB to prevent input lag
    if ($IsWindows) {
        try {
            $histPath = (Get-PSReadLineOption).HistorySavePath
            if ($histPath -and (Test-Path $histPath) -and (Get-Item $histPath).Length -gt 1MB) {
                $lines = Get-Content $histPath -Tail 4096
                [System.IO.File]::WriteAllLines($histPath, $lines)
            }
        } catch {}
    }

    # Enable ANSI colors for common development CLI tools
    # These environment variables force color output even when stdout is not a TTY

    # Git: Preserve existing GIT_CONFIG_PARAMETERS and append color.ui=always
    # Only add color.ui=always if not already configured
    $existingGitConfig = $env:GIT_CONFIG_PARAMETERS
    if ($existingGitConfig -and $existingGitConfig -match "'color\.ui\s*=") {
        # User already has color.ui configured, respect their setting
    } elseif ($existingGitConfig) {
        # Append color.ui=always to existing config
        $env:GIT_CONFIG_PARAMETERS = "$existingGitConfig 'color.ui=always'"
    } else {
        # No existing config, set color.ui=always
        $env:GIT_CONFIG_PARAMETERS = "'color.ui=always'"
    }

    # yarn, and other Node.js tools
    if (-not $env:FORCE_COLOR) {
        $env:FORCE_COLOR = '1'
    }
    # Modern terminals supporting 24-bit color (truecolor)
    if (-not $env:COLORTERM) {
        $env:COLORTERM = 'truecolor'
    }
    # npm uses NPM_CONFIG_* environment variables for configuration
    if (-not $env:NPM_CONFIG_COLOR) {
        $env:NPM_CONFIG_COLOR = 'always'
    }
    # Rust cargo
    if (-not $env:CARGO_TERM_COLOR) {
        $env:CARGO_TERM_COLOR = 'always'
    }
    # pytest and other Python tools
    if (-not $env:PY_COLORS) {
        $env:PY_COLORS = '1'
    }
    # .NET tools using System.Console
    if (-not $env:DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION) {
        $env:DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION = '1'
    }

    # ===== Standby-console idle auto-reap config =====
    # An OWNED standby console that neither the AI nor the user touches for
    # $McpReapWarnSec seconds warns, then closes itself $McpReapGraceSec later
    # unless used in the meantime. The most-recently-active console of a session
    # is the "keeper" and never reaps, so exactly one survivor always remains.
    # Only the main agent's consoles elect a keeper: a sub-agent's console (its
    # own agent_id group) has none and closes once idle, otherwise each finished
    # sub-agent would leave one window open forever.
    # Set POWERSHELL_MCP_STANDBY_REAP_MINUTES=0 to disable entirely.
    $reapMins = 10
    if ($env:POWERSHELL_MCP_STANDBY_REAP_MINUTES) {
        $parsedMins = 0
        if ([int]::TryParse($env:POWERSHELL_MCP_STANDBY_REAP_MINUTES, [ref]$parsedMins) -and $parsedMins -ge 0) { $reapMins = $parsedMins }
    }
    $global:McpReapWarnSec = $reapMins * 60
    $reapGrace = 60
    if ($env:POWERSHELL_MCP_STANDBY_REAP_GRACE_SECONDS) {
        $parsedGrace = 0
        if ([int]::TryParse($env:POWERSHELL_MCP_STANDBY_REAP_GRACE_SECONDS, [ref]$parsedGrace) -and $parsedGrace -gt 0) { $reapGrace = $parsedGrace }
    }
    $global:McpReapGraceSec = $reapGrace
    $global:McpNextReapCheck = [int64]0

    # Count the user's own interactive commands as activity so a console the
    # human is actively using is protected from reaping (it can even become the
    # keeper). PowerShell calls prompt after each REPL command completes; AI
    # commands run via the timer event, not the REPL, so they never hit this.
    # Chain any pre-existing prompt so we don't clobber the user's.
    if (-not $global:McpPromptChained) {
        $global:McpPromptChained = $true
        $global:McpPriorPrompt = $function:prompt
        function global:prompt {
            # McpActivityHook — sentinel: the reap loop re-installs this wrapper if
            # the user later replaces global:prompt. Matching on this string is what
            # stops it from re-wrapping (and thus infinitely self-chaining) our own.
            try { [PowerShell.MCP.Services.ConsoleLiveness]::RecordActivity() } catch {}
            $rendered = if ($global:McpPriorPrompt) { & $global:McpPriorPrompt } else { "PS $($executionContext.SessionState.Path.CurrentLocation)$('>' * ($nestedPromptLevel + 1)) " }
            # While an AI on another machine drives this console, every prompt
            # says so, and from where ([AI from <host>]). It lives in this
            # wrapper, which the tick below re-arms, so redefining prompt does
            # not remove it for long.
            try { $mcpTag = [PowerShell.MCP.Services.RemoteControl]::PromptTag; if ($mcpTag) { $rendered = $mcpTag + ($rendered -join '') } } catch {}
            # A prompt the host renders lets a proxy launch's startup window close
            # on the next tick (ExecutionState.BeginStartup). The engine renders
            # the prompt itself as well (the command echo, the post-command prompt,
            # the disconnect notice) and flags those renders, so only the host's
            # count. Checking for a busy Status instead missed the host's first
            # prompt whenever a command had been accepted but not yet started,
            # which is exactly what a stalled startup leaves behind.
            # The same render tells a console left behind by its session that the
            # user has taken it over (ConsoleLiveness.RecordHostPrompt).
            try { if (-not $global:McpEngineRenderingPrompt) { [PowerShell.MCP.Services.ExecutionState]::MarkFirstPromptRendered(); [PowerShell.MCP.Services.ConsoleLiveness]::RecordHostPrompt() } } catch {}
            $rendered
        }
    }

    # -SupportEvent keeps the engine's action job out of Get-Job and its
    # subscriber out of Get-EventSubscriber / Unregister-Event (without
    # -Force). A routine `Get-Job | Remove-Job -Force` from an AI command,
    # meant for its own Start-Job jobs, otherwise removed MCP_Poll too: the
    # engine stopped for good, the console read as a user command forever,
    # and it never reaped. MCPCleanup.ps1 passes -Force to find it.
    Register-ObjectEvent `
        -InputObject    $global:McpTimer `
        -EventName      Elapsed `
        -SourceIdentifier MCP_Poll `
        -SupportEvent `
        -Action { try {
            # Update heartbeat to indicate runspace is available
            [PowerShell.MCP.Services.ExecutionState]::Heartbeat()

            # Cache PSDrive $PWD on the home thread so the pipe-server
            # threads (which can't safely touch SessionState) read AI's
            # actual cwd, not the stale process cwd that Set-Location
            # never updates.
            try { [PowerShell.MCP.Services.ExecutionState]::SetCurrentAiCwd($PWD.Path) } catch {}

            # ===== Proxy disconnect detection (event-driven) =====
            # MCPModuleInitializer watches the owning proxy process via
            # Process.Exited and sets this flag the instant it exits. We consume
            # it here on the runspace's home thread each ~100ms tick and run the
            # thread-affine ReleaseConsole + disconnect notice. Arming covers
            # every owned path (OnImport owned launch + ClaimConsole reclaim), so
            # no liveness poll is needed as a backstop.
            if ([PowerShell.MCP.Services.ExecutionState]::ConsumeProxyExited()) {
                # Act only when currently an owned console (4-segment pipe).
                $pipeName = [PowerShell.MCP.MCPModuleInitializer]::GetPipeName()
                $segments = if ($pipeName) { $pipeName.Split('.') } else { @() }
                if ($segments.Length -eq 4) {
                    [PowerShell.MCP.MCPModuleInitializer]::ReleaseConsole()
                    $global:PowerShellMCPProxyPid = $null
                    $global:PowerShellMCPAgentId = $null
                    $Host.UI.RawUI.WindowTitle = [PowerShell.MCP.Services.ConsoleTitle]::Decorate("#$PID ____")
                    [Console]::WriteLine()
                    [Console]::WriteLine()
                    Write-Host "AI session disconnected at $([DateTime]::Now.ToString('HH:mm:ss')). Waiting for next connection." -ForegroundColor Yellow
                    # Say it now: the window was started for the session, not by the
                    # user, and it will not be here for good.
                    if ($global:McpReapWarnSec -gt 0 -and [PowerShell.MCP.Services.ConsoleLiveness]::IsAbandoned) {
                        $mcpCloseMin = [int]($global:McpReapWarnSec / 60)
                        Write-Host "This window closes in $mcpCloseMin min unless another AI session connects or you run a command in it." -ForegroundColor Yellow
                    }
                    [Console]::WriteLine()
                    try { $global:McpEngineRenderingPrompt = $true; try { $p = & { prompt } } finally { $global:McpEngineRenderingPrompt = $false }; $pt = $p -join ''; [Console]::Write($(if ($pt) { $pt } else { 'PS> ' })) } catch { [Console]::Write("PS $((Get-Location).Path)> ") }
                }
            }

            # ===== Human-presence sampling + idle standby auto-reap =====
            # Remote control notices and title. The listener's and dialer's
            # threads cannot write to the host; they queue, and every tick
            # applies them (a lock and a check: cheap at 100ms). Same shape as
            # the local "AI session connected/disconnected" notices: end the
            # prompt line, then a blank line and the notice — each notice its
            # own, so a connect and a quick disconnect read as two events —
            # then a blank line and the prompt again.
            try {
                $mcpRemoteTitle = [PowerShell.MCP.Services.RemoteConsoleListener]::TakePendingTitle()
                if ($mcpRemoteTitle) { try { $Host.UI.RawUI.WindowTitle = $mcpRemoteTitle } catch {} }
                # Remember the title for the status line (on Linux and macOS
                # the pipe server reads it from here instead of sending the
                # runspace a command) — after the remote title above, or a
                # command right after a connect reports the old one.
                try { [PowerShell.MCP.Services.ConsoleTitle]::Remember($Host.UI.RawUI.WindowTitle) } catch {}
                $mcpRemoteNotices = @([PowerShell.MCP.Services.RemoteConsoleListener]::TakeNotices())
                if ($mcpRemoteNotices.Count -gt 0) {
                    [Console]::WriteLine()
                    foreach ($mcpNotice in $mcpRemoteNotices) {
                        [Console]::WriteLine()
                        Write-Host $mcpNotice.Item1 -ForegroundColor $mcpNotice.Item2
                    }
                    [Console]::WriteLine()
                    try { $global:McpEngineRenderingPrompt = $true; try { $p = & { prompt } } finally { $global:McpEngineRenderingPrompt = $false }; $pt = $p -join ''; [Console]::Write($(if ($pt) { $pt } else { 'PS> ' })) } catch { [Console]::Write("PS $((Get-Location).Path)> ") }
                }
            } catch {}

            # Close an OWNED standby console that neither the AI nor the user has
            # used for a while, keeping only the most-recently-active one alive,
            # and a console its session left behind (ConsoleLiveness.IsAbandoned).
            # Every decision is local — a shared per-session marker directory is
            # the only channel, no proxy round-trip — and the proxy rediscovers a
            # closed console as a dead pipe and self-heals (same path as a killed
            # console). Guarded so a fault here never wedges the engine tick.
            # Throttle to ~every 2s: the tick is 100ms, but reap involves a
            # directory read and the grace is measured in tens of seconds, so
            # there is no reason to evaluate (or re-scan the marker dir) 10x/s —
            # a long-lived keeper would otherwise poll the disk forever.
            #
            # The THROTTLE gates this block; McpReapWarnSec gates only the reap
            # decision inside it. The typed-text sample must keep running with
            # reaping switched off (POWERSHELL_MCP_STANDBY_REAP_MINUTES=0),
            # because close_console's human-presence guard consumes it — and the
            # users most likely to disable reaping are exactly the ones managing
            # consoles by hand, who most want that guard. Skipping EvaluateReap
            # when disabled still avoids the marker-directory scan.
            if ([Environment]::TickCount64 -ge [int64]$global:McpNextReapCheck) {
                $global:McpNextReapCheck = [Environment]::TickCount64 + 2000
                try {
                    # Re-arm the interactive activity hook if global:prompt was
                    # replaced after we first wrapped it (user redefined it, or a
                    # profile / module loaded later). Without this, their typed
                    # commands stop counting as activity and a console the human is
                    # using could reap. The sentinel match guarantees we never
                    # re-wrap our own wrapper — which would point McpPriorPrompt at
                    # itself and self-recurse on the next prompt render.
                    try {
                        $curPrompt = $function:prompt
                        if (-not $curPrompt -or ($curPrompt.ToString() -notmatch 'McpActivityHook')) {
                            $global:McpPriorPrompt = $curPrompt
                            function global:prompt {
                                # McpActivityHook
                                try { [PowerShell.MCP.Services.ConsoleLiveness]::RecordActivity() } catch {}
                                $rendered = if ($global:McpPriorPrompt) { & $global:McpPriorPrompt } else { "PS $($executionContext.SessionState.Path.CurrentLocation)$('>' * ($nestedPromptLevel + 1)) " }
                                try { $mcpTag = [PowerShell.MCP.Services.RemoteControl]::PromptTag; if ($mcpTag) { $rendered = $mcpTag + ($rendered -join '') } } catch {}
                                try { if (-not $global:McpEngineRenderingPrompt) { [PowerShell.MCP.Services.ExecutionState]::MarkFirstPromptRendered(); [PowerShell.MCP.Services.ConsoleLiveness]::RecordHostPrompt() } } catch {}
                                $rendered
                            }
                        }
                    } catch {}

                    $rsAvail   = [PowerShell.MCP.Services.ExecutionState]::IsRunspaceAvailable
                    $isStandby = [PowerShell.MCP.Services.ExecutionState]::Status -eq 'standby'

                    # Text already typed at the prompt counts as "in use": the human
                    # is mid-interaction even before pressing Enter. Checked on every
                    # reap tick (not only during grace) so an actively typing user
                    # never even sees the warning — honoring its own "just start
                    # typing to keep it open" promise. A console left with stale
                    # typed text therefore won't reap; that leans the same way as
                    # every other guard here — toward keeping a console the user
                    # touched. Only meaningful at an idle prompt, so gate on standby.
                    #
                    # This is passed to EvaluateReap as a LOCAL veto rather than
                    # recorded as activity. Stamping activity here would also
                    # refresh the marker every 2s, making a half-typed console the
                    # permanent keeper and reaping every sibling — including the
                    # console the AI is actively working in. Protecting this console
                    # must not de-protect the others.
                    #
                    # Two sources, because the readline in use differs by platform:
                    # PSReadLine on Windows, and the psm1's polling replacement on
                    # macOS/Linux (which publishes its in-progress StringBuilder as
                    # $global:McpTypedBuffer). Checking both keeps this OS-agnostic.
                    $typedText = $false
                    if ($rsAvail -and $isStandby) {
                        $rlLine = $null; $rlCur = $null
                        try { [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$rlLine, [ref]$rlCur) } catch {}
                        if (-not [string]::IsNullOrEmpty($rlLine)) {
                            $typedText = $true
                        }
                        elseif ($null -ne $global:McpTypedBuffer -and $global:McpTypedBuffer.Length -gt 0) {
                            $typedText = $true
                        }
                    }

                    # Publish for close_console's human-presence guard, which runs
                    # on the pipe thread and cannot read the buffer itself. Stamped
                    # with the sample time so a consumer can tell "no text" apart
                    # from "the engine stopped ticking".
                    try { [PowerShell.MCP.Services.ConsoleLiveness]::SetTypedTextPresent($typedText) } catch {}

                    # A console with an unfinished job is not idle, whatever its
                    # prompt says: Start-Job / & run in a child pwsh that dies with
                    # this process. A console whose only work was a 20-minute
                    # Start-Job otherwise read as standby from the moment the
                    # Start-Job line returned, and closed itself — job and all —
                    # 11 minutes later, with no one the wiser until the log stayed
                    # empty. The engine's own event job is -SupportEvent and so
                    # not listed here. Like the typed-text check, a LOCAL veto:
                    # it must not make this console the keeper.
                    $jobsRunning = $false
                    if ($rsAvail -and $isStandby) {
                        try {
                            $jobsRunning = @(Get-Job -ErrorAction SilentlyContinue |
                                Where-Object { $_.State -in 'Running', 'NotStarted', 'Blocked', 'Stopping', 'Suspending', 'Suspended' }).Count -gt 0
                        } catch {}
                    }

                    # No early-out when reaping is disabled: EvaluateReap checks
                    # warnSeconds <= 0 first and returns None before touching the
                    # marker directory, so the disk stays untouched. Returning here
                    # instead would skip the helper-function definitions that the
                    # rest of this action block relies on.
                    # An unowned console whose build or version no longer matches
                    # is passed over by every proxy (see get_status): say so once,
                    # since otherwise the window just sits there.
                    $mcpOutdated = try { [PowerShell.MCP.Services.ExecutionState]::TakeOutdatedNotice() } catch { $null }
                    if ($mcpOutdated) {
                        [Console]::WriteLine()
                        Write-Host "⊘ MCP servers will not use this console: $mcpOutdated. Start a new console for the current build; this one keeps the DLL it loaded." -ForegroundColor Yellow
                        try {
                            $p = if ($global:McpPriorPrompt) { & $global:McpPriorPrompt } else { "PS $((Get-Location).Path)> " }
                            [Console]::Write(($p -join ''))
                        } catch { [Console]::Write("PS $((Get-Location).Path)> ") }
                    }

                    $reapAct =[PowerShell.MCP.Services.ConsoleLiveness]::EvaluateReap($global:McpReapWarnSec, $global:McpReapGraceSec, $rsAvail, $isStandby, $typedText, $jobsRunning)
                    if ($reapAct -eq [PowerShell.MCP.Services.ReapAction]::Warn) {
                        [Console]::WriteLine()
                        Write-Host "⚠ This console has been idle and will close in $($global:McpReapGraceSec)s without use. Run any command (or just start typing) to keep it open." -ForegroundColor Yellow
                        # Reprint via the PRIOR prompt, NOT the RecordActivity-wrapped
                        # global one — invoking our wrapper here would stamp activity
                        # and cancel the very close we just warned about.
                        try {
                            $p = if ($global:McpPriorPrompt) { & $global:McpPriorPrompt } else { "PS $((Get-Location).Path)> " }
                            # Reprint the prompt exactly as produced — don't assume
                            # it ends in '>'. A custom prompt like '❯ ' would be
                            # mangled by trimming and re-appending '> '. Join in case
                            # the prompt function returns multiple objects.
                            [Console]::Write(($p -join ''))
                        } catch { [Console]::Write("PS $((Get-Location).Path)> ") }
                    }
                    elseif ($reapAct -eq [PowerShell.MCP.Services.ReapAction]::Close) {
                        # Give the farewell line a moment to render before the
                        # window vanishes — Exit(0) is otherwise instant and the
                        # message is never seen. We are exiting anyway, so briefly
                        # blocking the tick here is harmless.
                        try { [Console]::WriteLine(); Write-Host 'Closing idle console.' -ForegroundColor DarkGray } catch {}
                        try { [System.Threading.Thread]::Sleep(1000) } catch {}
                        # A request can land on the pipe thread during that 1s
                        # render — the request path stamps activity and flips the
                        # console out of standby. Re-check before the point of no
                        # return so we never Exit on top of an in-flight command;
                        # if anything arrived, abort and re-arm. The marker is
                        # dropped only here, once committed, so an abort leaves us
                        # still in the group.
                        $stillReapable = $false
                        try {
                            $stillReapable = [PowerShell.MCP.Services.ExecutionState]::IsRunspaceAvailable -and
                                ([PowerShell.MCP.Services.ExecutionState]::Status -eq 'standby') -and
                                ([PowerShell.MCP.Services.ConsoleLiveness]::IdleSeconds -ge 2)
                        } catch {}
                        if ($stillReapable) {
                            # Leave the reason where the proxy will find it: the
                            # window and its farewell line are about to vanish, and
                            # the AI otherwise learns nothing — it kept waiting for
                            # a job this console had taken down with it.
                            # The same clock the close was decided on (it restarts
                            # at text last seen half-typed at the prompt).
                            $idleMin = [int][Math]::Round([PowerShell.MCP.Services.ConsoleLiveness]::ReapIdleSeconds / 60)
                            [PowerShell.MCP.Services.ConsoleLiveness]::RecordSelfClose("closed itself after $idleMin min without use (idle standby, not this session's most recently used console; a ${global:McpReapGraceSec}s warning was shown in its window)")
                            [Environment]::Exit(0)
                        }
                        else {
                            [PowerShell.MCP.Services.ConsoleLiveness]::RecordActivity()
                        }
                    }
                } catch {}
            }

            # ===== Helper Functions (Defined within Action Block) =====

            # Invoke-Captured is a thin advanced-function wrapper used so
            # the pipeline that runs the user's command can carry
            # -WarningVariable / -InformationVariable common parameters.
            # Those parameters are only honored on cmdlets and advanced
            # functions, not on bare scriptblock invocations, so the
            # wrapper exists solely to attach them. & $Block invokes the
            # body in the wrapper's scope; PowerShell's CmdletBinding
            # plumbing forwards the variable bindings through.
            # The scope AI commands run in. A dynamic module whose scope
            # hangs directly off the global scope, so a command sees the
            # global session (what the user typed at the prompt, the
            # preferences, the drives) and nothing of this engine: its
            # timer scope holds $cmd, $duration, $ok, $sb, $lec and the
            # like, and before this sandbox a command that READ one of
            # those names without assigning it got the engine's value —
            # silently, since the variable existed. `$script:` inside a
            # command resolves to the sandbox's own scope, which lives as
            # long as the console, so values kept that way still carry
            # across calls exactly as before; `function script:` does too.
            # The var1…varN slots are placed in that scope for each call
            # and removed before the next, so a call that passes no var1
            # no longer reads the previous call's.
            function Get-McpSandbox {
                if (-not $script:McpSandbox) {
                    $script:McpSandbox = New-Module -Name 'PowerShell.MCP.Sandbox' -ScriptBlock {
                        # Import-Module called from inside a module imports into
                        # THAT module (nested) unless told -Global; from here that
                        # would leave the user at the prompt without the module
                        # the AI just imported, which the shared console is for.
                        # So the sandbox carries a proxy of Import-Module that
                        # defaults to -Global when neither -Global nor -Scope is
                        # given. Built from the real cmdlet so every parameter
                        # set is kept. Done in a child scope so nothing but the
                        # function is left in the sandbox for commands to see.
                        # A module-qualified `Microsoft.PowerShell.Core\Import-Module`
                        # resolves to the cmdlet, bypasses this and imports nested.
                        # Left as is: $PSDefaultParameterValues here would hide the
                        # user's own, and promoting nested modules after every
                        # command costs more than this rare case is worth.
                        & {
                            $mcpText = [System.Management.Automation.ProxyCommand]::Create((Get-Command Import-Module -CommandType Cmdlet))
                            $mcpGuard = 'if (-not $PSBoundParameters.ContainsKey(''Global'') -and -not $PSBoundParameters.ContainsKey(''Scope'')) { $PSBoundParameters[''Global''] = $true }'
                            $mcpText = $mcpText -replace '(?m)^(\s*)(\$scriptCmd = \{)', ('$1' + $mcpGuard + "`n" + '$1$2')
                            Set-Item -Path function:script:Import-Module -Value ([scriptblock]::Create($mcpText))
                        }
                    }
                }
                $script:McpSandbox
            }

            # A line a native program wrote to stderr, as PowerShell 7 hands it
            # through 2>&1: an ErrorRecord around a RemoteException, its id
            # NativeCommandError (the first line) or NativeCommandErrorMessage
            # (the rest). Output, not a PowerShell error.
            function Test-NativeStderrRecord {
                param($Record)
                $Record.Exception -is [System.Management.Automation.RemoteException] -and
                    $Record.FullyQualifiedErrorId -in 'NativeCommandError', 'NativeCommandErrorMessage'
            }

            function Invoke-Captured {
                [CmdletBinding()]
                param([scriptblock]$Block)
                # Write-Progress renders normally on the visible console
                # so the user can see progress for AI-initiated
                # long-running commands (Compress-Archive,
                # Invoke-WebRequest, etc.). Each redraw of pwsh 7's
                # "Minimal" Progress view also writes the bar's text to
                # Console.Out, which our tee captures.
                # Format-McpOutput's $progressOverlayPattern strips the
                # overlay blocks (recognized by their reverse-video
                # bracketed-status framing) from the captured ConsoleOut
                # buffer before surfacing to the AI, so the response
                # stays clean while the visible terminal keeps the
                # animated bar.
                # Run in the sandbox (see Get-McpSandbox), not as a child
                # of this engine's scopes. The one-pass foreach is a
                # backstop: a `break` or `continue` with no enclosing loop
                # in the command — at top level, or inside a ForEach-Object
                # body, which is not a loop — unwinds through every caller
                # until a loop catches it, and without this one it reached
                # the timer action and ended the engine's event job, exactly
                # as `exit` did (see the exit gate). Here it ends the
                # command instead, and the output emitted before it is kept.
                foreach ($mcpOnce in 1) { & (Get-McpSandbox) $Block }
            }

            function Invoke-CommandWithAllStreams {
                param(
                    [string]$Command,
                    # When set, do NOT pipe pipeline items to Out-Host —
                    # silent execution paths (get_current_location, the
                    # other internal location/status probes) need the
                    # streams captured into the response hashtable but
                    # MUST NOT splash the captured items onto the
                    # visible console. The user-facing execute_command
                    # path leaves this off so each item streams to the
                    # terminal in real time as the command runs.
                    [switch]$Silent
                )

                # Pre-parse gate: parse the WHOLE input before any
                # execution machinery spins up. PowerShell compiles the
                # full string first anyway — [scriptblock]::Create below
                # would throw the same ParseException before running a
                # single statement, so execution was already
                # all-or-nothing; this gate changes WHEN the error is
                # caught, not WHETHER anything runs. Returning the raw
                # ParseError[] lets Format-McpOutput tell the AI
                # explicitly that the command was NOT executed and point
                # at each error's line/column, instead of surfacing one
                # flattened exception message.
                $parseTokens = $null
                $parseErrors = $null
                $parseAst = [System.Management.Automation.Language.Parser]::ParseInput(
                    $Command, [ref]$parseTokens, [ref]$parseErrors)
                if ($parseErrors -and $parseErrors.Count -gt 0) {
                    return @{
                        PipelineItems = @()
                        Information = @()
                        Exception = @()
                        ParseErrors = $parseErrors
                        ConsoleOut = ''
                        ConsoleErr = ''
                        HostWrite = ''
                        LastExitReport = 0
                    }
                }

                # `exit` gate. An `exit` statement anywhere in the command
                # text (top level or inside a script block) raises an
                # ExitException that unwinds through this timer action and
                # ends the event job: the console stays open, but no action
                # runs again, the heartbeat stops, the console is reported as
                # "user command running" for good, and neither cancel nor
                # Restart-MCPServer brings it back. Refusing up front is also
                # the right meaning: the console is shared with the user, and
                # a command never closes it. A script file the command
                # invokes may still call exit — that ends only the script.
                $exitStatement = $parseAst.Find({ param($a) $a -is [System.Management.Automation.Language.ExitStatementAst] }, $true)
                if ($exitStatement) {
                    $exitError = [System.Management.Automation.Language.ParseError]::new(
                        $exitStatement.Extent, 'ExitInCommand',
                        "exit is not run from a command: it would stop this console's command engine, and the console is shared with the user. Use return to leave early (a script file you invoke may still call exit; that ends only the script).")
                    return @{
                        PipelineItems = @()
                        Information = @()
                        Exception = @()
                        ParseErrors = @($exitError)
                        ExitRefused = $true
                        ConsoleOut = ''
                        ConsoleErr = ''
                        HostWrite = ''
                        LastExitReport = 0
                    }
                }

                # Edit-text gate. The text a file-editing cmdlet writes must
                # reach it exactly as the AI wrote it, and a double-quoted or
                # bareword literal does not: the parser expands $name and
                # $(...), and consumes backticks and doubled quotes, so source
                # code passed that way lands in the file altered, silently.
                # Such literals are refused with the argument named. Anything
                # else passes: var1-var8 and other variables, single-quoted
                # strings, plain text with none of those characters, computed
                # values. A variable this same command assigns is judged by
                # the value assigned to it. StaticParameterBinder binds the
                # way the real call will (positional, abbreviated, aliased).
                # Only the argument itself is judged — the expression once
                # parentheses are looked through — never a literal somewhere
                # inside a computed value: `($var1 -replace "`r`n", "`n")`
                # is a computation whose regex happens to hold backticks,
                # and `"a $x" + 'b'` is a deliberate interpolation. Commands
                # inside a nested script block (`% { Add-Content f "$_" }`,
                # a function body) are not judged either: there the text is
                # computed per item, and a literal at the call site is the
                # only thing this gate exists to catch.
                $editTextParams = @{
                    'Add-LinesToFile'      = @('Content')
                    'Update-LinesInFile'   = @('Content')
                    'Update-MatchInFile'   = @('OldText', 'Replacement')
                    'Remove-LinesFromFile' = @('Pattern', 'Contains')
                    'Set-Content'          = @('Value')
                    'Add-Content'          = @('Value')
                }
                $isAlteredLiteral = {
                    param($a)
                    if ($a -is [System.Management.Automation.Language.ExpandableStringExpressionAst]) { return $true }
                    if ($a -isnot [System.Management.Automation.Language.StringConstantExpressionAst]) { return $false }
                    $text = $a.Extent.Text
                    switch ($a.StringConstantType) {
                        'BareWord'               { return $a.Value -cne $text }
                        'DoubleQuoted'           { return $a.Value -cne $text.Substring(1, $text.Length - 2) }
                        'DoubleQuotedHereString' { return $text.Contains('`') }
                        default                  { return $false }
                    }
                }
                # The expression an argument or an assigned value amounts to:
                # a one-element pipeline is its expression, and parentheses
                # are looked through. That node is judged as a whole.
                $unwrapEditSource = {
                    param($node)
                    while ($true) {
                        if ($node -is [System.Management.Automation.Language.PipelineAst] -and $node.PipelineElements.Count -eq 1 -and
                            $node.PipelineElements[0] -is [System.Management.Automation.Language.CommandExpressionAst]) {
                            $node = $node.PipelineElements[0].Expression; continue
                        }
                        if ($node -is [System.Management.Automation.Language.CommandExpressionAst]) { $node = $node.Expression; continue }
                        if ($node -is [System.Management.Automation.Language.ParenExpressionAst]) { $node = $node.Pipeline; continue }
                        return $node
                    }
                }
                $editTextErrors = @()
                $editAssignments = @($parseAst.FindAll({ param($a)
                    $a -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                    $a.Left -is [System.Management.Automation.Language.VariableExpressionAst] }, $false))
                foreach ($editCommand in $parseAst.FindAll({ param($a) $a -is [System.Management.Automation.Language.CommandAst] }, $false)) {
                    $editCommandName = $editCommand.GetCommandName()
                    if (-not $editCommandName) { continue }
                    $editCommandName = ($editCommandName -split '\\')[-1]
                    # `ac`, `sc` and any user alias bind to the real cmdlet.
                    $editAlias = Get-Alias -Name ([WildcardPattern]::Escape($editCommandName)) -ErrorAction SilentlyContinue
                    if ($editAlias) {
                        $editCommandName = if ($editAlias.ResolvedCommandName) { $editAlias.ResolvedCommandName } else { $editAlias.Definition }
                    }
                    $editParamNames = $editTextParams[$editCommandName]
                    if (-not $editParamNames) { continue }
                    # The gate only ever refuses; if binding fails, it lets the
                    # command run as it would have without the gate.
                    try { $editBinding = [System.Management.Automation.Language.StaticParameterBinder]::BindCommand($editCommand, $true) }
                    catch { continue }
                    foreach ($editParamName in $editParamNames) {
                        $editBound = $editBinding.BoundParameters[$editParamName]
                        if (-not $editBound -or -not $editBound.Value) { continue }
                        $editSources = @($editBound.Value)
                        if ($editBound.Value -is [System.Management.Automation.Language.VariableExpressionAst]) {
                            # UserPath, not UnqualifiedPath: the latter is empty
                            # for a plain $name, and empty -eq empty made every
                            # assignment in the command count as this variable's.
                            $editVarName = $editBound.Value.VariablePath.UserPath
                            $editSources = @($editAssignments |
                                Where-Object { $_.Left.VariablePath.UserPath -eq $editVarName } |
                                ForEach-Object { $_.Right })
                        }
                        foreach ($editSource in $editSources) {
                            $editExpr = & $unwrapEditSource $editSource
                            $editParts = if ($editExpr -is [System.Management.Automation.Language.ArrayLiteralAst]) { $editExpr.Elements } else { @($editExpr) }
                            $altered = $editParts | Where-Object { & $isAlteredLiteral (& $unwrapEditSource $_) } | Select-Object -First 1
                            if ($altered) {
                                $editTextErrors += [System.Management.Automation.Language.ParseError]::new(
                                    $altered.Extent, 'UnsafeEditText',
                                    "-$editParamName of $editCommandName is a double-quoted or bareword literal, which the parser changes before the cmdlet sees it (`$ expands, backticks and doubled quotes are consumed), so the file would not get the text as written. Pass the text in a var1-var8 tool argument and reference it as `$var1 ... `$var8, or use single quotes.")
                            }
                        }
                    }
                }
                if ($editTextErrors.Count -gt 0) {
                    return @{
                        PipelineItems = @()
                        Information = @()
                        Exception = @()
                        ParseErrors = $editTextErrors
                        EditTextRefused = $true
                        ConsoleOut = ''
                        ConsoleErr = ''
                        HostWrite = ''
                        LastExitReport = 0
                    }
                }

                # Snapshot $LASTEXITCODE BEFORE the pipeline so we can
                # tell whether this invocation TOUCHED it (a native exe
                # ran and updated the variable) vs inherited a stale
                # value from an earlier native in a prior call. Without
                # this snapshot, reporting $LASTEXITCODE verbatim would
                # leak a stale 7 from `cmd /c exit 7` into every
                # subsequent pure-PowerShell pipeline.
                $lecAtStart = $global:LASTEXITCODE

                # Hybrid capture wiring:
                #   * 2>&1 | Tee-Object | Out-Host
                #       Streams 1 (Output) and 2 (Error) merge into a
                #       single chronological PSObject sequence — Tee-Object
                #       captures into $pipelineStream while Out-Host
                #       renders each item to the visible terminal in real
                #       time with the host's standard coloring (red+cyan
                #       for ErrorRecord, plain for String, etc.). The
                #       captured items keep their PowerShell types
                #       (String / ErrorRecord / etc.) so the formatter
                #       can decide rendering on the AI side.
                #   * -WarningVariable / -InformationVariable
                #       Streams 3 (Warning) and 6 (Information, includes
                #       Write-Host) are NOT merged: merging them would
                #       force their rendering through Out-Host's
                #       generic record renderer and lose Write-Host's
                #       chosen ForegroundColor on the visible terminal.
                #       Their auto-rendering via the host UI's
                #       WriteWarningLine / WriteInformation paths fires
                #       independently of capture and keeps the colors
                #       intact for the user.
                #   * TeeTextWriter on Console.Out / Console.Error
                #       Catches [Console]::WriteLine and
                #       [Console]::Error.WriteLine direct writes that
                #       bypass the PowerShell stream system entirely.
                #       Pre-fix those bytes were invisible to the AI
                #       side. The tee writes to BOTH the original
                #       writer (preserves real-time visible-console
                #       output) AND a StringBuilder for capture.
                $informationVar = @()
                $exceptionVar = @()
                # Accumulate via ForEach-Object into this list rather
                # than via Tee-Object -Variable. Tee-Object writes its
                # -Variable only when the pipeline COMPLETES — if a
                # `throw` from inside the user's command terminates
                # the pipeline mid-stream, every item that already
                # flowed through Tee-Object is silently dropped from
                # the variable. ForEach-Object adds to the list one
                # item at a time, so a mid-pipeline throw still leaves
                # the items emitted up to that point in $pipelineStream.
                $pipelineStream = [System.Collections.Generic.List[object]]::new()

                # What the command shows from here on, for close_console to
                # return if it ends the console before the command finishes
                # (#61). Not for the silent probes, which show nothing.
                if (-not $Silent) {
                    [PowerShell.MCP.Services.RunningOutput]::Begin()
                    # Its progress bar, for the proxy to pass on to the client.
                    [PowerShell.MCP.Services.RunningProgress]::Begin()
                }

                $origOut = [Console]::Out
                $origErr = [Console]::Error
                $consoleOutBuf = [System.Text.StringBuilder]::new()
                $consoleErrBuf = [System.Text.StringBuilder]::new()
                [Console]::SetOut([PowerShell.MCP.Services.TeeTextWriter]::new($origOut, $consoleOutBuf))
                [Console]::SetError([PowerShell.MCP.Services.TeeTextWriter]::new($origErr, $consoleErrBuf))

                # Host UI tee. Catches output that bypasses both the
                # PowerShell stream system AND [Console]::Out: chiefly
                # the `What if:` text that ShouldProcess writes via
                # host.UI.WriteLine, and direct $Host.UI.WriteLine
                # calls in user scripts. Done by reflecting on
                # InternalHostUserInterface's private `_externalUI`
                # field and swapping it to a TeePSHostUserInterface
                # decorator for the duration of the command. Restored
                # in finally so a thrown exception cannot leak the
                # swap into subsequent commands. The reflection target
                # has been stable across every PowerShell version since
                # the InternalHost split (PS 1.0); failure to reflect
                # is non-fatal — we just lose host-tee capture for that
                # command.
                $hostWriteBuf = [System.Text.StringBuilder]::new()
                $uiSwapper = $Host.UI
                $externalUIField = $uiSwapper.GetType().GetField('_externalUI',
                    [System.Reflection.BindingFlags]::NonPublic -bor
                    [System.Reflection.BindingFlags]::Instance)
                $origExternalUI = $null
                if ($null -ne $externalUIField) {
                    try {
                        $origExternalUI = $externalUIField.GetValue($uiSwapper)
                        $teeUI = [PowerShell.MCP.Services.TeePSHostUserInterface]::new($origExternalUI, $hostWriteBuf)
                        $externalUIField.SetValue($uiSwapper, $teeUI)
                    } catch {
                        # Reflection access denied — keep going without
                        # host-tee capture rather than refusing to run
                        # the command.
                        $origExternalUI = $null
                    }
                }

                $ok = $false
                $lec = $lecAtStart
                try {
                    try {
                        $sb = [scriptblock]::Create($Command)
                        # Stream merge map: 2 (Error), 3 (Warning), 4
                        # (Verbose), 5 (Debug) all merge into stream 1
                        # so the chronological tee captures them in
                        # emit order. Only stream 6 (Information) stays
                        # UN-merged because the InformationRecord
                        # carries Write-Host's user-chosen
                        # ConsoleColor as a property, and Out-Host's
                        # generic record formatter doesn't read it back
                        # when rendering merged records — Write-Host's
                        # color would silently flatten to default.
                        # Streams 2/3/4/5 each have their own
                        # type-specific Out-Host formatter that emits
                        # the canonical colored prefix (red+cyan for
                        # ErrorRecord, yellow `WARNING:` for
                        # WarningRecord, yellow `VERBOSE:` /
                        # yellow `DEBUG:` for the corresponding
                        # records) regardless of which stream the
                        # record arrived on, so merging is safe for
                        # them. Tested all four before settling on
                        # this layout.
                        # Silent path swaps Out-Host for Out-Null so
                        # internal probes (get_current_location etc.)
                        # don't dump their JSON onto the user's
                        # terminal. The capture pipeline is otherwise
                        # identical so the AI-facing response shape
                        # stays consistent across both paths.
                        if ($Silent) {
                            Invoke-Captured -Block $sb `
                                -InformationVariable +informationVar 2>&1 3>&1 4>&1 5>&1 |
                                ForEach-Object { [void]$pipelineStream.Add($_); $_ } |
                                Out-Null
                        } else {
                            Invoke-Captured -Block $sb `
                                -InformationVariable +informationVar 2>&1 3>&1 4>&1 5>&1 |
                                ForEach-Object { [void]$pipelineStream.Add($_); $_ } |
                                Out-Host
                        }
                        # Capture post-pipeline state IMMEDIATELY. Any
                        # statement below (even a bare variable
                        # assignment) resets $? to True, so grab the two
                        # signals we care about right after the pipe.
                        $ok = $?
                        $lec = $global:LASTEXITCODE
                    }
                    catch {
                        # Terminating errors (throw, .NET exceptions
                        # that bubble out, parser errors from
                        # [scriptblock]::Create) reach here. Non-
                        # terminating errors stay inside $pipelineStream
                        # via 2>&1 and don't trigger the catch.
                        $exceptionVar = @($_)
                        $ok = $false
                        $lec = $global:LASTEXITCODE
                    }
                }
                finally {
                    [PowerShell.MCP.Services.RunningOutput]::End()
                    [PowerShell.MCP.Services.RunningProgress]::End()
                    [Console]::SetOut($origOut)
                    [Console]::SetError($origErr)
                    # Restore host UI's external writer if we swapped.
                    if ($null -ne $origExternalUI -and $null -ne $externalUIField) {
                        try { $externalUIField.SetValue($uiSwapper, $origExternalUI) } catch { }
                        # Take down the progress bar the command left (#69).
                        # In finally, so that a cancelled command's goes too,
                        # and before the prompt is drawn.
                        [PowerShell.MCP.Services.TeePSHostUserInterface]::ResetProgress($origExternalUI)
                    }
                    # Stamp COMPLETION as activity, not just dispatch. The request
                    # side stamps when the command arrives; without this a command
                    # that ran for longer than the reap threshold would count as
                    # idle for its entire runtime and become reapable the instant
                    # it finished. AI commands never reach the prompt hook (they
                    # run here, on the timer, not through the REPL), so this is
                    # their only completion signal.
                    try { [PowerShell.MCP.Services.ConsoleLiveness]::RecordActivity() } catch { }
                }

                # Deduplicate errors in the chronological stream.
                # PowerShell can emit the same ErrorRecord more than once
                # in some pipelines (the legacy -ErrorVariable code
                # documented this). Keep the first occurrence in place so
                # the chronological order is preserved.
                $seenErrors = @{}
                $dedupedStream = [System.Collections.Generic.List[object]]::new()
                foreach ($item in $pipelineStream) {
                    # (a native program's stderr lines are its output: two
                    # alike, such as two git warnings, both stay)
                    if ($item -is [System.Management.Automation.ErrorRecord] -and -not (Test-NativeStderrRecord $item)) {
                        $key = "$($item.Exception.Message)|$($item.FullyQualifiedErrorId)|$($item.CategoryInfo.Category)"
                        if ($seenErrors.ContainsKey($key)) { continue }
                        $seenErrors[$key] = $true
                    }
                    $dedupedStream.Add($item)
                }

                # LastExitReport gating: only surface a non-zero native
                # exit when the pipeline OVERALL SUCCEEDED ($? True) AND
                # $LASTEXITCODE was actually written by this pipeline
                # (not stale from before) AND the written value is
                # non-zero. When $? is False the status icon flips to ✗
                # and errorCount is already surfacing the failure, so
                # LastExit would be redundant. Zero means "silent — no
                # native reported, or the last one returned 0". Mirrors
                # ripple's OSC 633;L contract so the two MCPs surface
                # the same semantic across shells.
                $lecChanged = $lec -ne $lecAtStart
                $lastExitReport = if ($ok -and $lecChanged -and $null -ne $lec -and $lec -ne 0) {
                    [int]$lec
                } else {
                    0
                }

                return @{
                    PipelineItems = $dedupedStream
                    Information = $informationVar
                    Exception = $exceptionVar
                    ConsoleOut = $consoleOutBuf.ToString()
                    ConsoleErr = $consoleErrBuf.ToString()
                    HostWrite = $hostWriteBuf.ToString()
                    LastExitReport = $lastExitReport
                }
            }

            # Cache PSReadLine options (Windows only) - retrieved once for performance
            $script:cachedPSReadLineOptions = if ($IsWindows) {
                try { Get-PSReadLineOption } catch { $null }
            } else { $null }

            function Write-ColoredCommand {
                param([string]$Command)

                try {
                    # Use cached PSReadLine options for performance
                    $psReadLineOptions = $script:cachedPSReadLineOptions

                    # Default ANSI colors (matching PSReadLine defaults)
                    $defaultColors = @{
                        'Command'   = "`e[93m" # Yellow
                        'Parameter' = "`e[90m" # DarkGray
                        'String'    = "`e[36m" # DarkCyan
                        'Variable'  = "`e[92m" # Green
                        'Number'    = "`e[97m" # White
                        'Operator'  = "`e[90m" # DarkGray
                        'Keyword'   = "`e[92m" # Green
                        'Comment'   = "`e[32m" # DarkGreen
                        'Member'    = "`e[37m" # Gray
                        'Default'   = "`e[37m" # Gray
                    }

                    $tokens = [System.Management.Automation.PSParser]::Tokenize($Command, [ref]$null)

                    # Build the whole colored line first — see the Write-Host
                    # at the end of this try block for why the echo must be
                    # one call rather than one per token.
                    $sb = [System.Text.StringBuilder]::new()

                    $lastEnd = 0
                    foreach ($token in $tokens) {
                        # Append any text between tokens (whitespace, etc.)
                        if ($token.Start -gt $lastEnd) {
                            [void]$sb.Append($Command.Substring($lastEnd, $token.Start - $lastEnd))
                        }

                        # Get token text
                        $tokenText = $Command.Substring($token.Start, $token.Length)

                        # Get ANSI color from PSReadLine options, with fallback to defaults
                        $ansiColor = switch ($token.Type) {
                            'Command' {
                                if ($psReadLineOptions.CommandColor) { $psReadLineOptions.CommandColor } else { $defaultColors['Command'] }
                            }
                            'CommandParameter' {
                                if ($psReadLineOptions.ParameterColor) { $psReadLineOptions.ParameterColor } else { $defaultColors['Parameter'] }
                            }
                            'CommandArgument' {
                                if ($psReadLineOptions.DefaultTokenColor) { $psReadLineOptions.DefaultTokenColor } else { $defaultColors['Default'] }
                            }
                            'String' {
                                if ($psReadLineOptions.StringColor) { $psReadLineOptions.StringColor } else { $defaultColors['String'] }
                            }
                            'Variable' {
                                if ($psReadLineOptions.VariableColor) { $psReadLineOptions.VariableColor } else { $defaultColors['Variable'] }
                            }
                            'Member' {
                                if ($psReadLineOptions.MemberColor) { $psReadLineOptions.MemberColor } else { $defaultColors['Member'] }
                            }
                            'Number' {
                                if ($psReadLineOptions.NumberColor) { $psReadLineOptions.NumberColor } else { $defaultColors['Number'] }
                            }
                            'Operator' {
                                if ($psReadLineOptions.OperatorColor) { $psReadLineOptions.OperatorColor } else { $defaultColors['Operator'] }
                            }
                            'Keyword' {
                                if ($psReadLineOptions.KeywordColor) { $psReadLineOptions.KeywordColor } else { $defaultColors['Keyword'] }
                            }
                            'Comment' {
                                if ($psReadLineOptions.CommentColor) { $psReadLineOptions.CommentColor } else { $defaultColors['Comment'] }
                            }
                            default {
                                if ($psReadLineOptions.DefaultTokenColor) { $psReadLineOptions.DefaultTokenColor } else { $defaultColors['Default'] }
                            }
                        }

                        # Append colored token
                        [void]$sb.Append("${ansiColor}${tokenText}`e[0m")
                        $lastEnd = $token.Start + $token.Length
                    }

                    # Append any remaining text
                    if ($lastEnd -lt $Command.Length) {
                        [void]$sb.Append($Command.Substring($lastEnd))
                    }

                    # One Write-Host for the whole line, deliberately — not
                    # a per-token [Console]::Write. Two reasons:
                    #   1. [Console]::Write bypasses the host UI, which is
                    #      where Start-Transcript taps. The AI's command
                    #      therefore never reached the user's transcript —
                    #      only its output did, leaving a log with no record
                    #      of what was run. Write-Host goes through the host
                    #      and is transcribed (transcription strips the ANSI,
                    #      so the transcript keeps a plain, greppable line).
                    #   2. Transcription writes one record per call, so a
                    #      per-token echo lands in the transcript shredded
                    #      one line per token. A single call keeps the
                    #      command on one line.
                    # This runs before Invoke-CommandWithAllStreams installs
                    # its $Host.UI tee, so the echo is not captured back into
                    # the result the AI sees.
                    Write-Host $sb.ToString()
                }
                catch {
                    # Fallback to simple output if parsing fails
                    Write-Host $Command
                }
            }

            function Format-McpOutput {
                param(
                    [hashtable]$StreamResults,
                    [string]$LocationInfo,
                    [double]$Duration,
                    [string]$Status = "Ready",
                    [string]$Pipeline = ""
                )

                # Walk PipelineItems in emit order, render each item the
                # same way the streaming Out-Host did on the visible
                # console, and count errors as we go. Output, errors,
                # verbose, and debug interleave in this single text
                # block — the AI sees each event in its actual position
                # in the run, not collected at the end of a separate
                # "=== ERRORS ===" section.
                # ArrayList (not @() / +=) because $flushNormalBatch
                # below is a script block with its own scope — `+=` on
                # a plain array would create a local copy and the outer
                # variable would never get the appended item. .Add() on
                # the ArrayList reference mutates the underlying object
                # so the outer scope sees the change.
                $pipelineLines = [System.Collections.ArrayList]::new()
                $errorCount = 0
                $warningCount = 0
                # When a user's pipeline ends with Format-Table /
                # Format-List / Format-Wide / Format-Custom, the items
                # captured by Tee-Object are PowerShell's internal
                # format records (FormatStartData, GroupStartData,
                # FormatEntryData, GroupEndData, FormatEndData). These
                # records can ONLY be rendered as a complete sibling
                # stream — passing a single FormatStartData (or any
                # record without its siblings) through Out-String makes
                # the format engine throw `Operation is not valid due
                # to the current state of the object` from
                # MshCommandRuntime.ThrowTerminatingError. So accumulate
                # consecutive non-special items in $normalBatch and
                # flush them through Out-String collectively whenever a
                # special record (Error / Warning / Verbose / Debug /
                # $null) interrupts, or at end-of-loop.
                $normalBatch = [System.Collections.ArrayList]::new()
                $flushNormalBatch = {
                    if ($normalBatch.Count -gt 0) {
                        $rendered = ($normalBatch | Out-String).TrimEnd("`r","`n")
                        if ($rendered.Length -gt 0) { [void]$pipelineLines.Add($rendered) }
                        $normalBatch.Clear()
                    }
                }
                foreach ($item in $StreamResults.PipelineItems) {
                    if ($item -is [System.Management.Automation.ErrorRecord] -and (Test-NativeStderrRecord $item)) {
                        # A native program's stderr line is output, not an
                        # error: git, npm and dotnet write progress and
                        # warnings there ("Preparing worktree", "LF will be
                        # replaced by CRLF") while succeeding. Counted as
                        # errors, they flipped a clean run to ✗ "executed
                        # with errors". The text stays in place, in order;
                        # whether the program failed is its exit code's
                        # to say (LastExit on the status line).
                        & $flushNormalBatch
                        [void]$pipelineLines.Add($item.Exception.Message)
                    } elseif ($item -is [System.Management.Automation.ErrorRecord]) {
                        & $flushNormalBatch
                        $errorCount++
                        # Use Exception.Message (matches the visible
                        # red+cyan render the user sees, minus the
                        # `Write-Error: ` prefix and trace context that
                        # are PowerShell's own decoration).
                        [void]$pipelineLines.Add($item.Exception.Message)
                    } elseif ($item -is [System.Management.Automation.WarningRecord]) {
                        & $flushNormalBatch
                        $warningCount++
                        # Mirrors PowerShell's own visible render which
                        # prefixes WARNING: in yellow.
                        [void]$pipelineLines.Add("WARNING: " + $item.Message)
                    } elseif ($item -is [System.Management.Automation.VerboseRecord]) {
                        & $flushNormalBatch
                        # Mirrors PowerShell's own visible render which
                        # prefixes VERBOSE: in yellow. AI side gets the
                        # plain text version.
                        [void]$pipelineLines.Add("VERBOSE: " + $item.Message)
                    } elseif ($item -is [System.Management.Automation.DebugRecord]) {
                        & $flushNormalBatch
                        [void]$pipelineLines.Add("DEBUG: " + $item.Message)
                    } elseif ($null -eq $item) {
                        & $flushNormalBatch
                        [void]$pipelineLines.Add("")
                    } else {
                        [void]$normalBatch.Add($item)
                    }
                }
                & $flushNormalBatch
                # Strip only leading blank LINES, never leading spaces: the
                # first line's indentation can be significant (e.g. the
                # " M" vs "M " status columns of `git status --short`).
                $pipelineText = ($pipelineLines -join "`n").TrimStart("`r", "`n").TrimEnd()

                # Process exceptions (terminating throws caught inside
                # Invoke-CommandWithAllStreams).
                $exceptionLines = @()
                foreach ($ex in $StreamResults.Exception) {
                    $exceptionLines += if ($ex -is [System.Management.Automation.ErrorRecord]) {
                        $ex.Exception.Message
                    } else {
                        $ex.ToString()
                    }
                }
                $exceptionText = ($exceptionLines -join "`n").Trim()

                # Process information / Write-Host, rendered the way the
                # visible console shows it so the AI sees what the user
                # sees: Write-Host colors become the same escape codes
                # other output carries (only when they differ from the
                # console's defaults, which PowerShell fills in for
                # uncolored calls), -NoNewline joins onto the next piece,
                # and an explicit `Write-Host ''` stays a blank line.
                # Other empty/whitespace records are skipped (PowerShell
                # sometimes emits a blank InformationRecord at pipeline
                # boundaries).
                $infoBuilder = [System.Text.StringBuilder]::new()
                $infoCount = 0
                $defaultFg = try { $Host.UI.RawUI.ForegroundColor } catch { $null }
                $defaultBg = try { $Host.UI.RawUI.BackgroundColor } catch { $null }
                foreach ($info in $StreamResults.Information) {
                    $messageData = if ($info -is [System.Management.Automation.InformationRecord]) { $info.MessageData } else { $info }
                    if ($messageData -is [System.Management.Automation.HostInformationMessage]) {
                        $text = [string]$messageData.Message
                        $style = ""
                        try {
                            if ($null -ne $messageData.ForegroundColor -and $messageData.ForegroundColor -ne $defaultFg) {
                                $style += [System.Management.Automation.PSStyle]::MapForegroundColorToEscapeSequence($messageData.ForegroundColor)
                            }
                            if ($null -ne $messageData.BackgroundColor -and $messageData.BackgroundColor -ne $defaultBg) {
                                $style += [System.Management.Automation.PSStyle]::MapBackgroundColorToEscapeSequence($messageData.BackgroundColor)
                            }
                        } catch { $style = "" }
                        if ($style -and $text) { $text = "$style$text`e[0m" }
                        [void]$infoBuilder.Append($text)
                        if (-not $messageData.NoNewLine) { [void]$infoBuilder.Append("`n") }
                        if (-not [string]::IsNullOrWhiteSpace($messageData.Message)) { $infoCount++ }
                    } else {
                        $text = if ($null -ne $messageData) { $messageData.ToString() } else { $info.ToString() }
                        if (-not [string]::IsNullOrWhiteSpace($text)) {
                            [void]$infoBuilder.Append($text).Append("`n")
                            $infoCount++
                        }
                    }
                }
                # Leading blank lines only, never leading spaces (ASCII art,
                # indented listings keep their shape).
                $infoText = $infoBuilder.ToString().TrimStart("`r", "`n").TrimEnd()

                # Direct console writes — only present when something
                # bypassed the PowerShell stream system entirely
                # ([Console]::WriteLine etc.). On the happy path these
                # buffers stay empty and the section is omitted.
                #
                # Strip VT control sequences before surfacing. Reasons:
                #   * Write-Progress writes to Console.Out via SGR +
                #     cursor manipulation (e.g. CSI 7m for inverse, the
                #     bar fills with spaces inside CSI 7m...CSI 27m).
                #     Those bytes give the AI nothing useful — the
                #     visual bar doesn't translate to text — and clog
                #     responses with escape gibberish.
                #   * ConPTY can re-emit cursor / clear sequences when
                #     a previous Progress overlay hasn't been scrolled
                #     away by the next command, leaking into ConsoleOut
                #     of unrelated subsequent commands.
                # Strip pattern matches the SGR / cursor-control families
                # we actually see in practice (CSI Ps m, CSI Ps J, CSI
                # Ps K, CSI x;y H/f); not exhaustive across the whole
                # ECMA-48 spec but tight on what shows up in pwsh +
                # ConPTY output.
                $vtPattern = "`e\[[\d;]*[a-zA-Z]"

                # Strip ConsoleOut / ConsoleErr more aggressively than
                # just VT codes. Two cleanup passes:
                #
                #   1. Remove ECMA-48 control sequences (CSI, SGR,
                #      cursor moves, line clears).
                #   2. Collapse runs of spaces longer than 8 to a
                #      single space. Write-Progress draws its bar with
                #      80-column space-padded segments; a leftover
                #      Progress overlay leaking into the next command's
                #      ConsoleOut via ConPTY's redraw-on-next-write
                #      shows up as long horizontal-space runs that
                #      carry no useful information for the AI side.
                #      The collapse keeps incidental double-spaces in
                #      legitimate output untouched.
                #
                # If after stripping the result is whitespace only,
                # surface as empty so the section is omitted entirely
                # rather than rendering an empty header.
                # pwsh 7's "Minimal" Progress view writes each redraw to
                # Console.Out (not via cursor save/restore — the visible
                # console position is fixed by Win32 SetCursorPosition,
                # which doesn't go through our tee). The redraw bytes
                # captured to ConsoleOut form a highly recognizable
                # shape:
                #   \e[<sgr>;1m  <activity> [
                #   \e[7m  <status>  <padding>  \e[27m
                #   <padding>  ]  \e[0m
                # The reverse-video framing of the status (\e[7m...\e[27m)
                # combined with the bar's literal [ ... ] is distinctive
                # enough that no legitimate user output would coincidentally
                # match it. Strip these blocks BEFORE the generic VT-strip
                # so the inner SGR markers are still there to anchor on.
                $progressOverlayPattern = "`e\[\d+(?:;\d+)*m[^`e]*?\[`e\[7m[^`e]*?`e\[27m[^`e]*?\]`e\[0m"
                $cleanConsoleStream = {
                    param([string]$raw)
                    if (-not $raw) { return "" }
                    $stripped = $raw -replace $progressOverlayPattern, ""
                    $stripped = $stripped -replace $vtPattern, ""
                    # Apply carriage returns the way the terminal does: a
                    # spinner / counter redrawing one line with `r leaves
                    # only its last frame on screen, so keep only the text
                    # after the last `r of each line instead of every frame
                    # run together.
                    $stripped = (($stripped -split "`n") | ForEach-Object {
                        $line = $_.TrimEnd("`r")
                        $line.Substring($line.LastIndexOf("`r") + 1)
                    }) -join "`n"
                    $collapsed = $stripped -replace ' {8,}', '  '
                    $trimmed = $collapsed.TrimEnd("`r","`n", " ", "`t")
                    if ([string]::IsNullOrWhiteSpace($trimmed)) { return "" }
                    return $trimmed
                }
                $consoleOutText = if ($null -ne $StreamResults.ConsoleOut) {
                    & $cleanConsoleStream ([string]$StreamResults.ConsoleOut)
                } else { "" }
                $consoleErrText = if ($null -ne $StreamResults.ConsoleErr) {
                    & $cleanConsoleStream ([string]$StreamResults.ConsoleErr)
                } else { "" }

                # Host-UI-level Write/WriteLine (WhatIf messages,
                # $Host.UI.WriteLine direct calls). Captured by
                # TeePSHostUserInterface in Invoke-CommandWithAllStreams.
                # Same VT-strip rationale as ConsoleOut: the visible
                # console gets the colored render via the inner UI; the
                # AI side wants the plain text. Trim trailing
                # whitespace so the section doesn't end on dangling
                # blanks.
                #
                # Out-Host renders normal pipeline output by calling
                # $Host.UI.WriteLine internally — so without filtering,
                # every regular output line would appear twice (once in
                # pipelineText, once in this section). Filter
                # line-by-line: keep only HostWrite lines that don't
                # appear in any of the already-emitted sections. What
                # remains is the novel host-UI writes the streams /
                # Console-tee never saw — chiefly WhatIf messages from
                # ShouldProcess and direct $Host.UI.WriteLine calls.
                $hostWriteText = ""
                if ($null -ne $StreamResults.HostWrite) {
                    $hostRaw = ([string]$StreamResults.HostWrite -replace $vtPattern, "")
                    if ($hostRaw.Trim()) {
                        # Build a HashSet of lines that are already
                        # surfaced in another section. A line that
                        # exactly matches one of these is treated as a
                        # render-time duplicate and dropped from
                        # HostWrite.
                        # VT-strip both sides before comparison.
                        # pipelineText (and the other section sources)
                        # carries the cmdlet's own SGR codes from
                        # AnsiColors.* renders — Update-LinesInFile in
                        # particular emits coloured context / inserted
                        # / deleted lines. $hostRaw was already
                        # VT-stripped earlier in this method. Without
                        # also stripping the comparison set, the dedup
                        # mismatched on the ANSI runs and let the
                        # whole cmdlet output leak into the HOST.UI
                        # section as plain text duplicates.
                        $known = [System.Collections.Generic.HashSet[string]]::new(
                            [System.StringComparer]::Ordinal)
                        # Whitespace-collapsed parallel set: catches the
                        # Out-String vs Out-Host column-width drift on
                        # Format-Table / Format-Wide / Format-List.
                        # Out-String uses the IRawUserInterface buffer
                        # width (often 120) while Out-Host uses the
                        # actual visible terminal width, so the same
                        # row often ends up with one space difference
                        # in inter-column padding ("xxx   yyy" vs
                        # "xxx    yyy"). Exact-match and substring
                        # checks both miss it. Normalising whitespace
                        # runs to a single space catches these without
                        # affecting other dedup paths (legitimate
                        # host-UI lines that happen to normalise the
                        # same as a pipeline line are virtually
                        # impossible in practice).
                        #
                        # The same drift also moves where a too-long
                        # column is cut: Out-Host ends it one character
                        # earlier ("d8353d2a-b1…" vs "d8353d2a-b15…"). So
                        # a word that ends in the ellipsis is reduced to
                        # the ellipsis alone before comparing.
                        $ellipsisWord = '\S*' + [char]0x2026
                        $knownNorm = [System.Collections.Generic.HashSet[string]]::new(
                            [System.StringComparer]::Ordinal)
                        foreach ($src in @($pipelineText, $exceptionText, $infoText, $consoleOutText, $consoleErrText)) {
                            if (-not [string]::IsNullOrEmpty($src)) {
                                $srcStripped = $src -replace $vtPattern, ""
                                foreach ($line in $srcStripped -split "`r?`n") {
                                    $trimmed = $line.Trim()
                                    if ($trimmed) {
                                        [void]$known.Add($trimmed)
                                        [void]$knownNorm.Add((($trimmed -replace $ellipsisWord, [char]0x2026) -replace '\s+', ' '))
                                    }
                                }
                            }
                        }
                        $novel = @()
                        foreach ($line in $hostRaw -split "`r?`n") {
                            $trimmed = $line.Trim()
                            if (-not $trimmed) { continue }
                            if ($known.Contains($trimmed)) { continue }
                            $normalized = ($trimmed -replace $ellipsisWord, [char]0x2026) -replace '\s+', ' '
                            if ($knownNorm.Contains($normalized)) { continue }
                            # Check substring containment for partial
                            # matches: Out-Host renders ErrorRecord
                            # through a multi-line formatter so a
                            # single host-UI WriteLine carries the
                            # whole render block, while pipelineText
                            # only has the ErrorRecord's
                            # Exception.Message. Drop host-UI lines
                            # that are entirely inside a pipelineText
                            # line (or vice versa) to suppress this
                            # form of duplicate.
                            $isDup = $false
                            foreach ($k in $known) {
                                if ($k.Contains($trimmed) -or $trimmed.Contains($k)) {
                                    $isDup = $true; break
                                }
                            }
                            if (-not $isDup) { $novel += $trimmed }
                        }
                        $hostWriteText = ($novel -join "`n").Trim()
                    }
                }

                # Append PromptAI (Invoke-Claude/Invoke-GPT/Invoke-Gemini) output if available.
                try {
                    $aiResponse = [PromptAI.Cmdlets.AIStreamingCmdletBase]::LastResponse
                    if (-not [string]::IsNullOrEmpty($aiResponse)) {
                        if ($pipelineText) {
                            $pipelineText = $pipelineText + "`n" + $aiResponse.TrimEnd()
                        } else {
                            $pipelineText = $aiResponse.TrimEnd()
                        }
                        [PromptAI.Cmdlets.AIStreamingCmdletBase]::LastResponse = $null
                    }
                } catch { }

                # Calculate statistics.
                $errorCount += $StreamResults.Exception.Count
                # ParseErrors only exists on the pre-parse-gate return
                # shape (see Invoke-CommandWithAllStreams); executed
                # commands never carry the key.
                $parseErrorCount = if ($StreamResults.ContainsKey('ParseErrors')) {
                    $StreamResults.ParseErrors.Count
                } else {
                    0
                }
                $errorCount += $parseErrorCount
                # warningCount accumulates as we walked PipelineItems above
                # — Warning records arrive on stream 3 and merge into
                # pipelineStream via 3>&1, so they're counted there.
                $hasErrors = $errorCount -gt 0
                # LastExitReport is 0 when the invocation did not
                # surface a hidden native exit (see
                # Invoke-CommandWithAllStreams for the gating).
                $lastExitReport = if ($StreamResults.ContainsKey('LastExitReport')) {
                    [int]$StreamResults.LastExitReport
                } else {
                    0
                }

                # Truncate pipeline for status line
                # Split by newline, pipe character, and limit to 30 chars
                $pipelineSummary = ""
                if ($Pipeline) {
                    # Strip leading whitespace/newlines so a pipeline like
                    # "\nWrite-Host hi" doesn't become "..." (or empty when
                    # the pipeline is whitespace-only) on the status line.
                    $trimmedPipeline = $Pipeline.Trim()
                    # Split by newline first, take first non-empty line
                    $firstPart = ($trimmedPipeline -split "[\r\n]")[0].Trim()
                    # Split by pipe character, take first segment
                    $firstPart = ($firstPart -split "\|")[0].Trim()
                    # Truncate to 30 chars if needed
                    if ($firstPart.Length -gt 30) {
                        $pipelineSummary = $firstPart.Substring(0, 27) + "..."
                    } elseif ($firstPart.Length -lt $trimmedPipeline.Length) {
                        # Was truncated by newline or pipe
                        $pipelineSummary = $firstPart + "..."
                    } else {
                        $pipelineSummary = $firstPart
                    }
                }

                # Generate status line
                # ⚠ for a run with no PowerShell error whose native program
                # exited non-zero (LastExit): since its stderr lines are output
                # rather than errors, this is how a failed `git` or `dotnet`
                # shows — not as "✓ executed successfully". Not ✗: some
                # programs exit non-zero on success (robocopy, grep finding
                # nothing), so the code is reported for the AI to read.
                $nativeExitOnly = -not $hasErrors -and $lastExitReport -gt 0
                $statusIcon = if ($hasErrors) { "✗" } elseif ($nativeExitOnly) { "⚠" } else { "✓" }
                # Syntax errors get their own status text: "executed
                # with errors" would leave the AI unsure whether some
                # statements ran before the failure. NOT executed is
                # the whole point of the pre-parse gate — say it.
                $statusText = if ($StreamResults.ContainsKey('ExitRefused')) {
                    "NOT executed (exit refused)"
                } elseif ($StreamResults.ContainsKey('EditTextRefused')) {
                    "NOT executed (edit text refused)"
                } elseif ($parseErrorCount -gt 0) {
                    "NOT executed (syntax error)"
                } elseif ($hasErrors) {
                    "executed with errors"
                } elseif ($nativeExitOnly) {
                    "executed with a non-zero exit code"
                } else {
                    "executed successfully"
                }
                $durationText = "{0:F2}s" -f $Duration

                # Get window title (contains PID and name like "#12345 Cat")
                $windowTitle = $Host.UI.RawUI.WindowTitle

                $pipelineInfo = if ($pipelineSummary) { " | Pipeline: $pipelineSummary" } else { "" }
                # Zero-count tags (Errors: 0 / Warnings: 0 / Info: 0) are
                # silent on the happy path — a clean run produces a
                # shorter status line and a run with actual events
                # produces a line where every count listed is non-zero
                # by construction. This follows the same "omit what
                # equals zero" discipline the status line already uses
                # for `$pipelineInfo`.
                $errInfo     = if ($errorCount     -gt 0) { " | Errors: $errorCount" }       else { "" }
                $warnInfo    = if ($warningCount   -gt 0) { " | Warnings: $warningCount" }   else { "" }
                $infoInfo    = if ($infoCount      -gt 0) { " | Info: $infoCount" }          else { "" }
                # `LastExit: N` surfaces a native exe that returned
                # non-zero mid-pipeline when the pipeline overall
                # succeeded — the ✓ badge would otherwise silently
                # hide the non-zero exit. Positioned right after
                # Duration so it sits next to the exit-code domain
                # (Errors is about PS $Error stream, a separate axis).
                $lastExitInfo = if ($lastExitReport -gt 0) { " | LastExit: $lastExitReport" } else { "" }
                $statusLine = "$statusIcon Pipeline $statusText | Window: $windowTitle | Status: $Status$pipelineInfo | Duration: $durationText$lastExitInfo$errInfo$warnInfo$infoInfo | $LocationInfo"

                # Compose response. PipelineItems already interleaves
                # Output and Error in emit order, so the leading text
                # block reads chronologically — the AI can see at which
                # point in the run an error happened relative to the
                # surrounding output. Warnings, Information, and direct
                # console writes follow as separate sections only when
                # non-empty, so the simple-success path stays terse.
                $sections = @()
                # Syntax errors lead the response: nothing executed, so
                # every other section is empty by construction and the
                # AI's first read is the reason plus the exact
                # line/column of each error.
                if ($parseErrorCount -gt 0) {
                    $sections += if ($StreamResults.ContainsKey('ExitRefused')) { "=== EXIT REFUSED (command was NOT executed) ===" }
                        elseif ($StreamResults.ContainsKey('EditTextRefused')) { "=== EDIT TEXT REFUSED (command was NOT executed) ===" }
                        else { "=== SYNTAX ERRORS (command was NOT executed) ===" }
                    foreach ($pe in $StreamResults.ParseErrors) {
                        $sections += "Line $($pe.Extent.StartLineNumber), Col $($pe.Extent.StartColumnNumber): $($pe.Message) [$($pe.ErrorId)]"
                    }
                    $sections += ""
                }
                if ($pipelineText) {
                    $sections += $pipelineText
                    $sections += ""
                }

                # Exceptions (terminating throws) follow the chronological
                # block. Labelled because PowerShell distinguishes
                # terminating from non-terminating errors and the AI
                # reading the response benefits from the same distinction.
                if ($exceptionText) {
                    $sections += "=== EXCEPTIONS ==="
                    $sections += $exceptionText
                    $sections += ""
                }

                # Warning records now interleave inline in pipelineText
                # via the 3>&1 stream merge, so the dedicated
                # `=== WARNINGS ===` section is gone — the AI sees
                # `WARNING: msg` in its actual position relative to
                # surrounding output / errors / verbose / debug.
                if ($infoText) {
                    $sections += "=== INFO ==="
                    $sections += $infoText
                    $sections += ""
                }

                # Direct console writes (only present when something
                # bypassed the PowerShell stream system entirely). These
                # used to be invisible to the AI side; surfacing them
                # here closes the [Console]::Error.WriteLine gap.
                if ($consoleOutText) {
                    $sections += "=== CONSOLE.OUT (direct) ==="
                    $sections += $consoleOutText
                    $sections += ""
                }
                if ($consoleErrText) {
                    $sections += "=== CONSOLE.ERR (direct) ==="
                    $sections += $consoleErrText
                    $sections += ""
                }
                # Host UI Write/WriteLine (WhatIf, $Host.UI.WriteLine).
                # Empty on the happy path (no ShouldProcess, no direct
                # host-UI write); section omitted then.
                if ($hostWriteText) {
                    $sections += "=== HOST.UI (direct) ==="
                    $sections += $hostWriteText
                    $sections += ""
                }

                if ($sections.Count -eq 0) {
                    return $statusLine
                }
                return $statusLine + "`n`n" + (($sections -join "`n").TrimEnd())
            }

            # Result for a pipeline whose try-body never produced output:
            # it was stopped (cancel / Ctrl+C) or ran `exit`. Shaped like a
            # normal status line so it reads as that pipeline's result —
            # the old bare "Command execution completed" claimed success
            # and, when delivered alongside a later command's response,
            # could not be tied to the pipeline it belonged to.
            function Format-McpInterruptedOutput {
                param([string]$Pipeline)
                $firstLine = (($Pipeline.Trim() -split "[\r\n]")[0] -split "\|")[0].Trim()
                $summary = if ($firstLine.Length -gt 30) { $firstLine.Substring(0, 27) + "..." }
                           elseif ($firstLine.Length -lt $Pipeline.Trim().Length) { $firstLine + "..." }
                           else { $firstLine }
                $location = try { "Location [$((Get-Location).Provider.Name)]: $((Get-Location).Path)" } catch { "" }
                "⚠ Pipeline interrupted before completion (cancel, Ctrl+C, or exit) | Window: $($Host.UI.RawUI.WindowTitle) | Pipeline: $summary | $location"
            }

            # ===== Main Event Processing =====

            # Handle execute command (atomic read-and-clear)
            $cmdSlot = [PowerShell.MCP.Services.McpServerHost]::ConsumeCommand()
            $cmd = $cmdSlot.Command
            if ($cmd) {
                # Inject variables if provided (set before pipeline execution
                # to bypass the parser) — into the sandbox's script scope, where
                # the command runs, after clearing the previous call's slots.
                $cmdVariables = $cmdSlot.Variables
                & (Get-McpSandbox) {
                    param($McpVars)
                    Remove-Variable -Name var1, var2, var3, var4, var5, var6, var7, var8 -Scope Script -ErrorAction SilentlyContinue
                    if ($McpVars) {
                        foreach ($McpKvp in $McpVars.GetEnumerator()) {
                            Set-Variable -Name $McpKvp.Key -Value $McpKvp.Value -Scope Script
                        }
                    }
                } $cmdVariables

                # Scope warning, decided here where the live session is
                # visible. The command runs in a child scope, so a plain
                # `$x = …` dies with the call and only `$script:x` survives.
                # Rather than warn at every local assignment (almost always a
                # harmless temporary), remember per console which names were
                # assigned locally, and warn when a later command READS a name
                # that does not exist now: "assigned without $script: earlier"
                # if it is remembered, "not defined in this console" otherwise.
                # The existence check runs inside the sandbox (see
                # Get-McpSandbox), where the command will run: it sees the
                # injected var1…varN, the sandbox's script scope where
                # `$script:` assignments land, and the global scope the user
                # types into — so a variable that exists by any route is never
                # reported, and nothing of this engine's own is visible.
                # The analysis itself is C# (ScopeAnalyzer, on the AST).
                function Get-McpScopeWarning {
                    param([string]$McpCommand)
                    if (-not $script:McpLocalAssigned) {
                        $script:McpLocalAssigned = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
                    }
                    $mcpScope = [PowerShell.MCP.Services.ScopeAnalyzer]::Analyze($McpCommand)
                    # No named variables in this block: a parameter or loop
                    # variable here would exist at the moment of the check and
                    # vouch for an AI read of the same name.
                    $mcpMissing = @(& (Get-McpSandbox) {
                        $args[0] | Where-Object { -not (Get-Variable -Name ([WildcardPattern]::Escape($_)) -ErrorAction SilentlyContinue) }
                    } $mcpScope.UnboundReads)
                    $mcpStale = [System.Collections.Generic.List[string]]::new()
                    $mcpUndefined = [System.Collections.Generic.List[string]]::new()
                    foreach ($mcpName in $mcpMissing) {
                        if ($script:McpLocalAssigned.Contains($mcpName)) { $mcpStale.Add($mcpName) } else { $mcpUndefined.Add($mcpName) }
                    }
                    foreach ($mcpName in $mcpScope.ScopeAssigned) { [void]$script:McpLocalAssigned.Remove($mcpName) }
                    foreach ($mcpName in $mcpScope.LocalAssigned) { [void]$script:McpLocalAssigned.Add($mcpName) }
                    [PowerShell.MCP.Services.ScopeAnalyzer]::FormatWarning($mcpStale, $mcpUndefined)
                }
                $mcpScopeWarning = try { Get-McpScopeWarning -McpCommand $cmd } catch { $null }

                $mcpOutput = $null
                try {
                    # Add to PSReadLine history (best-effort, before command display)
                    if ($IsWindows -and ($cmd -split "`n").Count -le 2) { try { [Microsoft.PowerShell.PSConsoleReadLine]::AddToHistory($cmd) } catch {} }

                    # Display command in console
                    [Console]::WriteLine()
                    try {
                        $global:McpEngineRenderingPrompt = $true
                        try { $promptText = & { prompt } } finally { $global:McpEngineRenderingPrompt = $false }
                        # The prompt as the prompt function returns it: the
                        # default already ends in "> ", and a themed one
                        # (❯, or a ">" followed by a colour reset) must not
                        # get a second one (#64).
                        $promptText = $promptText -join ''
                        [Console]::Write($(if ($promptText) { $promptText } else { 'PS> ' }))
                    }
                    catch {
                        [Console]::Write("PS $((Get-Location).Path)> ")
                    }

                    $isMultiLine = $cmd.Contains("`n") -or $cmd.Contains("`r")
                    if ($isMultiLine) {
                        [Console]::WriteLine()
                    }

                    Write-ColoredCommand $cmd

                    # Clear PromptAI output before execution
                    try { [PromptAI.Cmdlets.AIStreamingCmdletBase]::LastResponse = $null } catch { }

                    # Execute command with hybrid stream capture. The
                    # capture function wires `... 2>&1 | Tee-Object |
                    # Out-Host` internally, which means each output and
                    # error item already streamed to the visible console
                    # in real time (ErrorRecord: red+cyan, plain output:
                    # default formatter), and Warning / Information were
                    # auto-rendered by the host's stream-3 / stream-6
                    # writers (yellow / Write-Host's chosen color)
                    # alongside. So the post-execute Out-Default + manual
                    # Write-Host re-render that used to live here would
                    # duplicate the visible-console output line-for-line
                    # — removed.
                    # Marks for StallWatch: how far the engine got, should a
                    # console not come back to its prompt after a cancel.
                    try { [PowerShell.MCP.Services.StallWatch]::Mark('command started') } catch {}
                    $streamResults = Invoke-CommandWithAllStreams -Command $cmd
                    try { [PowerShell.MCP.Services.StallWatch]::Mark('command returned') } catch {}

                    # Get duration from C# ExecutionState (managed by WaitForResult)
                    $duration = [PowerShell.MCP.Services.ExecutionState]::ElapsedSeconds

                    # Render terminating-exception messages (the catch
                    # path inside Invoke-CommandWithAllStreams swallowed
                    # them so they didn't reach the streaming Out-Host).
                    # Non-terminating errors went through 2>&1 already
                    # and are visible — they don't need a second pass.
                    if ($streamResults.Exception -and $streamResults.Exception.Count -gt 0) {
                        foreach ($ex in $streamResults.Exception) {
                            if ($ex -is [System.Management.Automation.ErrorRecord]) {
                                Write-Host $ex.Exception.Message -ForegroundColor Red
                            } else {
                                Write-Host $ex.ToString() -ForegroundColor Red
                            }
                        }
                    }

                    # Render parse errors on the visible console the way
                    # an interactive session would: the mistyped command
                    # is already echoed above, its parse errors follow
                    # in red, and nothing executed. The echo is kept
                    # deliberately — the console must show what the AI
                    # attempted, including its failures.
                    if ($streamResults.ContainsKey('ParseErrors') -and $streamResults.ParseErrors.Count -gt 0) {
                        $peLabel = if ($streamResults.ContainsKey('ExitRefused') -or $streamResults.ContainsKey('EditTextRefused')) { 'Refused' } else { 'ParserError' }
                        foreach ($pe in $streamResults.ParseErrors) {
                            Write-Host "$peLabel (Line $($pe.Extent.StartLineNumber), Col $($pe.Extent.StartColumnNumber)): $($pe.Message)" -ForegroundColor Red
                        }
                    }

                    # Get current location info
                    $currentLocation = @{
                        drive = (Get-Location).Drive.Name + ":"
                        currentPath = (Get-Location).Path
                        provider = (Get-Location).Provider.Name
                    }

                    $locationInfo = "Location [$($currentLocation.provider)]: $($currentLocation.currentPath)"

                    # Generate MCP formatted output with duration
                    $mcpOutput = Format-McpOutput -StreamResults $streamResults -LocationInfo $locationInfo -Duration $duration -Pipeline $cmd
                    # Scope warning last, after the output it explains. Not for
                    # a command refused before running (syntax error, exit,
                    # edit text): nothing was read, so "reads as $null" is false.
                    $mcpNotExecuted = $streamResults.ContainsKey('ParseErrors') -and $streamResults.ParseErrors.Count -gt 0
                    if ($mcpScopeWarning -and -not $mcpNotExecuted) { $mcpOutput = $mcpOutput + "`n`n" + $mcpScopeWarning }
                }
                catch {
                    $errorMessage = "Command execution failed: $($_.Exception.Message)"
                    Write-Host $errorMessage -ForegroundColor Red
                    $mcpOutput = $errorMessage
                }
                finally {
                    # Render the visible-console post-prompt LAST so it
                    # always appears below any error message that the
                    # try-body's exception render or the outer catch
                    # wrote. Pre-fix, the post-prompt was rendered inside
                    # the try BEFORE Format-McpOutput; if Format-McpOutput
                    # (or any preceding step) threw, the catch's
                    # `Write-Host error -Red` ended up to the right of
                    # the already-written prompt, producing
                    # "PS C:\tmp> ERROR MESSAGE" with no fresh prompt
                    # below. Triple fallback: prompt() → Get-Location →
                    # bare "PS> " keeps the line correct even if both
                    # earlier paths threw on this iteration.
                    try {
                        $global:McpEngineRenderingPrompt = $true
                        try { $promptText = & { prompt } } finally { $global:McpEngineRenderingPrompt = $false }
                        # Force cursor to col 0 of a fresh line before
                        # writing the prompt. Out-Host's flush of the
                        # last pipeline item can leave the cursor at a
                        # non-zero column (especially after recent
                        # changes that increased polling-engine activity
                        # — $PWD probes during the pipeline, etc.); a
                        # prompt written at that position appears glued
                        # to the AI's last output line and PSReadLine
                        # then anchors user input there.
                        # Not CursorLeft on Linux/macOS: there it reads the
                        # terminal's reply from the keyboard input and, after
                        # a cancel, waited for it until a key was pressed.
                        # An interrupted command ($mcpOutput still null) may have
                        # left a native program's prompt mid-line on the terminal
                        # itself (sudo writes to /dev/tty), where no tee saw it.
                        $mcpMidLine = if ($IsWindows) { [Console]::CursorLeft -gt 0 } else { $null -eq $mcpOutput -or -not [PowerShell.MCP.Services.TeeTextWriter]::AtLineStart }
                        if ($mcpMidLine) { [Console]::WriteLine() }
                        # On Windows PSReadLine writes the prompt itself, on this line: its
                        # ReadLine is still the one that began before the AI's command, and
                        # it keeps where its prompt ended and what the user had typed. With
                        # the prompt written here instead, a line typed before the command
                        # was not drawn again once the prompt changed length (a cd), and the
                        # next key drew it at the old prompt's column, over the new prompt —
                        # text the user could not see, which close_console then reported as
                        # typed (2026-12-02). InvokePrompt draws the prompt, notes where it
                        # ends and draws the typed text after it. Elsewhere (no PSReadLine)
                        # and if it fails, the prompt is written as before.
                        $mcpDrawn = $false
                        if ($IsWindows -and (Get-Module PSReadLine)) {
                            try {
                                $global:McpEngineRenderingPrompt = $true
                                try { [Microsoft.PowerShell.PSConsoleReadLine]::InvokePrompt($null, [Console]::CursorTop); $mcpDrawn = $true }
                                finally { $global:McpEngineRenderingPrompt = $false }
                            } catch { }
                        }
                        if (-not $mcpDrawn) { $promptText = $promptText -join ''; [Console]::Write($(if ($promptText) { $promptText } else { 'PS> ' })) }
                    }
                    catch {
                        try {
                            if (-not $IsWindows -or [Console]::CursorLeft -gt 0) { [Console]::WriteLine() }
                            [Console]::Write("PS $((Get-Location).Path)> ")
                        } catch { [Console]::Write("PS> ") }
                    }
                    try { [PowerShell.MCP.Services.StallWatch]::Mark('prompt drawn') } catch {}

                    # Refresh AI cwd cache so the pipe server's post-execution
                    # cwd snapshot reflects any Set-Location the pipeline did.
                    # The 100ms timer Action only fires when runspace is idle,
                    # so the pre-pipeline tick's cached value is stale here.
                    # Same for the title the status line shows, which the
                    # command may have set.
                    try { [PowerShell.MCP.Services.ExecutionState]::SetCurrentAiCwd($PWD.Path) } catch {}
                    try { [PowerShell.MCP.Services.ConsoleTitle]::Remember($Host.UI.RawUI.WindowTitle) } catch {}

                    # Ensure NotifyResultReady is always called, even if exit or other terminating statements were executed
                    if ($null -eq $mcpOutput) {
                        $mcpOutput = try { Format-McpInterruptedOutput -Pipeline $cmd } catch { "⚠ Pipeline interrupted before completion (cancel, Ctrl+C, or exit)" }
                    }
                    [PowerShell.MCP.Services.PowerShellCommunication]::NotifyResultReady($mcpOutput)
                    try { [PowerShell.MCP.Services.StallWatch]::Mark('result sent') } catch {}
                }
            }

            # Handle silent execute command (atomic read-and-clear)
            $silentCmd = [PowerShell.MCP.Services.McpServerHost]::ConsumeSilentCommand()
            if ($silentCmd) {

                $mcpOutput = $null
                try {
                    # Clear PromptAI output before execution
                    try { [PromptAI.Cmdlets.AIStreamingCmdletBase]::LastResponse = $null } catch { }

                    # Execute command with stream capture in silent
                    # mode so the result lands in $streamResults but
                    # nothing goes to the user's terminal.
                    # Timed here: ExecutionState's stopwatch is the last AI
                    # command's (SetBusy starts it; a silent command never
                    # does), so get_current_location reported that command's
                    # duration (seen 2026-11-19: 25.28s after a Start-Sleep 25).
                    $silentWatch = [System.Diagnostics.Stopwatch]::StartNew()
                    $streamResults = Invoke-CommandWithAllStreams -Command $silentCmd -Silent
                    $duration = $silentWatch.Elapsed.TotalSeconds

                    # Get current location info
                    $currentLocation = @{
                        drive = (Get-Location).Drive.Name + ":"
                        currentPath = (Get-Location).Path
                        provider = (Get-Location).Provider.Name
                    }

                    $locationInfo = "Location [$($currentLocation.provider)]: $($currentLocation.currentPath)"

                    # Generate MCP formatted output with duration
                    $mcpOutput = Format-McpOutput -StreamResults $streamResults -LocationInfo $locationInfo -Duration $duration -Pipeline $silentCmd
                }
                catch {
                    $currentLocation = @{
                        drive = (Get-Location).Drive.Name + ":"
                        currentPath = (Get-Location).Path
                        provider = (Get-Location).Provider.Name
                    }

                    $locationInfo = "Location [$($currentLocation.provider)]: $($currentLocation.currentPath)"
                    $errorMessage = "Error: $($_.Exception.Message)"
                    $mcpOutput = $locationInfo + "`n" + $errorMessage
                }
                finally {
                    # Refresh AI cwd cache (silent commands can also Set-Location)
                    # and the remembered title (set_window_title is a silent command)
                    try { [PowerShell.MCP.Services.ExecutionState]::SetCurrentAiCwd($PWD.Path) } catch {}
                    try { [PowerShell.MCP.Services.ConsoleTitle]::Remember($Host.UI.RawUI.WindowTitle) } catch {}

                    # Ensure NotifyResultReady is always called, even if exit or other terminating statements were executed
                    if ($null -eq $mcpOutput) {
                        $mcpOutput = try { Format-McpInterruptedOutput -Pipeline $silentCmd } catch { "⚠ Pipeline interrupted before completion (cancel, Ctrl+C, or exit)" }
                    }
                    [PowerShell.MCP.Services.PowerShellCommunication]::NotifySilentResultReady($mcpOutput)
                    try { [PowerShell.MCP.Services.StallWatch]::Mark('silent result sent') } catch {}
                }
            }
            } finally {
                # Restart one-shot timer for next poll
                # (prevents event accumulation when the main runspace is busy with a user command)
                $global:McpTimer.Start()
                # Only for a tick that ran something: every idle tick would
                # push the marks that matter out of StallWatch's 32.
                if ($cmd -or $silentCmd) { try { [PowerShell.MCP.Services.StallWatch]::Mark('tick ended, timer restarted') } catch {} }
            }
        } | Out-Null
    $global:McpTimer.Start()
}
