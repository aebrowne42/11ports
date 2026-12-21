using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace ElevenPorts.UI;

/// <summary>A row that stays the same object while its content changes, so selection, scrolling and focus survive every refresh.</summary>
abstract class Row<T>(string key, T item) : INotifyPropertyChanged where T : notnull
{
    public virtual string Tag => "";
    public string TagText => Tag == "" ? "" : Tag + "  ";
    public string Key { get; } = key;
    public T Item { get; private set; } = item;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(T item) { if (EqualityComparer<T>.Default.Equals(Item, item)) return; Item = item; Raise(); }
    public void Raise() => PropertyChanged?.Invoke(this, new(null));
}

static class Rows
{
    /// <summary>Makes the list match, by adding, removing and moving as little as possible.</summary>
    public static void Sync<R, T>(ObservableCollection<R> rows, IEnumerable<T> items, Func<T, string> key, Func<T, R> make) where R : Row<T> where T : notnull
    {
        var want = items.DistinctBy(key).ToList(); var keys = want.Select(key).ToHashSet();
        for (int i = rows.Count - 1; i >= 0; i--) if (!keys.Contains(rows[i].Key)) rows.RemoveAt(i);
        for (int i = 0; i < want.Count; i++)
        {
            string k = key(want[i]); int at = -1;
            for (int j = i; j < rows.Count; j++) if (rows[j].Key == k) { at = j; break; }
            if (at < 0) rows.Insert(i, make(want[i]));
            else { if (at != i) rows.Move(at, i); rows[i].Set(want[i]); }
        }
    }
    public static string Ports(IEnumerable<Listener> l) => string.Join(", ", l.Select(p => p.Port).Distinct());
}

class NavItem(string glyph, string name) : INotifyPropertyChanged
{
    string _badge = "";
    public string Glyph { get; } = glyph;
    public string Name { get; } = name;
    public string Badge { get => _badge; set { if (_badge != value) { _badge = value; PropertyChanged?.Invoke(this, new(nameof(Badge))); } } }
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Name;
}

class FindingRow(Finding f) : Row<Finding>(f.Key, f)
{
    public string Glyph => Item.Warn ? "\uE7BA" : "\uE946";
    public Brush? Brush => Application.Current.TryFindResource(Item.Warn ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush") as Brush;
}

class ServerRow(ServerView s) : Row<ServerView>(s.Project.Name, s)
{
    public string Title => Item.Project.Name;
    public string Subtitle => $"{Item.Project.Command}   in {Item.Project.Folder}";
    public string StatusText => Item.Status switch
    {
        ServerStatus.On => $"On{(Item.Project.Port > 0 ? $", port {Item.Project.Port}" : "")}, for {Text.Age(Item.Started)}",
        ServerStatus.Starting => "Starting", ServerStatus.Stopping => "Stopping",
        ServerStatus.NoAnswer => $"On, but nothing answers on port {Item.Project.Port}. See its log.",
        ServerStatus.PortTaken => $"Off. Port {Item.Project.Port} is used by {(Item.PortOwner == "" ? "another program" : Item.PortOwner)}", _ => "Off"
    };
    public string Tone => Item.Status switch { ServerStatus.On => "Good", ServerStatus.NoAnswer or ServerStatus.PortTaken => "Warn", _ => "" };
    public bool IsOn => Item.IsOn;
    public bool CanToggle => Item.Status != ServerStatus.Stopping;
    public string ToggleText => IsOn ? "Stop" : "Start";
    public bool HasUrl => Item.Project.Url != "" || Item.Project.Port > 0;
    public bool Keep => Item.Keep;
    public bool Auto => Item.AutoStart;
}

class RunRow(RunItem i) : Row<RunItem>(i.Key, i)
{
    public string Title => Item.Title + (Item.Count > 1 ? $" ({Item.Count})" : "");
    public override string Tag => Item.Project != null ? $"dev server {Item.Project}" : Item.LeftBehind ? "left behind" : Item.Origin == Origin.Wsl ? $"WSL {Item.Distro}" : Item.Origin == Origin.Docker ? "Docker" : Item.Service != null ? "service" : "";
    public string Subtitle => Item.Subtitle;
    public string PortText => Rows.Ports(Item.Ports);
    public int PortSort => Item.Ports.Count == 0 ? int.MaxValue : Item.Ports[0].Port;
    public string? PortTip => Item.Ports.Count == 0 ? null : string.Join("\n", Item.Ports.Select(p => $"{p.Address}:{p.Port}{(p.Open ? "  open to your network" : "  only this PC")}"));
    public string Tone => Item.Exposed && !Item.IsSystem ? "Warn" : "";
    public string StartedBy => Item.StartedBy;
    public DateTime? Started => Item.Started;
    public string Age => Text.Age(Item.Started);
    public long Memory => Item.Memory;
    public string MemoryText => Text.Size(Item.Memory);
    public double Cpu => Item.Cpu;
    public string CpuText => Item.Origin != Origin.Windows ? "" : Item.Cpu < 0.1 ? "0%" : $"{Item.Cpu:0.#}%";
    public bool CanStop => !Item.IsSystem && (Item.Origin != Origin.Windows || Item.Started != null) && Item.Pid != Environment.ProcessId;
}

class ServiceRow(ServiceItem s) : Row<ServiceItem>(s.Key, s)
{
    public string Title => Item.Display;
    public override string Tag => Item.IsWsl ? $"WSL {Item.Source}" : "";
    public string Subtitle => Item.Description != "" ? Item.Description.ReplaceLineEndings(" ") : Item.Name;
    public string State => Item.State;
    public string StartType => Item.StartType;
    public string PortText => Rows.Ports(Item.Ports);
    public string From => Item.IsWsl ? $"systemd in {Item.Source}" : Item.Publisher;
    public string Tone => Item.State switch { "Running" => "Good", "Failed" => "Bad", "Starting" or "Stopping" or "Paused" => "Warn", _ => "" };
    public string ToggleText => Item.IsOn ? "Stop" : "Start";
    public bool CanToggle => Item.State is "Running" or "Stopped" or "Failed" && !(Item.StartType == "Disabled" && !Item.IsOn);
}

class StartupRow(StartupItem s) : Row<StartupItem>(s.Key, s)
{
    public string Title => Item.Name;
    public string Subtitle => Item.Command;
    public bool Enabled => Item.Enabled;
    public string When => Item.When;
    public string Where => Item.Where;
    public string Publisher => Item.Publisher;
    public bool CanRemove => Item.Mine && Item.Place != StartupPlace.Project;
}
