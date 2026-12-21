using System.IO;
using System.Text.Json.Nodes;

namespace ElevenPorts;

enum FindingAction { None, StopRun, ShowRunning, ShowStartup, ShowServices, ShowServers, SwitchLauncher }

/// <summary>One thing on the Overview page that may need the user.</summary>
record Finding(string Key, string Title, string Detail, FindingAction Action = FindingAction.None, string ActionText = "", string Target = "", bool Warn = false);

record Snapshot
{
    public IReadOnlyList<ServerView> Servers { get; init; } = [];
    public IReadOnlyList<RunItem> Running { get; init; } = [];
    public IReadOnlyList<ServiceItem> Services { get; init; } = [];
    public IReadOnlyList<StartupItem> Startup { get; init; } = [];
    public IReadOnlyList<Finding> Findings { get; init; } = [];
    public IReadOnlyList<string> Problems { get; init; } = [];
    public bool Ready { get; init; }
}

/// <summary>Remembers what was seen before, so that only new things are pointed out, and what the user said is fine.</summary>
class KnownThings
{
    readonly HashSet<string> _seen = [], _fine = [];
    public HashSet<string> MyRunEntries { get; } = [];
    readonly HashSet<string> _baseline = [];   // kinds that have been recorded once; the first look at a kind reports nothing
    readonly object _gate = new();

    public KnownThings()
    {
        try
        {
            if (!File.Exists(Paths.Known) || Paths.ReadJson(Paths.Known) is not JsonObject o) return;
            void Load(string k, HashSet<string> into) { foreach (var n in o[k] as JsonArray ?? []) if (n != null) into.Add(n.ToString()); }
            Load("seen", _seen); Load("fine", _fine); Load("myRunEntries", MyRunEntries); Load("baseline", _baseline);
        }
        catch { }
    }

    public void Save()
    {
        lock (_gate)
        {
            JsonArray A(HashSet<string> s) => new(s.Order().Select(x => (JsonNode?)x).ToArray());
            Paths.WriteJson(Paths.Known, new JsonObject { ["baseline"] = A(_baseline), ["myRunEntries"] = A(MyRunEntries), ["fine"] = A(_fine), ["seen"] = A(_seen) });
        }
    }

    public bool IsFine(string key) { lock (_gate) return _fine.Contains(key); }
    public void Fine(string key) { lock (_gate) { _fine.Add(key); if (key.StartsWith("new|")) _seen.Add(key[4..]); } Save(); }
    public void See(string key) { lock (_gate) _seen.Add(key); Save(); }

    public List<string> New(string kind, IEnumerable<string> keys)
    {
        var all = keys.ToList(); if (all.Count == 0) return [];
        lock (_gate)
        {
            if (!_baseline.Add(kind)) return all.Where(k => !_seen.Contains(k)).ToList();
            foreach (var k in all) _seen.Add(k);
        }
        Save();
        return [];
    }
}

/// <summary>Watches everything on background threads and hands the window one consistent picture at a time.</summary>
class Engine
{
    public event Action? Changed;
    public event Action<string, string>? Notify;
    public Snapshot Now { get; private set; } = new();
    public Servers Servers { get; }
    public KnownThings Known { get; } = new();
    /// <summary>With the window closed only the dev servers are watched closely; the rest is looked at once a minute.</summary>
    public volatile bool Watching;

    readonly AutoResetEvent _fast = new(false), _slow = new(false);
    volatile bool _stop;
    volatile WslScan _wsl = WslScan.Empty;
    volatile List<RunItem> _docker = [];
    volatile List<StartupItem> _tasks = [];
    volatile List<Listener> _listeners = [];
    volatile bool _slowDone;
    readonly HashSet<string> _announced = [];
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _problems = new();

    public Engine() => Servers = new Servers((t, x) => Notify?.Invoke(t, x), WhoHasPort);

    public void Start()
    {
        Servers.Load();
        new Thread(SlowLoop) { IsBackground = true, Name = "slow" }.Start();
        new Thread(FastLoop) { IsBackground = true, Name = "fast" }.Start();
    }

    public void Stop() { _stop = true; _fast.Set(); _slow.Set(); }
    public void Refresh(bool everything = false) { if (everything) { _tasksRead = default; _slow.Set(); } _full = default; _fast.Set(); }

    void Try(string what, Action a) { try { a(); _problems.TryRemove(what, out _); } catch (Exception e) { _problems[what] = $"{what}: {e.Message}"; } }

    // ---------------------------------------------------------------- slow things: WSL, Docker, scheduled tasks

    DateTime _tasksRead;
    void SlowLoop()
    {
        while (!_stop)
        {
            Try("WSL could not be read", () => _wsl = Wsl.Scan());
            Try("Docker could not be read", () => _docker = Docker.Scan());
            if ((DateTime.Now - _tasksRead).TotalSeconds > 60) { _tasksRead = DateTime.Now; Try("Scheduled tasks could not be read", () => _tasks = Tasks.List()); }
            _slowDone = true; _fast.Set();
            _slow.WaitOne(Watching ? 8000 : 60000);
        }
    }

    // ---------------------------------------------------------------- the rest

    DateTime _full;
    IReadOnlyList<ServiceItem> _services = []; IReadOnlyList<StartupItem> _startup = []; IReadOnlyList<RunItem> _running = [];

    void FastLoop()
    {
        Try("Dev servers could not be started", Servers.StartAutomatic);
        while (!_stop)
        {
            Try("Something went wrong while looking", Look);
            Changed?.Invoke();
            _fast.WaitOne(3000);
        }
    }

    void Look()
    {
        var listeners = Native.Listeners(); _listeners = listeners;
        var ports = listeners.Select(l => l.Port).Concat(_wsl.Items.SelectMany(i => i.Ports).Select(p => p.Port)).ToHashSet();
        var servers = Servers.Tick(ports.Contains);
        double age = (DateTime.Now - _full).TotalSeconds;
        if (age > (Watching ? 2.5 : 60))
        {
            _full = DateTime.Now;
            Try("Services could not be read", () => _services = WinServices.List());
            Try("Startup entries could not be read", () => _startup = Startup.List(Known.MyRunEntries));
            var pids = _services.Where(s => s.Pid != 0).GroupBy(s => s.Pid).ToDictionary(g => g.Key, g => g.Count() == 1 ? g.First().Name : $"{g.First().Name} and {g.Count() - 1} more");
            var mine = servers.Where(s => s.Pid != 0).ToDictionary(s => s.Pid, s => s.Project.Name);
            var windows = Processes.Group(Processes.Scan(), listeners, pids, mine);
            _running = Merge(windows, _wsl.Items, _docker, servers);
        }
        servers = servers.Select(s => s.Status == ServerStatus.PortTaken && _running.FirstOrDefault(r => r.Ports.Any(p => p.Port == s.Project.Port)) is { } r
            ? s with { PortOwner = (r.Service ?? r.Title) + (r.Origin == Origin.Wsl ? $" in WSL ({r.Distro})" : r.Origin == Origin.Docker ? " in Docker" : "") } : s).ToList();
        var byPid = _running.Where(r => r.Origin == Origin.Windows && r.Service != null).GroupBy(r => r.Service!).ToDictionary(g => g.Key, g => (IReadOnlyList<Listener>)g.SelectMany(r => r.Ports).ToList());
        var services = _wsl.Services.Concat(_services.Select(s => byPid.TryGetValue(s.Name, out var p) ? s with { Ports = p } : s)).ToList();
        var startup = servers.Where(s => s.AutoStart).Select(s => new StartupItem { Place = StartupPlace.Project, Name = s.Project.Name, Id = s.Project.Name, Command = s.Project.Command, Enabled = true, When = "When 11ports starts", Publisher = "You", Mine = true })
            .Concat(_startup).Concat(_tasks).ToList();
        var findings = _slowDone ? Find(servers, _running, services, startup) : [];
        Now = new Snapshot { Servers = servers, Running = _running, Services = services, Startup = startup, Findings = findings, Ready = _slowDone,
            Problems = [.. _problems.Values, .. Servers.FileError is { } e ? new[] { e } : []] };
        Announce(findings);
    }

    /// <summary>WSL and Docker pass their ports on through a Windows program. The row that says what is really behind the port wins.</summary>
    public static List<RunItem> Merge(List<RunItem> windows, List<RunItem> wsl, List<RunItem> docker, IReadOnlyList<ServerView> servers)
    {
        var inside = wsl.Concat(docker).SelectMany(i => i.Ports).Select(p => p.Port).ToHashSet();
        var relays = new[] { "wslrelay.exe", "com.docker.backend.exe" };
        var kept = windows.Select(w => relays.Contains(Path.GetFileName(w.Path ?? "").ToLowerInvariant()) ? w with { Ports = w.Ports.Where(p => !inside.Contains(p.Port)).ToList() } : w);
        var marked = wsl.Select(l => l.Ports.Count > 0 && servers.FirstOrDefault(s => s.IsOn && s.Project.Port > 0 && Wsl.FromWindowsPath(s.Project.Folder) != null && l.Ports.Any(p => p.Port == s.Project.Port)) is { } s
            ? l with { Project = s.Project.Name } : l);
        return [.. marked, .. docker, .. kept];
    }

    /// <summary>Looks again right now, including inside WSL: with mirrored networking Windows doesn't know about ports in use there.</summary>
    string? WhoHasPort(int port)
    {
        var hit = Native.Listeners().FirstOrDefault(l => l.Port == port);
        if (Wsl.Installed) try { _wsl = Wsl.Scan(); } catch (Exception e) when (e is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        if (_wsl.Items.FirstOrDefault(i => i.Ports.Any(p => p.Port == port)) is { } l) return $"{l.Service ?? l.Title} in WSL ({l.Distro})";
        if (hit == null) return null;
        var procs = Processes.Scan();
        return procs.TryGetValue(hit.Pid, out var p) ? $"{Processes.Describe(p)}{(p.Folder != null ? $" in {p.Folder}" : "")}, process {p.Pid}" : $"process {hit.Pid}";
    }

    // ---------------------------------------------------------------- what is worth pointing out

    List<Finding> Find(List<ServerView> servers, IReadOnlyList<RunItem> running, List<ServiceItem> services, List<StartupItem> startup)
    {
        var list = new List<Finding>();
        string launcher = Path.Combine(Startup.UserFolder, "Dev servers.lnk");
        if (startup.Any(s => s.Place == StartupPlace.UserFolder && s.Id == "Dev servers.lnk" && s.Command.Contains("wscript", StringComparison.OrdinalIgnoreCase)))
            list.Add(new("old-launcher", "The old Dev servers script still starts at sign-in", "Switch to have this app start instead. The script itself is not deleted.", FindingAction.SwitchLauncher, "Switch", launcher));

        foreach (var s in servers.Where(s => s.Note != "" || s.Status == ServerStatus.NoAnswer))
            list.Add(new($"server|{s.Project.Name}|{s.Note}", s.Note != "" ? $"{s.Project.Name} is off" : $"{s.Project.Name} is on but doesn't answer on port {s.Project.Port}", s.Note != "" ? s.Note : "Its log may say why.", FindingAction.ShowServers, "Show", s.Project.Name, true));

        foreach (var k in New("startup", startup.Where(s => s.Place != StartupPlace.Project && !s.IsMicrosoft && !s.Mine && s.Id != UI.Launcher.FileName), s => s.Key))
            list.Add(new("new|" + k.Key, $"New: {k.Name} {(k.AtStart ? "now starts by itself" : "now runs by itself")}", $"{k.When}, from {k.Where}. {k.Command}", FindingAction.ShowStartup, "Show", k.Name, true));
        // Updaters put their version in the service name, so digits are left out: a new version is not a new service.
        foreach (var s in New("service", services.Where(s => !s.IsMicrosoft && !System.Text.RegularExpressions.Regex.IsMatch(s.Name, "_[0-9a-f]{5,}$")), s => "service|" + System.Text.RegularExpressions.Regex.Replace(s.Key, @"[\d.]+", "#").ToLowerInvariant()))
            list.Add(new("new|service|" + System.Text.RegularExpressions.Regex.Replace(s.Key, @"[\d.]+", "#").ToLowerInvariant(), $"New: the service {s.Display} was installed", $"{s.StartType}, {s.State.ToLowerInvariant()}. {(s.IsWsl ? $"In WSL ({s.Source})." : s.Publisher)}", FindingAction.ShowServices, "Show", s.Name, true));

        foreach (var r in running.Where(r => r.IsTunnel))
            list.Add(new("tunnel|" + r.Identity, $"{r.Title} is running{In(r)}", "This kind of program can make a server on this PC reachable from the internet.", FindingAction.ShowRunning, "Show", r.Title, true));

        foreach (var r in running.Where(r => r.Exposed && !r.IsSystem && r.Service is null && r.Origin != Origin.Docker || r.Origin != Origin.Windows && r.Exposed).DistinctBy(r => r.Identity))
            list.Add(new("open|" + r.Identity, $"{r.Title} accepts connections from other devices{In(r)}", $"Port {string.Join(", ", r.Ports.Where(p => p.Open).Select(p => p.Port).Distinct())} is open to your network, unless a firewall blocks it. {r.Subtitle}", FindingAction.ShowRunning, "Show", r.Title, true));

        foreach (var g in running.Where(r => r.LeftBehind).GroupBy(r => r.Identity))
            list.Add(new("left|" + g.Key, $"{g.First().Title} was left behind", $"What started it has closed. Running for {Text.Age(g.First().Started)}, using {Text.Size(g.Sum(r => r.Memory))}. {g.First().Subtitle}", FindingAction.StopRun, "Stop", g.First().Key));

        foreach (var g in startup.Where(s => s is { Enabled: true, AtStart: true, Exe: not null, Place: not StartupPlace.Project }).Where(s => !s.Exe!.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)).GroupBy(s => s.Exe!, StringComparer.OrdinalIgnoreCase))
            if (g.Count() > 1 && g.Select(s => s.Where).Distinct().Count() > 1)
                list.Add(new("twice|" + g.Key.ToLowerInvariant(), $"{g.First().Name} is set to start {(g.Count() == 2 ? "twice" : $"{g.Count()} times")}", $"From: {string.Join(" and ", g.Select(s => s.Where))}. One of them is enough.", FindingAction.ShowStartup, "Show", Path.GetFileNameWithoutExtension(g.Key)));

        return list.Where(f => !Known.IsFine(f.Key)).DistinctBy(f => f.Key).ToList();

        static string In(RunItem r) => r.Origin == Origin.Wsl ? $", in WSL ({r.Distro})" : r.Origin == Origin.Docker ? ", in Docker" : "";
    }

    IEnumerable<T> New<T>(string kind, IEnumerable<T> items, Func<T, string> key)
    {
        var byKey = items.GroupBy(key).ToDictionary(g => g.Key, g => g.First());
        // WSL has its own baseline per distribution: one that is started later would otherwise look like a pile of new services.
        if (kind == "service")
            return byKey.GroupBy(kv => (kv.Value as ServiceItem)!.Source).SelectMany(g => Known.New("service|" + g.Key, g.Select(kv => kv.Key))).Select(k => byKey[k]).ToList();
        return Known.New(kind, byKey.Keys).Select(k => byKey[k]).ToList();
    }

    void Announce(List<Finding> findings)
    {
        foreach (var f in findings.Where(f => f.Key.StartsWith("new|")))
            if (_announced.Add(f.Key)) Notify?.Invoke(f.Title[5..] is { Length: > 1 } t ? char.ToUpper(t[0]) + t[1..] : f.Title, f.Detail);
    }
}

static class Text
{
    public static string Age(DateTime? t)
    {
        if (t is not { } s) return "";
        var d = DateTime.Now - s;
        return d.TotalMinutes < 1 ? "under a minute" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min" : d.TotalDays < 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : $"{(int)d.TotalDays} d {d.Hours} h";
    }
    public static string Size(long b) => b <= 0 ? "" : b < 1L << 30 ? $"{Math.Max(1, b >> 20)} MB" : $"{b / (double)(1L << 30):0.0} GB";
}
