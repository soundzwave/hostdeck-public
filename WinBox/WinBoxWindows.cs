using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Hostdeck.WinBox;

sealed record WinBoxWindow(IntPtr Hwnd, int Pid, string Title, string ClassName);

static partial class WinBoxWindows
{
    static bool IsWinBoxProcess(int pid, Dictionary<int, bool> cache)
    {
        if (cache.TryGetValue(pid, out var known)) return known;
        bool result;
        try
        {
            using var p = Process.GetProcessById(pid);
            result = p.ProcessName.StartsWith("winbox", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            result = false;
        }
        return cache[pid] = result;
    }

    /// <summary>Visible, unowned top-level windows of WinBox processes (optionally of one process).</summary>
    public static List<WinBoxWindow> Enumerate(int? pid = null)
    {
        var cache = new Dictionary<int, bool>();
        var list = new List<WinBoxWindow>();
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h) || Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return true;
            if ((Native.GetStyle(h, Native.GWL_EXSTYLE) & Native.WS_EX_TOOLWINDOW) != 0) return true;
            var p = Native.GetPid(h);
            if (pid is int only && p != only) return true;
            if (!IsWinBoxProcess(p, cache)) return true;
            var r = Native.GetRect(h);
            if (r.Width < 120 || r.Height < 80) return true; // helper and splash windows
            list.Add(new WinBoxWindow(h, p, Native.GetText(h), Native.GetClass(h)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static string? FindExecutable(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "WinBox.exe"),
            Path.Combine(AppContext.BaseDirectory, "winbox64.exe"),
            Path.Combine(local, "WinBox.exe"),
            Path.Combine(local, "Programs", "WinBox", "WinBox.exe"),
            Path.Combine(programs, "MikroTik", "WinBox", "WinBox.exe"),
            Path.Combine(programs, "WinBox", "WinBox.exe"),
            Path.Combine(desktop, "WinBox.exe"),
            Path.Combine(desktop, "winbox", "WinBox.exe"),
            Path.Combine(desktop, "winbox64.exe"),
        ];
        var found = candidates.FirstOrDefault(File.Exists);
        if (found != null) return found;

        // Fall back to a WinBox that is already running.
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (!p.ProcessName.StartsWith("winbox", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (p.MainModule?.FileName is { } path) return path;
                }
                catch { }
            }
        }
        return null;
    }

    public static Process Launch(string exe, string address, string? user, string? password)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
        };
        // WinBox 3 and 4 both accept: <connect-to> [<login> [<password>]]
        psi.ArgumentList.Add(address);
        if (!string.IsNullOrEmpty(user) && password != null)
        {
            psi.ArgumentList.Add(user);
            psi.ArgumentList.Add(password);
        }
        return Process.Start(psi) ?? throw new InvalidOperationException(Lang.T("WinBox did not start"));
    }

    // "admin@10.0.0.1 (Core-R1) - WinBox (64bit) v7.15 on CCR2004 (arm64)"
    [GeneratedRegex(@"^[^@\s]+@(?<host>\S+)\s+\((?<id>[^)]*)\)")]
    private static partial Regex SessionTitle();

    public static (string? Host, string? Identity) ParseTitle(string title)
    {
        var m = SessionTitle().Match(title);
        return m.Success ? (m.Groups["host"].Value, m.Groups["id"].Value) : (null, null);
    }
}
