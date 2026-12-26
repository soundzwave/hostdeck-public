using System.Net;
using System.Net.Sockets;
using System.Text;
using Hostdeck.Update;
using Xunit;

namespace Hostdeck.Tests;

/// <summary>The update check reads GitHub's "latest release" answer.</summary>
public sealed class UpdaterTests : IDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    string answer = "";
    int status = 200;

    public UpdaterTests()
    {
        TestHome.Reset();
        listener.Start();
        _ = ServeAsync();
        Environment.SetEnvironmentVariable("HOSTDECK_UPDATE_API", $"http://127.0.0.1:{Port}/repos/soundzwave/hostdeck-public/releases/latest");
    }

    int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOSTDECK_UPDATE_API", null);
        stop.Cancel();
        listener.Stop();
    }

    /// <summary>Answers every request with <see cref="answer"/>: enough HTTP for HttpClient.</summary>
    async Task ServeAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(stop.Token); }
            catch { return; }
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var head = new StringBuilder();
                while (!head.ToString().Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(buffer);
                    if (n == 0) break;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                }
                var body = Encoding.UTF8.GetBytes(answer);
                var reply = $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
                await stream.WriteAsync(body);
            }
        }
    }

    [Fact]
    public async Task ReleaseFromGitHub_HashFromTheNotes()
    {
        var sha = new string('a', 64);
        answer = $$$"""
            {"tag_name":"v9.1.0-beta","name":"Hostdeck 9.1.0-beta","html_url":"https://github.com/soundzwave/hostdeck-public/releases/tag/v9.1.0-beta",
             "body":"- Terminal background\n\nSHA256: {{{sha}}}","published_at":"2026-11-26T12:00:00Z",
             "assets":[{"name":"Hostdeck-9.1.0-beta-x64.msi","browser_download_url":"https://example.test/Hostdeck-9.1.0-beta-x64.msi"}]}
            """;

        await Updater.CheckAsync();

        Assert.Null(Updater.Error);
        var r = Updater.Latest!;
        Assert.Equal("9.1.0-beta", r.Version);
        Assert.Equal("- Terminal background", r.Notes);
        Assert.Equal(sha, r.Sha256);
        Assert.Equal("https://example.test/Hostdeck-9.1.0-beta-x64.msi", r.MsiUrl);
        Assert.Equal("Hostdeck-9.1.0-beta-x64.msi", r.MsiName);
        Assert.Equal("https://github.com/soundzwave/hostdeck-public/releases/tag/v9.1.0-beta", r.PageUrl);
        Assert.True(Updater.Available);
    }

    [Fact]
    public async Task AssetDigestServesWhenTheNotesHaveNoHash()
    {
        answer = "{\"tag_name\":\"v9.1.0\",\"body\":\"- fixes\"," +
                 "\"assets\":[{\"name\":\"Hostdeck-9.1.0-x64.msi\",\"browser_download_url\":\"https://example.test/x.msi\",\"digest\":\"sha256:" + new string('B', 64) + "\"}]}";

        await Updater.CheckAsync();

        Assert.Equal(new string('b', 64), Updater.Latest!.Sha256);
        Assert.Equal(Updater.ReleasesPage, Updater.Latest.PageUrl);
    }

    [Fact]
    public async Task NoReleaseYet()
    {
        status = 404;
        answer = """{"message":"Not Found"}""";

        await Updater.CheckAsync();

        Assert.Null(Updater.Latest);
        Assert.Equal("No Hostdeck releases on GitHub yet.", Updater.Error);
    }
}
