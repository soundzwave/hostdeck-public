using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Hostdeck.Update;

/// <summary>
/// Authenticode check of a downloaded update. The signature must be intact and made by a certificate listed in
/// Update/signers.txt (SHA-256 of the certificate). That list is what Hostdeck trusts, not the Windows certificate
/// store: a computer that does not know the issuing CA still accepts the update, and a certificate from any other
/// CA, even a trusted one, is refused. With an empty list nothing is checked (builds made before signing).
/// </summary>
static class Signature
{
    /// <summary>The certificates of signers.txt; tests replace them.</summary>
    internal static IReadOnlyList<string> Signers { get; set; } = Parse(ReadResource());

    /// <summary>Upper-case hex SHA-256 values from the file's lines; "#" starts a comment, ":" and spaces are ignored.</summary>
    internal static List<string> Parse(string text) =>
        text.Split('\n')
            .Select(line => new string(line.Split('#')[0].Where(c => !char.IsWhiteSpace(c) && c != ':').ToArray()).ToUpperInvariant())
            .Where(hash => hash.Length == 64 && hash.All(Uri.IsHexDigit))
            .ToList();

    static string ReadResource()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("signers.txt");
        return stream == null ? "" : new StreamReader(stream).ReadToEnd();
    }

    /// <summary>Throws with a message for the user unless the file is signed by one of <see cref="Signers"/>.</summary>
    public static void Verify(string path)
    {
        if (Signers.Count == 0) return;
        var (status, signer) = Check(path);
        using (signer)
        {
            switch (status)
            {
                // Intact signature. The chain may end in a root this computer does not trust or may not be built at
                // all without the network: the certificate itself is checked against the list below.
                case Ok or UntrustedRoot or Chaining:
                    if (signer == null) throw new InvalidDataException(Lang.T("Windows does not accept the update file’s signature (0x{0}) — Hostdeck will not install it.", status.ToString("X8")));
                    if (!Signers.Contains(signer.GetCertHashString(HashAlgorithmName.SHA256)))
                        throw new InvalidDataException(Lang.T("The update file is signed by a certificate Hostdeck does not know ({0}) — Hostdeck will not install it.", signer.GetNameInfo(X509NameType.SimpleName, false)));
                    return;
                case NoSignature or SubjectFormUnknown or ProviderUnknown:
                    throw new InvalidDataException(Lang.T("The update file is not signed — Hostdeck will not install it."));
                case BadDigest or BadSignature or CertSignature:
                    throw new InvalidDataException(Lang.T("The update file was changed after it was signed — Hostdeck will not install it."));
                default:
                    throw new InvalidDataException(Lang.T("Windows does not accept the update file’s signature (0x{0}) — Hostdeck will not install it.", status.ToString("X8")));
            }
        }
    }

    const uint Ok = 0;
    const uint ProviderUnknown = 0x800B0001, SubjectFormUnknown = 0x800B0003, NoSignature = 0x800B0100;
    const uint BadSignature = 0x80090006, CertSignature = 0x80096004, BadDigest = 0x80096010;
    const uint UntrustedRoot = 0x800B0109, Chaining = 0x800B010A;

    /// <summary>
    /// WinVerifyTrust's verdict and the certificate whose key made the signature it checked (null without one).
    /// Revocation is not checked and nothing is downloaded: the list of signers decides, not the CA.
    /// </summary>
    internal static (uint Status, X509Certificate2? Signer) Check(string path)
    {
        var name = Marshal.StringToCoTaskMemUni(Path.GetFullPath(path));
        var file = Marshal.AllocCoTaskMem(Marshal.SizeOf<FileInfo>());
        try
        {
            Marshal.StructureToPtr(new FileInfo { Size = (uint)Marshal.SizeOf<FileInfo>(), Path = name }, file, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(),
                UiChoice = 2,          // WTD_UI_NONE
                RevocationChecks = 0,  // WTD_REVOKE_NONE
                UnionChoice = 1,       // WTD_CHOICE_FILE
                File = file,
                StateAction = 1,       // WTD_STATEACTION_VERIFY: keep the state to read the signer from
                ProviderFlags = 0x10 | 0x1000, // WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var action = GenericVerifyV2;
            var status = (uint)WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            try
            {
                return (status, SignerOf(data.StateData));
            }
            finally
            {
                data.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(file);
            Marshal.FreeCoTaskMem(name);
        }
    }

    static X509Certificate2? SignerOf(IntPtr state)
    {
        if (state == IntPtr.Zero) return null;
        var provider = WTHelperProvDataFromStateData(state);
        if (provider == IntPtr.Zero) return null;
        var signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == IntPtr.Zero) return null;
        // CRYPT_PROVIDER_CERT: DWORD cbStruct, then PCCERT_CONTEXT pCert (pointer-aligned).
        var first = WTHelperGetProvCertFromChain(signer, 0);
        var context = first == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(first, IntPtr.Size);
        return context == IntPtr.Zero ? null : new X509Certificate2(context); // copies the context
    }

    static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    /// <summary>WINTRUST_FILE_INFO.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct FileInfo
    {
        public uint Size;
        public IntPtr Path;
        public IntPtr Handle;
        public IntPtr KnownSubject;
    }

    /// <summary>WINTRUST_DATA.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint cert);
}
