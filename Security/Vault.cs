using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hostdeck.Security;

sealed class VaultSecret
{
    public string? Password { get; set; }
    public string? PrivateKey { get; set; }
    public string? Passphrase { get; set; }

    public bool IsEmpty => string.IsNullOrEmpty(Password) && string.IsNullOrEmpty(PrivateKey);
}

/// <summary>
/// Encrypted password store (vault.json next to config.json).
///
/// A random 256-bit vault key encrypts the secrets with AES-256-GCM. The vault key itself is stored
/// wrapped twice: by a key derived from the master password (PBKDF2-SHA256) and, optionally, by a key
/// derived from a Windows Hello signature. Nothing secret is written in the clear; the key lives in
/// memory only while the vault is unlocked.
/// </summary>
static class Vault
{
    const int Iterations = 600_000;
    static readonly byte[] KeyContext = "Hostdeck vault key v1"u8.ToArray();
    static readonly byte[] DataContext = "Hostdeck vault data v1"u8.ToArray();
    static readonly byte[] SyncContext = "Hostdeck sync secret v1"u8.ToArray();

    public sealed class Sealed
    {
        public string Nonce { get; set; } = "";
        public string Cipher { get; set; } = "";
        public string Tag { get; set; } = "";
    }

    /// <summary>
    /// What another computer needs to open the same vault (Sync/SyncService: vault-key.json in the sync folder):
    /// the vault key wrapped by the master password. Never the key itself, never Windows Hello's wrap.
    /// </summary>
    public sealed class Share
    {
        public string Id { get; set; } = "";
        public string Salt { get; set; } = "";
        public int Iterations { get; set; }
        public Sealed PasswordKey { get; set; } = new();

        /// <summary>Changes when the master password does.</summary>
        public string Stamp() => Salt + "/" + PasswordKey.Cipher;
    }

    sealed class VaultFile
    {
        public int Version { get; set; } = 1;
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Salt { get; set; } = "";
        public int Iterations { get; set; } = Vault.Iterations;
        public Sealed PasswordKey { get; set; } = new();
        public Sealed? HelloKey { get; set; }
        public Sealed Data { get; set; } = new();
    }

    static readonly object Sync = new();
    static VaultFile? file;
    static byte[]? key;
    static Dictionary<string, VaultSecret> secrets = new();

    static string FilePath => Path.Combine(Store.RoamingDir, "vault.json");

    /// <summary>Raised on the calling thread after unlock, lock and changes.</summary>
    public static event Action? Changed;

    public static bool Exists => File.Exists(FilePath);
    public static bool IsUnlocked => key != null;
    public static bool HelloEnabled => Header()?.HelloKey != null;
    public static string? Id => Header()?.Id;

    public static string DeviceKey(string deviceId) => "device:" + deviceId;
    public static string CredentialKey(string credentialId) => "credential:" + credentialId;

    static VaultFile? Header()
    {
        if (file == null && Exists) file = JsonSerializer.Deserialize<VaultFile>(File.ReadAllText(FilePath));
        return file;
    }

    public static async Task CreateAsync(string password)
    {
        if (Exists) throw new InvalidOperationException(Lang.T("The vault already exists."));
        var salt = RandomNumberGenerator.GetBytes(16);
        var kek = await Task.Run(() => Derive(password, salt, Iterations));
        var vaultKey = RandomNumberGenerator.GetBytes(32);
        var f = new VaultFile { Salt = Convert.ToBase64String(salt) };
        f.PasswordKey = Seal(kek, vaultKey, Context(KeyContext, f.Id));
        CryptographicOperations.ZeroMemory(kek);
        lock (Sync)
        {
            file = f;
            key = vaultKey;
            secrets = new();
            Persist();
        }
        Changed?.Invoke();
    }

    public static async Task<bool> UnlockAsync(string password)
    {
        var f = Header() ?? throw new InvalidOperationException(Lang.T("The vault has not been created."));
        var kek = await Task.Run(() => Derive(password, Convert.FromBase64String(f.Salt), f.Iterations));
        var ok = Open(f, kek, f.PasswordKey);
        CryptographicOperations.ZeroMemory(kek);
        return ok;
    }

    public static async Task<bool> UnlockWithHelloAsync()
    {
        var f = Header();
        if (f?.HelloKey == null) return false;
        var kek = await WindowsHello.DeriveKeyAsync(f.Id, create: false);
        if (kek == null) return false;
        var ok = Open(f, kek, f.HelloKey);
        CryptographicOperations.ZeroMemory(kek);
        return ok;
    }

    static bool Open(VaultFile f, byte[] kek, Sealed wrapped)
    {
        var vaultKey = Unseal(kek, wrapped, Context(KeyContext, f.Id));
        if (vaultKey == null) return false;
        var json = Unseal(vaultKey, f.Data, Context(DataContext, f.Id));
        if (json == null)
        {
            CryptographicOperations.ZeroMemory(vaultKey);
            return false;
        }
        lock (Sync)
        {
            key = vaultKey;
            secrets = JsonSerializer.Deserialize<Dictionary<string, VaultSecret>>(json) ?? new();
            CryptographicOperations.ZeroMemory(json);
        }
        Changed?.Invoke();
        return true;
    }

    public static void Lock()
    {
        lock (Sync)
        {
            if (key == null) return;
            CryptographicOperations.ZeroMemory(key);
            key = null;
            secrets = new();
        }
        Changed?.Invoke();
    }

    /// <summary>The secret stored under <paramref name="id"/>; null when locked or absent.</summary>
    public static VaultSecret? Get(string id)
    {
        lock (Sync)
            return key != null && secrets.TryGetValue(id, out var s) ? s : null;
    }

    /// <summary>Stores (or with null/empty removes) a secret. The vault must be unlocked.</summary>
    public static void Set(string id, VaultSecret? secret)
    {
        lock (Sync)
        {
            if (key == null) throw new InvalidOperationException(Lang.T("The vault is locked."));
            if (secret == null || secret.IsEmpty) secrets.Remove(id);
            else secrets[id] = secret;
            Persist();
        }
        Changed?.Invoke();
    }

    public static async Task ChangePasswordAsync(string password)
    {
        if (key == null || file == null) throw new InvalidOperationException(Lang.T("The vault is locked."));
        var salt = RandomNumberGenerator.GetBytes(16);
        var kek = await Task.Run(() => Derive(password, salt, Iterations));
        lock (Sync)
        {
            file.Salt = Convert.ToBase64String(salt);
            file.Iterations = Iterations;
            file.PasswordKey = Seal(kek, key, Context(KeyContext, file.Id));
            Persist();
        }
        CryptographicOperations.ZeroMemory(kek);
    }

    /// <summary>Creates a Windows Hello key and wraps the vault key with it. The vault must be unlocked.</summary>
    public static async Task<bool> EnableHelloAsync()
    {
        if (key == null || file == null) throw new InvalidOperationException(Lang.T("The vault is locked."));
        var kek = await WindowsHello.DeriveKeyAsync(file.Id, create: true);
        if (kek == null) return false;
        lock (Sync)
        {
            file.HelloKey = Seal(kek, key, Context(KeyContext, file.Id));
            Persist();
        }
        CryptographicOperations.ZeroMemory(kek);
        Changed?.Invoke();
        return true;
    }

    public static async Task DisableHelloAsync()
    {
        var f = Header();
        if (f?.HelloKey == null) return;
        lock (Sync)
        {
            f.HelloKey = null;
            WriteFile(f);
        }
        await WindowsHello.DeleteKeyAsync(f.Id);
        Changed?.Invoke();
    }

    // ── sharing with other computers (Sync/SyncService) ──

    /// <summary>The local vault's master-password wrap, for the sync folder; null without a vault.</summary>
    public static Share? ExportShare()
    {
        var f = Header();
        return f == null ? null : new Share { Id = f.Id, Salt = f.Salt, Iterations = f.Iterations, PasswordKey = f.PasswordKey };
    }

    /// <summary>The master password was changed on another computer: the same vault key under a new wrap.</summary>
    public static void AdoptShare(Share share)
    {
        lock (Sync)
        {
            var f = Header();
            if (f == null || f.Id != share.Id) return;
            f.Salt = share.Salt;
            f.Iterations = share.Iterations;
            f.PasswordKey = share.PasswordKey;
            WriteFile(f);
        }
    }

    /// <summary>
    /// Opens the shared vault with its master password and makes it this computer's vault. Secrets stored here so
    /// far move into it (a local vault must be unlocked first); Windows Hello has to be turned on again, since its
    /// key belongs to the old vault. False — wrong password.
    /// </summary>
    public static async Task<bool> JoinShareAsync(Share share, string password)
    {
        if (Exists && key == null) throw new InvalidOperationException(Lang.T("The vault is locked."));
        var kek = await Task.Run(() => Derive(password, Convert.FromBase64String(share.Salt), share.Iterations));
        var sharedKey = Unseal(kek, share.PasswordKey, Context(KeyContext, share.Id));
        CryptographicOperations.ZeroMemory(kek);
        if (sharedKey == null) return false;
        var oldHello = Header() is { HelloKey: not null } old ? old.Id : null;
        lock (Sync)
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            file = new VaultFile { Id = share.Id, Salt = share.Salt, Iterations = share.Iterations, PasswordKey = share.PasswordKey };
            key = sharedKey;
            Persist(); // this computer's secrets, now under the shared key
        }
        if (oldHello != null) await WindowsHello.DeleteKeyAsync(oldHello);
        Changed?.Invoke();
        return true;
    }

    /// <summary>A copy of every secret; null while locked.</summary>
    public static Dictionary<string, VaultSecret>? Snapshot()
    {
        lock (Sync)
            return key == null ? null : new(secrets);
    }

    /// <summary>Fingerprint of a secret under the vault key (HMAC): tells changes apart without revealing the secret.</summary>
    public static string? SecretHash(VaultSecret secret)
    {
        lock (Sync)
            return key == null ? null : Convert.ToHexString(HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(secret)));
    }

    /// <summary>A secret encrypted for the sync folder, bound to its record name; null while locked.</summary>
    public static Sealed? SealForSync(string record, VaultSecret secret)
    {
        lock (Sync)
        {
            if (key == null || file == null) return null;
            var json = JsonSerializer.SerializeToUtf8Bytes(secret);
            var result = Seal(key, json, SyncRecordContext(file.Id, record));
            CryptographicOperations.ZeroMemory(json);
            return result;
        }
    }

    /// <summary>A secret from the sync folder; null while locked or when it was not sealed with this vault's key.</summary>
    public static VaultSecret? UnsealFromSync(string record, Sealed sealedSecret)
    {
        lock (Sync)
        {
            if (key == null || file == null) return null;
            var json = Unseal(key, sealedSecret, SyncRecordContext(file.Id, record));
            if (json == null) return null;
            try { return JsonSerializer.Deserialize<VaultSecret>(json); }
            finally { CryptographicOperations.ZeroMemory(json); }
        }
    }

    static byte[] SyncRecordContext(string id, string record) => [.. SyncContext, .. Encoding.UTF8.GetBytes(id + "\n" + record)];

    /// <summary>Several secrets at once (null removes): one write, one <see cref="Changed"/>. The vault must be unlocked.</summary>
    public static void SetMany(IEnumerable<KeyValuePair<string, VaultSecret?>> items)
    {
        lock (Sync)
        {
            if (key == null) throw new InvalidOperationException(Lang.T("The vault is locked."));
            foreach (var (id, secret) in items)
                if (secret == null || secret.IsEmpty) secrets.Remove(id);
                else secrets[id] = secret;
            Persist();
        }
        Changed?.Invoke();
    }

    /// <summary>Moves a secret to a new name (a host or account took the id it has on other computers).</summary>
    public static void Rename(string from, string to)
    {
        lock (Sync)
        {
            if (key == null || !secrets.Remove(from, out var secret)) return;
            secrets[to] = secret;
            Persist();
        }
        Changed?.Invoke();
    }

    // Callers hold Sync and an unlocked key.
    static void Persist()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(secrets);
        file!.Data = Seal(key!, json, Context(DataContext, file.Id));
        CryptographicOperations.ZeroMemory(json);
        WriteFile(file);
    }

    static void WriteFile(VaultFile f)
    {
        Directory.CreateDirectory(Store.RoamingDir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(f, Store.Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    static byte[] Context(byte[] purpose, string id) => [.. purpose, .. Encoding.UTF8.GetBytes(id)];

    static Sealed Seal(byte[] k, byte[] plain, byte[] context)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(k, 16)) aes.Encrypt(nonce, plain, cipher, tag, context);
        return new Sealed { Nonce = Convert.ToBase64String(nonce), Cipher = Convert.ToBase64String(cipher), Tag = Convert.ToBase64String(tag) };
    }

    static byte[]? Unseal(byte[] k, Sealed s, byte[] context)
    {
        try
        {
            var cipher = Convert.FromBase64String(s.Cipher);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(k, 16);
            aes.Decrypt(Convert.FromBase64String(s.Nonce), cipher, Convert.FromBase64String(s.Tag), plain, context);
            return plain;
        }
        catch (CryptographicException)
        {
            return null; // wrong key (password) or tampered file
        }
    }
}
