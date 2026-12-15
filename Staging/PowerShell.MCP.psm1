# PowerShell.MCP Module Script
# Provides automatic cleanup when Remove-Module is executed


# On Linux/macOS, PSReadLine interferes with timer events.
# Remove it and replace with a custom PSConsoleHostReadLine that polls
# Console.KeyAvailable instead of blocking on Console.ReadLine().
# This allows the MCP timer event action block to run between input polls.
if (-not $IsWindows) {
    Remove-Module PSReadLine -ErrorAction SilentlyContinue

    function global:PSConsoleHostReadLine {
        $line = [System.Text.StringBuilder]::new()
        # Publish the in-progress line so the idle-reap tick can tell that the user
        # is mid-typing and keep this console open (#53). PSReadLine's GetBufferState
        # serves that role on Windows, but PSReadLine is removed here — without this
        # the reap tick sees an empty prompt and closes a console the user is
        # actively typing in. StringBuilder is a reference type, so the engine
        # observes edits live; cleared on exit so a submitted or cancelled line is
        # not mistaken for text still pending at the prompt.
        $global:McpTypedBuffer = $line
        try {
            while ($true) {
                if ([Console]::KeyAvailable) {
                    $key = [Console]::ReadKey($true)
                    switch ($key.Key) {
                        'Enter' {
                            [Console]::WriteLine()
                            return $line.ToString()
                        }
                        'Backspace' {
                            if ($line.Length -gt 0) {
                                $line.Length--
                                [Console]::Write("`b `b")
                            }
                        }
                        default {
                            # Ctrl+C: cancel current line
                            if ($key.Key -eq 'C' -and ($key.Modifiers -band [ConsoleModifiers]::Control)) {
                                [Console]::WriteLine("^C")
                                return ""
                            }
                            if ($key.KeyChar -ge ' ') {
                                $line.Append($key.KeyChar) | Out-Null
                                [Console]::Write($key.KeyChar)
                            }
                        }
                    }
                } else {
                    # No input available - sleep briefly.
                    # PowerShell processes the event queue between pipeline statements,
                    # so the MCP timer action block can run during this Sleep.
                    Start-Sleep -Milliseconds 50
                }
            }
        }
        finally {
            $global:McpTypedBuffer = $null
        }
    }
}

# Applies the proxy-flag parameters of Add-PwshMcp to the arguments an entry
# already has. A parameter that was not given leaves its
# flag as it is, so a re-registration after an update keeps what the user set
# earlier. -ConsoleLaunch Auto removes the option (auto is the default), and
# -NoProfile:$false removes its flag, and -RequireAgentId:$false replaces
# --require-agent-id with --shared-consoles. Other arguments are kept in order.
# Module-private; the tests dot-source it alongside the cmdlets.
function Set-ProxyArgument {
    param(
        [string[]]$Arguments,
        [System.Collections.IDictionary]$BoundParameters
    )

    $result = [System.Collections.Generic.List[string]]::new()
    foreach ($argument in @($Arguments)) { if ($argument) { $result.Add($argument) } }

    if ($BoundParameters.Keys -contains 'ConsoleLaunch') {
        for ($i = $result.Count - 1; $i -ge 0; $i--) {
            if ($result[$i] -like '--console-launch=*') {
                $result.RemoveAt($i)
            }
            elseif ($result[$i] -eq '--console-launch') {
                # Its value, when there is one, follows it.
                if ($i + 1 -lt $result.Count -and $result[$i + 1] -notlike '--*') { $result.RemoveAt($i + 1) }
                $result.RemoveAt($i)
            }
        }
        $mode = ([string]$BoundParameters['ConsoleLaunch']).ToLowerInvariant()
        if ($mode -ne 'auto') {
            $result.Add('--console-launch')
            $result.Add($mode)
        }
    }

    if ($BoundParameters.Keys -contains 'NoProfile') {
        # Any case, as the proxy reads it: List.Contains would miss a
        # --No-Profile already there and add a second one.
        $present = $result -contains '--no-profile'
        if ($BoundParameters['NoProfile'] -and -not $present) { $result.Add('--no-profile') }
        elseif (-not $BoundParameters['NoProfile']) { [void]$result.RemoveAll({ param($a) $a -eq '--no-profile' }) }
    }

    # One of the two is always written: -RequireAgentId:$false writes
    # --shared-consoles rather than just removing --require-agent-id, so that
    # an entry with neither is one whose user never chose, and gets the default.
    if ($BoundParameters.Keys -contains 'RequireAgentId') {
        $want, $drop = if ($BoundParameters['RequireAgentId']) { '--require-agent-id', '--shared-consoles' } else { '--shared-consoles', '--require-agent-id' }
        [void]$result.RemoveAll({ param($a) $a -eq $drop }.GetNewClosure())
        if ($result -notcontains $want) { $result.Add($want) }
    }

    # The comma keeps a one-element or empty list an array for the caller.
    return , [string[]]$result.ToArray()
}

# Where Claude Desktop reads claude_desktop_config.json. Module-private; the
# tests dot-source it alongside Add-ClaudeDesktopEntry.
function Get-ClaudeDesktopConfigPath {
    $fileName = 'claude_desktop_config.json'
    if ($IsMacOS) { return Join-Path $HOME 'Library/Application Support/Claude' $fileName }
    if ($IsLinux) { return Join-Path $HOME '.config/Claude' $fileName }
    if (-not $IsWindows) { throw 'Unsupported platform.' }

    # The Store (MSIX) version from 3.1623 on keeps its data in
    # %LOCALAPPDATA%\Claude-Data\<package family name in lower case>. It moves
    # it there from the package's LocalCache on the first launch after the
    # update, and the old folder is gone afterwards (#60). Checked first: older
    # files may be left behind in the places below, which that version no
    # longer reads. More than one such folder is not expected; if there is,
    # the one that already has the file wins, then the most recently written.
    $dataFolders = @(Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Claude-Data') -Directory -Filter 'claude_*' -ErrorAction SilentlyContinue)
    if ($dataFolders.Count) {
        $withFile = @($dataFolders | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName $fileName) })
        $candidates = if ($withFile.Count) { $withFile } else { $dataFolders }
        $folder = $candidates | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        return Join-Path $folder.FullName $fileName
    }

    # Store versions before 3.1623: %APPDATA% virtualized into the package's
    # LocalCache. A version updated but not launched since is also here; its
    # first launch moves the file along with the rest. Virtualization reads the
    # LocalCache copy when there is one and the real %APPDATA% file otherwise,
    # so a config that lives in %APPDATA%\Claude (and none in LocalCache) is
    # the one the app reads: write there. A new LocalCache file would shadow
    # it, and the app would lose every other server (#62).
    $appDataFile = Join-Path $env:APPDATA 'Claude' $fileName
    $package = Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Packages') -Directory -Filter 'Claude_*' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($package) {
        $localCacheFile = Join-Path $package.FullName 'LocalCache\Roaming\Claude' $fileName
        if (-not (Test-Path -LiteralPath $localCacheFile) -and (Test-Path -LiteralPath $appDataFile)) { return $appDataFile }
        return $localCacheFile
    }

    return $appDataFile
}

# Add-PwshMcp ClaudeDesktop: adds or updates the "pwsh" entry in Claude
# Desktop's claude_desktop_config.json. What it does is told in Add-PwshMcp's
# help. Module-private; the tests dot-source it.
function Add-ClaudeDesktopEntry {
    [CmdletBinding()]
    param(
        [ValidateSet('Auto', 'Handoff', 'Minimized')]
        [string]$ConsoleLaunch,

        [switch]$NoProfile,

        [switch]$RequireAgentId,

        [string]$ConfigPath
    )

    $serverName = 'pwsh'
    $legacyName = 'PowerShell'
    $command = Get-MCPProxyPath
    $flags = @{}
    foreach ($key in $PSBoundParameters.Keys) { $flags[$key] = $PSBoundParameters[$key] }

    $configPath = if ($ConfigPath) {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ConfigPath)
    }
    else {
        Get-ClaudeDesktopConfigPath
    }

    # Read the whole file first and touch nothing unless it parses: a file this
    # cmdlet cannot understand is left exactly as it is, never replaced with a
    # fresh one that would drop the user's other servers and settings.
    $config = [ordered]@{}
    if (Test-Path -LiteralPath $configPath) {
        try {
            $raw = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 -ErrorAction Stop
            if (-not [string]::IsNullOrWhiteSpace($raw)) {
                $config = $raw | ConvertFrom-Json -AsHashtable -ErrorAction Stop
            }
            if ($config -isnot [System.Collections.IDictionary] -or
                ($config.Contains('mcpServers') -and $config['mcpServers'] -isnot [System.Collections.IDictionary])) {
                throw 'it is not a JSON object with an "mcpServers" object'
            }
        }
        catch {
            Write-Error ("Could not read $configPath as a Claude Desktop config, so it was left unchanged ($($_.Exception.Message)). " +
                "Fix the file, or add this under ""mcpServers"" by hand: ""$serverName"": { ""command"": $($command | ConvertTo-Json) }")
            return
        }
    }

    if (-not $config.Contains('mcpServers')) {
        $config['mcpServers'] = [ordered]@{}
    }
    $servers = $config['mcpServers']

    # Migrate legacy "PowerShell" entry if it points to PowerShell.MCP.Proxy.
    # With no "pwsh" entry beside it, it becomes the "pwsh" entry, keeping its
    # "args" and "env" as an update of "pwsh" would.
    $legacyEntry = $servers[$legacyName]
    if ($legacyEntry -is [System.Collections.IDictionary] -and $legacyEntry['command'] -match 'PowerShell\.MCP\.Proxy') {
        $servers.Remove($legacyName)
        if (-not $servers.Contains($serverName)) { $servers[$serverName] = $legacyEntry }
        Write-Host "Removed legacy '$legacyName' entry." -ForegroundColor DarkYellow
    }

    # Update the command in place rather than replacing the entry. An entry the
    # user had configured also carries "args" (proxy flags such as
    # --no-profile) and "env" (settings such as POWERSHELL_MCP_TIMEOUT_CEILING);
    # assigning a fresh @{ command = ... } over it dropped both, silently, and
    # the loss only showed up later as a flag that had stopped taking effect.
    if ($servers.Contains($serverName)) {
        $action = 'Updated'
        $entry = $servers[$serverName]
        if ($entry -isnot [System.Collections.IDictionary]) { $entry = [ordered]@{} }
    }
    else {
        $action = 'Added'
        $entry = [ordered]@{}
    }

    # Claude Desktop serves all its conversations from one proxy, and its calls
    # do not say which conversation they come from: without --require-agent-id
    # every conversation shares the same consoles. An entry whose user has not
    # chosen (neither that flag nor --shared-consoles) gets it, a new one and
    # one from an earlier version alike; a choice made is kept.
    $chosen = @($entry['args']) | Where-Object { $_ -in '--require-agent-id', '--shared-consoles' }
    $defaulted = -not $flags.ContainsKey('RequireAgentId') -and -not $chosen
    if ($defaulted) { $flags['RequireAgentId'] = $true }

    $entry['command'] = $command
    if ($flags.ContainsKey('ConsoleLaunch') -or $flags.ContainsKey('NoProfile') -or $flags.ContainsKey('RequireAgentId')) {
        $proxyArgs = Set-ProxyArgument -Arguments @($entry['args']) -BoundParameters $flags
        if ($proxyArgs.Count) { $entry['args'] = $proxyArgs } else { $entry.Remove('args') }
    }
    $servers[$serverName] = $entry

    # Write beside the target and move over it, so an interrupted write cannot
    # leave the file half-written. -Depth 100: the file also holds the app's own
    # preferences, and ConvertTo-Json cuts anything deeper than its depth down
    # to a string.
    $temporary = $null
    try {
        New-Item -ItemType Directory -Path (Split-Path $configPath -Parent) -Force | Out-Null
        $temporary = "$configPath.$([System.IO.Path]::GetRandomFileName()).tmp"
        [System.IO.File]::WriteAllText($temporary, ($config | ConvertTo-Json -Depth 100), [System.Text.UTF8Encoding]::new($false))
        [System.IO.File]::Move($temporary, $configPath, $true)
    }
    catch {
        if ($temporary -and (Test-Path -LiteralPath $temporary)) { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue }
        Write-Error "Could not update ${configPath}: $($_.Exception.Message)"
        return
    }

    Write-Host "$action '$serverName' in $configPath" -ForegroundColor Green
    Write-Host "  command: $command" -ForegroundColor Gray
    if ($entry['args']) {
        Write-Host "  args: $($entry['args'] -join ' ')" -ForegroundColor Gray
    }
    if ($entry['env']) {
        $pairs = foreach ($key in $entry['env'].Keys) { "$key=$($entry['env'][$key])" }
        Write-Host "  env: $($pairs -join ', ')" -ForegroundColor Gray
    }
    if ($defaulted -and $action -eq 'Updated') {
        # The one change the user did not ask for: say what it is and how to undo it.
        Write-Host "  Each conversation now gets its own consoles. To share them between conversations as before:" -ForegroundColor Gray
        Write-Host "    Add-PwshMcp ClaudeDesktop -RequireAgentId:`$false" -ForegroundColor Gray
    }

    # Both paths need the restart: an updated entry is the case where the point
    # of registering was to move Claude Desktop onto a newly installed proxy.
    Write-Host "Restart Claude Desktop to apply changes." -ForegroundColor Yellow
}

# Asks Add-PwshMcp ClaudeCode's question about the built-in shell tools.
# Returns 'Disable' or 'Keep', or 'CannotAsk' when no one can answer. A
# module-private function rather than inline so tests can stand in for the
# prompt.
function Read-BuiltInShellToolsChoice {
    param([string]$SettingsPath)

    # Run by an AI through the pwsh MCP server: the prompt appears in the
    # console the user shares, the AI is told the command is awaiting input,
    # and the user answers. That keeps the decision with the user.
    $viaMcp = try { [PowerShell.MCP.Services.ExecutionState]::Status -eq 'busy' } catch { $false }
    $interactive = [Environment]::UserInteractive -and
        -not [Console]::IsInputRedirected -and
        -not ([Environment]::GetCommandLineArgs() | Where-Object { $_ -match '^-noni' })
    if (-not $viaMcp -and -not $interactive) { return 'CannotAsk' }

    $caption = "Disable Claude Code's built-in Bash and PowerShell tools? (recommended)"
    $message = @"
Claude Code can also run commands in hidden shells of its own (its built-in Bash
and PowerShell tools), where you cannot see them. Disabling those makes it run
every command in the pwsh console instead.

This adds "Bash" and "PowerShell" to permissions.deny in
  $SettingsPath
If the pwsh MCP server ever fails to start, Claude Code will have no shell until
you remove them again.
"@
    $choices = [System.Collections.ObjectModel.Collection[System.Management.Automation.Host.ChoiceDescription]]@(
        [System.Management.Automation.Host.ChoiceDescription]::new('&Yes', 'Recommended: disable the built-in shell tools, so every command runs where you can see it.')
        [System.Management.Automation.Host.ChoiceDescription]::new('&No', 'Keep them enabled.')
    )
    try {
        # Yes is the default, as recommended: the user ran this cmdlet and
        # reads the question before pressing Enter, and the change is undone
        # by removing the two entries again (said above and after).
        $answer = $Host.UI.PromptForChoice($caption, $message, $choices, 0)
    }
    catch {
        # A host that cannot prompt after all.
        return 'CannotAsk'
    }
    if ($answer -eq 0) { 'Disable' } else { 'Keep' }
}

# Add-PwshMcp ClaudeCode: adds or updates the user-scope "pwsh" entry of
# Claude Code through the claude CLI, then offers to disable the built-in
# shell tools. What it does is told in Add-PwshMcp's help. Module-private; the
# tests dot-source it.
function Add-ClaudeCodeEntry {
    [CmdletBinding(DefaultParameterSetName = 'Ask')]
    param(
        [Parameter(ParameterSetName = 'Disable')]
        [switch]$DisableBuiltInShellTools,

        [Parameter(ParameterSetName = 'Keep')]
        [switch]$KeepBuiltInShellTools,

        [ValidateSet('Auto', 'Handoff', 'Minimized')]
        [string]$ConsoleLaunch,

        [switch]$NoProfile
    )

    if (-not (Get-Command claude -ErrorAction SilentlyContinue)) {
        Write-Error "Claude Code CLI ('claude') not found. Install it first: https://docs.anthropic.com/en/docs/claude-code"
        return
    }

    $serverName = 'pwsh'
    $legacyName = 'PowerShell'
    $proxyPath = Get-MCPProxyPath

    # 'claude mcp get' reports only the entry that wins for the current directory
    # (local, then project, then user), so inside a project with an entry of its
    # own the user-scope entry this cmdlet manages is hidden. Asked from an empty
    # directory it reports the user-scope entry itself. ('mcp get' takes no -s
    # switch: passing one fails with "unknown option", which is why the legacy
    # migration below never used to run.)
    $neutralDirectory = Join-Path ([System.IO.Path]::GetTempPath()) 'PowerShell.MCP.Register'

    function ConvertFrom-McpGetOutput([object[]]$Output) {
        $entry = [pscustomobject]@{ Scope = $null; Command = $null; Args = @(); Env = @() }
        $inEnvironment = $false
        foreach ($item in $Output) {
            $line = [string]$item
            if ($inEnvironment) {
                if ($line -match '^\s{4}(\S[^=]*=.*)$') { $entry.Env += $Matches[1]; continue }
                $inEnvironment = $false
            }
            if ($line -match '^\s*Scope:\s*(\w+)') { $entry.Scope = $Matches[1] }
            elseif ($line -match '^\s*Command:\s*(\S.*)$') { $entry.Command = $Matches[1].Trim() }
            elseif ($line -match '^\s*Args:\s*(\S.*)$') { $entry.Args = @($Matches[1].Trim() -split '\s+') }
            elseif ($line -match '^\s*Environment:\s*$') { $inEnvironment = $true }
        }
        return $entry
    }

    # User-scope entries live under "mcpServers" in Claude Code's own
    # .claude.json. Read from there, an entry comes back exactly as stored:
    # every argument (one may contain a space), every environment variable, and
    # any other field. 'claude mcp get' prints it as text instead, with the
    # arguments joined by spaces, so an argument containing one came back as
    # two; and it connects to the server to check it, which here launched a
    # proxy. It is still the fallback when the file cannot be read.
    $userConfigPath = Join-Path $(if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { $HOME }) '.claude.json'

    function Get-UserScopeEntry([string]$Name) {
        if (Test-Path -LiteralPath $userConfigPath) {
            try {
                $userConfig = Get-Content -LiteralPath $userConfigPath -Raw -Encoding UTF8 -ErrorAction Stop |
                    ConvertFrom-Json -AsHashtable -ErrorAction Stop
                if ($userConfig -is [System.Collections.IDictionary]) {
                    $servers = $userConfig['mcpServers']
                    if ($null -eq $servers) { return $null }
                    if ($servers -is [System.Collections.IDictionary]) {
                        if (-not $servers.Contains($Name)) { return $null }
                        if ($servers[$Name] -is [System.Collections.IDictionary]) { return $servers[$Name] }
                    }
                }
            }
            catch {
                # Unreadable here (being written, or a format this cmdlet does
                # not know): ask the CLI below.
            }
        }

        New-Item -ItemType Directory -Path $neutralDirectory -Force | Out-Null
        Push-Location -LiteralPath $neutralDirectory
        try {
            $output = @(claude mcp get $Name 2>&1)
            $found = ($LASTEXITCODE -eq 0)
        }
        finally {
            Pop-Location
        }
        if (-not $found) { return $null }
        $parsed = ConvertFrom-McpGetOutput $output
        if ($parsed.Scope -ne 'User') { return $null }
        $entry = [ordered]@{ type = 'stdio'; command = $parsed.Command }
        if ($parsed.Args.Count) { $entry['args'] = @($parsed.Args) }
        if ($parsed.Env.Count) {
            $entry['env'] = [ordered]@{}
            foreach ($pair in $parsed.Env) { $key, $value = $pair -split '=', 2; $entry['env'][$key] = $value }
        }
        return $entry
    }

    # 'claude mcp add-json' takes the entry as it is, so nothing has to survive
    # a round trip through command-line options. It is passed on stdin, as
    # UTF-8: a JSON argument would have its quotes mangled on the way to a
    # native command.
    function Add-UserScopeEntry([System.Collections.IDictionary]$Entry, [switch]$Quiet) {
        $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $json = $Entry | ConvertTo-Json -Depth 100 -Compress
        if ($Quiet) { $json | claude mcp add-json $serverName - -s user 2>&1 | Out-Null }
        else { $json | claude mcp add-json $serverName - -s user 2>&1 | Out-Host }
        return ($LASTEXITCODE -eq 0)
    }

    function Format-Entry([System.Collections.IDictionary]$Entry) {
        $text = "$($Entry['command'])"
        if ($Entry['args']) { $text += " $(@($Entry['args']) -join ' ')" }
        if ($Entry['env'] -is [System.Collections.IDictionary] -and $Entry['env'].Count) {
            $text += " (environment: $(@(foreach ($key in $Entry['env'].Keys) { "$key=$($Entry['env'][$key])" }) -join ', '))"
        }
        return $text
    }

    # Remove the legacy "PowerShell" entry if it is ours.
    $legacy = Get-UserScopeEntry $legacyName
    if ($legacy -and $legacy['command'] -match 'PowerShell\.MCP\.Proxy') {
        claude mcp remove $legacyName -s user 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "Removed legacy '$legacyName' entry from Claude Code." -ForegroundColor DarkYellow
        }
        else {
            Write-Warning "Could not remove the legacy '$legacyName' entry (exit code $LASTEXITCODE). Remove it with: claude mcp remove $legacyName -s user"
        }
    }

    # 'claude mcp add' refuses a name that already exists at the same scope, so a
    # registration written by an older install could never be updated: the add
    # failed and Claude Code kept launching that install's proxy. Remove the
    # user-scope entry first, and put it back as it was if the new one cannot
    # be added. The new entry is a copy of the old one with the command
    # repointed, so its arguments, environment variables and any other field
    # carry across.
    $existing = Get-UserScopeEntry $serverName
    if ($existing) {
        $newEntry = $existing | ConvertTo-Json -Depth 100 | ConvertFrom-Json -AsHashtable
    }
    else {
        $newEntry = [ordered]@{}
    }
    $newEntry['type'] = 'stdio'
    $newEntry['command'] = $proxyPath
    if ($PSBoundParameters.ContainsKey('ConsoleLaunch') -or $PSBoundParameters.ContainsKey('NoProfile')) {
        $proxyArgs = Set-ProxyArgument -Arguments @($newEntry['args']) -BoundParameters $PSBoundParameters
        if ($proxyArgs.Count) { $newEntry['args'] = $proxyArgs } else { $newEntry.Remove('args') }
    }

    if ($existing) {
        claude mcp remove $serverName -s user 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Error "Could not remove the existing user-scope '$serverName' entry (exit code $LASTEXITCODE); it still points at: $($existing['command'])"
            return
        }
    }

    if (-not (Add-UserScopeEntry $newEntry)) {
        $exitCode = $LASTEXITCODE
        if (-not $existing) {
            Write-Error "'claude mcp add-json $serverName' failed with exit code $exitCode."
        }
        elseif (Add-UserScopeEntry $existing -Quiet) {
            Write-Error "'claude mcp add-json $serverName' failed with exit code $exitCode. The previous entry was restored; it still points at: $($existing['command'])"
        }
        else {
            Write-Error ("'claude mcp add-json $serverName' failed with exit code $exitCode, and restoring the previous entry failed as well. " +
                "It was: $(Format-Entry $existing). Its JSON, for 'claude mcp add-json $serverName <json> -s user': $($existing | ConvertTo-Json -Depth 100 -Compress)")
        }
        return
    }

    $action = if ($existing) { 'Updated' } else { 'Added' }
    Write-Host "$action '$serverName' (user scope)" -ForegroundColor Green
    Write-Host "  command: $proxyPath" -ForegroundColor Gray
    if ($newEntry['args']) { Write-Host "  args: $(@($newEntry['args']) -join ' ')" -ForegroundColor Gray }
    if ($newEntry['env'] -is [System.Collections.IDictionary] -and $newEntry['env'].Count) {
        Write-Host "  env: $(@(foreach ($key in $newEntry['env'].Keys) { "$key=$($newEntry['env'][$key])" }) -join ', ')" -ForegroundColor Gray
    }

    # An entry at local or project scope for this directory still wins over the
    # user-scope one here. Leave it alone, but say so, or the update would look as
    # if it had not taken effect.
    $visible = @(claude mcp get $serverName 2>&1)
    if ($LASTEXITCODE -eq 0) {
        $winner = ConvertFrom-McpGetOutput $visible
        if ($winner.Scope -and $winner.Scope -ne 'User') {
            $scope = $winner.Scope.ToLowerInvariant()
            Write-Warning ("A '$serverName' MCP server is also configured at $scope scope for $((Get-Location).Path) and takes precedence over the user-scope entry there; it points at $($winner.Command). " +
                "Remove it with: claude mcp remove $serverName -s $scope")
        }
    }

    # Built-in shell tools. Only after a successful registration: denying them
    # without a working pwsh server would leave Claude Code with no shell.
    if (-not $KeepBuiltInShellTools) {
        $configDirectory = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $HOME '.claude' }
        $settingsPath = Join-Path $configDirectory 'settings.json'
        $shellTools = @('Bash', 'PowerShell')

        $settings = [ordered]@{}
        $settingsReadable = $true
        if (Test-Path -LiteralPath $settingsPath) {
            try {
                $raw = Get-Content -LiteralPath $settingsPath -Raw
                if (-not [string]::IsNullOrWhiteSpace($raw)) {
                    $settings = $raw | ConvertFrom-Json -AsHashtable -ErrorAction Stop
                }
                if ($settings -isnot [System.Collections.IDictionary] -or
                    ($settings.Contains('permissions') -and $settings['permissions'] -isnot [System.Collections.IDictionary]) -or
                    ($settings.Contains('permissions') -and $settings['permissions'].Contains('deny') -and $settings['permissions']['deny'] -isnot [System.Collections.IList])) {
                    throw 'unexpected structure'
                }
            }
            catch {
                $settingsReadable = $false
            }
        }

        $deny = if ($settingsReadable -and $settings.Contains('permissions') -and $settings['permissions'].Contains('deny')) { @($settings['permissions']['deny']) } else { @() }
        $missing = @($shellTools | Where-Object { $_ -notin $deny })

        if (-not $settingsReadable) {
            Write-Warning ("Could not read $settingsPath as Claude Code settings, so the built-in shell tools were left alone. " +
                "To disable them, add ""Bash"" and ""PowerShell"" to permissions.deny there.")
        }
        elseif ($missing.Count -eq 0) {
            # Say so even when nothing was asked, or a user who expected the
            # question cannot tell a skipped prompt from a missing feature.
            Write-Host "Claude Code's built-in Bash and PowerShell tools are already disabled (permissions.deny in $settingsPath)." -ForegroundColor Gray
        }
        else {
            $choice = if ($DisableBuiltInShellTools) { 'Disable' } else { Read-BuiltInShellToolsChoice -SettingsPath $settingsPath }
            switch ($choice) {
                'Disable' {
                    if (-not $settings.Contains('permissions')) { $settings['permissions'] = [ordered]@{} }
                    $settings['permissions']['deny'] = @($deny) + $missing
                    $temporary = $null
                    try {
                        New-Item -ItemType Directory -Path $configDirectory -Force | Out-Null
                        # Write beside the target and move over it, so an
                        # interrupted write cannot leave settings.json half-written.
                        $temporary = "$settingsPath.$([System.IO.Path]::GetRandomFileName()).tmp"
                        [System.IO.File]::WriteAllText($temporary, ($settings | ConvertTo-Json -Depth 100), [System.Text.UTF8Encoding]::new($false))
                        [System.IO.File]::Move($temporary, $settingsPath, $true)
                        Write-Host "Disabled Claude Code's built-in $($missing -join ' and ') tool(s): commands now run only in the pwsh console." -ForegroundColor Green
                        Write-Host "  settings: $settingsPath (permissions.deny)" -ForegroundColor Gray
                        Write-Host "  If the pwsh MCP server ever fails to start, remove them from permissions.deny to get a shell back." -ForegroundColor Gray
                    }
                    catch {
                        if ($temporary -and (Test-Path -LiteralPath $temporary)) { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue }
                        Write-Error "Could not update ${settingsPath}: $($_.Exception.Message)"
                    }
                }
                'Keep' {
                    Write-Host "Left Claude Code's built-in shell tools enabled. To disable them later: Add-PwshMcp ClaudeCode -DisableBuiltInShellTools" -ForegroundColor Gray
                }
                default {
                    # No one to ask (script, CI, redirected input): change
                    # nothing, but make the option discoverable.
                    Write-Host ""
                    Write-Host "Claude Code's built-in Bash and PowerShell tools are still enabled. They run commands in hidden shells the user cannot see." -ForegroundColor Yellow
                    Write-Host "  Add-PwshMcp ClaudeCode -DisableBuiltInShellTools   Disable them, so every command runs in the pwsh console." -ForegroundColor Gray
                    Write-Host "  Add-PwshMcp ClaudeCode -KeepBuiltInShellTools      Keep them, without this notice." -ForegroundColor Gray
                    Write-Host ""
                }
            }
        }
    }

    Write-Host "Restart Claude Code to pick up the change." -ForegroundColor Yellow
}

# Where OpenCode keeps its global config: $XDG_CONFIG_HOME/opencode, else
# ~/.config/opencode, on Windows too (OpenCode 1.19.6 reports
# %USERPROFILE%\.config\opencode in 'opencode debug paths' and honours
# XDG_CONFIG_HOME there as well). Module-private; the tests dot-source it.
function Get-OpenCodeConfigDirectory {
    $base = if ($env:XDG_CONFIG_HOME) { $env:XDG_CONFIG_HOME } else { Join-Path $HOME '.config' }
    return Join-Path $base 'opencode'
}

# True when JSON text has a // or /* comment outside its strings. OpenCode
# reads JSONC, and ConvertFrom-Json does too, but ConvertTo-Json cannot write
# the comments back. Module-private.
function Test-JsonComment([string]$Text) {
    $inString = $false
    for ($i = 0; $i -lt $Text.Length - 1; $i++) {
        $c = $Text[$i]
        if ($inString) {
            if ($c -eq '\') { $i++ }
            elseif ($c -eq '"') { $inString = $false }
        }
        elseif ($c -eq '"') { $inString = $true }
        elseif ($c -eq '/' -and ($Text[$i + 1] -eq '/' -or $Text[$i + 1] -eq '*')) { return $true }
    }
    return $false
}

# Asks Add-PwshMcp OpenCode's question about the built-in bash tool.
# Returns 'Disable' or 'Keep', or 'CannotAsk' when no one can answer. A
# module-private function rather than inline so tests can stand in for the
# prompt.
function Read-OpenCodeShellToolChoice {
    param([string]$ConfigPath)

    # Same rule as Read-BuiltInShellToolsChoice: through the pwsh MCP server
    # the prompt appears in the console the user shares, for the user to answer.
    $viaMcp = try { [PowerShell.MCP.Services.ExecutionState]::Status -eq 'busy' } catch { $false }
    $interactive = [Environment]::UserInteractive -and
        -not [Console]::IsInputRedirected -and
        -not ([Environment]::GetCommandLineArgs() | Where-Object { $_ -match '^-noni' })
    if (-not $viaMcp -and -not $interactive) { return 'CannotAsk' }

    $caption = "Disable OpenCode's built-in bash tool? (recommended)"
    $message = @"
OpenCode can also run commands in a hidden shell of its own (its built-in bash
tool), where you cannot see them. Disabling it makes it run every command in the
pwsh console instead.

This sets "permission": { "bash": "deny" } in
  $ConfigPath
If the pwsh MCP server ever fails to start, OpenCode will have no shell until
you remove it again.
"@
    $choices = [System.Collections.ObjectModel.Collection[System.Management.Automation.Host.ChoiceDescription]]@(
        [System.Management.Automation.Host.ChoiceDescription]::new('&Yes', 'Recommended: disable the built-in bash tool, so every command runs where you can see it.')
        [System.Management.Automation.Host.ChoiceDescription]::new('&No', 'Keep it enabled.')
    )
    try {
        $answer = $Host.UI.PromptForChoice($caption, $message, $choices, 0)
    }
    catch {
        return 'CannotAsk'
    }
    if ($answer -eq 0) { 'Disable' } else { 'Keep' }
}

# Add-PwshMcp OpenCode: adds or updates the "pwsh" entry under "mcp" in
# OpenCode's config, then offers to disable the built-in bash tool. What it
# does is told in Add-PwshMcp's help. Module-private; the tests dot-source it.
function Add-OpenCodeEntry {
    [CmdletBinding(DefaultParameterSetName = 'Ask')]
    param(
        [Parameter(ParameterSetName = 'Disable')]
        [switch]$DisableBuiltInShellTools,

        [Parameter(ParameterSetName = 'Keep')]
        [switch]$KeepBuiltInShellTools,

        [ValidateSet('Auto', 'Handoff', 'Minimized')]
        [string]$ConsoleLaunch,

        [switch]$NoProfile,

        [string]$ConfigPath
    )

    $serverName = 'pwsh'
    $proxyPath = Get-MCPProxyPath

    # One config file: $null when it does not exist, else its path, text and
    # parsed content. Throws, with the reason, for a file this cmdlet cannot use.
    function Read-OpenCodeConfig([string]$Path) {
        if (-not (Test-Path -LiteralPath $Path)) { return $null }
        $raw = [string](Get-Content -LiteralPath $Path -Raw -Encoding UTF8 -ErrorAction Stop)
        $config = [ordered]@{}
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            $config = $raw | ConvertFrom-Json -AsHashtable -ErrorAction Stop
        }
        if ($config -isnot [System.Collections.IDictionary]) { throw 'it is not a JSON object' }
        if ($config.Contains('mcp') -and $config['mcp'] -isnot [System.Collections.IDictionary]) { throw 'its "mcp" is not an object' }
        return @{ Path = $Path; Raw = $raw; Config = $config }
    }

    # The object that holds the servers: "mcp", or "mcp.servers" in a file
    # already written in the form OpenCode's newer documentation describes.
    function Get-ServerTable([System.Collections.IDictionary]$Config, [switch]$Create) {
        if (-not $Config.Contains('mcp')) {
            if (-not $Create) { return $null }
            $Config['mcp'] = [ordered]@{}
        }
        $mcp = $Config['mcp']
        $servers = $mcp['servers']
        # A server that happens to be named "servers" has a "type".
        if ($servers -is [System.Collections.IDictionary] -and -not $servers.Contains('type')) { return $servers }
        return $mcp
    }

    # Write beside the target and move over it, so an interrupted write cannot
    # leave the file half-written. -Depth 100: ConvertTo-Json cuts anything
    # deeper than its depth down to a string.
    function Write-OpenCodeConfig([string]$Path, [System.Collections.IDictionary]$Config) {
        $temporary = $null
        try {
            New-Item -ItemType Directory -Path (Split-Path $Path -Parent) -Force | Out-Null
            $temporary = "$Path.$([System.IO.Path]::GetRandomFileName()).tmp"
            [System.IO.File]::WriteAllText($temporary, ($Config | ConvertTo-Json -Depth 100), [System.Text.UTF8Encoding]::new($false))
            [System.IO.File]::Move($temporary, $Path, $true)
            return $true
        }
        catch {
            if ($temporary -and (Test-Path -LiteralPath $temporary)) { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue }
            Write-Error "Could not update ${Path}: $($_.Exception.Message)"
            return $false
        }
    }

    $newEntryJson = """$serverName"": { ""type"": ""local"", ""command"": $(ConvertTo-Json -InputObject @($proxyPath) -Compress) }"

    # @() around the if: a one-element array returned from it would unroll to
    # a string, and $candidates[0] would be its first character.
    $candidates = @(if ($ConfigPath) {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ConfigPath)
    }
    else {
        $directory = Get-OpenCodeConfigDirectory
        (Join-Path $directory 'opencode.jsonc'), (Join-Path $directory 'opencode.json')
    })

    # Read every candidate first and touch nothing unless they all parse: a
    # file this cmdlet cannot understand may be the one holding the entry.
    $files = @()
    foreach ($path in $candidates) {
        try {
            $file = Read-OpenCodeConfig $path
        }
        catch {
            Write-Error ("Could not read $path as an OpenCode config, so nothing was changed ($($_.Exception.Message)). " +
                "Fix the file, or add this under ""mcp"" by hand: $newEntryJson")
            return
        }
        if ($file) { $files += $file }
    }

    # OpenCode reads both opencode.jsonc and opencode.json and merges them, so
    # an entry in each would leave it unclear which one wins.
    $holding = @($files | Where-Object { $table = Get-ServerTable $_.Config; $table -and $table.Contains($serverName) })
    if ($holding.Count -gt 1) {
        Write-Error "Both $($holding[0].Path) and $($holding[1].Path) have a '$serverName' MCP server, and OpenCode reads both. Remove one of them, then run this again."
        return
    }
    $target = if ($holding.Count) { $holding[0] }
              elseif ($files.Count) { $files[0] }
              else { @{ Path = $candidates[0]; Raw = ''; Config = [ordered]@{ '$schema' = 'https://opencode.ai/config.json' } } }

    if (Test-JsonComment $target.Raw) {
        $howTo = if ($holding.Count) { "set the first element of ""command"" in its ""$serverName"" entry to $(ConvertTo-Json -InputObject $proxyPath)" }
                 else { "add this under ""mcp"": $newEntryJson" }
        Write-Error "$($target.Path) has comments, which rewriting the file would lose, so it was left unchanged. To register by hand, $howTo"
        return
    }

    $config = $target.Config
    $servers = Get-ServerTable $config -Create
    $action = if ($servers.Contains($serverName)) { 'Updated' } else { 'Added' }
    $entry = if ($servers[$serverName] -is [System.Collections.IDictionary]) { $servers[$serverName] } else { [ordered]@{} }

    # "command" is the proxy followed by its flags.
    $proxyArgs = @(@($entry['command']) | Select-Object -Skip 1)
    if ($PSBoundParameters.ContainsKey('ConsoleLaunch') -or $PSBoundParameters.ContainsKey('NoProfile')) {
        $proxyArgs = Set-ProxyArgument -Arguments $proxyArgs -BoundParameters $PSBoundParameters
    }
    $entry['type'] = 'local'
    $entry['command'] = [string[]](@($proxyPath) + @($proxyArgs))

    # OpenCode 1.19.6 aborts a tool call after 60 s unless the entry has a
    # "timeout" (ms). Raise it, and the proxy's ceiling with it, so a long
    # command returns in the same call, as in Claude Code: 180 s and 170 s,
    # the ceiling a little under the client's limit. Only together, and only
    # when the entry has no "timeout" yet: a ceiling above the client's own
    # limit would lose the result of a call the client has given up on.
    if (-not $entry.Contains('timeout')) {
        $entry['timeout'] = 180000
        if ($entry['environment'] -isnot [System.Collections.IDictionary]) { $entry['environment'] = [ordered]@{} }
        if (-not $entry['environment'].Contains('POWERSHELL_MCP_TIMEOUT_CEILING')) {
            $entry['environment']['POWERSHELL_MCP_TIMEOUT_CEILING'] = '170'
        }
    }
    $servers[$serverName] = $entry

    if (-not (Write-OpenCodeConfig $target.Path $config)) { return }

    Write-Host "$action '$serverName' in $($target.Path)" -ForegroundColor Green
    Write-Host "  command: $($entry['command'] -join ' ')" -ForegroundColor Gray
    Write-Host "  timeout: $($entry['timeout']) ms" -ForegroundColor Gray
    if ($entry['environment'] -is [System.Collections.IDictionary] -and $entry['environment'].Count) {
        Write-Host "  environment: $(@(foreach ($key in $entry['environment'].Keys) { "$key=$($entry['environment'][$key])" }) -join ', ')" -ForegroundColor Gray
    }

    # Built-in bash tool. Only after a successful registration: denying it
    # without a working pwsh server would leave OpenCode with no shell.
    if (-not $KeepBuiltInShellTools) {
        $permission = $config['permission']
        $bash = if ($permission -is [System.Collections.IDictionary]) { $permission['bash'] } else { $null }

        if ($config.Contains('permission') -and $permission -isnot [System.Collections.IDictionary]) {
            Write-Warning ("""permission"" in $($target.Path) is not an object, so OpenCode's built-in bash tool was left alone. " +
                "To disable it, set ""permission"": { ""bash"": ""deny"" } there.")
        }
        elseif ($bash -is [string] -and $bash -eq 'deny') {
            Write-Host "OpenCode's built-in bash tool is already disabled (permission.bash in $($target.Path))." -ForegroundColor Gray
        }
        elseif ($null -ne $bash -and $bash -isnot [string]) {
            Write-Warning ("""permission.bash"" in $($target.Path) has rules of its own, so it was left alone. " +
                "To disable OpenCode's built-in bash tool entirely, set it to ""deny"".")
        }
        else {
            $choice = if ($DisableBuiltInShellTools) { 'Disable' } else { Read-OpenCodeShellToolChoice -ConfigPath $target.Path }
            switch ($choice) {
                'Disable' {
                    if (-not $config.Contains('permission')) { $config['permission'] = [ordered]@{} }
                    $config['permission']['bash'] = 'deny'
                    if (Write-OpenCodeConfig $target.Path $config) {
                        Write-Host "Disabled OpenCode's built-in bash tool: commands now run only in the pwsh console." -ForegroundColor Green
                        Write-Host "  config: $($target.Path) (permission.bash)" -ForegroundColor Gray
                        Write-Host "  If the pwsh MCP server ever fails to start, remove permission.bash to get a shell back." -ForegroundColor Gray
                    }
                }
                'Keep' {
                    Write-Host "Left OpenCode's built-in bash tool enabled. To disable it later: Add-PwshMcp OpenCode -DisableBuiltInShellTools" -ForegroundColor Gray
                }
                default {
                    Write-Host ""
                    Write-Host "OpenCode's built-in bash tool is still enabled. It runs commands in a hidden shell the user cannot see." -ForegroundColor Yellow
                    Write-Host "  Add-PwshMcp OpenCode -DisableBuiltInShellTools   Disable it, so every command runs in the pwsh console." -ForegroundColor Gray
                    Write-Host "  Add-PwshMcp OpenCode -KeepBuiltInShellTools      Keep it, without this notice." -ForegroundColor Gray
                    Write-Host ""
                }
            }
        }
    }

    Write-Host "Restart OpenCode to pick up the change." -ForegroundColor Yellow
}

<#
.SYNOPSIS
    Adds PowerShell.MCP to an AI client as its "pwsh" MCP server.

.DESCRIPTION
    Adds the "pwsh" entry to the configuration of each client named by
    -Client, with this module's proxy as its command, or updates the entry
    that is already there. Run it again after Update-Module to point the
    clients at the proxy of the version just installed. An entry that is
    already there keeps its arguments (proxy flags such as --no-profile), its
    environment variables (settings such as POWERSHELL_MCP_TIMEOUT_CEILING)
    and any other field: only its command is repointed. A legacy "PowerShell"
    entry that points at PowerShell.MCP.Proxy is removed.

    ClaudeCode

    Adds the server at user scope, through the claude CLI. It serves both the
    Claude Code CLI and the local Code sessions of the Claude Desktop app,
    which read the same settings. (A cloud Code session does not run servers
    on this machine.)

    'claude mcp add' refuses a name that is already registered, so an
    existing user-scope entry is read as stored in Claude Code's .claude.json,
    removed, and added again with 'claude mcp add-json' with its command
    repointed. If it cannot be added, the old one is put back. An entry at
    local or project scope for the current directory takes precedence over the
    user-scope entry there. It is left alone, and a warning names it.

    Claude Code can also run commands in hidden shells of its own: the
    built-in Bash and PowerShell tools. The user cannot see what runs there,
    and the AI tends to reach for them out of habit. Once the server is added,
    the cmdlet offers to disable them by adding "Bash" and "PowerShell" to
    permissions.deny in the user settings (~/.claude/settings.json, or
    settings.json under CLAUDE_CONFIG_DIR).

    ClaudeDesktop

    Adds the server for the Claude Desktop app's chat sessions, in its
    claude_desktop_config.json. (A Code session in the app reads Claude Code's
    settings: add it there with -Client ClaudeCode.) The file is found where
    the installed Claude Desktop reads it. On Windows that is
    %LOCALAPPDATA%\Claude-Data\claude_<id>\ for the Microsoft Store version
    from 3.1623 on, the package's LocalCache\Roaming\Claude\ for older Store
    versions (unless the file is in %APPDATA%\Claude\ and not there, which is
    then the one the app reads), and %APPDATA%\Claude\ otherwise.

    Claude Desktop serves all its conversations from one proxy, and its calls
    do not say which conversation they come from. The entry therefore gets
    the proxy's --require-agent-id option, which gives each conversation
    consoles of its own: a new entry, and one from a version before 1.18.0,
    alike. A user who chose to share consoles has --shared-consoles instead,
    and keeps it. See -RequireAgentId.

    OpenCode

    Adds the server under "mcp" in OpenCode's global config, as a local
    server. The config is opencode.jsonc or opencode.json in
    ~/.config/opencode (%USERPROFILE%\.config\opencode on Windows), or under
    $XDG_CONFIG_HOME when that is set. The file that already has the "pwsh"
    entry is edited; otherwise opencode.jsonc, then opencode.json, whichever
    exists; otherwise a new opencode.jsonc. Written in the config format of
    OpenCode 1.19.6, which is also what 'opencode mcp add' writes there.

    OpenCode 1.19.6 aborts a tool call after 60 seconds unless the entry has a
    "timeout". When it has none, the cmdlet sets "timeout": 180000 and, in its
    "environment", POWERSHELL_MCP_TIMEOUT_CEILING=170, so a long command
    returns in the same call, as in Claude Code. An entry that already has a
    "timeout" keeps it and gets no ceiling: a ceiling above the client's own
    limit would lose results.

    OpenCode reads JSONC, but this cmdlet cannot write comments back. A file
    with comments is left unchanged, with an error that shows what to add by
    hand.

    OpenCode can also run commands in a hidden shell of its own: the built-in
    bash tool. Once the server is added, the cmdlet offers to disable it by
    setting "permission": { "bash": "deny" } in the same file. A
    "permission.bash" that holds rules of its own is left alone.

    For every client

    A config file that is not valid JSON is left unchanged, with an error. The
    new content is written to a temporary file first and then moved over the
    old one, so an interrupted write cannot leave it half-written.

    The question about the built-in shell tools is asked when the cmdlet runs
    in an interactive console, including when an AI runs it through the pwsh
    MCP server (the question appears in the shared console, for the user to
    answer). Anywhere it cannot ask, it changes nothing and explains
    -DisableBuiltInShellTools and -KeepBuiltInShellTools instead.

.PARAMETER Client
    The clients to add the server to: ClaudeCode, ClaudeDesktop, OpenCode, or
    several of them.

.PARAMETER DisableBuiltInShellTools
    Disables the client's built-in shell tools without asking, so that every
    command runs in the pwsh console where the user can see it: Bash and
    PowerShell in Claude Code, bash in OpenCode. If the pwsh MCP server ever
    fails to start, the client then has no shell until they are allowed again
    (removed from permissions.deny in Claude Code, "permission.bash" removed
    in OpenCode). Claude Desktop's chat sessions have no such tools.

.PARAMETER KeepBuiltInShellTools
    Leaves the client's built-in shell tools as they are, without asking.

.PARAMETER ConsoleLaunch
    Sets the proxy's --console-launch option: how consoles open on Windows.
    Minimized opens a minimized classic console window that never takes the
    keyboard focus; Handoff is the launch before 1.17.0; Auto, the default,
    removes the option. Not given, the entry keeps what it has. No effect on
    macOS and Linux.

.PARAMETER NoProfile
    Adds the proxy's --no-profile option, so consoles start without your
    $PROFILE. -NoProfile:$false removes it. Not given, the entry keeps what it
    has.

.PARAMETER RequireAgentId
    ClaudeDesktop only. Writes the proxy's --require-agent-id option: a
    console tool call without an agent_id is refused, and the AI is told to
    call start_console with is_subagent=true first in each conversation, so
    each conversation gets consoles of its own. A conversation's last console
    stays open when idle while it is among the three most recently used.
    Remote consoles are still shared by every conversation.
    -RequireAgentId:$false writes --shared-consoles instead: every
    conversation uses the same consoles, as before 1.18.0. Not given, the
    entry keeps the choice it has, and one with neither gets
    --require-agent-id.

.PARAMETER ConfigPath
    The config file to edit instead of the one the cmdlet finds, for one
    client: ClaudeDesktop (a claude_desktop_config.json that Claude Desktop
    reads from somewhere this cmdlet does not look) or OpenCode (for example a
    project's opencode.json).

.EXAMPLE
    Add-PwshMcp ClaudeCode

    Adds the server to Claude Code, then asks whether to disable the built-in
    shell tools.

.EXAMPLE
    Add-PwshMcp ClaudeCode -DisableBuiltInShellTools

    Adds the server and disables the built-in shell tools without asking.

.EXAMPLE
    Update-Module PowerShell.MCP
    Add-PwshMcp ClaudeCode, ClaudeDesktop

    Points Claude Code and Claude Desktop at the proxy of the version just
    installed.

.EXAMPLE
    Add-PwshMcp ClaudeDesktop -ConsoleLaunch Minimized

    Adds the server with consoles opening minimized, without taking the
    keyboard focus. Later runs keep the option.

.EXAMPLE
    Add-PwshMcp ClaudeDesktop -RequireAgentId:$false

    Has every Claude Desktop conversation share the same consoles, as before
    1.18.0. Later runs keep the choice.

.EXAMPLE
    Add-PwshMcp OpenCode -ConfigPath .\opencode.json

    Adds the server for the project in the current directory only.

.OUTPUTS
    None. Writes status messages to the host, and passes through output from
    the claude CLI.
#>
function Add-PwshMcp {
    [CmdletBinding(DefaultParameterSetName = 'Ask')]
    param(
        [Parameter(Mandatory, Position = 0)]
        [ValidateSet('ClaudeCode', 'ClaudeDesktop', 'OpenCode')]
        [string[]]$Client,

        [Parameter(ParameterSetName = 'Disable')]
        [switch]$DisableBuiltInShellTools,

        [Parameter(ParameterSetName = 'Keep')]
        [switch]$KeepBuiltInShellTools,

        [ValidateSet('Auto', 'Handoff', 'Minimized')]
        [string]$ConsoleLaunch,

        [switch]$NoProfile,

        [switch]$RequireAgentId,

        [string]$ConfigPath
    )

    $clients = @($Client | Select-Object -Unique)

    # Checked before anything is written, so a call that cannot be done as
    # asked changes no client at all.
    if ($PSBoundParameters.ContainsKey('ConfigPath') -and ($clients.Count -ne 1 -or $clients[0] -eq 'ClaudeCode')) {
        Write-Error ("-ConfigPath names the file of one client, ClaudeDesktop or OpenCode. " +
            "Claude Code's entry is written through the claude CLI, which finds its own file.")
        return
    }
    if (($DisableBuiltInShellTools -or $KeepBuiltInShellTools) -and -not ($clients | Where-Object { $_ -ne 'ClaudeDesktop' })) {
        $given = if ($DisableBuiltInShellTools) { '-DisableBuiltInShellTools' } else { '-KeepBuiltInShellTools' }
        Write-Error "$given is for ClaudeCode and OpenCode: Claude Desktop's chat sessions have no built-in shell tools."
        return
    }
    if ($PSBoundParameters.ContainsKey('RequireAgentId') -and $clients -notcontains 'ClaudeDesktop') {
        Write-Error "-RequireAgentId is for ClaudeDesktop, which serves all its conversations from one proxy. Claude Code and OpenCode start a proxy for each session."
        return
    }

    # Pass on only what was given: a parameter not given leaves the entry's
    # flag as it is, and -NoProfile:$false is passed on as itself.
    $proxyFlags = @{}
    foreach ($name in 'ConsoleLaunch', 'NoProfile') {
        if ($PSBoundParameters.ContainsKey($name)) { $proxyFlags[$name] = $PSBoundParameters[$name] }
    }
    $shellChoice = @{}
    if ($DisableBuiltInShellTools) { $shellChoice['DisableBuiltInShellTools'] = $true }
    if ($KeepBuiltInShellTools) { $shellChoice['KeepBuiltInShellTools'] = $true }
    $file = @{}
    if ($PSBoundParameters.ContainsKey('ConfigPath')) { $file['ConfigPath'] = $ConfigPath }
    $desktopOnly = @{}
    if ($PSBoundParameters.ContainsKey('RequireAgentId')) { $desktopOnly['RequireAgentId'] = $RequireAgentId }

    foreach ($name in $clients) {
        if ($clients.Count -gt 1) { Write-Host "`n[$name]" -ForegroundColor Cyan }
        switch ($name) {
            'ClaudeCode' { Add-ClaudeCodeEntry @proxyFlags @shellChoice }
            'ClaudeDesktop' { Add-ClaudeDesktopEntry @proxyFlags @desktopOnly @file }
            'OpenCode' { Add-OpenCodeEntry @proxyFlags @shellChoice @file }
        }
    }
}

# The names before Add-PwshMcp (1.18.0). Most people run them right after
# Update-Module, from instructions written for the version before, so they
# stay for a while: each one is marked obsolete, which makes PowerShell warn
# when it runs, and does what Add-PwshMcp does for its client. To be removed in
# a later version.

<#
.SYNOPSIS
    Obsolete: use Add-PwshMcp ClaudeCode.

.DESCRIPTION
    Does what Add-PwshMcp ClaudeCode does, with the same parameters, and warns
    that it is obsolete. It will be removed in a later version.
#>
function Register-PwshToClaudeCode {
    [System.Obsolete('Use Add-PwshMcp ClaudeCode. Register-PwshToClaudeCode will be removed in a later version.')]
    [CmdletBinding(DefaultParameterSetName = 'Ask')]
    param(
        [Parameter(ParameterSetName = 'Disable')]
        [switch]$DisableBuiltInShellTools,

        [Parameter(ParameterSetName = 'Keep')]
        [switch]$KeepBuiltInShellTools,

        [ValidateSet('Auto', 'Handoff', 'Minimized')]
        [string]$ConsoleLaunch,

        [switch]$NoProfile
    )

    Add-PwshMcp ClaudeCode @PSBoundParameters
}

<#
.SYNOPSIS
    Obsolete: use Add-PwshMcp ClaudeDesktop.

.DESCRIPTION
    Does what Add-PwshMcp ClaudeDesktop does, with the same parameters, and
    warns that it is obsolete. It will be removed in a later version.
#>
function Register-PwshToClaudeDesktop {
    [System.Obsolete('Use Add-PwshMcp ClaudeDesktop. Register-PwshToClaudeDesktop will be removed in a later version.')]
    [CmdletBinding()]
    param(
        [ValidateSet('Auto', 'Handoff', 'Minimized')]
        [string]$ConsoleLaunch,

        [switch]$NoProfile,

        [string]$ConfigPath
    )

    Add-PwshMcp ClaudeDesktop @PSBoundParameters
}

<#
.SYNOPSIS
    Obsolete: use Add-PwshMcp OpenCode.

.DESCRIPTION
    Does what Add-PwshMcp OpenCode does, with the same parameters, and warns
    that it is obsolete. It will be removed in a later version.
#>
function Register-PwshToOpenCode {
    [System.Obsolete('Use Add-PwshMcp OpenCode. Register-PwshToOpenCode will be removed in a later version.')]
    [CmdletBinding(DefaultParameterSetName = 'Ask')]
    param(
        [Parameter(ParameterSetName = 'Disable')]
        [switch]$DisableBuiltInShellTools,

        [Parameter(ParameterSetName = 'Keep')]
        [switch]$KeepBuiltInShellTools,

        [ValidateSet('Auto', 'Handoff', 'Minimized')]
        [string]$ConsoleLaunch,

        [switch]$NoProfile,

        [string]$ConfigPath
    )

    Add-PwshMcp OpenCode @PSBoundParameters
}


$ExecutionContext.SessionState.Module.OnRemove = {
    try {
        #Write-Host "[PowerShell.MCP] Module removal detected, starting cleanup..." -ForegroundColor Yellow

        # Load and execute MCPCleanup.ps1 from embedded resources
        $assembly = [System.Reflection.Assembly]::GetAssembly([PowerShell.MCP.MCPModuleInitializer])
        $resourceName = "PowerShell.MCP.Resources.MCPCleanup.ps1"

        $stream = $assembly.GetManifestResourceStream($resourceName)
        if ($stream) {
            try {
                $reader = New-Object System.IO.StreamReader($stream)
                $cleanupScript = $reader.ReadToEnd()
            } finally {
                if ($reader) { $reader.Dispose() }
                if ($stream) { $stream.Dispose() }
            }

            # Execute cleanup script
            Invoke-Expression $cleanupScript
            #Write-Host "[PowerShell.MCP] OnRemove cleanup completed" -ForegroundColor Green
        } else {
            #Write-Warning "[PowerShell.MCP] MCPCleanup.ps1 resource not found"
        }
    }
    catch {
        #Write-Warning "[PowerShell.MCP] Error during module removal cleanup: $($_.Exception.Message)"
    }
}

#Write-Host "[PowerShell.MCP] Module loaded with OnRemove cleanup support" -ForegroundColor Green

<#
.SYNOPSIS
    Gets the path to the PowerShell.MCP.Proxy executable for the current platform.

.DESCRIPTION
    Returns the full path to the platform-specific PowerShell.MCP.Proxy executable.
    Use this path in your MCP client configuration.

.PARAMETER Escape
    If specified, escapes backslashes for use in JSON configuration files.

.EXAMPLE
    Get-MCPProxyPath
    Returns: C:\Program Files\PowerShell\7\Modules\PowerShell.MCP\bin\win-x64\PowerShell.MCP.Proxy.exe

.EXAMPLE
    Get-MCPProxyPath -Escape
    Returns: C:\\Program Files\\PowerShell\\7\\Modules\\PowerShell.MCP\\bin\\win-x64\\PowerShell.MCP.Proxy.exe

.OUTPUTS
    System.String
#>
function Get-MCPProxyPath {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [switch]$Escape
    )

    $moduleBase = $PSScriptRoot
    $binFolder = Join-Path $moduleBase 'bin'

    # Determine RID based on OS and architecture
    $rid = if ($IsWindows) {
        switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
            'X64'  { 'win-x64' }
            'Arm64' { 'win-arm64' }
            default { 'win-x64' }
        }
    }
    elseif ($IsMacOS) {
        switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
            'X64'  { 'osx-x64' }
            'Arm64' { 'osx-arm64' }
            default { 'osx-x64' }
        }
    }
    elseif ($IsLinux) {
        switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
            'X64'  { 'linux-x64' }
            'Arm64' { 'linux-arm64' }
            'Arm'   { 'linux-arm' }
            default { 'linux-x64' }
        }
    }
    else {
        throw "Unsupported operating system"
    }

    # Determine executable name
    $exeName = if ($IsWindows) { 'PowerShell.MCP.Proxy.exe' } else { 'PowerShell.MCP.Proxy' }

    $proxyPath = Join-Path $binFolder $rid $exeName

    if (-not (Test-Path $proxyPath)) {
        throw "PowerShell.MCP.Proxy not found at: $proxyPath. Please ensure the module is properly installed for your platform ($rid)."
    }

    if ($Escape) {
        return $proxyPath.Replace('\', '\\')
    }

    return $proxyPath
}


<#
.SYNOPSIS
    Gets information about the MCP client that owns this console.

.DESCRIPTION
    Returns ownership information for the current PowerShell console, including
    whether it is owned by an MCP proxy, the proxy's PID, the agent ID, the
    client name (e.g., Claude Desktop, Claude Code, VS Code), and the name the
    proxy gave the console (e.g., Lithium, as in the window title
    "#43036 Lithium").

.EXAMPLE
    Get-MCPOwner

    EngineReady : True
    Owned       : True
    ProxyPid    : 22208
    AgentId     : cc19706b
    ClientName  : Claude Desktop
    ConsoleName : Lithium
    LastError   :

.EXAMPLE
    Get-MCPOwner

    EngineReady : True
    Owned       : False
    ProxyPid    :
    AgentId     :
    ClientName  :
    ConsoleName :
    LastError   :

.OUTPUTS
    PowerShell.MCP.Status with EngineReady, Owned, ProxyPid, AgentId,
    ClientName, ConsoleName and LastError properties
#>
function Get-McpStatus {
    # Internal helper: builds the unified PowerShell.MCP.Status object that
    # Get-MCPOwner and Restart-MCPServer both return (same type + columns).
    $engineReady = [PowerShell.MCP.MCPModuleInitializer]::EngineReady
    $lastError   = [PowerShell.MCP.MCPModuleInitializer]::LastEngineErrorMessage

    $pipeName = [PowerShell.MCP.MCPModuleInitializer]::GetPipeName()
    $owned      = $false
    $proxyPid   = $null
    $agentId    = $null
    $clientName = $null

    # Owned: PSMCP.{proxyPid}.{agentId}.{pwshPid} (4 segments)
    # Unowned: PSMCP.{pwshPid} (2 segments)
    $segments = if ($pipeName) { $pipeName.Split('.') } else { @() }
    if ($segments.Length -eq 4) {
        $owned    = $true
        $proxyPid = [int]$segments[1]
        $agentId  = $segments[2]

        # Claude Code / Claude Desktop / VS Code / Cursor, from the proxy and
        # its parents; shared with Get-MCPSession (McpClientName.cs).
        $clientName = [PowerShell.MCP.Services.McpClientName]::Resolve($proxyPid)
    }

    # Recorded when the owning proxy named the console, not read back from
    # the window title, which may have been changed since.
    $consoleName = if ($owned) { [PowerShell.MCP.Services.ConsoleTitle]::Name } else { $null }

    [PowerShell.MCP.Status]@{
        EngineReady = $engineReady
        Owned       = $owned
        ProxyPid    = $proxyPid
        AgentId     = $agentId
        ClientName  = $clientName
        ConsoleName = $consoleName
        LastError   = $lastError
    }
}

function Get-MCPOwner {
    [CmdletBinding()]
    [OutputType('PowerShell.MCP.Status')]
    param()

    Get-McpStatus
}


<#
.SYNOPSIS
    Stops all pwsh processes to release DLL locks.

.DESCRIPTION
    Stops all pwsh processes on the system to release DLL locks.
    Useful for PowerShell module developers before dotnet build.

    With -PwshPath: starts a new pwsh session from the specified binary with
    PowerShell.MCP loaded, then stops all other pwsh processes.

    WARNING: This stops ALL pwsh processes, including those used by other users
    or other MCP clients on the same machine.

.PARAMETER PwshPath
    Path to the pwsh binary to start. If specified, a new session is started
    from this binary with PowerShell.MCP imported before stopping other processes.

.EXAMPLE
    Stop-AllPwsh
    Stops all pwsh processes. Use before rebuilding a PowerShell module to release DLL locks.

.EXAMPLE
    Stop-AllPwsh -PwshPath (Get-PSOutput)
    Starts a new session using the built pwsh binary, then stops all other pwsh processes.
    Use in the PowerShell repository after Start-PSBuild.
#>
function Stop-AllPwsh {
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
    param(
        [Parameter(Position = 0)]
        [string]$PwshPath
    )

    $targets = Get-Process pwsh -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $PID }
    $count = ($targets | Measure-Object).Count + 1  # +1 for self

    if (-not $PSCmdlet.ShouldProcess("All $count pwsh processes (including this session)", "Stop")) {
        return
    }

    if ($PwshPath) {
        if (-not (Test-Path $PwshPath)) {
            throw "pwsh not found at: $PwshPath"
        }

        # Start new pwsh with PowerShell.MCP loaded
        $newProc = Start-Process $PwshPath -ArgumentList '-NoExit', '-Command', 'Import-Module PowerShell.MCP' -PassThru
        Start-Sleep -Seconds 3

        # Stop all other pwsh processes (except the new one and self)
        Get-Process pwsh -ErrorAction SilentlyContinue |
            Where-Object { $_.Id -notin @($newProc.Id, $PID) } |
            Stop-Process -Force -ErrorAction SilentlyContinue
    }
    else {
        # Stop all other pwsh processes
        $targets | Stop-Process -Force -ErrorAction SilentlyContinue
    }

    # Stop self last
    Stop-Process -Id $PID -Force
}

function Restart-MCPServer {
    <#
    .SYNOPSIS
        Retries starting the PowerShell.MCP console engine.
    .DESCRIPTION
        If the embedded polling engine was blocked at import (usually a
        transient antivirus/AMSI false positive), the module stays loaded but
        commands are unavailable until the engine starts. Run this in the
        affected console to retry. Safe to run when the engine is already
        running (the engine setup is idempotent).
    .EXAMPLE
        Restart-MCPServer
    #>
    [CmdletBinding()]
    [OutputType('PowerShell.MCP.Status')]
    param()

    [void][PowerShell.MCP.MCPModuleInitializer]::TryStartEngine()

    $status = Get-McpStatus

    # Actionable hint on the warning stream only (does not clutter the object
    # output, so the function stays a clean object-returner like Get-MCPOwner).
    if (-not $status.EngineReady) {
        Write-Warning "[PowerShell.MCP] Console engine still not running. Last error: $($status.LastError)"
        Write-Warning "If this persists, it may be Constrained Language Mode / WDAC or an AV policy rather than a transient AMSI block. See https://github.com/yotsuda/PowerShell.MCP"
    }

    $status
}



