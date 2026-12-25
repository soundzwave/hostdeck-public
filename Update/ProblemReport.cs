using System.Runtime.InteropServices;
using System.Text;
using Hostdeck.UI;

namespace Hostdeck.Update;

/// <summary>
/// Builds an editable local report. The browser only gets the address of the blank GitHub issue form.
/// </summary>
static class ProblemReport
{
    /// <summary>Maximum number of error characters in a report.</summary>
    const int ErrorLimit = 3000;
    const int LogEntries = 3;
    const int EntryLimit = ErrorLimit / LogEntries;

    public static string ErrorLog => Path.Combine(Store.LocalDir, "error.log");
    public const string NewIssueUrl = Updater.ProjectPage + "/issues/new";

    public static void Open(Exception? error = null, IWin32Window? owner = null)
    {
        using var preview = new Preview(BuildText(error));
        if (preview.ShowDialog(owner) == DialogResult.OK) WebPage.OpenUrl(NewIssueUrl);
    }

    /// <summary>Text for the local preview, based on the current exception or the last entries of error.log.</summary>
    public static string BuildText(Exception? error)
    {
        // Each error reads from the top: its time and message, then where it happened.
        var details = error != null
            ? Cut(error.ToString(), ErrorLimit)
            : string.Join("\n\n", Entries().TakeLast(LogEntries).Select(e => Cut(e, EntryLimit)));
        var text = new StringBuilder()
            .AppendLine("### " + Lang.T("What happened"))
            .AppendLine(Lang.T("(what you did, what you expected and what happened instead)"))
            .AppendLine()
            .AppendLine("### " + Lang.T("Environment"))
            .AppendLine($"- Hostdeck {HomeView.Version}")
            .AppendLine($"- Windows {Environment.OSVersion.Version}, {RuntimeInformation.OSArchitecture}")
            .AppendLine("- " + Lang.T("Interface language: {0}", Lang.Code));
        if (details.Length > 0)
            text.AppendLine()
                .AppendLine("### " + (error != null ? Lang.T("Error") : Lang.T("Latest error log entries")))
                .AppendLine("```")
                .AppendLine(details)
                .AppendLine("```");
        return text.ToString();
    }

    sealed class Preview : DialogBase
    {
        public Preview(string text) : base(Lang.T("Report a problem"))
        {
            Paragraph(Lang.T("Review this report locally. Remove addresses, names and other private details before copying it into a public GitHub issue."));
            var report = new TextBox
            {
                Text = text,
                Multiline = true,
                AcceptsReturn = true,
                ScrollBars = ScrollBars.Vertical,
                Width = 440,
                Height = 290,
                AccessibleName = Lang.T("Report text"),
            };
            Wide(report);
            var copied = Hint("");
            report.TextChanged += (_, _) => copied.Text = "";
            AddButton(Lang.T("Copy report"), (_, _) =>
            {
                if (report.Text.Length == 0) return;
                try
                {
                    Clipboard.SetText(report.Text);
                    copied.Text = Lang.T("Report copied. Paste it into the issue if you choose to share it.");
                }
                catch (Exception ex) when (ex is ExternalException or ThreadStateException)
                {
                    copied.Text = Lang.T("Could not copy the report. Select the text and try copying it again.");
                }
            });
            Finish(Lang.T("Open blank GitHub issue"), Lang.T("Close"));
        }
    }

    /// <summary>error.log entries, oldest first; each starts with its time ("2026-11-02 08:09:13Z …").</summary>
    static List<string> Entries()
    {
        try
        {
            return File.Exists(ErrorLog)
                ? File.ReadAllText(ErrorLog).Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "\n…";

    /// <summary>For the settings page: how many errors the log holds and when the last one was.</summary>
    public static object Dto()
    {
        var entries = Entries();
        return new { errors = entries.Count, last = entries.Count > 0 && entries[^1].Length >= 16 ? entries[^1][..16] : null };
    }
}
