using System.Text;

namespace Hostdeck.WinBox;

sealed record AddressEntry(string Host, string? Login, string? Password, string? Note, string? Group);

/// <summary>Reader for WinBox's saved-address list (Addresses.cdb, shared by WinBox 3 and 4).</summary>
static class AddressBook
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MikroTik", "WinBox", "Addresses.cdb");

    const int KeyHost = 1, KeyLogin = 2, KeyPassword = 3, KeyNote = 4, KeyGroup = 8;

    // Layout: magic 0D F0 1D C0, then records of [u32 length]["M2" + fields].
    // A field is [u16 key][u8 namespace][u8 type][value]; strings are type 0x21 (u8 length) or 0x20 (u16 length).
    public static List<AddressEntry> Read(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b.Length < 4 || b[0] != 0x0D || b[1] != 0xF0 || b[2] != 0x1D || b[3] != 0xC0)
            throw new InvalidDataException(Lang.T("The file does not look like a WinBox address book (Addresses.cdb)."));

        var list = new List<AddressEntry>();
        var pos = 4;
        while (pos + 4 <= b.Length)
        {
            var len = BitConverter.ToInt32(b, pos);
            pos += 4;
            if (len <= 0 || pos + len > b.Length) break;
            var f = ParseRecord(b.AsSpan(pos, len));
            pos += len;
            if (f.TryGetValue(KeyHost, out var host) && host.Length > 0)
                list.Add(new AddressEntry(host, f.GetValueOrDefault(KeyLogin), f.GetValueOrDefault(KeyPassword),
                    f.GetValueOrDefault(KeyNote), f.GetValueOrDefault(KeyGroup)));
        }
        return list;
    }

    static Dictionary<int, string> ParseRecord(ReadOnlySpan<byte> r)
    {
        var fields = new Dictionary<int, string>();
        if (r.Length < 2 || r[0] != (byte)'M' || r[1] != (byte)'2') return fields;
        var i = 2;
        while (i + 4 <= r.Length)
        {
            var key = r[i] | r[i + 1] << 8;
            var ns = r[i + 2];
            var type = r[i + 3];
            i += 4;
            int header, size;
            switch (type)
            {
                case 0x00 or 0x01: header = 0; size = 0; break;   // bool
                case 0x08: header = 0; size = 4; break;           // u32
                case 0x09: header = 0; size = 1; break;           // u8
                case 0x10: header = 0; size = 8; break;           // u64
                case 0x18: header = 0; size = 16; break;          // ip6
                case 0x20 or 0x30:                                // string / raw, u16 length
                    if (i + 2 > r.Length) return fields;
                    header = 2; size = r[i] | r[i + 1] << 8; break;
                case 0x21 or 0x31:                                // string / raw, u8 length
                    if (i + 1 > r.Length) return fields;
                    header = 1; size = r[i]; break;
                default:
                    return fields; // unknown type: the record length still lets the caller move on
            }
            if (i + header + size > r.Length) break;
            if (ns == 0 && type is 0x20 or 0x21)
                fields[key] = Encoding.UTF8.GetString(r.Slice(i + header, size));
            i += header + size;
        }
        return fields;
    }
}
