using Hostdeck.UI;
using Xunit;

namespace Hostdeck.Tests;

public sealed class JumpTests
{
    [Theory]
    [InlineData(true)] // The chain leads back to the target.
    [InlineData(false)] // The cycle only contains jump hosts.
    public async Task CycleIsRejectedBeforeOpeningAnyConnection(bool includesTarget)
    {
        var (data, target) = Chain(2);
        data.Devices[2].JumpHostId = data.Devices[includesTarget ? 0 : 1].Id;

        var error = await Assert.ThrowsAsync<JumpException>(() => Jump.ForwardAsync(target, 22, data, null!,
            (_, _) => throw new InvalidOperationException("SSH connection started before validation")));

        Assert.Equal(Lang.T("The jump host chain is longer than {0} or loops back on itself — check “Connect via”.", 5), error.Message);
    }

    [Fact]
    public async Task SixHopsAreRejectedBeforeOpeningAnyConnection()
    {
        var (data, target) = Chain(6);

        await Assert.ThrowsAsync<JumpException>(() => Jump.ForwardAsync(target, 22, data, null!,
            (_, _) => throw new InvalidOperationException("SSH connection started before validation")));
    }

    [Fact]
    public async Task FiveHopsPassValidation()
    {
        var (data, target) = Chain(5);
        var stop = new InvalidOperationException("Stop before SSH");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Jump.ForwardAsync(target, 22, data, null!, (_, _) => throw stop));

        Assert.Same(stop, error);
    }

    static (AppData, Device) Chain(int hops)
    {
        var data = new AppData();
        for (var i = 0; i <= hops; i++)
            data.Devices.Add(new Device { Name = $"Node {i}", Host = "127.0.0.1" });
        for (var i = 0; i < hops; i++)
            data.Devices[i].JumpHostId = data.Devices[i + 1].Id;
        return (data, data.Devices[0]);
    }
}
