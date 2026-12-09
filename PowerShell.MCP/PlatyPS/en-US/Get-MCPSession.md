---
document type: cmdlet
external help file: PowerShell.MCP.dll-Help.xml
HelpUri: ''
Locale: ja-JP
Module Name: PowerShell.MCP
ms.date: 11/21/2026
PlatyPS schema version: 2024-05-01
title: Get-MCPSession
---

# Get-MCPSession

## SYNOPSIS

Lists the PowerShell.MCP consoles on this machine, the AI session that owns each one, and what it is doing.

## SYNTAX

### __AllParameterSets

```
Get-MCPSession [<CommonParameters>]
```

## ALIASES

This cmdlet has no aliases.

## DESCRIPTION

Returns one object per PowerShell.MCP console. Consoles of the same AI session share ProxyPid and
AgentId (AgentId is "default" for the main agent and "sa-..." for a sub-agent). Unowned consoles,
such as one you opened yourself and no AI has claimed yet, are listed last.

For Claude Code, SessionName is the conversation's name (as set with /rename), and the Session
column shows it in place of ProxyPid. It is read from Claude Code's own session file
(~/.claude/sessions/<pid>.json, or under CLAUDE_CONFIG_DIR), which is not a documented interface;
when the file is missing or its format changes, SessionName is empty and ProxyPid is shown.

Each object tells the console's status and, while a command runs, the command (its first line, up
to 120 characters) and how long it has been running:

- Standby: at the prompt, idle.
- Busy: running a command.
- AwaitingInput: a command is waiting at a prompt such as Read-Host. Note shows the prompt.
- Completed: an AI's command finished while the AI was away; its result is waiting to be read.
- UserCommand: you are running something at the prompt.
- Remote: under remote control from another machine. What runs in it is not shown.
- EngineStopped: the module is loaded but its engine did not start (see Restart-MCPServer).
- Unknown: the console runs an older PowerShell.MCP that cannot report its status, or did not
  answer within a second.

Get-MCPSession cannot disturb a console. It reads which session owns a console from the console's
pipe name without opening that pipe, and what the console is doing from a separate, read-only pipe
that takes no input. It shows only what the same user could already see.

Only consoles of the current pipe namespace are listed: PSMCP, or the value of
POWERSHELL_MCP_PIPE_NAME.

## EXAMPLES

### EXAMPLE 1

Get-MCPSession

   Client: Claude Code

Session Agent   Console         Status        Command                                      Cwd
------- -----   -------         ------        -------                                      ---
Billing default #40164 Etna     AwaitingInput Read-Host 'Deploy to production? (y/n)' (19s) C:\MyProj\Billing
Docs    default * #48688 K2     Busy          Get-MCPSession (0s)                          C:\Users\me
Docs    sa-1    #50320 Fuji     Busy          dotnet build (12s)                           C:\MyProj\Docs
51320   default #51112 Vesuvius Busy          Invoke-Pester (3m 05s)                       C:\MyProj\App

   Client: (unowned)

Session Agent   Console         Status        Command                                      Cwd
------- -----   -------         ------        -------                                      ---
                #44212          Standby                                                    C:\Users\me

Consoles are grouped by client and, within a client, listed by session (named ones by name,
then the others by ProxyPid), by agent (the main agent, "default", before its sub-agents,
"sa-..."), and by console; unowned consoles come last. The asterisk marks the console the
command runs in. The last Claude Code console belongs to a conversation with no name, shown by
its ProxyPid.

### EXAMPLE 2

Get-MCPSession | Where-Object Status -eq AwaitingInput | Select-Object Pid, Name, Note

Finds consoles that wait for an answer.

## PARAMETERS

### CommonParameters

This cmdlet supports the common parameters: -Debug, -ErrorAction, -ErrorVariable,
-InformationAction, -InformationVariable, -OutBuffer, -OutVariable, -PipelineVariable,
-ProgressAction, -Verbose, -WarningAction, and -WarningVariable. For more information, see
[about_CommonParameters](https://go.microsoft.com/fwlink/?LinkID=113216).

## INPUTS

## OUTPUTS

### PowerShell.MCP.ConsoleSession

Client, SessionName, ProxyPid, AgentId, Pid, Name, Status, Command, Duration, Cwd, Note, Version, IsCurrent
and Owned properties.

## NOTES

Cwd is the console's location as of its last prompt; while a command runs, a Set-Location inside
that command is not reflected yet.

## RELATED LINKS

- [Get-MCPOwner]()
- [Restart-MCPServer]()
