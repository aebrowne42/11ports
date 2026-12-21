using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ElevenPorts;

record ServiceItem
{
    public required string Source { get; init; }     // "Windows", or the name of a WSL distribution
    public required string Name { get; init; }
    public required string Display { get; init; }
    public string Description { get; init; } = "";
    public string State { get; init; } = "";         // Running, Stopped, Failed, Starting, Stopping, Paused
    public string StartType { get; init; } = "";     // Automatic, Automatic (delayed), Manual, Disabled
    public int Pid { get; init; }
    public string Publisher { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsMicrosoft { get; init; }
    public IReadOnlyList<Listener> Ports { get; init; } = [];
    public bool IsWsl => Source != "Windows";
    public bool IsOn => State is "Running" or "Starting";
    public string Key => $"{Source}|{Name}";
}

static unsafe class WinServices
{
    static readonly string[] States = ["", "Stopped", "Starting", "Stopping", "Running", "Continuing", "Pausing", "Paused"];
    public static readonly string[] StartTypes = ["Automatic", "Automatic (delayed)", "Manual", "Disabled"];

    public static List<ServiceItem> List()
    {
        var list = new List<ServiceItem>();
        using var scm = Native.OpenSCManagerW(null, null, 0x0004 | 0x0001);
        if (scm.IsInvalid) throw new Win32Exception();
        int size = 256 * 1024, resume = 0;   // the most Windows accepts
        nint buf = Marshal.AllocHGlobal(size), one = Marshal.AllocHGlobal(16384);
        try
        {
            bool more = true;
            while (more)
            {
                bool ok = Native.EnumServicesStatusExW(scm, 0, 0x30, 3, (void*)buf, size, out _, out int count, ref resume, null);
                if (!ok && Marshal.GetLastWin32Error() != 234) throw new Win32Exception();
                more = !ok && count > 0;
                var e = (Native.ENUM_SERVICE*)buf;
                for (int i = 0; i < count; i++) list.Add(Read(scm, e[i], one));
            }
        }
        finally { Marshal.FreeHGlobal(buf); Marshal.FreeHGlobal(one); }
        return list;
    }

    static ServiceItem Read(Native.ScHandle scm, Native.ENUM_SERVICE e, nint buf)
    {
        string name = Marshal.PtrToStringUni(e.Name)!, path = "", type = "", about = "";
        using var svc = Native.OpenServiceW(scm, name, 0x0001);
        if (!svc.IsInvalid)
        {
            if (Native.QueryServiceConfigW(svc, (void*)buf, 8192, out _))
            {
                var c = *(Native.SERVICE_CONFIG*)buf;
                path = Marshal.PtrToStringUni(c.Path) ?? "";
                type = c.StartType switch { 0 or 1 or 2 => "Automatic", 3 => "Manual", 4 => "Disabled", _ => "" };
            }
            if (type == "Automatic" && Native.QueryServiceConfig2W(svc, 3, (void*)buf, 8192, out _) && *(int*)buf != 0) type = "Automatic (delayed)";
            if (Native.QueryServiceConfig2W(svc, 1, (void*)buf, 16384, out _)) about = Marshal.PtrToStringUni(*(nint*)buf) ?? "";
        }
        string? exe = Startup.FindExe(path);
        string company = Processes.VersionOf(exe).Company;
        bool host = Regex.IsMatch(path, @"\\(svchost|lsass|services)\.exe", RegexOptions.IgnoreCase);
        return new ServiceItem
        {
            Source = "Windows", Name = name, Display = Marshal.PtrToStringUni(e.Display) ?? name, Description = about.Trim(), State = States[Math.Clamp(e.Status.State, 0, 7)],
            StartType = type, Pid = e.Status.Pid, Path = path, Publisher = host ? "Microsoft Windows" : company,
            IsMicrosoft = host || path == "" || company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
        };
    }

    static Native.ScHandle Open(string name, uint access)
    {
        using var scm = Native.OpenSCManagerW(null, null, 0x0001);
        if (scm.IsInvalid) throw new Win32Exception();
        var svc = Native.OpenServiceW(scm, name, access);
        if (svc.IsInvalid) { int e = Marshal.GetLastWin32Error(); svc.Dispose(); throw new Win32Exception(e); }
        return svc;
    }

    /// <summary>Running services that need this one, and so have to stop with it.</summary>
    public static List<(string Name, string Display)> RunningDependents(string name)
    {
        var list = new List<(string, string)>();
        using var svc = Open(name, 0x0008);
        Native.EnumDependentServicesW(svc, 1, null, 0, out int size, out _);
        if (size == 0) return list;
        nint buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!Native.EnumDependentServicesW(svc, 1, (void*)buf, size, out _, out int count)) throw new Win32Exception();
            var e = (Native.ENUM_DEPENDENT*)buf;
            for (int i = 0; i < count; i++) list.Add((Marshal.PtrToStringUni(e[i].Name)!, Marshal.PtrToStringUni(e[i].Display) ?? ""));
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    static int StateOf(Native.ScHandle svc) => Native.QueryServiceStatusEx(svc, 0, out var s, sizeof(Native.SERVICE_STATUS_PROCESS), out _) ? s.State : throw new Win32Exception();

    static void WaitFor(Native.ScHandle svc, int state, int giveUpOn = -1)
    {
        for (int i = 0; i < 150; i++)
        {
            int s = StateOf(svc);
            if (s == state) return;
            if (s == giveUpOn && i > 2) throw new Win32Exception(1067);   // the process ended unexpectedly
            Thread.Sleep(200);
        }
        throw new Win32Exception(1053);   // did not respond in time
    }

    public static void Start(string name)
    {
        using var svc = Open(name, 0x0010 | 0x0004);
        if (!Native.StartServiceW(svc, 0, 0) && Marshal.GetLastWin32Error() is var e && e != 1056) throw new Win32Exception(e);
        WaitFor(svc, 4, giveUpOn: 1);
    }

    public static void Stop(string name)
    {
        foreach (var d in RunningDependents(name)) StopOne(d.Name);
        StopOne(name);
    }

    static void StopOne(string name)
    {
        using var svc = Open(name, 0x0020 | 0x0004);
        int* status = stackalloc int[7];
        if (!Native.ControlService(svc, 1, status) && Marshal.GetLastWin32Error() is var e && e != 1062) throw new Win32Exception(e);
        WaitFor(svc, 1);
    }

    public static void Restart(string name)
    {
        var dependents = RunningDependents(name);
        Stop(name);
        Start(name);
        foreach (var d in Enumerable.Reverse(dependents)) Start(d.Name);
    }

    public static void SetStartType(string name, string type)
    {
        int start = type switch { "Automatic" or "Automatic (delayed)" => 2, "Manual" => 3, "Disabled" => 4, _ => throw new Win32Exception(87) };
        using var svc = Open(name, 0x0002);
        if (!Native.ChangeServiceConfigW(svc, -1, start, -1, null, null, 0, null, null, null, null)) throw new Win32Exception();
        if (start == 2) { int delayed = type == "Automatic (delayed)" ? 1 : 0; if (!Native.ChangeServiceConfig2W(svc, 3, &delayed)) throw new Win32Exception(); }
    }
}
