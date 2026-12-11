using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Hostdeck.Terminal;

namespace Hostdeck.UI;

/// <summary>
/// Telnet session in a terminal tab. Logging in happens inside the session; a saved login and password
/// are typed in when the device asks for them (once each, and not after the user starts typing).
/// </summary>
sealed partial class TelnetView : TerminalView
{
    readonly Device device;
    TcpClient? client;
    TelnetStream? telnet;
    /// <summary>The tunnel through the host's jump host while connected; the last one explains a session that ends at once.</summary>
    JumpLease? via, lastVia;
    /// <summary>The device sent something in this session (a Telnet server always talks first).</summary>
    volatile bool received;
    Task writes = Task.CompletedTask;
    // Saved login for the prompts; cleared once used or when the user types.
    string? autoUser, autoPassword;
    readonly StringBuilder line = new();

    public override Device? Device => device;
    public Device Host => device;
    public override string Title => device.Title;

    public TelnetView(Device device, AppData data) : base(data) => this.device = device;

    protected override void Start() => _ = ConnectAsync();

    async Task ConnectAsync()
    {
        await StopAsync();
        var session = BeginSession();
        SetState(TabState.Starting);

        var login = await Credentials.ResolveAsync(device, Data, FindForm(), ask: false, prompt: false);
        if (!IsCurrent(session)) return;
        var port = device.TelnetPort > 0 ? device.TelnetPort : 23;
        var jump = Jump.Of(device, Data);
        Info(jump != null
            ? Lang.T("Connecting to {0}:{1} (Telnet) via {2}…", device.Host, port, jump.Title)
            : Lang.T("Connecting to {0}:{1} (Telnet)…", device.Host, port));

        var c = new TcpClient();
        JumpLease? lease = null;
        try
        {
            // Through a jump host the local port accepts at once; a refusal shows up when the session ends (EndedMessage).
            if (jump != null) lease = await Jump.ForwardAsync(device, port, Data, this, Info);
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                await c.ConnectAsync(lease?.Host ?? device.Host, lease?.Port ?? port, timeout.Token);
            if (!IsCurrent(session))
            {
                c.Dispose();
                lease?.Dispose();
                return;
            }
            via = lastVia = lease;
            received = false;
            c.NoDelay = true;
            c.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            var t = new TelnetStream(c.GetStream(), Cols, Rows);
            lock (line)
            {
                autoUser = login?.User is { Length: > 0 } u ? u : null;
                autoPassword = login?.Password;
                line.Clear();
            }
            t.Received += (buffer, offset, count) => WatchForPrompts(buffer, offset, count, session);
            client = c;
            telnet = t;
            SetState(TabState.Connected);
            StartReader(t, session, "telnet " + device.Host);
        }
        catch (Exception ex)
        {
            c.Dispose();
            lease?.Dispose();
            if (!IsCurrent(session)) return;
            Info(ex is JumpException ? ex.Message
                : Lang.T("Connection failed: {0}", ex is OperationCanceledException ? Lang.T("no response within 15 seconds") : ex.Message), "error");
            Info(Lang.T("Press Enter to retry."));
            SetState(TabState.Closed);
        }
    }

    [GeneratedRegex(@"(login|user\s?name|user)\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UserPrompt();
    [GeneratedRegex(@"pass(word|code)?\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordPrompt();
    [GeneratedRegex(@"\[[0-9;?]*[A-Za-z]")]
    private static partial Regex EscapeTail();

    /// <summary>Reader thread: keeps the current output line and answers login prompts with the saved login.</summary>
    void WatchForPrompts(byte[] buffer, int offset, int count, int session)
    {
        received = true;
        string? send = null;
        var echo = false;
        lock (line)
        {
            if (autoUser == null && autoPassword == null) return;
            for (var i = offset; i < offset + count; i++)
            {
                var b = buffer[i];
                if (b is (byte)'\n' or (byte)'\r') line.Clear();
                else if (b is >= 32 and < 127) line.Append((char)b);
            }
            if (line.Length > 200) line.Remove(0, line.Length - 200);
            var text = EscapeTail().Replace(line.ToString(), "");
            if (autoPassword != null && PasswordPrompt().IsMatch(text))
            {
                send = autoPassword;
                autoUser = autoPassword = null; // the login is complete or failed; never retype it
            }
            else if (autoUser != null && UserPrompt().IsMatch(text))
            {
                send = autoUser;
                echo = true;
                autoUser = null;
            }
            if (send != null) line.Clear();
        }
        if (send == null) return;
        UiAsync(() =>
        {
            if (!IsCurrent(session)) return;
            var bytes = Encoding.UTF8.GetBytes(send + "\r");
            Send(bytes);
            if (echo) LocalEcho(bytes);
        });
    }

    protected override void Write(byte[] bytes)
    {
        lock (line) autoUser = autoPassword = null;
        Send(bytes);
        LocalEcho(bytes);
    }

    void Send(byte[] bytes)
    {
        var t = telnet;
        if (t == null) return;
        writes = writes.ContinueWith(_ =>
        {
            try { t.Write(bytes); } catch { }
        }, TaskScheduler.Default);
    }

    /// <summary>NVT default: when the server does not echo, typed text is shown by the client.</summary>
    void LocalEcho(byte[] bytes)
    {
        if (telnet is not { RemoteEcho: false } || bytes.Length == 0 || bytes[0] == 0x1b) return; // keys like arrows
        var shown = new List<byte>(bytes.Length + 4);
        foreach (var b in bytes)
        {
            if (b == '\r') shown.AddRange("\r\n"u8);
            else if (b == 0x7f) shown.AddRange("\b \b"u8);
            else if (b >= 32 || b == '\t') shown.Add(b);
        }
        Display(shown.ToArray());
    }

    protected override void ResizeTerminal(uint cols, uint rows)
    {
        var t = telnet;
        if (t != null)
            _ = Task.Run(() =>
            {
                try { t.Resize(cols, rows); } catch { }
            });
    }

    // Through a tunnel the local port always accepts; a session that ends before the device said anything means the
    // jump host did not forward it.
    protected override string EndedMessage =>
        lastVia != null && !received ? (lastVia.Error ?? lastVia.RefusedHint) + " " + Lang.T("Press Enter to retry.") : base.EndedMessage;

    protected override async Task StopAsync()
    {
        EndSessions();
        var c = client;
        var t = telnet;
        var v = via;
        client = null;
        telnet = null;
        via = null;
        if (c != null || t != null)
            await Task.Run(() =>
            {
                try { t?.Dispose(); } catch { }
                try { c?.Dispose(); } catch { }
            });
        v?.Dispose();
    }
}
