using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ElevenPorts;

/// <summary>Windows API declarations, with thin wrappers where the raw call is awkward.</summary>
static unsafe class Native
{
    // ---------------------------------------------------------------- processes

    public const uint QueryLimited = 0x1000, VmRead = 0x0010, QueryInfo = 0x0400, Terminate = 0x0001, Synchronize = 0x00100000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public nint th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryCounters { public uint cb, PageFaultCount; public nuint PeakWorkingSet, WorkingSet, a, b, c, d, Pagefile, PeakPagefile, Private; }

    [DllImport("kernel32", SetLastError = true)] static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(nint snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool Process32NextW(nint snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("kernel32", SetLastError = true)] public static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetProcessTimes(SafeProcessHandle h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32", SetLastError = true)] public static extern bool TerminateProcess(SafeProcessHandle h, uint code);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(SafeProcessHandle h, uint ms);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, uint flags, char* buf, ref int size);
    [DllImport("kernel32")] static extern bool K32GetProcessMemoryInfo(SafeProcessHandle h, ref MemoryCounters c, uint cb);
    [DllImport("kernel32")] static extern bool ReadProcessMemory(SafeProcessHandle h, nint addr, void* buf, nint size, out nint read);
    [DllImport("ntdll")] static extern int NtQueryInformationProcess(SafeProcessHandle h, int cls, void* buf, int size, out int needed);

    public static List<(int Pid, int Parent, string Exe)> ListProcesses()
    {
        var list = new List<(int, int, string)>(400);
        nint snap = CreateToolhelp32Snapshot(2, 0);
        if (snap == -1) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                list.Add(((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    /// <summary>Creation time and total processor time. A process that has ended but is still held open by someone counts as gone.</summary>
    public static bool Times(SafeProcessHandle h, out DateTime started, out TimeSpan cpu)
    {
        started = default; cpu = default;
        if (!GetProcessTimes(h, out long c, out long exited, out long k, out long u) || exited != 0) return false;
        started = DateTime.FromFileTime(c); cpu = TimeSpan.FromTicks(k + u);
        return true;
    }

    public static bool WaitExit(SafeProcessHandle h, int ms) => WaitForSingleObject(h, (uint)ms) == 0;

    public static string? ImagePath(SafeProcessHandle h)
    {
        char* buf = stackalloc char[1024]; int n = 1024;
        return QueryFullProcessImageNameW(h, 0, buf, ref n) ? new string(buf, 0, n) : null;
    }

    public static long PrivateBytes(SafeProcessHandle h)
    {
        var c = new MemoryCounters { cb = (uint)sizeof(MemoryCounters) };
        return K32GetProcessMemoryInfo(h, ref c, c.cb) ? (long)c.Private : 0;
    }

    public static string? CommandLine(SafeProcessHandle h)
    {
        NtQueryInformationProcess(h, 60, null, 0, out int size);
        if (size <= 0 || size > 1 << 20) return null;
        var buf = new byte[size];
        fixed (byte* p = buf)
        {
            if (NtQueryInformationProcess(h, 60, p, size, out _) != 0) return null;
            int len = *(ushort*)p; char* text = *(char**)(p + 8);
            return text == null ? null : new string(text, 0, len / 2);
        }
    }

    /// <summary>The folder a program is working in. It has to be read from the program's memory, so callers ask only for developer tools.</summary>
    public static string? WorkingFolder(int pid)
    {
        using var h = OpenProcess(QueryInfo | VmRead, false, pid);
        if (h.IsInvalid) return null;
        nint* info = stackalloc nint[6];
        if (NtQueryInformationProcess(h, 0, info, 6 * sizeof(nint), out _) != 0) return null;
        nint pars; long* us = stackalloc long[2];
        if (!ReadProcessMemory(h, info[1] + 0x20, &pars, 8, out _) || !ReadProcessMemory(h, pars + 0x38, us, 16, out _)) return null;
        int len = (ushort)us[0];
        if (len is 0 or > 4096) return null;
        var text = new char[len / 2];
        fixed (char* t = text) if (!ReadProcessMemory(h, (nint)us[1], t, len, out _)) return null;
        var s = new string(text);
        return s.Length > 3 ? s.TrimEnd('\\') : s;
    }

    // ---------------------------------------------------------------- windows

    delegate bool EnumProc(nint hwnd, nint p);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc cb, nint p);
    [DllImport("user32")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] static extern int GetWindowTextLengthW(nint hwnd);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32")] static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);

    public static List<(nint Hwnd, int Pid)> VisibleWindows()
    {
        var list = new List<(nint, int)>();
        EnumWindows((w, _) => { if (IsWindowVisible(w) && GetWindowTextLengthW(w) > 0) { GetWindowThreadProcessId(w, out int pid); list.Add((w, pid)); } return true; }, 0);
        return list;
    }

    public static void AskToClose(nint hwnd) => PostMessageW(hwnd, 0x0010, 0, 0);

    // ---------------------------------------------------------------- listening ports

    [DllImport("iphlpapi")] static extern uint GetExtendedTcpTable(void* table, ref int size, bool order, int family, int cls, uint reserved);

    public static List<Listener> Listeners()
    {
        var list = new List<Listener>();
        foreach (int family in new[] { 2, 23 })
        {
            int size = 0;
            GetExtendedTcpTable(null, ref size, false, family, 3, 0);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                size += 4096;
                var buf = new byte[size];
                fixed (byte* p = buf)
                {
                    uint err = GetExtendedTcpTable(p, ref size, false, family, 3, 0);
                    if (err == 122) continue;   // the table grew in between
                    if (err != 0) break;
                    int count = *(int*)p, row = family == 2 ? 24 : 56;
                    for (int i = 0; i < count; i++)
                    {
                        byte* r = p + 4 + i * row;
                        var addr = family == 2 ? new System.Net.IPAddress(new ReadOnlySpan<byte>(r + 4, 4)) : new System.Net.IPAddress(new ReadOnlySpan<byte>(r, 16));
                        byte* port = family == 2 ? r + 8 : r + 20;
                        list.Add(new Listener(addr.ToString(), port[0] << 8 | port[1], *(int*)(r + (family == 2 ? 20 : 52))));
                    }
                }
                break;
            }
        }
        return list;
    }

    // ---------------------------------------------------------------- starting a hidden program with its output in a file

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFOEX
    {
        public int cb; public nint r1, desktop, title; public int x, y, xs, ys, xc, yc, fill, flags; public short show, cbR2; public nint r2;
        public nint stdIn, stdOut, stdErr; public nint attributes;
    }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public nint hProcess, hThread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential)] struct SECURITY_ATTRIBUTES { public int length; public nint descriptor; public int inherit; }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, ref SECURITY_ATTRIBUTES sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? app, StringBuilder cmd, nint pa, nint ta, bool inherit, uint flags, char* env, string? dir, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32", SetLastError = true)] static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attr, void* value, nint size, nint prev, nint ret);
    [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(nint list);

    /// <summary>Starts a program without a window. Everything it and its children print is added to the log file.</summary>
    public static (int Pid, DateTime Started) StartHidden(string commandLine, string? folder, IDictionary<string, string> env, string logFile)
    {
        var sa = new SECURITY_ATTRIBUTES { length = sizeof(SECURITY_ATTRIBUTES), inherit = 1 };
        // FILE_APPEND_DATA only: every write goes to the end, whichever process makes it.
        using var log = CreateFileW(logFile, 0x0004 | Synchronize, 7, ref sa, 4, 0x80, 0);
        if (log.IsInvalid) throw new Win32Exception();
        using var nul = CreateFileW("NUL", 0x80000000, 7, ref sa, 3, 0, 0);

        var block = new StringBuilder();
        foreach (var kv in env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)) block.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        block.Append('\0');

        nint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        nint attrs = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attrs, 1, 0, ref size)) throw new Win32Exception();
            nint* handles = stackalloc nint[] { log.DangerousGetHandle(), nul.DangerousGetHandle() };
            if (!UpdateProcThreadAttribute(attrs, 0, 0x20002, handles, 2 * sizeof(nint), 0, 0)) throw new Win32Exception();
            var si = new STARTUPINFOEX { cb = sizeof(STARTUPINFOEX), flags = 0x100 | 1, show = 0, stdIn = handles[1], stdOut = handles[0], stdErr = handles[0], attributes = attrs };
            lock (ConsoleLock)
            {
                SetConsoleCtrlHandler(0, false);   // the new program must react to Ctrl+C, whatever this process inherited
                PROCESS_INFORMATION pi;
                fixed (char* e = block.ToString())
                    if (!CreateProcessW(null, new StringBuilder(commandLine), 0, 0, true, 0x08000000 | 0x00000400 | 0x00080000, e, folder, ref si, out pi)) throw new Win32Exception();
                CloseHandle(pi.hThread);
                using var h = new SafeProcessHandle(pi.hProcess, true);
                GetProcessTimes(h, out long created, out _, out _, out _);
                return (pi.pid, DateTime.FromFileTime(created));
            }
        }
        finally { DeleteProcThreadAttributeList(attrs); Marshal.FreeHGlobal(attrs); }
    }

    // ---------------------------------------------------------------- Ctrl+C

    static readonly object ConsoleLock = new();
    [DllImport("kernel32")] static extern bool AttachConsole(int pid);
    [DllImport("kernel32")] static extern bool FreeConsole();
    [DllImport("kernel32")] static extern bool SetConsoleCtrlHandler(nint handler, bool add);
    [DllImport("kernel32")] static extern bool GenerateConsoleCtrlEvent(uint evt, uint group);

    /// <summary>Presses Ctrl+C in another program's hidden console. Only for programs 11ports started: their console holds nothing else.</summary>
    public static bool SendCtrlC(int pid)
    {
        lock (ConsoleLock)
        {
            FreeConsole();
            if (!AttachConsole(pid)) return false;
            SetConsoleCtrlHandler(0, true);
            bool ok = GenerateConsoleCtrlEvent(0, 0);
            Thread.Sleep(100);   // delivered on another thread; leaving the console too early would lose the protection above
            FreeConsole();
            SetConsoleCtrlHandler(0, false);
            return ok;
        }
    }

    // ---------------------------------------------------------------- services

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS_PROCESS { public int Type, State, Accepts, ExitCode, SpecificCode, CheckPoint, WaitHint, Pid, Flags; }
    [StructLayout(LayoutKind.Sequential)] public struct ENUM_SERVICE { public nint Name, Display; public SERVICE_STATUS_PROCESS Status; }
    [StructLayout(LayoutKind.Sequential)] public struct ENUM_DEPENDENT { public nint Name, Display; public int Type, State, Accepts, ExitCode, SpecificCode, CheckPoint, WaitHint; }
    [StructLayout(LayoutKind.Sequential)] public struct SERVICE_CONFIG { public int Type, StartType, ErrorControl; public nint Path, Group; public int Tag; public nint Dependencies, Account, Display; }

    public sealed class ScHandle() : SafeHandleZeroOrMinusOneIsInvalid(true) { protected override bool ReleaseHandle() => CloseServiceHandle(handle); }

    [DllImport("advapi32")] static extern bool CloseServiceHandle(nint h);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ScHandle OpenSCManagerW(string? machine, string? db, uint access);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ScHandle OpenServiceW(ScHandle scm, string name, uint access);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool EnumServicesStatusExW(ScHandle scm, int level, int type, int state, void* buf, int size, out int needed, out int count, ref int resume, string? group);
    [DllImport("advapi32", SetLastError = true)] public static extern bool QueryServiceConfigW(ScHandle svc, void* buf, int size, out int needed);
    [DllImport("advapi32", SetLastError = true)] public static extern bool QueryServiceConfig2W(ScHandle svc, int level, void* buf, int size, out int needed);
    [DllImport("advapi32", SetLastError = true)] public static extern bool QueryServiceStatusEx(ScHandle svc, int level, out SERVICE_STATUS_PROCESS s, int size, out int needed);
    [DllImport("advapi32", SetLastError = true)] public static extern bool EnumDependentServicesW(ScHandle svc, int state, void* buf, int size, out int needed, out int count);
    [DllImport("advapi32", SetLastError = true)] public static extern bool StartServiceW(ScHandle svc, int argc, nint argv);
    [DllImport("advapi32", SetLastError = true)] public static extern bool ControlService(ScHandle svc, int control, int* status);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool ChangeServiceConfigW(ScHandle svc, int type, int start, int error, string? path, string? group, nint tag, string? deps, string? account, string? password, string? display);
    [DllImport("advapi32", SetLastError = true)] public static extern bool ChangeServiceConfig2W(ScHandle svc, int level, int* info);
}
