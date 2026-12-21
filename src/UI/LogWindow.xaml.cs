using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;

namespace ElevenPorts.UI;

/// <summary>The end of a server's log, updated while it is open.</summary>
public partial class LogWindow : Window
{
    const int Tail = 256 * 1024;
    readonly string _file; long _length = -1;

    public LogWindow(string name)
    {
        InitializeComponent(); Icon = Tray.WindowIcon();
        Title = $"{name} log"; _file = Servers.LogPath(name);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Read(); timer.Start(); Closed += (_, _) => timer.Stop();
        Read();
    }

    void Read()
    {
        try
        {
            if (!File.Exists(_file)) { Lines.Text = "Nothing has been logged yet."; return; }
            using var f = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length == _length) return;
            _length = f.Length; f.Position = Math.Max(0, _length - Tail);
            string text = new StreamReader(f, Encoding.UTF8).ReadToEnd();
            if (_length > Tail) text = text[(text.IndexOf('\n') + 1)..];
            Lines.Text = Regex.Replace(text, @"\x1B(\[[0-?]*[ -/]*[@-~]|\][^\x07]*\x07)", "");   // colour codes
            if (Follow.IsChecked == true) Dispatcher.BeginInvoke(Lines.ScrollToEnd, DispatcherPriority.Background);
        }
        catch (IOException) { }
    }

    void Open_Click(object s, RoutedEventArgs e) { if (File.Exists(_file)) Process.Start("notepad.exe", $"\"{_file}\""); }
}
