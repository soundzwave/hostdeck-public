using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Hostdeck.Servers;

/// <summary>
/// The firewall as the servers see it: will a device's request get through to Hostdeck? Reading the rules needs no
/// rights (HNetCfg.FwPolicy2 over COM); adding a rule runs netsh as an administrator, and Windows asks for one (UAC).
/// A third-party firewall registered with Windows Security Center (ESET, Kaspersky…) replaces Windows Firewall: its
/// own rules decide then, they cannot be read here, and Windows Firewall rules change nothing.
/// </summary>
static class Firewall
{
    public const string RuleName = "Hostdeck (TFTP, HTTP)";

    // NET_FW_PROFILE_TYPE2, NET_FW_RULE_DIRECTION, NET_FW_ACTION, NET_FW_IP_PROTOCOL, NET_FW_MODIFY_STATE.
    const int Domain = 1, Private = 2, Public = 4;
    const int Inbound = 1;
    const int Block = 0, Allow = 1;
    const int Tcp = 6, Udp = 17, AnyProtocol = 256;
    const int InboundBlockedByPolicy = 2;

    /// <summary>
    /// What the firewall does with connections to Hostdeck in the current network profiles. Guarded — it is on and
    /// blocks inbound by default; Policy — group policy blocks every inbound connection whatever the rules say;
    /// Blocked — a rule blocks Hostdeck itself (Windows makes one when its own prompt is answered with "Cancel");
    /// Udp / Tcp — a rule lets the TFTP / HTTP port through. ThirdParty — the name of another firewall that is on
    /// (then the rest says nothing about what gets through). Error — the check itself failed.
    /// </summary>
    public sealed record Status(bool Guarded, bool Policy, bool Blocked, bool Udp, bool Tcp, bool PublicNetwork,
        string? ThirdParty = null, string? Error = null);

    public static Status Check(string exe, int udpPort, int tcpPort)
    {
        try
        {
            if (ThirdPartyFirewall() is { } other) return new(true, false, false, false, false, false, other);
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!;
            dynamic policy = Activator.CreateInstance(type)!;
            int current = policy.CurrentProfileTypes;
            var guarded = 0;
            foreach (var p in new[] { Domain, Private, Public })
                if ((current & p) != 0 && (bool)policy.FirewallEnabled[p] && (int)policy.DefaultInboundAction[p] == Block)
                    guarded |= p;
            var publicNetwork = (current & Public) != 0;
            if (guarded == 0) return new(false, false, false, true, true, publicNetwork);
            if ((int)policy.LocalPolicyModifyState == InboundBlockedByPolicy) return new(true, true, false, false, false, publicNetwork);

            bool udp = false, tcp = false, blocked = false;
            foreach (dynamic rule in policy.Rules)
            {
                if ((int)rule.Direction != Inbound || !(bool)rule.Enabled || ((int)rule.Profiles & guarded) == 0) continue;
                string? app = rule.ApplicationName;
                var ours = app != null && SamePath(app, exe);
                if (app != null && !ours) continue; // another program's rule
                int protocol = rule.Protocol;
                string ports = rule.LocalPorts ?? "*";
                // A rule without a program counts only as a port rule ("TFTP, UDP 69"): Store apps and services have
                // program-less rules for every port that let only themselves through.
                if (!ours && (ports == "*" || !string.IsNullOrEmpty((string?)rule.ServiceName) || HasPackage(rule))) continue;
                if ((int)rule.Action == Block)
                {
                    if (ours) blocked = true;
                    continue;
                }
                if ((int)rule.Action != Allow) continue;
                if (protocol is Udp or AnyProtocol && Covers(ports, udpPort)) udp = true;
                if (protocol is Tcp or AnyProtocol && Covers(ports, tcpPort)) tcp = true;
            }
            return new(true, false, blocked, udp, tcp, publicNetwork);
        }
        catch (Exception ex)
        {
            return new(false, false, false, false, false, false, null, ex.Message);
        }
    }

    /// <summary>The rule belongs to a Store app (INetFwRule3.LocalAppPackageId).</summary>
    static bool HasPackage(dynamic rule)
    {
        try
        {
            return !string.IsNullOrEmpty((string?)rule.LocalAppPackageId);
        }
        catch (Exception)
        {
            return false; // an older rule interface without the property
        }
    }

    // Windows Security Center's product list (iwscapi.h); it has no type library, so the interfaces are declared here.
    [ComImport, Guid("722A338C-6E8E-4E72-AC27-1417FB0C81C2"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IWscProductList
    {
        void Initialize(uint provider);
        int Count { get; }
        IWscProduct get_Item(uint index);
    }

    [ComImport, Guid("8C38232E-3A45-4A27-92B0-1A16A975F669"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IWscProduct
    {
        string ProductName { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int ProductState { get; }
    }

    /// <summary>A firewall other than Windows' own that Security Center reports as on, e.g. "ESET Firewall"; null — none.</summary>
    static string? ThirdPartyFirewall()
    {
        const uint FirewallProvider = 1; // WSC_SECURITY_PROVIDER_FIREWALL
        const int On = 0;                 // WSC_SECURITY_PRODUCT_STATE_ON
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("17072F7B-9ABE-4A74-A261-1EB76B55107A"), throwOnError: true)!;
            var list = (IWscProductList)Activator.CreateInstance(type)!;
            list.Initialize(FirewallProvider);
            var names = new List<string>();
            for (uint i = 0; i < list.Count; i++)
            {
                var product = list.get_Item(i);
                var name = product.ProductName;
                var windows = name.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) ||
                              name.Contains("Defender", StringComparison.OrdinalIgnoreCase);
                if (product.ProductState == On && !windows) names.Add(name);
            }
            return names.Count > 0 ? string.Join(", ", names) : null;
        }
        catch (Exception)
        {
            return null; // Windows Server has no Security Center
        }
    }

    static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(a)), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false; // not a path at all
        }
    }

    /// <summary>"*", "69", "60-80,8080": does the rule's port list include <paramref name="port"/>?</summary>
    internal static bool Covers(string ports, int port)
    {
        foreach (var part in ports.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "*" || part.Equals("Any", StringComparison.OrdinalIgnoreCase)) return true;
            var dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out var from) && int.TryParse(part[(dash + 1)..], out var to) && port >= from && port <= to) return true;
            if (int.TryParse(part, out var single) && single == port) return true;
        }
        return false;
    }

    /// <summary>
    /// Removes Hostdeck' own inbound rules (including the block rules a "Cancel" in Windows' prompt leaves) and adds one
    /// rule that lets Hostdeck accept connections: domain and private networks, and the public one when the computer
    /// is on it now. Windows asks for an administrator first. False when that request was declined; throws with netsh's
    /// own words when it failed.
    /// </summary>
    public static async Task<bool> AllowAsync(string exe, bool includePublic)
    {
        var profiles = includePublic ? "domain,private,public" : "domain,private";
        // The elevated process cannot hand its output back directly: netsh writes it (in UTF-8) to a file we read.
        var log = Path.Combine(Path.GetTempPath(), $"hostdeck-firewall-{Guid.NewGuid():N}.txt");
        var script = $"chcp 65001 >nul & netsh advfirewall firewall delete rule name=all dir=in program=\"{exe}\" >nul 2>&1 & " +
                     $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" profile={profiles} enable=yes >\"{log}\" 2>&1";
        var start = new ProcessStartInfo("cmd.exe", "/c " + script)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var process = Process.Start(start);
            if (process == null) return true;
            await process.WaitForExitAsync();
            if (process.ExitCode == 0) return true;
            var said = "";
            try { said = string.Join(" ", File.ReadAllLines(log, Encoding.UTF8).Select(l => l.Trim()).Where(l => l.Length > 0)); }
            catch (Exception) { } // nothing written: the code is all there is
            throw new InvalidOperationException(said.Length > 0 ? "netsh: " + said : Lang.T("netsh exited with code {0}.", process.ExitCode));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: the UAC prompt was declined
        {
            return false;
        }
        finally
        {
            try { File.Delete(log); } catch { }
        }
    }
}
