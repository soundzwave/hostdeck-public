using System.Reflection;
using Hostdeck.UI;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Hostdeck.Tests;

public sealed class SftpUploadTests
{
    const string Target = "/backups/host.txt";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedUploadLeavesPreviousFileIntact(bool disconnected)
    {
        var (client, remote) = Remote();
        remote.Files[Target] = [1, 2, 3];
        remote.Interrupt = () =>
        {
            remote.Connected = !disconnected;
            throw new SshConnectionException("Transfer interrupted");
        };
        using var contents = new MemoryStream([4, 5, 6]);

        await Assert.ThrowsAsync<SshConnectionException>(() =>
            SftpView.UploadToFileAsync(client, contents, Target, null, CancellationToken.None));

        Assert.Equal(new byte[] { 1, 2, 3 }, remote.Files[Target]);
        Assert.Equal(disconnected ? 2 : 1, remote.Files.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteUploadPublishesToFinalName(bool existing)
    {
        var (client, remote) = Remote();
        if (existing) remote.Files[Target] = [1, 2, 3];
        using var contents = new MemoryStream([4, 5, 6]);

        await SftpView.UploadToFileAsync(client, contents, Target, null, CancellationToken.None);

        Assert.Equal(new byte[] { 4, 5, 6 }, remote.Files[Target]);
        Assert.Single(remote.Files);
        Assert.Equal(existing, remote.UsedPosixRename);
    }

    [Fact]
    public async Task ServerWithoutAtomicReplaceKeepsPreviousFile()
    {
        var (client, remote) = Remote();
        remote.Files[Target] = [1, 2, 3];
        remote.SupportsPosix = false;
        using var contents = new MemoryStream([4, 5, 6]);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            SftpView.UploadToFileAsync(client, contents, Target, null, CancellationToken.None));

        Assert.Equal(new byte[] { 1, 2, 3 }, remote.Files[Target]);
        Assert.Single(remote.Files);
    }

    static (ISftpClient, RemoteFiles) Remote()
    {
        var client = DispatchProxy.Create<ISftpClient, RemoteFiles>();
        return (client, (RemoteFiles)client);
    }

    public class RemoteFiles : DispatchProxy
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public bool Connected = true, SupportsPosix = true, UsedPosixRename;
        public Action? Interrupt;

        async Task Upload(Stream stream, string path, bool overwrite)
        {
            Assert.StartsWith("/backups/.hostdeck-", path);
            Assert.False(overwrite);
            Files.Add(path, [4]); // The server received the first part of the transfer.
            Interrupt?.Invoke();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            Files[path] = buffer.ToArray();
        }

        void Rename(string oldPath, string newPath, bool posix)
        {
            UsedPosixRename = posix;
            if (posix && !SupportsPosix) throw new NotSupportedException();
            if (!posix && Files.ContainsKey(newPath)) throw new IOException("Destination exists");
            Files[newPath] = Files[oldPath];
            Files.Remove(oldPath);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var a = args ?? [];
            switch (method?.Name)
            {
                case nameof(ISftpClient.UploadFileAsync):
                    return Upload((Stream)a[0]!, (string)a[1]!, (bool)a[2]!);
                case nameof(ISftpClient.ExistsAsync):
                    return Task.FromResult(Files.ContainsKey((string)a[0]!));
                case nameof(ISftpClient.RenameFile):
                    Rename((string)a[0]!, (string)a[1]!, (bool)a[2]!);
                    return null;
                case nameof(ISftpClient.RenameFileAsync):
                    Rename((string)a[0]!, (string)a[1]!, posix: false);
                    return Task.CompletedTask;
                case nameof(ISftpClient.DeleteFileAsync):
                    Files.Remove((string)a[0]!);
                    return Task.CompletedTask;
                case "get_IsConnected":
                    return Connected;
                default:
                    throw new NotSupportedException(method?.Name);
            }
        }
    }
}
