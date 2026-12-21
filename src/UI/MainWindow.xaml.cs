using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ElevenPorts.UI;

public partial class MainWindow : Window
{
    readonly Engine _engine; readonly bool _realProfile;
    readonly NavItem[] _nav = [new("\uE80F", "Overview"), new("\uE768", "Dev servers"), new("\uE9D9", "Running"), new("\uE912", "Services"), new("\uE7E8", "Startup")];
    readonly ObservableCollection<FindingRow> _findings = []; readonly ObservableCollection<ServerRow> _servers = [];
    readonly ObservableCollection<RunRow> _running = []; readonly ObservableCollection<ServiceRow> _services = []; readonly ObservableCollection<StartupRow> _startup = [];
    UIElement[] Pages => [PageOverview, PageServers, PageRunning, PageServices, PageStartup];
    bool _filling;
    int _busy;
    public bool Quitting;

    internal MainWindow(Engine engine, bool realProfile)
    {
        _engine = engine; _realProfile = realProfile;
        InitializeComponent();
        Icon = Tray.WindowIcon();
        Nav.ItemsSource = _nav; FindingList.ItemsSource = _findings; ServerList.ItemsSource = _servers;
        RunGrid.ItemsSource = _running; SvcGrid.ItemsSource = _services; StartGrid.ItemsSource = _startup;
        Nav.SelectedIndex = 0; ShowDetail(); ShowServiceDetail();
        engine.Changed += () => Dispatcher.BeginInvoke(Fill);
        IsVisibleChanged += (_, _) => { engine.Watching = IsVisible; if (IsVisible) { engine.Refresh(true); Fill(); } };
        Closing += (_, e) => { if (!Quitting) { e.Cancel = true; Hide(); } };
    }

    public void Bring(int page = -1)
    {
        if (page >= 0) Nav.SelectedIndex = page;
        Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate();
    }

    void Nav_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (PageStartup == null) return;
        for (int i = 0; i < Pages.Length; i++) Pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        Fill();
    }

    void Filter_Changed(object s, RoutedEventArgs e) { if (IsLoaded) Fill(); }

    // ---------------------------------------------------------------- showing the latest picture

    void Fill()
    {
        if (!IsVisible) return;
        var now = _engine.Now;
        _filling = true;
        try
        {
            Rows.Sync(_findings, now.Findings, f => f.Key, f => new FindingRow(f));
            Rows.Sync(_servers, now.Servers, x => x.Project.Name, x => new ServerRow(x));
            foreach (var r in _servers) r.Raise();   // "on for 5 min" changes without the server changing
            NoServers.Visibility = now.Servers.Count == 0 && now.Ready ? Visibility.Visible : Visibility.Collapsed;

            var run = now.Running.Where(r => RunFilter.SelectedIndex switch { 0 => !r.IsSystem && (r.IsDev || r.Ports.Count > 0), 1 => !r.IsSystem, _ => true } && Match(RunSearch.Text, r.Title, r.Subtitle, r.CommandLine, r.Service, r.Project, r.Distro, r.Pid.ToString(), string.Join(' ', r.Ports.Select(p => p.Port))))
                .OrderByDescending(r => r.Ports.Count > 0).ThenBy(r => r.Origin == Origin.Windows).ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ToList();
            if (Nav.SelectedIndex == 2) { Rows.Sync(_running, run, r => r.Key, r => new RunRow(r)); foreach (var r in _running) r.Raise(); ShowDetail(); }
            RunNote.Text = $"{Many(run.Count, "program")}, using {Text.Size(Math.Max(1, run.Sum(r => r.Memory)))}";

            var svc = now.Services.Where(x => SvcFilter.SelectedIndex switch { 0 => !x.IsMicrosoft, 1 => x.IsOn, _ => true } && Match(SvcSearch.Text, x.Name, x.Display, x.Description, x.Path, x.Publisher))
                .OrderByDescending(x => x.IsWsl).ThenByDescending(x => x.IsOn).ThenBy(x => x.Display, StringComparer.OrdinalIgnoreCase).ToList();
            if (Nav.SelectedIndex == 3) { Rows.Sync(_services, svc, x => x.Key, x => new ServiceRow(x)); ShowServiceDetail(); }
            SvcNote.Text = $"{Many(svc.Count, "service")}, {svc.Count(x => x.IsOn)} running";

            var start = now.Startup.Where(x => StartFilter.SelectedIndex switch { 0 => x.AtStart && !x.IsMicrosoft, 1 => !x.IsMicrosoft, _ => true } && Match(StartSearch.Text, x.Name, x.Command, x.Publisher))
                .OrderByDescending(x => x.Enabled).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (Nav.SelectedIndex == 4) Rows.Sync(_startup, start, x => x.Key, x => new StartupRow(x));
            StartNote.Text = $"{start.Count(x => x.Enabled)} on, {start.Count(x => !x.Enabled)} off";

            int on = now.Servers.Count(x => x.IsOn), listening = now.Running.Count(r => !r.IsSystem && r.Ports.Count > 0), dev = now.Running.Count(r => r.IsDev && !r.IsSystem), auto = now.Startup.Count(x => x is { Enabled: true, AtStart: true, IsMicrosoft: false });
            Summary.Text = now.Ready ? $"{on} of {Many(now.Servers.Count, "dev server")} on. {Many(dev, "dev program")} running, {Many(listening, "program")} listening on a port. {Many(auto, "thing")} not from Microsoft start by themselves." : "Looking around...";
            AllGood.Visibility = now.Ready && now.Findings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            AllGood.Text = "Nothing needs your attention. New services, new startup entries and forgotten dev programs will show up here.";
            _nav[0].Badge = now.Findings.Count > 0 ? now.Findings.Count.ToString() : ""; _nav[1].Badge = now.Servers.Count > 0 ? $"{on}/{now.Servers.Count}" : "";
            WithWindows.IsChecked = Launcher.IsOn; WithWindows.IsEnabled = _realProfile;
            if (_busy == 0) StatusLine.Text = string.Join("   ", now.Problems);
        }
        finally { _filling = false; }

        static string Many(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";
        static bool Match(string search, params string?[] fields) => search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => fields.Any(f => f?.Contains(w, StringComparison.OrdinalIgnoreCase) == true));
    }

    /// <summary>Runs something slow away from the window, says what is happening, and shows what went wrong if anything did.</summary>
    async Task Do(string what, Action work)
    {
        _busy++; StatusLine.Text = what + "...";
        try { await Task.Run(work); }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { }   // the user said no to the administrator prompt
        catch (Exception e) { Ask.Tell(this, "That didn't work", e.Message); }
        finally { _busy--; _engine.Refresh(true); Fill(); }
    }

    static T Of<T>(object sender) => (T)((FrameworkElement)sender).DataContext;
    void OpenUrl(string url) { if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); else Ask.Tell(this, "That address can't be opened", url); }

    // ---------------------------------------------------------------- overview

    async void Finding_Act(object s, RoutedEventArgs e)
    {
        var f = Of<FindingRow>(s).Item;
        switch (f.Action)
        {
            case FindingAction.StopRun: if (_engine.Now.Running.FirstOrDefault(r => r.Key == f.Target) is { } r) await StopRun(r); break;
            case FindingAction.ShowRunning: RunFilter.SelectedIndex = 0; RunSearch.Text = f.Target; Nav.SelectedIndex = 2; if (_running.Count > 0) RunGrid.SelectedIndex = 0; break;
            case FindingAction.ShowStartup: StartFilter.SelectedIndex = 1; StartSearch.Text = f.Target; Nav.SelectedIndex = 4; break;
            case FindingAction.ShowServices: SvcFilter.SelectedIndex = 0; SvcSearch.Text = f.Target; Nav.SelectedIndex = 3; if (_services.Count > 0) SvcGrid.SelectedIndex = 0; break;
            case FindingAction.ShowServers: Nav.SelectedIndex = 1; break;
            case FindingAction.SwitchLauncher: await Do("Switching", () => Launcher.Set(true)); break;
        }
    }

    void Finding_Fine(object s, RoutedEventArgs e) { _engine.Known.Fine(Of<FindingRow>(s).Item.Key); _engine.Refresh(); _findings.Remove(Of<FindingRow>(s)); }

    // ---------------------------------------------------------------- dev servers

    async void Server_Toggle(object s, RoutedEventArgs e)
    {
        var v = Of<ServerRow>(s).Item; string n = v.Project.Name;
        if (v.IsOn) await Do($"Stopping {n}", () => _engine.Servers.Stop(n)); else await StartServer(n);
    }

    Task StartServer(string n) => Do($"Starting {n}", () => { if (_engine.Servers.Start(n) is { } problem) throw new InvalidOperationException($"{n} was not started. {problem}"); });
    async void Server_Restart(object s, RoutedEventArgs e) { string n = Of<ServerRow>(s).Key; await Do($"Stopping {n}", () => _engine.Servers.Stop(n)); await StartServer(n); }
    void Server_Open(object s, RoutedEventArgs e) { var p = Of<ServerRow>(s).Item.Project; OpenUrl(p.Url != "" ? p.Url : $"http://localhost:{p.Port}"); }
    void Server_Log(object s, RoutedEventArgs e) => new LogWindow(Of<ServerRow>(s).Key) { Owner = this }.Show();
    void Server_Keep(object s, RoutedEventArgs e) => _engine.Servers.SetFlags(Of<ServerRow>(s).Key, keep: ((CheckBox)s).IsChecked == true);

    async void Server_Auto(object s, RoutedEventArgs e)
    {
        bool on = ((CheckBox)s).IsChecked == true;
        _engine.Servers.SetFlags(Of<ServerRow>(s).Key, auto: on);
        if (on) await OfferLauncher();
    }

    async Task OfferLauncher()
    {
        if (_realProfile && !Launcher.IsOn && Ask.Confirm(this, "Start 11ports when you sign in?", "Dev servers marked to start with 11ports only start by themselves if 11ports does.", "Start with Windows")) await Do("Saving", () => Launcher.Set(true));
    }

    async void AddServer_Click(object s, RoutedEventArgs e) => await EditServer(null, new Project());
    async void Server_Edit(object s, RoutedEventArgs e) { var v = Of<ServerRow>(s).Item; await EditServer(v.Project.Name, v.Project with { KeepRunning = v.Keep, AutoStart = v.AutoStart }); }

    async Task EditServer(string? old, Project start)
    {
        var d = new ProjectDialog(start, old != null, p => _engine.Servers.SaveProject(old, p)) { Owner = this };
        if (d.ShowDialog() != true) { return; }
        if (d.Delete)
        {
            if (Ask.Confirm(this, $"Remove {old} from the list?", "It is stopped first if it is on. Its folder and files are not touched.", "Remove"))
                await Do($"Removing {old}", () => { _engine.Servers.Stop(old!); _engine.Servers.Remove(old!); });
            return;
        }
        _engine.Refresh();
        if (d.Result!.AutoStart) await OfferLauncher();
    }

    void EditFile_Click(object s, RoutedEventArgs e) { if (!File.Exists(Paths.Projects)) File.WriteAllText(Paths.Projects, "{\n  \"projects\": []\n}\n"); Process.Start("notepad.exe", $"\"{Paths.Projects}\""); }
    async void Reload_Click(object s, RoutedEventArgs e) => await Do("Reading the list", _engine.Servers.Load);
    async void WithWindows_Click(object s, RoutedEventArgs e) { bool on = WithWindows.IsChecked == true; await Do("Saving", () => Launcher.Set(on)); }

    // ---------------------------------------------------------------- running

    void RunGrid_SelectionChanged(object s, SelectionChangedEventArgs e) => ShowDetail();

    void ShowDetail()
    {
        var r = (RunGrid.SelectedItem as RunRow)?.Item;
        RunDetail.Visibility = r != null ? Visibility.Visible : Visibility.Collapsed; RunHint.Visibility = r == null ? Visibility.Visible : Visibility.Hidden;
        if (r == null) return;
        var facts = new List<string>();
        if (r.Origin != Origin.Docker) facts.Add($"Process {r.Pid}{(r.Count > 1 ? $" and {r.Count - 1} helpers" : "")}");
        if (r.Publisher != "" && r.Origin == Origin.Windows) facts.Add($"made by {r.Publisher}");
        if (r.StartedBy != "") facts.Add($"started by {r.StartedBy}");
        if (r.Folder is { Length: > 0 }) facts.Add($"working in {r.Folder}");
        if (r.Service != null) facts.Add($"runs as the service {r.Service}");
        if (r.IsSystem) facts.Add("part of Windows");
        if (r.Exposed) facts.Add($"port {Rows.Ports(r.Ports.Where(p => p.Open))} is open to your network");
        RunTitle.Text = r.Title; RunFacts.Text = string.Join(". ", facts.Select(f => char.ToUpper(f[0]) + f[1..])) + ".";
        string cmd = r.CommandLine ?? r.Path ?? ""; if (RunCommand.Text != cmd) RunCommand.Text = cmd;
        RunOpen.Visibility = r.Ports.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RunFolder.Visibility = r.Origin == Origin.Docker || (r.Folder ?? r.Path) == null ? Visibility.Collapsed : Visibility.Visible;
        RunAdd.Visibility = r.IsDev && r.Origin != Origin.Docker && r.Folder is { Length: > 0 } && r.Service == null && r.Project == null ? Visibility.Visible : Visibility.Collapsed;
    }

    RunItem? Selected => (RunGrid.SelectedItem as RunRow)?.Item;
    static string WindowsFolder(RunItem r) => r.Origin == Origin.Wsl ? $@"\\wsl.localhost\{r.Distro}{r.Folder!.Replace('/', '\\')}" : r.Folder ?? Path.GetDirectoryName(r.Path!)!;
    void Run_Open(object s, RoutedEventArgs e) { if (Selected is { } r) OpenUrl($"http://localhost:{r.Ports[0].Port}"); }
    void Run_Folder(object s, RoutedEventArgs e) { if (Selected is { } r) Process.Start("explorer.exe", $"\"{WindowsFolder(r)}\""); }

    async void Run_Add(object s, RoutedEventArgs e)
    {
        if (Selected is not { } r) return;
        int port = r.Ports.Count > 0 ? r.Ports[0].Port : 0;
        // A full path to node.exe works only until its next update; the plain name is what one would type.
        var args = Processes.SplitArgs(r.CommandLine ?? ""); string cmd = r.CommandLine ?? "";
        if (r.Origin == Origin.Windows && args.Count > 0 && args[0].Contains('\\') && Processes.IsDevTool(Path.GetFileName(args[0]), null))
            cmd = Path.GetFileNameWithoutExtension(args[0]) + cmd[(cmd.StartsWith('"') ? cmd.IndexOf('"', 1) + 1 : args[0].Length)..];
        await EditServer(null, new Project { Name = Path.GetFileName(r.Folder!.Replace('/', '\\')), Folder = WindowsFolder(r), Command = cmd.Trim(), Port = port, Url = port > 0 ? $"http://localhost:{port}" : "" });
    }

    async void Run_Stop(object s, RoutedEventArgs e) => await StopRun(Of<RunRow>(s).Item);

    async Task StopRun(RunItem r)
    {
        if (r.Project is { } project) { if (Ask.Confirm(this, $"Stop the dev server {project}?", "", "Stop")) await Do($"Stopping {project}", () => _engine.Servers.Stop(project)); return; }
        if (r.Service != null && _engine.Now.Services.FirstOrDefault(x => x.Name == r.Service && x.Source == (r.Distro ?? "Windows")) is { } svc) { await ToggleService(svc); return; }
        if (r.Origin == Origin.Docker) { if (Ask.Confirm(this, $"Stop the container {r.Title}?", "The container is kept and can be started again from Docker.", "Stop")) await Do($"Stopping {r.Title}", () => Docker.Stop(r.Path!)); return; }
        if (r.Origin == Origin.Wsl) { if (Ask.Confirm(this, $"Stop {r.Title}?", $"It runs in WSL ({r.Distro}).\n{r.CommandLine}", "Stop")) await Do($"Stopping {r.Title}", () => Wsl.Stop(r.Distro!, r.Pid, r.LinuxStart)); return; }

        List<Proc> plan;
        try { plan = await Task.Run(() => Processes.StopPlan(r.Pid, r.Started!.Value)); } catch (InvalidOperationException e) { Ask.Tell(this, $"{r.Title} can't be stopped here", e.Message); return; }
        if (plan.Count == 0) { _engine.Refresh(); return; }   // it is already gone
        var others = plan.Skip(1).Where(p => p.Path != r.Path && !p.Exe.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)).GroupBy(p => Processes.BaseName(p.Exe)).Select(g => g.Count() > 1 ? $"{g.Key} ({g.Count()})" : g.Key).ToList();
        string text = (r.HasWindow ? "It has a window open. It is asked to close first." : "It is ended at once, without a chance to save.") + (others.Count > 0 ? $"\n\nThis also stops what it started: {string.Join(", ", others.Take(12))}{(others.Count > 12 ? $" and {others.Count - 12} more" : "")}." : "");
        if (Ask.Confirm(this, $"Stop {r.Title}?", text, "Stop")) await Do($"Stopping {r.Title}", () => Processes.Stop(r.Pid, r.Started!.Value, plan));
    }

    // ---------------------------------------------------------------- services

    void SvcGrid_SelectionChanged(object s, SelectionChangedEventArgs e) => ShowServiceDetail();

    void ShowServiceDetail()
    {
        var x = (SvcGrid.SelectedItem as ServiceRow)?.Item;
        SvcDetail.Visibility = x != null ? Visibility.Visible : Visibility.Collapsed; SvcHint.Visibility = x == null ? Visibility.Visible : Visibility.Hidden;
        if (x == null) return;
        SvcTitle.Text = x.Display == x.Name ? x.Name : $"{x.Display} ({x.Name})"; SvcAbout.Text = x.Description; SvcPath.Text = x.Path;
        SvcRestart.IsEnabled = x.State == "Running";
        bool before = _filling; _filling = true;
        var types = (x.IsWsl ? new[] { "Automatic", "Manual" } : WinServices.StartTypes).ToList();
        if (!types.Contains(x.StartType)) types.Add(x.StartType);
        if (SvcType.ItemsSource is not List<string> old || !old.SequenceEqual(types)) SvcType.ItemsSource = types;
        if (!SvcType.IsDropDownOpen) SvcType.SelectedItem = x.StartType;
        _filling = before;
    }

    async void Svc_Toggle(object s, RoutedEventArgs e) => await ToggleService(Of<ServiceRow>(s).Item);

    async Task ToggleService(ServiceItem x)
    {
        if (!x.IsOn) { await Do($"Starting {x.Display}", () => { if (x.IsWsl) Wsl.Service(x.Source, x.Name, "start"); else Elevated.Run(["svc-start", x.Name]); }); return; }
        if (!ConfirmService(x, "Stop")) return;
        await Do($"Stopping {x.Display}", () => { if (x.IsWsl) Wsl.Service(x.Source, x.Name, "stop"); else Elevated.Run(["svc-stop", x.Name]); });
    }

    bool ConfirmService(ServiceItem x, string verb)
    {
        var text = new List<string>();
        if (x.IsMicrosoft) text.Add("This service comes with Windows or a Microsoft product. Other parts of Windows may need it.");
        if (!x.IsWsl) try { var d = WinServices.RunningDependents(x.Name); if (d.Count > 0) text.Add($"These services need it, so they {(verb == "Stop" ? "stop" : "restart")} too: {string.Join(", ", d.Select(n => n.Display))}."); } catch (Win32Exception) { }
        if (verb == "Stop" && x.StartType.StartsWith("Automatic")) text.Add($"It starts again the next time {(x.IsWsl ? "WSL" : "Windows")} does. To prevent that, set Starts to Manual as well.");
        return Ask.Confirm(this, $"{verb} the service {x.Display}?", string.Join("\n\n", text), verb);
    }

    async void Svc_Restart(object s, RoutedEventArgs e)
    {
        if ((SvcGrid.SelectedItem as ServiceRow)?.Item is not { } x || !ConfirmService(x, "Restart")) return;
        await Do($"Restarting {x.Display}", () => { if (x.IsWsl) Wsl.Service(x.Source, x.Name, "restart"); else Elevated.Run(["svc-restart", x.Name]); });
    }

    async void SvcType_Changed(object s, SelectionChangedEventArgs e)
    {
        if (_filling || (SvcGrid.SelectedItem as ServiceRow)?.Item is not { } x || SvcType.SelectedItem is not string type || type == x.StartType) return;
        if (x.IsMicrosoft && !Ask.Confirm(this, $"Change when {x.Display} starts?", $"From {x.StartType} to {type}. This service comes with Windows or a Microsoft product, and other parts of Windows may need it.", "Change")) { ShowServiceDetail(); return; }
        await Do($"Changing {x.Display}", () => { if (x.IsWsl) Wsl.Service(x.Source, x.Name, type == "Automatic" ? "enable" : "disable"); else Elevated.Run(["svc-type", x.Name, type]); });
    }

    // ---------------------------------------------------------------- startup

    async void Start_Toggle(object s, RoutedEventArgs e)
    {
        var box = (CheckBox)s; var x = Of<StartupRow>(s).Item; bool on = box.IsChecked == true;
        if (x.Place == StartupPlace.StoreApp) { box.IsChecked = x.Enabled; Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }); return; }
        await Do($"Turning {x.Name} {(on ? "on" : "off")}", () => { if (x.Place == StartupPlace.Project) _engine.Servers.SetFlags(x.Id, auto: on); else Startup.SetEnabled(x, on); });
        // The box is drawn from the row again; if the change was refused, it goes back.
        Of<StartupRow>(s)?.Raise();
    }

    async void AddStartup_Click(object s, RoutedEventArgs e)
    {
        var d = new StartupDialog { Owner = this };
        if (d.ShowDialog() != true) return;
        if (d.AsServer is { } p) { await Do($"Adding {p.Name}", () => _engine.Servers.SaveProject(null, p)); await OfferLauncher(); }
        else if (d.AsTask is { } t)
        {
            string key = $"{StartupPlace.Task}|{Tasks.Folder}\\{t.Name}".ToLowerInvariant();
            await Do($"Adding {t.Name}", () => { if (t.Log != null) Directory.CreateDirectory(Paths.Logs); Elevated.Run(["task-create", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(t)))]); _engine.Known.See(key); });
        }
        else if (d.AsRun is { } r) await Do($"Adding {r.Name}", () => { Startup.AddRun(r.Name, r.Command); _engine.Known.MyRunEntries.Add(r.Name); _engine.Known.See($"{StartupPlace.UserRun}|{r.Name}".ToLowerInvariant()); });
    }

    async void Start_Remove(object s, RoutedEventArgs e)
    {
        var x = Of<StartupRow>(s).Item;
        if (!Ask.Confirm(this, $"Remove {x.Name} from startup?", $"It no longer starts by itself. The program is not deleted.\n{x.Command}", "Remove")) return;
        await Do($"Removing {x.Name}", () => { if (x.Place == StartupPlace.Task) Elevated.Run(["task-delete", x.Id]); else { Startup.DeleteRun(x.Id); _engine.Known.MyRunEntries.Remove(x.Id); _engine.Known.Save(); } });
    }
}
