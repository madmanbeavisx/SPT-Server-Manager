using Manager.Core.ClientSettings;
using ServerSettings.Shared;

namespace Manager.Tests;

public sealed class SettingSuggestionTests
{
    private static List<CfgEntry> Entries(string file) => [.. new CfgText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file + ".cfg"))).Entries];

    private static CfgEntry Entry(string key, string type, params string[] choices) => new("A", key, "", "", type, null, choices, false, null, null);

    [Theory]
    [InlineData("dynamicmaps", "Peek at Map Shortcut", "keys")]
    [InlineData("dynamicmaps", "Dump Info Hotkey", "keys")]
    [InlineData("dynamicmaps", "Mini-map position", "position")]
    [InlineData("dynamicmaps", "Mini-map offset horizontal", "position")]
    [InlineData("dynamicmaps", "Boss marker color", "colour")]
    [InlineData("sain", "Open Editor Shortcut", "keys")]
    [InlineData("fika", "Chat Key", "keys")]
    [InlineData("fika", "Ping Color", "colour")]
    public void Finds_keys_positions_colours_and_volumes(string file, string key, string because) =>
        Assert.Equal(because, SettingSuggestion.PersonalBecause(Entries(file).Single(entry => entry.Key == key)));

    [Fact]
    public void Finds_them_by_name_if_the_type_fits()
    {
        Assert.Equal("keys", SettingSuggestion.PersonalBecause(Entry("ToggleHotkey", "String")));
        Assert.Equal("colour", SettingSuggestion.PersonalBecause(Entry("Text colour", "String")));
        Assert.Equal("volume", SettingSuggestion.PersonalBecause(Entry("MasterVolume", "Single")));
        Assert.Equal("position", SettingSuggestion.PersonalBecause(Entry("Window", "Rect")));
        Assert.Null(SettingSuggestion.PersonalBecause(Entry("Intel level key card", "Boolean")));
        Assert.Null(SettingSuggestion.PersonalBecause(Entry("Monkeys", "String")));
        Assert.Null(SettingSuggestion.PersonalBecause(Entry("Loud volume", "Boolean")));
    }

    [Theory]
    [InlineData("dynamicmaps", "Show Boss Markers")]
    [InlineData("dynamicmaps", "Intel level required to show PMCs")]
    [InlineData("dynamicmaps", "Move Map Hotkey Speed")]
    [InlineData("dynamicmaps", "Zoom Map Hotkey Speed")]
    [InlineData("dynamicmaps", "Remember Map Position")]
    [InlineData("fika", "Keybind Overlay")]
    [InlineData("fika", "Force Bind IP")]
    [InlineData("fika", "Force IP")]
    [InlineData("fika", "UDP Port")]
    [InlineData("sain", "Disabled Patches")]
    public void Leaves_others_alone(string file, string key)
    {
        var entries = Entries(file).Where(entry => entry.Key == key).ToList();
        Assert.NotEmpty(entries);
        Assert.All(entries, entry => Assert.Null(SettingSuggestion.PersonalBecause(entry)));
    }
}
