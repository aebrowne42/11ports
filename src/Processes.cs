using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ElevenPorts;

record Listener(string Address, int Port, int Pid)
{
    /// <summary>True when other devices could connect (Windows Firewall may still block them).</summary>
    public bool Open => Address is "0.0.0.0" or "::" or "*" || !(Address.StartsWith("127.") || Address == "::1" || Address.StartsWith("::ffff:127."));
}

/// <summary>One Windows process. Started is null when Windows would not tell, which means it belongs to the system or another account.</summary>
class Proc
{
    public required int Pid, ParentPid;
    public required string Exe;
    public DateTime? Started;
    public TimeSpan Cpu;
    public string? Path, CommandLine, Folder;
    public long Memory;
    public Proc? Parent;
    public List<Proc> Children = [];
    public IEnumerable<Proc> Tree() => Children.SelectMany(c => c.Tree()).Prepend(this);
}

enum Origin { Windows, Wsl, Docker }

/// <summary>A row on the Running page: a program with its helper processes, a Linux process in WSL, or a container.</summary>
record RunItem
{
    public required string Key { get; init; }
    public required Origin Origin { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = "";
    public string? Distro { get; init; }
    public int Pid { get; init; }
    public DateTime? Started { get; init; }
    public long LinuxStart { get; init; }
    public string? Path { get; init; }
    public string? CommandLine { get; init; }
    public string? Folder { get; init; }
    public string Publisher { get; init; } = "";
    public string StartedBy { get; init; } = "";
    public long Memory { get; init; }
    public double Cpu { get; init; }
    public int Count { get; init; } = 1;
    public IReadOnlyList<Listener> Ports { get; init; } = [];
    public bool IsDev { get; init; }
    public bool IsSystem { get; init; }
    public bool HasWindow { get; init; }
    public bool LeftBehind { get; init; }
    public bool IsTunnel { get; init; }
    public string? Project { get; init; }
    public string? Service { get; init; }
    public bool Exposed => Ports.Any(p => p.Open);
    /// <summary>Identifies the same program across restarts, for "this is fine" and "new" marks.</summary>
    public string Identity => $"{Origin}|{Distro}|{(IsDev ? Title + "|" + Folder : Path ?? Title)}".ToLowerInvariant();
}

static partial class Processes
{
    static readonly HashSet<string> DevTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "bun", "deno", "python", "pythonw", "py", "ruby", "php", "php-cgi", "perl", "java", "javaw", "dotnet", "go", "cargo", "uvicorn", "gunicorn", "hypercorn",
        "flask", "streamlit", "jupyter", "nginx", "httpd", "caddy", "postgres", "mysqld", "mariadbd", "mongod", "redis-server", "memurai", "sqlservr", "ollama", "adb",
        "esbuild", "hugo", "air", "watchman", "cloudflared", "ngrok", "frpc", "ssh", "minikube", "kubectl", "terraform", "erl", "beam.smp", "elixir", "wrangler", "workerd"
    };
    static readonly HashSet<string> Tunnels = new(StringComparer.OrdinalIgnoreCase) { "cloudflared", "ngrok", "frpc", "bore", "localtunnel" };
    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "cmd.exe", "conhost.exe", "openconsole.exe", "powershell.exe", "pwsh.exe", "bash.exe", "sh.exe" };
    /// <summary>Stopping any of these signs you out, blanks the screen or stops Windows.</summary>
    static readonly HashSet<string> Untouchable = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "registry", "memory compression", "secure system", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe", "lsass.exe", "lsaiso.exe",
        "svchost.exe", "dwm.exe", "fontdrvhost.exe", "explorer.exe", "sihost.exe", "ctfmon.exe", "logonui.exe", "vmmem", "vmmemwsl", "[system process]"
    };

    static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
    static readonly ConcurrentDictionary<string, (string Description, string Company)> Versions = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<int, Proc> Known = [];
    static Dictionary<int, (DateTime? Started, TimeSpan Cpu)> _lastCpu = [];
    static DateTime _lastScan;
    static readonly object Gate = new();

    public static string BaseName(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
    public static bool IsTunnelName(string exe) => Tunnels.Contains(BaseName(exe));
    public static bool IsUntouchable(string exe) => Untouchable.Contains(exe);

    public static bool IsDevTool(string exe, string? path) =>
        DevTools.Contains(BaseName(exe)) || Regex.IsMatch(exe, @"^(python|pythonw|php|ruby|java|node)[\d.]*\.exe$", RegexOptions.IgnoreCase) || (path != null && BuildOutput().IsMatch(path));

    [GeneratedRegex(@"\\bin\\(x64\\|x86\\|arm64\\)?(Debug|Release)\\|\\target\\(debug|release)\\|\\go-build\d*\\", RegexOptions.IgnoreCase)]
    private static partial Regex BuildOutput();

    public static (string Description, string Company) VersionOf(string? path)
    {
        if (path == null) return ("", "");
        return Versions.GetOrAdd(path, static p =>
        {
            try { var v = FileVersionInfo.GetVersionInfo(p); return (v.FileDescription?.Trim() ?? "", v.CompanyName?.Trim() ?? ""); }
            catch { return ("", ""); }
        });
    }

    // ---------------------------------------------------------------- reading

    /// <summary>Every process, linked to its parent. A parent that is younger than its child is a reused process id, so it doesn't count.</summary>
    public static Dictionary<int, Proc> Scan()
    {
        lock (Gate)
        {
            var now = new Dictionary<int, Proc>(400);
            foreach (var (pid, parent, exe) in Native.ListProcesses())
            {
                if (pid == 0) continue;
                Known.TryGetValue(pid, out var old);
                var p = new Proc { Pid = pid, ParentPid = parent, Exe = exe };
                using (var h = Native.OpenProcess(Native.QueryLimited, false, pid))
                    if (!h.IsInvalid)
                    {
                        if (!Native.Times(h, out var started, out p.Cpu)) continue;
                        p.Started = started;
                        p.Memory = Native.PrivateBytes(h);
                        if (old != null && old.Started == started && old.Exe == exe) { p.Path = old.Path; p.CommandLine = old.CommandLine; }
                        else { p.Path = Native.ImagePath(h); p.CommandLine = Native.CommandLine(h); }
                    }
                // The working folder can change, so it isn't remembered. Only developer tools are asked: reading another program's memory can upset games.
                if (p.Started != null && IsDevTool(exe, p.Path)) p.Folder = Native.WorkingFolder(pid);
                now[pid] = p;
            }
            foreach (var p in now.Values)
                if (p.ParentPid != 0 && p.ParentPid != p.Pid && now.TryGetValue(p.ParentPid, out var up) && !(up.Started > p.Started)) { p.Parent = up; up.Children.Add(p); }
            Known.Clear();
            foreach (var kv in now) Known[kv.Key] = kv.Value;
            return now;
        }
    }

    /// <summary>Turns processes into rows: helpers that run the same program as their parent are counted with it.</summary>
    public static List<RunItem> Group(Dictionary<int, Proc> procs, List<Listener> listeners, IReadOnlyDictionary<int, string> services, IReadOnlyDictionary<int, string> projects)
    {
        var ports = listeners.ToLookup(l => l.Pid);
        var windows = Native.VisibleWindows().Select(w => w.Pid).ToHashSet();
        var time = DateTime.UtcNow; double elapsed = (time - _lastScan).TotalSeconds;
        var items = new List<RunItem>();

        foreach (var root in procs.Values)
        {
            if (root.Pid == Environment.ProcessId || (root.Parent != null && SameProgram(root, root.Parent))) continue;
            var members = Members(root).ToList();
            var own = members.SelectMany(m => ports[m.Pid]).Distinct().OrderBy(l => l.Port).ToList();
            var (what, company) = VersionOf(root.Path);
            bool dev = IsDevTool(root.Exe, root.Path);
            string? service = members.Select(m => services.GetValueOrDefault(m.Pid)).FirstOrDefault(s => s != null) ?? HostingService(root, services);
            string? project = Ancestors(root).Prepend(root).Select(a => projects.GetValueOrDefault(a.Pid)).FirstOrDefault(s => s != null);
            bool inWindows = root.Path == null || (root.Path.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase) && !dev);
            bool window = members.Any(m => windows.Contains(m.Pid));
            double cpu = elapsed is > 0.2 and < 600
                ? members.Sum(m => _lastCpu.TryGetValue(m.Pid, out var l) && l.Started == m.Started ? (m.Cpu - l.Cpu).TotalSeconds : 0) / elapsed / Environment.ProcessorCount * 100 : 0;
            // The process that listens knows best what this is: "node --watch server.js" may be a parent of the real server.
            string title = dev ? Describe(root) : what.Length > 0 ? what : BaseName(root.Exe);

            items.Add(new RunItem
            {
                Key = $"w{root.Pid}-{root.Started?.Ticks}", Origin = Origin.Windows, Title = title, Pid = root.Pid, Started = root.Started,
                Subtitle = dev ? root.Folder ?? root.Path ?? "" : root.Path ?? "", Path = root.Path, CommandLine = root.CommandLine,
                Folder = root.Folder, Publisher = company, StartedBy = Chain(root), Memory = members.Sum(m => m.Memory), Cpu = Math.Clamp(cpu, 0, 100), Count = members.Count,
                Ports = own, IsDev = dev, IsSystem = inWindows, HasWindow = window, Service = service, Project = project, IsTunnel = IsTunnelName(root.Exe),
                LeftBehind = dev && root.Parent == null && !window && service == null && project == null && root.Started != null
            });
        }
        _lastCpu = procs.Values.ToDictionary(p => p.Pid, p => (p.Started, p.Cpu)); _lastScan = time;
        return items;
    }

    static bool SameProgram(Proc a, Proc b) => a.Path != null ? string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) && !Shells.Contains(a.Exe) && !Untouchable.Contains(a.Exe) : false;
    static IEnumerable<Proc> Members(Proc p) => p.Children.Where(c => SameProgram(c, p)).SelectMany(Members).Prepend(p);
    static IEnumerable<Proc> Ancestors(Proc p) { for (var a = p.Parent; a != null; a = a.Parent) yield return a; }

    /// <summary>A program started by a service (for example postgres under its own service) belongs to that service.</summary>
    static string? HostingService(Proc p, IReadOnlyDictionary<int, string> services) =>
        Ancestors(p).TakeWhile(a => !a.Exe.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)).Select(a => services.GetValueOrDefault(a.Pid)).FirstOrDefault(s => s != null);

    static string Chain(Proc p)
    {
        var names = Ancestors(p).Where(a => !a.Exe.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)).Take(4)
            .Select(a => { var d = VersionOf(a.Path).Description; return Shells.Contains(a.Exe) || d.Length is 0 or > 40 ? BaseName(a.Exe) : d; }).ToList();
        if (names.Count == 0) return p.Started == null ? "" : "(closed since)";
        return string.Join(" ‹ ", names);
    }

    /// <summary>"node server.js" instead of a long path with twenty options.</summary>
    public static string Describe(Proc p) => Describe(BaseName(p.Exe), p.CommandLine);

    public static string Describe(string tool, string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return tool;
        if (commandLine.Contains("org.gradle.launcher.daemon")) return "Gradle daemon (java)";
        if (commandLine.Contains("KotlinCompileDaemon")) return "Kotlin compiler daemon (java)";
        var args = SplitArgs(commandLine).Skip(1).ToList();
        bool java = tool.StartsWith("java", StringComparison.OrdinalIgnoreCase), python = tool.StartsWith("py", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a == "-jar" && i + 1 < args.Count) return $"{tool} {FileName(args[i + 1])}";
            if (python && a == "-m" && i + 1 < args.Count) return string.Join(' ', args.Skip(i + 2).Where(x => !x.StartsWith('-')).Take(1).Select(FileName).Prepend($"{tool} -m {args[i + 1]}"));
            if (a is "-e" or "-c" or "--eval" or "-p") return $"{tool} {a} (inline script)";
            if (a is "-cp" or "-classpath" or "--module-path" or "-r" or "--require" or "--import" or "--loader") { i++; continue; }
            if (a.StartsWith('-')) continue;
            string first = FileName(a);
            // package tools: the interesting word is what they were asked to do
            if (!java && FileStem(first) is "npm-cli" or "npx-cli" or "pnpm" or "yarn" or "next" or "vite" or "manage" or "tsx" or "ts-node")
                return string.Join(' ', args.Skip(i + 1).Where(x => !x.StartsWith('-')).Take(2).Select(FileName).Prepend($"{tool} {first}"));
            return java ? $"{tool} {first.Split('.')[^1]}" : $"{tool} {first}";
        }
        return tool;
    }

    static string FileStem(string s) => s.Contains('.') ? s[..s.LastIndexOf('.')] : s;
    static string FileName(string s) { var t = s.TrimEnd('\\', '/'); int i = t.LastIndexOfAny(['\\', '/']); return i < 0 ? t : t[(i + 1)..]; }

    public static List<string> SplitArgs(string line)
    {
        var list = new List<string>(); var cur = new System.Text.StringBuilder(); bool quoted = false, any = false;
        foreach (char c in line)
        {
            if (c == '"') { quoted = !quoted; any = true; }
            else if (char.IsWhiteSpace(c) && !quoted) { if (any || cur.Length > 0) list.Add(cur.ToString()); cur.Clear(); any = false; }
            else cur.Append(c);
        }
        if (any || cur.Length > 0) list.Add(cur.ToString());
        return list;
    }

    // ---------------------------------------------------------------- stopping

    /// <summary>The program and everything it started, never including 11ports itself or a process Windows depends on.</summary>
    public static List<Proc> StopPlan(int pid, DateTime started)
    {
        var all = Scan();
        if (!all.TryGetValue(pid, out var root) || root.Started is not { } s || Math.Abs((s - started).TotalSeconds) > 0.01) return [];
        if (IsUntouchable(root.Exe)) throw new InvalidOperationException($"{root.Exe} is part of Windows. Stopping it would sign you out or stop the PC.");
        if (all.TryGetValue(Environment.ProcessId, out var me) && (me.Pid == pid || Ancestors(me).Any(a => a.Pid == pid)))
            throw new InvalidOperationException("11ports was started from this program, so stopping it would stop 11ports too.");
        return root.Tree().Where(p => p.Started != null && !IsUntouchable(p.Exe)).ToList();
    }

    /// <summary>Ends one process if it is still the one that was meant. Returns 0, or the Windows error code.</summary>
    public static int Kill(int pid, DateTime started)
    {
        using var h = Native.OpenProcess(Native.Terminate | Native.QueryLimited | Native.Synchronize, false, pid);
        if (h.IsInvalid) { int e = System.Runtime.InteropServices.Marshal.GetLastWin32Error(); return e == 87 ? 0 : e; }   // 87: already gone
        if (!Native.Times(h, out var actual, out _) || Math.Abs((actual - started).TotalSeconds) > 0.01) return 0;
        if (!Native.TerminateProcess(h, 1)) { int e = System.Runtime.InteropServices.Marshal.GetLastWin32Error(); return Native.WaitExit(h, 500) ? 0 : e; }
        return Native.WaitExit(h, 5000) ? 0 : 1460;
    }

    public static bool IsRunning(int pid, DateTime started)
    {
        if (pid == 0) return false;
        using var h = Native.OpenProcess(Native.QueryLimited, false, pid);
        return !h.IsInvalid && Native.Times(h, out var actual, out _) && Math.Abs((actual - started).TotalSeconds) < 2;
    }

    /// <summary>Stops a program the user picked: windows are asked to close first, the rest is ended. Parents go first so they can't restart their children.</summary>
    public static void Stop(int pid, DateTime started, List<Proc> plan)
    {
        var windows = Native.VisibleWindows().Where(w => w.Pid == pid).ToList();
        if (windows.Count > 0)
        {
            foreach (var w in windows) Native.AskToClose(w.Hwnd);
            for (int i = 0; i < 20 && IsRunning(pid, started); i++) Thread.Sleep(150);
            if (IsRunning(pid, started) && Native.VisibleWindows().Any(w => w.Pid == pid))
                throw new InvalidOperationException("It was asked to close but is still open. It may be asking you to save something.");
        }
        var denied = new List<Proc>();
        foreach (var p in plan)
        {
            int err = Kill(p.Pid, p.Started!.Value);
            if (err == 5) denied.Add(p); else if (err != 0) throw new Win32Exception(err);
        }
        if (denied.Count > 0) Elevated.Run(["kill", .. denied.Select(p => $"{p.Pid}:{p.Started!.Value.ToFileTime()}")]);
    }
}
