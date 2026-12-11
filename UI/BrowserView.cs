using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Hostdeck.UI;

/// <summary>
/// A device's web interface (FortiGate, Aruba, switch web UIs, WebFig) in a tab. It runs in its own
/// WebView2 profile, apart from the app's pages; a certificate Windows does not trust (self-signed, as on
/// most network gear) is trusted per fingerprint like an SSH host key; HTTP basic authentication and
/// sign-in forms on the host's own address get the host's saved login.
/// </summary>
sealed class BrowserView : UserControl, ITabContent
{
    static readonly string IconFont =
        FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Back };
    readonly Panel bar = new() { Dock = DockStyle.Top, BackColor = Theme.Panel };
    readonly Panel field = new() { Dock = DockStyle.Fill, BackColor = Theme.Input };
    readonly TextBox address = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Theme.Input, ForeColor = Theme.Text,
        Font = new Font("Segoe UI", 9.75F),
    };
    readonly Label security = new() { Dock = DockStyle.Left, Width = 26, TextAlign = ContentAlignment.MiddleCenter, BackColor = Theme.Input };
    /// <summary>Why the page did not open, over the empty browser; a click tries again.</summary>
    readonly Label failure = new()
    {
        Dock = DockStyle.Fill, Visible = false, TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand,
        BackColor = Theme.Back, ForeColor = Theme.TextDim, Font = new Font("Segoe UI", 10.5F),
    };
    string lastUrl;
    readonly ToolTip tips = new();
    readonly Button back, forward, reload, external;
    readonly AppData data;
    string startUrl;
    /// <summary>
    /// The tunnel through the host's jump host: the page is loaded from its local port (127.0.0.1:port), and
    /// certificates are remembered under the device's own address.
    /// </summary>
    JumpLease? via;
    /// <summary>Hosts whose untrusted certificate was accepted by fingerprint in this tab.</summary>
    readonly HashSet<string> pinned = new(StringComparer.OrdinalIgnoreCase);
    int loginAttempts;
    /// <summary>The host has no saved login for sign-in forms (or the vault stayed locked): not asked again in this tab.</summary>
    bool noFormLogin;
    bool filling;
    bool loading;
    /// <summary>This navigation was stopped because its certificate was refused (WebView2 reports only an aborted connection).</summary>
    string? refusedCertificate;

    public Device Device { get; }
    Device? ITabContent.Device => Device;
    public string Title => Device.Title;
    public TabState State { get; private set; } = TabState.Starting;
    public event Action? Changed;
    /// <summary>App shortcuts pressed in the page: nextTab, prevTab, closeTab, moveTabLeft/Right, newShell.</summary>
    public event Action<string>? CommandRequested;

    public BrowserView(Device device, AppData data, string? url = null)
    {
        Device = device;
        this.data = data;
        startUrl = url ?? device.WebUrl;
        lastUrl = startUrl;
        BackColor = Theme.Back;
        failure.Click += (_, _) => Open(lastUrl);

        back = IconButton("", Lang.T("Back (Alt+←)"), (_, _) => web.CoreWebView2?.GoBack());
        forward = IconButton("", Lang.T("Forward (Alt+→)"), (_, _) => web.CoreWebView2?.GoForward());
        reload = IconButton("", Lang.T("Reload (F5)"), (_, _) =>
        {
            if (loading) web.CoreWebView2?.Stop();
            else web.CoreWebView2?.Reload();
        });
        external = IconButton("", Lang.T("Open in browser"), (_, _) => WebPage.OpenUrl(CurrentUrl));
        external.Dock = DockStyle.Right;
        security.Font = new Font(IconFont, 9.5F);

        field.Controls.Add(address);
        field.Controls.Add(security);
        bar.Controls.Add(field);
        bar.Controls.Add(external);
        bar.Controls.Add(reload);
        bar.Controls.Add(forward);
        bar.Controls.Add(back);
        Controls.Add(failure);
        Controls.Add(web);
        Controls.Add(bar);

        address.Text = startUrl;
        address.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                Go(address.Text);
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                address.Text = web.Source?.ToString() ?? startUrl;
                web.Focus();
            }
        };
        address.GotFocus += (_, _) => BeginInvoke(address.SelectAll);
    }

    Button IconButton(string glyph, string tip, EventHandler click)
    {
        var b = new Button
        {
            Text = glyph, Font = new Font(IconFont, 10F), Dock = DockStyle.Left, FlatStyle = FlatStyle.Flat,
            ForeColor = Theme.TextDim, BackColor = Theme.Panel, TabStop = false, UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Theme.Hover;
        b.Click += click;
        tips.SetToolTip(b, tip);
        return b;
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        bar.Height = LogicalToDeviceUnits(38);
        bar.Padding = new Padding(LogicalToDeviceUnits(6), LogicalToDeviceUnits(5), LogicalToDeviceUnits(6), LogicalToDeviceUnits(5));
        field.Padding = new Padding(0, LogicalToDeviceUnits(5), LogicalToDeviceUnits(8), 0);
        foreach (var b in new[] { back, forward, reload, external }) b.Width = LogicalToDeviceUnits(34);
        security.Width = LogicalToDeviceUnits(28);
        UpdateBar();

        try
        {
            var environment = await WebPage.EnvironmentAsync();
            // Devices get their own profile: their cookies and logins stay apart from the app's pages.
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "devices";
            await web.EnsureCoreWebView2Async(environment, options);
        }
        catch (Exception ex)
        {
            Controls.Remove(web);
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleCenter,
                Text = Lang.T("WebView2 could not start (Microsoft Edge WebView2 Runtime is required).") + "\n\n" + ex.Message,
            });
            return;
        }

        var core = web.CoreWebView2;
        var s = core.Settings;
        s.IsPasswordAutosaveEnabled = false; // passwords belong in the vault, not in the browser profile
        s.IsGeneralAutofillEnabled = false;
        s.IsStatusBarEnabled = true;
        s.AreDevToolsEnabled = true;
        s.IsBuiltInErrorPageEnabled = false; // our own message instead, in the app's language and with the reason

        core.NavigationStarting += (_, a) =>
        {
            if (!(a.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || a.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                a.Cancel = true;
                return;
            }
            loginAttempts = 0;
            loading = true;
            refusedCertificate = null;
            if (!a.IsRedirected) lastUrl = a.Uri;
            failure.Visible = false;
            SetState(TabState.Starting);
            UpdateBar();
        };
        core.NavigationCompleted += (_, a) =>
        {
            loading = false;
            var failed = !a.IsSuccess && a.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled;
            SetState(failed ? TabState.Closed : TabState.Connected);
            if (failed)
            {
                var reason = refusedCertificate ?? Failure(a.WebErrorStatus);
                failure.Text = Lang.T("Could not open: {0}\n\n{1}\n\nClick to try again", lastUrl, reason);
                failure.Visible = true;
                failure.BringToFront();
                if (refusedCertificate == null && via != null) ExplainTunnel(via, lastUrl);
            }
            UpdateBar();
        };
        core.SourceChanged += (_, _) => UpdateBar();
        core.HistoryChanged += (_, _) => UpdateBar();
        // Pop-up windows of a web UI open here instead of a bare browser window.
        core.NewWindowRequested += (_, a) =>
        {
            a.Handled = true;
            core.Navigate(a.Uri);
        };
        core.ServerCertificateErrorDetected += OnCertificateError;
        core.BasicAuthenticationRequested += OnBasicAuthentication;
        if (typeof(WebPage).Assembly.GetManifestResourceStream("web/autofill.js") is { } autofill)
            using (var reader = new StreamReader(autofill))
                await core.AddScriptToExecuteOnDocumentCreatedAsync(reader.ReadToEnd());
        core.WebMessageReceived += OnLoginForm;
        web.CoreWebView2.ProcessFailed += (_, a) =>
        {
            if (a.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                core.Reload();
        };
        web.KeyDown += OnAcceleratorKey;

        if (Jump.Of(Device, data) is { } jump && Uri.TryCreate(startUrl, UriKind.Absolute, out var start) &&
            string.Equals(start.Host.Trim('[', ']'), Device.Host, StringComparison.OrdinalIgnoreCase))
        {
            failure.Text = Lang.T("Connecting to {0} via {1}…", Device.Host, jump.Title);
            failure.Visible = true;
            failure.BringToFront();
            try
            {
                via = await Jump.ForwardAsync(Device, start.Port, data, this, (text, _) => failure.Text = text);
            }
            catch (JumpException ex)
            {
                failure.Text = ex.Message + "\n\n" + Lang.T("Click to try again");
                SetState(TabState.Closed);
                return;
            }
            if (IsDisposed)
            {
                via.Dispose();
                return;
            }
            startUrl = lastUrl = new UriBuilder(start) { Host = via.Host, Port = via.Port }.Uri.AbsoluteUri;
            address.Text = startUrl;
        }
        Open(startUrl);
    }

    /// <summary>
    /// Opens an address in the tab. One WebView2 refuses (a typo in the host's address: a space, a pasted
    /// "https://") is shown over the page instead of being thrown. False when the address was refused.
    /// </summary>
    bool Open(string url)
    {
        if (web.CoreWebView2 is not { } core) return false;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            try
            {
                core.Navigate(uri.AbsoluteUri);
                return true;
            }
            catch (ArgumentException) { }
        lastUrl = url;
        failure.Text = Lang.T("Invalid address: {0}\n\nCorrect it in the address bar or in the host's settings.", url);
        failure.Visible = true;
        failure.BringToFront();
        SetState(TabState.Closed);
        UpdateBar();
        return false;
    }

    /// <summary>The page did not load through a tunnel: if the jump host is to blame, say so instead.</summary>
    async void ExplainTunnel(JumpLease lease, string url)
    {
        // State, not failure.Visible: Visible is false while the whole tab is in the background.
        if (await Jump.DiagnoseAsync(lease) is { } refused && via == lease && State == TabState.Closed && lastUrl == url)
            failure.Text = Lang.T("Could not open: {0}\n\n{1}\n\nClick to try again", url, refused);
    }

    /// <summary>"host:port" of a page's address; the tunnel's local port stands for the device's address and port.</summary>
    string Where(Uri uri) =>
        via != null && uri.Host == via.Host && uri.Port == via.Port ? $"{Device.Host}:{Device.WebPort}" : $"{uri.Host}:{uri.Port}";

    void Go(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (!text.Contains("://")) text = "https://" + text;
        if (Open(text)) web.Focus();
    }

    void UpdateBar()
    {
        var core = web.CoreWebView2;
        back.Enabled = core?.CanGoBack == true;
        forward.Enabled = core?.CanGoForward == true;
        reload.Text = loading ? "" : "";
        tips.SetToolTip(reload, loading ? Lang.T("Stop") : Lang.T("Reload (F5)"));
        var url = web.Source?.ToString() is { } source && source.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !failure.Visible ? source : lastUrl;
        if (!address.Focused) address.Text = url;

        var uri = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u : null;
        if (failure.Visible)
        {
            security.Text = ""; // warning
            security.ForeColor = Theme.Bad;
            tips.SetToolTip(security, Lang.T("The page did not open."));
        }
        else if (uri?.Scheme != "https")
        {
            security.Text = ""; // globe
            security.ForeColor = Theme.TextDim;
            tips.SetToolTip(security, Lang.T("Not encrypted (http): the login and password are sent in plain text."));
        }
        else if (pinned.Contains($"{uri.Host}:{uri.Port}"))
        {
            security.Text = ""; // lock
            security.ForeColor = Theme.Busy;
            tips.SetToolTip(security, Lang.T("Self-signed certificate, trusted by its fingerprint (see “Known hosts”)."));
        }
        else
        {
            security.Text = "";
            security.ForeColor = Theme.Ssh;
            tips.SetToolTip(security, Lang.T("Certificate verified by Windows."));
        }
    }

    void SetState(TabState state)
    {
        if (State == state) return;
        State = state;
        Changed?.Invoke();
    }

    // ───────────────────────────── certificates ─────────────────────────────

    static string Fingerprint(CoreWebView2Certificate certificate)
    {
        using var x509 = X509Certificate2.CreateFromPem(certificate.ToPemEncoding());
        return string.Join(":", Convert.ToHexString(x509.GetCertHash(HashAlgorithmName.SHA256)).Chunk(2).Select(c => new string(c)));
    }

    static string Failure(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.CannotConnect or CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.ConnectionReset =>
            Lang.T("The device does not accept connections on this port (the web interface is off or uses another port)."),
        CoreWebView2WebErrorStatus.HostNameNotResolved => Lang.T("Name not found in DNS."),
        CoreWebView2WebErrorStatus.Timeout or CoreWebView2WebErrorStatus.ServerUnreachable => Lang.T("The device does not respond."),
        CoreWebView2WebErrorStatus.Disconnected => Lang.T("No network."),
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or CoreWebView2WebErrorStatus.CertificateExpired or
            CoreWebView2WebErrorStatus.ClientCertificateContainsErrors or CoreWebView2WebErrorStatus.CertificateRevoked or
            CoreWebView2WebErrorStatus.CertificateIsInvalid => Lang.T("The device certificate was not accepted."),
        _ => Lang.T("Error: {0}.", status),
    };

    static string Reason(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => Lang.T("is issued for a different name"),
        CoreWebView2WebErrorStatus.CertificateExpired => Lang.T("has expired"),
        CoreWebView2WebErrorStatus.ClientCertificateContainsErrors => Lang.T("contains errors"),
        CoreWebView2WebErrorStatus.CertificateRevoked => Lang.T("has been revoked"),
        _ => Lang.T("is not signed by a trusted authority (self-signed)"),
    };

    /// <summary>
    /// Trust on first use, by SHA-256 fingerprint, kept with the SSH host keys ("https://host:port"):
    /// a new certificate is asked about once, a changed one is warned about like a changed host key.
    /// </summary>
    void OnCertificateError(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
    {
        var deferral = e.GetDeferral();
        // The dialog runs after the event returns; WebView2 waits for the deferral.
        BeginInvoke(() =>
        {
            try
            {
                var uri = new Uri(e.RequestUri);
                var key = $"https://{Where(uri)}";
                var value = "x509 SHA256:" + Fingerprint(e.ServerCertificate);
                var known = data.KnownHosts.GetValueOrDefault(key);
                var trust = known == value || Ask(uri, e.ServerCertificate, e.ErrorStatus, value, known);
                if (trust && known != value)
                {
                    data.KnownHosts[key] = value;
                    Store.Save();
                }
                if (trust) pinned.Add($"{uri.Host}:{uri.Port}");
                else refusedCertificate = known != null
                    ? Lang.T("The device certificate does not match the remembered one and was not accepted. If it was changed on purpose, open the page again and confirm the new one.")
                    : Lang.T("The device certificate was not accepted.");
                e.Action = trust ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow : CoreWebView2ServerCertificateErrorAction.Cancel;
            }
            catch
            {
                e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            }
            finally
            {
                deferral.Complete();
                UpdateBar();
            }
        });
    }

    bool Ask(Uri uri, CoreWebView2Certificate certificate, CoreWebView2WebErrorStatus status, string value, string? known)
    {
        var where = Where(uri);
        var details = Lang.T("Issued to:  {0}\nIssued by:  {1}\nValid:  {2:yyyy-MM-dd} — {3:yyyy-MM-dd}",
                          certificate.Subject, certificate.Issuer, certificate.ValidFrom, certificate.ValidTo) + "\n";
        if (known != null)
            return MessageBox.Show(FindForm(),
                Lang.T("The certificate of {0} has changed!\n\nOld:  {1}\nNew:  {2}\n\n{3}\n" +
                       "This happens after a firmware update, a reset or a replacement of the device, but it can also mean a man-in-the-middle attack (MITM).\n" +
                       "Trust the new certificate?", where, known, value, details),
                Lang.T("Hostdeck — certificate changed"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        return MessageBox.Show(FindForm(),
            Lang.T("{0}: the certificate {1}. This is common for routers and switches.\n\n{2}\n{3}\n\nTrust this certificate? " +
                   "Its fingerprint will be remembered (see “Known hosts”); if it changes, Hostdeck will warn you.",
                where, Reason(status), details, value),
            Lang.T("Hostdeck — device certificate"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1) == DialogResult.Yes;
    }

    // ───────────────────────────── login ─────────────────────────────

    /// <summary>HTTP basic authentication (older switches, printers): the host's saved login, then a prompt that can save it.</summary>
    async void OnBasicAuthentication(object? sender, CoreWebView2BasicAuthenticationRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            loginAttempts++;
            if (loginAttempts > 3)
            {
                e.Cancel = true;
                return;
            }
            // The first time the saved login is used as is; after a refusal the user is asked.
            var login = await Credentials.ResolveAsync(Device, data, FindForm(), ask: loginAttempts > 1);
            if (login?.User is not { Length: > 0 } user || login.Password == null)
            {
                e.Cancel = true;
                return;
            }
            e.Response.UserName = user;
            e.Response.Password = login.Password;
        }
        catch
        {
            e.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// A sign-in form in the page (web/autofill.js): it gets the host's saved login, without asking — only a
    /// saved host, and only on its own address or its tunnel, so a page that sent the tab elsewhere gets nothing.
    /// </summary>
    async void OnLoginForm(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var core = web.CoreWebView2;
        if (core == null || noFormLogin || filling || !data.Devices.Contains(Device) || !IsDeviceAddress(e.Source)) return;
        try
        {
            if (JsonNode.Parse(e.WebMessageAsJson)?["t"]?.GetValue<string>() != "login-form") return;
        }
        catch (Exception)
        {
            return;
        }
        filling = true;
        try
        {
            var login = await Credentials.ResolveAsync(Device, data, FindForm(), ask: false, prompt: false);
            if (login?.User is not { Length: > 0 } user || login.Password == null)
            {
                noFormLogin = true;
                return;
            }
            if (IsDisposed || web.CoreWebView2 != core || core.Source != e.Source) return; // the page changed meanwhile
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { t = "fill", user, password = login.Password }));
        }
        finally
        {
            filling = false;
        }
    }

    /// <summary>The host's own page: its address (any port), or the tunnel's local port.</summary>
    bool IsDeviceAddress(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        (via != null
            ? uri.Host == via.Host && uri.Port == via.Port
            : string.Equals(uri.Host.Trim('[', ']'), Device.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase));

    // ───────────────────────────── keys ─────────────────────────────

    /// <summary>
    /// The app's tab shortcuts work inside the page too. The WinForms WebView2 raises KeyDown for the
    /// browser's accelerator keys (Ctrl/Alt combinations, F-keys) before the page gets them.
    /// </summary>
    void OnAcceleratorKey(object? sender, KeyEventArgs e)
    {
        string? command = (e.Control, e.Shift, e.KeyCode) switch
        {
            (true, false, Keys.Tab) or (true, false, Keys.PageDown) => "nextTab",
            (true, true, Keys.Tab) or (true, false, Keys.PageUp) => "prevTab",
            (true, true, Keys.PageUp) => "moveTabLeft",
            (true, true, Keys.PageDown) => "moveTabRight",
            (true, false, Keys.F4) => "closeTab",
            (true, true, Keys.T) => "newShell",
            _ => null,
        };
        if (command == null) return;
        e.Handled = true;
        BeginInvoke(() => CommandRequested?.Invoke(command));
    }

    // ───────────────────────────── tab ─────────────────────────────

    public void Reload() => web.CoreWebView2?.Reload();

    public string CurrentUrl => failure.Visible ? lastUrl : web.Source?.ToString() ?? startUrl;

    public void Activate() => web.Focus();

    public Task CloseAsync()
    {
        SetState(TabState.Closed);
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tips.Dispose();
            web.Dispose();
            via?.Dispose();
        }
        base.Dispose(disposing);
    }
}
