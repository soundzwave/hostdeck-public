using Hostdeck.UI;
using Xunit;

namespace Hostdeck.Tests;

/// <summary>Terminal background pictures: copied into the profile by content, served only under their own names.</summary>
public sealed class BackgroundsTests : IDisposable
{
    readonly string source = Path.Combine(TestHome.Dir, "picked");

    public BackgroundsTests()
    {
        TestHome.Reset();
        Backgrounds.Prune("");
        Directory.CreateDirectory(source);
    }

    public void Dispose() => Directory.Delete(source, recursive: true);

    static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    static readonly byte[] Webp = [.."RIFF"u8, 0, 0, 0, 0, .."WEBPVP8 "u8];

    string Picked(string name, byte[] bytes)
    {
        var path = Path.Combine(source, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void TypeComesFromTheBytesNotTheExtension()
    {
        Assert.Equal(".png", Backgrounds.Sniff(Png));
        Assert.Equal(".webp", Backgrounds.Sniff(Webp));
        Assert.Equal(".jpg", Backgrounds.Sniff([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal(".gif", Backgrounds.Sniff("GIF89a"u8));
        Assert.Null(Backgrounds.Sniff("<svg>"u8));
        Assert.Null(Backgrounds.Sniff([]));

        var name = Backgrounds.Import(Picked("photo.jpg", Png));
        Assert.Matches("^[0-9a-f]{16}\\.png$", name);
    }

    [Fact]
    public void NotAPictureIsRefused()
    {
        var error = Assert.Throws<InvalidDataException>(() => Backgrounds.Import(Picked("evil.png", "MZ, not a picture"u8.ToArray())));
        Assert.Contains("JPEG", error.Message);
        Assert.False(Directory.Exists(Backgrounds.Dir) && Directory.EnumerateFiles(Backgrounds.Dir).Any());
    }

    [Fact]
    public void StoredCopyOutlivesTheOriginalAndIsServed()
    {
        var path = Picked("a.png", Png);
        var name = Backgrounds.Import(path);
        File.Delete(path);

        Assert.Equal("bg/" + name, Backgrounds.Url(name));
        var served = Backgrounds.Open(name);
        Assert.NotNull(served);
        Assert.Equal("image/png", served.Value.Mime);
        using var copy = new MemoryStream();
        served.Value.Stream.CopyTo(copy);
        Assert.Equal(Png, copy.ToArray());
    }

    [Fact]
    public void SamePictureTwiceIsOneFile_PruneKeepsOnlyTheCurrent()
    {
        var first = Backgrounds.Import(Picked("1.png", Png));
        Assert.Equal(first, Backgrounds.Import(Picked("2.png", Png)));
        var second = Backgrounds.Import(Picked("3.webp", Webp));

        Backgrounds.Prune(second);

        Assert.Null(Backgrounds.Url(first));
        Assert.NotNull(Backgrounds.Url(second));
        Assert.Single(Directory.EnumerateFiles(Backgrounds.Dir));
    }

    [Theory]
    [InlineData("../config.json")]
    [InlineData("..\\vault.json")]
    [InlineData("0123456789abcdef.exe")]
    [InlineData("0123456789ABCDEF.png")]
    [InlineData("")]
    public void OnlyStoredNamesAreServed(string name)
    {
        Assert.Null(Backgrounds.Open(name));
        Assert.Null(Backgrounds.Url(name));
    }

    [Fact]
    public void MissingFileMeansNoBackground()
    {
        Store.Data.Settings.BackgroundImage = "0123456789abcdef.png";
        Assert.Null(Store.Data.Settings.BackgroundConfig());

        Store.Data.Settings.BackgroundImage = Backgrounds.Import(Picked("b.png", Png));
        Assert.NotNull(Store.Data.Settings.BackgroundConfig());
    }
}
