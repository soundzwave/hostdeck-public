using System.Reflection;
using System.Runtime.ExceptionServices;
using Renci.SshNet;

namespace Hostdeck.UI;

/// <summary>
/// SSH.NET opens every channel with a 2 GiB window (int.MaxValue). Some switches' SSH servers refuse such a
/// channel — SNR S2989G ("SSH-2.0-SERVER_1.01") answers "Failed to open a channel after 10 attempts" right after a
/// successful login — while OpenSSH's 2 MiB window is accepted. SSH.NET has no setting for it, so the clients
/// below wrap their session as soon as they are connected: every channel it creates (shell, exec, SFTP, tunnel)
/// gets OpenSSH's window before it is opened. This relies on SSH.NET internals; if they change, nothing is
/// wrapped and channels keep SSH.NET's window (tests/ChannelWindowTests fails then).
/// </summary>
static class ChannelWindow
{
    /// <summary>OpenSSH's channel window (CHAN_SES_WINDOW_DEFAULT).</summary>
    public const uint Size = 2 * 1024 * 1024;

    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Assembly SshNet = typeof(BaseClient).Assembly;
    static readonly Type? SessionInterface = SshNet.GetType("Renci.SshNet.ISession");
    static readonly PropertyInfo? SessionProperty = typeof(BaseClient).GetProperty("Session", Any);
    static readonly Type? ChannelType = SshNet.GetType("Renci.SshNet.Channels.Channel");
    static readonly PropertyInfo? WindowProperty = ChannelType?.GetProperty("LocalWindowSize", Any);
    // The size the channel tops its window up to after data arrives; without it the next adjust would ask for 2 GiB again.
    static readonly FieldInfo? InitialWindowField = ChannelType?.GetField("_initialWindowSize", Any);

    /// <summary>The SSH.NET internals this needs are where they were.</summary>
    public static bool Supported =>
        SessionInterface != null && SessionProperty?.SetMethod != null && WindowProperty?.SetMethod != null && InitialWindowField != null;

    static void Limit(BaseClient client)
    {
        if (!Supported) return;
        try
        {
            if (SessionProperty!.GetValue(client) is { } session and not SessionProxy)
                SessionProperty.SetValue(client, Wrap(session));
        }
        catch (Exception)
        {
            // an SSH.NET that works differently: its own window then
        }
    }

    /// <summary>A session that passes everything to <paramref name="session"/> and shrinks the windows of the channels it creates.</summary>
    internal static object Wrap(object session)
    {
        var proxy = DispatchProxy.Create(SessionInterface!, typeof(SessionProxy));
        ((SessionProxy)proxy).Target = session;
        return proxy;
    }

    internal static void Shrink(object? channel)
    {
        if (channel == null || !ChannelType!.IsInstanceOfType(channel)) return;
        WindowProperty!.SetValue(channel, Size);
        InitialWindowField!.SetValue(channel, Size);
    }

    public class SessionProxy : DispatchProxy
    {
        internal object Target = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            try
            {
                var result = method!.Invoke(Target, args);
                // CreateChannelSession, CreateChannelDirectTcpip, CreateChannelForwardedTcpip
                if (method.Name.StartsWith("CreateChannel", StringComparison.Ordinal)) Shrink(result);
                return result;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    /// <summary>SshClient whose channels open with OpenSSH's window.</summary>
    public sealed class Ssh(ConnectionInfo info) : SshClient(info)
    {
        protected override void OnConnected()
        {
            Limit(this);
            base.OnConnected();
        }
    }

    /// <summary>SftpClient whose channel opens with OpenSSH's window (SftpClient opens it in OnConnected).</summary>
    public sealed class Sftp(ConnectionInfo info) : SftpClient(info)
    {
        protected override void OnConnected()
        {
            Limit(this);
            base.OnConnected();
        }
    }
}
