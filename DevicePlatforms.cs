using System.Text.RegularExpressions;

namespace Hostdeck;

/// <summary>SSH evidence belongs to the endpoint at the time of the connection.</summary>
sealed record DevicePlatformObservation(string Id, string Host, int Port, string? JumpHostId)
{
    public static DevicePlatformObservation For(Device device, string id) =>
        new(id, device.Host, device.SshPort, device.JumpHostId);

    public bool Matches(Device device) => Port == device.SshPort && JumpHostId == device.JumpHostId &&
        string.Equals(Host, device.Host, StringComparison.OrdinalIgnoreCase);
}

sealed class DevicePlatform(string id, string name, bool network, string? icon, string aliases)
{
    readonly Regex pattern = new($@"(?:^|[^\p{{L}}\p{{N}}])(?:{aliases})(?:$|[^\p{{L}}\p{{N}}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public string Id { get; } = id;
    public string Name { get; } = name;
    public bool Network { get; } = network;
    public string Icon { get; } = icon ?? (network ? "network" : "server");
    public bool Matches(string text) => pattern.IsMatch(text);
}

static class DevicePlatforms
{
    // Specific network brands and distributions precede generic operating systems.
    public static IReadOnlyList<DevicePlatform> All { get; } =
    [
        new("mikrotik", "MikroTik / RouterOS", true, "mikrotik", @"mikro[ -]?tik|микротик|routeros|routerboard|(?:rb|ccr|crs|css)\d{3,5}[a-z0-9+]*"),
        new("cisco", "Cisco", true, "cisco", @"cisco|циско|ios[ -]?xe|ios[ -]?xr|nx[ -]?os|catalyst|(?:ws-)?c(?:29|35|36|37|38|92|93|94|95)\d{2}[a-z]*"),
        new("aruba", "HPE Aruba", true, "aruba", @"aruba(?:os)?|аруба|aos-cx|procurve"),
        new("snr", "SNR", true, null, @"snr|снр"),
        new("eltex", "Eltex", true, null, @"eltex|эл[ь]?текс|(?:mes|esr)[ -]?\d{2,5}[a-z]{0,3}"),
        new("qtech", "QTECH", true, null, @"qtech|q-tech|qsw[ -]?\d{3,5}[a-z]*|qsr[ -]?\d{3,5}[a-z]*"),
        new("b4com", "B4COM", true, null, @"b4[ -]?com|бифорком"),
        new("aquarius", "Аквариус / Aquarius", true, null, @"aquarius|аквариус|aqnos|aq-n[356]\d{3}"),
        new("bulat", "Булат / Bulat", true, null, @"bulat|булат"),
        new("nateks", "НАТЕКС / Nateks", true, null, @"nateks|натекс|netxpert"),
        new("yadro", "YADRO", true, null, @"yadro|ядро|kornfeld"),
        new("nsg", "NSG", true, null, @"nsg|эн[ -]эс[ -]джи"),
        new("vector", "Вектор Технологии", true, null, @"вектор[ -]технологии|vector[ -]core[ -]switch"),
        new("nerpa", "Nerpa", true, null, @"nerpa|нерпа"),
        new("juniper", "Juniper / Junos", true, "junipernetworks", @"juniper|junos|(?:ex|qfx|srx|mx)\d{3,5}[a-z]*"),
        new("fortinet", "Fortinet / FortiOS", true, "fortinet", @"fortinet|forti(?:gate|os|switch|ap)(?:\d+[a-z]*)?"),
        new("huawei", "Huawei", true, "huawei", @"huawei|vrp|quidway|cloudengine"),
        new("h3c", "H3C / Comware", true, null, @"h3c|comware"),
        new("ubiquiti", "Ubiquiti / UniFi", true, "ubiquiti", @"ubiquiti|unifi|edgeos|edgerouter|edgeswitch|airmax|airos"),
        new("tplink", "TP-Link / Omada", true, "tplink", @"tp[ -]?link|omada|(?:tl-sg|tl-er)\d+[a-z]*"),
        new("dlink", "D-Link", true, null, @"d[ -]?link|d(?:gs|es|xs)[ -]?\d{3,5}[a-z]*"),
        new("keenetic", "Keenetic", true, null, @"keenetic|кинетик|kn-\d{4}"),
        new("zyxel", "Zyxel", true, null, @"zyxel|zywall"),
        new("arista", "Arista", true, null, @"arista"),
        new("edgecore", "Edgecore", true, null, @"edge[ -]?core"),
        new("openwrt", "OpenWrt", true, "openwrt", @"openwrt|lede"),
        new("windows", "Windows", false, "windows", @"windows(?:\d+)?|win(?:srv|server)|win(?:10|11)|microsoft"),
        new("proxmox", "Proxmox VE", false, "proxmox", @"proxmox|pve\d*"),
        new("ubuntu", "Ubuntu", false, "ubuntu", @"ubuntu(?:\d+(?:\.\d+)?)?"),
        new("debian", "Debian", false, "debian", @"debian(?:\d+)?"),
        new("redhat", "Red Hat / RHEL", false, null, @"red[ -]?hat|rhel(?:\d+)?"),
        new("fedora", "Fedora", false, null, @"fedora(?:\d+)?"),
        new("archlinux", "Arch Linux", false, "archlinux", @"arch[ -]?linux"),
        new("almalinux", "AlmaLinux", false, "almalinux", @"alma[ -]?linux"),
        new("rockylinux", "Rocky Linux", false, "rockylinux", @"rocky[ -]?linux"),
        new("centos", "CentOS", false, null, @"centos(?:\d+)?"),
        new("astra", "Astra Linux", false, null, @"astra[ -]?linux|астра[ -]?линукс"),
        new("alt", "Альт / ALT Linux", false, null, @"alt[ -]?linux|альт[ -]?(?:сервер|линукс)"),
        new("redos", "РЕД ОС / RED OS", false, null, @"red[ -]?os|ред[ -]?ос"),
        new("rosa", "РОСА / ROSA Linux", false, null, @"rosa[ -]?linux|роса[ -]?линукс"),
        new("freebsd", "FreeBSD", false, null, @"free[ -]?bsd(?:\d+)?"),
        new("macos", "macOS", false, null, @"mac[ -]?os|darwin|osx"),
        new("linux", "Linux", false, "linux", @"linux"),
    ];

    static readonly Dictionary<string, DevicePlatform> ById = All.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

    public static DevicePlatform? Find(string? id) => id == null ? null : ById.GetValueOrDefault(id);

    public static DevicePlatform? Infer(string? text) => string.IsNullOrWhiteSpace(text) ? null
        : Find(text.Trim()) ?? All.FirstOrDefault(platform => platform.Matches(text));

    public static DevicePlatform? Resolve(Device device)
    {
        if (Find(device.Platform) is { } manual) return manual;
        if (device.Protocol == Protocol.Serial || Device.IsSerialPortName(device.Host)) return null;
        var observed = device.ObservedPlatform is { } observation && observation.Matches(device) ? Find(observation.Id) : null;
        var named = Infer(device.Name) ?? Infer(device.Host);
        if (observed is { Id: not "linux" }) return observed;
        if (named != null) return named;
        if (observed != null) return observed;
        if (device.Protocol == Protocol.Rdp) return Find("windows");
        if (device.Protocol == Protocol.WinBox) return Find("mikrotik");
        return Find(device.Kind.ToString());
    }

    public static bool Remember(Device device, DevicePlatform? platform)
    {
        if (platform == null) return false;
        var previous = device.ObservedPlatform;
        if (platform.Id == "linux" && previous is { Id: not "linux" } && previous.Matches(device)) return false;
        var next = DevicePlatformObservation.For(device, platform.Id);
        if (previous == next) return false;
        device.ObservedPlatform = next;
        return true;
    }
}
