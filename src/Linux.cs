using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ElevenPorts;

static class Shell
{
    public static (int Code, string Out, string Err) Run(string exe, IEnumerable<string> args, string? input = null, int timeoutMs = 15000)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false) };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["WSL_UTF8"] = "1";
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        if (input != null) p.StandardInput.Write(input.Replace("\r", ""));
        p.StandardInput.Close();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } throw new TimeoutException($"{Path.GetFileName(exe)} did not answer within {timeoutMs / 1000} seconds."); }
        Task.WaitAll([o, e], 3000);
        return (p.ExitCode, o.IsCompleted ? o.Result : "", e.IsCompleted ? e.Result : "");
    }
}

record WslScan(List<RunItem> Items, List<ServiceItem> Services)
{
    public static readonly WslScan Empty = new([], []);
}

/// <summary>
/// Looks inside WSL distributions that are already running; it never starts one. Reading other accounts' processes and changing
/// system units needs root, which WSL gives to its Windows owner without a password.
/// </summary>
static partial class Wsl
{
    static readonly string Exe = Path.Combine(Environment.SystemDirectory, "wsl.exe");

    /// <summary>
    /// Asked of the registry, not of wsl.exe: Windows has a wsl.exe even without WSL, and that one offers to install it and waits for a key.
    /// </summary>
    public static bool Installed
    {
        get
        {
            if (!File.Exists(Exe)) return false;
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            return key?.SubKeyCount > 0;
        }
    }


    const string ScanScript = """
        net=$(ss -ltnpH 2>/dev/null)
        printf '%s\n' "$net" | sed 's/^/N\t/'
        for p in $( { printf '%s\n' "$net" | grep -o 'pid=[0-9]*' | cut -d= -f2; pgrep -x 'cloudflared|ngrok|frpc'; } | sort -un ); do
          [ -r /proc/$p/stat ] || continue
          set -- $(sed 's/.*) //' /proc/$p/stat)
          printf 'P\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$p" "${20}" "$(ps -o etimes= -p $p | tr -d ' ')" "$(ps -o rss= -p $p | tr -d ' ')" "$(readlink /proc/$p/cwd)" "$(grep -o '[^/]*\.service' /proc/$p/cgroup | tail -1)" "$(tr '\0' ' ' < /proc/$p/cmdline)"
        done
        for f in /etc/systemd/system/*.service; do
          [ -f "$f" ] && [ ! -L "$f" ] && systemctl show -p Id,Description,ActiveState,SubState,UnitFileState,MainPID "${f##*/}" | tr '\n' '\t' | sed 's/^/U\t/;s/$/\n/'
        done
        exit 0
        """;

    public static List<string> RunningDistros()
    {
        if (!Installed) return [];
        var (code, o, _) = Shell.Run(Exe, ["--list", "--running", "--quiet"]);
        return code != 0 ? [] : ParseDistros(o);
    }

    /// <summary>Older versions of WSL answer in UTF-16, and with a sentence when nothing is running.</summary>
    public static List<string> ParseDistros(string text) =>
        text.Replace("\0", "").Replace("\uFEFF", "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(d => Regex.IsMatch(d, @"^[\w.-]+$") && !d.StartsWith("docker-desktop")).ToList();

    public static WslScan Scan()
    {
        var all = new WslScan([], []);
        foreach (var d in RunningDistros())
        {
            var (_, o, _) = Shell.Run(Exe, ["-d", d, "-u", "root", "--exec", "/bin/sh", "-s"], ScanScript);
            var one = Parse(d, o, Mirrored());
            all.Items.AddRange(one.Items); all.Services.AddRange(one.Services);
        }
        return all;
    }

    /// <summary>With mirrored networking a Linux server sits directly on this PC's addresses. Otherwise WSL has its own private network.</summary>
    static bool Mirrored()
    {
        try { return Regex.IsMatch(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig")), @"^\s*networkingMode\s*=\s*mirrored", RegexOptions.IgnoreCase | RegexOptions.Multiline); }
        catch { return false; }
    }

    public static WslScan Parse(string distro, string text, bool mirrored)
    {
        var ports = new List<Listener>(); var procs = new List<string[]>(); var services = new List<ServiceItem>();
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split('\t');
            if (f[0] == "N" && f.Length > 1)
            {
                var c = f[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (c.Length < 5) continue;
                int colon = c[3].LastIndexOf(':');
                if (!int.TryParse(c[3][(colon + 1)..], out int port)) continue;
                string addr = Regex.Replace(c[3][..colon].Trim('[', ']'), "%.*", "");
                if (!mirrored && (addr is "0.0.0.0" or "::" or "*")) addr = "127.0.0.1";
                foreach (Match m in PidPattern().Matches(f[1])) ports.Add(new Listener(addr, port, int.Parse(m.Groups[1].Value)));
            }
            else if (f[0] == "P" && f.Length >= 8) procs.Add(f);
            else if (f[0] == "U")
            {
                var v = f.Skip(1).Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
                if (!v.TryGetValue("Id", out var id)) continue;
                string active = v.GetValueOrDefault("ActiveState", ""), file = v.GetValueOrDefault("UnitFileState", "");
                services.Add(new ServiceItem
                {
                    Source = distro, Name = id, Display = id.EndsWith(".service") ? id[..^8] : id, Description = v.GetValueOrDefault("Description", ""),
                    State = active switch { "active" => "Running", "failed" => "Failed", "activating" => "Starting", "deactivating" => "Stopping", _ => "Stopped" },
                    StartType = file switch { "enabled" or "enabled-runtime" => "Automatic", "masked" => "Disabled", "static" => "On demand", _ => "Manual" },
                    Pid = int.TryParse(v.GetValueOrDefault("MainPID"), out int pid) ? pid : 0, Publisher = "systemd", Path = $"/etc/systemd/system/{id}"
                });
            }
        }
        var items = new List<RunItem>();
        foreach (var f in procs)
        {
            int pid = int.Parse(f[1]); string cmd = f[7].Trim(), unit = f[6];
            string tool = cmd.Split(' ')[0].Split('/')[^1].TrimEnd(':');
            if (tool is "systemd-resolved" or "init" or "systemd-resolve") continue;
            var own = ports.Where(p => p.Pid == pid).Distinct().OrderBy(p => p.Port).ToList();
            items.Add(new RunItem
            {
                Key = $"l{distro}-{pid}-{f[2]}", Origin = Origin.Wsl, Distro = distro, Pid = pid, LinuxStart = long.TryParse(f[2], out long s) ? s : 0, Title = Processes.Describe(tool, cmd),
                Subtitle = f[5], Folder = f[5], CommandLine = cmd, Started = long.TryParse(f[3], out long age) ? DateTime.Now.AddSeconds(-age) : null,
                Memory = long.TryParse(f[4], out long kb) ? kb * 1024 : 0, Ports = own, IsDev = true, IsTunnel = Processes.IsTunnelName(tool),
                Service = unit is "" or "init.scope" || unit.StartsWith("user@") ? null : unit, StartedBy = unit is "" or "init.scope" || unit.StartsWith("user@") ? "" : $"systemd ({unit})", Publisher = distro
            });
        }
        for (int i = 0; i < services.Count; i++)
            services[i] = services[i] with { Ports = items.Where(x => x.Service == services[i].Name).SelectMany(x => x.Ports).ToList() };
        return new WslScan(items, services);
    }

    [GeneratedRegex(@"pid=(\d+)")] private static partial Regex PidPattern();

    // ---------------------------------------------------------------- changing things

    public static void Service(string distro, string unit, string verb)
    {
        if (verb is not ("start" or "stop" or "restart" or "enable" or "disable")) throw new ArgumentException(verb);
        var (code, o, e) = Shell.Run(Exe, ["-d", distro, "-u", "root", "--exec", "systemctl", verb, "--", unit], timeoutMs: 60000);
        if (code != 0) throw new InvalidOperationException((e + o).Trim() is { Length: > 0 } s ? s : $"systemctl {verb} failed ({code}).");
    }

    /// <summary>Ends one Linux process: politely first, for good after three seconds. The start time guards against a reused id.</summary>
    public static void Stop(string distro, int pid, long linuxStart)
    {
        const string script = """
            same() { [ "$(sed 's/.*) //' /proc/$P/stat 2>/dev/null | cut -d' ' -f20)" = "$S" ]; }
            same || exit 0
            kill -TERM $P
            for i in 1 2 3 4 5 6; do sleep 0.5; same || exit 0; done
            kill -KILL $P; sleep 0.3; same && exit 1; exit 0
            """;
        var (code, _, e) = Shell.Run(Exe, ["-d", distro, "-u", "root", "--exec", "/bin/sh", "-s"], $"P={pid}\nS={linuxStart}\n{script}");
        if (code != 0) throw new InvalidOperationException($"It could not be stopped. {e}".Trim());
    }

    // ---------------------------------------------------------------- dev servers whose folder is inside WSL

    /// <summary>\\wsl.localhost\Ubuntu\home\me\app is the folder /home/me/app in the distribution Ubuntu.</summary>
    public static (string Distro, string Path)? FromWindowsPath(string folder)
    {
        var m = Regex.Match(folder.Replace('/', '\\'), @"^\\\\wsl(?:\.localhost|\$)\\([^\\]+)(\\.*)?$", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value.Replace('\\', '/').TrimEnd('/') is { Length: > 0 } p ? p : "/") : null;
    }

    static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>The command and its settings travel in an environment variable, so nothing has to survive Windows quoting. The mark is how it is found again to stop it.</summary>
    public static string LaunchCommand(string distro, string path, string command, IReadOnlyDictionary<string, string> env, string mark, IDictionary<string, string> windowsEnv)
    {
        var s = new StringBuilder("unset ELEVENPORTS_RUN; cd ").Append(Quote(path)).Append(" || exit 1; ");
        foreach (var kv in env) s.Append("export ").Append(kv.Key).Append('=').Append(Quote(kv.Value)).Append("; ");
        s.Append("exec \"${SHELL:-/bin/sh}\" -lc ").Append(Quote(command));
        windowsEnv["ELEVENPORTS_RUN"] = s.ToString();
        windowsEnv["ELEVENPORTS_ID"] = mark;
        windowsEnv["WSLENV"] = string.Join(':', new[] { windowsEnv.TryGetValue("WSLENV", out var old) ? old : "", "ELEVENPORTS_RUN", "ELEVENPORTS_ID" }.Where(x => x != ""));
        windowsEnv["WSL_UTF8"] = "1";   // its own error messages, readable in the log
        // wsl.exe takes quotes around the name as part of the name.
        if (!Regex.IsMatch(distro, @"^[\w.-]+$")) throw new InvalidOperationException($"\"{distro}\" is not a WSL distribution name 11ports can use.");
        return $"\"{Exe}\" -d {distro} --exec /bin/sh -c \"eval \\\"$ELEVENPORTS_RUN\\\"\"";
    }

    public static void StopMarked(string distro, string mark)
    {
        if (!RunningDistros().Contains(distro, StringComparer.OrdinalIgnoreCase)) return;
        const string script = """
            find_all() { for d in /proc/[0-9]*; do tr '\0' '\n' < $d/environ 2>/dev/null | grep -qx "ELEVENPORTS_ID=$M" && echo ${d#/proc/}; done; }
            all=$(find_all); [ -z "$all" ] && exit 0
            kill -TERM $all 2>/dev/null
            for i in 1 2 3 4 5 6; do sleep 0.5; all=$(find_all); [ -z "$all" ] && exit 0; done
            kill -KILL $all 2>/dev/null; exit 0
            """;
        Shell.Run(Exe, ["-d", distro, "-u", "root", "--exec", "/bin/sh", "-s"], $"M={mark}\n{script}");
    }
}

static partial class Docker
{
    static bool Running() { try { return Directory.GetFiles(@"\\.\pipe\", "docker_engine").Length > 0; } catch { return false; } }

    public static List<RunItem> Scan()
    {
        if (!Running()) return [];
        try { var (code, o, _) = Shell.Run("docker", ["ps", "--no-trunc", "--format", "{{json .}}"], timeoutMs: 8000); return code == 0 ? Parse(o) : []; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or TimeoutException) { return []; }
    }

    public static List<RunItem> Parse(string text)
    {
        var list = new List<RunItem>();
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            JsonElement j; try { j = JsonDocument.Parse(line).RootElement; } catch (JsonException) { continue; }
            string Get(string n) => j.TryGetProperty(n, out var v) ? v.ToString() : "";
            var ports = PortPattern().Matches(Get("Ports")).Select(m => new Listener(m.Groups[1].Value.Trim('[', ']'), int.Parse(m.Groups[2].Value), 0)).DistinctBy(p => (p.Port, p.Open)).ToList();
            var project = Regex.Match(Get("Labels"), @"com\.docker\.compose\.project=([^,]+)");
            list.Add(new RunItem
            {
                Key = "d" + Get("ID"), Origin = Origin.Docker, Title = Get("Names"), Subtitle = Get("Image") + (project.Success ? $", from compose project {project.Groups[1].Value}" : ""), CommandLine = Get("Command").Trim('"'),
                Publisher = "Docker", StartedBy = "Docker", Ports = ports, IsDev = true, Path = Get("ID"),
                Started = DateTime.TryParse(Regex.Replace(Get("CreatedAt"), @" [A-Z]+$", ""), out var t) ? t : null
            });
        }
        return list;
    }

    public static void Stop(string id)
    {
        var (code, _, e) = Shell.Run("docker", ["stop", id], timeoutMs: 40000);
        if (code != 0) throw new InvalidOperationException(e.Trim());
    }

    [GeneratedRegex(@"([\d.]+|\[[0-9a-f:]*\]|::):(\d+)->")] private static partial Regex PortPattern();
}
