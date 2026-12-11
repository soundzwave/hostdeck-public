using System.Runtime.InteropServices;

namespace Hostdeck.UI;

/// <summary>
/// Shortcuts to Hostdeck (Start menu, desktop, pinned to the taskbar) whose icon is a copy the installer kept in
/// %APPDATA%\Microsoft\Installer\{product code}\. Every update has a new product code and deletes the old copy;
/// the installer recreates its own shortcuts, but a taskbar pin is a copy it never touches, so it turned into a
/// blank page. Such shortcuts take the icon from Hostdeck.exe itself, whose path does not change.
/// </summary>
static class ShortcutIcons
{
    const int SHCNE_ASSOCCHANGED = 0x08000000;
    const uint SHCNF_IDLIST = 0;

    [DllImport("shell32.dll")]
    static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetLongPathName(string shortPath, char[] longPath, uint size);

    /// <summary>"C:\Users\JOHNSM~1\…" and "C:\Users\john.smith\…" are one file.</summary>
    static string LongPath(string path)
    {
        var buffer = new char[1024];
        var n = GetLongPathName(path, buffer, (uint)buffer.Length);
        return n > 0 && n < buffer.Length ? new string(buffer, 0, (int)n) : path;
    }

    /// <summary>Best effort, off the UI thread: a shortcut that cannot be read or written stays as it is.</summary>
    public static void Repair()
    {
        try
        {
            // Only the installed copy: a portable or test build must not take over the user's shortcuts.
            if (Environment.ProcessPath is not { } running || Type.GetTypeFromProgID("WScript.Shell") is not { } shellType) return;
            var exe = LongPath(running);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var installerIcons = Path.Combine(appData, "Microsoft", "Installer") + Path.DirectorySeparatorChar;
            string[] folders =
            [
                Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned"),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            ];
            dynamic shell = Activator.CreateInstance(shellType)!;
            var changed = false;
            foreach (var folder in folders.Where(Directory.Exists))
                foreach (var path in Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories))
                {
                    try
                    {
                        dynamic link = shell.CreateShortcut(path);
                        if (!string.Equals(LongPath((string)link.TargetPath), exe, StringComparison.OrdinalIgnoreCase)) continue;
                        var icon = ((string)link.IconLocation).Split(',')[0];
                        if (icon.Length == 0 || !LongPath(icon).StartsWith(installerIcons, StringComparison.OrdinalIgnoreCase) && File.Exists(icon)) continue;
                        link.IconLocation = exe + ",0";
                        link.Save();
                        changed = true;
                    }
                    catch (Exception)
                    {
                        // someone else's or a locked shortcut
                    }
                }
            // Explorer keeps icons in a cache; this makes it read them again.
            if (changed) SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception)
        {
            // no WScript.Shell, no access: the icons stay as they were
        }
    }
}
