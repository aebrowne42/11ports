using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ElevenPorts;

/// <summary>
/// 11ports itself never runs as administrator, so nothing it starts does either. When one action needs those rights, a second copy
/// is started for that action alone, Windows asks for permission, and the copy ends. It reports back only through its exit code.
/// </summary>
static class Elevated
{
    public static bool IsAdmin { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static void Run(IReadOnlyList<string> args)
    {
        int code;
        if (IsAdmin) code = Perform(args);
        else
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            psi.ArgumentList.Add("--elevated");
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;   // throws error 1223 when the user says no
            p.WaitForExit();
            code = p.ExitCode;
        }
        if (code != 0) throw new Win32Exception(code);
    }

    public static int Perform(IReadOnlyList<string> a)
    {
        try
        {
            switch (a[0])
            {
                case "svc-start": WinServices.Start(a[1]); break;
                case "svc-stop": WinServices.Stop(a[1]); break;
                case "svc-restart": WinServices.Restart(a[1]); break;
                case "svc-type": WinServices.SetStartType(a[1], a[2]); break;
                case "startup-approve": Startup.WriteApproval(Enum.Parse<StartupPlace>(a[1]), a[2], a[3] == "1"); break;
                case "task-enable": Tasks.SetEnabled(a[1], a[2] == "1"); break;
                case "task-create": Tasks.Create(JsonSerializer.Deserialize<TaskRequest>(Encoding.UTF8.GetString(Convert.FromBase64String(a[1])))!); break;
                case "task-delete": Tasks.Delete(a[1]); break;
                case "kill":
                    foreach (var one in a.Skip(1))
                    {
                        var parts = one.Split(':');
                        int e = Processes.Kill(int.Parse(parts[0]), DateTime.FromFileTime(long.Parse(parts[1])));
                        if (e != 0) return e;
                    }
                    break;
                default: return 87;
            }
            return 0;
        }
        catch (Win32Exception e) { return e.NativeErrorCode == 0 ? 1 : e.NativeErrorCode; }
        catch (Exception e) { return e.HResult == 0 ? 1 : e.HResult; }
    }
}
