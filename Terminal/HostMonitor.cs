using System.Globalization;
using System.Text.RegularExpressions;

namespace Hostdeck.Terminal;

enum HostSystem { Unknown, RouterOs, Linux }

/// <summary>One reading of a host's resources; null — not known (yet) for this system. Sizes in bytes.</summary>
sealed record HostStats
{
    public double? Cpu { get; init; }
    /// <summary>Linux load average: 1, 5 and 15 minutes.</summary>
    public double[]? Load { get; init; }
    public long? MemUsed { get; init; }
    public long? MemTotal { get; init; }
    public long? DiskUsed { get; init; }
    public long? DiskTotal { get; init; }
    public TimeSpan? Uptime { get; init; }
    /// <summary>Linux: bytes per second over all interfaces but lo.</summary>
    public double? RxRate { get; init; }
    public double? TxRate { get; init; }
    /// <summary>"RouterOS 7.16.1 · RB5009UG+S+" or "Linux".</summary>
    public string System { get; init; } = "";
    /// <summary>Linux: where the CPU time and memory go (the bar's tooltip), so the figures can be checked against top/htop.</summary>
    public string Detail { get; init; } = "";
}

/// <summary>
/// Resources of the host behind an SSH tab, read with one command on a separate exec channel:
/// RouterOS <c>/system resource print</c>, Linux /proc and df. Linux CPU load and network rates are the
/// difference between two readings, so the first reading has none.
/// </summary>
sealed class HostMonitor
{
    /// <summary>Tells the system apart: Linux answers "Linux", RouterOS "bad command name uname".</summary>
    public const string DetectCommand = "uname -s";
    const string RouterOsCommand = "/system resource print";
    const string LinuxCommand =
        "echo '#stat'; head -1 /proc/stat; echo '#mem'; grep -E '^(MemTotal|MemFree|MemAvailable|Buffers|Cached|SReclaimable|Shmem):' /proc/meminfo; " +
        "echo '#up'; cat /proc/uptime; echo '#load'; cat /proc/loadavg; echo '#df'; df -Pk / | tail -1; " +
        "echo '#net'; tail -n +3 /proc/net/dev";

    /// <summary>The previous /proc/stat cpu counters: user nice system idle iowait irq softirq steal.</summary>
    long[]? cpuBefore;
    long cpuAt;
    /// <summary>
    /// Readings further apart than this (the tab was hidden, polling paused) start over instead of showing the
    /// average of the whole pause as the current load.
    /// </summary>
    const long MaxGapMs = 15_000;
    (long Rx, long Tx, long At)? netBefore;

    public HostSystem System { get; set; }
    public string Command => System == HostSystem.RouterOs ? RouterOsCommand : LinuxCommand;
    /// <summary>The last reading lacks what needs a second one (Linux CPU and network).</summary>
    public bool WantsSecondReading { get; private set; }

    public static HostSystem Detect(string output) =>
        output.TrimStart().StartsWith("Linux", StringComparison.Ordinal) ? HostSystem.Linux
        : output.Contains("bad command name", StringComparison.Ordinal) ? HostSystem.RouterOs
        : HostSystem.Unknown;

    /// <summary>Null when the output is not what <see cref="System"/> prints (wrong system).</summary>
    public HostStats? Parse(string output, long nowMs) => System switch
    {
        HostSystem.RouterOs => ParseRouterOs(output),
        HostSystem.Linux => ParseLinux(output, nowMs),
        _ => null,
    };

    static HostStats? ParseRouterOs(string output)
    {
        var v = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in output.Split('\n'))
        {
            var i = raw.IndexOf(':');
            if (i > 0) v.TryAdd(raw[..i].Trim(), raw[(i + 1)..].Trim());
        }
        if (!v.ContainsKey("cpu-load") && !v.ContainsKey("total-memory")) return null;
        string? Get(string key) => v.TryGetValue(key, out var s) ? s : null;
        long? Used(string free, string total) =>
            Size(Get(total)) is { } t && Size(Get(free)) is { } f ? t - f : null;

        var version = Get("version")?.Split(' ')[0];
        return new HostStats
        {
            Cpu = Get("cpu-load") is { } load && double.TryParse(load.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu) ? cpu : null,
            MemUsed = Used("free-memory", "total-memory"),
            MemTotal = Size(Get("total-memory")),
            DiskUsed = Used("free-hdd-space", "total-hdd-space"),
            DiskTotal = Size(Get("total-hdd-space")),
            Uptime = RouterOsUptime(Get("uptime")),
            System = string.Join(" · ", new[] { version != null ? "RouterOS " + version : "RouterOS", Get("board-name") }.Where(s => !string.IsNullOrEmpty(s))),
        };
    }

    static readonly Regex SizeRx = new(@"^([\d.]+)\s*(B|KiB|MiB|GiB|TiB)?$", RegexOptions.CultureInvariant);

    /// <summary>"812.4MiB" → bytes.</summary>
    static long? Size(string? s)
    {
        if (s == null || SizeRx.Match(s) is not { Success: true } m ||
            !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        var unit = m.Groups[2].Value switch { "KiB" => 1L << 10, "MiB" => 1L << 20, "GiB" => 1L << 30, "TiB" => 1L << 40, _ => 1L };
        return (long)(n * unit);
    }

    static readonly Regex UptimeRx = new(@"^(?:(\d+)w)?(?:(\d+)d)?(?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?$", RegexOptions.CultureInvariant);

    /// <summary>RouterOS 7 "1w2d3h4m5s", RouterOS 6 "2w1d03:23:45".</summary>
    static TimeSpan? RouterOsUptime(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var clock = TimeSpan.Zero;
        var colon = s.IndexOf(':');
        if (colon > 0)
        {
            var start = colon;
            while (start > 0 && char.IsDigit(s[start - 1])) start--;
            if (!TimeSpan.TryParseExact(s[start..], @"hh\:mm\:ss", CultureInfo.InvariantCulture, out clock)) return null;
            s = s[..start];
        }
        if (UptimeRx.Match(s) is not { Success: true } m) return null;
        int G(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
        return new TimeSpan(G(1) * 7 + G(2), G(3), G(4), G(5)) + clock;
    }

    HostStats? ParseLinux(string output, long nowMs)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith('#')) sections[line[1..]] = current = [];
            else if (line.Trim().Length > 0) current?.Add(line);
        }
        if (!sections.ContainsKey("stat") || !sections.ContainsKey("mem")) return null;
        IEnumerable<string> Lines(string name) => sections.TryGetValue(name, out var l) ? l : [];
        static long[] Numbers(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1).Where(n => n >= 0).ToArray();
        static double? Real(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

        // cpu  user nice system idle iowait irq softirq steal guest guest_nice (guest is already in user).
        // Busy = everything but idle and iowait, as top and htop count it.
        double? cpu = null;
        var detail = new List<string>();
        if (Lines("stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal)) is { } stat &&
            Numbers(stat[4..]) is { Length: >= 4 } read)
        {
            var t = read.Take(8).Concat(Enumerable.Repeat(0L, Math.Max(0, 8 - read.Length))).ToArray();
            if (cpuBefore is { } b && t.Sum() > b.Sum() && nowMs - cpuAt <= MaxGapMs)
            {
                var d = t.Zip(b, (now, before) => Math.Max(0, now - before)).ToArray();
                double span = d.Sum();
                double Share(params int[] i) => 100.0 * i.Sum(k => d[k]) / span;
                cpu = Math.Clamp(100 - Share(3, 4), 0, 100);
                detail.Add($"CPU: user {Share(0, 1):0.#}% · system {Share(2, 5, 6):0.#}% · iowait {Share(4):0.#}% · steal {Share(7):0.#}% · idle {Share(3):0.#}%");
            }
            cpuBefore = t;
            cpuAt = nowMs;
        }

        long? Kb(string key) => Lines("mem").FirstOrDefault(l => l.StartsWith(key + ":", StringComparison.Ordinal)) is { } l &&
            Numbers(l[(key.Length + 1)..]) is [var n, ..] ? n * 1024 : null;
        var memTotal = Kb("MemTotal");
        var memAvailable = Kb("MemAvailable");
        // Used as htop and free count it: total − free − buffers − (cached + reclaimable slab − shared memory).
        long? memUsed = memTotal - memAvailable;
        if (memTotal is { } mt && Kb("MemFree") is { } free && Kb("Buffers") is { } buffers && Kb("Cached") is { } cached)
        {
            var cache = cached + (Kb("SReclaimable") ?? 0) - (Kb("Shmem") ?? 0);
            memUsed = Math.Max(0, mt - free - buffers - cache);
            detail.Add($"RAM: used {Mb(memUsed.Value)} · buffers/cache {Mb(buffers + cache)} · free {Mb(free)}" +
                       (memAvailable is { } avail ? $" · available {Mb(avail)}" : ""));
        }

        // Filesystem 1024-blocks Used Available Capacity Mounted-on
        long? diskUsed = null, diskTotal = null;
        if (Lines("df").FirstOrDefault() is { } df && df.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 6 } f &&
            long.TryParse(f[1], out var blocks) && long.TryParse(f[2], out var used))
        {
            diskTotal = blocks * 1024;
            diskUsed = used * 1024;
        }

        // "  eth0: rx_bytes packets errs drop fifo frame compressed multicast tx_bytes …"
        double? rx = null, tx = null;
        long rxSum = 0, txSum = 0;
        var any = false;
        foreach (var l in Lines("net"))
        {
            var colon = l.IndexOf(':');
            if (colon < 0 || l[..colon].Trim() == "lo" || Numbers(l[(colon + 1)..]) is not { Length: >= 9 } n) continue;
            rxSum += n[0];
            txSum += n[8];
            any = true;
        }
        if (any)
        {
            if (netBefore is { } b && nowMs > b.At && nowMs - b.At <= MaxGapMs && rxSum >= b.Rx && txSum >= b.Tx)
            {
                var seconds = (nowMs - b.At) / 1000.0;
                rx = (rxSum - b.Rx) / seconds;
                tx = (txSum - b.Tx) / seconds;
            }
            netBefore = (rxSum, txSum, nowMs);
        }

        WantsSecondReading = cpu == null && cpuBefore != null;
        return new HostStats
        {
            Cpu = cpu,
            Load = Lines("load").FirstOrDefault()?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 3 } la &&
                   la.Take(3).Select(Real).ToArray() is var loads && loads.All(x => x != null) ? loads.Select(x => x!.Value).ToArray() : null,
            MemUsed = memUsed,
            MemTotal = memTotal,
            DiskUsed = diskUsed,
            DiskTotal = diskTotal,
            Uptime = Real(Lines("up").FirstOrDefault()?.Split(' ')[0]) is { } up ? TimeSpan.FromSeconds(up) : null,
            RxRate = rx,
            TxRate = tx,
            System = "Linux",
            Detail = string.Join("\n", detail),
        };
    }

    static string Mb(long bytes) => (bytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MiB";
}
