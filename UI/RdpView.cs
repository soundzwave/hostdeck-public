using System.Runtime.InteropServices;

namespace Hostdeck.UI;

/// <summary>Remote Desktop in the Microsoft RDP ActiveX control (mstscax.dll, the engine behind mstsc).</summary>
sealed class RdpView : UserControl, ITabContent
{
    // Disconnect reasons that mean "wrong or unusable credentials": ask again on the next attempt.
    static readonly int[] CredentialFailures = [2055, 2567, 2823, 3335, 3591];

    readonly AppData data;
    readonly Panel overlay = new() { Dock = DockStyle.Fill, BackColor = Theme.Back, Visible = false };
    readonly Label message = new() { AutoSize = false, TextAlign = ContentAlignment.BottomCenter, ForeColor = Theme.Text };
    readonly FlowLayoutPanel actions = new() { AutoSize = true, WrapContents = false };
    readonly System.Windows.Forms.Timer resizeTimer = new() { Interval = 600 };
    RdpClient? rdp;
    bool askCredentials;
    bool closing;
    bool loggedIn;
    int resizeAttempts;
    TaskCompletionSource? disconnected;
    /// <summary>The tunnel through the host's jump host, for as long as the connection (and its auto-reconnects) lasts.</summary>
    JumpLease? via;

    public Device Device { get; }
    Device? ITabContent.Device => Device;
    public string Title => Device.Title;
    public TabState State { get; private set; } = TabState.Starting;
    public event Action? Changed;

    public RdpView(Device device, AppData data)
    {
        Device = device;
        this.data = data;
        BackColor = Theme.Back;
        message.Font = new Font("Segoe UI", 10f);
        overlay.Controls.Add(actions);
        overlay.Controls.Add(message);
        overlay.Resize += (_, _) => LayoutOverlay();
        Controls.Add(overlay);
        resizeTimer.Tick += (_, _) => SyncDisplay();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Connect();
    }

    public async void Reconnect()
    {
        await DisconnectAsync();
        closing = false;
        Connect();
    }

    async void Connect()
    {
        if (closing) return;
        var login = await Credentials.ResolveAsync(Device, data, FindForm(), askCredentials);
        if (closing || IsDisposed) return;
        if (login == null)
        {
            ShowOverlay(Lang.T("Connection cancelled."));
            SetState(TabState.Closed);
            return;
        }
        var (user, password) = (login.User, login.Password);

        DisposeClient();
        DisposeTunnel();
        var port = Device.RdpPort > 0 ? Device.RdpPort : 3389;
        if (Jump.Of(Device, data) is { } jump)
        {
            // The tunnel lives as long as this connection, so the control's own auto-reconnect goes through it too.
            ShowOverlay(Lang.T("Connecting to {0} via {1}…", Device.Host, jump.Title));
            try
            {
                via = await Jump.ForwardAsync(Device, port, data, this, (text, _) => ShowOverlay(text));
            }
            catch (JumpException ex)
            {
                ShowOverlay(ex.Message);
                SetState(TabState.Closed);
                return;
            }
            if (closing || IsDisposed)
            {
                DisposeTunnel();
                return;
            }
        }
        loggedIn = false;
        resizeAttempts = 0;
        var client = new RdpClient { Dock = DockStyle.Fill };
        // Events are queued; ignore those from a control that a reconnect has already replaced.
        client.LoginComplete += () =>
        {
            if (rdp != client) return;
            loggedIn = true;
            askCredentials = false;
            SetState(TabState.Connected);
            resizeTimer.Start(); // apply this monitor's scale and the exact tab size
        };
        client.Disconnected += reason =>
        {
            if (rdp == client) OnDisconnected(reason);
        };
        Controls.Add(client);
        client.BringToFront();
        overlay.Visible = false;
        rdp = client;

        try
        {
            client.CreateControl();
            var ocx = client.Ocx;
            var size = DesktopSize();
            ocx.Server = via?.Host ?? Device.Host;
            ocx.UserName = user;
            ocx.ColorDepth = 32;
            ocx.DesktopWidth = size.Width;
            ocx.DesktopHeight = size.Height;
            ocx.ConnectingText = Lang.T("Connecting to {0}…", Device.Host);
            ocx.FullScreenTitle = Device.Title;
            var adv = ocx.AdvancedSettings9;
            adv.RDPPort = via?.Port ?? port;
            adv.EnableCredSspSupport = true;  // NLA
            adv.AuthenticationLevel = 2;      // warn about an untrusted server certificate, like mstsc
            adv.RedirectClipboard = true;
            adv.EnableAutoReconnect = true;
            adv.SmartSizing = false;
            if (password != null) client.SetPassword(password);
            SetState(TabState.Starting);
            ocx.Connect();
        }
        catch (Exception ex)
        {
            DisposeClient();
            ShowOverlay(Lang.T("Could not start RDP: {0}", ex.Message));
            SetState(TabState.Closed);
        }
    }

    Size DesktopSize()
    {
        // The control accepts 200–8192 pixels, and the session resize API wants an even width.
        var w = Math.Clamp(ClientSize.Width, 200, 8192) & ~1;
        var h = Math.Clamp(ClientSize.Height, 200, 8192);
        return new Size(w, h);
    }

    void OnDisconnected(int reason)
    {
        disconnected?.TrySetResult();
        resizeTimer.Stop();
        var wasLoggedIn = loggedIn;
        loggedIn = false;
        if (closing) return;

        string text;
        try
        {
            var ocx = rdp!.Ocx;
            text = (string)ocx.GetErrorDescription((uint)reason, (uint)ocx.ExtendedDisconnectReason);
        }
        catch
        {
            text = "";
        }
        if (reason is 1 or 2 or 3 && wasLoggedIn) text = Lang.T("Session ended.");
        if (string.IsNullOrWhiteSpace(text)) text = Lang.T("Connection closed (code {0}).", reason);
        if (Array.IndexOf(CredentialFailures, reason) >= 0) askCredentials = true;

        DisposeClient();
        ShowOverlay(text);
        SetState(TabState.Closed);
        if (!wasLoggedIn && via != null) ExplainTunnel(via);
    }

    /// <summary>Never logged in through a tunnel: if the jump host is to blame, say so instead of the RDP error.</summary>
    async void ExplainTunnel(JumpLease lease)
    {
        if (await Jump.DiagnoseAsync(lease) is { } refused && via == lease && rdp == null && !closing) ShowOverlay(refused);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (loggedIn)
        {
            resizeTimer.Stop();
            resizeTimer.Start();
        }
    }

    void SyncDisplay()
    {
        resizeTimer.Stop();
        if (rdp == null || !loggedIn || ClientSize.Width < 50) return;
        var size = DesktopSize();
        var scale = (uint)Math.Clamp(DeviceDpi * 100 / 96, 100, 500);
        try
        {
            rdp.Ocx.UpdateSessionDisplaySettings((uint)size.Width, (uint)size.Height, (uint)size.Width, (uint)size.Height, 0u, scale, 100u);
            resizeAttempts = 0;
        }
        catch
        {
            // Right after logon the call can still fail; old servers never support it — scale the picture instead.
            if (++resizeAttempts < 4)
                resizeTimer.Start();
            else
                try { rdp.Ocx.AdvancedSettings9.SmartSizing = true; } catch { }
        }
    }

    /// <summary>Full screen on the current monitor; the control's own connection bar brings it back.</summary>
    public void FullScreen()
    {
        if (rdp == null || !loggedIn) return;
        try { rdp.Ocx.FullScreen = true; } catch { }
    }

    async Task DisconnectAsync()
    {
        closing = true;
        resizeTimer.Stop();
        var client = rdp;
        if (client == null) return;
        try
        {
            if ((int)client.Ocx.Connected != 0)
            {
                disconnected = new TaskCompletionSource();
                client.Ocx.Disconnect();
                await Task.WhenAny(disconnected.Task, Task.Delay(3000));
            }
        }
        catch { }
        DisposeClient();
    }

    void DisposeClient()
    {
        var client = rdp;
        rdp = null;
        if (client == null) return;
        Controls.Remove(client);
        try { client.Dispose(); } catch { }
    }

    void DisposeTunnel()
    {
        via?.Dispose();
        via = null;
    }

    public void Activate() => rdp?.Focus();

    public async Task CloseAsync()
    {
        await DisconnectAsync();
        DisposeTunnel();
        SetState(TabState.Closed);
    }

    void SetState(TabState state)
    {
        if (State == state) return;
        State = state;
        Changed?.Invoke();
    }

    void ShowOverlay(string text)
    {
        message.Text = text;
        actions.Controls.Clear();
        var b = new Button
        {
            Text = askCredentials ? Lang.T("Enter password and connect") : Lang.T("Connect again"),
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Theme.Text,
            BackColor = Theme.Hover,
            Padding = new Padding(10, 3, 10, 3),
        };
        b.FlatAppearance.BorderColor = Theme.Border;
        b.Click += (_, _) => Reconnect();
        actions.Controls.Add(b);
        overlay.Visible = true;
        overlay.BringToFront();
        LayoutOverlay();
    }

    void LayoutOverlay()
    {
        var w = overlay.ClientSize.Width;
        var h = overlay.ClientSize.Height;
        message.SetBounds(LogicalToDeviceUnits(20), 0, w - LogicalToDeviceUnits(40), h / 2 - LogicalToDeviceUnits(8));
        actions.Location = new Point((w - actions.Width) / 2, h / 2 + LogicalToDeviceUnits(8));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            resizeTimer.Dispose();
            DisposeClient();
            DisposeTunnel();
        }
        base.Dispose(disposing);
    }
}

/// <summary>AxHost for MsRdpClient9NotSafeForScripting (Windows 8.1+), events via a connection point.</summary>
sealed class RdpClient : AxHost
{
    readonly RdpEvents sink;
    ConnectionPointCookie? cookie;

    public RdpClient() : base("8b918b82-7985-4c24-89df-c33ad2bbfbcd")
    {
        sink = new RdpEvents(this);
    }

    /// <summary>IMsRdpClient9 through IDispatch.</summary>
    public dynamic Ocx => GetOcx() ?? throw new InvalidOperationException("RDP control is not created");

    public event Action? LoginComplete;
    public event Action<int>? Disconnected;

    // COM calls these from inside the control; handlers run afterwards so they may dispose the control.
    internal void OnLoginComplete() => Later(() => LoginComplete?.Invoke());
    internal void OnDisconnected(int reason) => Later(() => Disconnected?.Invoke(reason));

    void Later(Action action)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
    }

    protected override void CreateSink()
    {
        try { cookie = new ConnectionPointCookie(GetOcx()!, sink, typeof(IMsTscAxEvents)); }
        catch { cookie = null; }
    }

    protected override void DetachSink()
    {
        try { cookie?.Disconnect(); } catch { }
        cookie = null;
    }

    public void SetPassword(string password) => ((IMsTscNonScriptable)GetOcx()!).ClearTextPassword = password;
}

[ComImport, Guid("336d5562-efa8-482e-8cb3-c5c0fc7a7db6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEvents
{
    [DispId(1)] void OnConnecting();
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
}

/// <summary>Not scriptable, so not reachable through IDispatch: vtable slot 3 is put_ClearTextPassword.</summary>
[ComImport, Guid("c1e6743a-41c1-4a74-832a-0dd06c1c7a0e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMsTscNonScriptable
{
    string ClearTextPassword { [param: MarshalAs(UnmanagedType.BStr)] set; }
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class RdpEvents : IMsTscAxEvents
{
    readonly RdpClient owner;

    internal RdpEvents(RdpClient owner) => this.owner = owner;

    public void OnConnecting() { }
    public void OnConnected() { }
    public void OnLoginComplete() => owner.OnLoginComplete();
    public void OnDisconnected(int discReason) => owner.OnDisconnected(discReason);
}
