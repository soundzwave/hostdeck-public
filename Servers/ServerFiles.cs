using System.Net;

namespace Hostdeck.Servers;

/// <summary>One file a device takes from the TFTP or HTTP server or puts into its folder, for the tab's list.</summary>
sealed class ServerTransfer
{
    static int lastId;
    long bytes;

    public int Id { get; } = Interlocked.Increment(ref lastId);
    /// <summary>"TFTP" or "HTTP".</summary>
    public required string Protocol { get; init; }
    public required IPEndPoint Client { get; init; }
    /// <summary>The name inside the server folder (forward slashes), or the name as the device sent it when it was refused.</summary>
    public required string Path { get; init; }
    /// <summary>The device sends the file (TFTP write, HTTP PUT/POST); otherwise it takes it.</summary>
    public bool Upload { get; init; }
    /// <summary>Total bytes when known (the file's size, TFTP tsize, HTTP Content-Length).</summary>
    public long? Size { get; set; }
    public long Bytes => Interlocked.Read(ref bytes);
    public DateTime Started { get; } = DateTime.Now;
    public DateTime? Finished { get; private set; }
    /// <summary>Why it failed, in the interface language; null — it went through (or is still going).</summary>
    public string? Error { get; private set; }

    public void Add(long n) => Interlocked.Add(ref bytes, n);

    public void Finish(string? error = null)
    {
        Error = error;
        Finished = DateTime.Now;
    }
}

/// <summary>Names inside the server folder and files arriving into it.</summary>
static class ServerFiles
{
    /// <summary>Uploads are written under this suffix and get their real name once complete.</summary>
    public const string PartSuffix = ".hostdeck-part";

    static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// The full path of <paramref name="requested"/> ("/fw/image.bin", "image.bin", "dir\file") inside
    /// <paramref name="root"/>; the folder itself for "/" or "". Null when the name would leave the folder or is not a
    /// plain Windows name: "..", "C:", "file:stream", device names (NUL, COM1), trailing dots or spaces.
    /// <paramref name="relative"/> is the name with forward slashes.
    /// </summary>
    public static string? Resolve(string root, string requested, out string relative)
    {
        relative = "";
        var parts = requested.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
            if (p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Invalid) >= 0 || DeviceNames.Contains(p.Split('.')[0].TrimEnd()))
                return null; // "." and ".." end with a dot too
        relative = string.Join('/', parts);
        var top = Path.GetFullPath(root);
        if (parts.Length == 0) return top;
        var full = Path.GetFullPath(Path.Combine([top, .. parts]));
        var inside = top.EndsWith(Path.DirectorySeparatorChar) ? top : top + Path.DirectorySeparatorChar;
        return full.StartsWith(inside, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>Files being received: hidden from listings.</summary>
    public static bool IsPart(string name) => name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A file a device is sending: written next to its final place under a temporary name and moved into place by
/// <see cref="Commit"/>, so a broken transfer never leaves half a file under the real name (or spoils the old one).
/// </summary>
sealed class IncomingFile : IDisposable
{
    readonly string target, temp;
    bool committed;

    public FileStream Stream { get; }
    /// <summary>A file with this name was there before.</summary>
    public bool Replaces { get; }

    public IncomingFile(string target)
    {
        if (Directory.Exists(target)) throw new UnauthorizedAccessException(Lang.T("{0} is a folder.", Path.GetFileName(target)));
        this.target = target;
        Replaces = File.Exists(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        temp = $"{target}.{Guid.NewGuid().ToString("N")[..8]}{ServerFiles.PartSuffix}";
        Stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
    }

    public void Commit()
    {
        Stream.Dispose();
        File.Move(temp, target, overwrite: true);
        committed = true;
    }

    public void Dispose()
    {
        Stream.Dispose();
        if (committed) return;
        try { File.Delete(temp); } catch { }
    }

    /// <summary>ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL.</summary>
    public static bool IsDiskFull(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is 112 or 39;
}

/// <summary>Calls the progress report at most a few times a second.</summary>
sealed class ReportThrottle(Action<ServerTransfer> report, ServerTransfer transfer)
{
    const int Interval = 250; // ms
    long last = Environment.TickCount64;

    public void Tick()
    {
        var now = Environment.TickCount64;
        if (now - last < Interval) return;
        last = now;
        report(transfer);
    }
}
