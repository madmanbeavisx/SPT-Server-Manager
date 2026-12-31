using Manager.Core;
using Manager.Core.NarcoNet;

namespace Manager.Tests;

public sealed class PlayerNamesTests : IDisposable
{
    private const string First = "690000000000000000000001", Second = "690000000000000000000002";

    private readonly string _temp = Directory.CreateTempSubdirectory("player-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly PlayerNames _names;

    public PlayerNamesTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _names = new PlayerNames(_paths);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string Write(string name, string text)
    {
        Directory.CreateDirectory(_paths.Profiles);
        var file = Path.Combine(_paths.Profiles, name);
        File.WriteAllText(file, text);
        return file;
    }

    private static string Profile(string name) => $$"""{ "info": { "id": "x", "username": "{{name}}" }, "characters": {} }""";

    [Fact]
    public void Names_the_players()
    {
        Assert.Empty(_names.All()); // SPT has not run yet.
        Write(First + ".json", Profile("Zoe"));
        // A large profile, with the name at the end and others before it.
        var file = Write(Second + ".json", $$"""
            { "username": "no", "characters": { "info": { "username": "no" }, "x": "{{new string('a', 300_000)}}" },
              "info": { "other": { "username": "no" }, "username": "\u00c5da \"A\"" } }
            """);
        Assert.Equal([new KnownPlayer(First, "Zoe"), new KnownPlayer(Second, "Åda \"A\"")], _names.All().OrderBy(p => p.Id));
        Assert.Equal(2, _names.All().Count);

        File.WriteAllText(file, Profile("Bea"));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(["Bea", "Zoe"], _names.All().Select(player => player.Name));
        File.Delete(file);
        Assert.Equal(["Zoe"], _names.All().Select(player => player.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"info\": { \"username\"")]
    [InlineData("not JSON")]
    [InlineData("[]")]
    [InlineData("{ \"info\": { \"username\": 5 } }")]
    [InlineData("{ \"info\": null }")]
    public void A_broken_profile_does_not_hide_the_others(string text)
    {
        Write(First + ".json", text);
        Write(Second + ".json", Profile("Bea"));
        Assert.Equal([new KnownPlayer(Second, "Bea")], _names.All());
    }

    [Fact]
    public void Other_files_are_not_players()
    {
        Write("notes.json", Profile("no"));
        Write(First + ".json.bak", Profile("no"));
        Write(First + "0.json", Profile("no"));
        Directory.CreateDirectory(Path.Combine(_paths.Profiles, Second + ".json"));
        Assert.Empty(_names.All());
    }
}
