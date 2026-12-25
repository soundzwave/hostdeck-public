using System.Text.Json;
using System.Text.Json.Nodes;
using Hostdeck.Security;
using Hostdeck.Sync;
using Xunit;

namespace Hostdeck.Tests;

/// <summary>
/// This process is one computer; the others are files in the sync folder written the way another Hostdeck writes
/// devices/&lt;id&gt;.json. What is checked first: no round may lose a host or a password.
/// </summary>
public sealed class SyncTests : IDisposable
{
    readonly string folder = Path.Combine(TestHome.Dir, "sync-" + Guid.NewGuid().ToString("N"));

    public SyncTests()
    {
        TestHome.Reset();
        D.Settings.SyncEnabled = true;
        D.Settings.SyncFolder = folder;
    }

    public void Dispose()
    {
        D.Settings.SyncEnabled = false;
        SyncService.Configure();
    }

    static AppData D => Store.Data;
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static long Later => Now + 60_000;

    static Device Host(string name, string address) => new() { Name = name, Host = address, Kind = DeviceKind.Linux };
    static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value, value.GetType(), Store.Json)!;

    sealed record Rec(string Key, long Modified, JsonNode? Data = null, bool Deleted = false, Vault.Sealed? Secret = null);

    /// <summary>Another computer's file in the sync folder.</summary>
    void Other(string id, params Rec[] records)
    {
        var file = new JsonObject
        {
            ["Format"] = 1,
            ["Id"] = id,
            ["Name"] = "PC-" + id,
            ["Updated"] = records.Length == 0 ? 0 : records.Max(r => r.Modified),
            ["Records"] = new JsonObject(records.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)new JsonObject
            {
                ["Modified"] = r.Modified,
                ["Deleted"] = r.Deleted,
                ["Data"] = r.Data?.DeepClone(),
                ["Secret"] = r.Secret == null ? null : JsonSerializer.SerializeToNode(r.Secret),
            }))),
        };
        Directory.CreateDirectory(Path.Combine(folder, "devices"));
        File.WriteAllText(Path.Combine(folder, "devices", id + ".json"), file.ToJsonString());
    }

    /// <summary>The records this computer published.</summary>
    JsonNode Own() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "devices", D.Settings.SyncDeviceId + ".json")))!["Records"]!;

    static void Round()
    {
        SyncService.Run();
        Assert.Null(SyncService.Error);
    }

    static void FirstRound()
    {
        SyncService.Configure();
        Assert.Null(SyncService.Error);
    }

    [Fact]
    public void ComputerWithNothingDeletesNothing()
    {
        D.Devices.AddRange([Host("r1", "10.0.0.1"), Host("r2", "10.0.0.2")]);
        Other("b");

        FirstRound();

        Assert.Equal(2, D.Devices.Count);
        Assert.Equal(2, Own().AsObject().Count(r => r.Key.StartsWith("host:", StringComparison.Ordinal)));
    }

    [Fact]
    public void NewerEditElsewhereWins()
    {
        var h = Host("old name", "10.0.0.1");
        D.Devices.Add(h);
        FirstRound();

        var edited = h.Clone();
        edited.Name = "new name";
        Other("b", new Rec("host:" + h.Id, Later, Node(edited)));
        Round();

        // Updated in place: an open tab holds this object and shows the new name.
        Assert.Same(h, Assert.Single(D.Devices));
        Assert.Equal("new name", h.Name);
    }

    [Fact]
    public void PlatformChoiceAndSshEvidenceTravelWithAnExistingHost()
    {
        var host = Host("router", "10.0.0.1");
        D.Devices.Add(host);
        FirstRound();

        var update = host.Clone();
        update.Platform = "eltex";
        update.ObservedPlatform = DevicePlatformObservation.For(update, "linux");
        Other("b", new Rec("host:" + host.Id, Later, Node(update)));
        Round();

        Assert.Same(host, Assert.Single(D.Devices));
        Assert.Equal("eltex", host.Platform);
        Assert.Equal(update.ObservedPlatform, host.ObservedPlatform);
    }

    [Fact]
    public void OlderEditElsewhereLoses()
    {
        var h = Host("mine", "10.0.0.1");
        D.Devices.Add(h);
        FirstRound();

        var stale = h.Clone();
        stale.Name = "stale";
        Other("b", new Rec("host:" + h.Id, 1, Node(stale)));
        Round();

        Assert.Equal("mine", h.Name);
    }

    [Theory]
    [InlineData(false, "local edit")]
    [InlineData(true, "incoming edit")]
    public void LatestEditWinsWhenLocalSaveHasNotBeenPublished(bool incomingIsNewer, string expectedName)
    {
        var host = Host("original", "10.0.0.1");
        D.Devices.Add(host);
        FirstRound();
        var key = "host:" + host.Id;
        var incoming = host.Clone();
        incoming.Name = "incoming edit";
        var incomingTime = Own()[key]!["Modified"]!.GetValue<long>() + 1;
        Assert.True(SpinWait.SpinUntil(() => Now > incomingTime, 1000));

        host.Name = "local edit";
        Store.Save();
        Assert.Equal("original", Own()[key]!["Data"]!["Name"]!.GetValue<string>());
        if (incomingIsNewer) incomingTime = Now + 1;
        Other("b", new Rec(key, incomingTime, Node(incoming)));
        Assert.True(SpinWait.SpinUntil(() => Now > incomingTime, 1000));

        Round();

        Assert.Equal(expectedName, host.Name);
        Assert.Equal(expectedName, Own()[key]!["Data"]!["Name"]!.GetValue<string>());
    }

    [Fact]
    public void NewerDeletionElsewhereRemovesTheHost()
    {
        var h = Host("r1", "10.0.0.1");
        D.Devices.Add(h);
        FirstRound();

        Other("b", new Rec("host:" + h.Id, Later, Deleted: true));
        Round();

        Assert.Empty(D.Devices);
    }

    [Fact]
    public void OldDeletionStillBlocksStaleHostAfterSyncRestarts()
    {
        FirstRound();
        var host = Host("deleted host", "10.0.0.1");
        var key = "host:" + host.Id;
        var deletionTime = Now - (long)TimeSpan.FromDays(181).TotalMilliseconds;
        Other("active", new Rec(key, deletionTime, Deleted: true));
        Round();

        // An older client can drop its old tombstone and an offline client can still have the host.
        Other("active");
        Other("offline", new Rec(key, deletionTime - 1000, Node(host)));
        FirstRound(); // Reload the persisted sync state.

        Assert.Empty(D.Devices);
        var published = Own()[key]!;
        Assert.True(published["Deleted"]!.GetValue<bool>());
        Assert.Equal(deletionTime, published["Modified"]!.GetValue<long>());

        // A deliberate later edit can still bring the host back.
        Other("offline", new Rec(key, Later, Node(host)));
        Round();
        Assert.Equal(host.Id, Assert.Single(D.Devices).Id);
    }

    [Fact]
    public void OlderDeletionElsewhereKeepsTheHost()
    {
        var h = Host("r1", "10.0.0.1");
        D.Devices.Add(h);
        FirstRound();

        Other("b", new Rec("host:" + h.Id, 1, Deleted: true));
        Round();

        Assert.Single(D.Devices);
    }

    [Fact]
    public void DeletionHereIsPublished()
    {
        var h = Host("r1", "10.0.0.1");
        D.Devices.Add(h);
        FirstRound();

        D.Devices.Clear();
        Round();

        Assert.True(Own()["host:" + h.Id]!["Deleted"]!.GetValue<bool>());
    }

    [Fact]
    public void EmptyFolderTravelsBothWays()
    {
        D.Folders.Add("here");
        FirstRound();
        Assert.False(Own()["folder:here"]!["Deleted"]!.GetValue<bool>());

        Other("b", new Rec("folder:there/inside", Later, JsonValue.Create(true)));
        Round();
        Assert.Contains("there/inside", D.Folders);
    }

    [Fact]
    public void FolderDeletedHereIsPublishedAndElsewhereRemovesIt()
    {
        D.Folders.UnionWith(["mine", "theirs"]);
        FirstRound();

        D.Folders.Remove("mine");
        Other("b", new Rec("folder:theirs", Later, Deleted: true));
        Round();

        Assert.True(Own()["folder:mine"]!["Deleted"]!.GetValue<bool>());
        Assert.Empty(D.Folders);
    }

    [Fact]
    public void FirstJoinTakesTheIdsHostsHaveElsewhere()
    {
        var mine = Host("core", "10.0.0.1");
        var behind = Host("behind core", "10.0.0.2");
        behind.JumpHostId = mine.Id;
        D.Devices.AddRange([mine, behind]);
        // The same host, added on the other computer: another id (and spacing, case).
        var theirs = Host("Core ", "10.0.0.1");
        Other("b", new Rec("host:" + theirs.Id, Now - 60_000, Node(theirs)));

        FirstRound();

        Assert.Equal(2, D.Devices.Count);
        Assert.Equal(theirs.Id, mine.Id);
        Assert.Equal(theirs.Id, behind.JumpHostId);
    }

    [Fact]
    public void FirstJoinMatchesImportedHostsBySource()
    {
        var mine = Host("core", "10.0.0.1");
        mine.Origin = "moba:Core/core";
        D.Devices.Add(mine);
        var theirs = Host("core renamed", "10.0.0.9");
        theirs.Origin = "moba:Core/core";
        Other("b", new Rec("host:" + theirs.Id, Now - 60_000, Node(theirs)));

        FirstRound();

        Assert.Equal(theirs.Id, Assert.Single(D.Devices).Id);
    }

    [Fact]
    public void HalfWrittenFileIsSkipped()
    {
        D.Devices.Add(Host("r1", "10.0.0.1"));
        Directory.CreateDirectory(Path.Combine(folder, "devices"));
        File.WriteAllText(Path.Combine(folder, "devices", "b.json"), "{\"Format\":1,\"Id\":\"b\",\"Recor");

        FirstRound();

        Assert.Single(D.Devices);
    }

    [Fact]
    public void OnlyPersonalSettingsTravel()
    {
        FirstRound();

        Other("b",
            new Rec("setting:FontSize", Later, JsonValue.Create(20)),
            new Rec("setting:SyncFolder", Later, JsonValue.Create(@"C:\elsewhere")),
            new Rec("setting:WinBoxPath", Later, JsonValue.Create(@"C:\elsewhere\winbox.exe")));
        Round();

        Assert.Equal(20, D.Settings.FontSize);
        Assert.Equal(folder, D.Settings.SyncFolder);
        Assert.Equal("", D.Settings.WinBoxPath);
    }

    [Fact]
    public void RecordsOfANewerVersionAreLeftAlone()
    {
        D.Devices.Add(Host("r1", "10.0.0.1"));
        FirstRound();

        Other("b", new Rec("tunnel:x", Later, new JsonObject { ["Port"] = 1 }));
        Round();

        Assert.Single(D.Devices);
    }

    [Fact]
    public async Task PasswordsTravelSealed()
    {
        await Vault.CreateAsync("m");
        var h = Host("r1", "10.0.0.1");
        h.HasPassword = true;
        D.Devices.Add(h);
        Vault.Set(Vault.DeviceKey(h.Id), new VaultSecret { Password = "plain-password-42" });

        FirstRound();

        Assert.NotNull(Own()["secret:device:" + h.Id]!["Secret"]);
        Assert.DoesNotContain("plain-password-42", File.ReadAllText(Path.Combine(folder, "devices", D.Settings.SyncDeviceId + ".json")));
        Assert.True(File.Exists(Path.Combine(folder, "vault-key.json")));
    }

    [Fact]
    public async Task LockedVaultDoesNotDeleteItsPasswordsElsewhere()
    {
        await Vault.CreateAsync("m");
        var h = Host("r1", "10.0.0.1");
        h.HasPassword = true;
        D.Devices.Add(h);
        Vault.Set(Vault.DeviceKey(h.Id), new VaultSecret { Password = "pw" });
        FirstRound();

        // While locked its secrets are unknown here, not gone.
        Vault.Lock();
        Round();

        var record = Own()["secret:device:" + h.Id]!;
        Assert.False(record["Deleted"]!.GetValue<bool>());
        Assert.NotNull(record["Secret"]);
    }

    [Fact]
    public async Task PasswordFromAnotherComputerComesIn()
    {
        await Vault.CreateAsync("m");
        FirstRound();

        var fromB = Vault.SealForSync("secret:device:x", new VaultSecret { Password = "from-b" })!;
        Other("b", new Rec("secret:device:x", Later, Secret: fromB));
        Round();

        Assert.Equal("from-b", Vault.Get("device:x")?.Password);
    }

    [Fact]
    public async Task PasswordUnderAnotherHostsRecordIsRefused()
    {
        await Vault.CreateAsync("m");
        FirstRound();

        var forX = Vault.SealForSync("secret:device:x", new VaultSecret { Password = "for-x" })!;
        Other("b", new Rec("secret:device:y", Later, Secret: forX));
        Round();

        Assert.Null(Vault.Get("device:y"));
    }
}
