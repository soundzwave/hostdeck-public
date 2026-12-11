using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Hostdeck.UI;
using Xunit;

namespace Hostdeck.Tests;

/// <summary>
/// UI/ChannelWindow reaches into SSH.NET internals so that SNR switches accept our channels. When an SSH.NET
/// update moves them, these tests fail instead of SNR quietly refusing every terminal again.
/// </summary>
public sealed class ChannelWindowTests
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Assembly SshNet = typeof(Renci.SshNet.BaseClient).Assembly;
    static readonly Type SessionInterface = SshNet.GetType("Renci.SshNet.ISession")!;
    static readonly Type ChannelType = SshNet.GetType("Renci.SshNet.Channels.Channel")!;

    /// <summary>Stands in for SSH.NET's session: makes real channel objects (with SSH.NET's 2 GiB window), defaults for the rest.</summary>
    public class FakeSession : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "CreateChannelSession")
                return Activator.CreateInstance(SshNet.GetType("Renci.SshNet.Channels.ChannelSession")!, Any, null,
                    [this, 0u, (uint)int.MaxValue, 65536u], null);
            var type = method.ReturnType;
            if (type == typeof(ILoggerFactory)) return NullLoggerFactory.Instance;
            return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }
    }

    [Fact]
    public void SshNetInternalsAreWhereExpected() =>
        Assert.True(ChannelWindow.Supported, "SSH.NET changed: see UI/ChannelWindow.cs, SNR switches will refuse channels again");

    [Fact]
    public void ChannelsOfAWrappedSessionGetOpenSshsWindow()
    {
        var wrapped = ChannelWindow.Wrap(DispatchProxy.Create(SessionInterface, typeof(FakeSession)));
        Assert.True(SessionInterface.IsInstanceOfType(wrapped));

        var channel = SessionInterface.GetMethod("CreateChannelSession")!.Invoke(wrapped, null)!;

        Assert.Equal(ChannelWindow.Size, (uint)ChannelType.GetProperty("LocalWindowSize", Any)!.GetValue(channel)!);
        Assert.Equal(ChannelWindow.Size, (uint)ChannelType.GetField("_initialWindowSize", Any)!.GetValue(channel)!);
    }

    [Fact]
    public void WrappedSessionPassesTheRestThrough()
    {
        var wrapped = ChannelWindow.Wrap(DispatchProxy.Create(SessionInterface, typeof(FakeSession)));

        // A property and an event of the real session, through the wrapper.
        Assert.False((bool)SessionInterface.GetProperty("IsConnected")!.GetValue(wrapped)!);
        var disconnected = SessionInterface.GetEvent("Disconnected")!;
        disconnected.AddEventHandler(wrapped, new EventHandler<EventArgs>((_, _) => { }));
    }
}
