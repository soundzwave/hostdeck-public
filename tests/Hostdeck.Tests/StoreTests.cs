using Xunit;

namespace Hostdeck.Tests;

public sealed class StoreTests
{
    public StoreTests() => TestHome.Reset();

    static void Load(string json)
    {
        File.WriteAllText(Path.Combine(TestHome.Dir, "config.json"), json);
        Store.Load();
    }

    [Fact]
    public void NewWordGroupReachesOldSettingsWithItsWords()
    {
        // Settings from a version with fewer groups, with the person's own words in one of them.
        Load("""{ "Settings": { "HighlightRules": [ { "Color": "red", "Words": "mine" } ] } }""");

        var rules = Store.Data.Settings.HighlightRules;
        Assert.Equal("mine", rules.Single(r => r.Color == "red").Words);
        Assert.Contains("trunk", rules.Single(r => r.Color == "violet").Words);
        Assert.Equal(HighlightRule.Defaults().Count, rules.Count);
    }

    [Fact]
    public void EmptiedWordGroupStaysEmpty()
    {
        Load("""{ "Settings": { "HighlightRules": [ { "Color": "violet", "Words": "" } ] } }""");

        Assert.Equal("", Store.Data.Settings.HighlightRules.Single(r => r.Color == "violet").Words);
    }
}
