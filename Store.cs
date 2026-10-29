using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hostdeck;

enum DeviceKind { MikroTik, Cisco, Aruba, Windows, Linux, Other }

/// <summary>
/// How to connect; Auto picks by device kind (see Device.PreferredProtocol). Serial: Host is a COM port.
/// Sftp is the file tab over the SSH login; it is never a host's default. Web is the device's web interface.
/// </summary>
enum Protocol { Auto, Ssh, WinBox, Rdp, Vnc, Telnet, Serial, Sftp, Web }

enum DoubleClickAction { Auto, Ssh, WinBox }

enum SerialFlow { None, XonXoff, RtsCts }

sealed class Device
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public DeviceKind Kind { get; set; } = DeviceKind.MikroTik;
    public Protocol Protocol { get; set; } = Protocol.Auto;
    public string Host { get; set; } = "";
    public int SshPort { get; set; } = 22;
    public int WinBoxPort { get; set; } = 8291;
    public int RdpPort { get; set; } = 3389;
    public int VncPort { get; set; } = 5900;
    public int TelnetPort { get; set; } = 23;
    /// <summary>Web interface port: 80, 8080, 8000 and 8008 are plain http, anything else https.</summary>
    public int WebPort { get; set; } = 443;
    /// <summary>Serial line speed; for a serial host it plays the role of the port ("COM3:115200").</summary>
    public int BaudRate { get; set; } = 9600;
    /// <summary>Data bits, parity (N/E/O/M/S) and stop bits (1, 1.5, 2): "8N1", "7E1"…</summary>
    public string SerialFormat { get; set; } = "8N1";
    public SerialFlow FlowControl { get; set; } = SerialFlow.None;
    /// <summary>Own login; empty means the linked or default credential's login.</summary>
    public string User { get; set; } = "";
    /// <summary>Keychain entry to log in with; null — own login/password or the default credential.</summary>
    public string? CredentialId { get; set; }
    /// <summary>An own password is stored in the vault under <see cref="Vault.DeviceKey"/>.</summary>
    public bool HasPassword { get; set; }
    public string KeyFile { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>Where the host came from for automatic sync, e.g. "moba:Folder/Session name"; null — added by hand.</summary>
    public string? Origin { get; set; }
    /// <summary>Hash of the source values last applied, so only changes made at the source are synced.</summary>
    public string? OriginHash { get; set; }

    /// <summary>Pre-vault versions kept passwords here (DPAPI); read once for the migration, then cleared.</summary>
    public string? PasswordProtected { get; set; }
    [JsonIgnore] public string? LegacyPassword => Secret.Unprotect(PasswordProtected);

    [JsonIgnore] public string Title => string.IsNullOrWhiteSpace(Name) ? Host : Name;
    [JsonIgnore] public string WinBoxAddress => WinBoxPort == 8291 ? Host : $"{Host}:{WinBoxPort}";

    /// <summary>"COM3", "com12": a serial port rather than a network address.</summary>
    public static bool IsSerialPortName(string host) =>
        host.Length > 3 && host.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && host[3..].All(char.IsAsciiDigit);

    /// <summary>What a double click opens: the device's own choice, then the user's preference, then by kind.</summary>
    public Protocol PreferredProtocol(DoubleClickAction preference) =>
        Protocol is not (Protocol.Auto or Protocol.Sftp)
            ? Protocol
            : IsSerialPortName(Host)
                ? Protocol.Serial
            : preference switch
            {
                DoubleClickAction.Ssh => Protocol.Ssh,
                DoubleClickAction.WinBox => Protocol.WinBox,
                _ => Kind switch
                {
                    DeviceKind.MikroTik => Protocol.WinBox,
                    DeviceKind.Windows => Protocol.Rdp,
                    _ => Protocol.Ssh,
                },
            };

    public int PortFor(Protocol protocol) => protocol switch
    {
        Protocol.WinBox => WinBoxPort,
        Protocol.Rdp => RdpPort,
        Protocol.Vnc => VncPort,
        Protocol.Telnet => TelnetPort,
        Protocol.Serial => BaudRate,
        Protocol.Web => WebPort,
        _ => SshPort,
    };

    /// <summary>Start page of the web interface.</summary>
    [JsonIgnore]
    public string WebUrl
    {
        get
        {
            var port = WebPort > 0 ? WebPort : 443;
            var http = port is 80 or 8080 or 8000 or 8008;
            var host = Host.Contains(':') ? $"[{Host}]" : Host;
            return (http ? "http://" : "https://") + host + (port is 80 or 443 ? "" : $":{port}") + "/";
        }
    }

    public void SetPort(Protocol protocol, int port)
    {
        switch (protocol)
        {
            case Protocol.WinBox: WinBoxPort = port; break;
            case Protocol.Rdp: RdpPort = port; break;
            case Protocol.Vnc: VncPort = port; break;
            case Protocol.Telnet: TelnetPort = port; break;
            case Protocol.Serial: BaudRate = port; break;
            case Protocol.Web: WebPort = port; break;
            default: SshPort = port; break;
        }
    }

    public Device Clone() => (Device)MemberwiseClone();
}

/// <summary>Keychain entry (Termius "identity"). Only metadata lives here; secrets are in the vault.</summary>
sealed class Credential
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string User { get; set; } = "";
    public bool HasPassword { get; set; }
    /// <summary>SSH key algorithm ("ssh-ed25519"…) when a private key is stored, otherwise empty.</summary>
    public string KeyType { get; set; } = "";
}

/// <summary>A tab to reopen at start: a saved host, an address typed in quick connect, or a local shell.</summary>
sealed class SavedTab
{
    public Protocol Protocol { get; set; }
    public string? DeviceId { get; set; }
    /// <summary>"user@host:port" (or "COM3:9600") for a host that is not in the list.</summary>
    public string? Target { get; set; }
    /// <summary>Local shell id (pwsh, powershell, cmd); Protocol is ignored then.</summary>
    public string? Shell { get; set; }
    public bool Selected { get; set; }
}

/// <summary>Saved commands sent into a terminal as if typed (one line at a time).</summary>
sealed class Snippet
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>Press Enter after the last line; otherwise it is left on the command line to edit.</summary>
    public bool Run { get; set; } = true;

    [JsonIgnore] public string Preview => Text.Split('\n', 2)[0].TrimEnd('\r') + (Text.TrimEnd().Contains('\n') ? " …" : "");
}

/// <summary>Words painted in one colour in terminal output (comma-separated, phrases allowed).</summary>
sealed class HighlightRule
{
    public string Color { get; set; } = "red";
    public string Words { get; set; } = "";

    public static List<HighlightRule> Defaults() =>
    [
        new() { Color = "red", Words = "error, errors, fail, failed, failure, fatal, critical, false, down, denied, deny, drop, dropped, " +
                                       "timeout, timed out, unreachable, invalid, refused, rejected, disconnected, lost, err-disabled, crc" },
        new() { Color = "green", Words = "true, up, ok, success, successful, connected, established, running, active, enabled, full, " +
                                         "reachable, accepted, permit, forwarding, authorized" },
        new() { Color = "yellow", Words = "warning, warn, notice, disabled, inactive, standby, blocking, learning, pending, retry, " +
                                          "flapping, unknown, shutdown, administratively" },
    ];
}

sealed class AppSettings
{
    /// <summary>UI language: "en" or "ru" (<see cref="Lang.Available"/>); applied at start.</summary>
    public string Language { get; set; } = "en";
    public string WinBoxPath { get; set; } = "";
    public string? DefaultCredentialId { get; set; }
    public string FontFamily { get; set; } = "Cascadia Mono, Consolas, monospace";
    public int FontSize { get; set; } = 14;
    public int Scrollback { get; set; } = 10000;
    public bool CopyOnSelect { get; set; } = true;
    /// <summary>CPU, memory, disk and uptime of MikroTik and Linux hosts at the bottom of SSH tabs.</summary>
    public bool HostMonitor { get; set; } = true;
    /// <summary>Colour keywords, IP/MAC addresses and interface names in terminal output.</summary>
    public bool Highlight { get; set; } = true;
    public List<HighlightRule> HighlightRules { get; set; } = HighlightRule.Defaults();
    public bool HighlightIp { get; set; } = true;
    public bool HighlightMac { get; set; } = true;
    public bool HighlightInterfaces { get; set; } = true;
    public DoubleClickAction DoubleClick { get; set; } = DoubleClickAction.Auto;

    /// <summary>The highlighter configuration as web/highlight.js expects it.</summary>
    public object HighlightConfig() => new
    {
        enabled = Highlight,
        rules = HighlightRules.Select(r => new { color = r.Color, words = r.Words }),
        ip = HighlightIp,
        mac = HighlightMac,
        iface = HighlightInterfaces,
    };
    /// <summary>Lock the vault after this many idle minutes; 0 — never.</summary>
    public int AutoLockMinutes { get; set; } = 15;
    public bool LockWithWindows { get; set; } = true;
    /// <summary>Pick up new and changed MobaXterm sessions at start and whenever MobaXterm.ini changes.</summary>
    public bool MobaAutoImport { get; set; } = true;
    /// <summary>MobaXterm.ini or .mxtsessions to follow; empty — the installed MobaXterm's own file.</summary>
    public string MobaPath { get; set; } = "";
    /// <summary>Synced hosts deleted here ("moba:…"): they are not imported again.</summary>
    public HashSet<string> IgnoredOrigins { get; set; } = new();
    public Rectangle? WindowBounds { get; set; }
    public bool WindowMaximized { get; set; }
    /// <summary>Tab opened at start: "auto" (PowerShell 7, else Windows PowerShell), a shell id (pwsh, powershell, cmd) or "hosts".</summary>
    public string StartupTab { get; set; } = "auto";
    /// <summary>Reopen the tabs that were open when Hostdeck was closed (instead of <see cref="StartupTab"/>).</summary>
    public bool RestoreTabs { get; set; } = true;
    public List<SavedTab> LastTabs { get; set; } = new();
    /// <summary>Write every terminal tab to a text file from the start.</summary>
    public bool LogSessions { get; set; }
    /// <summary>Folder for session logs; empty — Documents\Hostdeck\Logs.</summary>
    public string LogFolder { get; set; } = "";
    public bool LogTimestamps { get; set; } = true;
    /// <summary>Look for a newer release on GitHub at start.</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Last local folder used for SFTP uploads and downloads; empty — Downloads.</summary>
    public string SftpLocalFolder { get; set; } = "";
    public bool SidebarVisible { get; set; } = true;
    /// <summary>Session panel width in 96-DPI pixels.</summary>
    public int SidebarWidth { get; set; } = 280;

    /// <summary>Pre-vault default login and DPAPI password; moved into the keychain by the migration.</summary>
    public string DefaultUser { get; set; } = "";
    public string? DefaultPasswordProtected { get; set; }
    [JsonIgnore] public string? LegacyDefaultPassword => Secret.Unprotect(DefaultPasswordProtected);
}

sealed class AppData
{
    public AppSettings Settings { get; set; } = new();
    public List<Device> Devices { get; set; } = new();
    public List<Credential> Credentials { get; set; } = new();
    public List<Snippet> Snippets { get; set; } = new();
    /// <summary>"[host]:port" → "key-type SHA256-fingerprint", trust-on-first-use.</summary>
    public Dictionary<string, string> KnownHosts { get; set; } = new();

    public Credential? FindCredential(string? id) => id == null ? null : Credentials.Find(c => c.Id == id);
    public Credential? DefaultCredential => FindCredential(Settings.DefaultCredentialId);
}

static class Store
{
    // HOSTDECK_HOME keeps config and caches in one folder (portable copy, test runs).
    static readonly string? Home = Environment.GetEnvironmentVariable("HOSTDECK_HOME");
    public static string RoamingDir { get; } = Home ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Hostdeck");
    public static string LocalDir { get; } = Home ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hostdeck");
    static string FilePath => Path.Combine(RoamingDir, "config.json");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppData Data { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Data = JsonSerializer.Deserialize<AppData>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch (Exception ex)
        {
            // Keep the broken file for manual recovery instead of overwriting it on the next save.
            var backup = FilePath + $".broken-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Copy(FilePath, backup); } catch { }
            MessageBox.Show(Lang.T("Could not read {0}:\n{1}\n\nA copy was saved as {2}.", FilePath, ex.Message, backup),
                "Hostdeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Data = new();
        }
    }

    public static void Save()
    {
        Directory.CreateDirectory(RoamingDir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Data, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>DPAPI decryption of passwords saved by versions before the vault.</summary>
static class Secret
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Hostdeck/v1");

    public static string? Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null; // config copied from another user or machine
        }
    }
}

static class Target
{
    /// <summary>Parses "user@host:port", "host:port", "[v6]:port" or "host".</summary>
    public static (string? User, string Host, int? Port) Parse(string text)
    {
        text = text.Trim();
        string? user = null;
        var at = text.LastIndexOf('@');
        if (at > 0)
        {
            user = text[..at];
            text = text[(at + 1)..];
        }
        int? port = null;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close > 0)
            {
                if (close + 2 < text.Length && text[close + 1] == ':' && int.TryParse(text[(close + 2)..], out var p6)) port = p6;
                text = text[1..close];
            }
        }
        else if (text.Count(c => c == ':') == 1)
        {
            var colon = text.IndexOf(':');
            if (int.TryParse(text[(colon + 1)..], out var p)) port = p;
            text = text[..colon];
        }
        return (user, text, port);
    }
}
