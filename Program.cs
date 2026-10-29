using Hostdeck.UI;

namespace Hostdeck;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // WinBox 3 is DPI-unaware while this app is per-monitor aware; mixed hosting lets us parent its windows.
        Native.SetThreadDpiHostingBehavior(Native.DPI_HOSTING_BEHAVIOR_MIXED);
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);

        Store.Load();
        Lang.Load(Store.Data.Settings.Language);
        Application.Run(new MainForm(args));
    }

    static void Report(Exception? ex)
    {
        if (ex == null) return;
        try
        {
            Directory.CreateDirectory(Store.LocalDir);
            File.AppendAllText(Path.Combine(Store.LocalDir, "error.log"), $"{DateTime.Now:u} {ex}\r\n\r\n");
        }
        catch { }
        MessageBox.Show(ex.Message, Lang.T("Hostdeck — error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
