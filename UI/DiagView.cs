using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Hostdeck.UI;

/// <summary>
/// Is the host reachable from here: a continuous ping with a latency chart, a traceroute that keeps measuring
/// every hop (like mtr / WinMTR) and a check of the host's TCP ports. Everything goes from this computer
/// directly: a jump host is not used (ICMP does not travel through an SSH tunnel). The page is web/diag.*.
/// </summary>
sealed class DiagView : UserControl, ITabContent
{
    const int Interval = 1000;    // ms between pings and between traceroute rounds
    const int Timeout = 1000;     // ms to wait for an echo reply
    const int MaxHops = 30;
    const int PortTimeout = 3000;
    const int History = 300;      // ping samples kept for the page (it shows the last 120)
    static readonly byte[] Payload = new byte[32]; // what Windows ping sends

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Back };
    readonly AppData data;
    CancellationTokenSource? pinging, tracing;
    IPAddress? address;
    DateTime resolvedAt;
    string? resolveError, postedHost;

    readonly PingStats stats = new();
    readonly List<object> samples = [];
    readonly List<Hop> hops = [];
    IPAddress? traceTarget;
    /// <summary>The hop at which the trace ended: the host answered (or a router said it is unreachable).</summary>
    int? reachedAt;
    readonly Dictionary<IPAddress, string?> names = [];
    readonly List<int> extraPorts = [];
    object? portList;
    int portRound;

    public Device Device { get; }
    Device? ITabContent.Device => Device;
    public string Title => Lang.T("Ping") + " · " + Device.Title;
    public TabState State { get; private set; } = TabState.Starting;
    public event Action? Changed;
    /// <summary>App shortcuts pressed in the page (nextTab, closeTab…).</summary>
    public event Action<string>? CommandRequested;

    public DiagView(Device device, AppData data)
    {
        Device = device;
        this.data = data;
        BackColor = Theme.Back;
        Controls.Add(web);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await WebPage.InitAsync(web, this, "diag.html", OnWebMessage, () => { });
    }

    void Post(object message)
    {
        if (!IsDisposed) WebPage.Post(web, message);
    }

    void SetState(TabState state)
    {
        if (State == state) return;
        State = state;
        Changed?.Invoke();
    }

    async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var m = JsonNode.Parse(e.WebMessageAsJson);
        string Str(string name) => m?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

        switch (Str("t"))
        {
            case "loaded":
                postedHost = null;
                PostHost();
                Post(new { t = "history", samples, stats = stats.Dto() });
                PostTrace();
                if (portList != null) Post(portList);
                if (pinging == null && stats.Sent == 0) StartPing();
                else PostRunning();
                break;
            case "mode":
                if (Str("mode") == "trace" && tracing == null && hops.Count == 0) StartTrace();
                if (Str("mode") == "ports" && portRound == 0) await CheckPortsAsync();
                break;
            case "toggle":
                if (Str("what") == "trace")
                {
                    if (tracing != null) StopTrace();
                    else StartTrace();
                }
                else if (pinging != null) StopPing();
                else StartPing();
                break;
            case "reset":
                if (Str("what") == "trace")
                {
                    hops.Clear();
                    reachedAt = null;
                    PostTrace();
                }
                else
                {
                    stats.Reset();
                    samples.Clear();
                    Post(new { t = "history", samples, stats = stats.Dto() });
                }
                break;
            case "addPort":
                if (int.TryParse(Str("port"), out var port) && port is > 0 and <= 65535 && !extraPorts.Contains(port)) extraPorts.Add(port);
                await CheckPortsAsync();
                break;
            case "checkPorts":
                await CheckPortsAsync();
                break;
            case "copy":
                WebPage.Copy(Str("text"));
                break;
            case "cmd":
                CommandRequested?.Invoke(Str("c"));
                break;
        }
    }

    // ───────────────────────────── address ─────────────────────────────

    /// <summary>The host's address: an IP as it is, a name looked up again once a minute.</summary>
    async Task<IPAddress?> ResolveAsync()
    {
        var host = Device.Host.Trim();
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip)) address = ip;
        else if (address == null || DateTime.Now - resolvedAt > TimeSpan.FromMinutes(1))
        {
            resolvedAt = DateTime.Now;
            try
            {
                var all = await Dns.GetHostAddressesAsync(host);
                address = all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? all.FirstOrDefault();
                resolveError = address == null ? Lang.T("Name {0} not found.", host) : null;
            }
            catch (SocketException ex)
            {
                address = null;
                resolveError = Lang.T("Name {0} not found: {1}", host, ex.Message);
            }
        }
        PostHost();
        return address;
    }

    void PostHost()
    {
        var key = $"{address}|{resolveError}";
        if (key == postedHost) return;
        postedHost = key;
        Post(new { t = "host", title = Device.Title, host = Device.Host, address = address?.ToString(), error = resolveError, jump = Jump.Of(Device, data)?.Title });
    }

    static async Task Delay(long ms, CancellationToken ct)
    {
        try
        {
            if (ms > 0) await Task.Delay((int)ms, ct);
        }
        catch (OperationCanceledException) { }
    }

    void PostRunning() => Post(new { t = "running", ping = pinging != null, trace = tracing != null });

    // ───────────────────────────── ping ─────────────────────────────

    sealed class PingStats
    {
        public int Sent, Received;
        long min = long.MaxValue, max, sum;
        long? last, previous;
        double jitter;
        int jitterCount;

        public void Add(long? ms)
        {
            Sent++;
            last = ms;
            if (ms is not { } v) return;
            Received++;
            min = Math.Min(min, v);
            max = Math.Max(max, v);
            sum += v;
            // Jitter as ping tools show it: the mean difference between neighbouring replies.
            if (previous is { } p)
            {
                jitter += Math.Abs(v - p);
                jitterCount++;
            }
            previous = v;
        }

        public void Reset()
        {
            Sent = Received = jitterCount = 0;
            min = long.MaxValue;
            max = sum = 0;
            last = previous = null;
            jitter = 0;
        }

        public object Dto() => new
        {
            sent = Sent, received = Received,
            loss = Sent == 0 ? 0 : Math.Round(100.0 * (Sent - Received) / Sent, 1),
            min = Received == 0 ? null : (long?)min,
            avg = Received == 0 ? null : (double?)Math.Round((double)sum / Received, 1),
            max = Received == 0 ? null : (long?)max,
            last,
            jitter = jitterCount == 0 ? null : (double?)Math.Round(jitter / jitterCount, 1),
        };
    }

    void StartPing()
    {
        pinging = new CancellationTokenSource();
        _ = PingLoopAsync(pinging.Token);
        PostRunning();
    }

    void StopPing()
    {
        pinging?.Cancel();
        pinging = null;
        PostRunning();
    }

    async Task PingLoopAsync(CancellationToken ct)
    {
        using var ping = new Ping();
        while (!ct.IsCancellationRequested)
        {
            var clock = Stopwatch.StartNew();
            var target = await ResolveAsync();
            long? ms = null;
            int? ttl = null;
            var problem = target == null ? resolveError : null;
            if (target != null)
                try
                {
                    var reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(Timeout), Payload, new PingOptions(128, true), ct);
                    if (reply.Status == IPStatus.Success)
                    {
                        ms = reply.RoundtripTime;
                        ttl = reply.Options?.Ttl;
                    }
                    else problem = Describe(reply.Status, reply.Address);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (PingException ex)
                {
                    problem = (ex.InnerException ?? ex).Message;
                }
            if (ct.IsCancellationRequested || IsDisposed) return;
            stats.Add(ms);
            var sample = new { time = DateTime.Now.ToString("HH:mm:ss"), ms, ttl, problem, from = target?.ToString() };
            samples.Add(sample);
            if (samples.Count > History) samples.RemoveAt(0);
            SetState(ms != null ? TabState.Connected : TabState.Closed);
            Post(new { t = "ping", sample, stats = stats.Dto() });
            await Delay(Interval - clock.ElapsedMilliseconds, ct);
        }
    }

    static string Describe(IPStatus status, IPAddress? from)
    {
        var who = from == null || from.Equals(IPAddress.Any) ? "" : " (" + from + ")";
        return status switch
        {
            IPStatus.TimedOut => Lang.T("no response"),
            IPStatus.DestinationHostUnreachable => Lang.T("host unreachable") + who,
            IPStatus.DestinationNetworkUnreachable => Lang.T("network unreachable") + who,
            IPStatus.DestinationUnreachable or IPStatus.DestinationProtocolUnreachable or IPStatus.DestinationPortUnreachable =>
                Lang.T("unreachable") + who,
            IPStatus.TtlExpired or IPStatus.TimeExceeded => Lang.T("TTL expired in transit") + who,
            IPStatus.PacketTooBig => Lang.T("packet too big"),
            _ => status.ToString(),
        };
    }

    // ───────────────────────────── traceroute ─────────────────────────────

    sealed class Hop
    {
        public IPAddress? Address;
        public string? Name;
        public string? Note;
        public int Sent, Received;
        public long? Last;
        public long Best = long.MaxValue, Worst, Sum;
    }

    void StartTrace()
    {
        tracing = new CancellationTokenSource();
        _ = TraceLoopAsync(tracing.Token);
        PostRunning();
        PostTrace();
    }

    void StopTrace()
    {
        tracing?.Cancel();
        tracing = null;
        PostRunning();
        PostTrace();
    }

    /// <summary>
    /// Every round sends one echo request per TTL 1…N at once and counts, per TTL, who answered and how fast — so
    /// losses and delays show at the hop where they start. N shrinks to the host's hop once it answers.
    /// </summary>
    async Task TraceLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var clock = Stopwatch.StartNew();
            var target = await ResolveAsync();
            if (target != null && !target.Equals(traceTarget))
            {
                traceTarget = target;
                hops.Clear();
                reachedAt = null;
            }
            if (target != null)
            {
                var count = reachedAt ?? MaxHops;
                var replies = await Task.WhenAll(Enumerable.Range(1, count).Select(ttl => ProbeAsync(target, ttl, ct)));
                if (ct.IsCancellationRequested || IsDisposed) return;
                while (hops.Count < count) hops.Add(new Hop());
                for (var i = 0; i < count; i++)
                {
                    var (status, from, ms) = replies[i];
                    var hop = hops[i];
                    hop.Sent++;
                    if (from == null) continue;
                    hop.Received++;
                    hop.Last = ms;
                    hop.Best = Math.Min(hop.Best, ms);
                    hop.Worst = Math.Max(hop.Worst, ms);
                    hop.Sum += ms;
                    if (!from.Equals(hop.Address))
                    {
                        hop.Address = from;
                        hop.Name = null;
                        LookUpName(hop, from);
                    }
                    if (status == IPStatus.Success) hop.Note = null;
                    else if (status is not (IPStatus.TtlExpired or IPStatus.TimeExceeded)) hop.Note = Describe(status, null);
                    if (status is not (IPStatus.TtlExpired or IPStatus.TimeExceeded)) reachedAt = Math.Min(reachedAt ?? int.MaxValue, i + 1);
                }
                if (reachedAt is { } end && hops.Count > end) hops.RemoveRange(end, hops.Count - end);
            }
            PostTrace();
            await Delay(Interval - clock.ElapsedMilliseconds, ct);
        }
    }

    static async Task<(IPStatus Status, IPAddress? From, long Ms)> ProbeAsync(IPAddress target, int ttl, CancellationToken ct)
    {
        using var ping = new Ping();
        var clock = Stopwatch.StartNew();
        try
        {
            var reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(Timeout), Payload, new PingOptions(ttl, true), ct);
            // Windows gives no round-trip time with "TTL expired": the clock stands in for it.
            var ms = reply.Status == IPStatus.Success ? reply.RoundtripTime : clock.ElapsedMilliseconds;
            var answered = reply.Status != IPStatus.TimedOut && reply.Address != null && !reply.Address.Equals(IPAddress.Any);
            return (reply.Status, answered ? reply.Address : null, ms);
        }
        catch (Exception ex) when (ex is PingException or OperationCanceledException)
        {
            return (IPStatus.Unknown, null, 0);
        }
    }

    /// <summary>The hop's DNS name (PTR), looked up once per address; without one the address is enough.</summary>
    async void LookUpName(Hop hop, IPAddress from)
    {
        if (!names.ContainsKey(from))
        {
            names[from] = null;
            try
            {
                var lookup = Dns.GetHostEntryAsync(from);
                if (await Task.WhenAny(lookup, Task.Delay(3000)) == lookup && lookup.Result.HostName is { Length: > 0 } name && name != from.ToString())
                    names[from] = name;
            }
            catch (Exception) { }
        }
        if (from.Equals(hop.Address)) hop.Name = names[from];
    }

    void PostTrace()
    {
        // Past the last hop that ever answered there is one row of silence, not thirty.
        var shown = reachedAt != null ? hops.Count : Math.Min(hops.Count, hops.FindLastIndex(h => h.Received > 0) + 2);
        Post(new
        {
            t = "trace",
            running = tracing != null,
            reached = reachedAt != null,
            error = address == null ? resolveError : null,
            hops = hops.Take(shown).Select((h, i) => new
            {
                ttl = i + 1, address = h.Address?.ToString(), name = h.Name, note = h.Note, sent = h.Sent,
                loss = h.Sent == 0 ? 0 : Math.Round(100.0 * (h.Sent - h.Received) / h.Sent, 1),
                last = h.Received == 0 ? null : h.Last,
                avg = h.Received == 0 ? null : (double?)Math.Round((double)h.Sum / h.Received, 1),
                best = h.Received == 0 ? null : (long?)h.Best,
                worst = h.Received == 0 ? null : (long?)h.Worst,
            }),
        });
    }

    // ───────────────────────────── ports ─────────────────────────────

    /// <summary>The host's own ports for each way to connect, plain HTTP, and ports added on the page.</summary>
    List<(int Port, string Name)> Ports()
    {
        var d = Device;
        List<(int, string)> list =
        [
            (d.SshPort, "SSH"), (d.WinBoxPort, "WinBox"), (d.WebPort, d.WebPort is 80 or 8080 or 8000 or 8008 ? "HTTP" : "HTTPS"),
            (80, "HTTP"), (d.RdpPort, "RDP"), (d.VncPort, "VNC"), (d.TelnetPort, "Telnet"),
        ];
        list.AddRange(extraPorts.Select(p => (p, "")));
        return list.DistinctBy(x => x.Item1).ToList();
    }

    async Task CheckPortsAsync()
    {
        var round = ++portRound;
        var ports = Ports();
        var results = ports.ToDictionary(p => p.Port, _ => (State: "checking", Ms: (long?)null, Error: (string?)null));
        void Show()
        {
            portList = new
            {
                t = "ports",
                list = ports.Select(p => new { port = p.Port, name = p.Name, state = results[p.Port].State, ms = results[p.Port].Ms, error = results[p.Port].Error }),
            };
            Post(portList);
        }
        Show();
        var target = await ResolveAsync();
        if (round != portRound) return;
        if (target == null)
        {
            foreach (var p in ports) results[p.Port] = ("error", null, resolveError);
            Show();
            return;
        }
        await Task.WhenAll(ports.Select(async p =>
        {
            var result = await CheckPortAsync(target, p.Port);
            if (round != portRound || IsDisposed) return;
            results[p.Port] = result;
            Show();
        }));
    }

    /// <summary>open — the connection was accepted; closed — refused (RST); filtered — no answer within the timeout.</summary>
    static async Task<(string State, long? Ms, string? Error)> CheckPortAsync(IPAddress target, int port)
    {
        using var client = new TcpClient(target.AddressFamily);
        using var timeout = new CancellationTokenSource(PortTimeout);
        var clock = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(target, port, timeout.Token);
            return ("open", clock.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException)
        {
            return ("filtered", null, null);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return ("closed", null, null); // no time: Windows retries a refused connection for about 2 s
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
        {
            return ("filtered", null, null);
        }
        catch (SocketException ex)
        {
            return ("error", null, ex.Message);
        }
    }

    // ───────────────────────────── tab ─────────────────────────────

    public void Activate()
    {
        web.Focus();
        Post(new { t = "focus" });
    }

    public Task CloseAsync()
    {
        StopAll();
        SetState(TabState.Closed);
        return Task.CompletedTask;
    }

    void StopAll()
    {
        pinging?.Cancel();
        tracing?.Cancel();
        pinging = tracing = null;
        portRound++;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopAll();
            web.Dispose();
        }
        base.Dispose(disposing);
    }
}
