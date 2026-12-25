using Renci.SshNet;
using Renci.SshNet.Common;

namespace Hostdeck.UI;

/// <summary>A local port that leads through a jump host to a device's port. Dispose it with the tab.</summary>
sealed class JumpLease : IDisposable
{
    readonly Action release;
    bool disposed;

    public JumpLease(Device via, int port, string refusedHint, Action release)
    {
        Via = via;
        Port = port;
        RefusedHint = refusedHint;
        this.release = release;
    }

    public string Host => "127.0.0.1";
    public int Port { get; }
    /// <summary>The jump host the port goes through.</summary>
    public Device Via { get; }
    /// <summary>What to tell the user when the jump host does not forward (refused, or the address is unreachable from it).</summary>
    public string RefusedHint { get; }
    /// <summary>The jump host's own reason, when SSH.NET reports one (set from its thread; often it just closes the socket).</summary>
    public volatile string? Error;
    public bool Disposed => disposed;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        release();
    }
}

/// <summary>Could not reach a device through its jump host; the message is for the user.</summary>
sealed class JumpException(string message) : Exception(message);

/// <summary>
/// Jump hosts (ssh -J / ssh -L): a host with <see cref="Device.JumpHostId"/> is reached through an SSH connection
/// to that other host, which forwards a local port (127.0.0.1:random) to the host's address and port. SSH, SFTP,
/// Telnet, WinBox, RDP, VNC and the web view then simply connect to the local port. One connection per jump host
/// is shared by every tab that goes through it and is closed with the last of them; a jump host may have its own
/// jump host. Everything here runs on the UI thread.
/// </summary>
static class Jump
{
    const int MaxChain = 5;

    // The full route is the cache key. Pending connections keep the route they started with.
    sealed record Hop(Device Device, Hop? Via);

    sealed class Connection(SshClient client, JumpLease? via)
    {
        public SshClient Client { get; } = client;
        /// <summary>The tunnel this connection itself goes through (a chain).</summary>
        public JumpLease? Via { get; } = via;
        public int Users;
    }

    static readonly Dictionary<Hop, Task<Connection>> connections = new();

    /// <summary>The host's jump host, or null when it is reached directly (or the jump host was deleted).</summary>
    public static Device? Of(Device device, AppData data) =>
        device.JumpHostId is { Length: > 0 } id && id != device.Id ? data.Devices.Find(d => d.Id == id) : null;

    /// <summary>
    /// Opens a local port to <paramref name="target"/>'s <paramref name="port"/> through its jump host, connecting
    /// to the jump host first if no tab uses it yet. <paramref name="info"/> gets progress lines (text, level).
    /// </summary>
    public static async Task<JumpLease> ForwardAsync(Device target, int port, AppData data, Control ui, Action<string, string> info)
    {
        var chain = new List<Device>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { target.Id };
        for (var device = Of(target, data); device != null; device = Of(device, data))
        {
            if (chain.Count == MaxChain || !seen.Add(device.Id))
                throw new JumpException(Lang.T("The jump host chain is longer than {0} or loops back on itself — check “Connect via”.", MaxChain));
            chain.Add(device);
        }
        Hop? route = null;
        for (var i = chain.Count - 1; i >= 0; i--) route = new Hop(chain[i], route);
        if (route == null) throw new InvalidOperationException("The host has no jump host.");
        return await ForwardAsync(target, port, route, data, ui, info);
    }

    static async Task<JumpLease> ForwardAsync(Device target, int port, Hop route, AppData data, Control ui, Action<string, string> info)
    {
        var jump = route.Device;
        var connection = await ConnectAsync(route, data, ui, info);
        connection.Users++;
        ForwardedPortLocal forward;
        try
        {
            forward = new ForwardedPortLocal("127.0.0.1", 0, target.Host, (uint)port);
            connection.Client.AddForwardedPort(forward);
            forward.Start();
        }
        catch (Exception ex)
        {
            Release(route, connection);
            throw new JumpException(Lang.T("Could not open a local port for {0}: {1}", target.Title, ex.Message));
        }
        JumpLease? lease = null;
        forward.Exception += (_, e) =>
        {
            if (lease != null) lease.Error = Refused(jump, target, port, e.Exception);
        };
        lease = new JumpLease(jump, (int)forward.BoundPort, Refused(jump, target, port, null), () =>
        {
            var stopped = Task.Run(() =>
            {
                try
                {
                    forward.Stop();
                    connection.Client.RemoveForwardedPort(forward);
                }
                catch { }
            });
            Release(route, connection, stopped);
        });
        return lease;
    }

    static string Refused(Device jump, Device target, int port, Exception? ex) =>
        (ex != null
            ? Lang.T("{0} did not forward the connection to {1}:{2} ({3}).", jump.Title, target.Host, port, ex.Message)
            : Lang.T("{0} did not forward the connection to {1}:{2}.", jump.Title, target.Host, port)) + " " +
        Lang.T("If it is a MikroTik, turn forwarding on with /ip ssh set forwarding-enabled=local; the address may also be unreachable from the jump host itself.");

    /// <summary>The shared connection for this route: an open one, one being opened, or a new one.</summary>
    static async Task<Connection> ConnectAsync(Hop route, AppData data, Control ui, Action<string, string> info)
    {
        if (connections.TryGetValue(route, out var existing))
        {
            try
            {
                var c = await existing;
                if (c.Client.IsConnected) return c;
            }
            catch { }
            // Failed or dropped: forget it; tabs still holding a dead one release it on their own.
            if (connections.TryGetValue(route, out var current) && current == existing) connections.Remove(route);
            if (connections.TryGetValue(route, out var other)) return await other; // another tab started a new one meanwhile
        }
        var task = OpenAsync(route, data, ui, info);
        connections[route] = task;
        try
        {
            return await task;
        }
        catch
        {
            if (connections.TryGetValue(route, out var current) && current == task) connections.Remove(route);
            throw;
        }
    }

    static async Task<Connection> OpenAsync(Hop route, AppData data, Control ui, Action<string, string> info)
    {
        var jump = route.Device;
        info(Lang.T("Connecting to jump host {0}…", jump.Title), "info");
        var login = await Credentials.ResolveAsync(jump, data, ui.FindForm(), ask: false)
                    ?? throw new JumpException(Lang.T("Connection to jump host {0} cancelled.", jump.Title));
        var via = route.Via != null ? await ForwardAsync(jump, SshLogin.Port(jump), route.Via, data, ui, info) : null;
        var client = new ChannelWindow.Ssh(SshLogin.ConnectionInfo(jump, login, via)) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        client.HostKeyReceived += (_, a) => a.CanTrust = ui.Invoke(() => SshLogin.VerifyHostKey(jump, a, data, ui.FindForm(), info));
        try
        {
            await Task.Run(client.Connect);
            return new Connection(client, via);
        }
        catch (Exception ex)
        {
            client.Dispose();
            via?.Dispose();
            throw new JumpException(ex is SshAuthenticationException
                ? Lang.T("Jump host {0}: authentication failed — check its login and password.", jump.Title)
                : Lang.T("Jump host {0} is unreachable: {1}", jump.Title, ex.Message));
        }
    }

    /// <summary>One tab less on <paramref name="connection"/>; the last one closes it (after its port stopped).</summary>
    static void Release(Hop route, Connection connection, Task? stopped = null)
    {
        if (--connection.Users > 0) return;
        if (connections.TryGetValue(route, out var current) && current.IsCompletedSuccessfully && current.Result == connection)
            connections.Remove(route);
        var via = connection.Via;
        _ = Task.Run(async () =>
        {
            if (stopped != null) await stopped;
            try { connection.Client.Dispose(); } catch { }
        }).ContinueWith(_ => via?.Dispose(), TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// A connection through <paramref name="lease"/> failed: is the tunnel to blame? SSH.NET does not always report a
    /// refused channel (it just closes the local socket), so a probe connection tells: closed at once without a byte
    /// means the jump host would not or could not forward; data, or a connection left open for us to speak first
    /// (WinBox, HTTP, RDP), means the tunnel works and the failure is elsewhere. Call it before disposing the lease.
    /// </summary>
    public static async Task<string?> DiagnoseAsync(JumpLease? lease)
    {
        if (lease == null || lease.Disposed) return null;
        if (lease.Error != null) return lease.Error;
        try
        {
            using var probe = new System.Net.Sockets.TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            await probe.ConnectAsync(lease.Host, lease.Port, timeout.Token);
            if (await probe.GetStream().ReadAsync(new byte[1], timeout.Token) > 0) return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch { }
        return lease.Error ?? lease.RefusedHint;
    }
}
