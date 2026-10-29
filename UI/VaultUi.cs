using System.Runtime.InteropServices;
using Microsoft.Win32;
using Hostdeck.Security;

namespace Hostdeck.UI;

/// <summary>Vault prompts (the master password dialog, which also starts Windows Hello) and auto-lock.</summary>
static class VaultUi
{
    static Task<bool>? pending;
    static System.Windows.Forms.Timer? idleTimer;

    /// <summary>
    /// True when the vault is open (opening it if needed). With <paramref name="create"/> a missing vault
    /// is created; otherwise a missing vault simply means "no stored secrets".
    /// </summary>
    public static Task<bool> EnsureUnlockedAsync(IWin32Window? owner, bool create = false)
    {
        if (Vault.IsUnlocked) return Task.FromResult(true);
        if (!Vault.Exists && !create) return Task.FromResult(false);
        // Several tabs may need the vault at once: they share one prompt. A prompt that has already
        // finished must not stay behind as the answer to the next lock (it did when Run completed
        // synchronously: the unlock dialog then never showed up again).
        if (pending != null) return pending;
        var run = Run();
        if (!run.IsCompleted) pending = run;
        return run;

        async Task<bool> Run()
        {
            try
            {
                if (!Vault.Exists) return await SetupAsync(owner, migrate: false);
                // Callers are often WebView2 message handlers: let the handler return before the modal loop.
                await Task.Yield();
                if (Vault.IsUnlocked) return true;
                using var dlg = new UnlockDialog();
                return dlg.ShowDialog(owner) == DialogResult.OK;
            }
            finally
            {
                pending = null;
            }
        }
    }

    /// <summary>Creates the vault and moves passwords saved by earlier versions into it.</summary>
    public static async Task<bool> SetupAsync(IWin32Window? owner, bool migrate)
    {
        var data = Store.Data;
        var legacy = migrate ? Keychain.LegacySecretCount(data) : 0;
        using var dlg = new VaultSetupDialog(legacy, await WindowsHello.IsAvailableAsync());
        if (dlg.ShowDialog(owner) != DialogResult.OK) return false;
        if (Keychain.LegacySecretCount(data) > 0) Keychain.MigrateLegacy(data);
        Store.Save();
        return true;
    }

    /// <summary>Locks after <see cref="AppSettings.AutoLockMinutes"/> without keyboard/mouse input and when Windows locks.</summary>
    public static void StartAutoLock(Control ui)
    {
        idleTimer = new System.Windows.Forms.Timer { Interval = 15_000 };
        idleTimer.Tick += (_, _) =>
        {
            var minutes = Store.Data.Settings.AutoLockMinutes;
            if (minutes > 0 && Vault.IsUnlocked && IdleTime() > TimeSpan.FromMinutes(minutes)) Vault.Lock();
        };
        idleTimer.Start();
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock && Store.Data.Settings.LockWithWindows && ui.IsHandleCreated)
                ui.BeginInvoke(Vault.Lock);
        };
    }

    static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds((uint)Environment.TickCount - info.dwTime) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
}
