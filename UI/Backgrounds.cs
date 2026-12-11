using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Hostdeck.UI;

/// <summary>
/// Pictures behind the terminal text. A picked file is copied into the profile under a hash of its content, so
/// moving or deleting the original does not break the tabs, and the pages load it as https://hostdeck.local/bg/&lt;name&gt;.
/// The picture stays on this computer: sync does not carry it.
/// </summary>
static partial class Backgrounds
{
    public const int MaxMegabytes = 25;
    public static string Dir => Path.Combine(Store.RoamingDir, "backgrounds");

    /// <summary>How the picture fills the tab, as the settings and web/terminal.js call it.</summary>
    public static readonly string[] Fits = ["cover", "contain", "stretch", "center", "tile"];

    [GeneratedRegex(@"^[0-9a-f]{16}\.(jpg|png|gif|webp|bmp)$")]
    private static partial Regex StoredName();

    /// <summary>Copies the picture into <see cref="Dir"/> and returns its stored name.</summary>
    /// <exception cref="InvalidDataException">Not a picture or too large; the message is for the user.</exception>
    public static string Import(string path)
    {
        if (new FileInfo(path).Length > MaxMegabytes * 1024L * 1024)
            throw new InvalidDataException(Lang.T("The picture is larger than {0} MB.", MaxMegabytes));
        var bytes = File.ReadAllBytes(path);
        var ext = Sniff(bytes) ?? throw new InvalidDataException(Lang.T("This is not a JPEG, PNG, GIF, WebP or BMP picture."));
        var name = Convert.ToHexStringLower(SHA256.HashData(bytes))[..16] + ext;
        Directory.CreateDirectory(Dir);
        var target = Path.Combine(Dir, name);
        if (!File.Exists(target))
        {
            File.WriteAllBytes(target + ".tmp", bytes);
            File.Move(target + ".tmp", target, overwrite: true);
        }
        return name;
    }

    /// <summary>The picture type by its first bytes (the file's extension may lie).</summary>
    public static string? Sniff(ReadOnlySpan<byte> b) => b switch
    {
        [0xFF, 0xD8, 0xFF, ..] => ".jpg",
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => ".png",
        [(byte)'G', (byte)'I', (byte)'F', (byte)'8', ..] => ".gif",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => ".webp",
        [(byte)'B', (byte)'M', ..] => ".bmp",
        _ => null,
    };

    /// <summary>Deletes stored pictures other than <paramref name="keep"/> (empty — all of them).</summary>
    public static void Prune(string keep)
    {
        if (!Directory.Exists(Dir)) return;
        foreach (var file in Directory.EnumerateFiles(Dir))
            if (!string.Equals(Path.GetFileName(file), keep, StringComparison.OrdinalIgnoreCase))
                try { File.Delete(file); } catch { }
    }

    /// <summary>The page address of a stored picture; null when there is none (or its file is gone).</summary>
    public static string? Url(string name) =>
        StoredName().IsMatch(name) && File.Exists(Path.Combine(Dir, name)) ? "bg/" + name : null;

    /// <summary>A stored picture for the bg/&lt;name&gt; request; null when the name is not one of ours.</summary>
    public static (Stream Stream, string Mime)? Open(string name)
    {
        if (!StoredName().IsMatch(name)) return null;
        try
        {
            // Read whole: WebView2 reads the stream later, and an open file would stop Prune from deleting it.
            var stream = new MemoryStream(File.ReadAllBytes(Path.Combine(Dir, name)), writable: false);
            var mime = Path.GetExtension(name) switch
            {
                ".jpg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => "image/bmp",
            };
            return (stream, mime);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
