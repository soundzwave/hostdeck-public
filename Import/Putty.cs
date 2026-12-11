using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace Hostdeck.Import;

/// <summary>
/// PuTTY saved sessions: HKCU\Software\SimonTatham\PuTTY\Sessions, or a .reg export of that key
/// (<c>reg export HKCU\Software\SimonTatham\PuTTY\Sessions putty.reg</c>) from another computer.
/// PuTTY keeps no passwords, so there are none to import.
/// </summary>
static class Putty
{
    public const string Prefix = "putty:";
    public const string Folder = "PuTTY";
    const string SessionsKey = @"Software\SimonTatham\PuTTY\Sessions";
    /// <summary>Shown as the import's source when the sessions come from the registry.</summary>
    public const string RegistryPlace = @"HKEY_CURRENT_USER\" + SessionsKey;

    /// <summary>Saved sessions in this user's registry, without PuTTY's own "Default Settings".</summary>
    public static bool HasRegistrySessions()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SessionsKey);
            return key?.GetSubKeyNames().Any(n => !IsDefaults(n)) == true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Sessions Hostdeck opens (SSH, Telnet, serial) and the number of skipped other kinds.</summary>
    public static (List<Device> Hosts, int Skipped) ReadRegistry()
    {
        var sessions = new List<(string, Dictionary<string, object>)>();
        using var root = Registry.CurrentUser.OpenSubKey(SessionsKey);
        foreach (var name in root?.GetSubKeyNames() ?? [])
        {
            using var key = root!.OpenSubKey(name);
            if (key == null) continue;
            var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in key.GetValueNames())
                if (key.GetValue(v) is { } value and (string or int)) values[v] = value;
            sessions.Add((name, values));
        }
        return Convert(sessions);
    }

    /// <summary>A .reg file: the sessions under any "...\PuTTY\Sessions\name" key (KiTTY's too).</summary>
    public static (List<Device> Hosts, int Skipped) ReadFile(string path) => Convert(ParseReg(ReadText(path)));

    static (List<Device> Hosts, int Skipped) Convert(IEnumerable<(string Key, Dictionary<string, object> Values)> sessions)
    {
        var hosts = new List<Device>();
        var skipped = 0;
        foreach (var (key, values) in sessions)
        {
            if (IsDefaults(key)) continue;
            if (ToDevice(key, values) is { } d) hosts.Add(d);
            else skipped++;
        }
        return (hosts, skipped);
    }

    static bool IsDefaults(string key) => Unescape(key) == "Default Settings";

    /// <summary>One session; null — a kind Hostdeck does not open (raw, rlogin, SUPDUP) or one without an address.</summary>
    internal static Device? ToDevice(string key, IReadOnlyDictionary<string, object> v)
    {
        string Str(string name) => v.TryGetValue(name, out var o) && o is string s ? s.Trim() : "";
        int Int(string name, int fallback) => v.TryGetValue(name, out var o) && o is int i ? i : fallback;

        var name = Unescape(key);
        var device = new Device { Kind = DeviceKind.Other, Group = Folder, Origin = Prefix + name };
        // PuTTY's own default protocol is SSH; a session saved without one is SSH too.
        switch (Str("Protocol").ToLowerInvariant())
        {
            case "" or "ssh":
                device.Protocol = Protocol.Ssh;
                break;
            case "telnet":
                device.Protocol = Protocol.Telnet;
                break;
            case "serial":
                return Serial(device, name, Str("SerialLine"), Int);
            default:
                return null;
        }

        // The host field takes "user@host" too.
        var (user, host, port) = Target.Parse(Str("HostName"));
        if (host.Length == 0) return null;
        device.Host = host;
        device.SetPort(device.Protocol, port ?? Int("PortNumber", device.PortFor(device.Protocol)));
        device.User = Str("UserName") is { Length: > 0 } u ? u : user ?? "";
        device.Name = name == host ? "" : name;
        // A .ppk key; SSH.NET reads PuTTY's format. A key that is not on this computer is left out.
        if (device.Protocol == Protocol.Ssh && Str("PublicKeyFile") is { Length: > 0 } keyFile && File.Exists(keyFile))
            device.KeyFile = keyFile;
        return device;
    }

    static Device? Serial(Device device, string name, string line, Func<string, int, int> num)
    {
        // "COM3" or "\\.\COM12".
        line = line.Replace(@"\\.\", "").ToUpperInvariant();
        if (!Device.IsSerialPortName(line)) return null;
        device.Protocol = Protocol.Serial;
        device.Host = line;
        device.Name = name == line ? "" : name;
        device.BaudRate = num("SerialSpeed", 9600);
        // Stop bits are kept in halves: 2 → 1, 3 → 1.5, 4 → 2. Parity: none, odd, even, mark, space.
        var parity = num("SerialParity", 0) switch { 1 => 'O', 2 => 'E', 3 => 'M', 4 => 'S', _ => 'N' };
        var stop = num("SerialStopHalfbits", 2) switch { 3 => "1.5", 4 => "2", _ => "1" };
        device.SerialFormat = $"{num("SerialDataBits", 8)}{parity}{stop}";
        // DSR/DTR has no counterpart here; such a line opens without flow control.
        device.FlowControl = num("SerialFlowControl", 1) switch { 1 => SerialFlow.XonXoff, 2 => SerialFlow.RtsCts, _ => SerialFlow.None };
        return device;
    }

    /// <summary>
    /// PuTTY writes a session name into the registry with %XX for spaces, \ * ? % and a leading dot;
    /// the bytes are in the ANSI code page.
    /// </summary>
    internal static string Unescape(string key)
    {
        if (!key.Contains('%')) return key;
        var text = new StringBuilder();
        var bytes = new List<byte>();
        for (var i = 0; i < key.Length; i++)
        {
            if (key[i] == '%' && i + 2 < key.Length && Uri.IsHexDigit(key[i + 1]) && Uri.IsHexDigit(key[i + 2]))
            {
                bytes.Add((byte)System.Convert.ToInt32(key.Substring(i + 1, 2), 16));
                i += 2;
                continue;
            }
            Flush();
            text.Append(key[i]);
        }
        Flush();
        return text.ToString();

        void Flush()
        {
            if (bytes.Count == 0) return;
            text.Append(bytes.All(b => b < 0x80) ? Encoding.ASCII.GetString(bytes.ToArray()) : Ansi().GetString(bytes.ToArray()));
            bytes.Clear();
        }
    }

    /// <summary>Sessions in a .reg file: string and dword values of each "...\Sessions\name" key.</summary>
    internal static List<(string Key, Dictionary<string, object> Values)> ParseReg(string text)
    {
        var sessions = new List<(string, Dictionary<string, object>)>();
        Dictionary<string, object>? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith('['))
            {
                current = null;
                var path = line.TrimEnd().TrimStart('[').TrimEnd(']');
                var at = path.LastIndexOf(@"\Sessions\", StringComparison.OrdinalIgnoreCase);
                // "[-...]" deletes a key; a deeper key is not a session.
                if (path.StartsWith('-') || at < 0) continue;
                var session = path[(at + @"\Sessions\".Length)..];
                if (session.Length == 0 || session.Contains('\\')) continue;
                current = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                sessions.Add((session, current));
                continue;
            }
            // "Name"="text" or "Name"=dword:0000001f; hex values and their continuation lines are not needed.
            if (current == null || !line.StartsWith('"') || ReadQuoted(line, 0) is not { } name ||
                name.End >= line.Length || line[name.End] != '=') continue;
            var rest = line[(name.End + 1)..];
            if (rest.StartsWith('"') && ReadQuoted(rest, 0) is { } value) current[name.Text] = value.Text;
            else if (rest.StartsWith("dword:", StringComparison.OrdinalIgnoreCase) &&
                     uint.TryParse(rest[6..].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number))
                current[name.Text] = unchecked((int)number);
        }
        return sessions;
    }

    /// <summary>A quoted .reg string from <paramref name="start"/> with \\ and \" undone, and the index after it.</summary>
    static (string Text, int End)? ReadQuoted(string line, int start)
    {
        var text = new StringBuilder();
        for (var i = start + 1; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length)
                text.Append(line[++i]);
            else if (line[i] == '"')
                return (text.ToString(), i + 1);
            else
                text.Append(line[i]);
        }
        return null;
    }

    /// <summary>regedit and reg export write UTF-16 with a BOM; REGEDIT4 files are ANSI.</summary>
    static string ReadText(string path)
    {
        using var reader = new StreamReader(path, Ansi(), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    static Encoding Ansi()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
    }
}
