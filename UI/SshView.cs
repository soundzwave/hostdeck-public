using Hostdeck.Terminal;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Hostdeck.UI;

/// <summary>SSH session (SSH.NET) in a terminal tab.</summary>
sealed class SshView : TerminalView
{
    readonly Device device;
    readonly MonitorBar bar = new() { Dock = DockStyle.Bottom, Visible = false };
    SshClient? client;
    ShellStream? shell;
    /// <summary>The tunnel through the host's jump host, while connected through one.</summary>
    JumpLease? via;
    Task writes = Task.CompletedTask;
    bool askCredentials;
    int monitorSession;

    public override Device? Device => device;
    public Device Host => device;
    public override string Title => device.Title;

    public SshView(Device device, AppData data) : base(data)
    {
        this.device = device;
        Controls.Add(bar);
    }

    protected override void Start() => _ = ConnectAsync();

    async Task ConnectAsync()
    {
        await StopAsync();
        var session = BeginSession();
        SetState(TabState.Starting);

        var login = await Credentials.ResolveAsync(device, Data, FindForm(), askCredentials);
        if (!IsCurrent(session)) return;
        if (login == null)
        {
            Info(Lang.T("Connection cancelled. Press Enter to try again."));
            SetState(TabState.Closed);
            return;
        }
        var jump = Jump.Of(device, Data);
        Info(jump != null
            ? Lang.T("Connecting to {0}@{1}:{2} via {3}…", login.User, device.Host, SshLogin.Port(device), jump.Title)
            : Lang.T("Connecting to {0}@{1}:{2}…", login.User, device.Host, SshLogin.Port(device)));

        SshClient? c = null;
        JumpLease? lease = null;
        var endpoint = DevicePlatformObservation.For(device, "");
        try
        {
            if (jump != null) lease = await Jump.ForwardAsync(device, SshLogin.Port(device), Data, this, Info);
            c = new ChannelWindow.Ssh(SshLogin.ConnectionInfo(device, login, lease)) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
            c.HostKeyReceived += (_, a) => a.CanTrust = Invoke(() => SshLogin.VerifyHostKey(device, a, Data, FindForm(), Info));
            var connected = c;
            c.ErrorOccurred += (_, e) => ConnectionLost(session, connected, e.Exception);

            await Task.Run(c.Connect);
            var sh = await Task.Run(() => c.CreateShellStream("xterm-256color", Cols, Rows, 0, 0, 1 << 16));
            if (!IsCurrent(session))
            {
                sh.Dispose();
                c.Dispose();
                lease?.Dispose();
                return;
            }
            client = c;
            shell = sh;
            via = lease;
            askCredentials = false;
            SetState(TabState.Connected);
            if (FindForm() is MainForm main) main.ObservePlatform(device, endpoint, DevicePlatforms.Infer(c.ConnectionInfo.ServerVersion));
            StartReader(sh, session, "ssh " + device.Host);
            _ = MonitorAsync(session, c, login, endpoint);
        }
        catch (Exception ex)
        {
            c?.Dispose();
            var refused = await Jump.DiagnoseAsync(lease);
            lease?.Dispose();
            if (!IsCurrent(session)) return;
            if (ex is JumpException || refused != null)
            {
                Info(refused ?? ex.Message, "error");
                Info(Lang.T("Press Enter to retry."));
            }
            else if (ex is SshAuthenticationException)
            {
                askCredentials = true;
                Info(Lang.T("Authentication failed: {0}", ex.Message), "error");
                Info(Lang.T("Press Enter to re-enter the login and password."));
            }
            else
            {
                Info(Lang.T("Connection failed: {0}", ex.Message), "error");
                Info(Lang.T("Press Enter to retry."));
            }
            SetState(TabState.Closed);
        }
    }

    /// <summary>
    /// The connection broke without the shell closing: a reset, a link that stopped answering (found by the
    /// keep-alive once TCP gives up), the jump host gone. SSH.NET reports it only here — the shell stream would
    /// wait for data forever and the tab would look connected.
    /// </summary>
    async void ConnectionLost(int session, SshClient c, Exception error)
    {
        await Task.Delay(500); // a server that drops the connection after "exit" closes the shell first
        UiAsync(() =>
        {
            if (!IsCurrent(session) || client != c) return;
            _ = StopAsync();
            Info(Lang.T("Connection to the host lost: {0}", error.Message), "error");
            Info(Lang.T("Press Enter to reconnect."));
            SetState(TabState.Closed);
        });
    }

    protected override void Write(byte[] bytes)
    {
        var sh = shell;
        if (sh == null) return;
        writes = writes.ContinueWith(_ =>
        {
            try
            {
                sh.Write(bytes, 0, bytes.Length);
                sh.Flush();
            }
            catch { }
        }, TaskScheduler.Default);
    }

    protected override void ResizeTerminal(uint cols, uint rows)
    {
        var sh = shell;
        if (sh != null)
            _ = Task.Run(() =>
            {
                try { sh.ChangeWindowSize(cols, rows, 0, 0); } catch { }
            });
    }

    // ── resource monitor: the bottom line ──

    static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads the host's CPU, memory, disk and uptime while the tab is visible, with a command on an exec channel
    /// of the same connection. A server that allows one channel per connection gets a second, silent connection
    /// with the same login — only a saved MikroTik host, never one whose system is a guess.
    /// </summary>
    async Task MonitorAsync(int session, SshClient main, Login login, DevicePlatformObservation endpoint)
    {
        if (device.Kind is DeviceKind.Cisco or DeviceKind.Aruba or DeviceKind.Windows) return;
        monitorSession = session;
        bar.Visible = false;
        // MikroTik is also the default kind of a host typed into the search, so a wrong guess falls back to detection.
        var monitor = new HostMonitor { System = device.Kind == DeviceKind.MikroTik ? HostSystem.RouterOs : HostSystem.Unknown };
        var mayReconnect = device.Kind == DeviceKind.MikroTik && Data.Devices.Contains(device);
        var detected = false;
        var exec = main;
        SshClient? own = null;
        try
        {
            while (IsCurrent(session))
            {
                if (!Data.Settings.HostMonitor || !Visible || FindForm() is not { WindowState: not FormWindowState.Minimized })
                {
                    if (!Data.Settings.HostMonitor) bar.Visible = false;
                    await Task.Delay(1000);
                    continue;
                }
                var detecting = monitor.System == HostSystem.Unknown;
                string output;
                try
                {
                    output = await RunAsync(exec, detecting ? HostMonitor.DetectCommand : monitor.Command);
                }
                catch (SshOperationTimeoutException)
                {
                    await Task.Delay(MonitorInterval);
                    continue;
                }
                catch (Exception) when (mayReconnect && own == null && !detecting && IsCurrent(session) && main.IsConnected)
                {
                    own = await ConnectQuietlyAsync(login);
                    if (own == null)
                    {
                        if (IsCurrent(session)) bar.SetMessage(Lang.T("Resource monitor unavailable: the server did not open a second SSH channel"));
                        return;
                    }
                    exec = own;
                    continue;
                }
                catch (Exception)
                {
                    return; // the connection is gone (the tab reports it) or a host that refuses exec channels
                }
                if (!IsCurrent(session)) return;

                if (detecting)
                {
                    monitor.System = HostMonitor.Detect(output);
                    detected = true;
                    if (monitor.System == HostSystem.Unknown) return; // neither RouterOS nor Linux: no line
                    continue;
                }
                if (monitor.Parse(output, Environment.TickCount64) is not { } stats)
                {
                    if (detected) return;
                    monitor.System = HostSystem.Unknown;
                    continue;
                }
                bar.SetStats(stats);
                if (FindForm() is MainForm form)
                    form.ObservePlatform(device, endpoint, DevicePlatforms.Find(monitor.System == HostSystem.RouterOs ? "mikrotik" : "linux"));
                await Task.Delay(monitor.WantsSecondReading ? TimeSpan.FromSeconds(1.5) : MonitorInterval);
            }
        }
        finally
        {
            if (own != null) _ = Task.Run(own.Dispose);
            if (!IsDisposed && monitorSession == session && !IsCurrent(session)) bar.Visible = false;
        }
    }

    static Task<string> RunAsync(SshClient client, string command) => Task.Run(() =>
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(10);
        var output = cmd.Execute();
        return output + cmd.Error;
    });

    /// <summary>A second connection for the monitor: the remembered host key only, no prompts.</summary>
    async Task<SshClient?> ConnectQuietlyAsync(Login login)
    {
        var c = new ChannelWindow.Ssh(SshLogin.ConnectionInfo(device, login, via)) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        c.HostKeyReceived += (_, a) => a.CanTrust = SshLogin.IsKnownHostKey(device, a, Data);
        try
        {
            await Task.Run(c.Connect);
            return c;
        }
        catch
        {
            c.Dispose();
            return null;
        }
    }

    protected override void OnSettingsChanged()
    {
        if (!Data.Settings.HostMonitor) bar.Visible = false;
    }

    protected override async Task StopAsync()
    {
        EndSessions();
        var c = client;
        var sh = shell;
        var v = via;
        client = null;
        shell = null;
        via = null;
        if (c != null || sh != null)
            await Task.Run(() =>
            {
                try { sh?.Dispose(); } catch { }
                try { c?.Dispose(); } catch { }
            });
        v?.Dispose(); // after the session: the tunnel's last user also closes the jump connection
    }
}
