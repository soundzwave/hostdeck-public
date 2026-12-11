using Hostdeck.Import;
using Hostdeck.Security;
using Xunit;

namespace Hostdeck.Tests;

public sealed class HostMergeTests
{
    public HostMergeTests() => TestHome.Reset();

    static Device Host(string name, string address) => new() { Name = name, Host = address, Kind = DeviceKind.Other };
    static HostMerge.Member Imported(Device d, string? password = null) => new() { Device = d, Password = password };

    static HostMerge.Group Keep(HostMerge.Group g, Device d)
    {
        g.Keep = g.Members.FindIndex(m => m.Device == d);
        return g;
    }

    [Fact]
    public void AddressAlreadyInTheListIsFound()
    {
        var data = new AppData();
        var existing = Host("core", "Router.lan");
        data.Devices.Add(existing);

        var g = Assert.Single(HostMerge.Find(data, [Imported(Host("moba core", " router.LAN "))]));

        Assert.Equal(2, g.Members.Count);
        Assert.Same(existing, g.Members[g.Keep].Device);
    }

    [Fact]
    public void KeptHostTakesOnlyWhatItLacks()
    {
        var data = new AppData();
        var existing = Host("core", "10.0.0.1");
        existing.Notes = "rack 1";
        data.Devices.Add(existing);
        var entry = Host("moba core", "10.0.0.1");
        entry.User = "admin";
        entry.SshPort = 2222;
        entry.Notes = "from moba";
        entry.Origin = "moba:Core/core";
        var candidates = new[] { Imported(entry) };

        var result = HostMerge.Apply(data, candidates, HostMerge.Find(data, candidates), vaultOpen: false);

        Assert.Same(existing, Assert.Single(data.Devices));
        Assert.Equal("core", existing.Name);
        Assert.Equal("admin", existing.User);
        Assert.Equal(2222, existing.SshPort);
        Assert.Equal("rack 1\nfrom moba", existing.Notes);
        // Folded in, so the next automatic import does not bring it back.
        Assert.Contains("moba:Core/core", data.Settings.IgnoredOrigins);
        Assert.Equal((0, 1), (result.Added, result.Merged));
    }

    [Fact]
    public void ChosenImportedEntryKeepsTheHostsIdentity()
    {
        var data = new AppData();
        var existing = Host("old", "10.0.0.1");
        existing.User = "root";
        data.Devices.Add(existing);
        var id = existing.Id;
        var entry = Host("from moba", "10.0.0.1");
        entry.Origin = "moba:Core/core";
        var candidates = new[] { Imported(entry) };
        var groups = HostMerge.Find(data, candidates).Select(g => Keep(g, entry)).ToList();

        HostMerge.Apply(data, candidates, groups, vaultOpen: false);

        // Same object and id: its password, open tabs and jump links stay.
        Assert.Same(existing, Assert.Single(data.Devices));
        Assert.Equal(id, existing.Id);
        Assert.Equal("from moba", existing.Name);
        Assert.Equal("moba:Core/core", existing.Origin);
        Assert.Equal("root", existing.User);
    }

    [Fact]
    public void KeepingAllAddsEveryEntry()
    {
        var data = new AppData();
        data.Devices.Add(Host("srv", "10.0.0.5"));
        var candidates = new[] { Imported(Host("srv ssh", "10.0.0.5")), Imported(Host("srv rdp", "10.0.0.5")) };
        var g = Assert.Single(HostMerge.Find(data, candidates));
        g.Keep = -1;

        var result = HostMerge.Apply(data, candidates, [g], vaultOpen: false);

        Assert.Equal(3, data.Devices.Count);
        Assert.Equal(2, result.Added);
    }

    [Fact]
    public void HostWithAPasswordStaysWhileTheVaultIsClosed()
    {
        var data = new AppData();
        var plain = Host("a", "10.0.0.1");
        var withPassword = Host("b", "10.0.0.1");
        withPassword.HasPassword = true;
        data.Devices.AddRange([plain, withPassword]);
        var g = Keep(Assert.Single(HostMerge.FindInList(data)), plain);

        Assert.True(HostMerge.NeedsVault([g]));
        var result = HostMerge.Apply(data, [], [g], vaultOpen: false);

        Assert.Equal(2, data.Devices.Count);
        Assert.Equal((0, 1), (result.Removed, result.Kept));
    }

    [Fact]
    public void RemovedHostsLinksMoveToTheKeptOne()
    {
        var data = new AppData();
        var kept = Host("a", "10.0.0.1");
        var removed = Host("b", "10.0.0.1");
        removed.Origin = "putty:42";
        var behind = Host("c", "10.0.0.2");
        behind.JumpHostId = removed.Id;
        data.Devices.AddRange([kept, removed, behind]);
        var tab = new SavedTab { Protocol = Protocol.Ssh, DeviceId = removed.Id };
        data.Settings.LastTabs.Add(tab);
        var g = Keep(Assert.Single(HostMerge.FindInList(data)), kept);

        HostMerge.Apply(data, [], [g], vaultOpen: false);

        Assert.DoesNotContain(removed, data.Devices);
        Assert.Equal(kept.Id, behind.JumpHostId);
        Assert.Equal(kept.Id, tab.DeviceId);
        Assert.Contains("putty:42", data.Settings.IgnoredOrigins);
    }

    [Fact]
    public async Task RemovedHostsPasswordMovesToTheKeptOne()
    {
        await Vault.CreateAsync("m");
        var data = new AppData();
        var kept = Host("a", "10.0.0.1");
        var removed = Host("b", "10.0.0.1");
        removed.HasPassword = true;
        data.Devices.AddRange([kept, removed]);
        Vault.Set(Vault.DeviceKey(removed.Id), new VaultSecret { Password = "pw-b" });
        var g = Keep(Assert.Single(HostMerge.FindInList(data)), kept);

        HostMerge.Apply(data, [], [g], vaultOpen: true);

        Assert.Same(kept, Assert.Single(data.Devices));
        Assert.True(kept.HasPassword);
        Assert.Equal("pw-b", Vault.Get(Vault.DeviceKey(kept.Id))?.Password);
        Assert.Null(Vault.Get(Vault.DeviceKey(removed.Id)));
    }
}
