using Hostdeck.Update;
using Xunit;

namespace Hostdeck.Tests;

public sealed class ProblemReportTests
{
    public ProblemReportTests() => TestHome.Reset();

    [Fact]
    public void ErrorStaysInLocalReportAndIssueUrlIsBlank()
    {
        var report = ProblemReport.BuildText(new InvalidOperationException("boom at 10.0.0.1"));
        var issue = new Uri(ProblemReport.NewIssueUrl);

        Assert.Contains("InvalidOperationException: boom at 10.0.0.1", report);
        Assert.Equal(Updater.ProjectPage + "/issues/new", issue.AbsoluteUri);
        Assert.Empty(issue.Query);
        Assert.Empty(issue.Fragment);
    }

    [Fact]
    public void LongLogKeepsTheNewestErrorHeadingsAndLimitsThePreview()
    {
        var entries = Enumerable.Range(1, 5).Select(i => $"2026-11-0{i} 08:00:00Z System.Exception: entry {i}\r\n" + new string('x', 4000));
        File.WriteAllText(ProblemReport.ErrorLog, string.Join("\r\n\r\n", entries) + "\r\n\r\n");

        var text = ProblemReport.BuildText(null);

        // The last three errors, each with its time and message; the older ones are left out.
        Assert.Contains("entry 3", text);
        Assert.Contains("entry 5", text);
        Assert.DoesNotContain("entry 2", text);
        Assert.True(text.Length < 3500, $"report of {text.Length} characters");
    }

    [Fact]
    public void SettingsPageSeesHowManyErrorsThereAre()
    {
        File.WriteAllText(ProblemReport.ErrorLog, "2026-11-01 08:00:00Z System.Exception: a\r\n\r\n2026-11-02 09:15:00Z System.Exception: b\r\n\r\n");

        var dto = ProblemReport.Dto();

        Assert.Equal(2, (int)dto.GetType().GetProperty("errors")!.GetValue(dto)!);
        Assert.Equal("2026-11-02 09:15", dto.GetType().GetProperty("last")!.GetValue(dto));
    }
}
