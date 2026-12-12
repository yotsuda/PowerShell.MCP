using System.IO.MemoryMappedFiles;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PowerShell.MCP.Proxy.Services;

/// <summary>
/// Manages PowerShell console sessions
/// </summary>
public class ConsoleSessionManager
{
    private static readonly Lazy<ConsoleSessionManager> _instance = new(() => new ConsoleSessionManager());
    public static ConsoleSessionManager Instance => _instance.Value;

    private readonly object _lock = new();

    /// <summary>
    /// Base pipe name prefix for PowerShell.MCP: "PSMCP", or the value of
    /// POWERSHELL_MCP_PIPE_NAME. The consoles this proxy starts inherit the
    /// variable, so a development server registered with a different value
    /// (e.g. PSMCPDEV) and the production one never see, claim or run on
    /// each other's consoles. Must match the module's NamedPipeServer.BasePipeName.
    /// </summary>
    public static readonly string DefaultPipeName = ResolvePipeBaseName();

    internal static string ResolvePipeBaseName()
    {
        var value = Environment.GetEnvironmentVariable("POWERSHELL_MCP_PIPE_NAME");
        if (string.IsNullOrEmpty(value))
            return "PSMCP";
        // Pipe names are split on '.' to find the owner and the pwsh PID.
        if (!value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-'))
        {
            Console.Error.WriteLine($"[WARN] POWERSHELL_MCP_PIPE_NAME '{value}' ignored: use letters, digits, '_' or '-' only. Using PSMCP.");
            return "PSMCP";
        }
        return value;
    }

    /// <summary>
    /// Error message when module is not imported
    /// </summary>
    public const string ErrorModuleNotImported = "PowerShell.MCP module is not imported in existing pwsh.";

    /// <summary>
    /// The PID of this proxy process (used for pipe name filtering)
    /// </summary>
    public int ProxyPid { get; } = Process.GetCurrentProcess().Id;

    /// <summary>
    /// Per-agent session state (ActivePipeName, KnownBusyPids, KnownOwnedPids)
    /// </summary>
    private class AgentSessionState
    {
        public string? ActivePipeName { get; set; }
        public readonly HashSet<int> KnownBusyPids = new();
        /// <summary>
        /// Every console this agent has used in this proxy's lifetime and not
        /// yet seen die: active, busy or standby alike. KnownBusyPids tracks
        /// only the busy ones and is consumed on each check, so a standby
        /// console that disappeared (closed itself when idle, window closed)
        /// went unreported — the AI learned of it only when it next tried to
        /// use it, if ever. Removed by <see cref="ClearDeadPipe"/>.
        /// </summary>
        public readonly HashSet<int> KnownOwnedPids = new();
    }

    private readonly Dictionary<string, AgentSessionState> _agentSessions = new();

    /// <summary>
    /// Agent IDs for which this proxy has already acquired (spawned or
    /// reclaimed) a console at least once in its lifetime. Used to detect the
    /// "first attach" — the resume / cold-start boundary where the proxy's
    /// runtime state is fresh but the AI may still carry intent from an earlier
    /// session. Not cleared on console death (a mid-session re-attach is NOT a
    /// first attach); resets naturally when the proxy restarts (new singleton).
    /// </summary>
    private readonly HashSet<string> _attachedAgents = new();

    /// <summary>
    /// Set of agent IDs allocated to sub-agents via is_subagent=true
    /// </summary>
    private readonly HashSet<string> _allocatedSubAgentIds = new();

    /// <summary>
    /// Category index assigned to this proxy instance
    /// </summary>
    private readonly int _categoryIndex;

    /// <summary>
    /// Queue of names for this category (refilled from fixed order when exhausted)
    /// </summary>
    private readonly Queue<string> _nameQueue = new();

    /// <summary>
    /// Fixed name order established on first shuffle (reused on subsequent refills)
    /// </summary>
    private string[]? _fixedNameOrder;

    /// <summary>
    /// Maps pwsh PIDs to their assigned console title (e.g., "#12345 Sparrow")
    /// </summary>
    private readonly Dictionary<int, string> _pidToTitle = new();

    /// <summary>
    /// Maps pwsh PIDs to the cwd the AI's most recent successful (or
    /// timeout / cached) <c>execute_command</c> ended at. Captured from
    /// the DLL's response header (which now carries <c>cwd</c>) so the
    /// proxy never has to re-query a busy / dead pipe to know "where the
    /// AI thinks it is". Used to:
    ///  - inject a <c>Set-Location</c> preamble when the live cwd has
    ///    drifted (user typed <c>cd</c> in the visible console between
    ///    AI calls);
    ///  - choose <c>start_location</c> for busy-auto-route's spawn so
    ///    the new console picks up at AI's intended cwd, not the
    ///    user-touched live cwd of the busy source;
    ///  - resume at the right place after the active console died and
    ///    we had to switch to a sibling owned pipe.
    /// Cleared with <see cref="ClearDeadPipe"/> so a recycled PID can't
    /// pull a stale entry.
    /// </summary>
    private readonly Dictionary<int, string> _pidToLastAiCwd = new();

    /// <summary>
    /// Session-scoped fallback for the agent's most recently observed AI
    /// cwd, surviving the death of the per-pid <c>_pidToLastAiCwd</c>
    /// entry. Updated alongside the per-pid entry whenever a pipe reports
    /// a successful execute_command cwd. Used as the
    /// <c>start_location</c> when execute_command auto-starts a console
    /// (no surviving pipe means no per-pid entry to fall back to, but the
    /// AI was still working *somewhere* and that somewhere is the right
    /// place for the new console to land — same rationale as busy-route).
    /// Cleared only when the agent's session is evicted entirely.
    /// </summary>
    private readonly Dictionary<string, string> _agentToLastAiCwd = new();

    /// <summary>
    /// Prefix for server-generated sub-agent IDs
    /// </summary>
    private const string SubAgentIdPrefix = "sa-";

    /// <summary>
    /// Prefix for the IDs allocated under --require-agent-id. Each stands for a
    /// conversation of the client, which the user comes back to, not for a
    /// sub-agent that finishes and is gone; the console reads the prefix to keep
    /// a conversation's last console open (ConsoleLiveness in the module).
    /// </summary>
    internal const string ConversationIdPrefix = "cv-";

    /// <summary>
    /// File path for shared memory backing (cross-platform)
    /// </summary>
    private static readonly string SharedMemoryFile = Path.Combine(Path.GetTempPath(), "PowerShell.MCP.AllocatedConsoleCategories.dat");

    /// <summary>
    /// Mutex name for synchronizing access
    /// </summary>
    private const string MutexName = "PowerShell.MCP.AllocatedConsoleCategories";

    /// <summary>
    /// Shared memory layout constants
    /// </summary>
    private const int MaxEntries = 64;
    private const int EntrySize = 8;        // 4 bytes PID + 4 bytes category index
    private const int HeaderSize = 8;       // 4 bytes magic + 4 bytes count
    private const int SharedMemorySize = HeaderSize + (MaxEntries * EntrySize);
    private const int MagicNumber = 0x4D435043; // "MCPC"

    /// <summary>
    /// Console name categories - each proxy gets a unique category.
    /// Each entry pairs a category name with its word list.
    /// </summary>
    private static readonly (string Name, string[] Words)[] Categories = new[]
    {
        ("Animals",      new[] { "Cat", "Dog", "Fox", "Wolf", "Bear", "Lion", "Tiger", "Panda", "Koala", "Rabbit", "Deer", "Zebra", "Gorilla", "Horse", "Elephant" }),
        ("Zodiac",       new[] { "Aries", "Taurus", "Gemini", "Capricorn", "Leo", "Virgo", "Libra", "Scorpio", "Aquarius", "Pisces" }),
        ("Gems",         new[] { "Sapphire", "Emerald", "Diamond", "Pearl", "Opal", "Topaz", "Ruby", "Amethyst", "Jade", "Garnet", "Onyx" }),
        ("Planets",      new[] { "Venus", "Mars", "Jupiter", "Saturn", "Neptune", "Pluto", "Titan", "Europa", "Luna" }),
        ("Colors",       new[] { "Red", "Blue", "Green", "Yellow", "Cyan", "Pink", "Purple", "Brown", "Gray", "White", "Black", "Indigo" }),
        ("Flowers",      new[] { "Rose", "Lily", "Iris", "Daisy", "Lotus", "Orchid", "Tulip", "Jasmine", "Peony", "Poppy", "Magnolia", "Hibiscus", "Sunflower" }),
        ("Birds",        new[] { "Eagle", "Falcon", "Sparrow", "Robin", "Swan", "Dove", "Parrot", "Penguin", "Owl", "Flamingo", "Hawk", "Raven", "Crow" }),
        ("Trees",        new[] { "Oak", "Pine", "Maple", "Cedar", "Willow", "Birch", "Elm", "Ash", "Cypress", "Bamboo", "Sequoia" }),
        ("Mountains",    new[] { "Mt.Fuji", "Everest", "K2", "Kilimanjaro", "Mt.Olympus", "Denali", "Mt.Blanc", "Matterhorn", "Vesuvius", "Etna", "Ararat" }),
        ("Seas",         new[] { "Pacific", "Atlantic", "Arctic", "Baltic", "Caspian", "Adriatic", "Norwegian", "Arabian", "Tasman", "Caribbean", "Coral" }),
        ("Mythology",    new[] { "Zeus", "Athena", "Hermes", "Artemis", "Hera", "Hades", "Poseidon", "Demeter", "Ares", "Apollo", "Aphrodite", "Dionysus", "Prometheus", "Orpheus" }),
        ("Music",        new[] { "Jazz", "Blues", "Rock", "Soul", "Funk", "Reggae", "Pop", "Punk", "Classical", "Techno", "Disco", "Gospel" }),
        ("Weather",      new[] { "Sunny", "Cloudy", "Misty", "Sleet", "Drizzle", "Haze", "Stormy", "Foggy", "Snowy", "Frosty", "Windy", "Thunder" }),
        ("Fruits",       new[] { "Mango", "Apple", "Peach", "Grape", "Melon", "Banana", "Plum", "Lemon", "Fig", "Cherry" }),
        ("Fish",         new[] { "Salmon", "Tuna", "Goldfish", "Swordfish", "Catfish", "Trout", "Piranha", "Angelfish", "Koi", "Sardine", "Marlin" }),
        ("Vegetables",   new[] { "Carrot", "Potato", "Tomato", "Onion", "Garlic", "Pumpkin", "Bean", "Corn", "Broccoli", "Radish", "Spinach", "Celery", "Lettuce", "Cabbage" }),
        ("Dinosaurs",    new[] { "Rex", "Raptor", "Stego", "Diplo", "Tricera", "Ankylo", "Bronto", "Ptera", "Spino", "Pachy" }),
        ("Cheese",       new[] { "Cheddar", "Gouda", "Brie", "Feta", "Mozzarella", "Parmesan", "Ricotta", "Camembert", "Edam", "Mascarpone" }),
        ("Sports",       new[] { "Soccer", "Tennis", "Golf", "Baseball", "Basketball", "Rugby", "Hockey", "Volleyball", "Bowling", "Badminton", "Cricket" }),
        ("Spices",       new[] { "Cumin", "Sage", "Thyme", "Basil", "Oregano", "Paprika", "Saffron", "Clove", "Nutmeg", "Ginger", "Cinnamon", "Rosemary", "Turmeric", "Mint" }),
        ("Instruments",  new[] { "Piano", "Guitar", "Violin", "Flute", "Drums", "Harp", "Cello", "Trumpet", "Bass", "Organ", "Ukulele", "Accordion", "Saxophone" }),
        ("Dance",        new[] { "Ballet", "Tap", "Polka", "Flamenco", "Breakdance", "Waltz", "Twist", "Hip-Hop", "Tango", "Samba", "Rumba", "Mambo" }),
        ("Creatures",    new[] { "Dragon", "Griffin", "Unicorn", "Pegasus", "Phoenix", "Chimera", "Hydra", "Centaur", "Kraken", "Minotaur", "Cerberus", "Basilisk", "Leviathan" }),
        ("Stars",        new[] { "Sirius", "Vega", "Polaris", "Rigel", "Altair", "Deneb", "Betelgeuse", "Antares", "Spica", "Proxima", "Canopus", "Arcturus", "Aldebaran", "Capella", "Regulus" }),
        ("Elements",     new[] { "Helium", "Neon", "Argon", "Cobalt", "Nickel", "Copper", "Zinc", "Titanium", "Carbon", "Iron", "Platinum", "Lithium", "Silicon" }),
        ("Architecture", new[] { "Tower", "Castle", "Palace", "Manor", "Villa", "Temple", "Fortress", "Cathedral", "Abbey", "Lighthouse", "Pyramid", "Mosque", "Pagoda" }),
        ("Desserts",     new[] { "Waffle", "Crepe", "Pie", "Donut", "Cupcake", "Pancake", "Cake", "Pudding", "Muffin", "Cookie", "Brownie", "Eclair", "Macaron", "Tiramisu", "Gelato" }),
        ("Fabrics",      new[] { "Silk", "Velvet", "Cotton", "Linen", "Denim", "Satin", "Cashmere", "Tweed", "Flannel", "Suede", "Canvas", "Wool", "Jersey", "Fleece", "Nylon" }),
        ("Islands",      new[] { "Bali", "Crete", "Malta", "Sicily", "Fiji", "Tahiti", "Bermuda", "Cyprus", "Borneo", "Okinawa", "Maui", "Zanzibar" }),
        ("Vehicles",     new[] { "Car", "Bike", "Train", "Plane", "Boat", "Bus", "Taxi", "Truck", "Ship", "Subway", "Tram", "Ferry", "Yacht" }),
        ("Pasta",        new[] { "Penne", "Fusilli", "Linguine", "Ravioli", "Lasagna", "Tagliatelle", "Tortellini", "Macaroni", "Fettuccine", "Spaghetti" }),
        ("Sounds",       new[] { "Buzz", "Click", "Chirp", "Splash", "Boom", "Whisper", "Echo", "Hum", "Crackle", "Ping", "Sizzle", "Rumble", "Chime" }),
        ("House",        new[] { "Porch", "Window", "Balcony", "Attic", "Cellar", "Chimney", "Garage", "Pantry", "Hallway", "Door", "Stairs", "Roof", "Closet" }),
    };

    private ConsoleSessionManager()
    {
        _categoryIndex = InitializeCategory();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupCategory();
    }

    /// <summary>
    /// Gets the session state for the specified agent, creating it if necessary.
    /// Must be called within lock(_lock).
    /// </summary>
    private AgentSessionState GetOrCreateAgentState(string agentId)
    {
        if (!_agentSessions.TryGetValue(agentId, out var state))
        {
            state = new AgentSessionState();
            _agentSessions[agentId] = state;
        }
        return state;
    }

    /// <summary>
    /// Generates a pipe name for proxy-started consoles (format: {name}.{proxyPid}.{agentId}.{pwshPid})
    /// </summary>
    public static string GetPipeNameForPids(int proxyPid, string agentId, int pwshPid) => $"{DefaultPipeName}.{proxyPid}.{agentId}.{pwshPid}";

    /// <summary>
    /// Extracts pwsh PID from pipe name (last segment: {name}.{pwshPid} or {name}.{proxyPid}.{pwshPid})
    /// </summary>
    public static int? GetPidFromPipeName(string? pipeName)
    {
        // Null/empty is a valid "no pipe" state (e.g. an agent with no active
        // pipe); callers like GetConsoleDisplayName(string?) rely on getting
        // null back rather than an NRE so their "unknown" fallback is reached.
        if (string.IsNullOrEmpty(pipeName))
        {
            return null;
        }
        var parts = pipeName.Split('.');
        if (parts.Length > 0 && int.TryParse(parts[^1], out var pid))
        {
            return pid;
        }
        return null;
    }

    /// <summary>
    /// Records that this proxy has acquired a console for the agent, returning
    /// true only the FIRST time in the proxy's lifetime (the resume/cold-start
    /// boundary). Subsequent calls — including mid-session console-death
    /// recovery — return false. Callers use the true result to apply the
    /// new-session treatment (move to $HOME, "new server session" notice).
    /// </summary>
    public bool TryMarkFirstAttach(string agentId)
    {
        lock (_lock)
        {
            return _attachedAgents.Add(agentId); // HashSet.Add is true iff newly added
        }
    }

    /// <summary>
    /// Whether this proxy has already attached a console for the agent, without
    /// mutating the flag. For read-only checks (e.g. tests / diagnostics).
    /// </summary>
    public bool HasAttached(string agentId)
    {
        lock (_lock)
        {
            return _attachedAgents.Contains(agentId);
        }
    }

    /// <summary>
    /// Gets the active pipe name for the specified agent
    /// </summary>
    public string? GetActivePipeName(string agentId)
    {
        lock (_lock)
        {
            return GetOrCreateAgentState(agentId).ActivePipeName;
        }
    }

    /// <summary>
    /// Sets the active pipe name for the specified agent
    /// </summary>
    public void SetActivePipeName(string agentId, string? pipeName)
    {
        lock (_lock)
        {
            var state = GetOrCreateAgentState(agentId);
            state.ActivePipeName = pipeName;
            if (pipeName != null)
            {
                // A pipe in use answers: a later death is news again.
                _reportedDeadPipes.Remove(pipeName);
                var pid = GetPidFromPipeName(pipeName);
                if (pid.HasValue) state.KnownOwnedPids.Add(pid.Value);
                Console.Error.WriteLine($"[INFO] ConsoleSessionManager: Active pipe set to '{pipeName}' (agent={agentId})");
            }
        }
    }

    /// <summary>
    /// Marks a pipe as busy for the specified agent
    /// </summary>
    public void MarkPipeBusy(string agentId, int pid)
    {
        lock (_lock)
        {
            var state = GetOrCreateAgentState(agentId);
            state.KnownBusyPids.Add(pid);
            state.KnownOwnedPids.Add(pid);
        }
    }

    /// <summary>
    /// Snapshot of every console the agent has used and not yet seen die
    /// (see <c>AgentSessionState.KnownOwnedPids</c>).
    /// </summary>
    public HashSet<int> GetKnownOwnedPids(string agentId)
    {
        lock (_lock)
        {
            return new HashSet<int>(GetOrCreateAgentState(agentId).KnownOwnedPids);
        }
    }

    /// <summary>
    /// Removes a pipe from busy tracking for the specified agent
    /// </summary>
    public void UnmarkPipeBusy(string agentId, int pid)
    {
        lock (_lock)
        {
            GetOrCreateAgentState(agentId).KnownBusyPids.Remove(pid);
        }
    }

    /// <summary>
    /// Gets known busy PIDs and clears the set for the specified agent
    /// </summary>
    public HashSet<int> ConsumeKnownBusyPids(string agentId)
    {
        lock (_lock)
        {
            var state = GetOrCreateAgentState(agentId);
            var result = new HashSet<int>(state.KnownBusyPids);
            state.KnownBusyPids.Clear();
            return result;
        }
    }

    /// <summary>
    /// Clears a dead pipe from active pipe and busy tracking for the specified agent
    /// </summary>
    public void ClearDeadPipe(string agentId, string pipeName)
    {
        lock (_lock)
        {
            var state = GetOrCreateAgentState(agentId);
            if (state.ActivePipeName == pipeName)
            {
                state.ActivePipeName = null;
            }
            var pid = GetPidFromPipeName(pipeName);
            if (pid.HasValue)
            {
                state.KnownBusyPids.Remove(pid.Value);
                state.KnownOwnedPids.Remove(pid.Value);
                _pidToTitle.Remove(pid.Value);
                _pidToLastAiCwd.Remove(pid.Value);
                RemoveStaleSocket(pipeName, pid.Value, ClosedConsoleNotices.IsProcessAlive);
            }
            Console.Error.WriteLine($"[INFO] ConsoleSessionManager: Cleared dead pipe '{pipeName}' (agent={agentId})");

            // Remove empty agent session to prevent memory accumulation
            if (agentId != "default" && state.ActivePipeName == null && state.KnownBusyPids.Count == 0 && state.KnownOwnedPids.Count == 0)
            {
                _agentSessions.Remove(agentId);
                _agentToLastAiCwd.Remove(agentId);
            }
        }
    }

    /// <summary>
    /// Enumerates PowerShell.MCP Named Pipes lazily by scanning the file system.
    /// Uses yield return for lazy evaluation - stops scanning when caller stops iterating.
    /// Windows: \\.\pipe\PSMCP.*
    /// Linux/macOS: /tmp/CoreFxPipe_PSMCP.*
    /// </summary>
    /// <param name="proxyPid">If specified, only returns pipes owned by this proxy</param>
    /// <param name="agentId">If specified with proxyPid, only returns pipes for this agent (format: {name}.{proxyPid}.{agentId}.*)</param>
    public IEnumerable<string> EnumeratePipes(int? proxyPid = null, string? agentId = null)
    {
        // Build filter pattern based on proxyPid and agentId
        string filterPattern;
        if (proxyPid.HasValue && agentId != null)
            filterPattern = $"{DefaultPipeName}.{proxyPid.Value}.{agentId}.*";
        else if (proxyPid.HasValue)
            filterPattern = $"{DefaultPipeName}.{proxyPid.Value}.*";
        else
            // "PSMCP.*", not "PSMCP*": the latter also matches another base
            // name that starts the same way (PSMCPDEV.*).
            filterPattern = $"{DefaultPipeName}.*";
        return ScanPipes(filterPattern);
    }

    /// <summary>
    /// A console's read-only status pipe for Get-MCPSession:
    /// {name}-status.{pwshPid}. Must match the module's
    /// StatusPipeServer.PipeNameFor.
    /// </summary>
    internal static string StatusPipeNameFor(string pipeBaseName, int pwshPid) => $"{pipeBaseName}-status.{pwshPid}";

    private static IEnumerable<string> ScanPipes(string filterPattern)
    {
        IEnumerable<string> paths;
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        try
        {
            if (isWindows)
            {
                // Windows: Named Pipes appear in \\.\pipe\
                paths = Directory.EnumerateFiles(@"\\.\pipe\", filterPattern);
            }
            else
            {
                // Linux/macOS: .NET Named Pipes use Unix Domain Sockets at CoreFxPipe_*
                paths = UnixSocketDirectories()
                    .Where(Directory.Exists)
                    .SelectMany(dir =>
                    {
                        try { return Directory.EnumerateFiles(dir, $"CoreFxPipe_{filterPattern}"); }
                        catch { return Enumerable.Empty<string>(); }
                    });
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] EnumeratePipes: Failed to scan pipes: {ex.Message}");
            yield break;
        }

        foreach (var path in paths)
        {
            var fileName = Path.GetFileName(path);

            if (isWindows)
            {
                yield return fileName;
            }
            else
            {
                // Remove the CoreFxPipe_ prefix to get the pipe name
                yield return fileName["CoreFxPipe_".Length..];
            }
        }
    }

    /// <summary>
    /// Enumerates unowned PowerShell.MCP Named Pipes (user-started consoles not yet claimed by any proxy).
    /// Unowned: PSMCP.{pwshPid} = 2 segments
    /// Owned:   PSMCP.{proxyPid}.{agentId}.{pwshPid} = 4 segments
    /// </summary>
    public IEnumerable<string> EnumerateUnownedPipes()
    {
        foreach (var pipe in EnumeratePipes(proxyPid: null))
        {
            // EnumeratePipes already yields the bare pipe name (CoreFxPipe_ stripped on Unix).
            var segments = pipe.Split('.');
            if (segments.Length == 2 && int.TryParse(segments[^1], out _))
            {
                yield return pipe;
            }
        }
    }

    /// <summary>
    /// Where .NET puts a named pipe's Unix domain socket (CoreFxPipe_{name}):
    /// /tmp, and on macOS possibly $TMPDIR.
    /// </summary>
    internal static IReadOnlyList<string> UnixSocketDirectories()
    {
        var directories = new List<string> { "/tmp" };
        var tmpDir = Environment.GetEnvironmentVariable("TMPDIR");
        if (!string.IsNullOrEmpty(tmpDir) && tmpDir != "/tmp" && tmpDir != "/tmp/")
            directories.Add(tmpDir.TrimEnd('/'));
        return directories;
    }

    /// <summary>
    /// Linux/macOS: deletes the socket file a dead console left behind. On
    /// Windows a named pipe goes with its process; a Unix domain socket file
    /// does not, whether the console exited or was killed. Left there, every
    /// later scan found it as a pipe that does not answer and reported the
    /// console closed again, on every call (seen 2026-11-21 on RHEL 8.5: one
    /// warning per closed console, repeated in each response). Only when the
    /// process is gone: a live process behind a silent pipe (module removed,
    /// or stuck) keeps its socket.
    /// </summary>
    /// <param name="isUnix">Tests only: overrides the platform check.</param>
    /// <param name="directories">Tests only: overrides <see cref="UnixSocketDirectories"/>.</param>
    internal static void RemoveStaleSocket(string pipeName, int pid, Func<int, bool> isProcessAlive,
        bool? isUnix = null, IReadOnlyList<string>? directories = null)
    {
        if (!(isUnix ?? !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) || isProcessAlive(pid)) return;
        // The console's status pipe goes with it ({name}-status.{pid}; the
        // status pipe's own name has no further status pipe).
        var baseName = pipeName.Split('.')[0];
        var names = baseName.EndsWith("-status", StringComparison.Ordinal)
            ? new[] { pipeName }
            : new[] { pipeName, StatusPipeNameFor(baseName, pid) };
        foreach (var dir in directories ?? UnixSocketDirectories())
        {
            foreach (var name in names)
            {
                try
                {
                    var path = Path.Combine(dir, "CoreFxPipe_" + name);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        Console.Error.WriteLine($"[INFO] ConsoleSessionManager: Removed stale socket '{path}'");
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[WARN] ConsoleSessionManager: Could not remove stale socket for '{name}': {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Linux/macOS: removes the sockets other proxies' consoles left behind
    /// once that proxy and that console are both gone. A proxy cleans up only
    /// its own pipes (<see cref="ClearDeadPipe"/>), so the consoles of an
    /// earlier session that closed after it, or with it, kept their sockets in
    /// /tmp for good, one more set per restart of the client. A pipe whose
    /// proxy or console is still running — another session's — is left alone.
    /// </summary>
    public void SweepOrphanedSockets()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            SweepOrphanedSockets(
                EnumeratePipes().Concat(ScanPipes(StatusPipeNameFor(DefaultPipeName, 0)[..^1] + "*")),
                ProxyPid, ClosedConsoleNotices.IsProcessAlive);
    }

    /// <param name="isUnix">Tests only: overrides the platform check.</param>
    /// <param name="directories">Tests only: overrides <see cref="UnixSocketDirectories"/>.</param>
    internal static void SweepOrphanedSockets(IEnumerable<string> pipeNames, int ownProxyPid, Func<int, bool> isProcessAlive,
        bool? isUnix = null, IReadOnlyList<string>? directories = null)
    {
        foreach (var pipeName in pipeNames)
        {
            var segments = pipeName.Split('.');

            // A status pipe, {name}-status.{pwshPid}: gone with its console.
            // Removing a dead console's control socket takes this one too, but
            // one whose control socket went first (an earlier proxy version
            // removed only that) would otherwise stay for good.
            if (segments.Length == 2 && segments[0].EndsWith("-status", StringComparison.Ordinal))
            {
                if (int.TryParse(segments[1], out var consolePid))
                    RemoveStaleSocket(pipeName, consolePid, isProcessAlive, isUnix, directories);
                continue;
            }

            // Owned: {name}.{proxyPid}.{agentId}.{pwshPid}. Unowned pipes are
            // looked at by the discovery itself.
            if (segments.Length < 4
                || !int.TryParse(segments[1], out var proxyPid)
                || !int.TryParse(segments[^1], out var pwshPid))
                continue;
            if (proxyPid == ownProxyPid || isProcessAlive(proxyPid))
                continue;
            RemoveStaleSocket(pipeName, pwshPid, isProcessAlive, isUnix, directories);
        }
    }

    // Dead pipes already reported. A pipe whose socket could not be removed
    // (a PID reused by an unrelated process keeps it, by design) is still
    // found by every scan; it is reported once, not on every call.
    private readonly HashSet<string> _reportedDeadPipes = new();

    /// <summary>
    /// True the first time a dead pipe is reported, false after that (until the
    /// pipe is in use again, see <see cref="SetActivePipeName"/>).
    /// </summary>
    public bool TryMarkDeadPipeReported(string pipeName)
    {
        lock (_lock) { return _reportedDeadPipes.Add(pipeName); }
    }

    // Reports the AI must pass on to the user ("started a new console #7060 Silk"),
    // per agent, until the next tool response carries them.
    private readonly Dictionary<string, List<string>> _pendingUserReports = new();

    /// <summary>Queues a report for the agent's next tool response.</summary>
    public void QueueUserReport(string agentId, string report)
    {
        lock (_lock)
        {
            if (!_pendingUserReports.TryGetValue(agentId, out var list))
                _pendingUserReports[agentId] = list = new List<string>();
            list.Add(report);
        }
    }

    /// <summary>Returns and clears the agent's queued reports (empty when none).</summary>
    public List<string> TakeUserReports(string agentId)
    {
        lock (_lock)
        {
            if (!_pendingUserReports.Remove(agentId, out var list))
                return new List<string>();
            return list;
        }
    }

    /// <summary>
    /// Assigns a console name to the specified pwsh PID. Returns null if already assigned.
    /// </summary>
    /// <param name="pwshPid">The PID of the PowerShell process</param>
    /// <returns>Console name in format "#pwshPid name", or null if already titled</returns>
    public string? TryAssignNameToPid(int pwshPid)
    {
        lock (_lock)
        {
            if (_pidToTitle.ContainsKey(pwshPid))
                return null;

            if (_nameQueue.Count == 0)
                RefillNames();

            var name = _nameQueue.Dequeue();
            var title = $"#{pwshPid} {name}";
            _pidToTitle[pwshPid] = title;
            return title;
        }
    }

    /// <summary>
    /// Records the cwd the AI's most recent <c>execute_command</c> ended at
    /// for the given pwsh PID. Called after a successful (or timeout / cached)
    /// pipe call by the proxy, with the cwd field the DLL emits in its
    /// response header. Also updates the agent-scoped fallback so a later
    /// execute_command that has to auto-start a console can resume at
    /// the same place even after the pipe (and its per-pid entry) has died.
    /// Pass null to clear (e.g., on switch to a fresh console with no
    /// prior AI history) — only the per-pid entry is cleared; the
    /// agent-level fallback is preserved.
    /// </summary>
    public void SetLastAiCwd(string agentId, int pwshPid, string? cwd)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(cwd))
            {
                _pidToLastAiCwd.Remove(pwshPid);
            }
            else
            {
                _pidToLastAiCwd[pwshPid] = cwd;
                _agentToLastAiCwd[agentId] = cwd;
            }
        }
    }

    /// <summary>
    /// Returns the cwd recorded by the most recent successful AI command on
    /// this PID, or null if no AI command has executed there yet (newly
    /// claimed unowned pipe, freshly auto-started console where the AI's
    /// pipeline was redirected mid-busy, etc.). Callers should fall back
    /// to the live cwd from get_status when null.
    /// </summary>
    public string? GetLastAiCwd(int pwshPid)
    {
        lock (_lock) return _pidToLastAiCwd.TryGetValue(pwshPid, out var cwd) ? cwd : null;
    }

    /// <summary>
    /// Returns the agent-scoped cwd fallback used when no per-pid entry
    /// exists — typically because the pipe the AI was working on died
    /// before the next tool call and we now need to spawn a fresh console.
    /// Returns null when this agent has never recorded an AI cwd
    /// (brand-new agent, unowned-claim only history, etc.); callers should
    /// fall back to <c>UserProfile</c>.
    /// </summary>
    public string? GetSessionLastAiCwd(string agentId)
    {
        lock (_lock) return _agentToLastAiCwd.TryGetValue(agentId, out var cwd) ? cwd : null;
    }

    /// <summary>
    /// Gets the console title for a PID, or a fallback "PID #xxx" string if not titled.
    /// </summary>
    public string GetConsoleDisplayName(int pwshPid)
    {
        lock (_lock)
        {
            return _pidToTitle.TryGetValue(pwshPid, out var title)
                ? $"PID {title}"
                : $"PID #{pwshPid}";
        }
    }

    /// <summary>
    /// Gets the console display name from a pipe name, or a fallback string.
    /// </summary>
    public string GetConsoleDisplayName(string? pipeName)
    {
        var pid = GetPidFromPipeName(pipeName);
        return pid.HasValue ? GetConsoleDisplayName(pid.Value) : "PID #unknown";
    }

    /// <summary>
    /// Refills the name queue. On first call, shuffles category names into a fixed order.
    /// On subsequent calls, reuses the same order to avoid near-repetition of names.
    /// </summary>
    private void RefillNames()
    {
        if (_fixedNameOrder == null)
        {
            _fixedNameOrder = Categories[_categoryIndex].Words.ToArray();
            for (int i = _fixedNameOrder.Length - 1; i > 0; i--)
            {
                int j = Random.Shared.Next(i + 1);
                (_fixedNameOrder[i], _fixedNameOrder[j]) = (_fixedNameOrder[j], _fixedNameOrder[i]);
            }
        }
        foreach (var n in _fixedNameOrder) _nameQueue.Enqueue(n);
    }

    /// <summary>
    /// Initializes the category for this proxy instance using shared memory
    /// </summary>
    private int InitializeCategory()
    {
        using var mutex = new Mutex(false, MutexName, out _);

        if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("Could not acquire shared memory mutex for category initialization");

        try
        {
            using var mmf = MemoryMappedFile.CreateFromFile(SharedMemoryFile, FileMode.OpenOrCreate, null, SharedMemorySize);
            using var accessor = mmf.CreateViewAccessor();

            // Read and validate header
            int magic = accessor.ReadInt32(0);
            int count = accessor.ReadInt32(4);

            if (magic != MagicNumber)
            {
                // Initialize fresh
                accessor.Write(0, MagicNumber);
                count = 0;
            }

            // Read existing entries and clean up dead processes
            var usedCategories = new Dictionary<int, int>();
            var validEntries = new List<(int pid, int category)>();

            for (int i = 0; i < count && i < MaxEntries; i++)
            {
                int offset = HeaderSize + (i * EntrySize);
                int pid = accessor.ReadInt32(offset);
                int category = accessor.ReadInt32(offset + 4);

                if (IsProcessAlive(pid))
                {
                    usedCategories[pid] = category;
                    validEntries.Add((pid, category));
                }
            }

            // Find unused category
            var usedIndices = usedCategories.Values.ToHashSet();
            var availableIndices = Enumerable.Range(0, Categories.Length)
                .Where(i => !usedIndices.Contains(i))
                .ToList();

            int categoryIndex = availableIndices.Count > 0
                ? availableIndices[Random.Shared.Next(availableIndices.Count)]
                : Random.Shared.Next(Categories.Length); // All used, pick any randomly

            // Add this proxy's entry
            validEntries.Add((ProxyPid, categoryIndex));

            // Write back all valid entries
            accessor.Write(4, validEntries.Count);
            for (int i = 0; i < validEntries.Count; i++)
            {
                int offset = HeaderSize + (i * EntrySize);
                accessor.Write(offset, validEntries[i].pid);
                accessor.Write(offset + 4, validEntries[i].category);
            }

            Console.Error.WriteLine($"[INFO] ConsoleSessionManager: Using category {categoryIndex} '{Categories[categoryIndex].Name}' ({Categories[categoryIndex].Words[0]}, {Categories[categoryIndex].Words[1]}, ...)");
            return categoryIndex;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>
    /// Checks if a process with the given PID is still running
    /// </summary>
    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes this proxy's entry from the shared memory
    /// </summary>
    private void CleanupCategory()
    {
        try
        {
            using var mutex = new Mutex(false, MutexName, out _);
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                return; // Timeout acquiring lock - skip cleanup

            try
            {
                using var mmf = MemoryMappedFile.CreateFromFile(SharedMemoryFile, FileMode.OpenOrCreate, null, SharedMemorySize);
                using var accessor = mmf.CreateViewAccessor();

                int magic = accessor.ReadInt32(0);
                int count = accessor.ReadInt32(4);

                if (magic != MagicNumber) return;

                // Read entries, excluding this proxy
                var validEntries = new List<(int pid, int category)>();
                for (int i = 0; i < count && i < MaxEntries; i++)
                {
                    int offset = HeaderSize + (i * EntrySize);
                    int pid = accessor.ReadInt32(offset);
                    int category = accessor.ReadInt32(offset + 4);

                    if (pid != ProxyPid && IsProcessAlive(pid))
                    {
                        validEntries.Add((pid, category));
                    }
                }

                // Write back
                accessor.Write(4, validEntries.Count);
                for (int i = 0; i < validEntries.Count; i++)
                {
                    int offset = HeaderSize + (i * EntrySize);
                    accessor.Write(offset, validEntries[i].pid);
                    accessor.Write(offset + 4, validEntries[i].category);
                }
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Allocates a unique agent ID for a sub-agent (format: "sa-xxxxxxxx"), or
    /// under --require-agent-id for a conversation ("cv-xxxxxxxx").
    /// </summary>
    public string AllocateSubAgentId(bool forConversation = false)
    {
        var prefix = forConversation ? ConversationIdPrefix : SubAgentIdPrefix;
        lock (_lock)
        {
            string id;
            do
            {
                id = prefix + Guid.NewGuid().ToString("N")[..8];
            } while (!_allocatedSubAgentIds.Add(id)); // Ensure uniqueness

            Console.Error.WriteLine($"[INFO] ConsoleSessionManager: Allocated sub-agent ID '{id}'");
            return id;
        }
    }

    /// <summary>
    /// Set by --require-agent-id: a call without an allocated agent_id is
    /// refused instead of running in the shared "default" pool. Meant for
    /// clients that serve several conversations from one proxy process
    /// (Claude Desktop): their requests carry no conversation identifier, so
    /// an omitted agent_id would otherwise silently land in the console pool
    /// every other conversation uses.
    /// </summary>
    public static bool RequireAgentId { get; set; }

    /// <summary>
    /// Validates whether the given agent_id is legitimate.
    /// Returns true for "default" or any ID allocated via AllocateSubAgentId().
    /// </summary>
    public bool IsValidAgentId(string agentId)
    {
        if (agentId == "default")
            return true;

        lock (_lock)
        {
            return _allocatedSubAgentIds.Contains(agentId);
        }
    }
}
