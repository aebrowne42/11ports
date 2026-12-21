using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace ElevenPorts;

/// <summary>11ports.exe --selftest [basics|servers|stop|wsl]: all parts, or one. The parts don't share anything, so they can run side by side. Works in a temporary folder on free ports. Outside it, only one startup entry is added, and removed again.</summary>
static class SelfTest
{
    static int _failed;
    static void That(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failed++; }
    static bool Until(Func<bool> f, int seconds = 15) { for (int i = 0; i < seconds * 5; i++) { if (f()) return true; Thread.Sleep(200); } return f(); }
    static bool Up(int port) => Native.Listeners().Any(l => l.Port == port);
    static string ReadLog(string name) { using var f = new FileStream(Servers.LogPath(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return new StreamReader(f).ReadToEnd(); }
    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    public static int Run(string? part)
    {
        Paths.Data = Path.Combine(Path.GetTempPath(), "11ports-selftest-" + Environment.ProcessId);
        Directory.CreateDirectory(Paths.Data);
        var parts = new Dictionary<string, Action> { ["basics"] = () => { Parsing(); Reading(); Rights(); }, ["servers"] = DevServers, ["stop"] = StopAnything, ["wsl"] = LinuxServer };
        if (part != null && !parts.ContainsKey(part)) { Console.WriteLine($"There is no part called {part}. Parts: {string.Join(", ", parts.Keys)}"); return 2; }
        try { foreach (var p in parts) if (part == null || part == p.Key) p.Value(); }
        catch (Exception e) { That(false, "no exception: " + e); }
        finally { try { Directory.Delete(Paths.Data, true); } catch { } }
        Console.WriteLine(_failed == 0 ? "all passed" : $"{_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    static void Parsing()
    {
        That(Processes.Describe("node", "\"C:\\Program Files\\nodejs\\node.exe\" --watch server.js --x") == "node server.js", "describes node --watch server.js");
        That(Processes.Describe("python", "python -m http.server 80") == "python -m http.server 80", "describes python -m");
        That(Processes.Describe("node", "node C:\\x\\npm-cli.js run dev") == "node npm-cli.js run dev", "describes npm run dev");
        That(Startup.FindExe(@"C:\Windows\System32\cmd.exe /c x") is { } a && a.EndsWith("cmd.exe"), "finds an unquoted program");
        That(Startup.FindExe(@"%SystemRoot%\System32\svchost.exe -k x") is { } b && b.EndsWith("svchost.exe"), "expands variables");
        That(Wsl.FromWindowsPath(@"\\wsl.localhost\Ubuntu\home\a b\x") is ("Ubuntu", "/home/a b/x") && Wsl.FromWindowsPath(@"\\wsl$\Ubuntu") is ("Ubuntu", "/") && Wsl.FromWindowsPath(@"C:\x") == null, "recognizes WSL folders");
        That(new Listener("0.0.0.0", 1, 1).Open && new Listener("::", 1, 1).Open && !new Listener("127.0.0.53", 1, 1).Open && !new Listener("::1", 1, 1).Open, "knows which addresses are open to the network");

        That(Wsl.ParseDistros("U\0b\0u\0n\0t\0u\0\r\0\n\0docker-desktop\n").SequenceEqual(["Ubuntu"]) && Wsl.ParseDistros("There are no running distributions.").Count == 0, "reads the list of distributions, also from older WSL");

        const string scan = "N\tLISTEN 0 511 0.0.0.0:3000 0.0.0.0:* users:((\"node\",pid=247,fd=24))\nP\t247\t1234\t60\t2048\t/home/a/app\tapp.service\tnode server.js \nU\tId=app.service\tDescription=My app\tActiveState=active\tSubState=running\tUnitFileState=enabled\tMainPID=247\t";
        var w = Wsl.Parse("Ubuntu", scan, true);
        That(w.Items is [{ Title: "node server.js", Pid: 247, Service: "app.service", Exposed: true }] && w.Services is [{ State: "Running", StartType: "Automatic", Ports: [{ Port: 3000 }] }], "reads a WSL server and its service");
        That(!Wsl.Parse("Ubuntu", scan, false).Items[0].Exposed, "without mirrored networking a WSL port is private");

        const string docker = """{"ID":"abc","Names":"db","Image":"postgres:17","Command":"\"docker-entrypoint.s…\"","CreatedAt":"2026-12-01 10:00:00 -0500 EST","Labels":"x=1,com.docker.compose.project=shop,y=2","Ports":"0.0.0.0:5432->5432/tcp, [::]:5432->5432/tcp"}""";
        That(Docker.Parse(docker) is [{ Title: "db", Exposed: true, Started: not null, Ports: [{ Port: 5432 }] } c] && c.Subtitle.Contains("shop"), "reads a container");

        const string task = """<Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Triggers><LogonTrigger/></Triggers><Actions><Exec><Command>conhost.exe</Command><Arguments>--headless wsl.exe</Arguments></Exec></Actions></Task>""";
        That(Tasks.Read(@"\Start WSL", "Start WSL", true, task) is { AtStart: true, When: "At sign-in", IsMicrosoft: false, Command: "conhost.exe --headless wsl.exe" }, "reads a sign-in task");
    }

    static void Reading()
    {
        var procs = Processes.Scan();
        That(procs.Count > 20 && procs[Environment.ProcessId].Path == Environment.ProcessPath, "lists processes");
        That(WinServices.List() is { Count: > 50 } s && s.Any(x => x is { Name: "RpcSs", State: "Running", StartType: "Automatic", IsMicrosoft: true }), "lists services");
        string inner = Path.Combine(Paths.Data, "inner.lnk"), outer = Path.Combine(Paths.Data, "outer.lnk");
        ShellLink.Write(inner, Environment.ProcessPath!, "--tray", Paths.Data, "test"); ShellLink.Write(outer, inner, "", Paths.Data, "test");
        That(ShellLink.Read(inner) == $"\"{Environment.ProcessPath}\" --tray" && Task.Run(() => Startup.FindExe(ShellLink.Read(outer))).Result == Environment.ProcessPath, "follows a shortcut to a shortcut");
        That(Tasks.List().Count > 0, "lists scheduled tasks");
        That(Startup.List(new HashSet<string>()) != null, "lists startup entries");
        try { Processes.StopPlan(Environment.ProcessId, procs[Environment.ProcessId].Started!.Value); That(false, "refuses to stop itself"); } catch (InvalidOperationException) { That(true, "refuses to stop itself"); }
        var explorer = procs.Values.FirstOrDefault(p => p.Exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) && p.Started != null);
        if (explorer != null) try { Processes.StopPlan(explorer.Pid, explorer.Started!.Value); That(false, "refuses to stop Windows itself"); } catch (InvalidOperationException) { That(true, "refuses to stop Windows itself"); }

        var known = new KnownThings();
        That(known.New("k", ["a", "b"]).Count == 0 && known.New("k", ["a", "b", "c"]) is ["c"], "only reports what is new since the first look");
        known.Fine("new|c");
        That(new KnownThings().New("k", ["a", "b", "c"]).Count == 0, "remembers it after a restart");
    }

    /// <summary>The parts behind the administrator prompt, as far as they can be checked without one.</summary>
    static void Rights()
    {
        string me = System.Security.Principal.WindowsIdentity.GetCurrent().Name, name = $"11ports-selftest-{Environment.ProcessId}";
        foreach (bool boot in new[] { true, false })
            try { Tasks.Create(new TaskRequest(name, "echo \"a b\" && exit", Paths.Data, boot, !boot, me, 0, boot ? Servers.LogPath(name) : null), onlyCheck: true); That(true, $"Windows accepts the {(boot ? "boot" : "sign-in")} task"); }
            catch (Exception e) { That(false, $"Windows accepts the {(boot ? "boot" : "sign-in")} task: {e.Message}"); }
        That(Elevated.Perform(["svc-start", name]) == 1060 && Elevated.Perform(["svc-stop", name]) == 1060 && Elevated.Perform(["svc-type", name, "Manual"]) == 1060, "a service that doesn't exist is reported as such");
        That(Elevated.Perform(["svc-type", name, "Sometimes"]) == 87 && Elevated.Perform(["format", "c:"]) == 87, "unknown requests are refused");
        That(Elevated.Perform(["task-delete", @"\Microsoft\Windows\Defrag\ScheduledDefrag"]) != 0, "only deletes tasks it made");
        try
        {
            Startup.AddRun(name, "cmd.exe /c exit");
            StartupItem Mine() => Startup.List(new HashSet<string> { name }).Single(i => i.Id == name);
            bool on = Mine() is { Enabled: true, Mine: true }; Startup.SetEnabled(Mine(), false); bool off = !Mine().Enabled; Startup.SetEnabled(Mine(), true);
            That(on && off && Mine().Enabled, "adds a startup entry and turns it off and on");
        }
        finally { Startup.DeleteRun(name); }
        That(Startup.List(new HashSet<string>()).All(i => i.Id != name), "and removes it");
    }

    const string Server = "require('http').createServer((q,s)=>s.end(process.env.HELLO)).listen(process.env.PORT,'127.0.0.1');process.on('SIGINT',()=>{console.log('bye');process.exit()});console.log('up')";

    static bool NoNode()
    {
        if (Startup.FindOnPath("node.exe")) return false;
        Console.WriteLine("skip: this part needs Node.js"); return true;
    }

    static void DevServers()
    {
        if (NoNode()) return;
        int port = FreePort(); string folder = Path.Combine(Paths.Data, "my app"); Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "server.js"), Server);
        File.WriteAllText(Paths.Projects, """{ "note": "keep me", "projects": [ { "name": "x", "folder": "C:\\nope", "command": "node a", "custom": 1 } ] }""");
        var notes = new List<string>();
        Servers Make() { var s = new Servers((t, x) => notes.Add(t), p => Up(p) ? "someone" : null); s.Load(); return s; }
        var all = Make();
        var env = new Dictionary<string, string> { ["PORT"] = $"{port}", ["HELLO"] = "a & b" };
        all.SaveProject(null, new Project { Name = "one", Folder = folder, Command = "echo first && node server.js", Port = port, Env = env });
        all.SaveProject(null, new Project { Name = "two", Folder = folder, Command = "node server.js", Port = port, Env = env });
        var file = Paths.ReadJson(Paths.Projects)!;
        That(file["note"]!.ToString() == "keep me" && file["projects"]![0]!["custom"]!.ToString() == "1", "saving keeps what else is in projects.json");
        ServerView View(string n) => all.Tick(Up).First(v => v.Project.Name == n);

        That(all.Start("x") is { } why && why.Contains("Folder not found"), "a missing folder is reported");
        That(all.Start("one") == null && Until(() => Up(port)), "starts a server in a folder with a space");
        using var web = new System.Net.Http.HttpClient();
        That(web.GetStringAsync($"http://127.0.0.1:{port}").Result == "a & b", "passes environment variables");
        That(View("one").Status == ServerStatus.On, "says it is on");
        That(all.Start("two")?.Contains("already used") == true && View("two").Status == ServerStatus.PortTaken, "refuses a port that is in use");
        var item = Processes.Group(Processes.Scan(), Native.Listeners(), new Dictionary<int, string>(), new Dictionary<int, string> { [View("one").Pid] = "one" }).FirstOrDefault(r => r.Ports.Any(p => p.Port == port));
        That(item is { Title: "node server.js", Project: "one", Exposed: false } && item.Folder == folder, "shows it as running, with its folder and dev server");

        var again = Make();
        That(again.Tick(Up).First(v => v.Project.Name == "one").Status == ServerStatus.On, "a restarted 11ports picks it up again");

        int before = View("one").Pid;
        foreach (var p in Processes.Scan()[before].Tree().ToList()) Processes.Kill(p.Pid, p.Started!.Value);
        Until(() => !Up(port));
        That(View("one").Pid != before && Until(() => Up(port)) && notes.Contains("one stopped"), "restarts it after a crash");
        all.Stop("one");
        That(!Up(port) && View("one").Status == ServerStatus.Off, "stops it and frees the port");
        string log = ReadLog("one");
        That(log.Contains("first") && log.Contains("up") && log.Contains("bye"), "logs all output, and Ctrl+C let it say goodbye");
        That((Paths.ReadJson(Paths.State) as JsonObject)!["one"]!["pid"]!.ToString() == "0", "saves its state");
        all.Remove("two");
        That(Servers.Parse(Paths.ReadJson(Paths.Projects)).Select(p => p.Name).SequenceEqual(["x", "one"]), "removes a server from the list");
    }

    /// <summary>What the Stop button on the Running page does, on a process tree made for the test.</summary>
    static void StopAnything()
    {
        if (NoNode()) return;
        int port = FreePort();
        File.WriteAllText(Path.Combine(Paths.Data, "child.js"), $"require('http').createServer().listen({port},'127.0.0.1')");
        File.WriteAllText(Path.Combine(Paths.Data, "parent.js"), "require('child_process').spawn(process.execPath,['child.js'],{stdio:'ignore'});setInterval(()=>{},1000)");
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
        var (pid, started) = Native.StartHidden("node parent.js", Paths.Data, env, Path.Combine(Paths.Data, "t.log"));
        That(Until(() => Up(port)), "test tree is up");
        That(Processes.StopPlan(pid, started.AddSeconds(-5)).Count == 0, "a process with a different start time is left alone");
        var plan = Processes.StopPlan(pid, started);
        That(Elevated.Perform(["kill", $"{plan[^1].Pid}:{started.AddDays(-1).ToFileTime()}"]) == 0 && Up(port), "the administrator copy checks the start time too");
        Processes.Stop(pid, started, plan);
        That(Until(() => !Up(port), 5) && plan.All(p => !Processes.IsRunning(p.Pid, p.Started!.Value)), "stops a program and what it started");
    }

    static void LinuxServer()
    {
        var distro = Wsl.RunningDistros().FirstOrDefault();
        if (distro == null) { Console.WriteLine("skip WSL: no distribution is running"); return; }
        That(Wsl.Scan() != null, $"reads {distro}");
        string folder = $@"\\wsl.localhost\{distro}\tmp";
        var all = new Servers((_, _) => { }, _ => null); all.Load();
        all.SaveProject(null, new Project { Name = "tux", Folder = folder, Command = "echo \"in $PWD with $GREETING\" && sleep 987", Env = new Dictionary<string, string> { ["GREETING"] = "it's $5" } });
        int Sleeping() => int.Parse(Shell.Run("wsl.exe", ["-d", distro, "--exec", "/bin/sh", "-c", "pgrep -fxc 'sleep 987' || true"]).Out.Trim() is { Length: > 0 } s ? s : "0");
        That(all.Start("tux") == null && Until(() => Sleeping() == 1), "starts a server inside WSL");
        string log = ReadLog("tux");
        That(log.Contains("in /tmp with it's $5"), "in the right folder, with its variables, logged");
        if (_failed > 0) Console.WriteLine(log);
        all.Stop("tux");
        That(Sleeping() == 0, "stops it, leaving nothing behind in Linux");
    }
}
