# Add-PwshMcp is the one public cmdlet that adds the "pwsh" server to a client.
# It checks what it was given and hands each client to its module-private
# function (Add-ClaudeCodeEntry, Add-ClaudeDesktopEntry, Add-OpenCodeEntry),
# which the Add-PwshMcp.<Client>.Tests.ps1 files test. Here those functions are
# stand-ins that record how they were called, so nothing is written anywhere.

Describe "Add-PwshMcp" {
    BeforeAll {
        $repoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
        $psm1 = Join-Path $repoRoot 'Staging' 'PowerShell.MCP.psm1'

        $parseErrors = $null
        $moduleAst = [System.Management.Automation.Language.Parser]::ParseFile(
            $psm1, [ref]$null, [ref]$parseErrors)
        if ($parseErrors) { throw "PowerShell.MCP.psm1 has $($parseErrors.Count) parse error(s)." }

        $functionAst = $moduleAst.FindAll({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Add-PwshMcp'
        }, $true) | Select-Object -First 1
        if (-not $functionAst) { throw 'Add-PwshMcp was not found in the module.' }
        . ([scriptblock]::Create($functionAst.Extent.Text))

        $script:calls = [System.Collections.Generic.List[object]]::new()
        function Add-ClaudeCodeEntry { [CmdletBinding()] param([string]$ConsoleLaunch, [switch]$NoProfile, [switch]$DisableBuiltInShellTools, [switch]$KeepBuiltInShellTools) $script:calls.Add([pscustomobject]@{ Client = 'ClaudeCode'; Bound = [hashtable]$PSBoundParameters }) }
        function Add-ClaudeDesktopEntry { [CmdletBinding()] param([string]$ConsoleLaunch, [switch]$NoProfile, [switch]$RequireAgentId, [string]$ConfigPath) $script:calls.Add([pscustomobject]@{ Client = 'ClaudeDesktop'; Bound = [hashtable]$PSBoundParameters }) }
        function Add-OpenCodeEntry { [CmdletBinding()] param([string]$ConsoleLaunch, [switch]$NoProfile, [switch]$DisableBuiltInShellTools, [switch]$KeepBuiltInShellTools, [string]$ConfigPath) $script:calls.Add([pscustomobject]@{ Client = 'OpenCode'; Bound = [hashtable]$PSBoundParameters }) }
    }

    BeforeEach { $script:calls.Clear() }

    It "takes the client as its first positional parameter" {
        Add-PwshMcp ClaudeCode 6>$null
        $script:calls.Client | Should -Be 'ClaudeCode'
        $script:calls[0].Bound.Count | Should -Be 0
    }

    It "adds to several clients in the order given, each once" {
        Add-PwshMcp OpenCode, ClaudeDesktop, OpenCode 6>$null
        $script:calls.Client | Should -Be @('OpenCode', 'ClaudeDesktop')
    }

    It "refuses a client it does not know" {
        { Add-PwshMcp Cursor 6>$null } | Should -Throw
        $script:calls.Count | Should -Be 0
    }

    It "passes on -ConsoleLaunch and -NoProfile:`$false as given, to every client" {
        Add-PwshMcp ClaudeCode, ClaudeDesktop -ConsoleLaunch Minimized -NoProfile:$false 6>$null
        foreach ($call in $script:calls) {
            $call.Bound['ConsoleLaunch'] | Should -Be 'Minimized'
            $call.Bound.ContainsKey('NoProfile') | Should -BeTrue
            [bool]$call.Bound['NoProfile'] | Should -BeFalse
        }
    }

    It "passes on -ConfigPath to the one client named" {
        Add-PwshMcp OpenCode -ConfigPath .\opencode.json 6>$null
        $script:calls[0].Bound['ConfigPath'] | Should -Be '.\opencode.json'
    }

    It "refuses -ConfigPath for <Clients>, and changes nothing" -ForEach @{ Clients = @('ClaudeCode') }, @{ Clients = @('ClaudeDesktop', 'OpenCode') } {
        Add-PwshMcp $Clients -ConfigPath x.json -ErrorVariable failed -ErrorAction SilentlyContinue 6>$null
        $failed | Should -Not -BeNullOrEmpty
        $script:calls.Count | Should -Be 0
    }

    It "refuses -DisableBuiltInShellTools for Claude Desktop alone" {
        Add-PwshMcp ClaudeDesktop -DisableBuiltInShellTools -ErrorVariable failed -ErrorAction SilentlyContinue 6>$null
        $failed | Should -Not -BeNullOrEmpty
        $script:calls.Count | Should -Be 0
    }

    It "passes -DisableBuiltInShellTools only to the clients that have built-in shell tools" {
        Add-PwshMcp ClaudeDesktop, ClaudeCode -DisableBuiltInShellTools 6>$null
        ($script:calls | Where-Object Client -eq 'ClaudeCode').Bound['DisableBuiltInShellTools'] | Should -BeTrue
        ($script:calls | Where-Object Client -eq 'ClaudeDesktop').Bound.ContainsKey('DisableBuiltInShellTools') | Should -BeFalse
    }

    It "passes -RequireAgentId and -RequireAgentId:`$false only to Claude Desktop" {
        Add-PwshMcp ClaudeCode, ClaudeDesktop -RequireAgentId 6>$null
        ($script:calls | Where-Object Client -eq 'ClaudeDesktop').Bound['RequireAgentId'] | Should -BeTrue
        ($script:calls | Where-Object Client -eq 'ClaudeCode').Bound.ContainsKey('RequireAgentId') | Should -BeFalse

        $script:calls.Clear()
        Add-PwshMcp ClaudeDesktop -RequireAgentId:$false 6>$null
        $script:calls[0].Bound.ContainsKey('RequireAgentId') | Should -BeTrue
        [bool]$script:calls[0].Bound['RequireAgentId'] | Should -BeFalse
    }

    It "refuses -RequireAgentId without Claude Desktop, and changes nothing" {
        Add-PwshMcp ClaudeCode, OpenCode -RequireAgentId -ErrorVariable failed -ErrorAction SilentlyContinue 6>$null
        $failed | Should -Not -BeNullOrEmpty
        $script:calls.Count | Should -Be 0
    }

    It "does not take -DisableBuiltInShellTools and -KeepBuiltInShellTools together" {
        { Add-PwshMcp ClaudeCode -DisableBuiltInShellTools -KeepBuiltInShellTools 6>$null } | Should -Throw
        $script:calls.Count | Should -Be 0
    }
}

# The names before 1.18.0 stay for a while, marked obsolete: people run them
# after Update-Module from the instructions of the version before. Each warns
# and hands its client and parameters to Add-PwshMcp, a stand-in here.
Describe "Register-PwshTo* (obsolete)" {
    BeforeAll {
        $repoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
        $psm1 = Join-Path $repoRoot 'Staging' 'PowerShell.MCP.psm1'
        $moduleAst = [System.Management.Automation.Language.Parser]::ParseFile($psm1, [ref]$null, [ref]$null)
        foreach ($name in 'Register-PwshToClaudeCode', 'Register-PwshToClaudeDesktop', 'Register-PwshToOpenCode') {
            $functionAst = $moduleAst.FindAll({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
            }, $true) | Select-Object -First 1
            if (-not $functionAst) { throw "$name was not found in the module." }
            . ([scriptblock]::Create($functionAst.Extent.Text))
        }

        $script:forwarded = [System.Collections.Generic.List[object]]::new()
        function Add-PwshMcp { [CmdletBinding()] param([Parameter(Position = 0)][string[]]$Client, [string]$ConsoleLaunch, [switch]$NoProfile, [switch]$DisableBuiltInShellTools, [switch]$KeepBuiltInShellTools, [string]$ConfigPath) $script:forwarded.Add([pscustomobject]@{ Client = $Client; Bound = [hashtable]$PSBoundParameters }) }
    }

    BeforeEach { $script:forwarded.Clear() }

    It "<Name> is marked obsolete, naming Add-PwshMcp <Client>" -ForEach @(
        @{ Name = 'Register-PwshToClaudeCode'; Client = 'ClaudeCode' }
        @{ Name = 'Register-PwshToClaudeDesktop'; Client = 'ClaudeDesktop' }
        @{ Name = 'Register-PwshToOpenCode'; Client = 'OpenCode' }
    ) {
        $obsolete = (Get-Command $Name).ScriptBlock.Attributes | Where-Object { $_ -is [System.ObsoleteAttribute] }
        $obsolete.Message | Should -BeLike "Use Add-PwshMcp $Client.*"
    }

    It "<Name> warns and does what Add-PwshMcp <Client> does" -ForEach @(
        @{ Name = 'Register-PwshToClaudeCode'; Client = 'ClaudeCode' }
        @{ Name = 'Register-PwshToClaudeDesktop'; Client = 'ClaudeDesktop' }
        @{ Name = 'Register-PwshToOpenCode'; Client = 'OpenCode' }
    ) {
        # PowerShell writes the obsolete warning itself, into the caller's
        # warning stream: -WarningVariable on the command does not see it.
        $warned = @(& $Name -ConsoleLaunch Minimized -NoProfile:$false 3>&1 6>$null) |
            Where-Object { $_ -is [System.Management.Automation.WarningRecord] }
        $warned.Message | Should -BeLike "*Add-PwshMcp $Client*"
        $script:forwarded.Count | Should -Be 1
        $script:forwarded[0].Client | Should -Be $Client
        $script:forwarded[0].Bound['ConsoleLaunch'] | Should -Be 'Minimized'
        $script:forwarded[0].Bound.ContainsKey('NoProfile') | Should -BeTrue
        [bool]$script:forwarded[0].Bound['NoProfile'] | Should -BeFalse
    }

    It "Register-PwshToClaudeCode passes on -DisableBuiltInShellTools" {
        Register-PwshToClaudeCode -DisableBuiltInShellTools -WarningAction SilentlyContinue 6>$null
        $script:forwarded[0].Bound['DisableBuiltInShellTools'] | Should -BeTrue
    }

    It "Register-PwshToOpenCode passes on -ConfigPath" {
        Register-PwshToOpenCode -ConfigPath .\opencode.json -WarningAction SilentlyContinue 6>$null
        $script:forwarded[0].Bound['ConfigPath'] | Should -Be '.\opencode.json'
    }
}
