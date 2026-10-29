using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Windows.Security.Credentials;
using Windows.Security.Cryptography;

namespace Hostdeck.Security;

/// <summary>
/// Windows Hello as a key source: a per-user Hello key (kept by Windows, usually in the TPM) signs a
/// fixed challenge after PIN/biometric confirmation. RSA PKCS#1 signatures are deterministic, so the
/// hash of the signature is a stable secret that only that Hello key can reproduce.
/// </summary>
static class WindowsHello
{
    /// <summary>
    /// The Hello key of one vault. Keys belong to the Windows user, so a shared name let a second vault
    /// (another HOSTDECK_HOME profile) replace the key of the first one and break its Hello unlock.
    /// </summary>
    static string KeyName(string vaultId) => "Hostdeck.Vault." + vaultId;
    /// <summary>The shared key of vaults that turned Hello on in 0.0.5 and earlier; still opened as a fallback.</summary>
    const string LegacyKeyName = "Hostdeck.Vault";

    public static async Task<bool> IsAvailableAsync()
    {
        try { return await KeyCredentialManager.IsSupportedAsync(); }
        catch { return false; }
    }

    /// <summary>A 32-byte key, or null if Hello is unavailable or the user cancelled.</summary>
    public static async Task<byte[]?> DeriveKeyAsync(string vaultId, bool create)
    {
        try
        {
            if (create) _ = BringPromptToFront();
            var retrieval = create
                ? await KeyCredentialManager.RequestCreateAsync(KeyName(vaultId), KeyCredentialCreationOption.ReplaceExisting)
                : await KeyCredentialManager.OpenAsync(KeyName(vaultId));
            if (!create && retrieval.Status == KeyCredentialStatus.NotFound)
                retrieval = await KeyCredentialManager.OpenAsync(LegacyKeyName);
            if (retrieval.Status != KeyCredentialStatus.Success) return null;

            var challenge = SHA256.HashData(Encoding.UTF8.GetBytes("Hostdeck vault " + vaultId));
            _ = BringPromptToFront();
            var signed = await retrieval.Credential.RequestSignAsync(CryptographicBuffer.CreateFromByteArray(challenge));
            if (signed.Status != KeyCredentialStatus.Success) return null;
            CryptographicBuffer.CopyToByteArray(signed.Result, out var signature);
            var kek = SHA256.HashData(signature);
            CryptographicOperations.ZeroMemory(signature);
            return kek;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Removes the vault's key and the shared one of older versions (which this vault may still use).</summary>
    public static async Task DeleteKeyAsync(string vaultId)
    {
        try { await KeyCredentialManager.DeleteAsync(KeyName(vaultId)); } catch { }
        try { await KeyCredentialManager.DeleteAsync(LegacyKeyName); } catch { }
    }

    /// <summary>For desktop apps the Hello dialog may open behind the window; raise it when it appears.</summary>
    static Task BringPromptToFront() => Task.Run(async () =>
    {
        for (var i = 0; i < 50; i++)
        {
            var prompt = FindWindow("Credential Dialog Xaml Host", null);
            if (prompt != IntPtr.Zero)
            {
                SetForegroundWindow(prompt);
                return;
            }
            await Task.Delay(100);
        }
    });

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
}
