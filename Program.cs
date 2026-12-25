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
            File.AppendAllText(Update.ProblemReport.ErrorLog, $"{DateTime.Now:u} {ex}\r\n\r\n");
        }
        catch { }
        var answer = MessageBox.Show(ex.Message + "\n\n" + Lang.T("Review a local report for this error? The report is only shared if you copy it into a GitHub issue yourself."),
            Lang.T("Hostdeck — error"), MessageBoxButtons.YesNo, MessageBoxIcon.Error, MessageBoxDefaultButton.Button2);
        if (answer == DialogResult.Yes) Update.ProblemReport.Open(ex);
    }
}
