using System.Diagnostics;
using System.Management.Automation;
using System.Reflection;
using PowerShell.MCP.Services;

namespace PowerShell.MCP
{
    /// <summary>
    /// Helper class for loading embedded resources from the Resources/ folder
    /// </summary>
    public static class EmbeddedResourceLoader
    {
        public static string LoadScript(string scriptFileName)
        {
            var assembly = Assembly.GetExecutingAssembly();
            var assemblyName = assembly.GetName().Name;
            var resourceName = $"{assemblyName}.Resources.{scriptFileName}";

            using var stream = assembly.GetManifestResourceStream(resourceName) ?? throw new FileNotFoundException($"Embedded resource '{resourceName}' not found.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    /// <summary>
    /// Initialization class for PowerShell.MCP module
    /// Automatically executed when the module is imported
    /// </summary>
    public class MCPModuleInitializer : IModuleAssemblyInitializer
    {
        private static readonly object _serverLock = new();
        private static CancellationTokenSource? _tokenSource;
        private static NamedPipeServer? _namedPipeServer;
        private static StatusPipeServer? _statusPipeServer;

        // Single live handle to the owning proxy process, used for event-driven
        // disconnect detection (see WatchProxyExit). Exactly one is held at a
        // time — disposed before re-watching and on release — so reclaims don't
        // accumulate process handles.
        private static Process? _proxyExitWatcher;
        public static readonly string ServerVersion = Assembly.GetExecutingAssembly().GetName().Version!.ToString();

        /// <summary>
        /// True once the embedded polling engine has been loaded and started on
        /// the runspace. Stays false if startup was blocked (typically a
        /// transient AMSI/antivirus false positive on the embedded script).
        /// Read from the pipe-server threads to fast-fail commands instead of
        /// hanging until timeout when the engine is down.
        /// </summary>
        public static volatile bool EngineReady;

        // Last exception from a failed engine start (AMSI block, etc.), surfaced
        // by Restart-MCPServer and the engine-not-ready command response.
        private static Exception? _lastEngineError;
        public static string? LastEngineErrorMessage => _lastEngineError?.Message;

        public void OnImport()
        {
            try
            {
                // Read proxy PID from global variable (set by PowerShell.MCP.Proxy before Import-Module)
                int? proxyPid = null;
                using (var ps = System.Management.Automation.PowerShell.Create(RunspaceMode.CurrentRunspace))
                {
                    ps.AddScript("$global:PowerShellMCPProxyPid");
                    var result = ps.Invoke();
                    if (result.Count > 0 && result[0]?.BaseObject is int pid)
                    {
                        proxyPid = pid;
                    }
                }

                // Read agent ID from global variable (set by PowerShell.MCP.Proxy before Import-Module)
                string? agentId = null;
                using (var ps2 = System.Management.Automation.PowerShell.Create(RunspaceMode.CurrentRunspace))
                {
                    ps2.AddScript("$global:PowerShellMCPAgentId");
                    var agentResult = ps2.Invoke();
                    if (agentResult.Count > 0 && agentResult[0]?.BaseObject is string aid)
                    {
                        agentId = aid;
                    }
                }

                lock (_serverLock)
                {
                    // Clean up existing server if module is being re-imported (e.g., profile loaded it first)
                    if (_namedPipeServer != null)
                    {
                        try
                        {
                            _tokenSource?.Cancel();
                            _namedPipeServer.Dispose();
                        }
                        catch { }
                        _namedPipeServer = null;
                        _tokenSource = null;
                    }

                    // Create Named Pipe server with proxy PID, agent ID (if available), and pwsh PID
                    _namedPipeServer = new NamedPipeServer(proxyPid, agentId);
                    _tokenSource = new CancellationTokenSource();

                    // The read-only status pipe Get-MCPSession reads. Its name
                    // carries only this PID, so unlike the control pipe it is
                    // not restarted when the console changes owners.
                    try { _statusPipeServer?.Dispose(); } catch { }
                    _statusPipeServer = new StatusPipeServer();
                    _statusPipeServer.Start();

                    // Writes down a console that does not come back to its
                    // prompt after a cancel (diagnostics; once per process).
                    StallWatch.Start();
                }

                // Open the startup window before the engine can tick: until the
                // first prompt, a heartbeat gap is the startup command still
                // running, not a user command (ExecutionState.BeginStartup). A
                // console the module was imported into by hand is already at a
                // prompt, so it starts out complete.
                if (proxyPid.HasValue)
                {
                    ExecutionState.BeginStartup();
                }
                else
                {
                    ExecutionState.MarkStartupComplete();
                }

                // Set initial window title for unowned consoles (Proxy-launched consoles get titled immediately after)
                if (!proxyPid.HasValue)
                {
                    using var psTitle = System.Management.Automation.PowerShell.Create(RunspaceMode.CurrentRunspace);
                    psTitle.AddScript($"$Host.UI.RawUI.WindowTitle = '{ConsoleTitle.Decorate($"#{Environment.ProcessId} ____")}'");
                    psTitle.Invoke();
                }

                // Load and start the MCP polling engine. Isolated in
                // TryStartEngine so Restart-MCPServer reuses the exact same path,
                // and so a startup block (typically a transient AMSI/antivirus
                // false positive on the embedded script) degrades gracefully:
                // the module stays loaded, the pipe server still starts below,
                // and the user can retry — instead of the whole import dying.
                if (!TryStartEngine())
                {
                    var detail = (_lastEngineError?.Message ?? "unknown error").Replace("'", "''");
                    using var psWarn = System.Management.Automation.PowerShell.Create(RunspaceMode.CurrentRunspace);
                    psWarn.AddScript(
                        "Write-Warning '[PowerShell.MCP] Console engine failed to start: " + detail +
                        ". Often a transient antivirus/AMSI false positive. The module is loaded but " +
                        "commands are unavailable until it starts — run ''Restart-MCPServer'' to retry. " +
                        "If it persists, see https://github.com/yotsuda/PowerShell.MCP (it may be " +
                        "Constrained Language Mode / WDAC or an AV policy).'");
                    psWarn.Invoke();
                }

                // Start Named Pipe Server
                CancellationToken token;
                NamedPipeServer server;
                lock (_serverLock)
                {
                    token = _tokenSource!.Token;
                    server = _namedPipeServer!;
                }
                Task.Run(async () =>
                {
                    try
                    {
                        await server.StartAsync(token);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[ERROR] Named Pipe server failed: {ex.Message}");
                    }
                }, token);

                // Arm event-driven disconnect detection for proxy-launched
                // (owned) consoles. Unowned consoles have no proxy to watch.
                if (proxyPid.HasValue)
                {
                    WatchProxyExit(proxyPid.Value);
                    // Only the proxy's launch command sets the proxy PID global
                    // before this import (a claim does not), so this tells a
                    // console a proxy started from a window the user opened.
                    ConsoleLiveness.MarkLaunchedByProxy();
                    // Publish this owned console's liveness marker so idle
                    // standby siblings can elect a single survivor and reap
                    // themselves. Unowned consoles never participate.
                    ConsoleLiveness.SetOwned(proxyPid.Value, agentId);
                }
            }
            catch (Exception ex)
            {
                // Output warning message for errors
                using (var ps = System.Management.Automation.PowerShell.Create(RunspaceMode.CurrentRunspace))
                {
                    ps.AddScript($"Write-Warning '[PowerShell.MCP] Failed to start: {ex.Message.Replace("'", "''")}'");
                    ps.Invoke();
                }
            }
        }

        /// <summary>
        /// Loads and starts the embedded MCP polling engine on the CURRENT
        /// runspace (home thread). Uses ScriptBlock invocation, which runs
        /// in-context — NOT a nested Runspace pipeline — so it is equally safe
        /// to call from OnImport and from a function's execution thread
        /// (Restart-MCPServer). ScriptBlock.Create triggers the AMSI content
        /// scan, so an antivirus block surfaces as a caught exception here and
        /// leaves EngineReady false rather than tearing down the module. The
        /// engine script is idempotent (its setup block no-ops when
        /// $global:McpTimer already exists), so calling this while already
        /// running is harmless.
        /// </summary>
        /// <returns>True if the engine is running after this call.</returns>
        public static bool TryStartEngine()
        {
            try
            {
                var pollingScript = EmbeddedResourceLoader.LoadScript("MCPPollingEngine.ps1");
                ScriptBlock.Create(pollingScript).Invoke();
                EngineReady = true;
                _lastEngineError = null;
                return true;
            }
            catch (Exception ex)
            {
                EngineReady = false;
                _lastEngineError = ex;
                return false;
            }
        }

        /// <summary>
        /// Message returned when a command arrives while the engine is not
        /// running. Centralized so the pipe-server fast-fail and any caller
        /// surface identical, actionable guidance.
        /// </summary>
        public static string GetEngineNotReadyMessage()
        {
            const string baseMsg =
                "[PowerShell.MCP] The console engine is not running — startup was blocked, " +
                "usually a transient antivirus/AMSI false positive. Run 'Restart-MCPServer' in " +
                "this console to retry. If it persists it may be Constrained Language Mode / WDAC " +
                "or an AV policy — see https://github.com/yotsuda/PowerShell.MCP.";
            var detail = _lastEngineError?.Message;
            return string.IsNullOrEmpty(detail) ? baseMsg : baseMsg + " Last error: " + detail;
        }

        /// <summary>
        /// Gets current location and drive information
        /// </summary>
        public static string GetCurrentLocation()
        {
            try
            {
                // Use existing MCPLocationProvider.ps1 script
                var locationCommand = EmbeddedResourceLoader.LoadScript("MCPLocationProvider.ps1");

                // Execute silently with state management
                var result = McpServerHost.ExecuteSilentCommand(locationCommand);

                // Replace "Pipeline" with "get_current_location" in status line
                return result.Replace("Pipeline executed", "get_current_location executed");
            }
            catch (Exception ex)
            {
                return $"Error getting current location: {ex.Message}";
            }
        }
        /// <summary>
        /// Claims this console for a specific proxy by restarting the Named Pipe server with new name.
        /// Called when a proxy connects to an unowned console.
        /// </summary>
        /// <param name="proxyPid">The PID of the proxy claiming this console</param>
        /// <param name="agentId">Agent ID for console isolation</param>
        /// <returns>The new pipe name after claiming</returns>
        public static string? ClaimConsole(int proxyPid, string? agentId = null)
        {
            lock (_serverLock)
            {
                if (_namedPipeServer == null || _tokenSource == null)
                    return null;

                try
                {
                    // Stop current server
                    _tokenSource.Cancel();
                    _namedPipeServer.Dispose();

                    // Create new server with proxy PID and agent ID
                    _namedPipeServer = new NamedPipeServer(proxyPid, agentId);
                    _tokenSource = new CancellationTokenSource();

                    // Capture for closure
                    var server = _namedPipeServer;
                    var token = _tokenSource.Token;

                    // Start new server
                    Task.Run(async () =>
                    {
                        try
                        {
                            await server.StartAsync(token);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[ERROR] Named Pipe server failed (ClaimConsole): {ex.Message}");
                        }
                    }, token);

                    // The new owner names the console itself (set_window_title);
                    // until then it has no name of that owner's.
                    ConsoleTitle.ForgetName();

                    // Arm event-driven disconnect detection for the new owner.
                    WatchProxyExit(proxyPid);
                    // (Re)publish this console's liveness marker for the new
                    // owner — a reclaimed console rejoins reaping fresh.
                    ConsoleLiveness.SetOwned(proxyPid, agentId);

                    return _namedPipeServer.PipeName;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[ERROR] ClaimConsole failed: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>
        /// Releases this console from proxy ownership by restarting the Named Pipe server as unowned.
        /// Called when the owning proxy process is detected as dead.
        /// </summary>
        /// <returns>The new unowned pipe name, or null on failure</returns>
        public static string? ReleaseConsole()
        {
            lock (_serverLock)
            {
                if (_namedPipeServer == null || _tokenSource == null)
                    return null;

                try
                {
                    // Stop current server
                    _tokenSource.Cancel();
                    _namedPipeServer.Dispose();

                    // Discard the dead session's undrained output so the now-unowned
                    // console reports 'standby' (idle, claimable) rather than
                    // 'completed' — _cachedOutputs is static and survives the server
                    // restart below, so without this a freshly-connecting AI would
                    // drain the previous session's output as if it were its own.
                    ExecutionState.ClearCachedOutputs();

                    // Proxy is gone — release its process handle and stop watching.
                    StopWatchingProxyExitInternal();

                    // The name was the gone proxy's; an unowned console has none.
                    ConsoleTitle.ForgetName();

                    // Drop this console's liveness marker: once unowned it must
                    // not take part in its old group's keeper election (and a
                    // stale marker must not linger for the group).
                    ConsoleLiveness.SetUnowned();

                    // Create new server without proxy PID (unowned: 2-segment pipe name)
                    _namedPipeServer = new NamedPipeServer(null);
                    _tokenSource = new CancellationTokenSource();

                    // Capture for closure
                    var server = _namedPipeServer;
                    var token = _tokenSource.Token;

                    // Start new server
                    Task.Run(async () =>
                    {
                        try
                        {
                            await server.StartAsync(token);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[ERROR] Named Pipe server failed (ReleaseConsole): {ex.Message}");
                        }
                    }, token);

                    return _namedPipeServer.PipeName;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[ERROR] ReleaseConsole failed: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>
        /// Registers an OS-level wait on the owning proxy process so its exit is
        /// detected immediately (event-driven) instead of via the slow ~5s
        /// liveness poll. The Exited handler runs on a thread-pool thread and
        /// only sets a flag (ExecutionState.SignalProxyExited); the runspace's
        /// polling-engine timer consumes it and performs the thread-affine
        /// ReleaseConsole + disconnect notice on the home thread. Holds exactly
        /// one Process/handle at a time, so reclaims don't leak handles.
        /// </summary>
        public static void WatchProxyExit(int proxyPid)
        {
            lock (_serverLock)
            {
                StopWatchingProxyExitInternal();
                // Drop any stale signal from a previous proxy so this fresh
                // watch doesn't make the engine release immediately.
                ExecutionState.ConsumeProxyExited();
                try
                {
                    var proc = Process.GetProcessById(proxyPid);
                    proc.EnableRaisingEvents = true;
                    proc.Exited += (_, _) => ExecutionState.SignalProxyExited();
                    _proxyExitWatcher = proc;
                    // Race: the proxy may have exited between GetProcessById and
                    // the Exited subscription. HasExited closes that window.
                    if (proc.HasExited) ExecutionState.SignalProxyExited();
                }
                catch
                {
                    // Proxy already gone / inaccessible — treat as exited so the
                    // engine releases on its next tick.
                    ExecutionState.SignalProxyExited();
                }
            }
        }

        /// <summary>Stops watching the proxy and releases the held handle.</summary>
        public static void StopWatchingProxyExit()
        {
            lock (_serverLock) { StopWatchingProxyExitInternal(); }
        }

        private static void StopWatchingProxyExitInternal()
        {
            if (_proxyExitWatcher != null)
            {
                try { _proxyExitWatcher.Dispose(); } catch { }
                _proxyExitWatcher = null;
            }
        }

        /// <summary>
        /// Gets the current pipe name for this console.
        /// </summary>
        /// <returns>The pipe name, or null if not initialized</returns>
        public static string? GetPipeName()
        {
            lock (_serverLock)
            {
                return _namedPipeServer?.PipeName;
            }
        }
    }
}
