using System.IO;
using System.Windows;

namespace ElevenPorts.UI;

public partial class ProjectDialog : Window
{
    readonly Action<Project> _save;
    internal Project? Result { get; private set; }
    public bool Delete { get; private set; }

    internal ProjectDialog(Project p, bool exists, Action<Project> save)
    {
        _save = save;
        InitializeComponent(); Icon = Tray.WindowIcon();
        Title = exists ? $"Edit {p.Name}" : "Add dev server";
        RemoveButton.Visibility = exists ? Visibility.Visible : Visibility.Collapsed;
        FolderBox.Text = p.Folder; NameBox.Text = p.Name; CommandBox.Text = p.Command; PortBox.Text = p.Port > 0 ? p.Port.ToString() : ""; UrlBox.Text = p.Url;
        EnvBox.Text = string.Join(Environment.NewLine, p.Env.Select(kv => $"{kv.Key}={kv.Value}")); KeepBox.IsChecked = p.KeepRunning; AutoBox.IsChecked = p.AutoStart;
        if (p.Folder != "") Suggest();
    }

    void Browse_Click(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = "The folder the server runs in" };
        if (Directory.Exists(FolderBox.Text)) d.InitialDirectory = FolderBox.Text;
        if (d.ShowDialog(this) == true) { FolderBox.Text = d.FolderName; Suggest(); }
    }

    void Folder_Changed(object s, RoutedEventArgs e) => Suggest();

    void Suggest()
    {
        string folder = FolderBox.Text.Trim();
        var found = Suggestions(folder);
        string typed = CommandBox.Text;
        CommandBox.ItemsSource = found;
        CommandBox.Text = typed == "" && found.Count > 0 ? found[0] : typed;
        if (NameBox.Text == "" && folder != "") NameBox.Text = Path.GetFileName(folder.TrimEnd('\\'));
    }

    /// <summary>Commands that fit what is in the folder, the most likely first.</summary>
    internal static List<string> Suggestions(string folder)
    {
        var list = new List<string>();
        try
        {
            if (!Directory.Exists(folder)) return list;
            bool Has(string f) => File.Exists(Path.Combine(folder, f));
            if (Has("package.json"))
            {
                string tool = Has("pnpm-lock.yaml") ? "pnpm" : Has("yarn.lock") ? "yarn" : Has("bun.lock") || Has("bun.lockb") ? "bun run" : "npm run";
                if (Paths.ReadJson(Path.Combine(folder, "package.json"))?["scripts"] is System.Text.Json.Nodes.JsonObject scripts)
                    list.AddRange(scripts.Select(k => k.Key).OrderBy(k => k == "dev" ? 0 : k == "start" ? 1 : k is "serve" or "watch" ? 2 : 3).Select(k => $"{tool} {k}"));
            }
            if (Has("server.js")) list.Add("node --watch server.js");
            if (Has("manage.py")) list.Add("python manage.py runserver");
            if (Has("app.py")) list.Add("python app.py");
            if (Has("main.py")) list.Add("python main.py");
            if (Directory.EnumerateFiles(folder, "*.csproj").Any()) list.Add("dotnet watch run");
            if (Has("go.mod")) list.Add("go run .");
            if (Has("Cargo.toml")) list.Add("cargo run");
            if (Has("compose.yaml") || Has("docker-compose.yml") || Has("compose.yml")) list.Add("docker compose up");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return list;
    }

    void Remove_Click(object s, RoutedEventArgs e) { Delete = true; DialogResult = true; }

    void Save_Click(object s, RoutedEventArgs e)
    {
        var env = new Dictionary<string, string>();
        foreach (var line in EnvBox.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = line.IndexOf('=');
            if (eq < 1 || !System.Text.RegularExpressions.Regex.IsMatch(line[..eq].Trim(), @"^[A-Za-z_][A-Za-z0-9_]*$")) { Problem.Text = $"\"{line}\" isn't a variable. Write one per line, like PORT=3000."; return; }
            env[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        int port = 0;
        if (PortBox.Text.Trim() != "" && (!int.TryParse(PortBox.Text, out port) || port is < 1 or > 65535)) { Problem.Text = "The port is a number from 1 to 65535."; return; }
        if (NameBox.Text.Trim() == "" || FolderBox.Text.Trim() == "" || CommandBox.Text.Trim() == "") { Problem.Text = "It needs a folder, a name and a command."; return; }
        var p = new Project { Name = NameBox.Text.Trim(), Folder = FolderBox.Text.Trim(), Command = CommandBox.Text.Trim(), Port = port, Url = UrlBox.Text.Trim(), Env = env, KeepRunning = KeepBox.IsChecked == true, AutoStart = AutoBox.IsChecked == true };
        try { _save(p); } catch (Exception x) { Problem.Text = x.Message; return; }
        Result = p; DialogResult = true;
    }
}
