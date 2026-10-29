namespace Hostdeck.Terminal;

/// <summary>
/// Client side of Telnet (RFC 854) over a TCP stream: Read returns only data, with option negotiation
/// answered and removed; Write escapes IAC and sends Enter as Telnet newline (CR LF). Supports ECHO, SGA,
/// BINARY, terminal type (RFC 1091) and window size (NAWS, RFC 1073); other options are refused.
/// Negotiation follows the RFC 1143 rules, so a request is never answered twice.
/// </summary>
sealed class TelnetStream : Stream
{
    const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251, SB = 250, SE = 240;
    const byte BINARY = 0, ECHO = 1, SGA = 3, TTYPE = 24, NAWS = 31;
    const byte IS = 0, SEND = 1;

    enum Opt { No, Yes, Asked }
    enum State { Data, Iac, Option, Sub, SubIac }

    readonly Stream inner;
    readonly object sendLock = new();
    readonly byte[] raw = new byte[16 * 1024];
    int rawPos, rawLen;
    // Our side (we WILL) and the server's side (it WILL) of each option.
    readonly Opt[] local = new Opt[256], remote = new Opt[256];
    State state;
    byte verb;
    readonly List<byte> sub = [];
    bool lastCr;
    ushort cols, rows;

    public string TerminalType { get; init; } = "XTERM-256COLOR";
    /// <summary>The server echoes input; without that the client shows typed text itself (NVT default).</summary>
    public bool RemoteEcho => remote[ECHO] == Opt.Yes;
    /// <summary>Data read, after negotiation is stripped (reader thread).</summary>
    public event Action<byte[], int, int>? Received;

    public TelnetStream(Stream inner, uint cols, uint rows)
    {
        this.inner = inner;
        this.cols = (ushort)Math.Min(cols, ushort.MaxValue);
        this.rows = (ushort)Math.Min(rows, ushort.MaxValue);
        // Offered up front like PuTTY; a server that never negotiates stays in plain NVT mode.
        foreach (var o in new[] { NAWS, TTYPE, SGA }) local[o] = Opt.Asked;
        foreach (var o in new[] { SGA, ECHO }) remote[o] = Opt.Asked;
        Send([IAC, WILL, NAWS, IAC, WILL, TTYPE, IAC, WILL, SGA, IAC, DO, SGA, IAC, DO, ECHO]);
    }

    static bool CanEnableLocal(byte o) => o is BINARY or SGA or TTYPE or NAWS;
    static bool CanEnableRemote(byte o) => o is BINARY or ECHO or SGA;

    public void Resize(uint newCols, uint newRows)
    {
        cols = (ushort)Math.Min(newCols, ushort.MaxValue);
        rows = (ushort)Math.Min(newRows, ushort.MaxValue);
        if (local[NAWS] == Opt.Yes) SendWindowSize();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        while (true)
        {
            if (rawPos == rawLen)
            {
                rawLen = inner.Read(raw, 0, raw.Length);
                rawPos = 0;
                if (rawLen <= 0) return 0;
            }
            var n = 0;
            while (rawPos < rawLen && n < count)
            {
                var b = raw[rawPos++];
                switch (state)
                {
                    case State.Data:
                        if (b == IAC) state = State.Iac;
                        else if (lastCr && b == 0) lastCr = false; // CR NUL is a bare CR
                        else
                        {
                            lastCr = b == '\r';
                            buffer[offset + n++] = b;
                        }
                        break;
                    case State.Iac:
                        state = State.Data;
                        if (b == IAC)
                        {
                            lastCr = false;
                            buffer[offset + n++] = IAC;
                        }
                        else if (b is WILL or WONT or DO or DONT)
                        {
                            verb = b;
                            state = State.Option;
                        }
                        else if (b == SB)
                        {
                            sub.Clear();
                            state = State.Sub;
                        }
                        break; // NOP, GA, AYT…: nothing to show
                    case State.Option:
                        Negotiate(verb, b);
                        state = State.Data;
                        break;
                    case State.Sub:
                        if (b == IAC) state = State.SubIac;
                        else sub.Add(b);
                        break;
                    case State.SubIac:
                        if (b == IAC)
                        {
                            sub.Add(IAC);
                            state = State.Sub;
                        }
                        else
                        {
                            Subnegotiation();
                            state = State.Data;
                        }
                        break;
                }
            }
            if (n > 0)
            {
                Received?.Invoke(buffer, offset, n);
                return n;
            }
        }
    }

    void Negotiate(byte command, byte o)
    {
        switch (command)
        {
            case DO:
                if (local[o] == Opt.Yes) return;
                if (local[o] == Opt.Asked || CanEnableLocal(o))
                {
                    if (local[o] == Opt.No) Send([IAC, WILL, o]);
                    local[o] = Opt.Yes;
                    if (o == NAWS) SendWindowSize();
                }
                else Send([IAC, WONT, o]);
                break;
            case DONT:
                if (local[o] == Opt.Yes) Send([IAC, WONT, o]);
                local[o] = Opt.No;
                break;
            case WILL:
                if (remote[o] == Opt.Yes) return;
                if (remote[o] == Opt.Asked || CanEnableRemote(o))
                {
                    if (remote[o] == Opt.No) Send([IAC, DO, o]);
                    remote[o] = Opt.Yes;
                }
                else Send([IAC, DONT, o]);
                break;
            case WONT:
                if (remote[o] == Opt.Yes) Send([IAC, DONT, o]);
                remote[o] = Opt.No;
                break;
        }
    }

    void Subnegotiation()
    {
        if (sub.Count >= 2 && sub[0] == TTYPE && sub[1] == SEND)
        {
            var reply = new List<byte> { IAC, SB, TTYPE, IS };
            reply.AddRange(System.Text.Encoding.ASCII.GetBytes(TerminalType));
            reply.AddRange([IAC, SE]);
            Send(reply.ToArray());
        }
    }

    void SendWindowSize()
    {
        var message = new List<byte> { IAC, SB, NAWS };
        foreach (var b in new[] { (byte)(cols >> 8), (byte)cols, (byte)(rows >> 8), (byte)rows })
        {
            message.Add(b);
            if (b == IAC) message.Add(IAC);
        }
        message.AddRange([IAC, SE]);
        Send(message.ToArray());
    }

    void Send(byte[] bytes)
    {
        lock (sendLock)
        {
            inner.Write(bytes);
            inner.Flush();
        }
    }

    /// <summary>Typed or pasted bytes: IAC doubled, a CR without LF sent as Telnet newline.</summary>
    public override void Write(byte[] buffer, int offset, int count)
    {
        var output = new List<byte>(count + 8);
        for (var i = offset; i < offset + count; i++)
        {
            var b = buffer[i];
            output.Add(b);
            if (b == IAC) output.Add(IAC);
            else if (b == '\r' && (i + 1 == offset + count || buffer[i + 1] != '\n')) output.Add((byte)'\n');
        }
        Send(output.ToArray());
    }

    public override void Flush() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
