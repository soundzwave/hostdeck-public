using Hostdeck.Security;

namespace Hostdeck.UI;

/// <summary>What a connection logs in with.</summary>
sealed record Login(string User, string? Password, string? PrivateKey, string? Passphrase, string KeyFile)
{
    public bool HasSecret => Password != null || PrivateKey != null || KeyFile.Length > 0;
}

static class Credentials
{
    /// <summary>
    /// The host's login: its keychain entry, else its own login/password, else the default keychain
    /// entry (when the host has no login of its own or the same one). Opens the vault when a stored
    /// secret is needed and asks when something required is missing or <paramref name="ask"/> is set.
    /// Null when the user cancels. Without <paramref name="prompt"/> it never asks and may return an incomplete login.
    /// </summary>
    public static async Task<Login?> ResolveAsync(Device d, AppData data, IWin32Window? owner, bool ask,
        bool needSecret = true, bool prompt = true)
    {
        var def = data.DefaultCredential;
        var credential = data.FindCredential(d.CredentialId)
                         ?? (!d.HasPassword && d.KeyFile.Length == 0 && def != null && (d.User.Length == 0 || d.User == def.User) ? def : null);
        var user = d.User.Length > 0 ? d.User : credential?.User ?? "";
        string? password = null, key = null, passphrase = null;

        var stored = credential != null ? credential.HasPassword || credential.KeyType.Length > 0 : d.HasPassword;
        if (!ask && stored && await VaultUi.EnsureUnlockedAsync(owner))
        {
            var secret = Vault.Get(credential != null ? Vault.CredentialKey(credential.Id) : Vault.DeviceKey(d.Id));
            password = secret?.Password;
            key = secret?.PrivateKey;
            passphrase = secret?.Passphrase;
        }
        if (!ask && password == null && key == null)
        {
            // Passwords from before the vault keep working until they are migrated.
            password = d.LegacyPassword;
            if (password == null && credential == null && (d.User.Length == 0 || d.User == data.Settings.DefaultUser))
            {
                password = data.Settings.LegacyDefaultPassword;
                if (user.Length == 0) user = data.Settings.DefaultUser;
            }
        }

        var login = new Login(user, password, key, passphrase, d.KeyFile);
        if (!prompt || (!ask && user.Length > 0 && (login.HasSecret || !needSecret))) return login;

        using var dlg = new CredentialsDialog(d.Title, user, password, canSave: data.Devices.Contains(d));
        if (dlg.ShowDialog(owner) != DialogResult.OK) return null;
        if (dlg.SaveToDevice) await SaveOwnAsync(d, data, owner, dlg.User, dlg.Password);
        return login with { User = dlg.User, Password = dlg.Password };
    }

    /// <summary>VNC password: the host's own one or its keychain entry's (never the default), else asks.</summary>
    public static async Task<string?> VncPasswordAsync(Device d, AppData data, IWin32Window? owner, bool ask)
    {
        if (!ask)
        {
            var credential = data.FindCredential(d.CredentialId);
            if ((d.HasPassword || credential?.HasPassword == true) && await VaultUi.EnsureUnlockedAsync(owner))
            {
                var secret = Vault.Get(d.HasPassword ? Vault.DeviceKey(d.Id) : Vault.CredentialKey(credential!.Id));
                if (secret?.Password is { } p) return p;
            }
            if (d.LegacyPassword is { } legacy) return legacy;
        }
        using var dlg = new CredentialsDialog(d.Title, null, null, canSave: data.Devices.Contains(d), passwordOnly: true);
        if (dlg.ShowDialog(owner) != DialogResult.OK) return null;
        if (dlg.SaveToDevice) await SaveOwnAsync(d, data, owner, d.User, dlg.Password);
        return dlg.Password;
    }

    /// <summary>Saves a login/password as the host's own (creating or opening the vault as needed).</summary>
    public static async Task<bool> SaveOwnAsync(Device d, AppData data, IWin32Window? owner, string user, string password)
    {
        if (!await VaultUi.EnsureUnlockedAsync(owner, create: true)) return false;
        Vault.Set(Vault.DeviceKey(d.Id), new VaultSecret { Password = password });
        d.User = user;
        d.HasPassword = true;
        d.CredentialId = null;
        d.PasswordProtected = null;
        Store.Save();
        return true;
    }
}
