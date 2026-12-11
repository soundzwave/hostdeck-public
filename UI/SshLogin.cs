using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Hostdeck.UI;

/// <summary>SSH login shared by the terminal (SshView) and file (SftpView) tabs.</summary>
static class SshLogin
{
    public static int Port(Device d) => d.SshPort > 0 ? d.SshPort : 22;

    /// <summary>
    /// Key, password and keyboard-interactive (Cisco) methods for <paramref name="login"/>. Through a jump host
    /// the connection goes to the forwarded local port (<paramref name="via"/>); the host key is still the device's.
    /// </summary>
    public static ConnectionInfo ConnectionInfo(Device device, Login login, JumpLease? via = null)
    {
        var methods = new List<AuthenticationMethod>();
        if (login.PrivateKey != null)
            methods.Add(new PrivateKeyAuthenticationMethod(login.User, LoadKey(login.PrivateKey, login.Passphrase)));
        if (login.KeyFile.Length > 0)
            methods.Add(new PrivateKeyAuthenticationMethod(login.User, string.IsNullOrEmpty(login.Password)
                ? new PrivateKeyFile(login.KeyFile)
                : new PrivateKeyFile(login.KeyFile, login.Password)));
        if (login.Password is { } password)
        {
            methods.Add(new PasswordAuthenticationMethod(login.User, password));
            var ki = new KeyboardInteractiveAuthenticationMethod(login.User);
            ki.AuthenticationPrompt += (_, a) =>
            {
                foreach (var p in a.Prompts) p.Response = password;
            };
            methods.Add(ki);
        }
        if (methods.Count == 0) methods.Add(new NoneAuthenticationMethod(login.User));
        return new ConnectionInfo(via?.Host ?? device.Host, via?.Port ?? Port(device), login.User, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(15) };
    }

    static PrivateKeyFile LoadKey(string key, string? passphrase)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(key));
        return string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
    }

    /// <summary>
    /// Trust on first use: an unknown key is remembered, a changed one is accepted only if the user agrees.
    /// <paramref name="info"/> gets (text, level) for the tab to show.
    /// </summary>
    public static bool VerifyHostKey(Device device, HostKeyEventArgs a, AppData data, IWin32Window? owner, Action<string, string> info)
    {
        var port = Port(device);
        var key = KnownHostsKey(device);
        var value = KnownHostsValue(a);
        if (!data.KnownHosts.TryGetValue(key, out var known))
        {
            data.KnownHosts[key] = value;
            Store.Save();
            info(Lang.T("Host key remembered: {0}", value), "info");
            return true;
        }
        if (known == value) return true;

        var answer = MessageBox.Show(owner,
            Lang.T("The host key of {0}:{1} has changed!\n\nOld:  {2}\nNew:  {3}\n\n" +
                   "This happens after a device is reset or replaced, but it can also mean a man-in-the-middle attack (MITM).\n" +
                   "Trust the new key and connect?", device.Host, port, known, value),
            Lang.T("Hostdeck — host key changed"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
        {
            info(Lang.T("Connection rejected: the host key does not match."), "error");
            return false;
        }
        data.KnownHosts[key] = value;
        Store.Save();
        return true;
    }

    /// <summary>For connections made in the background: only the remembered key is trusted, nothing is asked.</summary>
    public static bool IsKnownHostKey(Device device, HostKeyEventArgs a, AppData data) =>
        data.KnownHosts.TryGetValue(KnownHostsKey(device), out var known) && known == KnownHostsValue(a);

    static string KnownHostsKey(Device device) => $"[{device.Host}]:{Port(device)}";

    static string KnownHostsValue(HostKeyEventArgs a) => $"{a.HostKeyName} SHA256:{a.FingerPrintSHA256}";
}
