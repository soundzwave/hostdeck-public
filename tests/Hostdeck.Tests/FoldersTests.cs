using Xunit;

namespace Hostdeck.Tests;

/// <summary>"New folder": empty folders kept in AppData.Folders next to the folders the hosts' groups make.</summary>
public sealed class FoldersTests
{
    public FoldersTests() => TestHome.Reset();

    static AppData D => Store.Data;
    static Device Host(string group) => new() { Name = "h", Host = "10.0.0.1", Group = group };

    [Fact]
    public void NewFolderIsCleanedUpAndMadeOnce()
    {
        Assert.True(Folders.Add(D, @" Офис \ Свичи / "));
        Assert.False(Folders.Add(D, "Офис/Свичи"));
        Assert.False(Folders.Add(D, " / "));

        Assert.Equal(["Офис/Свичи"], D.Folders);
    }

    [Fact]
    public void EmptyFolderSurvivesSaveAndLoad()
    {
        Folders.Add(D, "a/b");
        Store.Save();
        Store.Load();

        Assert.Contains("a/b", D.Folders);
    }

    [Fact]
    public void RenameMovesHostsSubfoldersAndEmptyFolders()
    {
        var inside = Host("a/b");
        var beside = Host("ab");
        D.Devices.AddRange([inside, beside]);
        Folders.Add(D, "a/empty");
        Folders.Add(D, "a");

        Assert.True(Folders.Rename(D, "a", "x/a"));

        Assert.Equal("x/a/b", inside.Group);
        Assert.Equal("ab", beside.Group); // a prefix of the name is not the folder
        Assert.Equal(["x/a", "x/a/empty"], D.Folders.Order());
    }

    [Fact]
    public void FolderCannotGoIntoItself()
    {
        Folders.Add(D, "a");

        Assert.False(Folders.Rename(D, "a", "a/b"));
        Assert.False(Folders.Rename(D, "a", " / "));
        Assert.Equal(["a"], D.Folders);
    }

    [Fact]
    public void FolderWithHostsIsNotDeleted()
    {
        D.Devices.Add(Host("a/b"));
        Folders.Add(D, "a");

        Assert.False(Folders.Remove(D, "a"));
        Assert.Contains("a", D.Folders);
    }

    [Fact]
    public void DeletingAnEmptyFolderTakesItsSubfoldersAndKeepsItsParent()
    {
        Folders.Add(D, "a/b/c");

        Assert.True(Folders.Remove(D, "a/b"));

        // "a" was on screen only around "a/b/c"; it stays where the person left it.
        Assert.Equal(["a"], D.Folders);
    }

    [Fact]
    public void ParentWithHostsIsNotAddedWhenASubfolderGoes()
    {
        D.Devices.Add(Host("a"));
        Folders.Add(D, "a/b");

        Assert.True(Folders.Remove(D, "a/b"));
        Assert.Empty(D.Folders);
    }
}
