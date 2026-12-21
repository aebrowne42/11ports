using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace ElevenPorts.UI;

/// <summary>Whether 11ports starts at sign-in. It takes the place of the old script's shortcut.</summary>
static class Launcher
{
    public const string FileName = "11ports.lnk";
    static string New => Path.Combine(Startup.UserFolder, FileName);
    static string Old => Path.Combine(Startup.UserFolder, "Dev servers.lnk");
    public static bool IsOn => File.Exists(New);

    public static void Set(bool on)
    {
        if (!on) { File.Delete(New); return; }
        ShellLink.Write(New, Environment.ProcessPath!, "--tray", Paths.Data, "11ports");
        Startup.WriteApproval(StartupPlace.UserFolder, FileName, true);
        if (File.Exists(Old)) File.Delete(Old);
    }
}

sealed class Tray : IDisposable
{
    readonly Forms.NotifyIcon _icon; readonly Engine _engine; readonly MainWindow _window; readonly Action<bool> _quit;
    readonly Icon _on = Dot(Color.FromArgb(16, 185, 129), Color.FromArgb(6, 95, 70)), _off = Dot(Color.FromArgb(150, 156, 168), Color.FromArgb(80, 86, 98)), _new = Dot(Color.FromArgb(245, 179, 11), Color.FromArgb(146, 98, 0));

    public Tray(Engine engine, MainWindow window, Action<bool> quit)
    {
        _engine = engine; _window = window; _quit = quit;
        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, e) => { Build(menu); e.Cancel = false; };
        _icon = new Forms.NotifyIcon { Icon = _off, Text = "11ports", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) window.Bring(); };
        _icon.BalloonTipClicked += (_, _) => window.Bring(0);
        engine.Changed += () => window.Dispatcher.BeginInvoke(Update);
        engine.Notify += (title, text) => window.Dispatcher.BeginInvoke(() => _icon.ShowBalloonTip(5000, title, text == "" ? " " : text, Forms.ToolTipIcon.Info));
    }

    void Update()
    {
        var now = _engine.Now; int on = now.Servers.Count(s => s.IsOn), news = now.Findings.Count(f => f.Key.StartsWith("new|"));
        _icon.Icon = news > 0 ? _new : on > 0 ? _on : _off;
        _icon.Text = $"11ports: {on} of {now.Servers.Count} dev servers on{(news > 0 ? $", {news} new to look at" : "")}";
    }

    void Build(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        menu.Items.Add(new Forms.ToolStripMenuItem("Open 11ports", null, (_, _) => _window.Bring()) { Font = new Font(menu.Font, FontStyle.Bold) });
        menu.Items.Add(new Forms.ToolStripSeparator());
        foreach (var s in _engine.Now.Servers)
        {
            string name = s.Project.Name;
            menu.Items.Add(new Forms.ToolStripMenuItem($"{name}{(s.Status is ServerStatus.On or ServerStatus.Off ? "" : $" ({new ServerRow(s).StatusText})")}", null, (_, _) => Task.Run(() =>
            {
                if (s.IsOn) _engine.Servers.Stop(name);
                else if (_engine.Servers.Start(name) is { } problem) _window.Dispatcher.BeginInvoke(() => _icon.ShowBalloonTip(5000, $"{name} was not started", problem, Forms.ToolTipIcon.Info));
                _engine.Refresh();
            })) { Checked = s.IsOn, Enabled = s.Status != ServerStatus.Stopping });
        }
        if (_engine.Now.Servers.Count > 0) menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit, leave servers on", null, (_, _) => _quit(false));
        menu.Items.Add("Quit and stop servers", null, (_, _) => _quit(true));
    }

    static Icon Dot(Color fill, Color edge)
    {
        using var bmp = new Bitmap(32, 32); using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Color.Transparent);
        using var b = new SolidBrush(fill); using var p = new Pen(edge, 2);
        g.FillEllipse(b, 4, 4, 24, 24); g.DrawEllipse(p, 4, 4, 24, 24);
        return Icon.FromHandle(bmp.GetHicon());
    }

    public static BitmapSource WindowIcon() { using var i = Dot(Color.FromArgb(16, 185, 129), Color.FromArgb(6, 95, 70)); return Imaging.CreateBitmapSourceFromHIcon(i.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); }
    public void Dispose() { _icon.Visible = false; _icon.Dispose(); }
}
