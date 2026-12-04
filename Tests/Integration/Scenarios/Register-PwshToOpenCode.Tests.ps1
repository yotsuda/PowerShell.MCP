# Register-PwshToOpenCode edits OpenCode's global config (opencode.jsonc or
# opencode.json) in place: it repoints the first element of the "pwsh" entry's
# "command" and keeps the flags after it, the entry's "environment", and the
# rest of the file. Then it offers to deny OpenCode's built-in bash tool.
#
# XDG_CONFIG_HOME is redirected to a temp directory for the duration, so these
# never read or write the real OpenCode config.

Describe "Register-PwshToOpenCode" {
    BeforeAll {
        $repoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
        $psm1 = Join-Path $repoRoot 'Staging' 'PowerShell.MCP.psm1'

        $parseErrors = $null
        $moduleAst = [System.Management.Automation.Language.Parser]::ParseFile(
            $psm1, [ref]$null, [ref]$parseErrors)
        if ($parseErrors) { throw "PowerShell.MCP.psm1 has $($parseErrors.Count) parse error(s)." }

        # The cmdlet and the module-private helpers it calls.
        foreach ($name in 'Register-PwshToOpenCode', 'Set-ProxyArgument', 'Get-OpenCodeConfigDirectory', 'Test-JsonComment') {
            $ast = $moduleAst.FindAll({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
            }, $true) | Select-Object -First 1
            if (-not $ast) { throw "$name was not found in the module." }
            . ([scriptblock]::Create($ast.Extent.Text))
        }
        function Get-MCPProxyPath { 'C:\NEW\PowerShell.MCP.Proxy.exe' }

        # Stands in for the prompt about the built-in bash tool: answers with
        # $global:ShimShellChoice and records that it was asked.
        function Read-OpenCodeShellToolChoice {
            param([string]$ConfigPath)
            $global:ShellPromptCount++
            $global:ShimShellChoice
        }

        # Helpers are defined here in BeforeAll: one defined in the Describe body
        # is gone by the time an It runs.
        function Set-ConfigText([string]$Name, [string]$Text) {
            New-Item -ItemType Directory -Path $global:OpenCodeDir -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $global:OpenCodeDir $Name) -Value $Text -Encoding UTF8 -NoNewline
        }
        function Set-Config([string]$Name, [hashtable]$Config) {
            Set-ConfigText $Name ($Config | ConvertTo-Json -Depth 10)
        }
        function Get-Config([string]$Name = 'opencode.jsonc') {
            Get-Content -LiteralPath (Join-Path $global:OpenCodeDir $Name) -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
        }

        $script:RealXdg = $env:XDG_CONFIG_HOME
    }

    AfterAll {
        $env:XDG_CONFIG_HOME = $script:RealXdg
        Remove-Variable -Name OpenCodeDir, ShellPromptCount, ShimShellChoice -Scope Global -ErrorAction SilentlyContinue
    }

    BeforeEach {
        $script:sandbox = Join-Path ([System.IO.Path]::GetTempPath()) "mcp-opencode-$(Get-Random)"
        New-Item -ItemType Directory -Path $script:sandbox | Out-Null
        $env:XDG_CONFIG_HOME = $script:sandbox
        $global:OpenCodeDir = Join-Path $script:sandbox 'opencode'
        $global:ShellPromptCount = 0
        $global:ShimShellChoice = 'Keep'
    }

    AfterEach {
        $env:XDG_CONFIG_HOME = $script:RealXdg
        Remove-Item -LiteralPath $script:sandbox -Recurse -Force -ErrorAction SilentlyContinue
    }

    Context "when there is no config file yet" {
        It "creates opencode.jsonc with a local server entry" {
            Register-PwshToOpenCode 6>$null

            $entry = (Get-Config).mcp.pwsh
            $entry.type | Should -BeExactly 'local'
            $entry.command | Should -Be @('C:\NEW\PowerShell.MCP.Proxy.exe')
        }

        It "names OpenCode's schema, as OpenCode does in a file it creates" {
            Register-PwshToOpenCode 6>$null

            (Get-Config).'$schema' | Should -BeExactly 'https://opencode.ai/config.json'
        }

        It "writes command as an array even with no flags" {
            Register-PwshToOpenCode 6>$null

            (Get-Content -LiteralPath (Join-Path $global:OpenCodeDir 'opencode.jsonc') -Raw) | Should -Match '"command":\s*\['
        }
    }

    Context "when the entry was configured" {
        BeforeEach {
            Set-Config 'opencode.jsonc' @{
                mcp = @{
                    pwsh = @{
                        type        = 'local'
                        command     = @('C:\OLD\PowerShell.MCP.Proxy.exe', '--no-profile')
                        environment = @{ POWERSHELL_MCP_TIMEOUT_CEILING = '120' }
                        enabled     = $true
                    }
                }
            }
        }

        It "repoints the proxy and keeps the flags after it" {
            Register-PwshToOpenCode 6>$null

            (Get-Config).mcp.pwsh.command | Should -Be @('C:\NEW\PowerShell.MCP.Proxy.exe', '--no-profile')
        }

        It "keeps the environment and other fields" {
            Register-PwshToOpenCode 6>$null

            $entry = (Get-Config).mcp.pwsh
            $entry.environment.POWERSHELL_MCP_TIMEOUT_CEILING | Should -BeExactly '120'
            $entry.enabled | Should -BeTrue
        }
    }

    # OpenCode 1.19.6 aborts a tool call after 60 s unless the entry has a
    # "timeout"; measured with a server that answered after 180 s (aborted at
    # 60 s) and after 90 s with "timeout": 120000 (delivered).
    Context "the tool-call timeout" {
        It "gives a new entry a 180 s timeout and the 170 s ceiling with it" {
            Register-PwshToOpenCode 6>$null

            $entry = (Get-Config).mcp.pwsh
            $entry.timeout | Should -Be 180000
            $entry.environment.POWERSHELL_MCP_TIMEOUT_CEILING | Should -BeExactly '170'
        }

        It "keeps a timeout the entry has, and adds no ceiling" {
            Set-Config 'opencode.jsonc' @{
                mcp = @{ pwsh = @{ type = 'local'; command = @('C:\OLD\PowerShell.MCP.Proxy.exe'); timeout = 30000 } }
            }

            Register-PwshToOpenCode 6>$null

            $entry = (Get-Config).mcp.pwsh
            $entry.timeout | Should -Be 30000
            $entry.ContainsKey('environment') | Should -BeFalse
        }

        It "keeps a ceiling the entry has when it adds the timeout" {
            Set-Config 'opencode.jsonc' @{
                mcp = @{ pwsh = @{ type = 'local'; command = @('C:\OLD\PowerShell.MCP.Proxy.exe'); environment = @{ POWERSHELL_MCP_TIMEOUT_CEILING = '120'; OTHER = 'x' } } }
            }

            Register-PwshToOpenCode 6>$null

            $entry = (Get-Config).mcp.pwsh
            $entry.timeout | Should -Be 180000
            $entry.environment.POWERSHELL_MCP_TIMEOUT_CEILING | Should -BeExactly '120'
            $entry.environment.OTHER | Should -BeExactly 'x'
        }

        It "does not change them on a later re-registration" {
            Register-PwshToOpenCode 6>$null
            $config = Get-Config
            $config.mcp.pwsh.timeout = 240000
            Set-ConfigText 'opencode.jsonc' ($config | ConvertTo-Json -Depth 10)

            Register-PwshToOpenCode 6>$null

            (Get-Config).mcp.pwsh.timeout | Should -Be 240000
        }
    }

    Context "proxy flags given as parameters" {
        It "adds --console-launch to a new entry" {
            Register-PwshToOpenCode -ConsoleLaunch Minimized 6>$null

            (Get-Config).mcp.pwsh.command | Should -Be @('C:\NEW\PowerShell.MCP.Proxy.exe', '--console-launch', 'minimized')
        }

        It "-NoProfile:`$false removes --no-profile and keeps the rest" {
            Set-Config 'opencode.jsonc' @{
                mcp = @{ pwsh = @{ type = 'local'; command = @('C:\OLD\PowerShell.MCP.Proxy.exe', '--no-profile', '--console-launch', 'minimized') } }
            }

            Register-PwshToOpenCode -NoProfile:$false 6>$null

            (Get-Config).mcp.pwsh.command | Should -Be @('C:\NEW\PowerShell.MCP.Proxy.exe', '--console-launch', 'minimized')
        }

        It "a later plain re-registration keeps the option" {
            Register-PwshToOpenCode -ConsoleLaunch Minimized 6>$null

            Register-PwshToOpenCode 6>$null

            (Get-Config).mcp.pwsh.command | Should -Be @('C:\NEW\PowerShell.MCP.Proxy.exe', '--console-launch', 'minimized')
        }
    }

    Context "which file it edits" {
        It "uses opencode.json when only that exists" {
            Set-Config 'opencode.json' @{ theme = 'dark' }

            Register-PwshToOpenCode 6>$null

            (Get-Config 'opencode.json').mcp.pwsh.type | Should -BeExactly 'local'
            Test-Path (Join-Path $global:OpenCodeDir 'opencode.jsonc') | Should -BeFalse
        }

        It "edits the file that already has the entry, even when the other one exists" {
            Set-Config 'opencode.jsonc' @{ theme = 'dark' }
            Set-Config 'opencode.json' @{ mcp = @{ pwsh = @{ type = 'local'; command = @('C:\OLD\PowerShell.MCP.Proxy.exe') } } }

            Register-PwshToOpenCode 6>$null

            (Get-Config 'opencode.json').mcp.pwsh.command | Should -Be @('C:\NEW\PowerShell.MCP.Proxy.exe')
            (Get-Config 'opencode.jsonc').ContainsKey('mcp') | Should -BeFalse
        }

        It "refuses when both files have the entry, and changes neither" {
            Set-Config 'opencode.jsonc' @{ mcp = @{ pwsh = @{ type = 'local'; command = @('C:\A\PowerShell.MCP.Proxy.exe') } } }
            Set-Config 'opencode.json' @{ mcp = @{ pwsh = @{ type = 'local'; command = @('C:\B\PowerShell.MCP.Proxy.exe') } } }

            Register-PwshToOpenCode -ErrorVariable failures -ErrorAction SilentlyContinue 6>$null

            (Get-Config 'opencode.jsonc').mcp.pwsh.command | Should -Be @('C:\A\PowerShell.MCP.Proxy.exe')
            (Get-Config 'opencode.json').mcp.pwsh.command | Should -Be @('C:\B\PowerShell.MCP.Proxy.exe')
            ($failures | Out-String) | Should -Match 'reads both'
        }

        It "writes under mcp.servers in a file that already uses that form" {
            Set-Config 'opencode.jsonc' @{ mcp = @{ servers = @{ other = @{ type = 'local'; command = @('npx', 'x') } } } }

            Register-PwshToOpenCode 6>$null

            $config = Get-Config
            $config.mcp.servers.pwsh.command | Should -Be @('C:\NEW\PowerShell.MCP.Proxy.exe')
            $config.mcp.ContainsKey('pwsh') | Should -BeFalse
        }

        It "-ConfigPath edits the file given instead" {
            $projectFile = Join-Path $script:sandbox 'project' 'opencode.json'

            Register-PwshToOpenCode -ConfigPath $projectFile 6>$null

            (Get-Content -LiteralPath $projectFile -Raw | ConvertFrom-Json -AsHashtable).mcp.pwsh.type | Should -BeExactly 'local'
            Test-Path $global:OpenCodeDir | Should -BeFalse
        }
    }

    Context "when the file holds other settings" {
        It "leaves other servers and top-level settings alone" {
            Set-Config 'opencode.jsonc' @{
                theme = 'dark'
                mcp   = @{ splash = @{ type = 'local'; command = @('npx', '-y', 'splashshell@latest') } }
            }

            Register-PwshToOpenCode 6>$null

            $config = Get-Config
            $config.theme | Should -BeExactly 'dark'
            $config.mcp.splash.command | Should -Be @('npx', '-y', 'splashshell@latest')
        }
    }

    Context "when the file cannot be rewritten safely" {
        It "leaves a file with comments unchanged and says what to add" {
            $text = "{`n  // my settings`n  ""theme"": ""dark""`n}"
            Set-ConfigText 'opencode.jsonc' $text

            Register-PwshToOpenCode -ErrorVariable failures -ErrorAction SilentlyContinue 6>$null

            Get-Content -LiteralPath (Join-Path $global:OpenCodeDir 'opencode.jsonc') -Raw | Should -BeExactly $text
            ($failures | Out-String) | Should -Match 'has comments'
            ($failures | Out-String) | Should -Match 'PowerShell\.MCP\.Proxy\.exe'
        }

        It "does not mistake // inside a string for a comment" {
            Set-Config 'opencode.jsonc' @{ '$schema' = 'https://opencode.ai/config.json' }

            Register-PwshToOpenCode 6>$null

            (Get-Config).mcp.pwsh.type | Should -BeExactly 'local'
        }

        It "leaves invalid JSON unchanged and reports an error" {
            Set-ConfigText 'opencode.jsonc' '{ "mcp": '

            Register-PwshToOpenCode -ErrorVariable failures -ErrorAction SilentlyContinue 6>$null

            Get-Content -LiteralPath (Join-Path $global:OpenCodeDir 'opencode.jsonc') -Raw | Should -BeExactly '{ "mcp": '
            ($failures | Out-String) | Should -Match 'nothing was changed'
        }

        It "touches neither file when the other one is invalid" {
            Set-Config 'opencode.jsonc' @{ theme = 'dark' }
            Set-ConfigText 'opencode.json' '{ broken'

            Register-PwshToOpenCode -ErrorAction SilentlyContinue 6>$null

            (Get-Config 'opencode.jsonc').ContainsKey('mcp') | Should -BeFalse
        }

        It "treats an empty file as an empty config" {
            Set-ConfigText 'opencode.jsonc' ''

            Register-PwshToOpenCode 6>$null

            (Get-Config).mcp.pwsh.type | Should -BeExactly 'local'
        }
    }

    Context "the built-in bash tool" {
        It "-DisableBuiltInShellTools denies it without asking" {
            Register-PwshToOpenCode -DisableBuiltInShellTools 6>$null

            (Get-Config).permission.bash | Should -BeExactly 'deny'
            $global:ShellPromptCount | Should -Be 0
        }

        It "asks, and denies it when the answer is Disable" {
            $global:ShimShellChoice = 'Disable'

            Register-PwshToOpenCode 6>$null

            $global:ShellPromptCount | Should -Be 1
            (Get-Config).permission.bash | Should -BeExactly 'deny'
        }

        It "asks, and changes nothing when the answer is Keep" {
            Register-PwshToOpenCode 6>$null

            $global:ShellPromptCount | Should -Be 1
            (Get-Config).ContainsKey('permission') | Should -BeFalse
        }

        It "changes nothing when no one can answer" {
            $global:ShimShellChoice = 'CannotAsk'

            Register-PwshToOpenCode 6>$null

            (Get-Config).ContainsKey('permission') | Should -BeFalse
        }

        It "-KeepBuiltInShellTools does not ask" {
            Register-PwshToOpenCode -KeepBuiltInShellTools 6>$null

            $global:ShellPromptCount | Should -Be 0
        }

        It "does not ask when it is already denied, and keeps other permissions" {
            Set-Config 'opencode.jsonc' @{ permission = @{ bash = 'deny'; edit = 'ask' } }

            Register-PwshToOpenCode 6>$null

            $global:ShellPromptCount | Should -Be 0
            (Get-Config).permission.edit | Should -BeExactly 'ask'
        }

        It "leaves pattern rules for bash alone" {
            Set-Config 'opencode.jsonc' @{ permission = @{ bash = @{ 'git status' = 'allow'; '*' = 'ask' } } }

            Register-PwshToOpenCode -DisableBuiltInShellTools -WarningVariable warnings -WarningAction SilentlyContinue 6>$null

            (Get-Config).permission.bash.'git status' | Should -BeExactly 'allow'
            ($warnings | Out-String) | Should -Match 'rules of its own'
        }

        It "is not touched when the registration fails" {
            Set-ConfigText 'opencode.jsonc' "{ /* c */ ""theme"": ""dark"" }"

            Register-PwshToOpenCode -DisableBuiltInShellTools -ErrorAction SilentlyContinue 6>$null

            $global:ShellPromptCount | Should -Be 0
            Get-Content -LiteralPath (Join-Path $global:OpenCodeDir 'opencode.jsonc') -Raw | Should -Not -Match 'permission'
        }
    }

    Context "writing the file" {
        It "leaves no temporary file behind" {
            Register-PwshToOpenCode -DisableBuiltInShellTools 6>$null

            @(Get-ChildItem -LiteralPath $global:OpenCodeDir -Filter '*.tmp').Count | Should -Be 0
        }

        It "writes UTF-8 without a BOM" {
            Register-PwshToOpenCode 6>$null

            [System.IO.File]::ReadAllBytes((Join-Path $global:OpenCodeDir 'opencode.jsonc'))[0] | Should -Be ([byte][char]'{')
        }
    }
}

Describe "Get-OpenCodeConfigDirectory" {
    BeforeAll {
        $repoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
        $moduleAst = [System.Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $repoRoot 'Staging' 'PowerShell.MCP.psm1'), [ref]$null, [ref]$null)
        $ast = $moduleAst.FindAll({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-OpenCodeConfigDirectory'
        }, $true) | Select-Object -First 1
        . ([scriptblock]::Create($ast.Extent.Text))
        $script:RealXdg = $env:XDG_CONFIG_HOME
    }

    AfterEach { $env:XDG_CONFIG_HOME = $script:RealXdg }

    It "is ~/.config/opencode when XDG_CONFIG_HOME is not set" {
        $env:XDG_CONFIG_HOME = $null

        Get-OpenCodeConfigDirectory | Should -BeExactly (Join-Path $HOME '.config' 'opencode')
    }

    It "follows XDG_CONFIG_HOME" {
        $env:XDG_CONFIG_HOME = Join-Path ([System.IO.Path]::GetTempPath()) 'xdg-test'

        Get-OpenCodeConfigDirectory | Should -BeExactly (Join-Path $env:XDG_CONFIG_HOME 'opencode')
    }
}
