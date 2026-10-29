using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hostdeck.Terminal;

/// <summary>COM ports present now, with the names Device Manager shows ("USB-SERIAL CH340").</summary>
static partial class SerialPorts
{
    public sealed record Info(string Name, string Description);

    public static List<Info> List()
    {
        var described = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var friendly in FriendlyNames())
                if (PortSuffix().Match(friendly) is { Success: true } m)
                    described[m.Groups[2].Value] = m.Groups[1].Value.Trim();
        }
        catch { } // names are a nicety; the list itself comes from the registry
        return System.IO.Ports.SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => int.TryParse(n.AsSpan(3), out var k) ? k : int.MaxValue)
            .Select(n => new Info(n, described.GetValueOrDefault(n) ?? ""))
            .ToList();
    }

    [GeneratedRegex(@"^(.*)\((COM\d+)\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PortSuffix();

    // SetupAPI, "Ports (COM & LPT)" device class.
    static readonly Guid PortsClass = new("4d36e978-e325-11ce-bfc1-08002be10318");
    const int DIGCF_PRESENT = 0x2, SPDRP_FRIENDLYNAME = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public int DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW")]
    static extern IntPtr SetupDiGetClassDevs(in Guid classGuid, IntPtr enumerator, IntPtr parent, int flags);
    [DllImport("setupapi.dll")]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW")]
    static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, int property,
        out int type, [Out] byte[] buffer, int size, out int required);
    [DllImport("setupapi.dll")]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    static IEnumerable<string> FriendlyNames()
    {
        var set = SetupDiGetClassDevs(PortsClass, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) yield break;
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var buffer = new byte[1024];
            for (var i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                if (SetupDiGetDeviceRegistryProperty(set, ref data, SPDRP_FRIENDLYNAME, out _, buffer, buffer.Length, out var size) && size > 2)
                    yield return System.Text.Encoding.Unicode.GetString(buffer, 0, size).TrimEnd('\0');
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }
}
