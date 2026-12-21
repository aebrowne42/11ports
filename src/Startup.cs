using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace ElevenPorts;

enum StartupPlace { UserRun, MachineRun, MachineRun32, UserFolder, CommonFolder, Task, StoreApp, Project }

/// <summary>Something that starts by itself.</summary>
record StartupItem
{
    public required StartupPlace Place { get; init; }
    public required string Name { get; init; }
    public string Id { get; init; } = "";            // registry value, file name or task path
    public string Command { get; init; } = "";
    public string? Exe { get; init; }
    public string When { get; init; } = "At sign-in";
    public bool Enabled { get; init; }
    public string Publisher { get; init; } = "";
    public bool IsMicrosoft { get; init; }
    public bool AtStart { get; init; } = true;       // false: a task that runs on a schedule, not at sign-in or boot
    public bool Mine { get; init; }                  // made with 11ports, so 11ports may delete it
    public string Key => $"{Place}|{Id}".ToLowerInvariant();
    public string Where => Place switch
    {
        StartupPlace.UserRun => "Registry, your account", StartupPlace.MachineRun => "Registry, all users", StartupPlace.MachineRun32 => "Registry, all users (32-bit)",
        StartupPlace.UserFolder => "Startup folder", StartupPlace.CommonFolder => "Startup folder, all users", StartupPlace.Task => "Task Scheduler",
        StartupPlace.StoreApp => "Store app", _ => "11ports dev server"
    };
}

static class Startup
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run", Run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    const string StoreApps = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    public static string UserFolder => Environment.GetFolderPath(Environment.SpecialFolder.Startup);
    static string CommonFolder => Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);

    /// <summary>Everything except scheduled tasks, which take longer to read.</summary>
    public static List<StartupItem> List(IReadOnlySet<string> mine)
    {
        var list = new List<StartupItem>();
        FromRegistry(list, StartupPlace.UserRun, mine);
        FromRegistry(list, StartupPlace.MachineRun, mine);
        FromRegistry(list, StartupPlace.MachineRun32, mine);
        FromFolder(list, StartupPlace.UserFolder, UserFolder);
        FromFolder(list, StartupPlace.CommonFolder, CommonFolder);
        FromStore(list);
        return list;
    }

    static (RegistryKey Hive, string Run, string Approved) Keys(StartupPlace p) => p switch
    {
        StartupPlace.UserRun => (Registry.CurrentUser, Run, Approved + "Run"),
        StartupPlace.MachineRun => (Registry.LocalMachine, Run, Approved + "Run"),
        StartupPlace.MachineRun32 => (Registry.LocalMachine, Run32, Approved + "Run32"),
        StartupPlace.UserFolder => (Registry.CurrentUser, "", Approved + "StartupFolder"),
        StartupPlace.CommonFolder => (Registry.LocalMachine, "", Approved + "StartupFolder"),
        _ => throw new ArgumentOutOfRangeException(nameof(p))
    };

    static void FromRegistry(List<StartupItem> list, StartupPlace place, IReadOnlySet<string> mine)
    {
        var (hive, run, _) = Keys(place);
        using var key = hive.OpenSubKey(run);
        if (key == null) return;
        foreach (var name in key.GetValueNames())
        {
            if (name == "" || key.GetValue(name) is not string cmd || cmd == "") continue;
            list.Add(Make(place, name.Trim(), name, cmd) with { Mine = place == StartupPlace.UserRun && mine.Contains(name) });
        }
    }

    static void FromFolder(List<StartupItem> list, StartupPlace place, string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.GetFiles(folder))
        {
            string name = Path.GetFileName(file);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(Make(place, Path.GetFileNameWithoutExtension(file), name, name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShellLink.Read(file) : $"\"{file}\""));
        }
    }

    static void FromStore(List<StartupItem> list)
    {
        using var root = Registry.CurrentUser.OpenSubKey(StoreApps);
        if (root == null) return;
        foreach (var package in root.GetSubKeyNames())
        {
            using var pk = root.OpenSubKey(package);
            foreach (var id in pk?.GetSubKeyNames() ?? [])
            {
                using var tk = pk!.OpenSubKey(id);
                if (tk?.GetValue("State") is not int state) continue;
                string app = package.Split('_')[0];
                list.Add(new StartupItem { Place = StartupPlace.StoreApp, Name = app.Split('.')[^1] is { Length: > 2 } s ? s : app, Id = $"{package}\\{id}", Command = $"{package} ({id})",
                    Enabled = state is 2 or 4, Publisher = app.Contains('.') ? app.Split('.')[0] : "", IsMicrosoft = app.StartsWith("Microsoft") });
            }
        }
    }

    static StartupItem Make(StartupPlace place, string name, string id, string cmd)
    {
        string? exe = FindExe(cmd); string company = Processes.VersionOf(exe).Company;
        return new StartupItem { Place = place, Name = name, Id = id, Command = cmd, Exe = exe, Publisher = company, Enabled = ReadApproval(place, id), IsMicrosoft = company.Contains("Microsoft") };
    }

    /// <summary>Task Manager's on/off switch: an odd first byte means off. No value means it was never touched, so it is on.</summary>
    static bool ReadApproval(StartupPlace place, string id)
    {
        var (hive, _, approved) = Keys(place);
        using var key = hive.OpenSubKey(approved);
        return key?.GetValue(id) is not byte[] { Length: > 0 } b || (b[0] & 1) == 0;
    }

    public static void WriteApproval(StartupPlace place, string id, bool on)
    {
        var (hive, _, approved) = Keys(place);
        var value = new byte[12];
        value[0] = (byte)(on ? 2 : 3);
        if (!on) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(value, 4);
        using var key = hive.CreateSubKey(approved, true);
        key.SetValue(id, value, RegistryValueKind.Binary);
    }

    public static void SetEnabled(StartupItem i, bool on)
    {
        switch (i.Place)
        {
            case StartupPlace.UserRun or StartupPlace.UserFolder: WriteApproval(i.Place, i.Id, on); break;
            case StartupPlace.MachineRun or StartupPlace.MachineRun32 or StartupPlace.CommonFolder: Elevated.Run(["startup-approve", i.Place.ToString(), i.Id, on ? "1" : "0"]); break;
            case StartupPlace.Task:
                try { Tasks.SetEnabled(i.Id, on); }
                catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070005)) { Elevated.Run(["task-enable", i.Id, on ? "1" : "0"]); }
                break;
            default: throw new InvalidOperationException("Windows only lets its own Settings app change this one.");
        }
    }

    public static void AddRun(string name, string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Run, true);
        if (key.GetValue(name) != null) throw new InvalidOperationException($"Something called \"{name}\" already starts at sign-in. Pick another name.");
        key.SetValue(name, command);
    }

    public static void DeleteRun(string name)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(Run, true)) key?.DeleteValue(name, false);
        using var ok = Registry.CurrentUser.OpenSubKey(Approved + "Run", true);
        ok?.DeleteValue(name, false);
    }

    // ---------------------------------------------------------------- helpers

    public static bool FindOnPath(string exe) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Any(d => File.Exists(Path.Combine(d.Trim('"', ' '), exe)));

    /// <summary>The program in a command line. Many are saved without quotes although their path has spaces, so longer and longer pieces are tried.</summary>
    public static string? FindExe(string command)
    {
        string c = Environment.ExpandEnvironmentVariables(command.Trim());
        if (c.StartsWith(@"\??\")) c = c[4..];
        if (c.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) c = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + c[11..];
        if (c == "") return null;
        if (c[0] == '"') { int end = c.IndexOf('"', 1); return end > 1 ? Existing(c[1..end]) : null; }
        for (int i = c.IndexOf(' '); i > 0; i = c.IndexOf(' ', i + 1)) if (Existing(c[..i]) is { } hit) return hit;
        return Existing(c);

        static string? Existing(string p)
        {
            try
            {
                if (File.Exists(p)) return Path.GetFullPath(p);
                if (!p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(p + ".exe")) return Path.GetFullPath(p + ".exe");
                if (p.Contains('\\')) return null;
                string sys = Path.Combine(Environment.SystemDirectory, p);
                return File.Exists(sys) ? sys : File.Exists(sys + ".exe") ? sys + ".exe" : null;
            }
            catch { return null; }
        }
    }
}

record TaskRequest(string Name, string Command, string Folder, bool AtBoot, bool Admin, string User, int DelaySeconds, string? Log);

static class Tasks
{
    public const string Folder = @"\11ports";

    static dynamic Connect()
    {
        dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        s.Connect();
        return s;
    }

    static dynamic Find(dynamic service, string path) { int i = path.LastIndexOf('\\'); return service.GetFolder(i <= 0 ? "\\" : path[..i]).GetTask(path[(i + 1)..]); }

    public static List<StartupItem> List()
    {
        var list = new List<StartupItem>();
        Walk(Connect().GetFolder("\\"), list);
        return list;
    }

    static void Walk(dynamic folder, List<StartupItem> list)
    {
        try { foreach (dynamic t in folder.GetTasks(1)) { if (Read((string)t.Path, (string)t.Name, (bool)t.Enabled, (string)t.Xml) is { } i) list.Add(i); } } catch (Exception e) when (e is COMException or UnauthorizedAccessException or FileNotFoundException) { }
        try { foreach (dynamic f in folder.GetFolders(0)) Walk(f, list); } catch (Exception e) when (e is COMException or UnauthorizedAccessException or FileNotFoundException) { }
    }

    public static StartupItem? Read(string path, string name, bool enabled, string xml)
    {
        XElement root; try { root = XDocument.Parse(xml).Root!; } catch { return null; }
        XNamespace ns = root.Name.Namespace;
        var triggers = root.Element(ns + "Triggers")?.Elements().Select(e => e.Name.LocalName).ToList() ?? [];
        bool boot = triggers.Contains("BootTrigger"), logon = triggers.Contains("LogonTrigger"), microsoft = path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);
        if (triggers.Count == 0 || (microsoft && !boot && !logon)) return null;
        var exec = root.Element(ns + "Actions")?.Element(ns + "Exec");
        string cmd = exec == null ? "(runs inside Windows)" : $"{exec.Element(ns + "Command")?.Value} {exec.Element(ns + "Arguments")?.Value}".Trim();
        string? exe = exec == null ? null : Startup.FindExe(exec.Element(ns + "Command")?.Value ?? "");
        string company = Processes.VersionOf(exe).Company;
        return new StartupItem
        {
            Place = StartupPlace.Task, Name = name, Id = path, Command = cmd, Exe = exe, Enabled = enabled, AtStart = boot || logon,
            When = boot && logon ? "At boot and sign-in" : boot ? "At boot" : logon ? "At sign-in" : triggers.Any(t => t is "CalendarTrigger" or "TimeTrigger") ? "On a schedule" : "On an event",
            // By folder, and by who made a program that isn't a general tool: "conhost.exe" in a task says nothing about who made the task.
            IsMicrosoft = microsoft || (company.Contains("Microsoft") && exe != null && !exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)),
            Publisher = exe != null && exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase) && !microsoft ? "" : company,
            Mine = path.StartsWith(Folder + "\\", StringComparison.OrdinalIgnoreCase)
        };
    }

    public static void SetEnabled(string path, bool on) => Find(Connect(), path).Enabled = on;

    public static void Delete(string path)
    {
        if (!path.StartsWith(Folder + "\\", StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
        Connect().GetFolder(Folder).DeleteTask(path[(Folder.Length + 1)..], 0);
    }

    public static void Create(TaskRequest r, bool onlyCheck = false)
    {
        dynamic service = Connect(), def = service.NewTask(0);
        def.RegistrationInfo.Description = "Made with 11ports";
        dynamic trigger = def.Triggers.Create(r.AtBoot ? 8 : 9);
        if (!r.AtBoot) trigger.UserId = r.User;
        if (r.DelaySeconds > 0) trigger.Delay = $"PT{r.DelaySeconds}S";
        dynamic action = def.Actions.Create(0);
        // conhost --headless keeps the console window away; at boot there is no desktop to show one on.
        string inner = $"/d /s /c \"({r.Command}){(r.Log != null ? $" >> \"{r.Log}\" 2>&1" : "")}\"";
        action.Path = r.AtBoot ? "cmd.exe" : "conhost.exe";
        action.Arguments = r.AtBoot ? inner : $"--headless cmd.exe {inner}";
        action.WorkingDirectory = r.Folder;
        def.Principal.UserId = r.User;
        def.Principal.LogonType = r.AtBoot ? 2 : 3;   // 2: runs without anyone signed in and without storing a password
        def.Principal.RunLevel = r.Admin ? 1 : 0;
        dynamic s = def.Settings;
        s.ExecutionTimeLimit = "PT0S"; s.DisallowStartIfOnBatteries = false; s.StopIfGoingOnBatteries = false; s.StartWhenAvailable = true;
        s.RestartCount = 3; s.RestartInterval = "PT1M"; s.MultipleInstances = 2;
        if (onlyCheck) { service.GetFolder("\\").RegisterTaskDefinition(r.Name, def, 1, null, null, r.AtBoot ? 2 : 3); return; }
        dynamic folder;
        try { folder = service.GetFolder(Folder); } catch { folder = service.GetFolder("\\").CreateFolder("11ports"); }
        // 2: create only. An existing task with this name is not replaced.
        folder.RegisterTaskDefinition(r.Name, def, 2, null, null, r.AtBoot ? 2 : 3);
    }
}
