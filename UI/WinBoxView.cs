using System.Diagnostics;
using Hostdeck.WinBox;

namespace Hostdeck.UI;

/// <summary>
/// Hosts a WinBox top-level window as a child of this tab (SetParent). WinBox replaces its window
/// a few times (login → session, session → login after disconnect), so a timer keeps following
/// the process and re-embeds whatever main window it shows next.
/// </summary>
sealed class WinBoxView : UserControl, ITabContent
{
    static readonly List<WinBoxView> Live = new();

    readonly EmbedHost host = new() { Dock = DockStyle.Fill };
    readonly Panel overlay = new() { Dock = DockStyle.Fill, BackColor = Theme.Back };
    readonly Label message = new() { AutoSize = false, TextAlign = ContentAlignment.BottomCenter, ForeColor = Theme.Text };
    readonly FlowLayoutPanel actions = new() { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 300 };

    readonly string? exe;
    readonly string? user;
    readonly string? password;
    readonly AppData? data;
    /// <summary>The tunnel through the host's jump host; WinBox connects to its local port.</summary>
    JumpLease? via;
    Process? process;
    int pid;
    DateTime startedAt;
    IntPtr hwnd;
    readonly IntPtr captured;
    long savedStyle, savedExStyle;
    string title;
    bool closing;

    public Device? Device { get; }
    public string Title => title;
    public TabState State { get; private set; } = TabState.Starting;
    public event Action? Changed;
    public bool CanRestart => Device != null && exe != null;
    public bool HasWindow => hwnd != IntPtr.Zero;

    /// <summary>Starts WinBox for a device.</summary>
    public WinBoxView(string exe, Device device, string? user, string? password, AppData data) : this()
    {
        this.exe = exe;
        this.user = user;
        this.password = password;
        this.data = data;
        Device = device;
        title = device.Title;
    }

    /// <summary>Takes over a WinBox window that is already open.</summary>
    public WinBoxView(WinBoxWindow window) : this()
    {
        pid = window.Pid;
        title = TitleFrom(window.Title) ?? "WinBox";
        captured = window.Hwnd;
    }

    WinBoxView()
    {
        title = "WinBox";
        BackColor = Theme.Back;
        message.Font = new Font("Segoe UI", 10f);
        overlay.Controls.Add(actions);
        overlay.Controls.Add(message);
        overlay.Resize += (_, _) => LayoutOverlay();
        Controls.Add(overlay);
        Controls.Add(host);
        host.Resize += (_, _) => FitWindow();
        host.Destroying += () => Release(show: true);
        timer.Tick += (_, _) => Tick();
        Live.Add(this);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (captured != IntPtr.Zero && Native.IsWindow(captured)) Embed(captured);
        else if (exe != null && Device != null) Start();
        timer.Start();
    }

    public async void Start()
    {
        if (exe == null || Device == null) return;
        var address = Device.WinBoxAddress;
        DisposeTunnel();
        if (data != null && Jump.Of(Device, data) is { } jump)
        {
            ShowOverlay(Lang.T("Connecting to {0} via {1}…", Device.Host, jump.Title));
            SetState(TabState.Starting);
            try
            {
                via = await Jump.ForwardAsync(Device, Device.WinBoxPort > 0 ? Device.WinBoxPort : 8291, data, this, (text, _) => ShowOverlay(text));
            }
            catch (JumpException ex)
            {
                ShowOverlay(ex.Message, restart: true);
                SetState(TabState.Closed);
                return;
            }
            if (closing || IsDisposed)
            {
                DisposeTunnel();
                return;
            }
            address = $"{via.Host}:{via.Port}";
        }
        try
        {
            process = WinBoxWindows.Launch(exe, address, user, password);
            pid = process.Id;
            startedAt = DateTime.Now;
            ShowOverlay(via != null
                ? Lang.T("Starting WinBox → {0} via {1}…", Device.WinBoxAddress, via.Via.Title)
                : Lang.T("Starting WinBox → {0}…", Device.WinBoxAddress));
            SetState(TabState.Starting);
        }
        catch (Exception ex)
        {
            ShowOverlay(Lang.T("Could not start WinBox:\n{0}", ex.Message), restart: true);
            SetState(TabState.Closed);
        }
    }

    public void Restart()
    {
        if (hwnd != IntPtr.Zero) return;
        Start();
    }

    void Tick()
    {
        if (closing) return;
        if (hwnd != IntPtr.Zero)
        {
            if (!Native.IsWindow(hwnd))
            {
                hwnd = IntPtr.Zero;
            }
            else if ((Native.GetStyle(hwnd, Native.GWL_STYLE) & Native.WS_VISIBLE) == 0)
            {
                // WinBox hid this window (e.g. login window after the session opened): follow the replacement.
                var next = FindCandidate();
                if (next != null)
                {
                    Release(show: false);
                    Embed(next.Hwnd);
                }
                return;
            }
            else
            {
                var t = Native.GetText(hwnd);
                var newTitle = Device?.Title ?? TitleFrom(t) ?? title;
                if (newTitle != title)
                {
                    title = newTitle;
                    Changed?.Invoke();
                }
                return;
            }
        }

        var candidate = FindCandidate();
        if (candidate != null)
        {
            Embed(candidate.Hwnd);
            return;
        }

        if (State == TabState.Closed) return;
        var alive = IsAlive(pid);
        if (State == TabState.Starting && alive && DateTime.Now - startedAt < TimeSpan.FromSeconds(60)) return;
        ShowOverlay(alive ? Lang.T("WinBox window not found.") : Lang.T("WinBox is closed."), restart: CanRestart);
        SetState(TabState.Closed);
    }

    WinBoxWindow? FindCandidate()
    {
        if (pid == 0) return null;
        var windows = WinBoxWindows.Enumerate(pid);
        if (windows.Count == 0) return null;
        var host = Device?.Host;
        return windows
            .OrderByDescending(w => host != null && w.Title.Contains(host, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(w => w.Title.Contains('@'))
            .ThenByDescending(w => Native.GetRect(w.Hwnd) is var r ? r.Width * r.Height : 0)
            .First();
    }

    static bool IsAlive(int pid)
    {
        if (pid == 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    void Embed(IntPtr window)
    {
        hwnd = window;
        savedStyle = Native.GetStyle(window, Native.GWL_STYLE);
        savedExStyle = Native.GetStyle(window, Native.GWL_EXSTYLE);
        if ((savedStyle & (Native.WS_MAXIMIZE | Native.WS_MINIMIZE)) != 0) Native.ShowWindow(window, Native.SW_RESTORE);

        // The caption and borders stay: Qt (WinBox 4) caches its frame margins and would keep drawing
        // smaller than the window if they disappeared. Instead FitWindow pushes the frame outside the
        // host, where the parent clips it.
        var style = (savedStyle & ~(Native.WS_POPUP | Native.WS_MAXIMIZE | Native.WS_MINIMIZE)) | Native.WS_CHILD;
        Native.SetStyle(window, Native.GWL_STYLE, style);
        Native.SetStyle(window, Native.GWL_EXSTYLE, savedExStyle & ~Native.WS_EX_APPWINDOW);
        Native.SetParent(window, host.Handle);
        host.Embedded = window;
        Native.SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
        FitWindow(Native.SWP_SHOWWINDOW);

        overlay.Visible = false;
        var t = Device?.Title ?? TitleFrom(Native.GetText(window));
        if (t != null) title = t;
        SetState(TabState.Connected);
    }

    void FitWindow(uint extra = 0)
    {
        if (hwnd == IntPtr.Zero) return;
        var frame = Native.GetFrame(hwnd);
        Native.SetWindowPos(hwnd, IntPtr.Zero, -frame.Left, -frame.Top,
            host.ClientSize.Width + frame.Horizontal, host.ClientSize.Height + frame.Vertical,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS | extra);
    }

    /// <summary>Gives the window back to the desktop as a normal top-level window.</summary>
    void Release(bool show)
    {
        var window = hwnd;
        hwnd = IntPtr.Zero;
        host.Embedded = IntPtr.Zero;
        if (window == IntPtr.Zero || !Native.IsWindow(window)) return;

        var origin = host.IsHandleCreated ? host.PointToScreen(Point.Empty) : Point.Empty;
        var size = host.ClientSize;
        var visible = (Native.GetStyle(window, Native.GWL_STYLE) & Native.WS_VISIBLE) != 0;
        Native.SetParent(window, IntPtr.Zero);
        Native.SetStyle(window, Native.GWL_STYLE, savedStyle & ~(Native.WS_MAXIMIZE | Native.WS_MINIMIZE | Native.WS_VISIBLE));
        Native.SetStyle(window, Native.GWL_EXSTYLE, savedExStyle);
        Native.SetWindowPos(window, IntPtr.Zero, origin.X, origin.Y, Math.Max(size.Width, 640), Math.Max(size.Height, 480),
            Native.SWP_NOZORDER | Native.SWP_FRAMECHANGED | Native.SWP_ASYNCWINDOWPOS |
            (show && visible ? Native.SWP_SHOWWINDOW : Native.SWP_HIDEWINDOW));
    }

    /// <summary>"Pop out": returns the window to the desktop and closes the tab.</summary>
    public void Detach()
    {
        closing = true;
        timer.Stop();
        Release(show: true);
        SetState(TabState.Closed);
    }

    public async Task CloseAsync()
    {
        closing = true;
        timer.Stop();
        var window = hwnd;
        if (window != IntPtr.Zero && Native.IsWindow(window))
        {
            Native.PostMessage(window, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            for (var i = 0; i < 20 && Native.IsWindow(window); i++) await Task.Delay(100);
            // Still there (e.g. a confirmation is pending): hand it back to the desktop rather than lose it.
            if (Native.IsWindow(window)) Release(show: true);
            else hwnd = IntPtr.Zero;
        }

        // A WinBox we started may fall back to its login window after the session closes; close that too,
        // unless another tab still shows a window of the same process.
        if (process != null && IsAlive(pid) && !Live.Any(v => v != this && v.pid == pid && v.HasWindow))
            foreach (var w in WinBoxWindows.Enumerate(pid))
                Native.PostMessage(w.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        DisposeTunnel();
        SetState(TabState.Closed);
    }

    void DisposeTunnel()
    {
        via?.Dispose();
        via = null;
    }

    public void Activate()
    {
        if (hwnd == IntPtr.Zero) return;
        // Through the host: WinForms keeps it as the active control and gives the focus back to it after
        // Alt+Tab, and WinBox always gets a fresh WM_SETFOCUS, the only thing Qt re-reads its focus from.
        if (!host.Focus() && !ContainsFocus) Native.SetFocus(hwnd);
    }

    void SetState(TabState state)
    {
        if (State == state) return;
        State = state;
        Changed?.Invoke();
    }

    void ShowOverlay(string text, bool restart = false)
    {
        message.Text = text;
        actions.Controls.Clear();
        if (restart && CanRestart) actions.Controls.Add(MakeButton(Lang.T("Start again"), (_, _) => Restart()));
        overlay.Visible = true;
        overlay.BringToFront();
        LayoutOverlay();
    }

    static Button MakeButton(string text, EventHandler onClick)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Theme.Text,
            BackColor = Theme.Hover,
            Padding = new Padding(10, 3, 10, 3),
        };
        b.FlatAppearance.BorderColor = Theme.Border;
        b.Click += onClick;
        return b;
    }

    void LayoutOverlay()
    {
        var w = overlay.ClientSize.Width;
        var h = overlay.ClientSize.Height;
        message.SetBounds(0, 0, w, h / 2 - LogicalToDeviceUnits(8));
        actions.Location = new Point((w - actions.Width) / 2, h / 2 + LogicalToDeviceUnits(8));
    }

    static string? TitleFrom(string windowTitle)
    {
        var (h, identity) = WinBoxWindows.ParseTitle(windowTitle);
        if (!string.IsNullOrWhiteSpace(identity)) return identity;
        if (h != null) return h;
        var dash = windowTitle.IndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 ? windowTitle[..dash] : null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            Release(show: true);
            Live.Remove(this);
            process?.Dispose();
            DisposeTunnel();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// Panel that hands the embedded window back before its own handle goes away. It can take the focus, so
    /// WinForms remembers it as the active control instead of some WebView2 (the sidebar), and passes the
    /// focus straight on to the embedded window — also when that window is clicked, which WinBox itself
    /// doesn't do while it is embedded.
    /// </summary>
    sealed class EmbedHost : Panel
    {
        public event Action? Destroying;
        public IntPtr Embedded { get; set; }

        public EmbedHost()
        {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_DESTROY = 0x0002, WM_SETFOCUS = 0x0007, WM_PARENTNOTIFY = 0x0210;
            const int WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;
            if (m.Msg == WM_DESTROY) Destroying?.Invoke();
            base.WndProc(ref m);
            var embedded = Embedded != IntPtr.Zero && Native.IsWindow(Embedded) ? Embedded : IntPtr.Zero;
            if (embedded == IntPtr.Zero) return;
            if (m.Msg == WM_SETFOCUS)
                Native.SetFocus(embedded);
            else if (m.Msg == WM_PARENTNOTIFY && (int)(m.WParam & 0xFFFF) is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN && !ContainsFocus)
                Focus();
        }
    }
}
