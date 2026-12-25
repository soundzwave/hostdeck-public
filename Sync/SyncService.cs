using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Hostdeck.Security;
using Hostdeck.UI;

namespace Hostdeck.Sync;

/// <summary>
/// Keeps one person's computers in step through a shared folder (OneDrive by default): hosts, empty folders,
/// accounts, snippets, known host keys, personal settings and the vault's secrets.
///
/// Each computer writes only its own file, devices/&lt;id&gt;.json — a snapshot of every record with the time it last
/// changed, plus tombstones for deletions — so OneDrive never sees two writers of one file. Each computer reads
/// the others' files and takes, record by record, the newest version (the last edit wins). A record missing
/// from another computer's file is not a deletion, so a new computer cannot wipe anything.
///
/// Saves stamp changes by comparing the records with sync-state.json (per computer). Publishing is debounced.
/// Secrets travel sealed with the vault key; vault-key.json holds that key wrapped by the master password, so
/// all computers open one vault with one master password (Windows Hello stays per computer).
/// Window, open tabs, paths and the like are not synced (<see cref="Roaming"/> lists what is).
/// </summary>
static class SyncService
{
    const int Format = 1;
    const string SecretPrefix = "secret:";
    static readonly long TombstoneLife = (long)TimeSpan.FromDays(180).TotalMilliseconds;

    /// <summary>Settings that follow the person; the rest (window, paths, open tabs, sync itself) stays per computer.</summary>
    static readonly string[] Roaming =
    [
        nameof(AppSettings.Language), nameof(AppSettings.Animations), nameof(AppSettings.FontFamily), nameof(AppSettings.FontSize),
        nameof(AppSettings.Scrollback), nameof(AppSettings.CopyOnSelect), nameof(AppSettings.HostMonitor), nameof(AppSettings.Highlight),
        nameof(AppSettings.HighlightRules), nameof(AppSettings.HighlightIp), nameof(AppSettings.HighlightMac),
        nameof(AppSettings.HighlightInterfaces), nameof(AppSettings.DoubleClick), nameof(AppSettings.DefaultCredentialId),
        nameof(AppSettings.AutoLockMinutes), nameof(AppSettings.LockWithWindows), nameof(AppSettings.RestoreTabs),
        nameof(AppSettings.StartupTab), nameof(AppSettings.LogSessions), nameof(AppSettings.LogTimestamps), nameof(AppSettings.CheckUpdates),
    ];

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>One record in a computer's file. Data is the record's JSON; a secret travels as Secret instead.</summary>
    sealed class Record
    {
        public long Modified { get; set; }
        public bool Deleted { get; set; }
        public JsonNode? Data { get; set; }
        public Vault.Sealed? Secret { get; set; }
    }

    sealed class DeviceFile
    {
        public int Format { get; set; } = SyncService.Format;
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>The newest change in the file (not the write time, so an unchanged file is not rewritten).</summary>
        public long Updated { get; set; }
        public SortedDictionary<string, Record> Records { get; set; } = new(StringComparer.Ordinal);
    }

    /// <summary>What this computer last published or took for each record (LocalDir/sync-state.json).</summary>
    sealed class State
    {
        public string Folder { get; set; } = "";
        public bool Joined { get; set; }
        /// <summary>The master-password wrap last seen in vault-key.json: tells a password change here from one elsewhere.</summary>
        public string? ShareStamp { get; set; }
        public Dictionary<string, Known> Records { get; set; } = new(StringComparer.Ordinal);
    }

    sealed class Known
    {
        public long Modified { get; set; }
        public string Hash { get; set; } = "";
        public bool Deleted { get; set; }
        /// <summary>A secret's sealed copy, reused while it is unchanged (sealing again would rewrite the file every time).</summary>
        public Vault.Sealed? Secret { get; set; }
    }

    public enum SecretsState { None, Shared, Locked, NeedJoin }

    public sealed record Computer(string Name, bool Me, DateTime Updated);

    enum Change { None, Data, Settings }

    static Control? ui;
    static FileSystemWatcher? watcher;
    static readonly System.Windows.Forms.Timer debounce = new() { Interval = 1500 };
    static readonly System.Windows.Forms.Timer poll = new() { Interval = 60_000 };
    static State state = new();
    static bool busy, again;
    static string? lastStatus;

    public static string? Error { get; private set; }
    public static DateTime? LastSync { get; private set; }
    public static SecretsState Secrets { get; private set; }
    public static IReadOnlyList<Computer> Computers { get; private set; } = [];

    /// <summary>Status for the settings page changed.</summary>
    public static event Action? StatusChanged;
    /// <summary>Changes from other computers were applied; true when settings were among them.</summary>
    public static event Action<bool>? Applied;

    static AppSettings S => Store.Data.Settings;

    /// <summary>OneDrive for work or school (or personal) \ Hostdeck Sync; empty without OneDrive.</summary>
    public static string DefaultFolder
    {
        get
        {
            var oneDrive = Environment.GetEnvironmentVariable("OneDriveCommercial") is { Length: > 0 } work ? work
                : Environment.GetEnvironmentVariable("OneDrive");
            return string.IsNullOrEmpty(oneDrive) ? "" : Path.Combine(oneDrive, "Hostdeck Sync");
        }
    }

    public static string Folder => S.SyncFolder.Length > 0 ? S.SyncFolder : DefaultFolder;
    static bool On => S.SyncEnabled && Folder.Length > 0;
    static string DevicesDir => Path.Combine(Folder, "devices");
    static string ShareFile => Path.Combine(Folder, "vault-key.json");
    static string OwnFile => Path.Combine(DevicesDir, S.SyncDeviceId + ".json");
    static string StateFile => Path.Combine(Store.LocalDir, "sync-state.json");
    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Once, with the main window: everything runs on its thread.</summary>
    public static void Start(Control owner)
    {
        ui = owner;
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            Run();
        };
        poll.Tick += (_, _) => Run(); // OneDrive does not always raise file events
        Configure();
    }

    /// <summary>Turned on or off, or another folder.</summary>
    public static void Configure()
    {
        Store.Saved -= LocalChanged;
        Vault.Changed -= LocalChanged;
        watcher?.Dispose();
        watcher = null;
        poll.Stop();
        Error = null;
        if (!On)
        {
            Secrets = SecretsState.None;
            Computers = [];
            Notify();
            return;
        }
        if (S.SyncDeviceId.Length == 0)
        {
            S.SyncDeviceId = Guid.NewGuid().ToString("N");
            Store.Save();
        }
        state = LoadState();
        // Another folder is another set of computers: join it from scratch.
        if (!string.Equals(state.Folder, Folder, StringComparison.OrdinalIgnoreCase)) state = new State { Folder = Folder };
        Store.Saved += LocalChanged;
        Vault.Changed += LocalChanged;
        try
        {
            Directory.CreateDirectory(DevicesDir);
            watcher = new FileSystemWatcher(Folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            watcher.Changed += OnFolderEvent;
            watcher.Created += OnFolderEvent;
            watcher.Renamed += OnFolderEvent;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        poll.Start();
        Run();
    }

    static void OnFolderEvent(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.FullPath);
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || name.StartsWith(S.SyncDeviceId, StringComparison.OrdinalIgnoreCase)) return;
        Schedule();
    }

    static void LocalChanged()
    {
        if (!On || busy) return;
        if (state.Joined && string.Equals(state.Folder, Folder, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                // Compare concurrent edits using the time of the save, even when publishing happens later.
                if (CaptureChanges(LocalRecords(), Secrets is SecretsState.Shared or SecretsState.Locked)) SaveState();
            }
            catch (Exception ex)
            {
                Error = ex.Message;
            }
        }
        Schedule();
    }

    static void Schedule()
    {
        if (!On || busy || ui == null || ui.IsDisposed) return;
        if (ui.InvokeRequired)
        {
            if (ui.IsHandleCreated) ui.BeginInvoke(Schedule);
            return;
        }
        debounce.Stop();
        debounce.Start();
    }

    /// <summary>Publishes what is waiting (the app is closing).</summary>
    public static void Flush()
    {
        if (debounce.Enabled)
        {
            debounce.Stop();
            Run();
        }
    }

    /// <summary>One round: the vault share, other computers' changes in, this computer's changes out.</summary>
    public static void Run() => Run(preferSharedVault: false);

    static void Run(bool preferSharedVault)
    {
        if (!On) return;
        if (busy)
        {
            again = true;
            return;
        }
        busy = true;
        var change = Change.None;
        try
        {
            Directory.CreateDirectory(DevicesDir);
            var others = ReadOthers();
            CheckShare();
            // Joining renames hosts and accounts to the ids they have elsewhere, their secrets too: not while locked.
            if (!state.Joined && others.Count > 0 && Vault.Exists && !Vault.IsUnlocked)
            {
                Error = Lang.T("Unlock the password vault: this computer cannot join sync without it.");
                return;
            }
            if (!state.Joined) Join(others);
            else CaptureChanges(LocalRecords(), !preferSharedVault && Secrets == SecretsState.Shared);
            change = Merge(others);
            var local = LocalRecords();
            CaptureChanges(local, Secrets == SecretsState.Shared);
            var now = Now();
            foreach (var (key, known) in state.Records.ToList())
                if (known.Deleted && now - known.Modified > TombstoneLife) state.Records.Remove(key);
            WriteOwn(local);
            SaveState();
            LastSync = DateTime.Now;
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            busy = false;
            if (change != Change.None) Applied?.Invoke(change == Change.Settings);
            Notify();
            if (again)
            {
                again = false;
                Schedule();
            }
        }
    }

    static void Notify()
    {
        var status = JsonSerializer.Serialize(Dto());
        if (status == lastStatus) return;
        lastStatus = status;
        StatusChanged?.Invoke();
    }

    // ── other computers ──

    static List<DeviceFile> ReadOthers()
    {
        var list = new List<DeviceFile>();
        var computers = new List<Computer>();
        foreach (var path in Directory.EnumerateFiles(DevicesDir, "*.json"))
        {
            try
            {
                var f = JsonSerializer.Deserialize<DeviceFile>(File.ReadAllText(path), Json);
                if (f == null || f.Format != Format || f.Id.Length == 0) continue;
                var me = f.Id == S.SyncDeviceId;
                computers.Add(new Computer(f.Name, me, DateTimeOffset.FromUnixTimeMilliseconds(f.Updated).LocalDateTime));
                if (!me) list.Add(f);
            }
            catch (Exception)
            {
                // half-written or half-synced: next round
            }
        }
        Computers = computers.OrderByDescending(c => c.Me).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return list;
    }

    /// <summary>For each record, the newest version among the other computers (ties: the larger computer id).</summary>
    static Dictionary<string, Record> Newest(List<DeviceFile> others)
    {
        var best = new Dictionary<string, (Record Record, string Device)>(StringComparer.Ordinal);
        foreach (var f in others)
            foreach (var (key, r) in f.Records)
                if (!best.TryGetValue(key, out var b) || r.Modified > b.Record.Modified ||
                    r.Modified == b.Record.Modified && string.CompareOrdinal(f.Id, b.Device) > 0)
                    best[key] = (r, f.Id);
        return best.ToDictionary(x => x.Key, x => x.Value.Record, StringComparer.Ordinal);
    }

    /// <summary>
    /// The first round in this folder: a host, account or snippet that already exists on another computer (same
    /// import source, or same name and address) takes that computer's id instead of becoming a duplicate. Then the
    /// merge gives the other computers' versions priority for everything they already have.
    /// </summary>
    static void Join(List<DeviceFile> others)
    {
        state.Joined = true;
        if (others.Count == 0) return;
        Backup();
        var best = Newest(others);
        var d = Store.Data;
        var renamed = false;

        var hosts = Remote<Device>(best, "host:");
        foreach (var local in d.Devices.ToList())
        {
            if (best.ContainsKey("host:" + local.Id)) continue;
            var match = hosts.FirstOrDefault(r => local.Origin != null
                ? r.Value.Origin == local.Origin
                : r.Value.Origin == null && Same(r.Value.Title, local.Title) && Same(r.Value.Host, local.Host));
            if (match.Value == null || d.Devices.Any(x => x.Id == match.Id)) continue;
            RenameHost(local, match.Id);
            renamed = true;
        }
        var credentials = Remote<Credential>(best, "cred:");
        foreach (var local in d.Credentials.ToList())
        {
            if (best.ContainsKey("cred:" + local.Id)) continue;
            var match = credentials.FirstOrDefault(r => Same(r.Value.Name, local.Name) && Same(r.Value.User, local.User));
            if (match.Value == null || d.Credentials.Any(x => x.Id == match.Id)) continue;
            RenameCredential(local, match.Id);
            renamed = true;
        }
        var snippets = Remote<Snippet>(best, "snippet:");
        foreach (var local in d.Snippets)
        {
            if (best.ContainsKey("snippet:" + local.Id)) continue;
            var match = snippets.FirstOrDefault(r => Same(r.Value.Name, local.Name) && r.Value.Text == local.Text);
            if (match.Value == null || d.Snippets.Any(x => x.Id == match.Id)) continue;
            local.Id = match.Id;
            renamed = true;
        }
        if (renamed) Store.Save();

        static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    static List<(string Id, T Value)> Remote<T>(Dictionary<string, Record> best, string prefix) where T : class =>
        best.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && !x.Value.Deleted)
            .Select(x => (Id: x.Key[prefix.Length..], Value: Read<T>(x.Value.Data)))
            .Where(x => x.Value != null)
            .Select(x => (x.Id, x.Value!))
            .ToList();

    static T? Read<T>(JsonNode? node) where T : class
    {
        try { return node?.Deserialize<T>(Json); }
        catch (Exception) { return null; }
    }

    static void RenameHost(Device host, string id)
    {
        var old = host.Id;
        host.Id = id;
        foreach (var x in Store.Data.Devices)
            if (x.JumpHostId == old) x.JumpHostId = id;
        foreach (var t in S.LastTabs)
            if (t.DeviceId == old) t.DeviceId = id;
        Vault.Rename(Vault.DeviceKey(old), Vault.DeviceKey(id));
    }

    static void RenameCredential(Credential credential, string id)
    {
        var old = credential.Id;
        credential.Id = id;
        foreach (var x in Store.Data.Devices)
            if (x.CredentialId == old) x.CredentialId = id;
        if (S.DefaultCredentialId == old) S.DefaultCredentialId = id;
        Vault.Rename(Vault.CredentialKey(old), Vault.CredentialKey(id));
    }

    /// <summary>Takes every record that changed on another computer after this one last touched it.</summary>
    static Change Merge(List<DeviceFile> others)
    {
        var change = Change.None;
        var secrets = new List<KeyValuePair<string, VaultSecret?>>();
        foreach (var (key, r) in Newest(others))
        {
            if (state.Records.TryGetValue(key, out var known) && known.Modified >= r.Modified) continue;
            if (key.StartsWith(SecretPrefix, StringComparison.Ordinal))
            {
                if (Secrets != SecretsState.Shared) continue; // after the vault is joined or unlocked
                VaultSecret? secret = null;
                if (!r.Deleted && (r.Secret == null || (secret = Vault.UnsealFromSync(key, r.Secret)) == null)) continue;
                secrets.Add(new(key[SecretPrefix.Length..], secret));
                state.Records[key] = new Known
                {
                    Modified = r.Modified, Deleted = r.Deleted, Secret = r.Secret,
                    Hash = secret == null ? "" : Vault.SecretHash(secret) ?? "",
                };
                continue;
            }
            if (!Apply(key, r)) continue;
            state.Records[key] = new Known { Modified = r.Modified, Deleted = r.Deleted, Hash = r.Deleted ? "" : Hash(LocalNode(key)) };
            if (key.StartsWith("setting:", StringComparison.Ordinal)) change = Change.Settings;
            else if (change == Change.None) change = Change.Data;
        }
        if (secrets.Count > 0)
        {
            Vault.SetMany(secrets);
            if (change == Change.None) change = Change.Data;
        }
        if (change != Change.None) Store.Save();
        return change;
    }

    static bool Apply(string key, Record r)
    {
        var colon = key.IndexOf(':');
        var (kind, id) = (key[..colon], key[(colon + 1)..]);
        var d = Store.Data;
        try
        {
            switch (kind)
            {
                case "host":
                    return Upsert(d.Devices, x => x.Id, id, r, (from, to) => to.PasswordProtected = from.PasswordProtected);
                case "cred":
                    return Upsert(d.Credentials, x => x.Id, id, r, null);
                case "snippet":
                    return Upsert(d.Snippets, x => x.Id, id, r, null);
                case "known":
                    if (r.Deleted) d.KnownHosts.Remove(id);
                    else d.KnownHosts[id] = r.Data!.GetValue<string>();
                    return true;
                case "ignored":
                    if (r.Deleted) S.IgnoredOrigins.Remove(id);
                    else S.IgnoredOrigins.Add(id);
                    return true;
                case "folder": // an empty folder made with "New folder"
                    if (r.Deleted) d.Folders.Remove(id);
                    else d.Folders.Add(id);
                    return true;
                case "setting":
                    var property = typeof(AppSettings).GetProperty(id);
                    if (r.Deleted || property == null || !Roaming.Contains(id)) return false;
                    var value = r.Data?.Deserialize(property.PropertyType, Json);
                    if (value == null && property.PropertyType.IsValueType) return false;
                    property.SetValue(S, value);
                    return true;
                default:
                    return false; // a record of a newer version
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds, updates or removes a record. An update copies the values into the existing object: open tabs hold
    /// it and show the new name at once.
    /// </summary>
    static bool Upsert<T>(List<T> list, Func<T, string> idOf, string id, Record r, Action<T, T>? keepLocal) where T : class
    {
        var index = list.FindIndex(x => idOf(x) == id);
        if (r.Deleted)
        {
            if (index >= 0) list.RemoveAt(index);
            return true;
        }
        var incoming = Read<T>(r.Data);
        if (incoming == null) return false;
        if (index < 0)
        {
            list.Add(incoming);
            return true;
        }
        var existing = list[index];
        keepLocal?.Invoke(existing, incoming);
        foreach (var p in typeof(T).GetProperties())
            if (p.CanWrite && p.CanRead && p.GetCustomAttributes(typeof(JsonIgnoreAttribute), true).Length == 0)
                p.SetValue(existing, p.GetValue(incoming));
        return true;
    }

    // ── this computer ──

    static Dictionary<string, JsonNode?> LocalRecords()
    {
        var d = Store.Data;
        var r = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var x in d.Devices) r["host:" + x.Id] = HostNode(x);
        foreach (var x in d.Credentials) r["cred:" + x.Id] = JsonSerializer.SerializeToNode(x, Json);
        foreach (var x in d.Snippets) r["snippet:" + x.Id] = JsonSerializer.SerializeToNode(x, Json);
        foreach (var (k, v) in d.KnownHosts) r["known:" + k] = JsonValue.Create(v);
        foreach (var o in S.IgnoredOrigins) r["ignored:" + o] = JsonValue.Create(true);
        foreach (var f in d.Folders) r["folder:" + f] = JsonValue.Create(true);
        foreach (var name in Roaming) r["setting:" + name] = SettingNode(name);
        return r;
    }

    /// <summary>The current local record behind a key (after applying it), for its hash.</summary>
    static JsonNode? LocalNode(string key)
    {
        var colon = key.IndexOf(':');
        var (kind, id) = (key[..colon], key[(colon + 1)..]);
        var d = Store.Data;
        return kind switch
        {
            "host" => d.Devices.Find(x => x.Id == id) is { } h ? HostNode(h) : null,
            "cred" => JsonSerializer.SerializeToNode(d.Credentials.Find(x => x.Id == id), Json),
            "snippet" => JsonSerializer.SerializeToNode(d.Snippets.Find(x => x.Id == id), Json),
            "known" => d.KnownHosts.TryGetValue(id, out var v) ? JsonValue.Create(v) : null,
            "ignored" or "folder" => JsonValue.Create(true),
            "setting" => SettingNode(id),
            _ => null,
        };
    }

    // DPAPI passwords of old versions only open on the computer that wrote them.
    static JsonNode? HostNode(Device host)
    {
        var node = JsonSerializer.SerializeToNode(host, Json)!.AsObject();
        node.Remove(nameof(Device.PasswordProtected));
        return node;
    }

    static JsonNode? SettingNode(string name)
    {
        var p = typeof(AppSettings).GetProperty(name)!;
        return JsonSerializer.SerializeToNode(p.GetValue(S), p.PropertyType, Json);
    }

    static string Hash(JsonNode? node) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node?.ToJsonString() ?? "null")))[..32];

    /// <summary>Stamps local changes and deletions. Returns true when the sync state needs saving.</summary>
    static bool CaptureChanges(Dictionary<string, JsonNode?> local, bool captureSecrets)
    {
        var now = Now();
        var changed = false;
        foreach (var (key, node) in local)
        {
            var hash = Hash(node);
            if (state.Records.TryGetValue(key, out var known) && !known.Deleted && known.Hash == hash) continue;
            state.Records[key] = new Known { Modified = now, Hash = hash };
            changed = true;
        }
        var vault = captureSecrets ? Vault.Snapshot() : null;
        if (vault != null)
            foreach (var (id, secret) in vault)
            {
                var key = SecretPrefix + id;
                var hash = Vault.SecretHash(secret) ?? "";
                if (state.Records.TryGetValue(key, out var known) && !known.Deleted && known.Hash == hash)
                {
                    if (known.Secret == null)
                    {
                        known.Secret = Vault.SealForSync(key, secret);
                        changed = true;
                    }
                    continue;
                }
                state.Records[key] = new Known { Modified = now, Hash = hash, Secret = Vault.SealForSync(key, secret) };
                changed = true;
            }
        foreach (var (key, known) in state.Records.ToList())
        {
            if (known.Deleted) continue;
            // While the vault is locked its secrets are unknown, not deleted.
            var gone = key.StartsWith(SecretPrefix, StringComparison.Ordinal)
                ? vault != null && !vault.ContainsKey(key[SecretPrefix.Length..])
                : !local.ContainsKey(key);
            if (!gone) continue;
            state.Records[key] = new Known { Modified = now, Deleted = true };
            changed = true;
        }
        return changed;
    }

    static void WriteOwn(Dictionary<string, JsonNode?> local)
    {
        var f = new DeviceFile { Id = S.SyncDeviceId, Name = Environment.MachineName };
        foreach (var (key, known) in state.Records)
        {
            Record? r = known.Deleted ? new Record { Modified = known.Modified, Deleted = true }
                : key.StartsWith(SecretPrefix, StringComparison.Ordinal) ? known.Secret == null ? null : new Record { Modified = known.Modified, Secret = known.Secret }
                : local.TryGetValue(key, out var node) ? new Record { Modified = known.Modified, Data = node?.DeepClone() }
                : null;
            if (r == null) continue;
            f.Records[key] = r;
            f.Updated = Math.Max(f.Updated, known.Modified);
        }
        var text = JsonSerializer.Serialize(f, Json);
        if (File.Exists(OwnFile) && File.ReadAllText(OwnFile) == text) return;
        // Written next to the local config and moved in whole, so OneDrive never uploads half a file.
        var tmp = Path.Combine(Store.LocalDir, "sync-out.tmp");
        Directory.CreateDirectory(Store.LocalDir);
        File.WriteAllText(tmp, text);
        File.Move(tmp, OwnFile, overwrite: true);
    }

    // ── the vault ──

    /// <summary>Publishes this computer's vault, or follows a master password changed elsewhere.</summary>
    static void CheckShare()
    {
        var share = ReadShare();
        var mine = Vault.ExportShare();
        if (mine == null)
        {
            Secrets = share == null ? SecretsState.None : SecretsState.NeedJoin;
            return;
        }
        if (share == null)
        {
            WriteShare(mine);
            state.ShareStamp = mine.Stamp();
        }
        else if (share.Id != mine.Id)
        {
            Secrets = SecretsState.NeedJoin;
            return;
        }
        else if (share.Stamp() != mine.Stamp())
        {
            if (mine.Stamp() == state.ShareStamp)
            {
                Vault.AdoptShare(share); // the master password was changed on another computer
                state.ShareStamp = share.Stamp();
            }
            else
            {
                WriteShare(mine); // …or here
                state.ShareStamp = mine.Stamp();
            }
        }
        else state.ShareStamp = mine.Stamp();
        Secrets = Vault.IsUnlocked ? SecretsState.Shared : SecretsState.Locked;
    }

    static Vault.Share? ReadShare()
    {
        try { return File.Exists(ShareFile) ? JsonSerializer.Deserialize<Vault.Share>(File.ReadAllText(ShareFile), Json) : null; }
        catch (Exception) { return null; }
    }

    static void WriteShare(Vault.Share share)
    {
        var tmp = Path.Combine(Store.LocalDir, "sync-share.tmp");
        Directory.CreateDirectory(Store.LocalDir);
        File.WriteAllText(tmp, JsonSerializer.Serialize(share, Json));
        File.Move(tmp, ShareFile, overwrite: true);
    }

    /// <summary>
    /// Settings → Sync → “Connect the vault”: asks for the shared vault's master password and makes that vault
    /// this computer's (its own secrets move in).
    /// </summary>
    public static async Task JoinVaultAsync(IWin32Window? owner)
    {
        if (ReadShare() is not { } share) return;
        if (Vault.Exists && Vault.Id != share.Id && !await VaultUi.EnsureUnlockedAsync(owner)) return;
        Backup();
        using (var dlg = new JoinVaultDialog(share, Vault.Exists))
            if (dlg.ShowDialog(owner) != DialogResult.OK) return;
        state.ShareStamp = share.Stamp();
        // Every secret is weighed again under the shared key: the other computers' versions come in first.
        foreach (var key in state.Records.Keys.Where(k => k.StartsWith(SecretPrefix, StringComparison.Ordinal)).ToList())
            state.Records.Remove(key);
        SaveState();
        Run(preferSharedVault: true);
    }

    // ── files of this computer ──

    static State LoadState()
    {
        try { return File.Exists(StateFile) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile), Json) ?? new() : new(); }
        catch (Exception) { return new(); }
    }

    static void SaveState()
    {
        state.Folder = Folder;
        Directory.CreateDirectory(Store.LocalDir);
        var tmp = StateFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        File.Move(tmp, StateFile, overwrite: true);
    }

    /// <summary>config.json and vault.json as they were before joining (LocalDir\backups\sync-…).</summary>
    static void Backup()
    {
        try
        {
            var dir = Path.Combine(Store.LocalDir, "backups", $"sync-{DateTime.Now:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(dir);
            foreach (var name in new[] { "config.json", "vault.json" })
                if (File.Exists(Path.Combine(Store.RoamingDir, name)))
                    File.Copy(Path.Combine(Store.RoamingDir, name), Path.Combine(dir, name), overwrite: true);
        }
        catch (Exception)
        {
            // a backup is a courtesy, not a condition
        }
    }

    /// <summary>For the settings page.</summary>
    public static object Dto() => new
    {
        enabled = S.SyncEnabled,
        folder = S.SyncFolder,
        defaultFolder = DefaultFolder,
        error = Error,
        last = LastSync?.ToString("HH:mm:ss"),
        computers = Computers.Select(c => new { name = c.Name, me = c.Me, updated = c.Updated.ToString("yyyy-MM-dd HH:mm") }),
        secrets = Secrets.ToString(),
    };
}
