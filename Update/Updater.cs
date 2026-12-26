using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Hostdeck.Update;

/// <summary>A Hostdeck release on GitHub (made by .github/workflows/release.yml from a vX.Y.Z tag).</summary>
sealed record Release(string Version, string Notes, DateTime? Date, string? MsiUrl, string? MsiName, string? Sha256, string PageUrl);

/// <summary>
/// Updates from the GitHub repository's releases (no login needed). The MSI must match the SHA-256 that the release
/// workflow wrote into the notes (or GitHub's own asset digest) and, when Update/signers.txt lists certificates, be
/// signed by one of them (<see cref="Signature"/>); it is installed by msiexec after Hostdeck exits, and Hostdeck is
/// started again.
/// </summary>
static partial class Updater
{
    public const string Repository = "soundzwave/hostdeck-public";
    public const string ProjectPage = "https://github.com/" + Repository;
    public const string ReleasesPage = ProjectPage + "/releases";

    /// <summary>HOSTDECK_UPDATE_API points the check at another "latest release" endpoint (tests).</summary>
    static string LatestUrl => Environment.GetEnvironmentVariable("HOSTDECK_UPDATE_API")
                               ?? $"https://api.github.com/repos/{Repository}/releases/latest";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        // GitHub's API refuses requests without a User-Agent.
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Hostdeck/{UI.HomeView.Version}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    public static Release? Latest { get; private set; }
    public static string? Error { get; private set; }
    public static DateTime? Checked { get; private set; }
    public static bool Checking { get; private set; }
    /// <summary>Download progress 0–100 while an update is being fetched, otherwise null.</summary>
    public static int? Progress { get; set; }

    public static string Current => UI.HomeView.Version;
    public static bool Available => Latest != null && IsNewer(Latest.Version, Current);

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.]+))?")]
    private static partial Regex VersionPattern();
    [GeneratedRegex(@"SHA256:\s*([0-9a-fA-F]{64})")]
    private static partial Regex HashPattern();

    /// <summary>Semantic order: 0.0.10 &gt; 0.0.9, and a release is newer than its own pre-release (0.1.0 &gt; 0.1.0-alpha).</summary>
    public static bool IsNewer(string candidate, string current)
    {
        var a = VersionPattern().Match(candidate.TrimStart('v'));
        var b = VersionPattern().Match(current.TrimStart('v'));
        if (!a.Success) return false;
        if (!b.Success) return true;
        for (var i = 1; i <= 3; i++)
        {
            var x = int.Parse(a.Groups[i].Value);
            var y = int.Parse(b.Groups[i].Value);
            if (x != y) return x > y;
        }
        var (la, lb) = (a.Groups[4].Value, b.Groups[4].Value);
        if (la == lb) return false;
        if (la.Length == 0) return true;
        if (lb.Length == 0) return false;
        return string.CompareOrdinal(la, lb) > 0; // alpha < beta < rc
    }

    public static async Task CheckAsync()
    {
        if (Checking) return;
        Checking = true;
        try
        {
            using var response = await Http.GetAsync(LatestUrl);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Latest = null;
                Error = Lang.T("No Hostdeck releases on GitHub yet.");
                return;
            }
            response.EnsureSuccessStatusCode();
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
            string Str(JsonNode? n, string name) => n?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            var body = Str(json, "body");
            var msi = (json?["assets"]?.AsArray() ?? [])
                .FirstOrDefault(a => Str(a, "name").EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
            var hash = HashPattern().Match(body);
            var digest = msi == null ? "" : Str(msi, "digest"); // "sha256:<hex>" on newer releases
            Latest = new Release(
                Str(json, "tag_name").TrimStart('v'),
                HashPattern().Replace(body, "").Trim(),
                DateTime.TryParse(Str(json, "published_at"), out var date) ? date : null,
                msi == null ? null : Str(msi, "browser_download_url") is { Length: > 0 } link ? link : null,
                msi == null ? null : Str(msi, "name"),
                hash.Success ? hash.Groups[1].Value.ToLowerInvariant()
                    : digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest[7..].ToLowerInvariant() : null,
                Str(json, "html_url") is { Length: > 0 } page ? page : ReleasesPage);
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex is TaskCanceledException ? Lang.T("GitHub did not answer within 30 seconds.") : Lang.T("GitHub is not reachable: {0}", ex.Message);
        }
        finally
        {
            Checking = false;
            Checked = DateTime.Now;
        }
    }

    /// <summary>Downloads the release's MSI into the temp folder; it must match the SHA-256 from the notes.</summary>
    public static async Task<string> DownloadAsync(Release release, Action<int> progress)
    {
        if (release.MsiUrl == null || release.MsiName == null) throw new InvalidOperationException(Lang.T("The release has no MSI."));
        if (release.Sha256 == null) throw new InvalidOperationException(Lang.T("The release notes have no SHA256 — an unchecked file is not installed."));
        var folder = Path.Combine(Path.GetTempPath(), "Hostdeck", "update");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileName(release.MsiName));

        using var response = await Http.GetAsync(release.MsiUrl, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var input = await response.Content.ReadAsStreamAsync())
        await using (var output = File.Create(path))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            int n, shown = -1;
            while ((n = await input.ReadAsync(buffer)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, n));
                sha.AppendData(buffer, 0, n);
                done += n;
                var percent = total > 0 ? (int)(done * 100 / total) : 0;
                if (percent != shown) progress(shown = percent);
            }
        }
        var actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if (actual != release.Sha256)
        {
            File.Delete(path);
            throw new InvalidOperationException(Lang.T("The downloaded file does not match the release (SHA256 {0}… instead of {1}…).", actual[..12], release.Sha256[..12]));
        }
        // The hash comes from the same release as the file, so it only proves the download is whole;
        // the signature proves who built it.
        try
        {
            Signature.Verify(path);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
        return path;
    }

    /// <summary>
    /// Waits for this process to exit, installs the MSI with a progress bar (no questions: the same
    /// per-user product, replaced by MajorUpgrade) and starts the installed Hostdeck again.
    /// </summary>
    public static void InstallAfterExit(string msi)
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Hostdeck", "Hostdeck.exe");
        var dialog = $$"""
            function Show-UpdateMessage($message, $icon) {
                Add-Type -AssemblyName System.Windows.Forms
                [void][System.Windows.Forms.MessageBox]::Show($message, {{Quote(Lang.T("Hostdeck — update"))}}, 'OK', $icon)
            }
            """;
        var script = dialog + "\n" + BuildInstallScript(msi, exe, Environment.ProcessId);
        Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    internal static string BuildInstallScript(string msi, string exe, int processId)
    {
        var launchFailed = Lang.T("Could not start Windows Installer. {0}");
        var installFailed = Lang.T("The update was not installed: {0}", Lang.T("Windows Installer returned code {0}."));
        var rebootRequired = Lang.T("Restart Windows to finish installing the Hostdeck update.");
        return $$"""
            Wait-Process -Id {{processId}} -ErrorAction SilentlyContinue
            try {
                $installer = Start-Process msiexec.exe -ArgumentList ('/i "{0}" /passive /norestart' -f {{Quote(msi)}}) -Wait -PassThru -ErrorAction Stop
            }
            catch {
                Show-UpdateMessage ({{Quote(launchFailed)}} -f $_.Exception.Message) 'Error'
                exit 1
            }
            $code = $installer.ExitCode
            if ($code -eq 0) {
                if (Test-Path -LiteralPath {{Quote(exe)}}) { Start-Process {{Quote(exe)}} }
            }
            elseif ($code -eq 3010) {
                Show-UpdateMessage {{Quote(rebootRequired)}} 'Information'
            }
            elseif ($code -ne 1641) {
                Show-UpdateMessage ({{Quote(installFailed)}} -f $code) 'Error'
            }
            exit $code
            """;
    }
}
