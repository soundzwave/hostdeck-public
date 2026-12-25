using Hostdeck.Security;

namespace Hostdeck.Import;

/// <summary>
/// Hosts that share an address: after an import (an imported entry and a host already in the list, or several
/// imported entries), or already in the list. Per address the user keeps one host, completed from the others, or
/// all of them (UI/MergeDialog).
/// </summary>
static class HostMerge
{
    public sealed class Member
    {
        public required Device Device { get; init; }
        /// <summary>Already in the list; otherwise an entry being imported.</summary>
        public bool Existing { get; init; }
        /// <summary>A password that comes with the import (WinBox address book).</summary>
        public string? Password { get; init; }
    }

    public sealed class Group
    {
        public required string Address { get; init; }
        public required List<Member> Members { get; init; }
        /// <summary>The member that stays as the one host; -1 keeps them all.</summary>
        public int Keep { get; set; }
    }

    /// <summary>Hosts added, entries and hosts folded into another host, hosts removed from the list; passwords to store.</summary>
    public sealed record Result(int Added, int Merged, int Removed, int Kept, List<(Device Device, string User, string Password)> Passwords);

    static string Address(Device d) => d.Host.Trim().ToLowerInvariant();

    /// <summary>Addresses that imported entries share with the list or with each other.</summary>
    public static List<Group> Find(AppData data, IReadOnlyList<Member> candidates)
    {
        var groups = new List<Group>();
        foreach (var same in candidates.Where(c => c.Device.Host.Trim().Length > 0).GroupBy(c => Address(c.Device)))
        {
            var members = data.Devices.Where(d => Address(d) == same.Key)
                .Select(d => new Member { Device = d, Existing = true })
                .Concat(same)
                .ToList();
            if (members.Count > 1) groups.Add(new Group { Address = same.First().Device.Host.Trim(), Members = members, Keep = DefaultKeep(members) });
        }
        return groups;
    }

    /// <summary>Addresses that several hosts in the list already share.</summary>
    public static List<Group> FindInList(AppData data) =>
        data.Devices.Where(d => d.Host.Trim().Length > 0)
            .GroupBy(Address)
            .Where(g => g.Count() > 1)
            .Select(g =>
            {
                var members = g.Select(d => new Member { Device = d, Existing = true }).ToList();
                return new Group { Address = g.First().Host.Trim(), Members = members, Keep = DefaultKeep(members) };
            })
            .OrderBy(g => g.Address, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The host already in the list (one with a password or account first, then one added by hand), else the first entry.</summary>
    static int DefaultKeep(List<Member> members)
    {
        var best = members
            .Select((m, i) => (m, i))
            .Where(x => x.m.Existing)
            .OrderByDescending(x => x.m.Device.HasPassword || x.m.Device.CredentialId != null)
            .ThenByDescending(x => x.m.Device.Origin == null)
            .Select(x => x.i)
            .DefaultIfEmpty(0)
            .First();
        return best;
    }

    /// <summary>
    /// Adds the imported entries and applies the choices. The one host kept from several has the chosen entry's
    /// values with its empty fields filled from the others (login, ports, key, account, password, jump host, notes).
    /// Choosing an imported entry updates the host already in the list, so its id, password and open tabs stay.
    /// The others are not added or, if already in the list, removed; a removed host's password moves to the kept
    /// one when it has none. Removing a host with a password needs the vault: without <paramref name="vaultOpen"/>
    /// such a host stays (counted in Kept).
    /// </summary>
    public static Result Apply(AppData data, IReadOnlyList<Member> candidates, IReadOnlyList<Group> groups, bool vaultOpen)
    {
        var passwords = new List<(Device, string, string)>();
        var withPassword = new HashSet<Device>();
        int added = 0, merged = 0, removed = 0, kept = 0;

        void Add(Member m)
        {
            data.Devices.Add(m.Device);
            added++;
            if (m.Password != null) GivePassword(m.Device, m);
        }
        // An imported password goes to the host unless it already has one (the chosen entry's own password always does).
        void GivePassword(Device target, Member m, bool force = false)
        {
            if (m.Password == null || withPassword.Contains(target)) return;
            if (!force && (target.HasPassword || target.CredentialId != null)) return;
            passwords.Add((target, m.Device.User.Length > 0 ? m.Device.User : target.User, m.Password));
            withPassword.Add(target);
        }

        var inGroups = groups.SelectMany(g => g.Members).Where(m => !m.Existing).ToHashSet();
        foreach (var c in candidates.Where(c => !inGroups.Contains(c))) Add(c);

        foreach (var g in groups)
        {
            if (g.Keep < 0 || g.Keep >= g.Members.Count)
            {
                foreach (var m in g.Members.Where(m => !m.Existing)) Add(m);
                continue;
            }
            var choice = g.Members[g.Keep];
            var anchor = choice.Existing ? choice.Device : g.Members.FirstOrDefault(m => m.Existing)?.Device;
            var sources = new List<Device>();
            Device target;
            if (choice.Existing) target = choice.Device;
            else if (anchor != null)
            {
                // The imported entry's values, but as the host already in the list.
                sources.Add(anchor.Clone());
                Overwrite(anchor, choice.Device);
                target = anchor;
                merged++;
            }
            else
            {
                target = choice.Device;
                data.Devices.Add(target);
                added++;
            }
            if (!choice.Existing) GivePassword(target, choice, force: true);

            foreach (var m in g.Members.Where(m => m != choice && m.Device != target))
            {
                if (m.Existing && m.Device.HasPassword && !vaultOpen)
                {
                    kept++;
                    continue;
                }
                Fill(target, m.Device);
                if (m.Existing)
                {
                    Remove(data, m.Device, target);
                    removed++;
                }
                else
                {
                    GivePassword(target, m);
                    // An entry folded into another host does not come back with the next automatic import.
                    if (m.Device.Origin is { } origin && origin != target.Origin) data.Settings.IgnoredOrigins.Add(origin);
                }
                merged++;
            }
            foreach (var s in sources) Fill(target, s);
        }
        return new Result(added, merged, removed, kept, passwords);
    }

    static readonly Device Defaults = new();
    static readonly Protocol[] PortProtocols = [Protocol.Ssh, Protocol.WinBox, Protocol.Rdp, Protocol.Vnc, Protocol.Telnet, Protocol.Web];

    /// <summary>Empty or default fields of <paramref name="t"/> taken from <paramref name="s"/>; the way to connect stays the target's.</summary>
    static void Fill(Device t, Device s)
    {
        if (t.Name.Trim().Length == 0 && s.Name.Trim().Length > 0) t.Name = s.Name;
        if (t.Group.Length == 0 && s.Group.Length > 0) t.Group = s.Group;
        if (t.Kind == DeviceKind.Other && s.Kind != DeviceKind.Other) t.Kind = s.Kind;
        t.Platform ??= s.Platform;
        foreach (var p in PortProtocols)
            if (t.PortFor(p) == Defaults.PortFor(p) && s.PortFor(p) != Defaults.PortFor(p)) t.SetPort(p, s.PortFor(p));
        if (t.CredentialId == null && !t.HasPassword && t.PasswordProtected == null && s.CredentialId != null) t.CredentialId = s.CredentialId;
        if (t.User.Length == 0 && s.User.Length > 0) t.User = s.User;
        if (t.KeyFile.Length == 0 && s.KeyFile.Length > 0) t.KeyFile = s.KeyFile;
        if (t.JumpHostId == null && s.JumpHostId != null && s.JumpHostId != t.Id) t.JumpHostId = s.JumpHostId;
        var notes = s.Notes.Trim();
        if (notes.Length > 0 && !t.Notes.Contains(notes, StringComparison.Ordinal))
            t.Notes = t.Notes.Trim().Length == 0 ? notes : t.Notes.TrimEnd() + "\n" + notes;
    }

    /// <summary>An imported entry chosen over the host already in the list: its values, the host's identity and secrets.</summary>
    static void Overwrite(Device t, Device s)
    {
        if (s.Name.Trim().Length > 0) t.Name = s.Name;
        t.Group = s.Group;
        t.Kind = s.Kind;
        t.Protocol = s.Protocol;
        t.Host = s.Host;
        foreach (var p in PortProtocols) t.SetPort(p, s.PortFor(p));
        if (s.User.Length > 0) t.User = s.User;
        if (s.KeyFile.Length > 0) t.KeyFile = s.KeyFile;
        if (s.Notes.Trim().Length > 0) t.Notes = s.Notes;
        if (s.Origin != null)
        {
            t.Origin = s.Origin;
            t.OriginHash = s.OriginHash;
        }
    }

    /// <summary>Removes a host folded into <paramref name="target"/>: its password moves there if the target has none, links point there.</summary>
    static void Remove(AppData data, Device d, Device target)
    {
        var targetHasSecret = target.HasPassword || target.CredentialId != null || target.PasswordProtected != null;
        if (d.HasPassword)
        {
            if (!targetHasSecret)
            {
                Vault.Rename(Vault.DeviceKey(d.Id), Vault.DeviceKey(target.Id));
                target.HasPassword = true;
                if (target.User.Length == 0) target.User = d.User;
            }
            else Vault.Set(Vault.DeviceKey(d.Id), null);
        }
        else if (d.PasswordProtected != null && !targetHasSecret) target.PasswordProtected = d.PasswordProtected;
        if (d.Origin != null && d.Origin != target.Origin) data.Settings.IgnoredOrigins.Add(d.Origin);
        data.Devices.Remove(d);
        foreach (var x in data.Devices)
            if (x.JumpHostId == d.Id) x.JumpHostId = x == target ? null : target.Id;
        foreach (var tab in data.Settings.LastTabs)
            if (tab.DeviceId == d.Id) tab.DeviceId = target.Id;
    }

    /// <summary>A removed host with a password needs the vault open (its password moves or is deleted).</summary>
    public static bool NeedsVault(IEnumerable<Group> groups) =>
        groups.Any(g => g.Keep >= 0 && g.Keep < g.Members.Count &&
                        g.Members.Any(m => m.Existing && m.Device.HasPassword && m != g.Members[g.Keep] &&
                                           !(g.Members[g.Keep] is { Existing: false } && m == g.Members.First(x => x.Existing))));
}
