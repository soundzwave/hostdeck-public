using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Hostdeck.UI;

/// <summary>
/// VNC: noVNC renders in WebView2, this class owns the TCP connection. noVNC gets a WebSocket-like
/// channel whose bytes travel through WebView2 messages, so no local proxy or listening port is needed.
/// </summary>
sealed class VncView : UserControl, ITabContent
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Back };
    readonly AppData data;
    readonly object inputLock = new();
    readonly MemoryStream pending = new();
    bool flushQueued;
    bool pageReady;
    bool askPassword;
    bool scale = true;
    int generation;
    TcpClient? tcp;
    /// <summary>The tunnel through the host's jump host, while connected through one.</summary>
    JumpLease? via;
    /// <summary>The server sent something on this connection (it always talks first).</summary>
    volatile bool received;
    Task writes = Task.CompletedTask;

    public Device Device { get; }
    Device? ITabContent.Device => Device;
    public string Title => Device.Title;
    public TabState State { get; private set; } = TabState.Starting;
    public event Action? Changed;

    public VncView(Device device, AppData data)
    {
        Device = device;
        this.data = data;
        BackColor = Theme.Back;
        Controls.Add(web);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await WebPage.InitAsync(web, this, "vnc.html", OnWebMessage, () =>
        {
            pageReady = false;
            Hangup();
        });
    }

    void Post(object message) => WebPage.Post(web, message);

    void Status(string text, bool retry = false) => Post(new { t = "status", text, retry });

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        string Str(string name) => m.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

        switch (Str("t"))
        {
            case "loaded":
                pageReady = true;
                Connect();
                break;
            case "tx":
                Send(Convert.FromBase64String(Str("b")));
                break;
            case "hangup":
                Hangup();
                break;
            case "connected":
                askPassword = false;
                SetState(TabState.Connected);
                Status("");
                break;
            case "disconnected":
                // A VNC server talks first: a tunnel that never connected is checked before it is closed.
                var refused = !received && via != null ? via.Error ?? via.RefusedHint : null;
                Hangup();
                if (State != TabState.Closed)
                {
                    Status(refused != null ? refused + " " + Lang.T("Click or press Enter to retry.") : Lang.T("Connection closed. Click or press Enter to reconnect."), retry: true);
                    SetState(TabState.Closed);
                }
                break;
            case "credentials":
                SendCredentials();
                break;
            case "securityfailure":
                askPassword = true;
                Hangup();
                Status(Lang.T("Authentication failed: {0}. Click or press Enter to re-enter the password.", Str("reason")), retry: true);
                SetState(TabState.Closed);
                break;
            case "clipboard":
                WebPage.Copy(Str("d"));
                break;
            case "reconnect":
                Connect();
                break;
        }
    }

    async void SendCredentials()
    {
        var gen = generation;
        var password = await Credentials.VncPasswordAsync(Device, data, FindForm(), askPassword);
        if (gen != generation || IsDisposed) return;
        if (password == null)
        {
            Hangup();
            Status(Lang.T("Connection cancelled. Click or press Enter to try again."), retry: true);
            SetState(TabState.Closed);
            return;
        }
        // VeNCrypt Plain and Apple ARD also want a user name.
        var user = Device.User.Length > 0 ? Device.User : data.FindCredential(Device.CredentialId)?.User ?? "";
        Post(new { t = "credentials", username = user, password });
    }

    async void Connect()
    {
        if (!pageReady) return;
        Hangup();
        var gen = ++generation;
        var port = Device.VncPort > 0 ? Device.VncPort : 5900;
        var jump = Jump.Of(Device, data);
        SetState(TabState.Starting);
        Status(jump != null
            ? Lang.T("Connecting to {0}:{1} via {2}…", Device.Host, port, jump.Title)
            : Lang.T("Connecting to {0}:{1}…", Device.Host, port));
        Post(new { t = "start", scale });

        var client = new TcpClient { NoDelay = true };
        JumpLease? lease = null;
        try
        {
            if (jump != null) lease = await Jump.ForwardAsync(Device, port, data, this, (text, _) => Status(text));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(lease?.Host ?? Device.Host, lease?.Port ?? port, timeout.Token);
        }
        catch (Exception ex)
        {
            client.Dispose();
            lease?.Dispose();
            if (gen != generation || IsDisposed) return;
            Post(new { t = "closed" });
            var reason = ex is OperationCanceledException ? Lang.T("no response") : ex.Message;
            Status(ex is JumpException ? ex.Message + " " + Lang.T("Click or press Enter to retry.")
                : Lang.T("Could not connect to {0}:{1}: {2}. Click or press Enter to retry.", Device.Host, port, reason), retry: true);
            SetState(TabState.Closed);
            return;
        }
        if (gen != generation || IsDisposed)
        {
            client.Dispose();
            lease?.Dispose();
            return;
        }
        tcp = client;
        via = lease;
        received = false;
        Post(new { t = "open" });
        StartReader(client, gen);
    }

    void StartReader(TcpClient client, int gen)
    {
        var stream = client.GetStream();
        var thread = new Thread(() =>
        {
            var buffer = new byte[64 * 1024];
            try
            {
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    received = true;
                    bool schedule;
                    lock (inputLock)
                    {
                        pending.Write(buffer, 0, n);
                        schedule = !flushQueued;
                        flushQueued = true;
                    }
                    if (schedule) UiAsync(() => Flush(gen));
                }
            }
            catch { }
            UiAsync(() =>
            {
                if (gen != generation) return;
                Flush(gen);
                Post(new { t = "closed" });
            });
        })
        { IsBackground = true, Name = "vnc " + Device.Host };
        thread.Start();
    }

    void UiAsync(Action action)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
        }
        catch (InvalidOperationException) { }
    }

    void Flush(int gen)
    {
        byte[] chunk;
        lock (inputLock)
        {
            chunk = pending.ToArray();
            pending.SetLength(0);
            flushQueued = false;
        }
        if (gen == generation && chunk.Length > 0) Post(new { t = "rx", b = Convert.ToBase64String(chunk) });
    }

    void Send(byte[] bytes)
    {
        var client = tcp;
        if (client == null) return;
        writes = writes.ContinueWith(_ =>
        {
            try { client.GetStream().Write(bytes); } catch { }
        }, TaskScheduler.Default);
    }

    void Hangup()
    {
        generation++;
        var client = tcp;
        var v = via;
        tcp = null;
        via = null;
        lock (inputLock)
        {
            pending.SetLength(0);
            flushQueued = false;
        }
        try { client?.Dispose(); } catch { }
        v?.Dispose();
    }

    public void Reconnect() => Connect();

    public void SendCtrlAltDel() => Post(new { t = "cad" });

    public bool FitsWindow => scale;

    /// <summary>Scale the remote screen to the tab (on) or show it 1:1 with scrolling (off).</summary>
    public void FitToWindow(bool on)
    {
        scale = on;
        Post(new { t = "scale", on });
    }

    void SetState(TabState state)
    {
        if (State == state) return;
        State = state;
        Changed?.Invoke();
    }

    public void Activate()
    {
        web.Focus();
        // Local clipboard goes to the server when the tab gets focus, the server's comes back on change.
        var clip = WebPage.ClipboardText();
        Post(new { t = "focus", clip });
    }

    public Task CloseAsync()
    {
        Hangup();
        SetState(TabState.Closed);
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Hangup();
            web.Dispose();
        }
        base.Dispose(disposing);
    }
}
