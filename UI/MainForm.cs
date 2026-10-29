using Hostdeck.Import;
using Hostdeck.Security;
using Hostdeck.Update;
using Hostdeck.WinBox;

namespace Hostdeck.UI;

sealed class MainForm : Form, IShell
{
    readonly AppData data = Store.Data;
    readonly string[] startupArgs;
    readonly TabStrip tabs = new();
    readonly Panel content = new();
    readonly Panel workspace = new() { Dock = DockStyle.Fill };
    readonly Splitter splitter = new() { Dock = DockStyle.Left, Width = 3, BackColor = Color.FromArgb(0x1a, 0x1d, 0x23), MinSize = 200, MinExtra = 420 };
    readonly HomeView home;
    readonly SidebarView sidebar;
    bool multiExec;
    bool closingConfirmed;

    public MainForm(string[] args)
    {
        startupArgs = args;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5F);
        Text = "Hostdeck";
        Icon = Theme.AppIcon();
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        ClientSize = new Size(1360, 840);
        MinimumSize = new Size(860, 520);
        StartPosition = FormStartPosition.CenterScreen;

        tabs.Dock = DockStyle.Top;
        tabs.SelectedChanged += (_, _) => ShowSelected();
        tabs.CloseRequested += CloseTab;
        tabs.MenuRequested += ShowTabMenu;
        tabs.NewTabRequested += ShowNewTabMenu;
        tabs.MultiExecToggled += ToggleMultiExec;
        tabs.SnippetsRequested += () => (tabs.Selected?.Content as TerminalView)?.ToggleSnippets();
        tabs.SidebarToggled += ToggleSidebar;
        tabs.Reordered += () => ShowSelected(activate: false); // MultiExec tiles follow the tab order
        tabs.PointerReleased += () => tabs.Selected?.Content.Activate();
        content.Dock = DockStyle.Fill;
        content.BackColor = Theme.Back;
        content.Resize += (_, _) => ShowSelected(activate: false);

        home = new HomeView(data, this) { Dock = DockStyle.Fill };
        content.Controls.Add(home);
        tabs.Add(new TabStrip.Tab(home, Theme.Accent) { Pinned = true });

        // MobaXterm layout: session tree | tabs over the session content.
        sidebar = new SidebarView(data, home, this)
        {
            Dock = DockStyle.Left,
            Width = Math.Clamp(data.Settings.SidebarWidth, 200, 600),
            OpenSessions = OpenSessions,
            HomeActive = () => tabs.Selected?.Pinned == true,
        };
        sidebar.Visible = splitter.Visible = tabs.SidebarOn = data.Settings.SidebarVisible;
        splitter.SplitterMoved += (_, _) => data.Settings.SidebarWidth = (int)Math.Round(sidebar.Width * 96.0 / DeviceDpi);

        workspace.Controls.Add(content);
        workspace.Controls.Add(tabs);
        Controls.Add(workspace);
        Controls.Add(splitter);
        Controls.Add(sidebar);
        ResumeLayout(false);
        PerformLayout();
    }

    void ToggleSidebar()
    {
        var on = !sidebar.Visible;
        sidebar.Visible = splitter.Visible = tabs.SidebarOn = on;
        data.Settings.SidebarVisible = on;
        try { Store.Save(); } catch { }
        if (on) sidebar.FocusSearch();
    }

    /// <summary>For the sidebar dots: device id → state of its best open tab.</summary>
    IReadOnlyDictionary<string, string> OpenSessions()
    {
        static int Rank(TabState s) => s switch { TabState.Connected => 2, TabState.Starting => 1, _ => 0 };
        var best = new Dictionary<string, TabState>();
        foreach (var t in tabs.Tabs)
            if (!t.Pinned && t.Content.Device is { } d && data.Devices.Contains(d) &&
                (!best.TryGetValue(d.Id, out var cur) || Rank(t.Content.State) > Rank(cur)))
                best[d.Id] = t.Content.State;
        return best.ToDictionary(p => p.Key, p => p.Value.ToString());
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this, Theme.Strip);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var s = data.Settings;
        if (s.WindowBounds is { } b && SystemInformation.VirtualScreen.IntersectsWith(b) && b.Width > 400 && b.Height > 300)
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = b;
        }
        if (s.WindowMaximized) WindowState = FormWindowState.Maximized;
        VaultUi.StartAutoLock(this);
        UpdateTitle();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        HandleArgs();
        // Command-line connections win; then the tabs of the last session; else the configured tab (PowerShell by default).
        if (tabs.Tabs.Count == 1 && !RestoreTabs() && data.Settings.StartupTab != "hosts")
            OpenShell(data.Settings.StartupTab == "auto" ? "" : data.Settings.StartupTab);
        // Passwords saved by earlier versions (DPAPI in config.json) move into the vault once it exists.
        if (!Vault.Exists && Keychain.LegacySecretCount(data) > 0 && await VaultUi.SetupAsync(this, migrate: true))
            home.Toast(Lang.T("Vault created; the saved passwords were moved into it."), "ok");
        mobaDelay.Tick += (_, _) => SyncMoba(report: false);
        StartMobaSync();
        home.SendState();
        if (data.Settings.CheckUpdates)
        {
            await Task.Delay(TimeSpan.FromSeconds(5)); // after the tabs and the vault prompt, not in their way
            await CheckUpdatesAsync(report: false);
        }
    }

    protected override async void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        await home.RecheckHelloAsync();
    }

    // ───────────────────────────── IShell ─────────────────────────────

    public void Open(Device d, Protocol? protocol)
    {
        switch (protocol ?? d.PreferredProtocol(data.Settings.DoubleClick))
        {
            case Protocol.WinBox: OpenWinBox(d); break;
            case Protocol.Rdp: AddTab(new RdpView(d, data), Theme.Rdp); break;
            case Protocol.Vnc: AddTab(new VncView(d, data), Theme.Vnc); break;
            case Protocol.Telnet: AddTerminal(new TelnetView(d, data), Theme.Telnet); break;
            case Protocol.Serial: OpenSerial(d); break;
            case Protocol.Sftp: OpenSftp(d); break;
            case Protocol.Web: OpenWeb(d, null); break;
            default: AddTerminal(new SshView(d, data), Theme.Ssh); break;
        }
    }

    void OpenWeb(Device d, string? url)
    {
        var view = new BrowserView(d, data, url);
        view.CommandRequested += Command;
        AddTab(view, Theme.Web);
    }

    void OpenSftp(Device d)
    {
        var view = new SftpView(d, data);
        view.CommandRequested += c =>
        {
            if (c == "ssh") Open(view.Device, Protocol.Ssh);
            else Command(c);
        };
        AddTab(view, Theme.Sftp);
    }

    /// <summary>A COM port can be open only once: an existing tab for it is shown instead.</summary>
    void OpenSerial(Device d)
    {
        var open = tabs.Tabs.FirstOrDefault(t => t.Content is SerialView s && string.Equals(s.Host.Host, d.Host, StringComparison.OrdinalIgnoreCase));
        if (open != null)
        {
            tabs.Select(open);
            if (open.Content is SerialView { State: TabState.Closed } closed) closed.Restart();
            return;
        }
        AddTerminal(new SerialView(d, data), Theme.Serial);
    }

    public void OpenGroup(string group, Protocol? protocol)
    {
        foreach (var d in data.Devices
                     .Where(d => d.Group == group || d.Group.StartsWith(group + "/", StringComparison.Ordinal))
                     .OrderBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase))
            Open(d, protocol);
    }

    public void QuickConnect(string target, Protocol protocol)
    {
        // A typed address of a web page opens as it is, path included.
        if (Uri.TryCreate(target.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        {
            OpenWeb(DeviceFor($"{(url.HostNameType == UriHostNameType.IPv6 ? $"[{url.Host}]" : url.Host)}:{url.Port}", Protocol.Web), url.AbsoluteUri);
            return;
        }
        // "COM3" or "COM3:115200" is a console cable whatever button was used.
        if (Device.IsSerialPortName(Target.Parse(target).Host)) protocol = Protocol.Serial;
        Open(DeviceFor(target, protocol), protocol);
    }

    public void OpenShell(string id)
    {
        var shell = LocalShell.Find(id) ?? LocalShell.Available()[0];
        AddTerminal(new LocalShellView(shell, data), Theme.Shell);
    }

    public void ShowHome() => tabs.Select(tabs.Tabs[0]);

    public void Command(string command)
    {
        switch (command)
        {
            case "nextTab": tabs.SelectNext(1); break;
            case "prevTab": tabs.SelectNext(-1); break;
            case "moveTabLeft": tabs.MoveSelected(-1); break;
            case "moveTabRight": tabs.MoveSelected(1); break;
            case "closeTab": if (tabs.Selected is { Pinned: false } t) CloseTab(t); break;
            case "multiexec": ToggleMultiExec(); break;
            case "newShell": OpenShell(""); break;
            case "sidebar": ToggleSidebar(); break;
            case "snippets":
                ShowHome();
                home.Go("snippets");
                break;
            case "updateCheck": _ = CheckUpdatesAsync(report: true); break;
            case "updateInstall": InstallUpdate(); break;
        }
    }

    public void Import(string what)
    {
        switch (what)
        {
            case "winbox": ImportAddressBook(); break;
            case "moba": ImportMobaXterm(); break;
            case "mobasync": SyncMoba(report: true); break;
            case "capture": CaptureWindows(); break;
        }
    }

    public void SettingsChanged()
    {
        foreach (var t in tabs.Tabs)
            if (t.Content is TerminalView terminal) terminal.ApplySettings();
        var moba = (data.Settings.MobaAutoImport, data.Settings.MobaPath);
        if (moba != mobaConfig) StartMobaSync();
    }

    // ───────────────────────────── MobaXterm auto-import ─────────────────────────────

    FileSystemWatcher? mobaWatcher;
    (bool, string) mobaConfig;
    readonly System.Windows.Forms.Timer mobaDelay = new() { Interval = 1500 };

    string? MobaFile() =>
        data.Settings.MobaPath is { Length: > 0 } path ? (File.Exists(path) ? path : null) : MobaXterm.DefaultFile();

    /// <summary>Syncs now and then whenever the MobaXterm session file changes.</summary>
    void StartMobaSync()
    {
        mobaConfig = (data.Settings.MobaAutoImport, data.Settings.MobaPath);
        mobaWatcher?.Dispose();
        mobaWatcher = null;
        if (!data.Settings.MobaAutoImport || MobaFile() is not { } path) return;
        SyncMoba(report: false);
        mobaWatcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            SynchronizingObject = this,
        };
        // MobaXterm rewrites the file in several steps; sync once it settles.
        FileSystemEventHandler later = (_, _) =>
        {
            mobaDelay.Stop();
            mobaDelay.Start();
        };
        mobaWatcher.Changed += later;
        mobaWatcher.Created += later;
        mobaWatcher.Renamed += (s, e) => later(s, e);
        mobaWatcher.EnableRaisingEvents = true;
    }

    void SyncMoba(bool report)
    {
        mobaDelay.Stop();
        if (MobaFile() is not { } path)
        {
            if (report) home.Toast(Lang.T("MobaXterm session file not found."), "error");
            return;
        }
        try
        {
            var (sessions, _) = MobaXterm.Read(path);
            var (added, updated) = MobaSync.Run(data, sessions);
            if (added + updated > 0)
            {
                Store.Save();
                home.SendState();
            }
            if (added + updated > 0 || report)
                home.Toast(added + updated > 0 ? Lang.T("MobaXterm: {0} hosts added, {1} updated.", added, updated) : Lang.T("MobaXterm: no changes."), "ok");
        }
        catch (IOException)
        {
            mobaDelay.Start(); // MobaXterm is still writing the file
        }
        catch (Exception ex)
        {
            if (report) home.Toast("MobaXterm: " + ex.Message, "error");
        }
    }

    // ───────────────────────────── updates ─────────────────────────────

    bool updating;

    async Task CheckUpdatesAsync(bool report)
    {
        home.SendState(); // shows "checking"
        await Updater.CheckAsync();
        home.SendState();
        if (Updater.Available) home.Toast(Lang.T("Hostdeck {0} is available — Settings → Updates.", Updater.Latest!.Version), "ok");
        else if (report) home.Toast(Updater.Error ?? Lang.T("The latest version is installed ({0}).", Updater.Current), Updater.Error != null ? "error" : "ok");
    }

    /// <summary>Downloads the new MSI, then exits so msiexec can replace the files and start Hostdeck again.</summary>
    async void InstallUpdate()
    {
        if (updating || Updater.Latest is not { } release || !Updater.Available) return;
        updating = true;
        try
        {
            var msi = await Updater.DownloadAsync(release, percent =>
            {
                Updater.Progress = percent;
                home.SendState();
            });
            var question = data.Settings.RestoreTabs
                ? Lang.T("Hostdeck {0} is downloaded. Close Hostdeck and install it? The tabs will reopen after the restart.", release.Version)
                : Lang.T("Hostdeck {0} is downloaded. Close Hostdeck and install it? Open tabs will be closed.", release.Version);
            if (MessageBox.Show(this, question, Lang.T("Hostdeck — update"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            Updater.InstallAfterExit(msi);
            SaveTabs();
            SaveLayout();
            Vault.Lock();
            closingConfirmed = true;
            Close();
        }
        catch (Exception ex)
        {
            home.Toast(Lang.T("The update was not installed: {0}", ex.Message), "error");
        }
        finally
        {
            updating = false;
            Updater.Progress = null;
            if (!IsDisposed) home.SendState();
        }
    }

    // ───────────────────────────── tabs ─────────────────────────────

    async void OpenWinBox(Device device)
    {
        var exe = WinBoxWindows.FindExecutable(data.Settings.WinBoxPath);
        if (exe == null)
        {
            MessageBox.Show(this, Lang.T("WinBox not found. Set the path to WinBox.exe in the settings (Hosts tab → Settings)."), "Hostdeck",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // Without a known password WinBox opens its own login window with the address filled in.
        var login = await Credentials.ResolveAsync(device, data, this, ask: false, prompt: false);
        var user = login?.User is { Length: > 0 } u && login.Password != null ? u : null;
        AddTab(new WinBoxView(exe, device, user, user != null ? login!.Password : null), Theme.WinBox);
    }

    void CaptureWindows()
    {
        using var dlg = new CaptureDialog();
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        foreach (var w in dlg.Selected.ToList()) AddTab(new WinBoxView(w), Theme.WinBox);
    }

    void AddTerminal(TerminalView view, Color accent)
    {
        view.CommandRequested += Command;
        view.UserInput += OnTerminalInput;
        AddTab(view, accent);
        UpdateMultiExecMarks();
    }

    void AddTab(UserControl view, Color accent)
    {
        view.Dock = DockStyle.Fill;
        view.Visible = false;
        content.Controls.Add(view);
        ((ITabContent)view).Changed += UpdateTitle;
        ((ITabContent)view).Changed += sidebar.SendOpen;
        tabs.Add(new TabStrip.Tab((ITabContent)view, accent));
        sidebar.SendOpen();
    }

    void ShowSelected() => ShowSelected(activate: true);

    void ShowSelected(bool activate)
    {
        var selected = tabs.Selected;
        tabs.SnippetsAvailable = selected?.Content is TerminalView;
        List<TerminalView> tiles = multiExec && selected?.Content is TerminalView { MultiExecIncluded: true } ? Participants().ToList() : [];
        if (tiles.Count > 1) LayoutTiles(tiles);
        else if (selected != null)
        {
            selected.View.Dock = DockStyle.Fill;
            selected.View.Visible = true;
            selected.View.BringToFront();
        }
        // The new tab takes the focus before the old one is hidden: hiding the control that holds the focus
        // makes WinForms pass it to the next control in tab order (the sidebar), and that WebView2 takes it
        // asynchronously, sometimes after the new tab already has it, leaving the keyboard in the sidebar.
        // While a tab header is held, focusing a WebView2 page would steal the mouse capture and break the
        // drag, so such tabs are activated on release; an embedded WinBox takes the focus without the capture.
        if (activate && (!tabs.PointerDown || selected?.Content is WinBoxView)) selected?.Content.Activate();
        foreach (var t in tabs.Tabs)
        {
            if (t == selected || t.Content is TerminalView tv && tiles.Contains(tv)) continue;
            t.View.Visible = false;
            t.View.Dock = DockStyle.Fill;
        }
        UpdateTitle();
        sidebar?.SendPage(); // null while the constructor adds the hosts tab
    }

    /// <summary>MultiExec shows every included terminal at once, in a grid.</summary>
    void LayoutTiles(List<TerminalView> views)
    {
        var area = content.ClientRectangle;
        var cols = (int)Math.Ceiling(Math.Sqrt(views.Count));
        var rows = (int)Math.Ceiling(views.Count / (double)cols);
        var gap = LogicalToDeviceUnits(3);
        var w = (area.Width - gap * (cols - 1)) / cols;
        var h = (area.Height - gap * (rows - 1)) / rows;
        for (var i = 0; i < views.Count; i++)
        {
            var v = views[i];
            v.Dock = DockStyle.None;
            v.Bounds = new Rectangle(area.Left + i % cols * (w + gap), area.Top + i / cols * (h + gap), w, h);
            v.Visible = true;
        }
    }

    void UpdateTitle()
    {
        var selected = tabs.Selected;
        Text = selected == null || selected.Pinned ? $"Hostdeck {HomeView.Version}" : $"{selected.Content.Title} — Hostdeck";
    }

    async void CloseTab(TabStrip.Tab tab)
    {
        if (tab.Pinned) return;
        tabs.Remove(tab);
        tab.Content.Changed -= UpdateTitle;
        tab.Content.Changed -= sidebar.SendOpen;
        sidebar.SendOpen();
        if (tab.Content is TerminalView terminal)
        {
            terminal.UserInput -= OnTerminalInput;
            terminal.CommandRequested -= Command;
        }
        ShowSelected();
        await tab.Content.CloseAsync();
        content.Controls.Remove(tab.View);
        tab.View.Dispose();
    }

    void ShowTabMenu(TabStrip.Tab tab, Point screen)
    {
        if (tab.Pinned) return;
        var menu = DarkMenu();
        switch (tab.Content)
        {
            case SshView ssh:
                menu.Items.Add(Lang.T("Reconnect"), null, (_, _) => ssh.Restart());
                menu.Items.Add(Lang.T("Duplicate tab"), null, (_, _) => Open(ssh.Host, Protocol.Ssh));
                menu.Items.Add(Lang.T("Files (SFTP)"), null, (_, _) => Open(ssh.Host, Protocol.Sftp));
                menu.Items.Add(Lang.T("Open in WinBox"), null, (_, _) => OpenWinBox(ssh.Host));
                break;
            case BrowserView browser:
                menu.Items.Add(Lang.T("Refresh") + "\tF5", null, (_, _) => browser.Reload());
                menu.Items.Add(Lang.T("Open in browser"), null, (_, _) => WebPage.OpenUrl(browser.CurrentUrl));
                menu.Items.Add(Lang.T("Copy address"), null, (_, _) => WebPage.Copy(browser.CurrentUrl));
                menu.Items.Add(Lang.T("Duplicate tab"), null, (_, _) => OpenWeb(browser.Device, browser.CurrentUrl));
                menu.Items.Add(Lang.T("Open SSH"), null, (_, _) => Open(browser.Device, Protocol.Ssh));
                break;
            case SftpView sftp:
                menu.Items.Add(Lang.T("Reconnect"), null, (_, _) => sftp.Reconnect());
                menu.Items.Add(Lang.T("Open SSH"), null, (_, _) => Open(sftp.Device, Protocol.Ssh));
                menu.Items.Add(Lang.T("Duplicate tab"), null, (_, _) => Open(sftp.Device, Protocol.Sftp));
                break;
            case LocalShellView local:
                menu.Items.Add(Lang.T("Restart"), null, (_, _) => local.Restart());
                menu.Items.Add(Lang.T("Another tab"), null, (_, _) => OpenShell(local.Shell.Id));
                break;
            case TelnetView telnet:
                menu.Items.Add(Lang.T("Reconnect"), null, (_, _) => telnet.Restart());
                menu.Items.Add(Lang.T("Duplicate tab"), null, (_, _) => Open(telnet.Host, Protocol.Telnet));
                menu.Items.Add(Lang.T("Open SSH"), null, (_, _) => Open(telnet.Host, Protocol.Ssh));
                break;
            case SerialView serial:
                menu.Items.Add(Lang.T("Reopen port"), null, (_, _) => serial.Restart());
                menu.Items.Add(Lang.T("Send Break"), null, (_, _) => serial.SendBreak()).Enabled = serial.State == TabState.Connected;
                var speed = new ToolStripMenuItem(Lang.T("Baud rate"));
                foreach (var baud in SerialView.BaudRates)
                    speed.DropDownItems.Add(new ToolStripMenuItem(baud.ToString(), null, (_, _) => serial.SetBaudRate(baud))
                    {
                        Checked = serial.Host.BaudRate == baud,
                    });
                Theme.StyleDropDown(speed);
                menu.Items.Add(speed);
                break;
            case RdpView rdp:
                menu.Items.Add(Lang.T("Reconnect"), null, (_, _) => rdp.Reconnect());
                menu.Items.Add(Lang.T("Full screen"), null, (_, _) => rdp.FullScreen()).Enabled = rdp.State == TabState.Connected;
                menu.Items.Add(Lang.T("Duplicate tab"), null, (_, _) => Open(rdp.Device, Protocol.Rdp));
                break;
            case VncView vnc:
                menu.Items.Add(Lang.T("Reconnect"), null, (_, _) => vnc.Reconnect());
                menu.Items.Add(Lang.T("Send Ctrl+Alt+Del"), null, (_, _) => vnc.SendCtrlAltDel()).Enabled = vnc.State == TabState.Connected;
                var fit = new ToolStripMenuItem(Lang.T("Fit to window")) { Checked = vnc.FitsWindow, CheckOnClick = true };
                fit.CheckedChanged += (_, _) => vnc.FitToWindow(fit.Checked);
                menu.Items.Add(fit);
                menu.Items.Add(Lang.T("Duplicate tab"), null, (_, _) => Open(vnc.Device, Protocol.Vnc));
                break;
            case WinBoxView wb:
                if (wb.CanRestart && !wb.HasWindow) menu.Items.Add(Lang.T("Start WinBox again"), null, (_, _) => wb.Restart());
                if (wb.Device != null)
                {
                    menu.Items.Add(Lang.T("Duplicate tab"), null, (_, _) => OpenWinBox(wb.Device));
                    menu.Items.Add(Lang.T("Open SSH"), null, (_, _) => Open(wb.Device, Protocol.Ssh));
                }
                if (wb.HasWindow)
                    menu.Items.Add(Lang.T("Detach window"), null, (_, _) =>
                    {
                        wb.Detach();
                        tabs.Remove(tab);
                        content.Controls.Remove(wb);
                        wb.Dispose();
                        sidebar.SendOpen();
                    });
                break;
        }
        if (tab.Content is TerminalView terminal)
        {
            menu.Items.Add(new ToolStripSeparator());
            var logging = new ToolStripMenuItem(Lang.T("Log to file")) { Checked = terminal.LogPath != null, CheckOnClick = true };
            logging.CheckedChanged += (_, _) =>
            {
                if (logging.Checked) terminal.StartLog();
                else terminal.StopLog();
            };
            menu.Items.Add(logging);
            if (terminal.LogPath is { } logPath)
                menu.Items.Add(Lang.T("Open log file"), null, (_, _) => OpenPath(logPath));
            var snippets = new ToolStripMenuItem(Lang.T("Snippets") + "\tCtrl+Shift+S");
            foreach (var s in data.Snippets.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
                snippets.DropDownItems.Add(new ToolStripMenuItem(s.Name, null, (_, _) => terminal.SendSnippet(s))
                {
                    Enabled = terminal.State == TabState.Connected,
                    ToolTipText = s.Text.Length > 400 ? s.Text[..400] + "…" : s.Text,
                });
            if (data.Snippets.Count > 0) snippets.DropDownItems.Add(new ToolStripSeparator());
            snippets.DropDownItems.Add(data.Snippets.Count > 0 ? Lang.T("Edit snippets…") : Lang.T("Add snippet…"), null, (_, _) => Command("snippets"));
            Theme.StyleDropDown(snippets);
            snippets.DropDown.ShowItemToolTips = true;
            menu.Items.Add(snippets);
            var include = new ToolStripMenuItem(Lang.T("Include in MultiExec")) { Checked = terminal.MultiExecIncluded, CheckOnClick = true };
            include.CheckedChanged += (_, _) =>
            {
                terminal.MultiExecIncluded = include.Checked;
                UpdateMultiExecMarks();
                ShowSelected();
            };
            menu.Items.Add(include);
        }
        menu.Items.Add(new ToolStripSeparator());
        var index = tabs.Tabs.ToList().IndexOf(tab);
        menu.Items.Add(Lang.T("Move left") + "\tCtrl+Shift+PgUp", null, (_, _) => { tabs.Select(tab); tabs.MoveSelected(-1); })
            .Enabled = index > tabs.Tabs.Count(t => t.Pinned);
        menu.Items.Add(Lang.T("Move right") + "\tCtrl+Shift+PgDn", null, (_, _) => { tabs.Select(tab); tabs.MoveSelected(1); })
            .Enabled = index < tabs.Tabs.Count - 1;
        menu.Items.Add(Lang.T("Close") + "\tCtrl+F4", null, (_, _) => CloseTab(tab));
        menu.Items.Add(Lang.T("Close others"), null, (_, _) =>
        {
            foreach (var t in tabs.Tabs.Where(t => t != tab && !t.Pinned).ToList()) CloseTab(t);
        });
        menu.Show(screen);
    }

    void ShowNewTabMenu(Point screen)
    {
        var menu = DarkMenu();
        foreach (var shell in LocalShell.Available())
            menu.Items.Add(shell.Title, null, (_, _) => AddTerminal(new LocalShellView(shell, data), Theme.Shell));
        menu.Items.Add(new ToolStripSeparator());
        // Console cable: saved hosts for the port keep their speed, otherwise 9600 8N1.
        var com = new ToolStripMenuItem(Lang.T("Serial port"));
        var ports = Terminal.SerialPorts.List();
        foreach (var p in ports)
            com.DropDownItems.Add(p.Description.Length > 0 ? $"{p.Name}\t{p.Description}" : p.Name, null, (_, _) => QuickConnect(p.Name, Protocol.Serial));
        if (ports.Count == 0) com.DropDownItems.Add(new ToolStripMenuItem(Lang.T("No ports — connect a cable")) { Enabled = false });
        Theme.StyleDropDown(com);
        menu.Items.Add(com);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Lang.T("New host…") + "\tCtrl+N", null, (_, _) =>
        {
            tabs.Select(tabs.Tabs[0]);
            home.NewHost();
        });
        menu.Show(screen);
    }

    /// <summary>Opens a file or folder in its Windows program (a log in Notepad, a folder in Explorer).</summary>
    public static void OpenPath(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Hostdeck", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    static ContextMenuStrip DarkMenu()
    {
        var menu = new ContextMenuStrip { Renderer = Theme.Renderer, ForeColor = Theme.Text, BackColor = Theme.Panel, Padding = new Padding(4) };
        menu.Closed += (_, _) => menu.BeginInvoke(menu.Dispose);
        return menu;
    }

    // ───────────────────────────── MultiExec ─────────────────────────────

    IEnumerable<TerminalView> Participants() =>
        tabs.Tabs.Select(t => t.Content).OfType<TerminalView>().Where(v => v.MultiExecIncluded);

    void ToggleMultiExec()
    {
        multiExec = !multiExec;
        tabs.MultiExecOn = multiExec;
        UpdateMultiExecMarks();
        // Turning it on from the hosts page jumps to the first terminal so the grid is visible.
        if (multiExec && tabs.Selected?.Content is not TerminalView &&
            tabs.Tabs.FirstOrDefault(t => t.Content is TerminalView { MultiExecIncluded: true }) is { } first)
            tabs.Select(first);
        else
            ShowSelected();
        if (multiExec && Participants().Count() < 2)
            home.Toast(Lang.T("MultiExec is on: open several SSH or local terminals — input goes to all the checked ones."));
    }

    void UpdateMultiExecMarks()
    {
        foreach (var t in tabs.Tabs)
        {
            var terminal = t.Content as TerminalView;
            t.Broadcast = multiExec && terminal?.MultiExecIncluded == true;
            terminal?.ShowMultiExec(t.Broadcast);
        }
        tabs.Invalidate();
    }

    void OnTerminalInput(TerminalView source, byte[] bytes)
    {
        if (!multiExec || !source.MultiExecIncluded) return;
        foreach (var v in Participants())
            if (v != source) v.Inject(bytes);
    }

    // ───────────────────────────── import ─────────────────────────────

    async void ImportAddressBook()
    {
        var path = AddressBook.DefaultPath;
        if (!File.Exists(path))
        {
            using var ofd = new OpenFileDialog { Title = Lang.T("WinBox address book"), Filter = "Addresses.cdb|*.cdb|" + Lang.T("All files") + "|*.*" };
            if (ofd.ShowDialog(this) != DialogResult.OK) return;
            path = ofd.FileName;
        }
        List<AddressEntry> entries;
        try
        {
            entries = AddressBook.Read(path);
        }
        catch (Exception ex)
        {
            home.Toast(ex.Message, "error");
            return;
        }
        if (entries.Count == 0)
        {
            home.Toast(Lang.T("The WinBox address book has no entries."));
            return;
        }

        var existing = data.Devices.Select(d => d.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = entries
            .Select(e => new ImportRow(e, [e.Note ?? "", e.Group ?? "", e.Host, e.Login ?? ""], existing.Contains(Target.Parse(e.Host).Host)))
            .ToList();
        using var dlg = new ImportDialog(Lang.T("Import from the WinBox address book"), path, [Lang.T("Name"), Lang.T("Group"), Lang.T("Address"), Lang.T("User")], rows,
            Lang.T("Grey rows are addresses already in the list. Passwords go into the encrypted vault; identical logins with passwords become shared accounts."),
            passwordOption: Lang.T("Import saved passwords"));
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var secrets = new List<(Device, string, string)>();
        var added = 0;
        foreach (var e in dlg.Selected.Cast<AddressEntry>())
        {
            var (_, host, port) = Target.Parse(e.Host);
            var device = new Device
            {
                Host = host,
                WinBoxPort = port ?? 8291,
                Name = string.IsNullOrWhiteSpace(e.Note) ? "" : e.Note.Trim(),
                Group = e.Group?.Trim() ?? "",
                Kind = DeviceKind.MikroTik,
                User = e.Login ?? "",
            };
            data.Devices.Add(device);
            if (dlg.WithPasswords && !string.IsNullOrEmpty(e.Password)) secrets.Add((device, e.Login ?? "", e.Password));
            added++;
        }
        Store.Save();
        var message = Lang.T("Hosts imported: {0}.", added);
        if (secrets.Count > 0)
        {
            if (await VaultUi.EnsureUnlockedAsync(this, create: true))
            {
                Keychain.Absorb(data, secrets);
                message += " " + Lang.T("Passwords ({0}) moved to the vault.", secrets.Count);
            }
            else message += " " + Lang.T("Passwords not imported: the vault is not unlocked.");
        }
        home.SendState();
        home.Toast(message, "ok");
    }

    void ImportMobaXterm()
    {
        var path = MobaXterm.DefaultFile();
        while (true)
        {
            if (path == null)
            {
                using var ofd = new OpenFileDialog
                {
                    Title = Lang.T("MobaXterm sessions"),
                    Filter = "MobaXterm (MobaXterm.ini, *.mxtsessions)|*.ini;*.mxtsessions|" + Lang.T("All files") + "|*.*",
                };
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                path = ofd.FileName;
            }

            List<MobaSession> sessions;
            int skipped;
            try
            {
                (sessions, skipped) = MobaXterm.Read(path);
            }
            catch (Exception ex)
            {
                home.Toast(ex.Message, "error");
                return;
            }

            // Already present: the same session imported before, any host with this address (it can open
            // SSH/RDP/VNC too), or an earlier session with the same address, type and login.
            var known = data.Devices.Select(d => d.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var origins = data.Devices.Select(d => d.Origin).OfType<string>().ToHashSet();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<ImportRow>();
            foreach (var s in sessions)
            {
                var exists = origins.Contains(MobaSync.Key(s)) | known.Contains(s.Host) | !taken.Add($"{s.Host}|{s.Protocol}|{s.User}");
                var type = s.Protocol switch { Protocol.Rdp => "RDP", Protocol.Vnc => "VNC", Protocol.Telnet => "Telnet", _ => "SSH" };
                rows.Add(new ImportRow(s, [s.Name, s.Folder.Length > 0 ? s.Folder : "MobaXterm", type, s.Port > 0 ? $"{s.Host}:{s.Port}" : s.Host, s.User], exists));
            }

            var hint = Lang.T("Logins from the credentials saved in MobaXterm are filled in, passwords are not (they are encrypted with the MobaXterm master password): " +
                              "without a password the default account is used, or Hostdeck asks when connecting. " +
                              "Sessions without a folder go into the “MobaXterm” group. Grey rows are addresses that already exist.");
            if (skipped > 0) hint += " " + Lang.T("Sessions of other types skipped (SFTP, Serial…): {0}.", skipped);
            using var dlg = new ImportDialog(Lang.T("Import MobaXterm sessions"), path, [Lang.T("Name"), Lang.T("Folder"), Lang.T("Type"), Lang.T("Address"), Lang.T("User")], rows,
                hint, allowOtherFile: true);
            var result = dlg.ShowDialog(this);
            if (result == ImportDialog.OtherFile)
            {
                path = null;
                continue;
            }
            if (result != DialogResult.OK) return;

            var added = 0;
            foreach (var s in dlg.Selected.Cast<MobaSession>())
            {
                data.Devices.Add(MobaSync.ToDevice(s));
                data.Settings.IgnoredOrigins.Remove(MobaSync.Key(s));
                added++;
            }
            Store.Save();
            home.SendState();
            home.Toast(Lang.T("MobaXterm sessions imported: {0}.", added), "ok");
            return;
        }
    }

    /// <summary>A saved device for "user@host:port" when it matches, otherwise a temporary one (not added to the list).</summary>
    Device DeviceFor(string target, Protocol protocol, string? keyFile = null)
    {
        var (user, host, port) = Target.Parse(target);
        var known = data.Devices.FirstOrDefault(d => string.Equals(d.Host, host, StringComparison.OrdinalIgnoreCase) &&
                                                     (port == null || d.PortFor(protocol) == port));
        if (known != null && (user == null || user == known.User) && keyFile == null) return known;

        var device = new Device
        {
            Host = protocol == Protocol.Serial ? host.ToUpperInvariant() : host,
            User = user ?? known?.User ?? "",
            Name = known?.Name ?? "",
            KeyFile = keyFile ?? known?.KeyFile ?? "",
            CredentialId = user == null ? known?.CredentialId : null,
            Kind = known?.Kind ?? protocol switch
            {
                Protocol.WinBox => DeviceKind.MikroTik,
                Protocol.Rdp => DeviceKind.Windows,
                _ => DeviceKind.Other,
            },
        };
        if (known != null)
        {
            device.SerialFormat = known.SerialFormat;
            device.FlowControl = known.FlowControl;
            device.BaudRate = known.BaudRate;
        }
        if (port is int p) device.SetPort(protocol, p);
        return device;
    }

    // ───────────────────────────── shortcuts, args, shutdown ─────────────────────────────

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.Tab:
                tabs.SelectNext(1);
                return true;
            case Keys.Control | Keys.Shift | Keys.Tab:
            case Keys.Control | Keys.PageUp:
                tabs.SelectNext(-1);
                return true;
            case Keys.Control | Keys.PageDown:
                tabs.SelectNext(1);
                return true;
            case Keys.Control | Keys.Shift | Keys.PageUp:
                tabs.MoveSelected(-1);
                return true;
            case Keys.Control | Keys.Shift | Keys.PageDown:
                tabs.MoveSelected(1);
                return true;
            case Keys.Control | Keys.F4:
                Command("closeTab");
                return true;
            case Keys.Control | Keys.Shift | Keys.M:
                ToggleMultiExec();
                return true;
            case Keys.Control | Keys.Shift | Keys.T:
                OpenShell("");
                return true;
            case Keys.Control | Keys.F:
            case Keys.Control | Keys.L:
                if (sidebar.Visible) sidebar.FocusSearch();
                else
                {
                    tabs.Select(tabs.Tabs[0]);
                    home.FocusSearch();
                }
                return true;
            case Keys.Control | Keys.B:
                ToggleSidebar();
                return true;
            case Keys.Control | Keys.N:
                tabs.Select(tabs.Tabs[0]);
                home.NewHost();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>Hostdeck.exe [--ssh|--sftp|--winbox|--rdp|--vnc|--telnet user@host:port]… [--web host[:port]|URL]… [--serial COM3[:115200]]… [--key file] [--shell cmd|powershell|pwsh] [--capture]</summary>
    void HandleArgs()
    {
        string? key = null;
        for (var i = 0; i < startupArgs.Length; i++)
            if (startupArgs[i] == "--key" && i + 1 < startupArgs.Length) key = startupArgs[i + 1];

        for (var i = 0; i < startupArgs.Length; i++)
        {
            var a = startupArgs[i];
            if (a == "--capture")
            {
                foreach (var w in WinBoxWindows.Enumerate()) AddTab(new WinBoxView(w), Theme.WinBox);
                continue;
            }
            if (a == "--shell" && i + 1 < startupArgs.Length)
            {
                OpenShell(startupArgs[++i]);
                continue;
            }
            Protocol? protocol = a switch
            {
                "--ssh" => Protocol.Ssh,
                "--winbox" => Protocol.WinBox,
                "--rdp" => Protocol.Rdp,
                "--vnc" => Protocol.Vnc,
                "--telnet" => Protocol.Telnet,
                "--serial" => Protocol.Serial,
                "--sftp" => Protocol.Sftp,
                "--web" => Protocol.Web,
                _ => null,
            };
            if (protocol is not { } p || i + 1 >= startupArgs.Length) continue;
            if (p == Protocol.Web) QuickConnect(startupArgs[++i], p); // a full URL is allowed here
            else Open(DeviceFor(startupArgs[++i], p, p is Protocol.Ssh or Protocol.Sftp ? key : null), p);
        }
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (closingConfirmed || e.CloseReason == CloseReason.WindowsShutDown)
        {
            if (!closingConfirmed)
            {
                SaveTabs();
                SaveLayout();
            }
            base.OnFormClosing(e);
            return;
        }
        var sessions = tabs.Tabs.Where(t => !t.Pinned).ToList();
        var question = data.Settings.RestoreTabs
            ? Lang.T("Close Hostdeck? The tabs ({0}) will reopen at the next start; WinBox windows will be closed.", sessions.Count)
            : Lang.T("Close all tabs ({0})? WinBox windows will be closed too.", sessions.Count);
        if (sessions.Count > 0 &&
            MessageBox.Show(this, question, "Hostdeck", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
        {
            e.Cancel = true;
            return;
        }
        e.Cancel = true;
        SaveTabs();
        SaveLayout();
        await Task.WhenAll(sessions.Select(t => t.Content.CloseAsync()));
        Vault.Lock();
        closingConfirmed = true;
        Close();
    }

    /// <summary>Remembers the open tabs, in order, for <see cref="AppSettings.RestoreTabs"/>.</summary>
    void SaveTabs()
    {
        var list = new List<SavedTab>();
        foreach (var t in tabs.Tabs.Where(t => !t.Pinned))
        {
            var saved = t.Content switch
            {
                LocalShellView l => new SavedTab { Shell = l.Shell.Id },
                SshView v => ForDevice(v.Host, Protocol.Ssh),
                TelnetView v => ForDevice(v.Host, Protocol.Telnet),
                SerialView v => ForDevice(v.Host, Protocol.Serial),
                RdpView v => ForDevice(v.Device, Protocol.Rdp),
                VncView v => ForDevice(v.Device, Protocol.Vnc),
                SftpView v => ForDevice(v.Device, Protocol.Sftp),
                BrowserView v => ForDevice(v.Device, Protocol.Web),
                WinBoxView { Device: { } d } => ForDevice(d, Protocol.WinBox),
                _ => null, // captured WinBox windows belong to their own process
            };
            if (saved == null) continue;
            saved.Selected = t == tabs.Selected;
            list.Add(saved);
        }
        data.Settings.LastTabs = list;
    }

    SavedTab ForDevice(Device d, Protocol protocol)
    {
        if (data.Devices.Contains(d)) return new SavedTab { Protocol = protocol, DeviceId = d.Id };
        var host = d.Host.Contains(':') ? $"[{d.Host}]" : d.Host;
        var user = d.User.Length > 0 && protocol != Protocol.Serial ? d.User + "@" : "";
        return new SavedTab { Protocol = protocol, Target = $"{user}{host}:{d.PortFor(protocol)}" };
    }

    /// <summary>Reopens the tabs of the last session; false when there was nothing to reopen.</summary>
    bool RestoreTabs()
    {
        if (!data.Settings.RestoreTabs) return false;
        TabStrip.Tab? selected = null;
        var opened = 0;
        foreach (var s in data.Settings.LastTabs)
        {
            var count = tabs.Tabs.Count;
            if (s.Shell != null) OpenShell(s.Shell);
            // A host deleted since then is skipped.
            else if (s.DeviceId != null && data.Devices.Find(d => d.Id == s.DeviceId) is { } device) Open(device, s.Protocol);
            else if (s.Target != null) Open(DeviceFor(s.Target, s.Protocol), s.Protocol);
            else continue;
            opened++;
            // WinBox tabs appear a moment later (after the vault), so they cannot be selected here.
            if (s.Selected && tabs.Tabs.Count > count) selected = tabs.Tabs[^1];
        }
        if (selected != null) tabs.Select(selected);
        return opened > 0;
    }

    void SaveLayout()
    {
        var s = data.Settings;
        s.WindowMaximized = WindowState == FormWindowState.Maximized;
        s.WindowBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        try { Store.Save(); } catch { }
    }
}
