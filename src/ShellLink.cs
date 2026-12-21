using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace ElevenPorts;

/// <summary>Reads .lnk files, following a shortcut that points to another shortcut.</summary>
static class ShellLink
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class Link;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, nint data, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key); void SetHotkey(short key);
        void GetShowCmd(out int show); void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem2
    {
        void BindToHandler(); void GetParent(); void GetDisplayName(); void GetAttributes(); void Compare();   // IShellItem, not used here
        void GetPropertyStore(); void GetPropertyStoreWithCreateObject(); void GetPropertyStoreForKeys(); void GetPropertyDescriptionList(); void Update(); void GetProperty(); void GetCLSID(); void GetFileTime(); void GetInt32();
        [PreserveSig] int GetString(in PropertyKey key, out nint text);
    }
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Set; public uint Id; }
    [DllImport("shell32")] static extern int SHCreateItemFromIDList(nint list, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem2 item);

    /// <summary>A link to a Start Menu entry points to something that is not a file, but that knows which program it stands for (System.Link.TargetParsingPath).</summary>
    static string TargetOf(nint list)
    {
        if (SHCreateItemFromIDList(list, typeof(IShellItem2).GUID, out var item) != 0) return "";
        if (item.GetString(new PropertyKey { Set = new("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), Id = 2 }, out nint text) != 0) return "";
        try { return Marshal.PtrToStringUni(text) ?? ""; } finally { Marshal.FreeCoTaskMem(text); }
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern bool SHGetPathFromIDListW(nint list, StringBuilder path);

    /// <summary>The program and its arguments as one command line, or the shortcut's own path when it points to something that isn't a file.</summary>
    public static string Read(string file)
    {
        var written = File.GetLastWriteTimeUtc(file);
        if (Cache.TryGetValue(file, out var c) && c.Written == written) return c.Command;
        string command = OnShellThread(() => Read(file, 0));
        Cache[file] = (written, command);
        return command;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Written, string Command)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Shortcut objects only work on a thread of the kind windows use (STA). The background threads here are not.</summary>
    static T OnShellThread<T>(Func<T> f)
    {
        T result = default!; Exception? error = null;
        var t = new Thread(() => { try { result = f(); } catch (Exception e) { error = e; } });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
        return error == null ? result : throw new InvalidOperationException(error.Message, error);
    }

    static string Read(string file, int depth)
    {
        try
        {
            var link = (IShellLinkW)new Link();
            ((IPersistFile)link).Load(file, 0);
            var path = new StringBuilder(1024); var args = new StringBuilder(4096);
            link.GetPath(path, path.Capacity, 0, 4);   // 4: as written, with variables
            if (path.Length == 0)
            {
                link.GetIDList(out nint list);
                if (list != 0) { if (!SHGetPathFromIDListW(list, path)) path.Append(TargetOf(list)); Marshal.FreeCoTaskMem(list); }
            }
            link.GetArguments(args, args.Capacity);
            string target = Environment.ExpandEnvironmentVariables(path.ToString());
            if (target == "") return file;
            if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && depth < 3 && File.Exists(target)) return $"{Read(target, depth + 1)} {args}".TrimEnd();
            return $"\"{target}\" {args}".TrimEnd();
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidCastException) { return file; }
    }

    public static void Write(string file, string target, string args, string folder, string about) => OnShellThread(() =>
    {
        var link = (IShellLinkW)new Link();
        link.SetPath(target); link.SetArguments(args); link.SetWorkingDirectory(folder); link.SetDescription(about);
        ((IPersistFile)link).Save(file, true);
        return true;
    });
}
