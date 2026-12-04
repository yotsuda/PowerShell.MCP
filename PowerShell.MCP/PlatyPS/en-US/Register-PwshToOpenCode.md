---
document type: cmdlet
external help file: PowerShell.MCP-Help.xml
HelpUri: ''
Locale: ja-JP
Module Name: PowerShell.MCP
ms.date: 12/04/2026
PlatyPS schema version: 2024-05-01
title: Register-PwshToOpenCode
---

# Register-PwshToOpenCode

## SYNOPSIS

Registers PowerShell.MCP as an MCP server in OpenCode.

## SYNTAX

### Ask (Default)

```
Register-PwshToOpenCode [-ConsoleLaunch <string>] [-NoProfile] [-ConfigPath <string>] [<CommonParameters>]
```

### Disable

```
Register-PwshToOpenCode -DisableBuiltInShellTools [-ConsoleLaunch <string>] [-NoProfile] [-ConfigPath <string>]
 [<CommonParameters>]
```

### Keep

```
Register-PwshToOpenCode -KeepBuiltInShellTools [-ConsoleLaunch <string>] [-NoProfile] [-ConfigPath <string>]
 [<CommonParameters>]
```

## ALIASES

This cmdlet has no aliases.

## DESCRIPTION

Adds or updates the 'pwsh' entry under "mcp" in OpenCode's global config, as a local server whose
command is this module's proxy. The config is opencode.jsonc or opencode.json in ~/.config/opencode
(%USERPROFILE%\.config\opencode on Windows), or under $XDG_CONFIG_HOME when that is set. The file
that already has the 'pwsh' entry is edited; otherwise opencode.jsonc, then opencode.json,
whichever exists; otherwise a new opencode.jsonc. -ConfigPath names a file directly, for example a
project's opencode.json.

Existing settings are preserved. Only the first element of the entry's "command" (the proxy path)
is repointed, so the proxy flags after it, the entry's "environment", and any other field survive a
re-registration. -ConsoleLaunch and -NoProfile set those two proxy flags; a parameter that is not
given leaves its flag as it is.

OpenCode 1.19.6 aborts a tool call after 60 seconds unless the entry has a "timeout". When it has
none, the cmdlet sets "timeout": 180000 and, in its "environment", POWERSHELL_MCP_TIMEOUT_CEILING=170,
so a long command returns in the same call, as in Claude Code. An entry that already has a
"timeout" keeps it and gets no ceiling: a ceiling above the client's own limit would lose results.

OpenCode reads JSONC, but this cmdlet cannot write comments back. A file with comments is left
unchanged, with an error that shows what to add by hand. So is a file that is not valid JSON. The
new content is written to a temporary file first and then moved over the old one, so an
interrupted write cannot leave it half-written.

OpenCode can also run commands in a hidden shell of its own: the built-in bash tool. Once
registration succeeds, the cmdlet offers to disable it by setting "permission": { "bash": "deny" }
in the same file. It asks when it runs in an interactive console, including when an AI runs it
through the pwsh MCP server (the question appears in the shared console, for the user to answer).
Anywhere it cannot ask, it changes nothing and explains the parameters below instead. A
"permission.bash" that holds rules of its own is left alone.

Written in the config format of OpenCode 1.19.6, which is also what 'opencode mcp add' writes.

## EXAMPLES

### EXAMPLE 1

Register-PwshToOpenCode

Registers the server, then asks whether to disable the built-in bash tool (recommended; Yes is the
default).

### EXAMPLE 2

Register-PwshToOpenCode -DisableBuiltInShellTools

Registers the server and disables the built-in bash tool without asking.

### EXAMPLE 3

Register-PwshToOpenCode -ConfigPath .\opencode.json

Registers the server for the project in the current directory only.

## PARAMETERS

### -ConfigPath

The OpenCode config file to edit instead of the global one, for example a project's opencode.json.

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

Disables OpenCode's built-in bash tool without asking, so that every command runs in the pwsh
console where the user can see it.
If the pwsh MCP server ever fails to start, OpenCode then has no shell until "permission.bash" is
removed again.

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

Leaves the built-in bash tool as it is, without asking.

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

- [Register-PwshToClaudeCode]()
- [Register-PwshToClaudeDesktop]()
- [Get-MCPProxyPath]()
