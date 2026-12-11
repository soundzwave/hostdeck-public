using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Hostdeck.Servers;

/// <summary>
/// A small HTTP/1.1 file server for one folder: GET and HEAD of files (with a single byte range, so a broken download
/// can resume) and folder listings; PUT and POST of a raw body (curl -T, /tool fetch upload) when writing is allowed.
/// One request per connection. Plain TcpListener rather than HttpListener: http.sys wants an administrator to open a
/// port for everyone.
/// </summary>
sealed class HttpFileServer(Func<string> root, Func<bool> allowWrite, Action<ServerTransfer> report) : IDisposable
{
    public const int DefaultPort = 80;
    const int MaxLine = 16 * 1024;
    const int MaxHeaders = 100;
    static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(20);
    /// <summary>A transfer with no progress for this long is dropped.</summary>
    static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    TcpListener? listener;
    CancellationTokenSource? stop;

    public int Port { get; private set; }
    public bool Running => listener != null;

    /// <summary>Listens on <paramref name="address"/> (every IPv4 address of this computer by default); port 0 picks a free one (tests).</summary>
    public void Start(int port, IPAddress? address = null)
    {
        if (listener != null) return;
        var l = new TcpListener(address ?? IPAddress.Any, port);
        l.Server.ExclusiveAddressUse = true;
        l.Start();
        listener = l;
        Port = ((IPEndPoint)l.LocalEndpoint).Port;
        stop = new CancellationTokenSource();
        _ = AcceptAsync(l, stop.Token);
    }

    public void Stop()
    {
        stop?.Cancel();
        listener?.Stop();
        listener = null;
        stop = null;
    }

    public void Dispose() => Stop();

    async Task AcceptAsync(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await l.AcceptTcpClientAsync(ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue; // a connection reset before it was accepted
            }
            _ = Task.Run(async () =>
            {
                using (client)
                    try { await ServeAsync(client, ct); }
                    catch (Exception) { } // the connection broke or the server stopped
            });
        }
    }

    sealed record Request(string Method, string Target, string Path, Dictionary<string, string> Headers);

    async Task ServeAsync(TcpClient tcp, CancellationToken ct)
    {
        tcp.NoDelay = true;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(HeaderTimeout);
        var stream = tcp.GetStream();
        var input = new Input(stream);
        var client = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        var request = await ReadRequestAsync(input, idle.Token);
        if (request == null)
        {
            await RespondAsync(stream, 400, "Bad request", idle.Token);
            return;
        }
        idle.CancelAfter(IdleTimeout);
        switch (request.Method)
        {
            case "GET" or "HEAD":
                await GetAsync(stream, request, client, idle, ct);
                break;
            case "PUT" or "POST":
                await PutAsync(stream, input, request, client, idle, ct);
                break;
            case "OPTIONS":
                await WriteHeadAsync(stream, 204, [("Allow", "GET, HEAD, PUT, POST, OPTIONS")], 0, idle.Token);
                break;
            default:
                await RespondAsync(stream, 405, "Method not allowed", idle.Token, [("Allow", "GET, HEAD, PUT, POST, OPTIONS")]);
                break;
        }
    }

    static async Task<Request?> ReadRequestAsync(Input input, CancellationToken ct)
    {
        var line = await input.ReadLineAsync(MaxLine, ct);
        var parts = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not { Length: 3 } || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; ; i++)
        {
            var h = await input.ReadLineAsync(MaxLine, ct);
            if (h == null || i > MaxHeaders) return null;
            if (h.Length == 0) break;
            var colon = h.IndexOf(':');
            if (colon <= 0) return null;
            var name = h[..colon].Trim();
            var value = h[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var before) ? before + ", " + value : value;
        }
        // "GET http://host/path" (as a proxy would get it) is the same as "GET /path".
        var target = parts[1];
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https") target = absolute.PathAndQuery;
        var cut = target.IndexOfAny(['?', '#']);
        if (cut >= 0) target = target[..cut];
        if (!target.StartsWith('/')) return null;
        return new Request(parts[0].ToUpperInvariant(), target, Uri.UnescapeDataString(target), headers);
    }

    // ───────────────────────────── GET, HEAD ─────────────────────────────

    async Task GetAsync(NetworkStream stream, Request r, IPEndPoint client, CancellationTokenSource idle, CancellationToken server)
    {
        var head = r.Method == "HEAD";
        var full = ServerFiles.Resolve(root(), r.Path, out var relative);
        if (full == null)
        {
            if (!head) Refused(client, r.Path, false, Lang.T("the name points outside the server folder"));
            await RespondAsync(stream, 403, "Forbidden", idle.Token, head: head);
            return;
        }
        if (Directory.Exists(full))
        {
            if (!r.Target.EndsWith('/'))
                await RespondAsync(stream, 301, "Moved", idle.Token, [("Location", r.Target + "/")], head);
            else
                await ListingAsync(stream, full, r.Path, head, idle.Token);
            return;
        }
        FileStream file;
        try
        {
            file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Browsers ask for an icon by themselves: not worth a line in the list.
            if (!head && !relative.Equals("favicon.ico", StringComparison.OrdinalIgnoreCase)) Refused(client, relative, false, Lang.T("file not found"));
            await RespondAsync(stream, 404, "Not found", idle.Token, head: head);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!head) Refused(client, relative, false, ex.Message);
            await RespondAsync(stream, 403, "Cannot read the file", idle.Token, head: head);
            return;
        }

        await using (file)
        {
            var size = file.Length;
            long start = 0, end = size - 1;
            var status = 200;
            List<(string, string)> headers =
            [
                ("Content-Type", ContentType(full)),
                ("Accept-Ranges", "bytes"),
                ("Last-Modified", File.GetLastWriteTimeUtc(full).ToString("R")),
            ];
            if (r.Headers.TryGetValue("Range", out var range) && size > 0)
            {
                var parsed = ParseRange(range, size);
                if (parsed == null)
                {
                    await RespondAsync(stream, 416, "Range not satisfiable", idle.Token, [("Content-Range", $"bytes */{size}")], head);
                    return;
                }
                var (s, e) = parsed.Value;
                if (s >= 0)
                {
                    (start, end, status) = (s, e, 206);
                    headers.Add(("Content-Range", $"bytes {start}-{end}/{size}"));
                }
            }
            var length = size == 0 ? 0 : end - start + 1;
            await WriteHeadAsync(stream, status, headers, length, idle.Token);
            if (head) return;

            var transfer = new ServerTransfer { Protocol = "HTTP", Client = client, Path = relative, Size = length };
            report(transfer);
            var throttle = new ReportThrottle(report, transfer);
            try
            {
                file.Seek(start, SeekOrigin.Begin);
                var buffer = new byte[1 << 16];
                var left = length;
                while (left > 0)
                {
                    var n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), idle.Token);
                    if (n == 0) throw new IOException(Lang.T("the file got shorter during the transfer"));
                    await stream.WriteAsync(buffer.AsMemory(0, n), idle.Token);
                    idle.CancelAfter(IdleTimeout);
                    left -= n;
                    transfer.Add(n);
                    throttle.Tick();
                }
                transfer.Finish();
            }
            catch (OperationCanceledException)
            {
                transfer.Finish(server.IsCancellationRequested ? Lang.T("the server was stopped") : Lang.T("the device stopped taking data"));
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                transfer.Finish(ex.InnerException is SocketException ? Lang.T("the connection broke") : ex.Message);
            }
            report(transfer);
        }
    }



    /// <summary>(start, end) of "bytes=a-b", "bytes=a-" or "bytes=-n"; (-1, -1) — not a range we serve (send it all); null — unsatisfiable.</summary>
    internal static (long Start, long End)? ParseRange(string header, long size)
    {
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || header.Contains(',')) return (-1, -1);
        var spec = header[6..].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return (-1, -1);
        var a = spec[..dash].Trim();
        var b = spec[(dash + 1)..].Trim();
        if (a.Length == 0)
        {
            if (!long.TryParse(b, out var suffix) || suffix <= 0) return (-1, -1);
            return (Math.Max(0, size - suffix), size - 1);
        }
        if (!long.TryParse(a, out var start) || start < 0) return (-1, -1);
        if (start >= size) return null;
        var end = size - 1;
        if (b.Length > 0)
        {
            if (!long.TryParse(b, out end) || end < start) return (-1, -1);
            end = Math.Min(end, size - 1);
        }
        return (start, end);
    }

    static async Task ListingAsync(NetworkStream stream, string folder, string path, bool head, CancellationToken ct)
    {
        var shown = path.EndsWith('/') ? path : path + "/";
        var html = new StringBuilder();
        html.Append("<!doctype html><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\">")
            .Append("<title>").Append(WebUtility.HtmlEncode(shown)).Append("</title><style>")
            .Append("body{font:14px/1.5 system-ui,sans-serif;margin:24px;background:#16181d;color:#e6e8ee}")
            .Append("a{color:#8fb3ff;text-decoration:none}a:hover{text-decoration:underline}td{padding:2px 22px 2px 0}")
            .Append(".r{text-align:right}.d{color:#8e96a8}</style>")
            .Append("<h3>").Append(WebUtility.HtmlEncode(shown)).Append("</h3><table>");
        if (shown != "/") html.Append("<tr><td><a href=\"../\">../</a></td></tr>");
        var dir = new DirectoryInfo(folder);
        foreach (var d in dir.EnumerateDirectories().Where(Visible).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            html.Append("<tr><td><a href=\"").Append(Uri.EscapeDataString(d.Name)).Append("/\">")
                .Append(WebUtility.HtmlEncode(d.Name)).Append("/</a></td><td></td><td class=\"d\">")
                .Append(d.LastWriteTime.ToString("yyyy-MM-dd HH:mm")).Append("</td></tr>");
        foreach (var f in dir.EnumerateFiles().Where(f => Visible(f) && !ServerFiles.IsPart(f.Name)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            html.Append("<tr><td><a href=\"").Append(Uri.EscapeDataString(f.Name)).Append("\">")
                .Append(WebUtility.HtmlEncode(f.Name)).Append("</a></td><td class=\"r\">").Append(f.Length.ToString("N0"))
                .Append("</td><td class=\"d\">").Append(f.LastWriteTime.ToString("yyyy-MM-dd HH:mm")).Append("</td></tr>");
        html.Append("</table><p class=\"d\">Hostdeck</p>");
        var body = Encoding.UTF8.GetBytes(html.ToString());
        await WriteHeadAsync(stream, 200, [("Content-Type", "text/html; charset=utf-8")], body.Length, ct);
        if (!head) await stream.WriteAsync(body, ct);
    }

    static bool Visible(FileSystemInfo f) => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;

    static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".htm" or ".html" => "text/html; charset=utf-8",
        ".txt" or ".cfg" or ".conf" or ".rsc" or ".log" or ".ini" or ".csv" => "text/plain; charset=utf-8",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".svg" => "image/svg+xml",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };

    // ───────────────────────────── PUT, POST ─────────────────────────────

    async Task PutAsync(NetworkStream stream, Input input, Request r, IPEndPoint client, CancellationTokenSource idle, CancellationToken server)
    {
        var full = ServerFiles.Resolve(root(), r.Path, out var relative);
        if (!allowWrite())
        {
            Refused(client, relative.Length > 0 ? relative : r.Path, true, Lang.T("writing to the server is turned off"));
            await RespondAsync(stream, 403, "Writing is disabled on this server", idle.Token);
            return;
        }
        if (full == null || relative.Length == 0 || r.Path.EndsWith('/'))
        {
            Refused(client, r.Path, true, Lang.T("a file name inside the server folder is needed"));
            await RespondAsync(stream, 403, "A file name inside the server folder is required", idle.Token);
            return;
        }
        var chunked = r.Headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        long? length = r.Headers.TryGetValue("Content-Length", out var cl) && long.TryParse(cl, out var l) && l >= 0 ? l : null;
        if (!chunked && length == null)
        {
            await RespondAsync(stream, 411, "Length required", idle.Token);
            return;
        }
        IncomingFile incoming;
        try
        {
            incoming = new IncomingFile(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Refused(client, relative, true, ex.Message);
            await RespondAsync(stream, 409, "Cannot create the file", idle.Token);
            return;
        }

        using (incoming)
        {
            var transfer = new ServerTransfer { Protocol = "HTTP", Client = client, Path = relative, Upload = true, Size = chunked ? null : length };
            report(transfer);
            var throttle = new ReportThrottle(report, transfer);
            try
            {
                if (r.Headers.TryGetValue("Expect", out var expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
                    await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), idle.Token);
                var buffer = new byte[1 << 16];
                async Task CopyAsync(long count)
                {
                    while (count > 0)
                    {
                        var n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), idle.Token);
                        if (n == 0) throw new IOException(Lang.T("the connection closed before the end of the file"));
                        await incoming.Stream.WriteAsync(buffer.AsMemory(0, n), idle.Token);
                        idle.CancelAfter(IdleTimeout);
                        count -= n;
                        transfer.Add(n);
                        throttle.Tick();
                    }
                }
                if (!chunked) await CopyAsync(length!.Value);
                else
                    while (true)
                    {
                        var line = await input.ReadLineAsync(MaxLine, idle.Token) ?? throw new IOException(Lang.T("the connection closed before the end of the file"));
                        var hex = line.Split(';')[0].Trim();
                        if (!long.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var chunk) || chunk < 0)
                            throw new InvalidDataException("chunk");
                        if (chunk == 0)
                        {
                            while (await input.ReadLineAsync(MaxLine, idle.Token) is { Length: > 0 }) { } // trailers
                            break;
                        }
                        await CopyAsync(chunk);
                        await input.ReadLineAsync(MaxLine, idle.Token); // the CR LF after the chunk
                    }
                var replaced = incoming.Replaces;
                incoming.Commit();
                transfer.Finish();
                report(transfer);
                await RespondAsync(stream, replaced ? 200 : 201, replaced ? "Replaced" : "Created", idle.Token);
            }
            catch (InvalidDataException)
            {
                transfer.Finish(Lang.T("malformed request body"));
                report(transfer);
                await RespondAsync(stream, 400, "Bad chunked body", CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                transfer.Finish(server.IsCancellationRequested ? Lang.T("the server was stopped") : Lang.T("the device stopped sending data"));
                report(transfer);
            }
            catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException)
            {
                var diskFull = IncomingFile.IsDiskFull(ex);
                transfer.Finish(diskFull ? Lang.T("the disk is full") : ex.InnerException is SocketException ? Lang.T("the connection broke") : ex.Message);
                report(transfer);
                try { await RespondAsync(stream, diskFull ? 507 : 500, diskFull ? "Disk full" : "Cannot write the file", CancellationToken.None); }
                catch (Exception) { } // the connection itself is what broke
            }
        }
    }

    // ───────────────────────────── responses ─────────────────────────────

    void Refused(IPEndPoint client, string path, bool upload, string error)
    {
        var t = new ServerTransfer { Protocol = "HTTP", Client = client, Path = path.TrimStart('/'), Upload = upload };
        t.Finish(error);
        report(t);
    }

    static string Reason(int status) => status switch
    {
        200 => "OK", 201 => "Created", 204 => "No Content", 206 => "Partial Content", 301 => "Moved Permanently",
        400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", 409 => "Conflict",
        411 => "Length Required", 416 => "Range Not Satisfiable", 507 => "Insufficient Storage", _ => "Internal Server Error",
    };

    static async Task WriteHeadAsync(NetworkStream stream, int status, IEnumerable<(string Name, string Value)> headers, long length, CancellationToken ct)
    {
        var head = new StringBuilder($"HTTP/1.1 {status} {Reason(status)}\r\nServer: Hostdeck\r\nConnection: close\r\n");
        foreach (var (n, v) in headers) head.Append(n).Append(": ").Append(v).Append("\r\n");
        if (status != 204) head.Append("Content-Length: ").Append(length).Append("\r\n");
        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct);
    }

    /// <summary>A short plain-text answer: the status line and a sentence for whoever reads it in a terminal.</summary>
    static async Task RespondAsync(NetworkStream stream, int status, string text, CancellationToken ct,
        IEnumerable<(string, string)>? headers = null, bool head = false)
    {
        var body = Encoding.UTF8.GetBytes($"{status} {text}\n");
        await WriteHeadAsync(stream, status, [("Content-Type", "text/plain; charset=utf-8"), .. headers ?? []], body.Length, ct);
        if (!head) await stream.WriteAsync(body, ct);
    }

    /// <summary>The connection's bytes: request lines first, then the body, through one buffer.</summary>
    sealed class Input(NetworkStream stream)
    {
        readonly byte[] buffer = new byte[1 << 16];
        int pos, len;

        async Task<bool> FillAsync(CancellationToken ct)
        {
            if (pos < len) return true;
            pos = 0;
            len = await stream.ReadAsync(buffer, ct);
            return len > 0;
        }

        /// <summary>One line without its CR LF; null at the end of the stream or past <paramref name="max"/> bytes.</summary>
        public async Task<string?> ReadLineAsync(int max, CancellationToken ct)
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (!await FillAsync(ct)) return null;
                var nl = Array.IndexOf(buffer, (byte)'\n', pos, len - pos);
                var end = nl < 0 ? len : nl;
                line.Write(buffer, pos, end - pos);
                pos = nl < 0 ? len : nl + 1;
                if (line.Length > max) return null;
                if (nl >= 0) return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
            }
        }

        public async Task<int> ReadAsync(Memory<byte> into, CancellationToken ct)
        {
            if (!await FillAsync(ct)) return 0;
            var n = Math.Min(into.Length, len - pos);
            buffer.AsMemory(pos, n).CopyTo(into);
            pos += n;
            return n;
        }
    }
}
