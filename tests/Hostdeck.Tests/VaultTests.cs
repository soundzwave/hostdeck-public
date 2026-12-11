using System.Text.Json.Nodes;
using Hostdeck.Security;
using Xunit;

namespace Hostdeck.Tests;

public sealed class VaultTests
{
    public VaultTests() => TestHome.Reset();

    static VaultSecret Password(string p) => new() { Password = p };

    [Fact]
    public async Task OpensOnlyWithTheMasterPassword()
    {
        await Vault.CreateAsync("right");
        Vault.Set("device:a", Password("pw-a"));
        TestHome.ForgetVault();

        Assert.False(await Vault.UnlockAsync("wrong"));
        Assert.False(Vault.IsUnlocked);
        Assert.True(await Vault.UnlockAsync("right"));
        Assert.Equal("pw-a", Vault.Get("device:a")?.Password);
    }

    [Fact]
    public async Task NothingSecretIsWrittenInTheClear()
    {
        await Vault.CreateAsync("master-password-1");
        Vault.Set("device:a", new VaultSecret { Password = "plain-password-42", PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----" });

        var text = File.ReadAllText(TestHome.VaultFile);
        Assert.DoesNotContain("plain-password-42", text);
        Assert.DoesNotContain("OPENSSH", text);
        Assert.DoesNotContain("master-password-1", text);
    }

    [Fact]
    public async Task LockedVaultGivesNothingAndTakesNothing()
    {
        await Vault.CreateAsync("m");
        Vault.Set("device:a", Password("pw-a"));
        Vault.Lock();

        Assert.Null(Vault.Get("device:a"));
        Assert.Null(Vault.Snapshot());
        Assert.Throws<InvalidOperationException>(() => Vault.Set("device:b", Password("pw-b")));
    }

    [Fact]
    public async Task TamperedFileDoesNotOpen()
    {
        await Vault.CreateAsync("m");
        Vault.Set("device:a", Password("pw-a"));
        TestHome.ForgetVault();

        var json = JsonNode.Parse(File.ReadAllText(TestHome.VaultFile))!;
        var cipher = Convert.FromBase64String(json["Data"]!["Cipher"]!.GetValue<string>());
        cipher[0] ^= 1;
        json["Data"]!["Cipher"] = Convert.ToBase64String(cipher);
        File.WriteAllText(TestHome.VaultFile, json.ToJsonString());

        Assert.False(await Vault.UnlockAsync("m"));
        Assert.False(Vault.IsUnlocked);
    }

    [Fact]
    public async Task NewMasterPasswordKeepsTheSecrets()
    {
        await Vault.CreateAsync("old");
        Vault.Set("device:a", Password("pw-a"));
        await Vault.ChangePasswordAsync("new");
        TestHome.ForgetVault();

        Assert.False(await Vault.UnlockAsync("old"));
        Assert.True(await Vault.UnlockAsync("new"));
        Assert.Equal("pw-a", Vault.Get("device:a")?.Password);
    }

    [Fact]
    public async Task SecretSealedForSyncOpensOnlyUnderItsOwnRecord()
    {
        await Vault.CreateAsync("m");
        var sealedSecret = Vault.SealForSync("secret:device:a", Password("pw-a"))!;

        Assert.Equal("pw-a", Vault.UnsealFromSync("secret:device:a", sealedSecret)?.Password);
        // Moved to another host's record (a swapped or forged file): refused, not someone else's password.
        Assert.Null(Vault.UnsealFromSync("secret:device:b", sealedSecret));
    }

    [Fact]
    public async Task JoiningTheSharedVaultKeepsThisComputersSecrets()
    {
        // Computer A: the vault the sync folder shares.
        await Vault.CreateAsync("shared-master");
        Vault.Set("device:a", Password("from-a"));
        var share = Vault.ExportShare()!;
        var fromA = Vault.SealForSync("secret:device:a", Vault.Get("device:a")!)!;

        // Computer B: a vault of its own.
        TestHome.Reset();
        await Vault.CreateAsync("own-master");
        Vault.Set("device:b", Password("from-b"));

        Assert.False(await Vault.JoinShareAsync(share, "wrong"));
        Assert.Equal("from-b", Vault.Get("device:b")?.Password);

        Assert.True(await Vault.JoinShareAsync(share, "shared-master"));
        Assert.Equal(share.Id, Vault.Id);
        Assert.Equal("from-b", Vault.Get("device:b")?.Password);
        Assert.Equal("from-a", Vault.UnsealFromSync("secret:device:a", fromA)?.Password);

        TestHome.ForgetVault();
        Assert.False(await Vault.UnlockAsync("own-master"));
        Assert.True(await Vault.UnlockAsync("shared-master"));
        Assert.Equal("from-b", Vault.Get("device:b")?.Password);
    }

    [Fact]
    public async Task MasterPasswordChangedOnAnotherComputerIsAdopted()
    {
        await Vault.CreateAsync("one");
        Vault.Set("device:a", Password("pw-a"));
        var otherComputer = File.ReadAllText(TestHome.VaultFile);
        await Vault.ChangePasswordAsync("two");
        var share = Vault.ExportShare()!;

        // The other computer still has the vault under the old password.
        TestHome.ForgetVault();
        File.WriteAllText(TestHome.VaultFile, otherComputer);
        Vault.AdoptShare(share);
        TestHome.ForgetVault();

        Assert.False(await Vault.UnlockAsync("one"));
        Assert.True(await Vault.UnlockAsync("two"));
        Assert.Equal("pw-a", Vault.Get("device:a")?.Password);
    }
}
