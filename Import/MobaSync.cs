using System.Security.Cryptography;
using System.Text;

namespace Hostdeck.Import;

/// <summary>
/// One-way sync from MobaXterm: new sessions are added, sessions changed in MobaXterm update their
/// hosts, nothing is ever deleted. Hosts deleted here stay deleted (AppSettings.IgnoredOrigins).
/// </summary>
static class MobaSync
{
    public const string Prefix = "moba:";

    public static string Key(MobaSession s) => Prefix + (s.Folder.Length > 0 ? s.Folder + "/" : "") + s.Name;

    /// <summary>Fingerprint of the values MobaXterm owns; a change means the session was edited there.</summary>
    public static string Hash(MobaSession s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{s.Protocol}|{s.Host}|{s.Port}|{s.User}|{s.Folder}|{s.KeyFile}")))[..16];

    /// <summary>A new host for a session (manual and automatic import use the same mapping).</summary>
    public static Device ToDevice(MobaSession s)
    {
        var device = new Device { Kind = s.Protocol == Protocol.Rdp ? DeviceKind.Windows : DeviceKind.Other };
        Apply(device, s);
        return device;
    }

    static void Apply(Device d, MobaSession s)
    {
        d.Name = s.Name == s.Host ? "" : s.Name;
        d.Group = s.Folder.Length > 0 ? s.Folder : "MobaXterm";
        d.Host = s.Host;
        d.Protocol = s.Protocol;
        if (s.Port > 0) d.SetPort(s.Protocol, s.Port);
        // A host moved to a keychain entry here keeps it; the MobaXterm login would only override it.
        if (d.CredentialId == null && !d.HasPassword) d.User = s.User;
        d.KeyFile = s.KeyFile;
        d.Origin = Key(s);
        d.OriginHash = Hash(s);
    }

    /// <summary>Applies the sessions to the host list; returns how many hosts were added and updated.</summary>
    public static (int Added, int Updated) Run(AppData data, IEnumerable<MobaSession> sessions)
    {
        var linked = data.Devices.Where(d => d.Origin?.StartsWith(Prefix, StringComparison.Ordinal) == true)
            .GroupBy(d => d.Origin!).ToDictionary(g => g.Key, g => g.First());
        // A session whose address already has a host (from anywhere: by hand, WinBox, another session,
        // e.g. SSH and RDP to one server) is not duplicated; a manual import offers to merge such addresses instead.
        var taken = data.Devices.Select(d => d.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>();
        int added = 0, updated = 0;

        foreach (var s in sessions)
        {
            var key = Key(s);
            if (!seen.Add(key)) continue;
            if (linked.TryGetValue(key, out var existing))
            {
                if (existing.OriginHash == Hash(s)) continue;
                // Only fields MobaXterm owns change: name, notes, kind and the keychain link stay as edited here.
                var name = existing.Name;
                Apply(existing, s);
                if (name.Length > 0) existing.Name = name;
                updated++;
                continue;
            }
            if (data.Settings.IgnoredOrigins.Contains(key) || !taken.Add(s.Host)) continue;
            data.Devices.Add(ToDevice(s));
            added++;
        }
        return (added, updated);
    }
}
