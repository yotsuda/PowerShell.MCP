namespace PowerShell.MCP
{
    /// <summary>
    /// One PowerShell.MCP console on this machine, as Get-MCPSession reports
    /// it. The consoles of one AI session share ProxyPid and AgentId.
    /// </summary>
    public sealed class ConsoleSession
    {
        /// <summary>The MCP client behind the owning proxy (Claude Code, Claude Desktop, VS Code, Cursor, ...); empty while unowned.</summary>
        public string? Client { get; set; }

        /// <summary>
        /// The conversation's name, for Claude Code only (as set with /rename),
        /// read from Claude Code's own session file; empty when it has none or
        /// it cannot be read.
        /// </summary>
        public string? SessionName { get; set; }

        /// <summary>PID of the owning proxy, one per AI session; empty while unowned.</summary>
        public int? ProxyPid { get; set; }

        /// <summary>Agent of that session: "default" for the main agent, "sa-..." for a sub-agent, "cv-..." for a conversation under the proxy's --require-agent-id.</summary>
        public string? AgentId { get; set; }

        /// <summary>PID of the console (pwsh) process.</summary>
        public int Pid { get; set; }

        /// <summary>The name the owner gave the console (e.g. Rosemary of "#11444 Rosemary").</summary>
        public string? Name { get; set; }

        /// <summary>
        /// Standby, Busy, AwaitingInput, Completed (a result is waiting to be
        /// read), UserCommand (the user is running something at the prompt),
        /// Remote (under remote control), EngineStopped, or Unknown (the
        /// console runs a PowerShell.MCP version without the status pipe, or
        /// did not answer).
        /// </summary>
        public string Status { get; set; } = "Unknown";

        /// <summary>The command running, truncated.</summary>
        public string? Command { get; set; }

        /// <summary>How long the command (or the user's command) has been running.</summary>
        public TimeSpan? Duration { get; set; }

        /// <summary>The console's current location.</summary>
        public string? Cwd { get; set; }

        /// <summary>The prompt being waited on, a remote session, a cancel in progress, or results not yet read.</summary>
        public string? Note { get; set; }

        /// <summary>PowerShell.MCP version loaded in the console; empty when Unknown.</summary>
        public string? Version { get; set; }

        /// <summary>True for the console Get-MCPSession runs in.</summary>
        public bool IsCurrent { get; set; }

        /// <summary>True when a proxy owns the console.</summary>
        public bool Owned => ProxyPid.HasValue;
    }
}
