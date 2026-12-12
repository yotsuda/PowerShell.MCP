---
document type: cmdlet
external help file: PowerShell.MCP-Help.xml
HelpUri: ''
Locale: ja-JP
Module Name: PowerShell.MCP
ms.date: 12/12/2026
PlatyPS schema version: 2024-05-01
title: Add-PwshMcp
---

# Add-PwshMcp

## SYNOPSIS

Adds PowerShell.MCP to an AI client as its "pwsh" MCP server.

## SYNTAX

### Ask (Default)

```
Add-PwshMcp [-Client] <string[]> [-ConsoleLaunch <string>] [-NoProfile] [-ConfigPath <string>]
 [<CommonParameters>]
```

### Disable

```
Add-PwshMcp [-Client] <string[]> -DisableBuiltInShellTools [-ConsoleLaunch <string>] [-NoProfile]
 [-ConfigPath <string>] [<CommonParameters>]
```

### Keep

```
Add-PwshMcp [-Client] <string[]> -KeepBuiltInShellTools [-ConsoleLaunch <string>] [-NoProfile]
 [-ConfigPath <string>] [<CommonParameters>]
```

## ALIASES

This cmdlet has no aliases.

## DESCRIPTION

Adds the 'pwsh' entry to the configuration of each client named by -Client, with this module's proxy
as its command, or updates the entry that is already there. Run it again after Update-Module to
point the clients at the proxy of the version just installed. An entry that is already there keeps
its arguments (proxy flags such as --no-profile), its environment variables (settings such as
POWERSHELL_MCP_TIMEOUT_CEILING) and any other field: only its command is repointed. -ConsoleLaunch
and -NoProfile set those two proxy flags; a parameter that is not given leaves its flag as it is. A
legacy 'PowerShell' entry that points at PowerShell.MCP.Proxy is removed.

ClaudeCode

Adds the server at user scope, through the claude CLI. It serves both the Claude Code CLI and the
local Code sessions of the Claude Desktop app, which read the same settings. (A cloud Code session
does not run servers on this machine.)

'claude mcp add' refuses a name that is already registered, so an existing user-scope entry is read
as stored in Claude Code's .claude.json, removed, and added again with 'claude mcp add-json' with
its command repointed. If it cannot be added, the old one is put back. An entry at local or project
scope for the current directory takes precedence over the user-scope entry there. It is left alone,
and a warning names it.

Claude Code can also run commands in hidden shells of its own: the built-in Bash and PowerShell
tools. The user cannot see what runs there, and the AI tends to reach for them out of habit. Once
the server is added, the cmdlet offers to disable them by adding "Bash" and "PowerShell" to
permissions.deny in the user settings (~/.claude/settings.json, or settings.json under
CLAUDE_CONFIG_DIR).

ClaudeDesktop

Adds the server for the Claude Desktop app's chat sessions, in its claude_desktop_config.json. (A
Code session in the app reads Claude Code's settings: add it there with -Client ClaudeCode.) The
file is found where the installed Claude Desktop reads it. On Windows that is
%LOCALAPPDATA%\Claude-Data\claude_<id>\ for the Microsoft Store version from 3.1623 on, the
package's LocalCache\Roaming\Claude\ for older Store versions (unless the file is in
%APPDATA%\Claude\ and not there, which is then the one the app reads), and %APPDATA%\Claude\
otherwise.

OpenCode

Adds the server under "mcp" in OpenCode's global config, as a local server. The config is
opencode.jsonc or opencode.json in ~/.config/opencode (%USERPROFILE%\.config\opencode on Windows), or
under $XDG_CONFIG_HOME when that is set. The file that already has the 'pwsh' entry is edited;
otherwise opencode.jsonc, then opencode.json, whichever exists; otherwise a new opencode.jsonc.
Written in the config format of OpenCode 1.19.6, which is also what 'opencode mcp add' writes.

OpenCode 1.19.6 aborts a tool call after 60 seconds unless the entry has a "timeout". When it has
none, the cmdlet sets "timeout": 180000 and, in its "environment", POWERSHELL_MCP_TIMEOUT_CEILING=170,
so a long command returns in the same call, as in Claude Code. An entry that already has a
"timeout" keeps it and gets no ceiling: a ceiling above the client's own limit would lose results.

OpenCode reads JSONC, but this cmdlet cannot write comments back. A file with comments is left
unchanged, with an error that shows what to add by hand.

OpenCode can also run commands in a hidden shell of its own: the built-in bash tool. Once the server
is added, the cmdlet offers to disable it by setting "permission": { "bash": "deny" } in the same
file. A "permission.bash" that holds rules of its own is left alone.

For every client

A config file that is not valid JSON is left unchanged, with an error. The new content is written
to a temporary file first and then moved over the old one, so an interrupted write cannot leave it
half-written.

The question about the built-in shell tools is asked when the cmdlet runs in an interactive
console, including when an AI runs it through the pwsh MCP server (the question appears in the
shared console, for the user to answer). Anywhere it cannot ask, it changes nothing and explains
-DisableBuiltInShellTools and -KeepBuiltInShellTools instead.

## EXAMPLES

### EXAMPLE 1

Add-PwshMcp ClaudeCode

Adds the server to Claude Code, then asks whether to disable the built-in shell tools (recommended;
Yes is the default).

### EXAMPLE 2

Add-PwshMcp ClaudeCode -DisableBuiltInShellTools

Adds the server and disables the built-in shell tools without asking.

### EXAMPLE 3

Update-Module PowerShell.MCP
Add-PwshMcp ClaudeCode, ClaudeDesktop

Points Claude Code and Claude Desktop at the proxy of the version just installed.

### EXAMPLE 4

Add-PwshMcp ClaudeDesktop -ConsoleLaunch Minimized

Adds the server with consoles opening minimized, without taking the keyboard focus. Later runs keep
the option.

### EXAMPLE 5

Add-PwshMcp OpenCode -ConfigPath .\opencode.json

Adds the server for the project in the current directory only.

## PARAMETERS

### -Client

The clients to add the server to: ClaudeCode, ClaudeDesktop, OpenCode, or several of them.

```yaml
Type: System.String[]
DefaultValue: ''
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: (All)
  Position: 0
  IsRequired: true
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues:
- ClaudeCode
- ClaudeDesktop
- OpenCode
HelpMessage: ''
```

### -ConfigPath

The config file to edit instead of the one the cmdlet finds, for one client: ClaudeDesktop (a
claude_desktop_config.json that Claude Desktop reads from somewhere this cmdlet does not look) or
OpenCode (for example a project's opencode.json).

```yaml
Type: System.String
DefaultValue: ''
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: (All)
  Position: Named
  IsRequired: false
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### -ConsoleLaunch

Sets the proxy's --console-launch option: how consoles open on Windows.
Minimized opens a minimized classic console window that never takes the keyboard focus; Handoff is
the launch before 1.17.0; Auto, the default, removes the option.
Not given, the entry keeps what it has. No effect on macOS and Linux.

```yaml
Type: System.String
DefaultValue: ''
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: (All)
  Position: Named
  IsRequired: false
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues:
- Auto
- Handoff
- Minimized
HelpMessage: ''
```

### -DisableBuiltInShellTools

Disables the client's built-in shell tools without asking, so that every command runs in the pwsh
console where the user can see it: Bash and PowerShell in Claude Code, bash in OpenCode.
If the pwsh MCP server ever fails to start, the client then has no shell until they are allowed
again (removed from permissions.deny in Claude Code, "permission.bash" removed in OpenCode). Claude
Desktop's chat sessions have no such tools.

```yaml
Type: System.Management.Automation.SwitchParameter
DefaultValue: False
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: Disable
  Position: Named
  IsRequired: false
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### -KeepBuiltInShellTools

Leaves the client's built-in shell tools as they are, without asking.

```yaml
Type: System.Management.Automation.SwitchParameter
DefaultValue: False
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: Keep
  Position: Named
  IsRequired: false
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### -NoProfile

Adds the proxy's --no-profile option, so consoles start without your $PROFILE.
-NoProfile:$false removes it. Not given, the entry keeps what it has.

```yaml
Type: System.Management.Automation.SwitchParameter
DefaultValue: False
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: (All)
  Position: Named
  IsRequired: false
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### CommonParameters

This cmdlet supports the common parameters: -Debug, -ErrorAction, -ErrorVariable,
-InformationAction, -InformationVariable, -OutBuffer, -OutVariable, -PipelineVariable,
-ProgressAction, -Verbose, -WarningAction, and -WarningVariable. For more information, see
[about_CommonParameters](https://go.microsoft.com/fwlink/?LinkID=113216).

## INPUTS

## OUTPUTS

### System.Object

None.

## NOTES

## RELATED LINKS

- [Get-MCPProxyPath]()
