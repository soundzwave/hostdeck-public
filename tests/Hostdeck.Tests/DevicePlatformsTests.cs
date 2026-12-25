using System.Text.Json;
using System.Xml.Linq;
using Hostdeck.Import;
using Xunit;

namespace Hostdeck.Tests;

public sealed class DevicePlatformsTests
{
    [Theory]
    [InlineData("SSH-2.0-Cisco-1.25", "cisco")]
    [InlineData("access-SNR-S5210G-24TX", "snr")]
    [InlineData("core-mes2324.example", "eltex")]
    [InlineData("branch ArubaOS-CX", "aruba")]
    [InlineData("QSW-6300-32T", "qtech")]
    [InlineData("B4COM access", "b4com")]
    [InlineData("AQ-N5000-24X2C", "aquarius")]
    [InlineData("ssh-aqnos", "aquarius")]
    [InlineData("KORNFELD OS", "yadro")]
    [InlineData("NetXpert NX-34", "nateks")]
    [InlineData("Булат OS", "bulat")]
    [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13.8", "ubuntu")]
    [InlineData("OpenSSH_for_Windows_9.5", "windows")]
    [InlineData("SSH-2.0-OpenSSH_9.6", null)]
    [InlineData("SSH-2.0-dropbear", null)]
    [InlineData("superaruba", null)]
    [InlineData("10.0.0.12", null)]
    public void RecognizesBoundedVendorAndOsSignatures(string text, string? expected)
    {
        Assert.Equal(expected, DevicePlatforms.Infer(text)?.Id);
    }

    [Fact]
    public void OverrideAndConnectionEvidenceDoNotChangeProtocol()
    {
        var host = new Device { Host = "10.0.0.1", Kind = DeviceKind.Other, Name = "branch-snr" };
        Assert.Equal("snr", DevicePlatforms.Resolve(host)?.Id);
        Assert.True(DevicePlatforms.Remember(host, DevicePlatforms.Find("ubuntu")));
        Assert.False(DevicePlatforms.Remember(host, DevicePlatforms.Find("linux")));
        Assert.Equal("ubuntu", DevicePlatforms.Resolve(host)?.Id);
        host.Platform = "windows";
        Assert.Equal("windows", DevicePlatforms.Resolve(host)?.Id);
        Assert.Equal(Protocol.Ssh, host.PreferredProtocol(DoubleClickAction.Auto));
        host.Platform = null;
        host.SshPort++;
        Assert.Equal("snr", DevicePlatforms.Resolve(host)?.Id);
    }

    [Fact]
    public void UnlabelledHostsUseExistingTypeAndSerialHasNoGuess()
    {
        var host = new Device { Host = "10.0.0.1", Kind = DeviceKind.MikroTik };
        Assert.Equal("mikrotik", DevicePlatforms.Resolve(host)?.Id);
        host.Host = "COM3";
        Assert.Null(DevicePlatforms.Resolve(host));
    }

    [Fact]
    public void ExplicitCsvVendorIsImportedAndNullFieldsStayCompatible()
    {
        var (hosts, skipped) = Csv.Parse("host,vendor\n10.0.0.1,Eltex\n");
        Assert.Equal(0, skipped);
        var device = Assert.Single(hosts).Device;
        Assert.Equal("eltex", device.Platform);
        Assert.Equal("eltex", DevicePlatforms.Resolve(device)?.Id);
        using var defaults = JsonDocument.Parse(JsonSerializer.Serialize(new Device(), Store.Json));
        Assert.False(defaults.RootElement.TryGetProperty(nameof(Device.Platform), out _));
        Assert.False(defaults.RootElement.TryGetProperty(nameof(Device.ObservedPlatform), out _));
    }

    [Fact]
    public void AllCatalogIconsAreEmbeddedSvgResources()
    {
        foreach (var icon in DevicePlatforms.All.Select(p => p.Icon).Distinct())
        {
            using var resource = typeof(Device).Assembly.GetManifestResourceStream($"web/platforms/{icon}.svg");
            Assert.NotNull(resource);
            Assert.Equal(XName.Get("svg", "http://www.w3.org/2000/svg"), XDocument.Load(resource).Root?.Name);
        }
    }
}
