using System.Text;

namespace Hostdeck.Import;

/// <summary>
/// Hosts from a CSV table (Excel "Save as CSV", an export from another tool). The first row names the columns,
/// in any order, in English or Russian; unknown columns are ignored. A file without such a row is read as a list
/// of addresses, the second column (if any) being the name. Delimiter: comma, semicolon or tab, whichever the
/// first line has most of. Encoding: UTF-8, else the ANSI code page (Excel's plain CSV).
/// </summary>
static class Csv
{
    enum Column { Name, Host, Port, Protocol, User, Password, Group, Notes, Kind, Key }

    /// <summary>Header names, written lower-case with "_", "-" and "." as spaces.</summary>
    static readonly Dictionary<string, Column> Names = new()
    {
        ["name"] = Column.Name, ["title"] = Column.Name, ["label"] = Column.Name, ["display name"] = Column.Name,
        ["название"] = Column.Name, ["имя"] = Column.Name,
        ["host"] = Column.Host, ["address"] = Column.Host, ["ip"] = Column.Host, ["ip address"] = Column.Host,
        ["hostname"] = Column.Host, ["host name"] = Column.Host, ["server"] = Column.Host, ["url"] = Column.Host,
        ["адрес"] = Column.Host, ["хост"] = Column.Host, ["ip адрес"] = Column.Host, ["сервер"] = Column.Host,
        ["port"] = Column.Port, ["порт"] = Column.Port,
        ["protocol"] = Column.Protocol, ["type"] = Column.Protocol, ["connection type"] = Column.Protocol,
        ["connectiontype"] = Column.Protocol, ["протокол"] = Column.Protocol, ["тип"] = Column.Protocol,
        ["user"] = Column.User, ["username"] = Column.User, ["user name"] = Column.User, ["login"] = Column.User,
        ["логин"] = Column.User, ["пользователь"] = Column.User,
        ["password"] = Column.Password, ["pass"] = Column.Password, ["пароль"] = Column.Password,
        ["group"] = Column.Group, ["folder"] = Column.Group, ["path"] = Column.Group,
        ["группа"] = Column.Group, ["папка"] = Column.Group,
        ["notes"] = Column.Notes, ["note"] = Column.Notes, ["description"] = Column.Notes, ["comment"] = Column.Notes,
        ["заметки"] = Column.Notes, ["описание"] = Column.Notes, ["комментарий"] = Column.Notes,
        ["kind"] = Column.Kind, ["device type"] = Column.Kind, ["vendor"] = Column.Kind, ["os"] = Column.Kind,
        ["вид"] = Column.Kind, ["тип устройства"] = Column.Kind, ["производитель"] = Column.Kind,
        ["key"] = Column.Key, ["key file"] = Column.Key, ["private key"] = Column.Key, ["ключ"] = Column.Key,
    };

    /// <summary>Hosts with the passwords the table gives, and the number of rows skipped (no address, a protocol Hostdeck does not open).</summary>
    public static (List<HostMerge.Member> Hosts, int Skipped) Read(string path) => Parse(Decode(File.ReadAllBytes(path)), Path.GetFileName(path));

    /// <summary>
    /// UTF-8 (Excel's "CSV UTF-8"), else the ANSI code page (Excel's plain CSV). A file saved by Excel on a Russian
    /// Windows and opened on another one is Windows-1251: that is taken when it makes more of the header readable.
    /// </summary>
    internal static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
        }
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ansi = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage).GetString(bytes);
        var cyrillic = Encoding.GetEncoding(1251).GetString(bytes);
        return KnownHeaders(cyrillic) > KnownHeaders(ansi) ? cyrillic : ansi;
    }

    static int KnownHeaders(string text) =>
        Rows(text.Split('\n', 2)[0], Delimiter(text)).FirstOrDefault()?.Count(h => Names.ContainsKey(Header(h))) ?? 0;

    internal static (List<HostMerge.Member> Hosts, int Skipped) Parse(string text, string fileName = "")
    {
        var rows = Rows(text, Delimiter(text)).Where(r => r.Any(c => c.Trim().Length > 0)).ToList();
        if (rows.Count == 0) return ([], 0);

        var columns = new Dictionary<Column, int>();
        for (var i = 0; i < rows[0].Length; i++)
            if (Names.TryGetValue(Header(rows[0][i]), out var c)) columns.TryAdd(c, i);
        if (columns.Count == 0)
            columns = new() { [Column.Host] = 0, [Column.Name] = 1 }; // a plain list of addresses
        else if (!columns.ContainsKey(Column.Host))
            throw new InvalidDataException(Lang.T("{0}: no address column (host, address, ip).", fileName));
        else
            rows.RemoveAt(0);

        var hosts = new List<HostMerge.Member>();
        var skipped = 0;
        foreach (var row in rows)
        {
            string Cell(Column c) => columns.TryGetValue(c, out var i) && i < row.Length ? row[i].Trim() : "";
            if (ToDevice(Cell) is { } device)
                hosts.Add(new HostMerge.Member { Device = device, Password = Cell(Column.Password) is { Length: > 0 } p ? p : null });
            else skipped++;
        }
        return (hosts, skipped);
    }

    static Device? ToDevice(Func<Column, string> cell)
    {
        var address = cell(Column.Host);
        if (address.Length == 0) return null;
        var protocol = ParseProtocol(cell(Column.Protocol));
        if (protocol == null) return null;

        string? user;
        string host;
        int? port;
        if (address.Contains("://") && Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Host.Length > 0)
        {
            // https://fw:8443/, ssh://admin@10.0.0.1:2222 — the scheme stands for the protocol when the table has none.
            if (protocol == Protocol.Auto) protocol = ParseProtocol(url.Scheme) ?? Protocol.Auto;
            user = url.UserInfo.Length > 0 ? Uri.UnescapeDataString(url.UserInfo.Split(':')[0]) : null;
            host = url.Host.Trim('[', ']');
            port = url.Port > 0 ? url.Port : null;
        }
        else (user, host, port) = Target.Parse(address);
        if (host.Length == 0) return null;
        if (int.TryParse(cell(Column.Port), out var own) && own > 0) port = own;

        if (Device.IsSerialPortName(host))
        {
            host = host.ToUpperInvariant();
            protocol = Protocol.Serial;
        }
        // A port without a protocol tells which one it is for; any other port is the SSH port.
        else if (protocol == Protocol.Auto && port is int p)
            protocol = p switch
            {
                23 => Protocol.Telnet,
                3389 => Protocol.Rdp,
                5900 => Protocol.Vnc,
                8291 => Protocol.WinBox,
                80 or 443 or 8080 or 8443 => Protocol.Web,
                _ => Protocol.Auto,
            };

        var device = new Device
        {
            Host = host,
            Protocol = protocol.Value,
            Platform = DevicePlatforms.Infer(cell(Column.Kind))?.Id,
            Kind = ParseKind(cell(Column.Kind)) ?? protocol switch
            {
                Protocol.WinBox => DeviceKind.MikroTik,
                Protocol.Rdp => DeviceKind.Windows,
                _ => DeviceKind.Other,
            },
            User = cell(Column.User) is { Length: > 0 } u ? u : user ?? "",
            Group = string.Join('/', cell(Column.Group).Split('/', '\\').Select(s => s.Trim()).Where(s => s.Length > 0)),
            Notes = cell(Column.Notes),
        };
        if (port is int value) device.SetPort(protocol == Protocol.Auto ? Protocol.Ssh : protocol.Value, value);
        var name = cell(Column.Name);
        device.Name = name == host || name == address ? "" : name;
        if (cell(Column.Key) is { Length: > 0 } key && File.Exists(key)) device.KeyFile = key;
        return device;
    }

    /// <summary>Protocol names as people and other tools write them; empty — Auto; null — one Hostdeck does not open.</summary>
    static Protocol? ParseProtocol(string text) => text.Trim().ToLowerInvariant() switch
    {
        "" or "auto" or "авто" => Protocol.Auto,
        "ssh" or "ssh2" or "sshshell" or "putty" => Protocol.Ssh,
        "telnet" => Protocol.Telnet,
        "rdp" or "rdpconfigured" or "remote desktop" or "mstsc" => Protocol.Rdp,
        "vnc" => Protocol.Vnc,
        "winbox" => Protocol.WinBox,
        "web" or "http" or "https" or "webbrowser" or "browser" or "веб" => Protocol.Web,
        "serial" or "com" => Protocol.Serial,
        _ => null,
    };

    static DeviceKind? ParseKind(string text)
    {
        var t = text.Trim().ToLowerInvariant();
        if (t.Length == 0) return null;
        if (Enum.TryParse<DeviceKind>(t, ignoreCase: true, out var kind)) return kind;
        return t switch
        {
            "routeros" or "микротик" => DeviceKind.MikroTik,
            "ios" or "циско" => DeviceKind.Cisco,
            "hp" or "hpe" or "arubaos" => DeviceKind.Aruba,
            "win" or "microsoft" => DeviceKind.Windows,
            "ubuntu" or "debian" or "centos" or "rhel" or "linux server" => DeviceKind.Linux,
            _ => null,
        };
    }

    static string Header(string text) =>
        string.Join(' ', text.Trim().Trim('﻿').ToLowerInvariant().Replace('_', ' ').Replace('-', ' ').Replace('.', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Comma, semicolon or tab: whichever the first line has most of outside quotes.</summary>
    internal static char Delimiter(string text)
    {
        int comma = 0, semicolon = 0, tab = 0;
        var quoted = false;
        foreach (var ch in text)
        {
            if (ch == '"') quoted = !quoted;
            else if (!quoted && ch is '\n' or '\r') break;
            else if (!quoted && ch == ',') comma++;
            else if (!quoted && ch == ';') semicolon++;
            else if (!quoted && ch == '\t') tab++;
        }
        return tab > comma && tab > semicolon ? '\t' : semicolon > comma ? ';' : ',';
    }

    /// <summary>RFC 4180 rows: quoted fields may hold delimiters, line breaks and doubled quotes.</summary>
    internal static List<string[]> Rows(string text, char delimiter)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch != '"') field.Append(ch);
                else if (i + 1 < text.Length && text[i + 1] == '"') field.Append(text[++i]);
                else quoted = false;
            }
            else if (ch == '"' && field.Length == 0) quoted = true;
            else if (ch == delimiter)
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (ch is '\n' or '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row.ToArray());
                row.Clear();
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row.ToArray());
        }
        return rows;
    }
}
