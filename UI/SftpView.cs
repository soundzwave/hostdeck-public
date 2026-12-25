using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Hostdeck.UI;

/// <summary>
/// Files of a host over SFTP, with the same login as SSH: browse, upload (dialog or files dragged from
/// Explorer), download, open, rename, delete. Transfers run one at a time with progress and cancel.
/// The page is web/sftp.*.
/// </summary>
sealed class SftpView : UserControl, ITabContent
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Back };
    readonly AppData data;
    readonly System.Windows.Forms.Timer progressTimer = new() { Interval = 250 };
    readonly List<Transfer> transfers = [];
    SftpClient? client;
    /// <summary>The tunnel through the host's jump host, while connected through one.</summary>
    JumpLease? via;
    bool askCredentials, queueRunning, listed;
    int generation, nextTransferId;
    string cwd = "/";

    public Device Device { get; }
    Device? ITabContent.Device => Device;
    public string Title => "SFTP · " + Device.Title;
    public TabState State { get; private set; } = TabState.Starting;
    public event Action? Changed;
    /// <summary>App shortcuts pressed in the page (nextTab, closeTab…) and "ssh": open a terminal to the host.</summary>
    public event Action<string>? CommandRequested;

    public SftpView(Device device, AppData data)
    {
        Device = device;
        this.data = data;
        BackColor = Theme.Back;
        Controls.Add(web);
        progressTimer.Tick += (_, _) => PostTransfers();
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await WebPage.InitAsync(web, this, "sftp.html", OnWebMessage, () => { });
    }

    void Post(object message) => WebPage.Post(web, message);

    void Toast(string text, string kind = "") => Post(new { t = "toast", text, kind });

    void Status(string text, bool retry = false, bool busy = false) => Post(new { t = "status", text, retry, busy });

    void SetState(TabState state)
    {
        if (State == state) return;
        State = state;
        Changed?.Invoke();
    }

    void UiAsync(Action action)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
        }
        catch (InvalidOperationException) { }
    }

    // ───────────────────────────── connection ─────────────────────────────

    async Task ConnectAsync()
    {
        Disconnect();
        var session = generation;
        SetState(TabState.Starting);
        var jump = Jump.Of(Device, data);
        Status(jump != null
            ? Lang.T("Connecting to {0}:{1} via {2}…", Device.Host, SshLogin.Port(Device), jump.Title)
            : Lang.T("Connecting to {0}:{1}…", Device.Host, SshLogin.Port(Device)), busy: true);

        var login = await Credentials.ResolveAsync(Device, data, FindForm(), askCredentials);
        if (session != generation || IsDisposed) return;
        if (login == null)
        {
            Status(Lang.T("Connection cancelled."), retry: true);
            SetState(TabState.Closed);
            return;
        }

        SftpClient? c = null;
        JumpLease? lease = null;
        var endpoint = DevicePlatformObservation.For(Device, "");
        try
        {
            if (jump != null)
                lease = await Jump.ForwardAsync(Device, SshLogin.Port(Device), data, this, (text, level) => Status(text, busy: level != "error"));
            c = new ChannelWindow.Sftp(SshLogin.ConnectionInfo(Device, login, lease))
            {
                KeepAliveInterval = TimeSpan.FromSeconds(30),
                OperationTimeout = TimeSpan.FromSeconds(30),
            };
            c.HostKeyReceived += (_, a) => a.CanTrust = Invoke(() => SshLogin.VerifyHostKey(Device, a, data, FindForm(),
                (text, level) => Toast(text, level == "error" ? "error" : "")));
            await c.ConnectAsync(CancellationToken.None);
            if (session != generation || IsDisposed)
            {
                c.Dispose();
                lease?.Dispose();
                return;
            }
            client = c;
            via = lease;
            askCredentials = false;
            c.ErrorOccurred += (_, _) => UiAsync(() =>
            {
                if (session == generation) Lost();
            });
            SetState(TabState.Connected);
            if (FindForm() is MainForm main) main.ObservePlatform(Device, endpoint, DevicePlatforms.Infer(c.ConnectionInfo.ServerVersion));
            Status("");
            // After a reconnect: back to the folder that was open, or home if it is gone.
            var home = c.WorkingDirectory;
            if (!(listed && cwd != home && await ListAsync(cwd))) await ListAsync(home);
            listed = true;
        }
        catch (Exception ex)
        {
            c?.Dispose();
            var refused = await Jump.DiagnoseAsync(lease);
            lease?.Dispose();
            if (session != generation || IsDisposed) return;
            askCredentials = ex is SshAuthenticationException;
            Status(refused ?? ex switch
            {
                JumpException => ex.Message,
                SshAuthenticationException => Lang.T("Authentication failed: {0}. Click “Connect” to enter the login and password again.", ex.Message),
                SshException when ex.Message.Contains("subsystem", StringComparison.OrdinalIgnoreCase) =>
                    Lang.T("The device does not provide SFTP ({0}). An SSH terminal may still work.", ex.Message),
                _ => Lang.T("Connection failed: {0}", ex.Message),
            }, retry: true);
            SetState(TabState.Closed);
        }
    }

    /// <summary>Drops the connection and cancels transfers; replies of the old session are ignored.</summary>
    void Disconnect()
    {
        generation++;
        foreach (var t in transfers.Where(t => !t.Finished)) t.Cancel.Cancel();
        var c = client;
        var v = via;
        client = null;
        via = null;
        if (c != null)
            _ = Task.Run(() =>
            {
                try { c.Dispose(); } catch { }
            }).ContinueWith(_ => v?.Dispose(), TaskScheduler.FromCurrentSynchronizationContext());
        else v?.Dispose();
    }

    void Lost()
    {
        if (State == TabState.Closed) return;
        Disconnect();
        Status(Lang.T("Connection lost."), retry: true);
        SetState(TabState.Closed);
    }

    static string Message(Exception ex) => ex switch
    {
        SftpPermissionDeniedException => Lang.T("Permission denied: {0}", ex.Message),
        SftpPathNotFoundException => Lang.T("Not found: {0}", ex.Message),
        _ => ex.Message,
    };

    /// <summary>Runs an operation on the connection; an error becomes a toast, a dropped connection the reconnect banner.</summary>
    async Task<bool> RunAsync(Func<SftpClient, Task> action)
    {
        var c = client;
        if (c == null) return false;
        try
        {
            await action(c);
            return true;
        }
        catch (Exception ex) when (ex is SshConnectionException or ObjectDisposedException || !c.IsConnected)
        {
            if (c == client) Lost();
            return false;
        }
        catch (Exception ex)
        {
            Toast(Message(ex), "error");
            return false;
        }
    }

    // ───────────────────────────── paths and listing ─────────────────────────────

    static string Join(string dir, string name) => name.StartsWith('/') ? name : dir.EndsWith('/') ? dir + name : dir + "/" + name;

    static string ParentOf(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    /// <summary>A remote name as a Windows file name (":" and the like replaced).</summary>
    static string LocalName(string name) =>
        new(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray());

    static string Permissions(ISftpFile f) =>
        (f.IsDirectory ? "d" : f.IsSymbolicLink ? "l" : "-") +
        (f.OwnerCanRead ? "r" : "-") + (f.OwnerCanWrite ? "w" : "-") + (f.OwnerCanExecute ? "x" : "-") +
        (f.GroupCanRead ? "r" : "-") + (f.GroupCanWrite ? "w" : "-") + (f.GroupCanExecute ? "x" : "-") +
        (f.OthersCanRead ? "r" : "-") + (f.OthersCanWrite ? "w" : "-") + (f.OthersCanExecute ? "x" : "-");

    async Task<bool> ListAsync(string path) => await RunAsync(async c =>
    {
        // ChangeDirectory resolves "..", relative paths and links into the server's own absolute path.
        await c.ChangeDirectoryAsync(path, CancellationToken.None);
        var dir = c.WorkingDirectory;
        var entries = new List<object>();
        await foreach (var f in c.ListDirectoryAsync(dir, CancellationToken.None))
        {
            if (f.Name is "." or "..") continue;
            entries.Add(new
            {
                name = f.Name, dir = f.IsDirectory, link = f.IsSymbolicLink, size = f.IsDirectory ? -1 : f.Length,
                mtime = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"), perms = Permissions(f),
            });
        }
        cwd = dir;
        Post(new { t = "dir", path = dir, entries });
    });

    /// <summary>Folder: go into it. Link: into it if it leads to a folder. File: download to a temp folder and open.</summary>
    async Task OpenAsync(string name, bool dir, bool link)
    {
        var path = Join(cwd, name);
        if (dir)
        {
            await ListAsync(path);
            return;
        }
        if (link && client is { } c)
        {
            // Whether a link leads to a folder shows only by trying to enter it; otherwise it is opened as a file.
            try
            {
                await c.ChangeDirectoryAsync(path, CancellationToken.None);
                await ListAsync(path);
                return;
            }
            catch (Exception) when (c.IsConnected) { }
        }
        QueueOpen(name, path);
    }

    void QueueOpen(string name, string path)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Hostdeck", "sftp", LocalName(Device.Host));
        Directory.CreateDirectory(folder);
        Enqueue(new Transfer { Name = name, Remote = path, Local = Path.Combine(folder, LocalName(name)), OpenAfter = true });
    }

    async Task DeleteAsync(SftpClient c, string path, bool dir)
    {
        if (!dir)
        {
            await c.DeleteFileAsync(path, CancellationToken.None);
            return;
        }
        var children = new List<ISftpFile>();
        await foreach (var f in c.ListDirectoryAsync(path, CancellationToken.None))
            if (f.Name is not ("." or "..")) children.Add(f);
        foreach (var f in children) await DeleteAsync(c, f.FullName, f.IsDirectory);
        await c.DeleteDirectoryAsync(path, CancellationToken.None);
    }

    // ───────────────────────────── page messages ─────────────────────────────

    async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var m = JsonNode.Parse(e.WebMessageAsJson);
        string Str(string name) => m?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        bool Bool(string name) => m?[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        bool? Choice() => m?["overwrite"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        string[] List(string name) => m?[name] is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToArray() : [];

        try
        {
            switch (Str("t"))
            {
                case "loaded":
                    Post(new { t = "host", title = Device.Title, host = Device.Host });
                    if (client == null) await ConnectAsync();
                    else await ListAsync(cwd);
                    PostTransfers();
                    break;
                case "reconnect":
                    await ConnectAsync();
                    break;
                case "list":
                    await ListAsync(Join(cwd, Str("path")));
                    break;
                case "refresh":
                    await ListAsync(cwd);
                    break;
                case "up":
                    await ListAsync(ParentOf(cwd));
                    break;
                case "open":
                    await OpenAsync(Str("name"), Bool("dir"), Bool("link"));
                    break;
                case "mkdir":
                    if (await RunAsync(c => c.CreateDirectoryAsync(Join(cwd, Str("name")), CancellationToken.None))) await ListAsync(cwd);
                    break;
                case "rename":
                    if (await RunAsync(c => c.RenameFileAsync(Join(cwd, Str("from")), Join(cwd, Str("to")), CancellationToken.None))) await ListAsync(cwd);
                    break;
                case "delete":
                    var folders = List("dirs").ToHashSet();
                    await RunAsync(async c =>
                    {
                        foreach (var name in List("names")) await DeleteAsync(c, Join(cwd, name), folders.Contains(name));
                    });
                    await ListAsync(cwd);
                    break;
                case "pickUpload":
                    using (var ofd = new OpenFileDialog { Title = Lang.T("Upload to {0}", Device.Title), Multiselect = true, InitialDirectory = LocalFolder })
                    {
                        if (ofd.ShowDialog(FindForm()) != DialogResult.OK) break;
                        RememberFolder(Path.GetDirectoryName(ofd.FileNames[0]));
                        await QueueUploadAsync(ofd.FileNames, null);
                    }
                    break;
                case "upload":
                    // Files dropped from Explorer arrive as WebView2 file objects with their local paths.
                    var dropped = e.AdditionalObjects?.OfType<CoreWebView2File>().Select(f => f.Path).ToArray() ?? [];
                    await QueueUploadAsync(dropped.Length > 0 ? dropped : List("paths"), Choice());
                    break;
                case "download":
                    QueueDownload(List("names"), List("dirs").ToHashSet(), Str("folder"), Choice());
                    break;
                case "cancel":
                    transfers.Find(t => t.Id == (m?["id"]?.GetValue<int>() ?? -1))?.Cancel.Cancel();
                    break;
                case "clearDone":
                    transfers.RemoveAll(t => t.Finished);
                    PostTransfers();
                    break;
                case "reveal":
                    if (transfers.Find(t => t.Id == (m?["id"]?.GetValue<int>() ?? -1)) is { Upload: false } done && Path.Exists(done.Local))
                        Process.Start("explorer.exe", $"/select,\"{done.Local}\"");
                    break;
                case "copyPath":
                    WebPage.Copy(Join(cwd, Str("name")));
                    break;
                case "cmd":
                    CommandRequested?.Invoke(Str("c"));
                    break;
            }
        }
        catch (Exception ex)
        {
            Toast(Message(ex), "error");
        }
    }

    string LocalFolder => data.Settings.SftpLocalFolder is { Length: > 0 } f && Directory.Exists(f) ? f : DefaultLocalFolder;

    static string DefaultLocalFolder
    {
        get
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }
    }

    void RememberFolder(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || folder == data.Settings.SftpLocalFolder) return;
        data.Settings.SftpLocalFolder = folder;
        Store.Save();
    }

    /// <summary>
    /// Uploads into the current folder. When names are taken there, the page asks first
    /// (<paramref name="overwrite"/> null) and comes back with true (replace) or false (skip those).
    /// </summary>
    async Task QueueUploadAsync(string[] paths, bool? overwrite)
    {
        paths = paths.Select(p => p.TrimEnd('\\', '/')).Where(p => File.Exists(p) || Directory.Exists(p)).Distinct().ToArray();
        if (paths.Length == 0 || client == null) return;
        var target = cwd;
        var taken = new HashSet<string>();
        if (overwrite != true)
            await RunAsync(async c =>
            {
                foreach (var p in paths)
                    if (await c.ExistsAsync(Join(target, Path.GetFileName(p)), CancellationToken.None)) taken.Add(p);
            });
        if (overwrite == null && taken.Count > 0)
        {
            Post(new { t = "conflict", kind = "upload", names = taken.Select(Path.GetFileName), paths });
            return;
        }
        foreach (var p in paths.Where(p => overwrite == true || !taken.Contains(p)))
            Enqueue(new Transfer { Upload = true, Folder = Directory.Exists(p), Name = Path.GetFileName(p), Local = p, Remote = Join(target, Path.GetFileName(p)) });
    }

    /// <summary>Downloads into a folder picked now (or given by the page after it asked about taken names).</summary>
    void QueueDownload(string[] names, HashSet<string> dirs, string folder, bool? overwrite)
    {
        if (names.Length == 0) return;
        if (folder.Length == 0)
        {
            using var dlg = new FolderBrowserDialog { Description = Lang.T("Download to"), UseDescriptionForTitle = true, SelectedPath = LocalFolder };
            if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
            folder = dlg.SelectedPath;
            RememberFolder(folder);
        }
        var taken = names.Where(n => Path.Exists(Path.Combine(folder, LocalName(n)))).ToHashSet();
        if (overwrite == null && taken.Count > 0)
        {
            Post(new { t = "conflict", kind = "download", names = taken, all = names, dirs, folder });
            return;
        }
        foreach (var n in names.Where(n => overwrite == true || !taken.Contains(n)))
            Enqueue(new Transfer { Folder = dirs.Contains(n), Name = n, Remote = Join(cwd, n), Local = Path.Combine(folder, LocalName(n)) });
    }

    // ───────────────────────────── transfers ─────────────────────────────

    sealed class Transfer
    {
        public int Id;
        public bool Upload, Folder, OpenAfter;
        public string Name = "", Local = "", Remote = "";
        public long Total = -1, Base;
        public int Files;
        /// <summary>Bytes of the file in flight; finished files are counted in <see cref="Base"/>.</summary>
        public Counter? Current;
        public string State = "wait"; // wait, run, ok, error, canceled
        public string? Error;
        public DateTime Started;
        public readonly CancellationTokenSource Cancel = new();
        public bool Finished => State is "ok" or "error" or "canceled";
        public long Done => Base + (Current?.Value ?? 0);
    }

    sealed class Counter : IProgress<UploadFileProgressReport>, IProgress<DownloadFileProgressReport>
    {
        long value;
        public long Value => Interlocked.Read(ref value);
        public void Report(UploadFileProgressReport r) => Interlocked.Exchange(ref value, (long)r.TotalBytesUploaded);
        public void Report(DownloadFileProgressReport r) => Interlocked.Exchange(ref value, (long)r.TotalBytesDownloaded);
    }

    void Enqueue(Transfer t)
    {
        t.Id = ++nextTransferId;
        transfers.Add(t);
        PostTransfers();
        RunQueue();
    }

    async void RunQueue()
    {
        if (queueRunning) return;
        queueRunning = true;
        progressTimer.Start();
        try
        {
            while (transfers.FirstOrDefault(x => x.State == "wait") is { } t)
            {
                var c = client;
                if (c == null || t.Cancel.IsCancellationRequested)
                {
                    t.State = "canceled";
                    continue;
                }
                t.State = "run";
                t.Started = DateTime.Now;
                PostTransfers();
                try
                {
                    if (t.Upload) await UploadAsync(c, t);
                    else await DownloadAsync(c, t);
                    t.State = "ok";
                }
                catch (OperationCanceledException)
                {
                    t.State = "canceled";
                }
                catch (Exception ex)
                {
                    t.State = "error";
                    t.Error = Message(ex);
                    if (!c.IsConnected && c == client) Lost();
                }
                PostTransfers();
                if (t.State == "ok" && t.Upload && ParentOf(t.Remote) == cwd) await ListAsync(cwd);
                if (t.State == "ok" && t.OpenAfter) MainForm.OpenPath(t.Local);
            }
        }
        finally
        {
            queueRunning = false;
            progressTimer.Stop();
            PostTransfers();
        }
    }

    static async Task UploadAsync(SftpClient c, Transfer t)
    {
        var token = t.Cancel.Token;
        if (!t.Folder)
        {
            t.Total = new FileInfo(t.Local).Length;
            t.Files = 1;
            await UploadFileAsync(c, t, t.Local, t.Remote, token);
            return;
        }
        var files = Directory.GetFiles(t.Local, "*", SearchOption.AllDirectories);
        t.Total = files.Sum(f => new FileInfo(f).Length);
        t.Files = files.Length;
        string RemoteFor(string local) => t.Remote + "/" + Path.GetRelativePath(t.Local, local).Replace('\\', '/');
        await EnsureDirectoryAsync(c, t.Remote, token);
        foreach (var dir in Directory.GetDirectories(t.Local, "*", SearchOption.AllDirectories).OrderBy(d => d.Length))
            await EnsureDirectoryAsync(c, RemoteFor(dir), token);
        foreach (var f in files) await UploadFileAsync(c, t, f, RemoteFor(f), token);
    }

    static async Task EnsureDirectoryAsync(SftpClient c, string path, CancellationToken token)
    {
        if (!await c.ExistsAsync(path, token)) await c.CreateDirectoryAsync(path, token);
    }

    static async Task UploadFileAsync(SftpClient c, Transfer t, string local, string remote, CancellationToken token)
    {
        t.Current = new Counter();
        try
        {
            await using var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            await UploadToFileAsync(c, input, remote, t.Current, token);
            t.Base += input.Length;
        }
        finally
        {
            t.Current = null;
        }
    }

    internal static async Task UploadToFileAsync(ISftpClient c, Stream input, string remote,
        IProgress<UploadFileProgressReport>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var temporary = Join(ParentOf(remote), $".hostdeck-{Guid.NewGuid():N}.part");
        try
        {
            await c.UploadFileAsync(input, temporary, canOverride: false, progress, token);
            var replacing = await c.ExistsAsync(remote, token);
            token.ThrowIfCancellationRequested();
            if (replacing)
            {
                // The extension replaces the old file atomically. Never delete it to make room.
                await Task.Run(() => c.RenameFile(temporary, remote, isPosix: true), token);
            }
            else
            {
                // Once sent, wait for the rename result even if cancellation arrives.
                await c.RenameFileAsync(temporary, remote, CancellationToken.None);
            }
        }
        catch
        {
            if (c.IsConnected)
                try { await c.DeleteFileAsync(temporary, CancellationToken.None); } catch { }
            throw;
        }
    }

    static async Task DownloadAsync(SftpClient c, Transfer t)
    {
        var token = t.Cancel.Token;
        if (!t.Folder)
        {
            t.Total = (await c.GetAttributesAsync(t.Remote, token)).Size;
            t.Files = 1;
            await DownloadFileAsync(c, t, t.Remote, t.Local, token);
            return;
        }
        var files = new List<(string Remote, string Local, long Size)>();
        await CollectAsync(c, t.Remote, t.Local, files, token);
        t.Total = files.Sum(f => f.Size);
        t.Files = files.Count;
        foreach (var f in files) await DownloadFileAsync(c, t, f.Remote, f.Local, token);
    }

    /// <summary>Files under a remote folder; the matching local folders are created on the way.</summary>
    static async Task CollectAsync(SftpClient c, string remote, string local, List<(string, string, long)> files, CancellationToken token)
    {
        Directory.CreateDirectory(local);
        await foreach (var f in c.ListDirectoryAsync(remote, token))
        {
            if (f.Name is "." or "..") continue;
            var target = Path.Combine(local, LocalName(f.Name));
            if (f.IsDirectory) await CollectAsync(c, f.FullName, target, files, token);
            else if (f.IsRegularFile) files.Add((f.FullName, target, f.Length));
        }
    }

    static async Task DownloadFileAsync(SftpClient c, Transfer t, string remote, string local, CancellationToken token)
    {
        t.Current = new Counter();
        try
        {
            t.Base += await DownloadToFileAsync(local,
                (output, ct) => c.DownloadFileAsync(remote, output, t.Current, ct), token);
        }
        finally
        {
            t.Current = null;
        }
    }

    internal static async Task<long> DownloadToFileAsync(string local, Func<Stream, CancellationToken, Task> download,
        CancellationToken token)
    {
        var target = Path.GetFullPath(local);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".hostdeck-{Guid.NewGuid():N}.part");
        var created = false;
        try
        {
            long length;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1 << 16, useAsync: true))
            {
                created = true;
                await download(output, token);
                length = output.Length;
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
            return length;
        }
        catch
        {
            if (created)
                try { File.Delete(temporary); } catch { }
            throw;
        }
    }

    void PostTransfers() => Post(new
    {
        t = "transfers",
        list = transfers.Select(x =>
        {
            var seconds = (DateTime.Now - x.Started).TotalSeconds;
            return new
            {
                id = x.Id, name = x.Name, up = x.Upload, folder = x.Folder, open = x.OpenAfter, state = x.State, error = x.Error,
                done = x.Done, total = x.Total, files = x.Files,
                speed = x.State == "run" && seconds > 0.5 ? (long)(x.Done / seconds) : 0,
            };
        }),
    });

    // ───────────────────────────── tab ─────────────────────────────

    public void Activate()
    {
        web.Focus();
        Post(new { t = "focus" });
    }

    public void Reconnect() => _ = ConnectAsync();

    public Task CloseAsync()
    {
        SetState(TabState.Closed);
        Disconnect();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Disconnect();
            progressTimer.Dispose();
            web.Dispose();
        }
        base.Dispose(disposing);
    }
}
