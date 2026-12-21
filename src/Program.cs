using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ElevenPorts.UI;

namespace ElevenPorts;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // The app is in English, and files and command output are read the same way whatever the PC's region is.
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        if (args is ["--elevated", ..]) return Elevated.Perform(args[1..]);
        if (args is ["--selftest", ..]) return SelfTest.Run(args.ElementAtOrDefault(1));

        int d = Array.IndexOf(args, "--data");
        bool own = d >= 0 && d + 1 < args.Length;   // another data folder: a separate copy that leaves the normal one alone
        Paths.Data = own ? Path.GetFullPath(args[d + 1]) : FindData();
        Directory.CreateDirectory(Paths.Data);
        string id = own ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Paths.Data.ToLowerInvariant())))[..12] : "";

        // The old script uses the same name, so the two can't manage the same servers at the same time.
        using var one = new Mutex(true, @"Local\DevServersTray" + id, out bool first);
        string showName = @"Local\11ports-show" + id;
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(showName, out var other)) { other.Set(); other.Dispose(); return 0; }
            System.Windows.MessageBox.Show("The old Dev servers tray is still running. Right-click its dot by the clock, choose \"Quit, leave servers on\", then start 11ports again. Your servers keep running.", "11ports");
            return 1;
        }
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, showName);

        var app = new App(); app.InitializeComponent();
        var engine = new Engine();
        var window = new MainWindow(engine, realProfile: !own);
        using var tray = new Tray(engine, window, stop =>
        {
            window.Quitting = true; engine.Stop();
            Task.Run(() => { if (stop) engine.Servers.StopAll(); app.Dispatcher.BeginInvoke(() => app.Shutdown()); });
        });
        app.DispatcherUnhandledException += (_, e) => { File.AppendAllText(Path.Combine(Paths.Data, "error.log"), $"{DateTime.Now:s} {e.Exception}\r\n"); e.Handled = true; Ask.Tell(window, "Something went wrong", e.Exception.Message); };
        new Thread(() => { while (show.WaitOne()) app.Dispatcher.BeginInvoke(() => window.Bring()); }) { IsBackground = true }.Start();
        engine.Start();
        if (!args.Contains("--tray")) window.Bring();
        app.Run();
        return 0;
    }

    /// <summary>
    /// Built from source: the source folder, recognized by its projects.json or the example. Otherwise the user's own app data,
    /// because the program may be in a folder it can't write to.
    /// </summary>
    static string FindData()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "projects.json")) || File.Exists(Path.Combine(dir.FullName, "projects.json.example"))) return dir.FullName;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "11ports");
    }
}
