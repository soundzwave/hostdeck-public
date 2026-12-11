using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Hostdeck.Update;
using Xunit;

namespace Hostdeck.Tests;

/// <summary>
/// Copies of this test assembly (an unsigned PE) signed by two throwaway certificates, the way installer\build.ps1
/// signs releases: Set-AuthenticodeSignature in Windows PowerShell. The keys are never stored anywhere.
/// </summary>
public sealed class SignedFiles : IDisposable
{
    public readonly string Dir = Path.Combine(Path.GetTempPath(), "Hostdeck.Tests", "sign-" + Guid.NewGuid().ToString("N"));
    public readonly string ByA, ByB, Unsigned, Tampered;
    public readonly string A, B;

    public SignedFiles()
    {
        Directory.CreateDirectory(Dir);
        var assembly = typeof(SignedFiles).Assembly.Location;
        Unsigned = Copy(assembly, "unsigned.dll");
        ByA = Copy(assembly, "a.dll");
        ByB = Copy(assembly, "b.dll");
        A = Certificate("Hostdeck Test A", Path.Combine(Dir, "a.pfx"));
        B = Certificate("Hostdeck Test B", Path.Combine(Dir, "b.pfx"));

        var script = Path.Combine(Dir, "sign.ps1");
        File.WriteAllText(script, $$"""
            $ErrorActionPreference = 'Stop'
            function Sign($pfx, $file) {
                $cert = New-Object Security.Cryptography.X509Certificates.X509Certificate2($pfx, 'test', 'EphemeralKeySet')
                try {
                    $result = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256
                    if (-not $result.SignerCertificate) { throw "$file was not signed: $($result.StatusMessage)" }
                } finally { $cert.Reset() }
            }
            Sign '{{Path.Combine(Dir, "a.pfx")}}' '{{ByA}}'
            Sign '{{Path.Combine(Dir, "b.pfx")}}' '{{ByB}}'
            """);
        var start = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        // Started from PowerShell 7, the tests inherit its module path, and Windows PowerShell then fails to load
        // its own Microsoft.PowerShell.Security; without the variable it uses its default one.
        start.Environment.Remove("PSModulePath");
        using (var ps = Process.Start(start)!)
        {
            var errors = ps.StandardError.ReadToEndAsync();
            ps.StandardOutput.ReadToEnd();
            if (!ps.WaitForExit(60_000)) throw new TimeoutException("signing took longer than a minute");
            if (ps.ExitCode != 0) throw new InvalidOperationException("signing failed: " + errors.Result);
        }

        // One byte in the middle of the signed file, inside what the signature covers.
        Tampered = Copy(ByA, "tampered.dll");
        var bytes = File.ReadAllBytes(Tampered);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(Tampered, bytes);
    }

    string Copy(string from, string name)
    {
        var to = Path.Combine(Dir, name);
        File.Copy(from, to);
        return to;
    }

    /// <summary>A self-signed code signing certificate in a PFX (password "test"); returns its SHA-256.</summary>
    static string Certificate(string name, string pfx)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pkcs12, "test"));
        return cert.GetCertHashString(HashAlgorithmName.SHA256);
    }

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); }
        catch (IOException) { }
    }
}

public sealed class SignatureTests : IClassFixture<SignedFiles>, IDisposable
{
    readonly SignedFiles files;
    readonly IReadOnlyList<string> saved = Signature.Signers;

    public SignatureTests(SignedFiles files)
    {
        this.files = files;
        TestHome.Reset();
    }

    public void Dispose() => Signature.Signers = saved;

    [Fact]
    public void SignersFileTakesHashesWithColonsSpacesAndComments()
    {
        var hash = new string('a', 64);
        var colons = string.Join(":", Enumerable.Range(0, 32).Select(_ => "BC"));
        var text = $"# comment\r\n{hash}  # current\r\n\r\n {colons}\r\nnot a hash\r\n{new string('c', 63)}\n";

        Assert.Equal([hash.ToUpperInvariant(), colons.Replace(":", "")], Signature.Parse(text));
    }

    [Fact]
    public void ShippedListIsWellFormed()
    {
        // Whatever installer\build.ps1 signs with must be readable from the app's own copy of the list.
        var file = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Update", "signers.txt");
        var lines = File.ReadAllLines(file).Select(l => l.Split('#')[0].Trim()).Where(l => l.Length > 0).ToList();

        Assert.Equal(lines.Count, Signature.Parse(File.ReadAllText(file)).Count);
    }

    [Fact]
    public void WindowsReportsTheCertificateThatMadeTheSignature()
    {
        var (_, signer) = Signature.Check(files.ByA);

        Assert.NotNull(signer);
        Assert.Equal(files.A, signer!.GetCertHashString(HashAlgorithmName.SHA256));
    }

    [Fact]
    public void ListedSignerIsAccepted()
    {
        Signature.Signers = [files.A, files.B];

        Signature.Verify(files.ByA);
        Signature.Verify(files.ByB);
    }

    [Fact]
    public void OtherSignerIsRefusedEvenWithAnIntactSignature()
    {
        Signature.Signers = [files.A];

        var error = Assert.Throws<InvalidDataException>(() => Signature.Verify(files.ByB));
        Assert.Contains("a certificate Hostdeck does not know", error.Message);
        Assert.Contains("Hostdeck Test B", error.Message);
    }

    [Fact]
    public void UnsignedFileIsRefused()
    {
        Signature.Signers = [files.A];

        var error = Assert.Throws<InvalidDataException>(() => Signature.Verify(files.Unsigned));
        Assert.Contains("is not signed", error.Message);
    }

    [Fact]
    public void FileChangedAfterSigningIsRefused()
    {
        Signature.Signers = [files.A];

        var error = Assert.Throws<InvalidDataException>(() => Signature.Verify(files.Tampered));
        Assert.Contains("was changed after it was signed", error.Message);
    }

    [Fact]
    public void EmptyListChecksNothing()
    {
        Signature.Signers = [];

        Signature.Verify(files.Unsigned);
    }

    [Fact]
    public async Task UpdateWithAnotherSignatureIsDeletedAfterDownload()
    {
        Signature.Signers = [files.A];
        using var server = new FileServer(files.ByB);
        var name = $"hostdeck-test-{Guid.NewGuid():N}.msi";
        var release = new Release("9.9.9", "", null, server.Url, name, server.Sha256, server.Url);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Updater.DownloadAsync(release, _ => { }));

        Assert.Contains("a certificate Hostdeck does not know", error.Message);
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "Hostdeck", "update", name)));
    }

    [Fact]
    public async Task SignedUpdateIsDownloaded()
    {
        Signature.Signers = [files.A];
        using var server = new FileServer(files.ByA);
        var release = new Release("9.9.9", "", null, server.Url, $"hostdeck-test-{Guid.NewGuid():N}.msi", server.Sha256, server.Url);

        var path = await Updater.DownloadAsync(release, _ => { });
        try
        {
            Assert.Equal(File.ReadAllBytes(files.ByA), File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Serves one file over http://localhost (no admin rights needed for that prefix).</summary>
    sealed class FileServer : IDisposable
    {
        readonly HttpListener listener = new();
        public readonly string Url;
        public readonly string Sha256;

        public FileServer(string file)
        {
            var bytes = File.ReadAllBytes(file);
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://localhost:{port}/update.msi";
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    try
                    {
                        var context = await listener.GetContextAsync();
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(bytes);
                        context.Response.Close();
                    }
                    catch (Exception) when (!listener.IsListening)
                    {
                    }
                }
            });
        }

        public void Dispose() => listener.Close();
    }
}
