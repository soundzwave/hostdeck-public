using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Hostdeck.UI;

/// <summary>
/// Session tree to the left of the tabs (web/sidebar.*), visible on every tab like MobaXterm's
/// sessions panel. Editing opens in the hosts tab; shared actions are handled by <see cref="HomeView"/>.
/// </summary>
sealed class SidebarView : UserControl
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Strip };
    readonly AppData data;
    readonly HomeView home;
    readonly IShell shell;
    bool ready;

    /// <summary>Device id → state of its best open tab (Connected, Starting, Closed).</summary>
    public Func<IReadOnlyDictionary<string, string>> OpenSessions { get; set; } = () => new Dictionary<string, string>();
    public Func<bool> HomeActive { get; set; } = () => true;

    public SidebarView(AppData data, HomeView home, IShell shell)
    {
        this.data = data;
        this.home = home;
        this.shell = shell;
        BackColor = Theme.Strip;
        Controls.Add(web);
        home.DataChanged += SendState;
        home.PageChanged += SendPage;
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await WebPage.InitAsync(web, this, "sidebar.html", OnMessage, () => ready = false);
    }

    void Post(object message)
    {
        if (ready && !IsDisposed) WebPage.Post(web, message);
    }

    public void SendState() => Post(new
    {
        t = "state",
        version = HomeView.Version,
        devices = HomeView.DeviceDtos(data),
        folders = data.Folders,
        shells = HomeView.ShellDtos(),
        vault = home.VaultDto(),
        open = OpenSessions(),
        page = home.Page,
        home = HomeActive(),
        counts = new { credentials = data.Credentials.Count },
        animations = data.Settings.Animations,
        update = HomeView.UpdateDto(data),
    });

    public void SendOpen() => Post(new { t = "open", open = OpenSessions() });
    public void SendPage() => Post(new { t = "page", name = home.Page, home = HomeActive() });

    public void FocusSearch()
    {
        web.Focus();
        Post(new { t = "focusSearch" });
    }

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var m = JsonNode.Parse(e.WebMessageAsJson);
        string? Str(string name) => m?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        switch (Str("t"))
        {
            case "ready":
                ready = true;
                SendState();
                break;
            case "edit":
                shell.ShowHome();
                home.EditHost(Str("id") ?? "", m?["duplicate"] is JsonValue dup && dup.TryGetValue<bool>(out var d) && d);
                break;
            case "newHost":
                shell.ShowHome();
                home.NewHost(Str("group") ?? "");
                break;
            case "page":
                shell.ShowHome();
                home.Go(Str("name") ?? "hosts");
                break;
            default:
                await home.HandleAsync(m);
                break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            home.DataChanged -= SendState;
            home.PageChanged -= SendPage;
            web.Dispose();
        }
        base.Dispose(disposing);
    }
}
