using System.Web;
using Hostdeck.Update;
using Xunit;

namespace Hostdeck.Tests;

public sealed class ProblemReportTests
{
    public ProblemReportTests() => TestHome.Reset();

    static (string Page, string Title, string Text) Parse(string url)
    {
        var uri = new Uri(url);
        var query = HttpUtility.ParseQueryString(uri.Query);
        return (uri.GetLeftPart(UriPartial.Path), query["title"]!, query["body"]!);
    }

    [Fact]
    public void ErrorGoesIntoANewIssue()
    {
        var (page, title, text) = Parse(ProblemReport.Url(new InvalidOperationException("boom at 10.0.0.1")));

        Assert.Equal(Updater.ProjectPage + "/issues/new", page);
        Assert.Contains("InvalidOperationException: boom at 10.0.0.1", title);
        Assert.Contains("boom at 10.0.0.1", text);
    }

    [Fact]
    public void LongLogKeepsTheNewestErrorsHeadsAndAShortAddress()
    {
        var entries = Enumerable.Range(1, 5).Select(i => $"2026-11-0{i} 08:00:00Z System.Exception: entry {i}\r\n" + new string('x', 4000));
        File.WriteAllText(ProblemReport.ErrorLog, string.Join("\r\n\r\n", entries) + "\r\n\r\n");

        var url = ProblemReport.Url(null);
        var (_, _, text) = Parse(url);

        // The last three errors, each with its time and message; the older ones are left out.
        Assert.Contains("entry 3", text);
        Assert.Contains("entry 5", text);
        Assert.DoesNotContain("entry 2", text);
        Assert.True(url.Length < 8000, $"address of {url.Length} characters");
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
