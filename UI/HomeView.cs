using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Hostdeck.Import;
using Hostdeck.Security;
using Hostdeck.Update;
using Hostdeck.WinBox;
using Renci.SshNet;

namespace Hostdeck.UI;

/// <summary>What the hosts page asks the main window to do.</summary>
interface IShell
{
    void Open(Device device, Protocol? protocol);
    void OpenGroup(string group, Protocol? protocol);
    void QuickConnect(string target, Protocol protocol);
    void OpenShell(string id);
    void ShowHome();
    void Command(string command);
    void Import(string what);
    void SettingsChanged();
}

/// <summary>The pinned "Hosts" tab: hosts, keychain, known hosts and settings (web/home.*).</summary>
sealed class HomeView : UserControl, ITabContent
{
    public static readonly string Version =
        typeof(HomeView).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    static readonly Lazy<IReadOnlyList<LocalShell>> Shells = new(LocalShell.Available);

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Back };
    readonly AppData data;
    readonly IShell shell;
    readonly System.Windows.Forms.Timer clipboardTimer = new() { Interval = 30_000 };
    string? copiedSecret;
    bool ready;
    bool helloAvailable;

    public string Title => Lang.T("Hosts");
    public TabState State => TabState.Connected;
    public Device? Device => null;
    public event Action? Changed { add { } remove { } }

    public HomeView(AppData data, IShell shell)
    {
        this.data = data;
        this.shell = shell;
        BackColor = Theme.Back;
        Controls.Add(web);
        Vault.Changed += OnVaultChanged;
        clipboardTimer.Tick += (_, _) => ClearCopiedSecret();
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        helloAvailable = await WindowsHello.IsAvailableAsync();
        await WebPage.InitAsync(web, this, "home.html", OnMessage, () => ready = false);
    }

    void OnVaultChanged()
    {
        if (InvokeRequired) BeginInvoke(SendState);
        else SendState();
    }

    void Post(object message) => WebPage.Post(web, message);

    /// <summary>Hosts, keychain, settings or vault changed; the sidebar refreshes on it too.</summary>
    public event Action? DataChanged;
    /// <summary>The page shown in this tab (hosts, keychain, known, settings) changed.</summary>
    public event Action? PageChanged;
    public string Page { get; private set; } = "hosts";

    public void SendState()
    {
        if (ready && !IsDisposed) Post(StateMessage());
        DataChanged?.Invoke();
    }

    /// <summary>Windows Hello may get set up while the app runs (e.g. a PIN added in Windows settings).</summary>
    public async Task RecheckHelloAsync()
    {
        var available = await WindowsHello.IsAvailableAsync();
        if (available == helloAvailable) return;
        helloAvailable = available;
        SendState();
        if (available && Vault.Exists && !Vault.HelloEnabled)
            Toast(Lang.T("Windows Hello is available — turn it on in Settings → Password vault."), "ok");
    }

    // Toasts raised before the page has loaded (e.g. the start-up MobaXterm sync) wait for it.
    readonly List<object> earlyToasts = new();

    public void Toast(string text, string kind = "")
    {
        var message = new { t = "toast", text, kind };
        if (ready) Post(message);
        else earlyToasts.Add(message);
    }
    public void FocusSearch() => Post(new { t = "focusSearch" });
    public void NewHost(string? group = null) => Post(new { t = "newHost", group });
    public void EditHost(string id, bool duplicate) => Post(new { t = "editHost", id, duplicate });
    public void Go(string page) => Post(new { t = "page", name = page });

    public void Activate() => web.Focus();
    public Task CloseAsync() => Task.CompletedTask;

    /// <summary>Hosts as the pages see them (also used by the sidebar).</summary>
    public static IEnumerable<object> DeviceDtos(AppData data)
    {
        var s = data.Settings;
        var def = data.DefaultCredential;
        return data.Devices.Select(d =>
        {
            var credential = data.FindCredential(d.CredentialId);
            var hasOwn = d.HasPassword || d.PasswordProtected != null;
            var effectiveUser = d.User.Length > 0 ? d.User : credential?.User ?? (hasOwn ? "" : def?.User ?? s.DefaultUser);
            var platform = DevicePlatforms.Resolve(d);
            return (object)new
            {
                id = d.Id, name = d.Name, title = d.Title, group = d.Group, kind = d.Kind.ToString(), protocol = d.Protocol.ToString(),
                preferred = d.PreferredProtocol(s.DoubleClick).ToString(), host = d.Host,
                platformId = d.Platform, platformName = platform?.Name, platformIcon = platform?.Icon,
                sshPort = d.SshPort, winboxPort = d.WinBoxPort, rdpPort = d.RdpPort, vncPort = d.VncPort, telnetPort = d.TelnetPort, webPort = d.WebPort,
                baudRate = d.BaudRate, serialFormat = d.SerialFormat, flowControl = d.FlowControl.ToString(),
                user = d.User, credentialId = d.CredentialId, hasPassword = hasOwn, keyFile = d.KeyFile, notes = d.Notes, effectiveUser,
                jumpHostId = d.JumpHostId, jumpHost = Jump.Of(d, data)?.Title,
            };
        });
    }

    public object VaultDto() => new
    {
        exists = Vault.Exists, unlocked = Vault.IsUnlocked, hello = Vault.Exists && Vault.HelloEnabled, helloAvailable,
        legacy = Keychain.LegacySecretCount(data),
    };

    public static IEnumerable<object> ShellDtos() => Shells.Value.Select(x => (object)new
    {
        id = x.Id, title = x.Title,
        @short = x.Id switch { "pwsh" => "PS 7", "powershell" => "PS 5", _ => x.Id },
    });

    object StateMessage()
    {
        var s = data.Settings;
        return new
        {
            t = "state",
            version = Version,
            configPath = Store.RoamingDir,
            projectUrl = Updater.ProjectPage,
            devices = DeviceDtos(data),
            platforms = DevicePlatforms.All.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new { id = p.Id, name = p.Name, network = p.Network }),
            folders = data.Folders,
            credentials = data.Credentials.Select(c => new
            {
                id = c.Id, name = c.Name, user = c.User, hasPassword = c.HasPassword, keyType = c.KeyType,
                isDefault = c.Id == s.DefaultCredentialId,
                uses = data.Devices.Count(d => d.CredentialId == c.Id),
            }),
            knownHosts = data.KnownHosts.OrderBy(k => k.Key).Select(k => new { key = k.Key, value = k.Value }),
            snippets = data.Snippets.Select(x => new { id = x.Id, name = x.Name, text = x.Text, run = x.Run }),
            settings = new
            {
                winboxPath = s.WinBoxPath, winboxFound = WinBoxWindows.FindExecutable(s.WinBoxPath),
                fontFamily = s.FontFamily, fontSize = s.FontSize, scrollback = s.Scrollback, copyOnSelect = s.CopyOnSelect,
                background = new
                {
                    url = Backgrounds.Url(s.BackgroundImage), name = s.BackgroundName, opacity = s.BackgroundOpacity,
                    blur = s.BackgroundBlur, fit = s.BackgroundFit, maxMb = Backgrounds.MaxMegabytes,
                },
                hostMonitor = s.HostMonitor, animations = s.Animations,
                language = s.Language, languageRunning = Lang.Code,
                languages = Lang.Available.Select(l => new { code = l.Code, name = l.Name }),
                doubleClick = s.DoubleClick.ToString(), autoLockMinutes = s.AutoLockMinutes, lockWithWindows = s.LockWithWindows,
                highlight = s.HighlightConfig(),
                startupTab = s.StartupTab, restoreTabs = s.RestoreTabs,
                logSessions = s.LogSessions, logFolder = s.LogFolder, logFolderDefault = TerminalView.DefaultLogFolder, logTimestamps = s.LogTimestamps,
                mobaAutoImport = s.MobaAutoImport, mobaPath = s.MobaPath,
                mobaFound = s.MobaPath.Length > 0 ? (File.Exists(s.MobaPath) ? s.MobaPath : null) : Import.MobaXterm.DefaultFile(),
                sync = Sync.SyncService.Dto(),
            },
            vault = VaultDto(),
            shells = ShellDtos(),
            update = UpdateDto(data),
            report = ProblemReport.Dto(),
        };
    }

    /// <summary>What GitHub said about newer versions (also shown by the sidebar).</summary>
    public static object UpdateDto(AppData data)
    {
        var latest = Updater.Latest;
        return new
        {
            current = Version, enabled = data.Settings.CheckUpdates, available = Updater.Available,
            latest = latest?.Version, notes = latest?.Notes, date = latest?.Date?.ToString("yyyy-MM-dd"), page = latest?.PageUrl ?? Updater.ReleasesPage,
            hasMsi = latest?.MsiUrl != null, error = Updater.Error, checking = Updater.Checking, signed = Signature.Signers.Count > 0,
            checkedAt = Updater.Checked?.ToString("HH:mm"), progress = Updater.Progress,
        };
    }

    void Reply(int req, bool ok, string? error = null, object? value = null) => Post(new { t = "result", req, ok, error, value });

    static string? Str(JsonNode? node, string name) => node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool Bool(JsonNode? node, string name) => node?[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    static int Int(JsonNode? node, string name, int fallback) => node?[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : fallback;
    static Protocol? ProtocolOf(string? s) => Enum.TryParse<Protocol>(s, out var p) && p != Protocol.Auto ? p : null;

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e) => await HandleAsync(JsonNode.Parse(e.WebMessageAsJson));

    /// <summary>Actions from the hosts page; the sidebar forwards the ones it shares (connect, delete, vault…).</summary>
    public async Task HandleAsync(JsonNode? m)
    {
        var req = Int(m, "req", 0);
        try
        {
            switch (Str(m, "t"))
            {
                case "ready":
                    ready = true;
                    SendState();
                    earlyToasts.ForEach(Post);
                    earlyToasts.Clear();
                    break;
                case "page":
                    Page = Str(m, "name") ?? "hosts";
                    PageChanged?.Invoke();
                    break;
                case "connect":
                    if (data.Devices.Find(d => d.Id == Str(m, "id")) is { } device) shell.Open(device, ProtocolOf(Str(m, "protocol")));
                    break;
                case "quick":
                    shell.QuickConnect(Str(m, "text") ?? "", ProtocolOf(Str(m, "protocol")) ?? Protocol.Ssh);
                    break;
                case "openGroup":
                    shell.OpenGroup(Str(m, "group") ?? "", ProtocolOf(Str(m, "protocol")));
                    break;
                case "shell":
                    shell.OpenShell(Str(m, "id") ?? "");
                    break;
                case "cmd":
                    shell.Command(Str(m, "c") ?? "");
                    break;
                case "import":
                    shell.Import(Str(m, "what") ?? "");
                    break;
                case "copy":
                    WebPage.Copy(Str(m, "text") ?? "");
                    break;
                case "saveHost":
                    await SaveHostAsync(m!, req);
                    break;
                case "deleteHost":
                    DeleteHost(Str(m, "id"));
                    break;
                case "renameGroup":
                    RenameGroup(Str(m, "from") ?? "", Str(m, "to") ?? "");
                    break;
                case "newFolder":
                    NewFolder(Str(m, "path") ?? "");
                    break;
                case "deleteFolder":
                    DeleteFolder(Str(m, "path") ?? "");
                    break;
                case "moveHosts":
                    MoveHosts(m!["ids"]?.AsArray().Select(x => x?.GetValue<string>()).OfType<string>() ?? [], Str(m, "group") ?? "");
                    break;
                case "saveCredential":
                    await SaveCredentialAsync(m!, req);
                    break;
                case "deleteCredential":
                    if (data.FindCredential(Str(m, "id")) is { } credential)
                    {
                        if (Vault.Exists) await VaultUi.EnsureUnlockedAsync(FindForm());
                        Keychain.Delete(data, credential);
                        SendState();
                    }
                    break;
                case "reveal":
                    var secret = await SecretAsync(Str(m, "scope"), Str(m, "id"), Str(m, "field"));
                    if (secret == null) Reply(req, false, Vault.IsUnlocked ? Lang.T("No password saved.") : Lang.T("The vault is not unlocked."));
                    else Reply(req, true, value: secret);
                    break;
                case "copySecret":
                    await CopySecretAsync(Str(m, "id"));
                    break;
                case "loadKey":
                    LoadKey(req);
                    break;
                case "browseWinBox":
                    using (var ofd = new OpenFileDialog { Title = "WinBox", Filter = "WinBox|winbox*.exe|" + Lang.T("Programs") + "|*.exe" })
                        Reply(req, ofd.ShowDialog(FindForm()) == DialogResult.OK, value: ofd.FileName);
                    break;
                case "browseMoba":
                    using (var ofd = new OpenFileDialog { Title = Lang.T("MobaXterm sessions"), Filter = "MobaXterm (MobaXterm.ini, *.mxtsessions)|*.ini;*.mxtsessions|" + Lang.T("All files") + "|*.*" })
                        Reply(req, ofd.ShowDialog(FindForm()) == DialogResult.OK, value: ofd.FileName);
                    break;
                case "browseSync":
                    using (var fbd = new FolderBrowserDialog { Description = Lang.T("Sync folder"), UseDescriptionForTitle = true,
                               SelectedPath = Sync.SyncService.Folder })
                        Reply(req, fbd.ShowDialog(FindForm()) == DialogResult.OK, value: fbd.SelectedPath);
                    break;
                case "syncNow":
                    Sync.SyncService.Run();
                    break;
                case "syncJoinVault":
                    await Sync.SyncService.JoinVaultAsync(FindForm());
                    break;
                case "pickBackground":
                    PickBackground(req);
                    break;
                case "browseLogFolder":
                    using (var fbd = new FolderBrowserDialog { Description = Lang.T("Folder for session logs"), UseDescriptionForTitle = true,
                               SelectedPath = data.Settings.LogFolder is { Length: > 0 } f ? f : TerminalView.DefaultLogFolder })
                        Reply(req, fbd.ShowDialog(FindForm()) == DialogResult.OK, value: fbd.SelectedPath);
                    break;
                case "openLogFolder":
                    var logs = data.Settings.LogFolder is { Length: > 0 } lf ? lf : TerminalView.DefaultLogFolder;
                    Directory.CreateDirectory(logs);
                    MainForm.OpenPath(logs);
                    break;
                case "openUrl":
                    WebPage.OpenUrl(Str(m, "url") ?? "");
                    break;
                case "serialPorts":
                    Reply(req, true, value: Terminal.SerialPorts.List().Select(p => new { name = p.Name, description = p.Description }));
                    break;
                case "findWinBox":
                    var found = WinBoxWindows.FindExecutable(null);
                    Reply(req, found != null, value: found);
                    break;
                case "saveSettings":
                    SaveSetting(Str(m, "key") ?? "", m?["value"]);
                    break;
                case "saveSnippet":
                    SaveSnippet(m!["snippet"], req);
                    break;
                case "deleteSnippet":
                    data.Snippets.RemoveAll(x => x.Id == Str(m, "id"));
                    SnippetsChanged();
                    break;
                case "deleteKnownHost":
                    data.KnownHosts.Remove(Str(m, "key") ?? "");
                    Store.Save();
                    SendState();
                    break;
                case "vault":
                    await VaultActionAsync(Str(m, "action") ?? "");
                    break;
            }
        }
        catch (Exception ex)
        {
            if (req != 0) Reply(req, false, ex.Message);
            else Toast(ex.Message, "error");
        }
    }

    async Task SaveHostAsync(JsonNode m, int req)
    {
        var h = m["host"];
        var d = data.Devices.Find(x => x.Id == Str(h, "id"));
        var isNew = d == null;
        d ??= new Device();

        var credentialId = Str(h, "credentialId");
        var password = Str(m, "password");
        var linked = credentialId != null && data.FindCredential(credentialId) != null;
        // Secrets first: if the vault stays closed, nothing is changed.
        if (!linked && !string.IsNullOrEmpty(password))
        {
            if (!await VaultUi.EnsureUnlockedAsync(FindForm(), create: true))
            {
                Reply(req, false, Lang.T("Not saved: the password vault is not unlocked."));
                return;
            }
            Vault.Set(Vault.DeviceKey(d.Id), new VaultSecret { Password = password });
            d.HasPassword = true;
            d.PasswordProtected = null;
        }
        else if ((linked || Bool(m, "clearPassword")) && (d.HasPassword || d.PasswordProtected != null))
        {
            if (d.HasPassword && await VaultUi.EnsureUnlockedAsync(FindForm())) Vault.Set(Vault.DeviceKey(d.Id), null);
            d.HasPassword = false;
            d.PasswordProtected = null;
        }

        var (_, address, port) = Target.Parse(Str(h, "host") ?? "");
        d.Protocol = Enum.TryParse<Protocol>(Str(h, "protocol"), out var protocol) ? protocol : Protocol.Auto;
        d.Host = d.Protocol == Protocol.Serial || Device.IsSerialPortName(address) ? address.ToUpperInvariant() : address;
        d.Name = Str(h, "name") ?? "";
        d.Group = Str(h, "group") ?? "";
        d.Kind = Enum.TryParse<DeviceKind>(Str(h, "kind"), out var kind) ? kind : DeviceKind.Other;
        d.Platform = DevicePlatforms.Find(Str(h, "platformId"))?.Id;
        d.SshPort = Int(h, "sshPort", 22);
        d.WinBoxPort = Int(h, "winboxPort", 8291);
        d.RdpPort = Int(h, "rdpPort", 3389);
        d.VncPort = Int(h, "vncPort", 5900);
        d.TelnetPort = Int(h, "telnetPort", 23);
        d.WebPort = Int(h, "webPort", 443);
        d.BaudRate = Int(h, "baudRate", 9600);
        d.SerialFormat = Str(h, "serialFormat") is { Length: > 0 } format ? format.ToUpperInvariant() : "8N1";
        d.FlowControl = Enum.TryParse<SerialFlow>(Str(h, "flowControl"), out var flow) ? flow : SerialFlow.None;
        if (port is int p) d.SetPort(d.PreferredProtocol(DoubleClickAction.Auto), p);
        d.KeyFile = Str(h, "keyFile") ?? "";
        d.Notes = Str(h, "notes") ?? "";
        d.JumpHostId = Str(h, "jumpHostId") is { Length: > 0 } jumpId && jumpId != d.Id && data.Devices.Any(x => x.Id == jumpId) ? jumpId : null;
        if (d.ObservedPlatform is { } observation && !observation.Matches(d)) d.ObservedPlatform = null;
        d.CredentialId = linked ? credentialId : null;
        d.User = linked ? "" : Str(h, "user") ?? "";

        if (isNew) data.Devices.Add(d);
        Store.Save();
        SendState();
        Reply(req, true, value: d.Id);
        if (Bool(m, "connect")) shell.Open(d, null);
    }

    void SaveSnippet(JsonNode? s, int req)
    {
        var text = (Str(s, "text") ?? "").TrimEnd();
        if (text.Length == 0)
        {
            Reply(req, false, Lang.T("The snippet is empty."));
            return;
        }
        var snippet = data.Snippets.Find(x => x.Id == Str(s, "id"));
        if (snippet == null) data.Snippets.Add(snippet = new Snippet());
        snippet.Text = text;
        snippet.Name = Str(s, "name") is { Length: > 0 } name ? name : snippet.Preview;
        snippet.Run = Bool(s, "run");
        SnippetsChanged();
        Reply(req, true, value: snippet.Id);
    }

    /// <summary>Terminals keep their own copy of the list for the Ctrl+Shift+S picker.</summary>
    void SnippetsChanged()
    {
        Store.Save();
        shell.SettingsChanged();
        SendState();
    }

    void DeleteHost(string? id)
    {
        var d = data.Devices.Find(x => x.Id == id);
        if (d == null) return;
        if (d.HasPassword && Vault.IsUnlocked) Vault.Set(Vault.DeviceKey(d.Id), null);
        // A host deleted here must not come back with the next MobaXterm sync.
        if (d.Origin != null) data.Settings.IgnoredOrigins.Add(d.Origin);
        data.Devices.Remove(d);
        // Hosts that went through it are reached directly again (rather than through a host that is gone).
        foreach (var other in data.Devices.Where(x => x.JumpHostId == d.Id)) other.JumpHostId = null;
        Store.Save();
        SendState();
    }

    /// <summary>Hosts dragged onto a folder (the session panel or the hosts tab); "" is the top level.</summary>
    void MoveHosts(IEnumerable<string> ids, string group)
    {
        group = Folders.Normalize(group);
        var moving = ids.ToHashSet(StringComparer.Ordinal);
        var moved = 0;
        foreach (var d in data.Devices.Where(d => moving.Contains(d.Id) && d.Group != group))
        {
            d.Group = group;
            moved++;
        }
        if (moved == 0) return;
        Store.Save();
        SendState();
    }

    void RenameGroup(string from, string to)
    {
        if (!Folders.Rename(data, from, to)) return;
        Store.Save();
        SendState();
    }

    /// <summary>"New folder" in the hosts tab or the session panel: a folder that stays while empty.</summary>
    void NewFolder(string path)
    {
        if (!Folders.Add(data, path)) return;
        Store.Save();
        SendState();
    }

    void DeleteFolder(string path)
    {
        if (!Folders.Remove(data, path)) return;
        Store.Save();
        SendState();
    }

    async Task SaveCredentialAsync(JsonNode m, int req)
    {
        var c = data.FindCredential(Str(m["cred"], "id"));
        var isNew = c == null;
        c ??= new Credential();

        var password = Str(m, "password");
        var privateKey = Str(m, "privateKey");
        var passphrase = Str(m, "passphrase");
        var clearPassword = Bool(m, "clearPassword");
        var clearKey = Bool(m, "clearKey");
        if (!string.IsNullOrEmpty(password) || clearPassword || privateKey != null || clearKey || !string.IsNullOrEmpty(passphrase))
        {
            if (!await VaultUi.EnsureUnlockedAsync(FindForm(), create: true))
            {
                Reply(req, false, Lang.T("Not saved: the password vault is not unlocked."));
                return;
            }
            var stored = Vault.Get(Vault.CredentialKey(c.Id));
            var s = new VaultSecret { Password = stored?.Password, PrivateKey = stored?.PrivateKey, Passphrase = stored?.Passphrase };
            if (!string.IsNullOrEmpty(password)) s.Password = password;
            else if (clearPassword) s.Password = null;
            if (clearKey)
            {
                s.PrivateKey = null;
                s.Passphrase = null;
            }
            if (!string.IsNullOrEmpty(passphrase)) s.Passphrase = passphrase;
            var keyType = clearKey ? "" : c.KeyType;
            if (privateKey != null)
            {
                try
                {
                    keyType = KeyType(privateKey, s.Passphrase);
                }
                catch (Exception ex)
                {
                    Reply(req, false, Lang.T("Could not read the key: {0}", ex.Message));
                    return;
                }
                s.PrivateKey = privateKey;
            }
            Vault.Set(Vault.CredentialKey(c.Id), s);
            c.HasPassword = s.Password != null;
            c.KeyType = s.PrivateKey != null ? keyType : "";
        }

        var name = Str(m["cred"], "name") ?? "";
        c.Name = isNew ? Keychain.UniqueName(data, name) : name;
        c.User = Str(m["cred"], "user") ?? "";
        if (Bool(m["cred"], "isDefault")) data.Settings.DefaultCredentialId = c.Id;
        else if (data.Settings.DefaultCredentialId == c.Id) data.Settings.DefaultCredentialId = null;
        if (isNew) data.Credentials.Add(c);
        Store.Save();
        SendState();
        Reply(req, true, value: c.Id);
    }

    /// <summary>SSH key algorithm, or an exception when the key cannot be read (format, passphrase).</summary>
    static string KeyType(string key, string? passphrase)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(key));
        using var file = string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
        return file.Key.ToString() ?? "key";
    }

    async Task<string?> SecretAsync(string? scope, string? id, string? field)
    {
        if (scope == "host")
        {
            var d = data.Devices.Find(x => x.Id == id);
            if (d == null) return null;
            if (!d.HasPassword) return d.LegacyPassword;
            return await VaultUi.EnsureUnlockedAsync(FindForm()) ? Vault.Get(Vault.DeviceKey(d.Id))?.Password : null;
        }
        if (data.FindCredential(id) is not { } c || !await VaultUi.EnsureUnlockedAsync(FindForm())) return null;
        var s = Vault.Get(Vault.CredentialKey(c.Id));
        return field == "passphrase" ? s?.Passphrase : s?.Password;
    }

    async Task CopySecretAsync(string? credentialId)
    {
        var secret = await SecretAsync("credential", credentialId, "password");
        if (secret == null)
        {
            Toast(Lang.T("Password not copied: the vault is not unlocked."), "error");
            return;
        }
        WebPage.Copy(secret);
        copiedSecret = secret;
        clipboardTimer.Stop();
        clipboardTimer.Start();
        Toast(Lang.T("Password copied — the clipboard will be cleared in 30 seconds."), "ok");
    }

    void ClearCopiedSecret()
    {
        clipboardTimer.Stop();
        if (copiedSecret != null && WebPage.ClipboardText() == copiedSecret)
            try { Clipboard.Clear(); } catch { }
        copiedSecret = null;
    }

    void LoadKey(int req)
    {
        using var ofd = new OpenFileDialog
        {
            Title = Lang.T("Private SSH key"),
            Filter = Lang.T("Keys") + " (id_*, *.pem, *.key, *.ppk)|id_*;*.pem;*.key;*.ppk|" + Lang.T("All files") + "|*.*",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
        };
        if (ofd.ShowDialog(FindForm()) != DialogResult.OK)
        {
            Reply(req, false);
            return;
        }
        var info = new FileInfo(ofd.FileName);
        if (info.Length > 64 * 1024)
        {
            Reply(req, false, Lang.T("The file is too large for a key."));
            return;
        }
        Reply(req, true, value: new { name = info.Name, content = File.ReadAllText(ofd.FileName) });
    }

    /// <summary>Asks for a picture, stores it and puts it behind every terminal.</summary>
    void PickBackground(int req)
    {
        using var ofd = new OpenFileDialog
        {
            Title = Lang.T("Terminal background"),
            Filter = Lang.T("Pictures") + " (*.jpg, *.png, *.gif, *.webp, *.bmp)|*.jpg;*.jpeg;*.png;*.gif;*.webp;*.bmp|" + Lang.T("All files") + "|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (ofd.ShowDialog(FindForm()) != DialogResult.OK)
        {
            Reply(req, false);
            return;
        }
        string stored;
        try
        {
            stored = Backgrounds.Import(ofd.FileName);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Reply(req, false, ex.Message);
            return;
        }
        var s = data.Settings;
        s.BackgroundImage = stored;
        s.BackgroundName = Path.GetFileName(ofd.FileName);
        Backgrounds.Prune(stored);
        Store.Save();
        shell.SettingsChanged();
        SendState();
        Reply(req, true);
    }

    void SaveSetting(string key, JsonNode? value)
    {
        var s = data.Settings;
        string Text() => value is JsonValue v && v.TryGetValue<string>(out var t) ? t : "";
        int Number(int min, int max, int fallback) => value is JsonValue v && v.TryGetValue<int>(out var n) ? Math.Clamp(n, min, max) : fallback;
        bool Flag() => value is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        switch (key)
        {
            case "doubleClick": s.DoubleClick = Enum.TryParse<DoubleClickAction>(Text(), out var dc) ? dc : DoubleClickAction.Auto; break;
            case "winboxPath": s.WinBoxPath = Text().Trim(); break;
            case "fontFamily": s.FontFamily = Text().Trim().Length > 0 ? Text().Trim() : "Consolas"; break;
            case "fontSize": s.FontSize = Number(7, 40, s.FontSize); break;
            case "scrollback": s.Scrollback = Number(1000, 200000, s.Scrollback); break;
            case "copyOnSelect": s.CopyOnSelect = Flag(); break;
            case "backgroundOpacity": s.BackgroundOpacity = Number(5, 100, s.BackgroundOpacity); break;
            case "backgroundBlur": s.BackgroundBlur = Number(0, 30, s.BackgroundBlur); break;
            case "backgroundFit": s.BackgroundFit = Backgrounds.Fits.Contains(Text()) ? Text() : "cover"; break;
            case "backgroundClear":
                s.BackgroundImage = s.BackgroundName = "";
                Backgrounds.Prune("");
                break;
            case "hostMonitor": s.HostMonitor = Flag(); break;
            case "animations": s.Animations = Flag(); break;
            case "language": s.Language = Lang.Available.Any(l => l.Code == Text()) ? Text() : "en"; break;
            case "autoLockMinutes": s.AutoLockMinutes = Number(0, 1440, s.AutoLockMinutes); break;
            case "lockWithWindows": s.LockWithWindows = Flag(); break;
            case "startupTab": s.StartupTab = Text() is { Length: > 0 } tab ? tab : "auto"; break;
            case "restoreTabs": s.RestoreTabs = Flag(); break;
            case "logSessions": s.LogSessions = Flag(); break;
            case "logFolder": s.LogFolder = Text().Trim(); break;
            case "logTimestamps": s.LogTimestamps = Flag(); break;
            case "highlight": s.Highlight = Flag(); break;
            case "highlightIp": s.HighlightIp = Flag(); break;
            case "highlightMac": s.HighlightMac = Flag(); break;
            case "highlightInterfaces": s.HighlightInterfaces = Flag(); break;
            case var k when k.StartsWith("hlWords:", StringComparison.Ordinal):
                var color = k["hlWords:".Length..];
                var rule = s.HighlightRules.Find(r => r.Color == color);
                if (rule == null) s.HighlightRules.Add(rule = new HighlightRule { Color = color });
                rule.Words = Text();
                break;
            case "highlightReset":
                s.HighlightRules = HighlightRule.Defaults();
                s.HighlightIp = s.HighlightMac = s.HighlightInterfaces = true;
                break;
            case "mobaAutoImport": s.MobaAutoImport = Flag(); break;
            case "mobaPath": s.MobaPath = Text().Trim(); break;
            case "syncEnabled" or "syncFolder":
                if (key == "syncEnabled") s.SyncEnabled = Flag();
                else if (Text().Trim() == s.SyncFolder) return;
                else s.SyncFolder = Text().Trim();
                Store.Save();
                // Joining renames hosts the way the other computers call them, their passwords too: open the vault first.
                if (s.SyncEnabled && Vault.Exists && !Vault.IsUnlocked) _ = VaultUi.EnsureUnlockedAsync(FindForm());
                Sync.SyncService.Configure();
                SendState();
                return;
            case "checkUpdates": s.CheckUpdates = Flag(); break;
            default: return;
        }
        Store.Save();
        shell.SettingsChanged();
        SendState();
    }

    async Task VaultActionAsync(string action)
    {
        var owner = FindForm();
        switch (action)
        {
            case "setup":
                if (await VaultUi.SetupAsync(owner, migrate: true)) Toast(Lang.T("Vault created."), "ok");
                break;
            case "unlock":
                await VaultUi.EnsureUnlockedAsync(owner);
                break;
            case "lock":
                Vault.Lock();
                break;
            case "change":
                using (var dlg = new ChangePasswordDialog())
                    if (dlg.ShowDialog(owner) == DialogResult.OK) Toast(Lang.T("Master password changed."), "ok");
                break;
            case "helloOn":
                if (await VaultUi.EnsureUnlockedAsync(owner))
                    Toast(await Vault.EnableHelloAsync() ? Lang.T("Windows Hello is on.") : Lang.T("Windows Hello was not confirmed — not turned on."),
                        Vault.HelloEnabled ? "ok" : "error");
                break;
            case "helloOff":
                await Vault.DisableHelloAsync();
                break;
        }
        SendState();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Vault.Changed -= OnVaultChanged;
            ClearCopiedSecret();
            clipboardTimer.Dispose();
            web.Dispose();
        }
        base.Dispose(disposing);
    }
}
