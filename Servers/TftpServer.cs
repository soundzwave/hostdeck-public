using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Hostdeck.Servers;

/// <summary>
/// TFTP server (RFC 1350) for the files of one folder: devices take firmware and configs from it (copy tftp: flash:)
/// and, when writing is allowed, put files into it (copy running-config tftp:). The options blksize, tsize and timeout
/// (RFC 2347–2349) are understood. Block numbers wrap to 0 after 65535, so files over 32 MB work with clients that
/// wrap too (Cisco, tftp-hpa, curl do). Each transfer runs from its own UDP port, as the protocol wants. Netascii is
/// sent as it is, like most servers do: configs are text with CR LF or LF either way.
/// </summary>
sealed class TftpServer(Func<string> root, Func<bool> allowWrite, Action<ServerTransfer> report) : IDisposable
{
    public const int DefaultPort = 69;
    /// <summary>Blocks larger than this would not fit an Ethernet frame and travel fragmented.</summary>
    const int MaxBlockSize = 1468;
    const int Retries = 5;
    static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    enum Op : ushort { Rrq = 1, Wrq = 2, Data = 3, Ack = 4, Error = 5, Oack = 6 }

    // TFTP error codes (RFC 1350, 2347).
    const ushort NotDefined = 0, FileNotFound = 1, AccessViolation = 2, DiskFull = 3, IllegalOperation = 4;

    /// <summary>Clients with a transfer running: a request they repeat before our answer arrives is not a second one.</summary>
    readonly HashSet<IPEndPoint> busy = [];
    Socket? socket;
    CancellationTokenSource? stop;

    public int Port { get; private set; }
    public bool Running => socket != null;

    /// <summary>Listens on <paramref name="address"/> (every IPv4 address of this computer by default); port 0 picks a free one (tests).</summary>
    public void Start(int port, IPAddress? address = null)
    {
        if (socket != null) return;
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.ExclusiveAddressUse = true;
            IgnoreUnreachable(s);
            // Which of our addresses the request came to: the transfer answers from the same one.
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            s.Bind(new IPEndPoint(address ?? IPAddress.Any, port));
        }
        catch
        {
            s.Dispose();
            throw;
        }
        socket = s;
        Port = ((IPEndPoint)s.LocalEndPoint!).Port;
        stop = new CancellationTokenSource();
        _ = ListenAsync(s, stop.Token);
    }

    /// <summary>Stops listening and breaks the transfers that are still running.</summary>
    public void Stop()
    {
        stop?.Cancel();
        socket?.Dispose();
        socket = null;
        stop = null;
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Windows turns an ICMP "port unreachable" for an earlier datagram into an error on the next receive
    /// (WSAECONNRESET): a device that went away must not break the server or a transfer.
    /// </summary>
    static void IgnoreUnreachable(Socket s)
    {
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        s.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
    }

    async Task ListenAsync(Socket s, CancellationToken ct)
    {
        var buffer = new byte[2048];
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveMessageFromResult r;
            try
            {
                r = await s.ReceiveMessageFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct);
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
                await Task.Delay(20, CancellationToken.None); // an oversized datagram and the like: skip it
                continue;
            }
            var client = (IPEndPoint)r.RemoteEndPoint;
            var request = buffer.AsSpan(0, r.ReceivedBytes).ToArray();
            var local = r.PacketInformation.Address;
            lock (busy)
                if (!busy.Add(client)) continue;
            _ = Task.Run(async () =>
            {
                try { await ServeAsync(request, client, local, ct); }
                catch (Exception) { } // the socket closed under a stopped transfer
                finally
                {
                    lock (busy) busy.Remove(client);
                }
            });
        }
    }

    async Task ServeAsync(byte[] request, IPEndPoint client, IPAddress? local, CancellationToken ct)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        IgnoreUnreachable(s);
        var unicast = local != null && !local.Equals(IPAddress.Any) && !local.Equals(IPAddress.Broadcast) &&
                      local.GetAddressBytes()[0] is < 224;
        s.Bind(new IPEndPoint(unicast ? local! : IPAddress.Any, 0));
        await s.ConnectAsync(client, ct); // only the client's own datagrams reach this socket

        var op = request.Length >= 2 ? (Op)BinaryPrimitives.ReadUInt16BigEndian(request) : 0;
        var fields = Strings(request.AsSpan(Math.Min(2, request.Length)));
        if (op is not (Op.Rrq or Op.Wrq) || fields.Count < 2)
        {
            await SendErrorAsync(s, IllegalOperation, "Illegal TFTP operation", ct);
            return;
        }
        var name = fields[0];
        var mode = fields[1].ToLowerInvariant();
        var upload = op == Op.Wrq;
        var full = ServerFiles.Resolve(root(), name, out var relative);
        var transfer = new ServerTransfer
        {
            Protocol = "TFTP", Client = client, Path = full != null && relative.Length > 0 ? relative : name, Upload = upload,
        };
        if (mode is not ("octet" or "netascii"))
        {
            await RefuseAsync(s, transfer, IllegalOperation, "Only octet and netascii modes are supported", Lang.T("mode {0} is not supported", mode), ct);
            return;
        }
        if (full == null || relative.Length == 0)
        {
            await RefuseAsync(s, transfer, AccessViolation, "Access violation", Lang.T("the name points outside the server folder"), ct);
            return;
        }

        // Options (RFC 2347): understood ones go back in an OACK, the rest are ignored.
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i + 1 < fields.Count; i += 2) options[fields[i]] = fields[i + 1];
        var accepted = new List<(string, string)>();
        var blockSize = 512;
        var timeout = DefaultTimeout;
        if (options.TryGetValue("blksize", out var b) && int.TryParse(b, out var size) && size is >= 8 and <= 65464)
        {
            blockSize = Math.Min(size, MaxBlockSize);
            accepted.Add(("blksize", blockSize.ToString()));
        }
        if (options.TryGetValue("timeout", out var tv) && int.TryParse(tv, out var seconds) && seconds is >= 1 and <= 255)
        {
            timeout = TimeSpan.FromSeconds(seconds);
            accepted.Add(("timeout", seconds.ToString()));
        }
        var session = new Session(s, timeout, blockSize, ct);
        if (upload) await ReceiveAsync(session, transfer, full, options, accepted);
        else await SendAsync(session, transfer, full, options, accepted);
    }

    // ───────────────────────────── device reads ─────────────────────────────

    async Task SendAsync(Session t, ServerTransfer transfer, string full, Dictionary<string, string> options, List<(string, string)> accepted)
    {
        FileStream file;
        try
        {
            file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            await RefuseAsync(t.Socket, transfer, FileNotFound, "File not found", Lang.T("file not found"), t.Token);
            return;
        }
        catch (UnauthorizedAccessException)
        {
            await RefuseAsync(t.Socket, transfer, AccessViolation, "Access violation",
                Directory.Exists(full) ? Lang.T("this is a folder, not a file") : Lang.T("no access to the file"), t.Token);
            return;
        }
        catch (IOException ex)
        {
            await RefuseAsync(t.Socket, transfer, NotDefined, "Cannot read the file", ex.Message, t.Token);
            return;
        }

        await using (file)
        {
            transfer.Size = file.Length;
            if (options.ContainsKey("tsize")) accepted.Add(("tsize", file.Length.ToString()));
            report(transfer);
            var throttle = new ReportThrottle(report, transfer);
            try
            {
                if (accepted.Count > 0 && !await t.SendAndWaitAsync(OackPacket(accepted), (p, n) => IsAck(p, n, 0)))
                {
                    Fail(transfer, Lang.T("the device did not confirm the transfer options"));
                    return;
                }
                var data = new byte[4 + t.BlockSize];
                BinaryPrimitives.WriteUInt16BigEndian(data, (ushort)Op.Data);
                ushort block = 0;
                while (true)
                {
                    block++;
                    var n = await ReadBlockAsync(file, data.AsMemory(4, t.BlockSize), t.Token);
                    BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), block);
                    var expect = block;
                    if (!await t.SendAndWaitAsync(data.AsMemory(0, 4 + n), (p, len) => IsAck(p, len, expect)))
                    {
                        Fail(transfer, Lang.T("the device stopped answering"));
                        return;
                    }
                    transfer.Add(n);
                    throttle.Tick();
                    if (n < t.BlockSize) break; // a short (or empty) block is the last one
                }
                transfer.Finish();
                report(transfer);
            }
            catch (PeerError ex)
            {
                Fail(transfer, Lang.T("the device aborted the transfer: {0}", ex.Message));
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                Fail(transfer, Lang.T("the server was stopped"));
            }
            catch (IOException ex)
            {
                await SendErrorAsync(t.Socket, NotDefined, "Read error", CancellationToken.None);
                Fail(transfer, ex.Message);
            }
        }
    }

    static async Task<int> ReadBlockAsync(FileStream file, Memory<byte> into, CancellationToken ct)
    {
        var total = 0;
        while (total < into.Length)
        {
            var n = await file.ReadAsync(into[total..], ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    // ───────────────────────────── device writes ─────────────────────────────

    async Task ReceiveAsync(Session t, ServerTransfer transfer, string full, Dictionary<string, string> options, List<(string, string)> accepted)
    {
        if (!allowWrite())
        {
            await RefuseAsync(t.Socket, transfer, AccessViolation, "Writing is disabled on this server", Lang.T("writing to the server is turned off"), t.Token);
            return;
        }
        if (options.TryGetValue("tsize", out var ts) && long.TryParse(ts, out var announced) && announced >= 0)
        {
            transfer.Size = announced;
            accepted.Add(("tsize", ts));
        }
        IncomingFile incoming;
        try
        {
            incoming = new IncomingFile(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await RefuseAsync(t.Socket, transfer, AccessViolation, "Cannot create the file", ex.Message, t.Token);
            return;
        }

        using (incoming)
        {
            report(transfer);
            var throttle = new ReportThrottle(report, transfer);
            try
            {
                // Our last word, sent again whenever the device is silent: the OACK or ACK 0 first, then the last ACK.
                ReadOnlyMemory<byte> last = accepted.Count > 0 ? OackPacket(accepted) : AckPacket(0);
                ushort expected = 1;
                while (true)
                {
                    var want = expected;
                    // The block before is the device repeating itself because our ACK was lost: the loop answers it again.
                    if (!await t.SendAndWaitAsync(last, (p, n) => IsData(p, n, want) || IsData(p, n, (ushort)(want - 1)) && want != 1))
                    {
                        Fail(transfer, Lang.T("the device stopped answering"));
                        return;
                    }
                    if (BinaryPrimitives.ReadUInt16BigEndian(t.Packet.AsSpan(2)) != expected) continue;
                    var length = t.Length - 4;
                    if (length > t.BlockSize)
                    {
                        await SendErrorAsync(t.Socket, IllegalOperation, "Block larger than negotiated", t.Token);
                        Fail(transfer, Lang.T("the device sent a block larger than agreed"));
                        return;
                    }
                    await incoming.Stream.WriteAsync(t.Packet.AsMemory(4, length), t.Token);
                    transfer.Add(length);
                    if (length < t.BlockSize)
                    {
                        // The last block: the file takes its name before the final ACK, so a failure still reaches the device.
                        incoming.Commit();
                        var ack = AckPacket(expected);
                        await t.Socket.SendAsync(ack, SocketFlags.None, t.Token);
                        transfer.Finish();
                        report(transfer);
                        await t.DallyAsync(ack, expected);
                        return;
                    }
                    throttle.Tick();
                    last = AckPacket(expected);
                    expected++;
                }
            }
            catch (PeerError ex)
            {
                Fail(transfer, Lang.T("the device aborted the transfer: {0}", ex.Message));
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                Fail(transfer, Lang.T("the server was stopped"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var diskFull = IncomingFile.IsDiskFull(ex);
                await SendErrorAsync(t.Socket, diskFull ? DiskFull : AccessViolation, diskFull ? "Disk full" : "Cannot write the file", CancellationToken.None);
                Fail(transfer, diskFull ? Lang.T("the disk is full") : ex.Message);
            }
        }
    }

    // ───────────────────────────── packets ─────────────────────────────

    void Fail(ServerTransfer transfer, string error)
    {
        transfer.Finish(error);
        report(transfer);
    }

    /// <summary>Answers the request with an error and lists it as a failed transfer.</summary>
    async Task RefuseAsync(Socket s, ServerTransfer transfer, ushort code, string message, string error, CancellationToken ct)
    {
        await SendErrorAsync(s, code, message, ct);
        Fail(transfer, error);
    }

    static async Task SendErrorAsync(Socket s, ushort code, string message, CancellationToken ct)
    {
        var text = Encoding.ASCII.GetBytes(message);
        var packet = new byte[5 + text.Length];
        BinaryPrimitives.WriteUInt16BigEndian(packet, (ushort)Op.Error);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), code);
        text.CopyTo(packet, 4);
        try { await s.SendAsync(packet, SocketFlags.None, ct); }
        catch (Exception) { } // the device is gone or the server stopped: nobody to tell
    }

    static byte[] AckPacket(ushort block)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(p, (ushort)Op.Ack);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), block);
        return p;
    }

    static byte[] OackPacket(List<(string Name, string Value)> options)
    {
        using var ms = new MemoryStream();
        ms.Write([0, (byte)Op.Oack]);
        foreach (var (n, v) in options)
        {
            ms.Write(Encoding.ASCII.GetBytes(n));
            ms.WriteByte(0);
            ms.Write(Encoding.ASCII.GetBytes(v));
            ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    static bool IsAck(byte[] p, int n, ushort block) =>
        n >= 4 && BinaryPrimitives.ReadUInt16BigEndian(p) == (ushort)Op.Ack && BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)) == block;

    static bool IsData(byte[] p, int n, ushort block) =>
        n >= 4 && BinaryPrimitives.ReadUInt16BigEndian(p) == (ushort)Op.Data && BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)) == block;

    /// <summary>The zero-terminated strings of a request: file name, mode, then option names and values.</summary>
    static List<string> Strings(ReadOnlySpan<byte> data)
    {
        var list = new List<string>();
        while (data.Length > 0)
        {
            var end = data.IndexOf((byte)0);
            if (end < 0) break; // an unterminated tail is not a field
            list.Add(Encoding.UTF8.GetString(data[..end]));
            data = data[(end + 1)..];
        }
        return list;
    }

    sealed class PeerError(string message) : Exception(message);

    /// <summary>One transfer's socket: sends, then waits for the expected answer, repeating itself on silence.</summary>
    sealed class Session(Socket socket, TimeSpan timeout, int blockSize, CancellationToken ct)
    {
        public Socket Socket => socket;
        public int BlockSize => blockSize;
        public CancellationToken Token => ct;
        /// <summary>The last datagram received (<see cref="Length"/> bytes of it).</summary>
        public byte[] Packet { get; } = new byte[4 + 65464 + 64];
        public int Length { get; private set; }

        /// <summary>
        /// Sends <paramref name="packet"/> and waits for a datagram that <paramref name="expected"/> accepts; sends it
        /// again after each <c>timeout</c> of silence, <see cref="Retries"/> times. Anything else that arrives (a
        /// repeated ACK) is ignored rather than answered, which would double every block ("Sorcerer's Apprentice").
        /// An ERROR from the device ends the transfer (<see cref="PeerError"/>).
        /// </summary>
        public async Task<bool> SendAndWaitAsync(ReadOnlyMemory<byte> packet, Func<byte[], int, bool> expected)
        {
            for (var attempt = 0; attempt <= Retries; attempt++)
            {
                await socket.SendAsync(packet, SocketFlags.None, ct);
                if (await WaitAsync(expected, timeout)) return true;
            }
            return false;
        }

        /// <summary>After the last ACK of an upload: if the device repeats its last block (our ACK got lost), ACK it again.</summary>
        public async Task DallyAsync(byte[] ack, ushort block)
        {
            try
            {
                for (var i = 0; i < 2 && await WaitAsync((p, n) => IsData(p, n, block), timeout); i++)
                    await socket.SendAsync(ack, SocketFlags.None, ct);
            }
            catch (Exception) { } // the device has moved on
        }

        async Task<bool> WaitAsync(Func<byte[], int, bool> expected, TimeSpan wait)
        {
            var deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
            while (true)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0) return false;
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timer.CancelAfter(TimeSpan.FromMilliseconds(left));
                try
                {
                    Length = await socket.ReceiveAsync(Packet, SocketFlags.None, timer.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return false;
                }
                if (Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(Packet) == (ushort)Op.Error)
                    throw new PeerError(Length > 5 ? Encoding.ASCII.GetString(Packet, 4, Length - 4).TrimEnd('\0') : "error");
                if (expected(Packet, Length)) return true;
            }
        }
    }
}
