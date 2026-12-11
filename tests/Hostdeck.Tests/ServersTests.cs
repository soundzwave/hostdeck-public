using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Hostdeck.Servers;
using Xunit;

namespace Hostdeck.Tests;

/// <summary>
/// The TFTP and HTTP servers of the "TFTP / HTTP" tab, on 127.0.0.1 with ports Windows picks, serving a throwaway folder.
/// The TFTP client here is written from the RFC, so it checks the server against the protocol rather than against itself.
/// </summary>
public sealed class ServersTests : IDisposable
{
    readonly string root = Path.Combine(TestHome.Dir, "server-" + Guid.NewGuid().ToString("N")[..8]);
    readonly ConcurrentQueue<ServerTransfer> reports = new();
    bool uploads = true;
    readonly TftpServer tftp;
    readonly HttpFileServer http;

    public ServersTests()
    {
        Directory.CreateDirectory(root);
        tftp = new TftpServer(() => root, () => uploads, reports.Enqueue);
        http = new HttpFileServer(() => root, () => uploads, reports.Enqueue);
        // Loopback only: listening on every address would make Windows Firewall ask the person at the desktop.
        tftp.Start(0, IPAddress.Loopback);
        http.Start(0, IPAddress.Loopback);
    }

    public void Dispose()
    {
        tftp.Dispose();
        http.Dispose();
    }

    static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)(i * 7 + i / 251)).ToArray();

    byte[] Put(string name, int n)
    {
        var data = Bytes(n);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, name))!);
        File.WriteAllBytes(Path.Combine(root, name), data);
        return data;
    }

    /// <summary>The finished report of the transfer of <paramref name="path"/> (the server reports after its last packet).</summary>
    async Task<ServerTransfer> Finished(string path)
    {
        for (var i = 0; i < 100; i++)
        {
            if (reports.LastOrDefault(r => r.Path == path && r.Finished != null) is { } done) return done;
            await Task.Delay(20);
        }
        throw new TimeoutException("no report for " + path);
    }

    // ───────────────────────────── names ─────────────────────────────

    [Theory]
    [InlineData("image.bin", "image.bin")]
    [InlineData("/fw/image.bin", "fw/image.bin")]
    [InlineData("fw\\c2960.bin", "fw/c2960.bin")]
    [InlineData("//a//b.txt", "a/b.txt")]
    public void Resolve_KeepsNamesInsideTheFolder(string requested, string relative)
    {
        var full = ServerFiles.Resolve(root, requested, out var rel);
        Assert.Equal(relative, rel);
        Assert.Equal(Path.Combine(root, relative.Replace('/', '\\')), full);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("fw/../../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("file.txt:stream")]
    [InlineData("NUL")]
    [InlineData("com1.txt")]
    [InlineData("name.")]
    [InlineData("name ")]
    public void Resolve_RefusesNamesThatLeaveTheFolder(string requested) =>
        Assert.Null(ServerFiles.Resolve(root, requested, out _));

    [Theory]
    [InlineData("*", 69, true)]
    [InlineData("69", 69, true)]
    [InlineData("60-80,8080", 69, true)]
    [InlineData("60-80,8080", 8080, true)]
    [InlineData("80", 69, false)]
    [InlineData("RPC", 69, false)]
    public void Firewall_ReadsRulePortLists(string ports, int port, bool covered) =>
        Assert.Equal(covered, Firewall.Covers(ports, port));

    // ───────────────────────────── TFTP ─────────────────────────────

    sealed class TftpError(ushort code, string message) : Exception($"{code} {message}")
    {
        public ushort Code => code;
    }

    static byte[] Request(ushort op, string name, Dictionary<string, string>? options)
    {
        using var ms = new MemoryStream();
        ms.Write([0, (byte)op]);
        foreach (var s in new[] { name, "octet" }.Concat(options?.SelectMany(o => new[] { o.Key, o.Value }) ?? []))
        {
            ms.Write(Encoding.ASCII.GetBytes(s));
            ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    static byte[] Packet(ushort op, ushort block, ReadOnlySpan<byte> data = default)
    {
        var p = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(p, op);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), block);
        data.CopyTo(p.AsSpan(4));
        return p;
    }

    static Dictionary<string, string> ParseOack(byte[] p)
    {
        var parts = Encoding.ASCII.GetString(p, 2, p.Length - 2).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return Enumerable.Range(0, parts.Length / 2).ToDictionary(i => parts[2 * i], i => parts[2 * i + 1]);
    }

    static async Task<UdpReceiveResult> ReceiveAsync(UdpClient udp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var r = await udp.ReceiveAsync(timeout.Token);
        if (BinaryPrimitives.ReadUInt16BigEndian(r.Buffer) == 5)
            throw new TftpError(BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(2)), Encoding.ASCII.GetString(r.Buffer, 4, r.Buffer.Length - 5));
        return r;
    }

    /// <summary>RRQ as a client does it; <paramref name="skipAck"/> leaves the ACK of that block unsent once (a lost packet).</summary>
    async Task<(byte[] Data, Dictionary<string, string>? Oack)> GetAsync(string name, Dictionary<string, string>? options = null, ushort? skipAck = null)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendAsync(Request(1, name, options), new IPEndPoint(IPAddress.Loopback, tftp.Port));
        var result = new MemoryStream();
        Dictionary<string, string>? oack = null;
        var blockSize = 512;
        ushort expected = 1;
        var skipped = false;
        while (true)
        {
            var r = await ReceiveAsync(udp);
            var op = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer);
            Assert.NotEqual(tftp.Port, r.RemoteEndPoint.Port); // the transfer runs from its own port
            if (op == 6)
            {
                oack = ParseOack(r.Buffer);
                if (oack.TryGetValue("blksize", out var b)) blockSize = int.Parse(b);
                await udp.SendAsync(Packet(4, 0), r.RemoteEndPoint);
                continue;
            }
            Assert.Equal(3, op);
            var block = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(2));
            if (block != expected)
            {
                await udp.SendAsync(Packet(4, block), r.RemoteEndPoint); // a repeat: acknowledge it again
                continue;
            }
            if (block == skipAck && !skipped)
            {
                skipped = true; // the server must send this block again
                continue;
            }
            result.Write(r.Buffer, 4, r.Buffer.Length - 4);
            await udp.SendAsync(Packet(4, block), r.RemoteEndPoint);
            expected++;
            if (r.Buffer.Length - 4 < blockSize) return (result.ToArray(), oack);
        }
    }

    async Task<Dictionary<string, string>?> SendAsync(string name, byte[] data, Dictionary<string, string>? options = null)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendAsync(Request(2, name, options), new IPEndPoint(IPAddress.Loopback, tftp.Port));
        var first = await ReceiveAsync(udp);
        var server = first.RemoteEndPoint;
        Dictionary<string, string>? oack = null;
        var blockSize = 512;
        if (BinaryPrimitives.ReadUInt16BigEndian(first.Buffer) == 6)
        {
            oack = ParseOack(first.Buffer);
            if (oack.TryGetValue("blksize", out var b)) blockSize = int.Parse(b);
        }
        else Assert.Equal(Packet(4, 0), first.Buffer);
        ushort block = 0;
        for (var offset = 0; ; offset += blockSize)
        {
            block++;
            var n = Math.Max(0, Math.Min(blockSize, data.Length - offset));
            await udp.SendAsync(Packet(3, block, data.AsSpan(offset, n)), server);
            var ack = await ReceiveAsync(udp);
            Assert.Equal(Packet(4, block), ack.Buffer);
            if (n < blockSize) return oack;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1300)]
    [InlineData(1024)] // a whole number of blocks ends with an empty one
    public async Task Tftp_SendsAFile(int length)
    {
        var data = Put("fw.bin", length);
        var (got, oack) = await GetAsync("fw.bin");
        Assert.Equal(data, got);
        Assert.Null(oack);
        var report = await Finished("fw.bin");
        Assert.Null(report.Error);
        Assert.Equal(length, report.Bytes);
        Assert.False(report.Upload);
    }

    [Fact]
    public async Task Tftp_NegotiatesBlockSizeAndTellsTheSize()
    {
        var data = Put("big.bin", 100_000);
        var (got, oack) = await GetAsync("/big.bin", new() { ["blksize"] = "8192", ["tsize"] = "0", ["windowsize"] = "4" });
        Assert.Equal(data, got);
        Assert.Equal("1468", oack!["blksize"]); // capped to a frame
        Assert.Equal("100000", oack["tsize"]);
        Assert.False(oack.ContainsKey("windowsize")); // not supported: left out, the client falls back to 1
    }

    [Fact]
    public async Task Tftp_SendsABlockAgainWhenTheAckIsLost()
    {
        var data = Put("lost.bin", 2000);
        var (got, _) = await GetAsync("lost.bin", new() { ["timeout"] = "1" }, skipAck: 2);
        Assert.Equal(data, got);
    }

    [Fact]
    public async Task Tftp_WrapsBlockNumbersPast65535()
    {
        var data = Put("wrap.bin", 8 * 65_540 + 3);
        var (got, _) = await GetAsync("wrap.bin", new() { ["blksize"] = "8" });
        Assert.Equal(data, got);
    }

    [Fact]
    public async Task Tftp_AnswersFileNotFoundAndAccessViolation()
    {
        var missing = await Assert.ThrowsAsync<TftpError>(() => GetAsync("nothing.bin"));
        Assert.Equal(1, missing.Code);
        Assert.NotNull((await Finished("nothing.bin")).Error);
        var outside = await Assert.ThrowsAsync<TftpError>(() => GetAsync("../outside.bin"));
        Assert.Equal(2, outside.Code);
    }

    [Fact]
    public async Task Tftp_ReceivesAFileIntoASubfolder()
    {
        var data = Bytes(5000);
        var oack = await SendAsync("backups/sw1-confg", data, new() { ["tsize"] = data.Length.ToString(), ["blksize"] = "1024" });
        Assert.Equal("1024", oack!["blksize"]);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(root, "backups", "sw1-confg")));
        Assert.Empty(Directory.EnumerateFiles(root, "*" + ServerFiles.PartSuffix, SearchOption.AllDirectories));
        var report = await Finished("backups/sw1-confg");
        Assert.True(report.Upload);
        Assert.Equal(data.Length, report.Size);
    }

    [Fact]
    public async Task Tftp_RefusesWritesWhenUploadsAreOff()
    {
        uploads = false;
        var refused = await Assert.ThrowsAsync<TftpError>(() => SendAsync("x.cfg", Bytes(10)));
        Assert.Equal(2, refused.Code);
        Assert.False(File.Exists(Path.Combine(root, "x.cfg")));
    }

    // ───────────────────────────── HTTP ─────────────────────────────

    HttpClient Client() => new() { BaseAddress = new Uri($"http://127.0.0.1:{http.Port}/") };

    /// <summary>A request exactly as written (HttpClient would clean "/../" up before sending it).</summary>
    async Task<string> RawAsync(string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, http.Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task Http_ServesFilesWithRangesAndHead()
    {
        var data = Put("fw/routeros 7.npk", 300_000);
        using var c = Client();
        Assert.Equal(data, await c.GetByteArrayAsync("fw/routeros%207.npk"));

        using var ranged = new HttpRequestMessage(HttpMethod.Get, "fw/routeros%207.npk") { Headers = { Range = new(1000, 1999) } };
        using var part = await c.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(data[1000..2000], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal("bytes 1000-1999/300000", part.Content.Headers.ContentRange!.ToString());

        using var head = await c.SendAsync(new HttpRequestMessage(HttpMethod.Head, "fw/routeros%207.npk"));
        Assert.Equal(300_000, head.Content.Headers.ContentLength);
        Assert.Equal("bytes", head.Headers.AcceptRanges.Single());
        var report = await Finished("fw/routeros 7.npk");
        Assert.Null(report.Error);
    }

    [Fact]
    public async Task Http_ListsFoldersAndRedirectsToTheSlash()
    {
        Put("fw/a.bin", 10);
        File.WriteAllBytes(Path.Combine(root, "fw", "b.bin.1234" + ServerFiles.PartSuffix), [1]);
        var redirect = await RawAsync("GET /fw HTTP/1.1\r\nHost: x\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 301", redirect);
        Assert.Contains("Location: /fw/", redirect);
        using var c = Client();
        var listing = await c.GetStringAsync("fw/");
        Assert.Contains("href=\"a.bin\"", listing);
        Assert.DoesNotContain(ServerFiles.PartSuffix, listing);
    }

    [Fact]
    public async Task Http_RefusesPathsOutsideTheFolder()
    {
        File.WriteAllText(Path.Combine(TestHome.Dir, "outside.txt"), "secret");
        Assert.StartsWith("HTTP/1.1 403", await RawAsync($"GET /../outside.txt HTTP/1.1\r\nHost: x\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 403", await RawAsync($"GET /%2e%2e/outside.txt HTTP/1.1\r\nHost: x\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 403", await RawAsync($"GET /..%5Coutside.txt HTTP/1.1\r\nHost: x\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 404", await RawAsync("GET /nothing.bin HTTP/1.1\r\nHost: x\r\n\r\n"));
    }

    [Fact]
    public async Task Http_ReceivesPutAndChunkedPost()
    {
        using var c = Client();
        var data = Bytes(200_000);
        using (var put = await c.PutAsync("backups/r1.rsc", new ByteArrayContent(data)))
            Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(root, "backups", "r1.rsc")));

        var chunked = await RawAsync("POST /r2.rsc HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6;x=1\r\n world\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 201", chunked);
        Assert.Equal("hello world", File.ReadAllText(Path.Combine(root, "r2.rsc")));

        using (var again = await c.PutAsync("r2.rsc", new StringContent("new")))
            Assert.Equal(HttpStatusCode.OK, again.StatusCode); // replaced
        Assert.Equal("new", File.ReadAllText(Path.Combine(root, "r2.rsc")));

        uploads = false;
        using (var refused = await c.PutAsync("r3.rsc", new StringContent("x")))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.False(File.Exists(Path.Combine(root, "r3.rsc")));
    }

    [Theory]
    [InlineData("bytes=0-9", 100, 0L, 9L)]
    [InlineData("bytes=90-", 100, 90L, 99L)]
    [InlineData("bytes=-10", 100, 90L, 99L)]
    [InlineData("bytes=50-500", 100, 50L, 99L)]
    [InlineData("bytes=0-1,5-6", 100, -1L, -1L)] // several ranges: the whole file
    public void Http_ParsesRanges(string header, long size, long start, long end) =>
        Assert.Equal((start, end), HttpFileServer.ParseRange(header, size));

    [Fact]
    public void Http_RangePastTheEndIsUnsatisfiable() => Assert.Null(HttpFileServer.ParseRange("bytes=100-", 100));
}
