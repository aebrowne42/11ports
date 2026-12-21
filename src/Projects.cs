using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ElevenPorts;

static class Paths
{
    /// <summary>The folder with projects.json, state.json and logs.</summary>
    public static string Data { get; set; } = "";
    public static string Projects => Path.Combine(Data, "projects.json");
    public static string State => Path.Combine(Data, "state.json");
    public static string Known => Path.Combine(Data, "known.json");
    public static string Logs => Path.Combine(Data, "logs");

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static void WriteJson(string file, JsonNode node)
    {
        // Written next to the file and moved over it, so a crash can't leave half a file.
        File.WriteAllText(file + ".tmp", node.ToJsonString(Pretty), new UTF8Encoding(false));
        File.Move(file + ".tmp", file, true);
    }
    public static JsonNode? ReadJson(string file) => JsonNode.Parse(File.ReadAllText(file), null, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
}

record Project
{
    public string Name { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Command { get; init; } = "";
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public int Port { get; init; }
    public string Url { get; init; } = "";
    public bool KeepRunning { get; init; } = true;
    public bool AutoStart { get; init; }
}

enum ServerStatus { Off, Starting, On, NoAnswer, PortTaken, Stopping }

record ServerView(Project Project, ServerStatus Status, bool Keep, bool AutoStart, int Pid, DateTime? Started, string Note, string PortOwner = "")
{
    public bool IsOn => Status is ServerStatus.On or ServerStatus.Starting or ServerStatus.NoAnswer;
}

/// <summary>Starts, watches and stops the dev servers in projects.json.</summary>
class Servers(Action<string, string> notify, Func<int, string?> whoHasPort)
{
    class Run
    {
        public int Pid; public DateTime? Started; public bool Want, Keep, Auto, Busy; public List<DateTime> Restarts = []; public string Note = "";
        public bool Alive => Started is { } s && Processes.IsRunning(Pid, s);
    }

    readonly object _gate = new();
    readonly Dictionary<string, Run> _runs = [];
    List<Project> _projects = [];
    public string? FileError { get; private set; }

    // ---------------------------------------------------------------- files

    public static List<Project> Parse(JsonNode? root)
    {
        var list = new List<Project>();
        foreach (var n in root?["projects"] as JsonArray ?? [])
        {
            if (n is not JsonObject o) continue;
            string S(string k) => o[k]?.ToString() ?? "";
            if (S("name") == "" || S("folder") == "" || S("command") == "" || list.Any(p => p.Name == S("name"))) continue;
            list.Add(new Project
            {
                Name = S("name"), Folder = S("folder"), Command = S("command"), Url = S("url"), Port = int.TryParse(S("port"), out int port) ? port : 0,
                Env = (o["env"] as JsonObject)?.ToDictionary(k => k.Key, k => k.Value?.ToString() ?? "") ?? [], KeepRunning = S("keepRunning") != "false", AutoStart = S("startWithTray") == "true"
            });
        }
        return list;
    }

    public void Load()
    {
        lock (_gate)
        {
            List<Project> list;
            try { list = File.Exists(Paths.Projects) ? Parse(Paths.ReadJson(Paths.Projects)) : []; FileError = null; }
            catch (Exception e) { FileError = $"projects.json could not be read, so the last good list is used. {e.Message}"; return; }
            JsonNode? state = null;
            try { if (File.Exists(Paths.State)) state = Paths.ReadJson(Paths.State); } catch { }
            foreach (var p in list)
            {
                if (_runs.ContainsKey(p.Name)) continue;
                var r = _runs[p.Name] = new Run { Keep = p.KeepRunning, Auto = p.AutoStart };
                if (state?[p.Name] is not JsonObject s) continue;
                r.Keep = s["keepRunning"]?.ToString() is { } k ? k == "true" : r.Keep;
                r.Auto = s["startWithTray"]?.ToString() is { } a ? a == "true" : r.Auto;
                if (int.TryParse(s["pid"]?.ToString(), out int pid) && pid != 0 && DateTimeOffset.TryParse(s["started"]?.ToString(), out var t))
                {
                    r.Pid = pid; r.Started = t.LocalDateTime;
                    if (r.Alive) r.Want = true; else { r.Pid = 0; r.Started = null; }
                }
            }
            // A server that is still on stays in the list until it is turned off, even if it was taken out of the file.
            list.AddRange(_projects.Where(old => list.All(p => p.Name != old.Name) && _runs[old.Name].Alive));
            _projects = list;
        }
    }

    void SaveState()
    {
        var o = new JsonObject();
        foreach (var p in _projects)
        {
            var r = _runs[p.Name];
            o[p.Name] = new JsonObject { ["pid"] = r.Pid, ["started"] = r.Started?.ToString("o"), ["keepRunning"] = r.Keep, ["startWithTray"] = r.Auto };
        }
        Paths.WriteJson(Paths.State, o);
    }

    /// <summary>Changes one entry of projects.json and leaves everything else in the file as it was.</summary>
    public void SaveProject(string? oldName, Project p)
    {
        lock (_gate)
        {
            var root = File.Exists(Paths.Projects) ? Paths.ReadJson(Paths.Projects) as JsonObject ?? throw new InvalidDataException("projects.json is not in the expected form.") : [];
            if (root["projects"] is not JsonArray list) root["projects"] = list = [];
            JsonObject? Entry(string name) => list.OfType<JsonObject>().FirstOrDefault(o => o["name"]?.ToString() == name);
            if (p.Name != oldName && Entry(p.Name) != null) throw new InvalidOperationException($"There is already a dev server called \"{p.Name}\".");
            if (oldName != null && p.Name != oldName && _runs.TryGetValue(oldName, out var running) && running.Alive) throw new InvalidOperationException("Stop it before giving it another name.");
            var e = oldName == null ? null : Entry(oldName);
            if (e == null) list.Add(e = []);
            e["name"] = p.Name; e["folder"] = p.Folder; e["command"] = p.Command;
            if (p.Env.Count > 0) e["env"] = new JsonObject(p.Env.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))); else e.Remove("env");
            if (p.Port > 0) e["port"] = p.Port; else e.Remove("port");
            if (p.Url != "") e["url"] = p.Url; else e.Remove("url");
            e["keepRunning"] = p.KeepRunning; e["startWithTray"] = p.AutoStart;
            Paths.WriteJson(Paths.Projects, root);
            if (oldName != null && oldName != p.Name) _runs.Remove(oldName);
            if (!_runs.TryGetValue(p.Name, out var r)) _runs[p.Name] = r = new Run();
            r.Keep = p.KeepRunning; r.Auto = p.AutoStart;
            Load(); SaveState();
        }
    }

    public void Remove(string name)
    {
        lock (_gate)
        {
            if (Paths.ReadJson(Paths.Projects) is JsonObject root && root["projects"] is JsonArray list)
            {
                foreach (var o in list.OfType<JsonObject>().Where(o => o["name"]?.ToString() == name).ToList()) list.Remove(o);
                Paths.WriteJson(Paths.Projects, root);
            }
            _projects = _projects.Where(p => p.Name != name).ToList(); _runs.Remove(name);
            SaveState();
        }
    }

    public void SetFlags(string name, bool? keep = null, bool? auto = null)
    {
        lock (_gate) { if (!_runs.TryGetValue(name, out var r)) return; r.Keep = keep ?? r.Keep; r.Auto = auto ?? r.Auto; SaveState(); }
    }

    // ---------------------------------------------------------------- starting and stopping

    public static string LogPath(string name) => Path.Combine(Paths.Logs, Regex.Replace(name, @"[^\w.-]", "_") + ".log");
    static string Mark(string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Paths.Data.ToLowerInvariant() + "|" + name)))[..16].ToLowerInvariant();
    Project? Find(string name) => _projects.FirstOrDefault(p => p.Name == name);

    /// <summary>Returns null when it started, otherwise why it didn't.</summary>
    public string? Start(string name, bool byHand = true)
    {
        Project p; Run r;
        lock (_gate)
        {
            if (Find(name) is not { } found) return "It is no longer in the list.";
            p = found; r = _runs[name];
            if (r.Busy || r.Alive) return null;
            r.Busy = true;
            if (byHand) r.Restarts.Clear();
        }
        string? problem = null;
        try
        {
            if (p.Port > 0 && whoHasPort(p.Port) is { } owner) problem = $"Port {p.Port} is already used by {owner}.";
            else
            {
                var (pid, started) = Launch(p);
                lock (_gate) { r.Pid = pid; r.Started = started; r.Want = true; r.Note = ""; SaveState(); }
            }
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException) { problem = e.Message; }
        finally { lock (_gate) { r.Busy = false; if (problem != null) { r.Want = false; r.Note = problem; } } }
        return problem;
    }

    static (int, DateTime) Launch(Project p)
    {
        foreach (var k in p.Env.Keys) if (!Regex.IsMatch(k, @"^[A-Za-z_][A-Za-z0-9_]*$")) throw new InvalidOperationException($"\"{k}\" can't be the name of an environment variable.");
        Directory.CreateDirectory(Paths.Logs);
        string log = LogPath(p.Name);
        if (File.Exists(log) && new FileInfo(log).Length > 5 << 20) File.Move(log, log + ".old", true);
        var env = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!, StringComparer.OrdinalIgnoreCase);

        string line; string? folder = null;
        if (Wsl.FromWindowsPath(p.Folder) is { } linux) line = Wsl.LaunchCommand(linux.Distro, linux.Path, p.Command, p.Env, Mark(p.Name), env);
        else
        {
            if (p.Folder.StartsWith(@"\\")) throw new InvalidOperationException("Windows can't run commands inside a network folder. Use a folder on a drive.");
            if (!Directory.Exists(p.Folder)) throw new InvalidOperationException($"Folder not found: {p.Folder}");
            foreach (var kv in p.Env) env[kv.Key] = kv.Value;
            line = $"\"{Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe"}\" /d /s /c \"{p.Command}\"";
            folder = p.Folder;
        }
        // Shared, because a program from an earlier run may still have the log open.
        using (var f = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            f.Write(Encoding.UTF8.GetBytes($"\r\n===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} starting: {p.Command}\r\n"));
        return Native.StartHidden(line, folder, env, log);
    }

    /// <summary>Ctrl+C first, so a server can finish what it is writing. Whatever is left after four seconds is ended.</summary>
    public void Stop(string name)
    {
        Project p; Run r; int pid; DateTime started;
        lock (_gate)
        {
            if (Find(name) is not { } found) return;
            p = found; r = _runs[name]; r.Want = false; r.Note = "";
            if (r.Busy) return;
            if (!r.Alive) { r.Pid = 0; r.Started = null; SaveState(); return; }
            r.Busy = true; pid = r.Pid; started = r.Started!.Value;
        }
        try
        {
            var tree = Tree(pid);
            if (Wsl.FromWindowsPath(p.Folder) is { } linux) Wsl.StopMarked(linux.Distro, Mark(name));
            else if (Native.SendCtrlC(pid)) for (int i = 0; i < 40 && tree.Any(x => Processes.IsRunning(x.Pid, x.Started!.Value)); i++) Thread.Sleep(100);
            foreach (var x in tree.Concat(Tree(pid)).DistinctBy(x => x.Pid)) Processes.Kill(x.Pid, x.Started!.Value);
        }
        finally { lock (_gate) { r.Busy = false; if (!r.Alive) { r.Pid = 0; r.Started = null; } SaveState(); } }

        List<Proc> Tree(int id) => Processes.Scan().TryGetValue(id, out var root) && root.Started is { } s && Math.Abs((s - started).TotalSeconds) < 2
            ? root.Tree().Where(x => x.Started != null).ToList() : [];
    }

    public void StartAutomatic()
    {
        foreach (var p in _projects.ToList())
            if (_runs[p.Name] is { Auto: true, Alive: false } && Start(p.Name) is { } problem) notify($"{p.Name} was not started", problem);
    }

    // ---------------------------------------------------------------- watching

    /// <summary>Called every few seconds: notices servers that stopped by themselves, and restarts them when asked to.</summary>
    public List<ServerView> Tick(Func<int, bool> listening)
    {
        List<Project> projects; lock (_gate) projects = [.. _projects];
        foreach (var p in projects)
        {
            Run r; bool again;
            lock (_gate)
            {
                if (!_runs.TryGetValue(p.Name, out r!) || r.Busy || !r.Want || r.Alive) continue;
                r.Restarts.RemoveAll(t => (DateTime.Now - t).TotalMinutes >= 5);
                again = r.Keep && r.Restarts.Count < 5;
                r.Pid = 0; r.Started = null;
                if (again) r.Restarts.Add(DateTime.Now); else { r.Want = false; r.Note = r.Keep ? "It stopped 5 times in 5 minutes, so it was left off. Its log may say why." : "It stopped by itself. Its log may say why."; SaveState(); }
            }
            if (!again) notify($"{p.Name} stopped", r.Note);
            else if (Start(p.Name, byHand: false) is { } problem) notify($"{p.Name} stopped and could not be started again", problem);
            else notify($"{p.Name} stopped", "It was started again.");
        }
        lock (_gate)
            return projects.Where(p => _runs.ContainsKey(p.Name)).Select(p =>
            {
                var r = _runs[p.Name]; bool alive = r.Alive, up = p.Port > 0 && listening(p.Port);
                var status = r.Busy ? alive ? ServerStatus.Stopping : ServerStatus.Starting
                    : alive ? p.Port == 0 || up ? ServerStatus.On : (DateTime.Now - r.Started!.Value).TotalSeconds > 20 ? ServerStatus.NoAnswer : ServerStatus.Starting
                    : up ? ServerStatus.PortTaken : ServerStatus.Off;
                return new ServerView(p, status, r.Keep, r.Auto, r.Pid, r.Started, r.Note);
            }).ToList();
    }

    public void StopAll() { List<string> names; lock (_gate) names = _projects.Where(p => _runs[p.Name].Alive).Select(p => p.Name).ToList(); Parallel.ForEach(names, Stop); }
}
