using System.IO;
using System.Security.Principal;
using System.Windows;

namespace ElevenPorts.UI;

public partial class StartupDialog : Window
{
    internal Project? AsServer { get; private set; }
    internal TaskRequest? AsTask { get; private set; }
    internal (string Name, string Command)? AsRun { get; private set; }

    public StartupDialog() { InitializeComponent(); Icon = Tray.WindowIcon(); }

    void Find_Click(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = "The program to start", Filter = "Programs and scripts|*.exe;*.cmd;*.bat|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        CommandBox.Text = $"\"{d.FileName}\"";
        if (NameBox.Text == "") NameBox.Text = Path.GetFileNameWithoutExtension(d.FileName);
        if (FolderBox.Text == "") FolderBox.Text = Path.GetDirectoryName(d.FileName);
    }

    void Browse_Click(object s, RoutedEventArgs e) { var d = new Microsoft.Win32.OpenFolderDialog(); if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName; }

    void Add_Click(object s, RoutedEventArgs e)
    {
        string cmd = CommandBox.Text.Trim(), folder = FolderBox.Text.Trim(), name = NameBox.Text.Trim(), home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (cmd == "" || name == "") { Problem.Text = "It needs a command and a name."; return; }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { Problem.Text = "The name can't contain \\ / : * ? \" < > or |."; return; }
        bool linux = Wsl.FromWindowsPath(folder) != null;
        if (folder != "" && !linux && !Directory.Exists(folder)) { Problem.Text = "That folder doesn't exist."; return; }
        if (linux && Watched.IsChecked != true) { Problem.Text = "A folder inside WSL works only with the first choice."; return; }

        if (Watched.IsChecked == true) AsServer = new Project { Name = name, Command = cmd, Folder = folder == "" ? home : folder, AutoStart = true };
        else if (Alone.IsChecked == true) AsRun = (name, folder == "" ? cmd : $"cmd.exe /d /c start \"\" /d \"{folder}\" {cmd}");
        else
        {
            bool boot = AtBoot.IsChecked == true;
            AsTask = new TaskRequest(name, cmd, folder == "" ? home : folder, boot, !boot, WindowsIdentity.GetCurrent().Name, 0, boot ? Servers.LogPath(name) : null);
        }
        DialogResult = true;
    }
}
