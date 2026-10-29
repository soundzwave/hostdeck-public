namespace Hostdeck.Security;

/// <summary>Keychain bookkeeping on top of the vault: credentials, per-host passwords, migration.</summary>
static class Keychain
{
    /// <summary>Passwords saved by versions before the vault (DPAPI in config.json).</summary>
    public static int LegacySecretCount(AppData data) =>
        data.Devices.Count(d => d.PasswordProtected != null) + (data.Settings.DefaultPasswordProtected != null ? 1 : 0);

    /// <summary>Moves DPAPI passwords from config.json into the vault. The vault must be unlocked.</summary>
    public static void MigrateLegacy(AppData data)
    {
        var s = data.Settings;
        if (s.DefaultCredentialId == null && (s.DefaultUser.Length > 0 || s.DefaultPasswordProtected != null))
        {
            var password = s.LegacyDefaultPassword;
            var def = new Credential { Name = Lang.T("Default"), User = s.DefaultUser, HasPassword = password != null };
            data.Credentials.Add(def);
            if (password != null) Vault.Set(Vault.CredentialKey(def.Id), new VaultSecret { Password = password });
            s.DefaultCredentialId = def.Id;
        }
        s.DefaultUser = "";
        s.DefaultPasswordProtected = null;

        var items = new List<(Device, string, string)>();
        foreach (var d in data.Devices.Where(d => d.PasswordProtected != null))
        {
            if (d.LegacyPassword is { } password) items.Add((d, d.User, password));
            d.PasswordProtected = null;
        }
        Absorb(data, items);
    }

    /// <summary>
    /// Stores logins with passwords for hosts: a pair shared by several hosts becomes one keychain entry
    /// (so a password change is made once), a unique pair becomes the host's own password, and a pair
    /// equal to the default credential just falls back to it. The vault must be unlocked.
    /// </summary>
    public static void Absorb(AppData data, IEnumerable<(Device Device, string User, string Password)> items)
    {
        var def = data.DefaultCredential;
        var defPassword = def == null ? null : Vault.Get(Vault.CredentialKey(def.Id))?.Password;

        foreach (var group in items.GroupBy(i => (i.User, i.Password)).ToList())
        {
            var (user, password) = group.Key;
            var devices = group.Select(g => g.Device).ToList();
            if (def != null && def.User == user && defPassword == password)
            {
                foreach (var d in devices) UseCredential(d, null);
                continue;
            }
            if (devices.Count == 1)
            {
                var d = devices[0];
                d.User = user;
                d.CredentialId = null;
                d.HasPassword = true;
                Vault.Set(Vault.DeviceKey(d.Id), new VaultSecret { Password = password });
                continue;
            }
            var credential = data.Credentials.FirstOrDefault(c =>
                c.User == user && Vault.Get(Vault.CredentialKey(c.Id))?.Password == password);
            if (credential == null)
            {
                credential = new Credential { Name = UniqueName(data, user.Length > 0 ? user : Lang.T("Account")), User = user, HasPassword = true };
                data.Credentials.Add(credential);
                Vault.Set(Vault.CredentialKey(credential.Id), new VaultSecret { Password = password });
            }
            foreach (var d in devices) UseCredential(d, credential.Id);
        }
        Store.Save();
    }

    /// <summary>Points a host at a keychain entry (null — the default one) and drops its own login.</summary>
    public static void UseCredential(Device d, string? credentialId)
    {
        d.CredentialId = credentialId;
        d.User = "";
        if (d.HasPassword && Vault.IsUnlocked) Vault.Set(Vault.DeviceKey(d.Id), null);
        d.HasPassword = false;
    }

    public static string UniqueName(AppData data, string name)
    {
        var candidate = name;
        for (var i = 2; data.Credentials.Any(c => string.Equals(c.Name, candidate, StringComparison.OrdinalIgnoreCase)); i++)
            candidate = $"{name} ({i})";
        return candidate;
    }

    /// <summary>Removes a keychain entry; hosts that used it fall back to the default credential.</summary>
    public static void Delete(AppData data, Credential c)
    {
        foreach (var d in data.Devices.Where(d => d.CredentialId == c.Id)) d.CredentialId = null;
        if (data.Settings.DefaultCredentialId == c.Id) data.Settings.DefaultCredentialId = null;
        data.Credentials.Remove(c);
        if (Vault.IsUnlocked) Vault.Set(Vault.CredentialKey(c.Id), null);
        Store.Save();
    }
}
