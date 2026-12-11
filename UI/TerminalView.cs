using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Hostdeck.Terminal;

namespace Hostdeck.UI;

/// <summary>
/// xterm.js terminal tab. Subclasses provide the byte stream (SSH, local shell); this class does the
/// page, output batching, clipboard, reconnect on Enter and the MultiExec hooks.
/// </summary>
abstract class TerminalView : UserControl, ITabContent
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Back };
    readonly Label banner = new()
    {
        Dock = DockStyle.Top,
        Height = 22,
        Visible = false,
        BackColor = Theme.MultiExec,
        ForeColor = Color.Black,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(8, 0, 0, 0),
    };
    protected readonly AppData Data;
    readonly object outputLock = new();
    readonly MemoryStream pending = new();
    bool flushQueued;
    bool pageReady;
    bool started;
    int generation;
    protected uint Cols = 120, Rows = 32;

    public abstract string Title { get; }
    public virtual Device? Device => null;
    public TabState State { get; private set; } = TabState.Starting;
    public event Action? Changed;
    /// <summary>App shortcuts pressed inside the terminal: nextTab, prevTab, moveTabLeft/Right, closeTab, multiexec.</summary>
    public event Action<string>? CommandRequested;
    /// <summary>Bytes the user typed or pasted here; MultiExec repeats them in the other terminals.</summary>
    public event Action<TerminalView, byte[]>? UserInput;
    /// <summary>Takes part in MultiExec when it is on.</summary>
    public bool MultiExecIncluded { get; set; } = true;

    /// <summary>Text for "the connection ended" with the hint how to restart.</summary>
    protected virtual string EndedMessage => Lang.T("Connection closed. Press Enter to reconnect.");

    protected TerminalView(AppData data)
    {
        Data = data;
        BackColor = Theme.Back;
        banner.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold);
        Controls.Add(web);
        Controls.Add(banner);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await WebPage.InitAsync(web, this, "terminal.html", OnWebMessage, () => pageReady = false);
    }

    /// <summary>Starts connecting (or the process); called once the page is ready and on restart.</summary>
    protected abstract void Start();
    protected abstract void Write(byte[] bytes);
    protected abstract void ResizeTerminal(uint cols, uint rows);
    /// <summary>Drops the connection; must call <see cref="EndSessions"/> first.</summary>
    protected abstract Task StopAsync();

    protected void Post(object message) => WebPage.Post(web, message);

    protected void Info(string text, string level = "info")
    {
        Post(new { t = "info", text, level });
        log?.Note(text);
    }

    // ── session log ──
    volatile SessionLog? log;

    public string? LogPath => log?.FilePath;

    public static string DefaultLogFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Hostdeck", "Logs");

    /// <summary>Starts writing the output of this tab to a new file in the logs folder.</summary>
    public void StartLog()
    {
        if (log != null) return;
        try
        {
            var folder = Data.Settings.LogFolder is { Length: > 0 } f ? f : DefaultLogFolder;
            var l = new SessionLog(SessionLog.FileFor(folder, Title), Data.Settings.LogTimestamps);
            l.Note($"{Title} · {DateTime.Now:yyyy-MM-dd HH:mm:ss} · Hostdeck {HomeView.Version}");
            log = l;
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Post(new { t = "info", text = Lang.T("Could not start logging to file: {0}", ex.Message), level = "error" });
        }
    }

    public void StopLog()
    {
        var l = log;
        log = null;
        if (l == null) return;
        l.Note(Lang.T("logging stopped {0:HH:mm:ss}", DateTime.Now));
        l.Dispose();
        Changed?.Invoke();
    }

    void PostConfig(string type) => Post(new
    {
        t = type,
        fontFamily = Data.Settings.FontFamily,
        fontSize = Data.Settings.FontSize,
        scrollback = Data.Settings.Scrollback,
        copyOnSelect = Data.Settings.CopyOnSelect,
        background = Data.Settings.BackgroundConfig(),
        highlight = Data.Settings.HighlightConfig(),
        snippets = Data.Snippets.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(s => new { id = s.Id, name = s.Name, preview = s.Preview }),
        multiExec = banner.Visible,
    });

    public void ApplySettings()
    {
        if (pageReady) PostConfig("config");
        OnSettingsChanged();
    }

    /// <summary>Settings changed: subclasses update what they show besides the terminal.</summary>
    protected virtual void OnSettingsChanged() { }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        string Str(string name) => m.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
        uint Num(string name) => m.TryGetProperty(name, out var v) && v.TryGetUInt32(out var n) ? n : 0;

        switch (Str("t"))
        {
            case "loaded":
                PostConfig("init");
                break;
            case "ready":
                Cols = Math.Max(Num("cols"), 20);
                Rows = Math.Max(Num("rows"), 5);
                pageReady = true;
                if (!started)
                {
                    started = true;
                    if (Data.Settings.LogSessions) StartLog();
                    Start();
                }
                break;
            case "in":
                OnInput(Encoding.UTF8.GetBytes(Str("d")));
                break;
            case "bin":
                OnInput(Encoding.Latin1.GetBytes(Str("d")));
                break;
            case "resize":
                Cols = Math.Max(Num("cols"), 20);
                Rows = Math.Max(Num("rows"), 5);
                if (State == TabState.Connected) ResizeTerminal(Cols, Rows);
                break;
            case "copy":
                WebPage.Copy(Str("d"));
                break;
            case "paste":
                var clip = WebPage.ClipboardText();
                if (clip.Length > 0) Post(new { t = "paste", d = clip });
                break;
            case "cmd":
                CommandRequested?.Invoke(Str("c"));
                break;
            case "snippet":
                if (Data.Snippets.Find(s => s.Id == Str("id")) is { } snippet) SendSnippet(snippet);
                break;
            case "open":
                WebPage.OpenUrl(Str("url"));
                break;
        }
    }

    void OnInput(byte[] bytes)
    {
        if (State == TabState.Closed)
        {
            if (Array.IndexOf(bytes, (byte)'\r') >= 0) Start();
            return;
        }
        if (State != TabState.Connected) return;
        Write(bytes);
        UserInput?.Invoke(this, bytes);
    }

    /// <summary>
    /// Types a snippet: line by line with a short pause, so devices that read slowly (Cisco config mode) keep
    /// every character. Goes through the normal input path, so MultiExec repeats it in the other terminals.
    /// </summary>
    public async void SendSnippet(Snippet snippet)
    {
        if (State != TabState.Connected)
        {
            Info(Lang.T("Not connected — the snippet was not sent."), "error");
            return;
        }
        var lines = snippet.Text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 1 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var session = generation;
        for (var i = 0; i < lines.Count; i++)
        {
            if (session != generation || State != TabState.Connected) return; // reconnected or closed meanwhile
            var enter = i < lines.Count - 1 || snippet.Run;
            OnInput(Encoding.UTF8.GetBytes(lines[i] + (enter ? "\r" : "")));
            if (i < lines.Count - 1) await Task.Delay(SnippetLinePause);
        }
    }

    static readonly TimeSpan SnippetLinePause = TimeSpan.FromMilliseconds(80);

    /// <summary>MultiExec: input that was typed in another terminal.</summary>
    public void Inject(byte[] bytes)
    {
        if (State == TabState.Connected) Write(bytes);
    }

    public async void Restart()
    {
        await StopAsync();
        if (pageReady) Start();
    }

    /// <summary>MultiExec banner: shows that keystrokes here go to all included terminals.</summary>
    public void ShowMultiExec(bool on)
    {
        banner.Text = Lang.T("MultiExec  ·  {0}  ·  input goes to all checked terminals", Title);
        banner.Visible = on;
        Post(new { t = "multiexec", on }); // the snippet picker says where a snippet will go
    }

    // ── session plumbing for subclasses ──

    /// <summary>A new session number; output and end notices of older sessions are ignored.</summary>
    protected int BeginSession() => ++generation;

    protected void EndSessions() => generation++;

    protected bool IsCurrent(int session) => session == generation && !IsDisposed;

    protected void SetState(TabState state)
    {
        if (State == state) return;
        State = state;
        Changed?.Invoke();
    }

    /// <summary>Pumps <paramref name="stream"/> into the terminal until it ends.</summary>
    protected void StartReader(Stream stream, int session, string name)
    {
        var thread = new Thread(() =>
        {
            var buffer = new byte[32 * 1024];
            try
            {
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    log?.Write(buffer, 0, n);
                    bool schedule;
                    lock (outputLock)
                    {
                        pending.Write(buffer, 0, n);
                        schedule = !flushQueued;
                        flushQueued = true;
                    }
                    if (schedule) UiAsync(FlushOutput);
                }
            }
            catch { }
            UiAsync(() =>
            {
                if (!IsCurrent(session)) return;
                FlushOutput();
                _ = StopAsync();
                Info(EndedMessage);
                SetState(TabState.Closed);
            });
        })
        { IsBackground = true, Name = name };
        thread.Start();
    }

    /// <summary>Shows bytes as if they came from the connection (local echo).</summary>
    protected void Display(byte[] bytes)
    {
        log?.Write(bytes, 0, bytes.Length);
        bool schedule;
        lock (outputLock)
        {
            pending.Write(bytes);
            schedule = !flushQueued;
            flushQueued = true;
        }
        if (schedule) UiAsync(FlushOutput);
    }

    protected void UiAsync(Action action)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
        }
        catch (InvalidOperationException) { }
    }

    void FlushOutput()
    {
        byte[] chunk;
        lock (outputLock)
        {
            chunk = pending.ToArray();
            pending.SetLength(0);
            flushQueued = false;
        }
        if (chunk.Length > 0) Post(new { t = "out", b = Convert.ToBase64String(chunk) });
    }

    public void Activate()
    {
        web.Focus();
        Post(new { t = "focus" });
    }

    /// <summary>The snippets button: opens the picker (as Ctrl+Shift+S does), or closes it when it is open.</summary>
    public void ToggleSnippets()
    {
        web.Focus();
        Post(new { t = "snippets" });
    }

    public async Task CloseAsync()
    {
        SetState(TabState.Closed);
        await StopAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ = StopAsync();
            StopLog();
            web.Dispose();
        }
        base.Dispose(disposing);
    }
}
