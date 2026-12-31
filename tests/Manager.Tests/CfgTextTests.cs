using System.Globalization;
using Manager.Core.ClientSettings;
using ServerSettings.Shared;

namespace Manager.Tests;

public class CfgTextTests
{
    private static readonly string[] Files = ["dynamicmaps.cfg", "fika.cfg", "sain.cfg"];

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)).ReplaceLineEndings("\n");

    private static CfgEntry Entry(string text, string section, string key) =>
        new CfgText(text).Entries.Single(e => e.Section == section && e.Key == key);

    private static CfgEntry Of(string type, string value = "", string? choices = null, bool several = false, string? min = null, string? max = null) =>
        new("S", "K", value, "", type, null, choices?.Split(", ") ?? [], several, min, max);

    [Fact]
    public void Reads_a_setting_with_its_explanation_and_limits()
    {
        var maps = Fixture("dynamicmaps.cfg");

        var level = Entry(maps, "3. Progression", "Intel level required to show PMCs");
        Assert.Equal(("0", "Int32", "0", "3"), (level.Value, level.Type, level.Min, level.Max));
        Assert.NotEmpty(level.Description);

        var position = new CfgText(maps).Entries.Single(e => e.Key == "Mini-map position");
        Assert.Equal(["TopRight", "BottomRight", "TopLeft", "BottomLeft", "Custom"], position.Choices);
        Assert.False(position.Several);
    }

    [Fact]
    public void Reads_explanations_of_several_lines_and_empty_values()
    {
        var fika = Fixture("fika.cfg");

        Assert.Equal("Stops loot from spawning\nSpeeds up loading for debugging", Entry(fika, "Advanced", "No Loot").Description);
        Assert.True(Entry(fika, "Coop | Quest Sharing", "Quest Types").Several);
        var ip = Entry(fika, "Network", "Force IP");
        Assert.Equal(("", ""), (ip.Value, ip.Default));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Changing_a_value_changes_only_its_line(string lineEnd)
    {
        foreach (var name in Files)
        {
            var text = Fixture(name).ReplaceLineEndings(lineEnd);
            var cfg = new CfgText(text);
            Assert.NotEmpty(cfg.Entries);
            foreach (var entry in cfg.Entries)
            {
                Assert.Equal(text, cfg.With(entry.Section, entry.Key, entry.Value));

                var changed = cfg.With(entry.Section, entry.Key, "new value");
                Assert.Equal("new value", Entry(changed, entry.Section, entry.Key).Value);
                var lines = text.Split(lineEnd).Zip(changed.Split(lineEnd)).Where(pair => pair.First != pair.Second);
                Assert.Equal($"{entry.Key} = new value", Assert.Single(lines).Second);
            }
        }
    }

    [Fact]
    public void Keeps_values_with_special_signs()
    {
        Assert.Equal("b=c # d ü", Entry("[S]\na = b=c # d ü\n", "S", "a").Value);
        Assert.Equal("[S]\na = x=y # ü\n", new CfgText("[S]\na = 1\n").With("S", "a", "x=y # ü"));
    }

    [Fact]
    public void The_last_of_two_equal_keys_counts()
    {
        const string text = "[S]\na = 1\n[T]\na = 5\n[S]\na = 2\n";
        Assert.Equal("2", Entry(text, "S", "a").Value);
        Assert.Equal("[S]\na = 1\n[T]\na = 5\n[S]\na = 3\n", new CfgText(text).With("S", "a", "3"));
    }

    [Fact]
    public void Text_before_the_first_section_has_no_section() => Assert.Equal("1", Entry("a = 1\n[S]\nb = 2\n", "", "a").Value);

    [Fact]
    public void Lines_that_are_no_settings_are_ignored() =>
        Assert.Equal(["b"], new CfgText("[S]\nnonsense\n# a = 1\n\n = 4\n  b=2").Entries.Select(e => e.Key));

    [Fact]
    public void Adds_what_is_missing()
    {
        Assert.Equal("1", Entry(new CfgText("").With("A", "k", "1"), "A", "k").Value);
        Assert.Equal("0", Entry(new CfgText("a = 1").With("", "k", "0"), "", "k").Value);

        var text = new CfgText("[A]\nx = 1\n\n[B]\ny = 2").With("A", "k", "3");
        Assert.Equal("[A]\nx = 1\nk = 3\n\n[B]\ny = 2", text);
        Assert.Equal(["1", "3", "2", "4"], new CfgText(new CfgText(text).With("C", "z", "4")).Entries.Select(e => e.Value));
    }

    [Theory]
    [InlineData("a\nb = 1")]
    [InlineData("a\rb = 1")]
    public void A_value_cannot_add_lines(string value) =>
        Assert.Throws<ArgumentException>(() => new CfgText("[S]\na = 1\n").With("S", "a", value));

    [Fact]
    public void Refuses_values_that_do_not_fit()
    {
        Assert.NotNull(SettingCheck.Mistake(Of("Boolean"), "yes"));
        Assert.NotNull(SettingCheck.Mistake(Of("Int32", min: "0", max: "3"), "4"));
        Assert.NotNull(SettingCheck.Mistake(Of("Int32"), "1.5"));
        Assert.NotNull(SettingCheck.Mistake(Of("UInt16"), "70000"));
        Assert.NotNull(SettingCheck.Mistake(Of("Single"), "a"));
        Assert.NotNull(SettingCheck.Mistake(Of("Single"), "0,25"));
        Assert.NotNull(SettingCheck.Mistake(Of("EColor", choices: "Red, Blue"), "Green"));
        Assert.NotNull(SettingCheck.Mistake(Of("EColor", choices: "Red, Blue"), "Red, Blue"));
        Assert.NotNull(SettingCheck.Mistake(Of("String", choices: "Red, Blue"), "red"));
        Assert.NotNull(SettingCheck.Mistake(Of("String"), "a\nb"));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void Accepts_values_that_fit(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            Assert.Null(SettingCheck.Mistake(Of("Boolean"), "True"));
            Assert.Null(SettingCheck.Mistake(Of("Int32", min: "0", max: "3"), "3"));
            Assert.Null(SettingCheck.Mistake(Of("Single", min: "0.05", max: "2"), "0.25"));
            Assert.Null(SettingCheck.Mistake(Of("LogLevel", choices: "Debug, Warning, Error", several: true), "Debug, Warning"));
            Assert.Null(SettingCheck.Mistake(Of("EColor", choices: "Red, Blue"), "red"));
            Assert.Null(SettingCheck.Mistake(Of("KeyboardShortcut"), "D + LeftShift"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void The_values_of_real_files_fit()
    {
        foreach (var entry in Files.SelectMany(name => new CfgText(Fixture(name)).Entries))
            Assert.Null(SettingCheck.Mistake(entry, entry.Value));
    }
}
