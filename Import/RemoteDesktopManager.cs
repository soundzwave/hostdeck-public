using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Hostdeck.Import;

/// <summary>
/// Remote Desktop Manager (Devolutions): entries of its local data source (Connections.db, SQLite) or of an
/// .rdm export. Both hold one &lt;Connection&gt; XML per entry. Passwords stay behind: RDM encrypts them.
/// </summary>
static class RemoteDesktopManager
{
    public const string Prefix = "rdm:";
    public const string Folder = "Remote Desktop Manager";
    /// <summary>ConnectionSubType of the "MikroTik Winbox" add-on.</summary>
    const string WinBoxAddOn = "59c4de6b-864c-4dbc-8183-489f40233004";

    /// <summary>The local data source of RDM installed for this user.</summary>
    public static string? DefaultFile()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Devolutions", "RemoteDesktopManager", "Connections.db");
        return File.Exists(path) ? path : null;
    }

    /// <summary>Sessions Hostdeck opens and the number of skipped entries of other kinds (folders and credentials don't count).</summary>
    public static (List<Device> Hosts, int Skipped) Read(string path)
    {
        var entries = IsSqlite(path) ? FromDatabase(path) : FromExport(path);
        var mobaUsers = MobaXterm.CredentialUsers();
        var hosts = new List<Device>();
        var skipped = 0;
        foreach (var entry in entries)
        {
            var type = Value(entry, "ConnectionType") ?? "";
            // Folders, the data source's own root entry, keychain entries, templates that entries are made from.
            if (type is "" or "Group" or "Root" or "Credential" || Value(entry, "SharedTemplate") == "true") continue;
            if (ToDevice(entry, type, mobaUsers) is { } d) hosts.Add(d);
            else skipped++;
        }
        return (hosts, skipped);
    }

    static bool IsSqlite(string path)
    {
        using var file = File.OpenRead(path);
        var header = new byte[16];
        return file.Read(header, 0, 16) == 16 && Encoding.ASCII.GetString(header) == "SQLite format 3\0";
    }

    static IEnumerable<XElement> FromDatabase(string path)
    {
        foreach (var row in Sqlite.Query(path, "SELECT DATA FROM Connections"))
        {
            XElement? entry = null;
            try
            {
                if (row[0] is { } xml && xml.TrimStart().StartsWith('<')) entry = XElement.Parse(xml);
            }
            catch (XmlException)
            {
            }
            if (entry != null) yield return entry;
        }
    }

    static IEnumerable<XElement> FromExport(string path)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(path);
        }
        catch (XmlException)
        {
            throw new InvalidDataException(Lang.T("{0} is not a Remote Desktop Manager export, or it is password-protected. Export the entries to .rdm without a password.", Path.GetFileName(path)));
        }
        // <ArrayOfConnection>, <RDMExport>… — whatever the root, every entry is a <Connection> with a type.
        return doc.Descendants("Connection").Where(c => c.Element("ConnectionType") != null).ToList();
    }

    /// <summary>One entry; null — a kind Hostdeck does not open, or one without an address.</summary>
    internal static Device? ToDevice(XElement entry, string type, IReadOnlyDictionary<string, string> mobaUsers)
    {
        var protocol = type switch
        {
            "SSHShell" => Protocol.Ssh,
            // PuTTY started by RDM: SSH as a rule.
            "Putty" => Protocol.Ssh,
            "Telnet" => Protocol.Telnet,
            "RDPConfigured" => Protocol.Rdp,
            "VNC" => Protocol.Vnc,
            "WebBrowser" => Protocol.Web,
            "AddOn" when string.Equals(Value(entry, "ConnectionSubType"), WinBoxAddOn, StringComparison.OrdinalIgnoreCase) => Protocol.WinBox,
            _ => Protocol.Auto,
        };
        if (protocol == Protocol.Auto) return null;

        // Each kind keeps its settings in its own element (<Terminal> for SSH and Telnet, <RDP>, <AddOn>…),
        // some at the entry's level (<Url> of RDP, VNC and web entries).
        var places = new[] { "Terminal", "AddOn", "VNC", "Putty", "RDP", "Web" }
            .Select(n => entry.Element(n)).OfType<XElement>().Append(entry).ToList();
        string? Find(params string[] names) =>
            places.SelectMany(p => names.Select(n => Value(p, n))).FirstOrDefault(v => v != null);

        var address = Find("Host", "Url");
        if (address == null) return null;
        string host;
        int? port;
        if (protocol == Protocol.Web)
        {
            if (!Uri.TryCreate(address.Contains("://") ? address : "https://" + address, UriKind.Absolute, out var url) || url.Host.Length == 0) return null;
            host = url.Host.Trim('[', ']');
            port = url.Port;
        }
        else
        {
            (_, host, port) = Target.Parse(address);
            if (host.Length == 0) return null;
        }
        if (int.TryParse(Find("HostPort", "Port"), out var own) && own > 0) port = own;
        if (type == "Putty" && port == 23) protocol = Protocol.Telnet;

        var device = new Device
        {
            Kind = protocol switch { Protocol.Rdp => DeviceKind.Windows, Protocol.WinBox => DeviceKind.MikroTik, _ => DeviceKind.Other },
            Protocol = protocol,
            Host = host,
            Group = (Value(entry, "Group") ?? "").Replace('\\', '/').Trim('/') is { Length: > 0 } g ? g : Folder,
            User = User(Find("Username", "UserName"), mobaUsers),
            Notes = Value(entry, "Description") ?? "",
            Origin = Prefix + (Value(entry, "ID") ?? Guid.NewGuid().ToString()),
        };
        if (port is int p) device.SetPort(protocol, p);
        var name = Value(entry, "Name") ?? "";
        device.Name = name == host || name == address ? "" : name;
        if (protocol == Protocol.Ssh && Find("PrivateKeyPath") is { } key && File.Exists(key)) device.KeyFile = key;
        return device;
    }

    /// <summary>
    /// "[name]" is a MobaXterm credential reference left by an import from MobaXterm into RDM; its login comes from
    /// MobaXterm's saved credentials, if they are here. RDM variables ($USERNAME$) mean nothing outside RDM.
    /// </summary>
    static string User(string? user, IReadOnlyDictionary<string, string> mobaUsers)
    {
        if (user == null) return "";
        if (user.StartsWith('[') && user.EndsWith(']')) return mobaUsers.GetValueOrDefault(user[1..^1]) ?? "";
        return user.Contains('$') ? "" : user;
    }

    /// <summary>Text of a child element (names compared ignoring case), null when missing or empty.</summary>
    static string? Value(XElement parent, string name) =>
        parent.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase) && !e.HasElements)
            ?.Value.Trim() is { Length: > 0 } v ? v : null;
}
