using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Hostdeck.Servers;

namespace Hostdeck.UI;

/// <summary>
/// TFTP and HTTP servers for a folder on this computer: devices take firmware and configs from it (copy tftp: flash:,
/// /tool fetch) and put backups into it. They answer anyone who can reach this computer and ask for no password, so
/// they run only after the user switches them on, and only while this tab is open. The page is web/servers.*.
/// </summary>
sealed class ServersView : UserControl, ITabContent
{
    const int KeptTransfers = 200;

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Back };
    readonly AppData data;
    readonly TftpServer tftp;
    readonly HttpFileServer http;
    readonly List<ServerTransfer> transfers = [];
    readonly System.Windows.Forms.Timer filesDelay = new() { Interval = 300 };
    FileSystemWatcher? watcher;
    string? tftpError, httpError;
    Firewall.Status? firewall;
    bool firewallBusy;

    public string Title => "TFTP / HTTP";
    public Device? Device => null;
    public TabState State { get; private set; } = TabState.Closed;
    public event Action? Changed;
    /// <summary>App shortcuts pressed in the page (nextTab, closeTab…).</summary>
    public event Action<string>? CommandRequested;

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Hostdeck", "Server");

    public string Folder => string.IsNullOrWhiteSpace(data.Settings.ServerFolder) ? DefaultFolder : data.Settings.ServerFolder;

    public ServersView(AppData data)
    {
        this.data = data;
        BackColor = Theme.Back;
        Controls.Add(web);
        tftp = new TftpServer(() => Folder, () => this.data.Settings.ServerUploads, OnTransfer);
        http = new HttpFileServer(() => Folder, () => this.data.Settings.ServerUploads, OnTransfer);
        filesDelay.Tick += (_, _) =>
        {
            filesDelay.Stop();
            PostFiles();
        };
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await WebPage.InitAsync(web, this, "servers.html", OnWebMessage, () => { });
    }

    void Post(object message)
    {
        if (!IsDisposed) WebPage.Post(web, message);
    }

    async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var m = JsonNode.Parse(e.WebMessageAsJson);
        string Str(string name) => m?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        bool Bool(string name) => m?[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        switch (Str("t"))
        {
            case "loaded":
                PostState();
                Watch();
                PostFiles();
                Post(new { t = "transfers", list = transfers.Select(Dto) });
                await CheckFirewallAsync();
                break;
            case "toggle":
                if (Bool("on")) Start(Str("what"));
                else Stop(Str("what"));
                PostState();
                await CheckFirewallAsync();
                break;
            case "port":
                SetPort(Str("what"), Str("port"));
                await CheckFirewallAsync();
                break;
            case "uploads":
                data.Settings.ServerUploads = Bool("on");
                Save();
                PostState();
                break;
            case "chooseFolder":
                ChooseFolder();
                break;
            case "openFolder":
                OpenFolder();
                break;
            case "reveal":
                Reveal(Str("name"));
                break;
            case "firewallFix":
                await FixFirewallAsync();
                break;
            case "firewallCheck":
                await CheckFirewallAsync();
                break;
            case "clear":
                transfers.RemoveAll(x => x.Finished != null);
                Post(new { t = "transfers", list = transfers.Select(Dto) });
                break;
            case "copy":
                WebPage.Copy(Str("text"));
                break;
            case "cmd":
                CommandRequested?.Invoke(Str("c"));
                break;
        }
    }

    static void Save()
    {
        try { Store.Save(); } catch { }
    }

    // ───────────────────────────── servers ─────────────────────────────

    void Start(string what)
    {
        try
        {
            Directory.CreateDirectory(Folder);
        }
        catch (Exception ex)
        {
            SetError(what, Lang.T("Could not create the folder {0}: {1}", Folder, ex.Message));
            return;
        }
        var port = what == "tftp" ? data.Settings.TftpPort : data.Settings.HttpPort;
        try
        {
            var address = IPAddress.TryParse(data.Settings.ServerAddress, out var a) ? a : null;
            if (what == "tftp") tftp.Start(port, address);
            else http.Start(port, address);
            SetError(what, null);
        }
        catch (SocketException ex)
        {
            SetError(what, ex.SocketErrorCode switch
            {
                SocketError.AddressAlreadyInUse => Lang.T("Port {0} is in use by another program (another TFTP or web server, MobaXterm, IIS).", port),
                SocketError.AccessDenied => Lang.T("Windows refused to open port {0}: another program holds it or a policy closes it.", port),
                _ => Lang.T("Could not open port {0}: {1}", port, ex.Message),
            });
        }
        Watch();
        UpdateState();
    }

    void Stop(string what)
    {
        if (what == "tftp") tftp.Stop();
        else http.Stop();
        SetError(what, null);
        UpdateState();
    }

    void SetError(string what, string? error)
    {
        if (what == "tftp") tftpError = error;
        else httpError = error;
    }

    void SetPort(string what, string text)
    {
        if (!int.TryParse(text, out var port) || port is < 1 or > 65535)
        {
            Post(new { t = "toast", text = Lang.T("A port is a number from 1 to 65535."), kind = "error" });
            PostState();
            return;
        }
        var running = what == "tftp" ? tftp.Running : http.Running;
        if (what == "tftp") data.Settings.TftpPort = port;
        else data.Settings.HttpPort = port;
        Save();
        if (running)
        {
            Stop(what);
            Start(what); // on the new port
        }
        PostState();
    }

    void UpdateState()
    {
        var state = tftp.Running || http.Running ? TabState.Connected : TabState.Closed;
        if (state == State) return;
        State = state;
        Changed?.Invoke();
    }

    void PostState()
    {
        var s = data.Settings;
        Post(new
        {
            t = "state",
            folder = Folder,
            uploads = s.ServerUploads,
            tftp = new { on = tftp.Running, port = tftp.Running ? tftp.Port : s.TftpPort, error = tftpError },
            http = new { on = http.Running, port = http.Running ? http.Port : s.HttpPort, error = httpError },
            addresses = IPAddress.TryParse(s.ServerAddress, out var only)
                ? [new { ip = only.ToString(), name = "ServerAddress", primary = true }]
                : Addresses(),
        });
    }

    // ───────────────────────────── folder ─────────────────────────────

    void ChooseFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = Lang.T("Folder served by the TFTP and HTTP servers"),
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(Folder) ? Folder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        data.Settings.ServerFolder = string.Equals(dlg.SelectedPath, DefaultFolder, StringComparison.OrdinalIgnoreCase) ? "" : dlg.SelectedPath;
        Save();
        Watch();
        PostState();
        PostFiles();
    }

    public void OpenFolder()
    {
        try { Directory.CreateDirectory(Folder); } catch { }
        MainForm.OpenPath(Folder);
    }

    void Reveal(string name)
    {
        var full = ServerFiles.Resolve(Folder, name, out _);
        if (full == null || !File.Exists(full) && !Directory.Exists(full)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
    }

    /// <summary>Follows the folder so the file list stays current (files copied in by hand, uploads from devices).</summary>
    void Watch()
    {
        if (watcher?.Path is { } watched && string.Equals(watched, Folder, StringComparison.OrdinalIgnoreCase)) return;
        watcher?.Dispose();
        watcher = null;
        if (!Directory.Exists(Folder)) return;
        try
        {
            watcher = new FileSystemWatcher(Folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                SynchronizingObject = this,
            };
            FileSystemEventHandler changed = (_, _) => filesDelay.Start();
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Changed += changed;
            watcher.Renamed += (_, _) => filesDelay.Start();
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception) { } // a network folder that refuses to be watched: the list updates after transfers
    }

    void PostFiles()
    {
        var list = new List<object>();
        string? error = null;
        try
        {
            if (Directory.Exists(Folder))
            {
                var dir = new DirectoryInfo(Folder);
                foreach (var d in dir.EnumerateDirectories().Where(Listed).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Take(200))
                    list.Add(new { name = d.Name, dir = true, size = (long?)null, mtime = d.LastWriteTime.ToString("yyyy-MM-dd HH:mm") });
                foreach (var f in dir.EnumerateFiles().Where(f => Listed(f) && !ServerFiles.IsPart(f.Name))
                             .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Take(500))
                    list.Add(new { name = f.Name, dir = false, size = (long?)f.Length, mtime = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") });
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        Post(new { t = "files", list, error, exists = Directory.Exists(Folder) });
    }

    static bool Listed(FileSystemInfo f) => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;

    // ───────────────────────────── transfers ─────────────────────────────

    /// <summary>From the servers' threads: start, progress (a few times a second) and end of a transfer.</summary>
    void OnTransfer(ServerTransfer transfer)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                if (!transfers.Contains(transfer))
                {
                    transfers.Add(transfer);
                    if (transfers.Count > KeptTransfers) transfers.RemoveAt(0);
                }
                Post(new { t = "transfer", item = Dto(transfer) });
                if (transfer.Upload && transfer.Finished != null) filesDelay.Start(); // a new file in the folder
            });
        }
        catch (InvalidOperationException) { } // the tab is closing
    }

    static object Dto(ServerTransfer x)
    {
        var end = x.Finished ?? DateTime.Now;
        var seconds = (end - x.Started).TotalSeconds;
        return new
        {
            id = x.Id,
            protocol = x.Protocol,
            client = x.Client.Address.ToString(),
            path = x.Path,
            upload = x.Upload,
            size = x.Size,
            bytes = x.Bytes,
            time = x.Started.ToString("HH:mm:ss"),
            done = x.Finished != null,
            error = x.Error,
            speed = seconds > 0.3 ? (long?)(x.Bytes / seconds) : null,
        };
    }

    // ───────────────────────────── addresses, firewall ─────────────────────────────

    /// <summary>This computer's IPv4 addresses, the ones on an interface with a default gateway first.</summary>
    static List<object> Addresses()
    {
        var list = new List<(string Ip, string Name, bool Gateway)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var a in props.UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address) &&
                        !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        list.Add((a.Address.ToString(), nic.Name, gateway));
            }
        }
        catch (NetworkInformationException) { }
        return list.OrderByDescending(a => a.Gateway).Select(a => (object)new { ip = a.Ip, name = a.Name, primary = a.Gateway }).ToList();
    }

    void OnAddressChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(PostState); } catch (InvalidOperationException) { }
    }

    static string Exe => Environment.ProcessPath ?? Application.ExecutablePath;

    async Task CheckFirewallAsync()
    {
        if (firewallBusy) return;
        firewallBusy = true;
        try
        {
            var s = data.Settings;
            var tftpPort = tftp.Running ? tftp.Port : s.TftpPort;
            var httpPort = http.Running ? http.Port : s.HttpPort;
            firewall = await Task.Run(() => Firewall.Check(Exe, tftpPort, httpPort));
            PostFirewall();
        }
        finally
        {
            firewallBusy = false;
        }
    }

    void PostFirewall()
    {
        if (firewall is not { } f) return;
        Post(new { t = "firewall", guarded = f.Guarded, policy = f.Policy, blocked = f.Blocked, udp = f.Udp, tcp = f.Tcp, thirdParty = f.ThirdParty, error = f.Error });
    }

    async Task FixFirewallAsync()
    {
        try
        {
            if (!await Firewall.AllowAsync(Exe, firewall?.PublicNetwork == true))
            {
                Post(new { t = "toast", text = Lang.T("The rule was not added: Windows did not get an administrator's approval.") });
                return;
            }
            Post(new { t = "toast", text = Lang.T("The firewall rule for Hostdeck was added."), kind = "ok" });
        }
        catch (Exception ex)
        {
            Post(new { t = "toast", text = Lang.T("Could not add the rule: {0}", ex.Message), kind = "error" });
        }
        await CheckFirewallAsync();
    }

    // ───────────────────────────── tab ─────────────────────────────

    public void Activate()
    {
        web.Focus();
        Post(new { t = "focus" });
        PostFiles();
    }

    public Task CloseAsync()
    {
        StopAll();
        return Task.CompletedTask;
    }

    void StopAll()
    {
        tftp.Stop();
        http.Stop();
        UpdateState();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            tftp.Dispose();
            http.Dispose();
            watcher?.Dispose();
            filesDelay.Dispose();
            web.Dispose();
        }
        base.Dispose(disposing);
    }
}
