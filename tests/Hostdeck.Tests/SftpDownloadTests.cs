using System.Text;
using Hostdeck.UI;
using Xunit;

namespace Hostdeck.Tests;

public sealed class SftpDownloadTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("hostdeck-sftp-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteDownloadPreservesExistingFile(bool cancel)
    {
        var target = Path.Combine(folder, "backup.txt");
        await File.WriteAllTextAsync(target, "previous copy");
        using var cts = new CancellationTokenSource();

        var download = SftpView.DownloadToFileAsync(target, async (output, token) =>
        {
            await output.WriteAsync("partial download"u8.ToArray(), token);
            if (!cancel) throw new IOException("Connection lost");
            cts.Cancel();
        }, cts.Token);

        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        else await Assert.ThrowsAsync<IOException>(() => download);
        Assert.Equal("previous copy", await File.ReadAllTextAsync(target));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(folder)));
    }

    [Fact]
    public async Task CompletedDownloadReplacesExistingFile()
    {
        var target = Path.Combine(folder, "backup.txt");
        await File.WriteAllTextAsync(target, "previous copy");
        var contents = Encoding.UTF8.GetBytes("updated backup");

        var length = await SftpView.DownloadToFileAsync(target, async (output, token) =>
        {
            await output.WriteAsync(contents, token);
            Assert.Equal("previous copy", await File.ReadAllTextAsync(target, token));
        }, CancellationToken.None);

        Assert.Equal(contents.Length, length);
        Assert.Equal(contents, await File.ReadAllBytesAsync(target));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(folder)));
    }
}
