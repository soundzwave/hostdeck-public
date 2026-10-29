using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Hostdeck.UI;

/// <summary>
/// A device's web interface (FortiGate, Aruba, switch web UIs, WebFig) in a tab. It runs in its own
/// WebView2 profile, apart from the app's pages; a certificate Windows does not trust (self-signed, as on
/// most network gear) is trusted per fingerprint like an SSH host key; HTTP basic authentication uses the
/// host's saved login.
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
    readonly string startUrl;
    /// <summary>Hosts whose untrusted certificate was accepted by fingerprint in this tab.</summary>
    readonly HashSet<string> pinned = new(StringComparer.OrdinalIgnoreCase);
    int loginAttempts;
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
        failure.Click += (_, _) => web.CoreWebView2?.Navigate(lastUrl);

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
        s.IsBuiltInErrorPageEnabled = false; // our own message instead, in the UI language and with the reason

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
        web.CoreWebView2.ProcessFailed += (_, a) =>
        {
            if (a.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                core.Reload();
        };
        web.KeyDown += OnAcceleratorKey;
        core.Navigate(startUrl);
    }

    void Go(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (!text.Contains("://")) text = "https://" + text;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            web.CoreWebView2?.Navigate(uri.AbsoluteUri);
            web.Focus();
        }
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

    /// <summary>What is wrong with the certificate; completes "the certificate …" in <see cref="Ask"/>.</summary>
    static string Reason(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => Lang.T("is issued to a different name"),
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
                var key = $"https://{uri.Host}:{uri.Port}";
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
        var where = $"{uri.Host}:{uri.Port}";
        var details = Lang.T("Issued to:  {0}\nIssued by:  {1}\nValid:  {2} — {3}", certificate.Subject, certificate.Issuer,
                          certificate.ValidFrom.ToString("yyyy-MM-dd"), certificate.ValidTo.ToString("yyyy-MM-dd")) + "\n";
        if (known != null)
            return MessageBox.Show(FindForm(),
                Lang.T("The certificate of {0} has changed!\n\nWas:   {1}\nNow:   {2}\n\n{3}\nThis happens after a firmware update, a reset or a replacement of the device, but it can also mean spoofing (MITM).\nTrust the new certificate?",
                    where, known, value, details),
                Lang.T("Hostdeck — certificate changed"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        return MessageBox.Show(FindForm(),
            Lang.T("{0}: the certificate {1}. This is common for routers and switches.\n\n{2}\n{3}\n\nTrust this certificate? Its fingerprint will be remembered (see “Known hosts”); if it changes, Hostdeck will warn you.",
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
        }
        base.Dispose(disposing);
    }
}
