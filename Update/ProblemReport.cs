using System.Runtime.InteropServices;
using System.Text;
using Hostdeck.UI;

namespace Hostdeck.Update;

/// <summary>
/// “Report a problem”: a new issue in the GitHub repository with the version, Windows and the error (or the latest
/// entries of error.log) filled in. Nothing is sent by itself: the issue form opens in the browser, the person
/// adds what happened, can edit everything and submits it. GitHub issues are public, and error texts may name
/// hosts: the settings page and the error dialog say so before the form opens.
/// </summary>
static class ProblemReport
{
    /// <summary>Characters of error text: with the rest, the address stays far below what a web server takes.</summary>
    const int ErrorLimit = 3000;
    const int LogEntries = 3;
    const int EntryLimit = ErrorLimit / LogEntries;

    public static string ErrorLog => Path.Combine(Store.LocalDir, "error.log");

    public static void Open(Exception? error = null) => WebPage.OpenUrl(Url(error));

    /// <summary>The new-issue page; <paramref name="error"/> — the error that was just shown, otherwise error.log is used.</summary>
    public static string Url(Exception? error)
    {
        var title = $"Hostdeck {HomeView.Version}: " + (error == null ? "" : Cut($"{error.GetType().Name}: {error.Message}", 120));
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
        return Updater.ProjectPage + "/issues/new" +
               "?title=" + Uri.EscapeDataString(title) +
               "&body=" + Uri.EscapeDataString(text.ToString());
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
