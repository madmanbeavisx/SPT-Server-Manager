using System.Text.Json;
using Manager.Core;
using Manager.Core.Chat;
using Manager.Core.Players;

namespace Manager.Tests;

public sealed class PlayerRecordsTests : IDisposable
{
    private const string First = "690000000000000000000001", Second = "690000000000000000000002", Third = "690000000000000000000003";

    private readonly string _temp = Directory.CreateTempSubdirectory("record-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly PlayerRecords _records;

    public PlayerRecordsTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _records = new PlayerRecords(_paths);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private string Write(string id, string text)
    {
        Directory.CreateDirectory(_paths.Profiles);
        var file = Path.Combine(_paths.Profiles, id + ".json");
        File.WriteAllText(file, text);
        return file;
    }

    /// <summary>A profile as SPT writes it, with what is not read shortened.</summary>
    internal static string Profile(string name, int level, int raids = 0, int survived = 0, int kills = 0, string? user = null, int prestige = 0, long experience = 0) =>
        JsonSerializer.Serialize(new
        {
            info = new { id = "x", username = user ?? name, password = "" },
            characters = new
            {
                pmc = new
                {
                    _id = "y",
                    Info = new { Nickname = name, Level = level, Experience = experience, PrestigeLevel = prestige },
                    Stats = new
                    {
                        Eft = new
                        {
                            OverallCounters = new
                            {
                                Items = new object[]
                                {
                                    new { Key = new[] { "Sessions", "Pmc" }, Value = raids }, new { Key = new[] { "ExitStatus", "Survived", "Pmc" }, Value = survived },
                                    new { Key = new[] { "ExitStatus", "Killed", "Pmc" }, Value = 99 }, new { Key = new[] { "Kills" }, Value = kills },
                                },
                            },
                        },
                    },
                },
                scav = new { Info = new { Nickname = "Scav", Level = 1 }, Stats = new { Eft = new { OverallCounters = new { Items = new[] { new { Key = new[] { "Sessions", "Scav" }, Value = 50 } } } } } },
            },
        });

    [Fact]
    public void Reads_what_players_did_as_PMC()
    {
        Assert.Empty(_records.All()); // SPT has not run yet.
        Write(First, Profile("Zoe", 12, 30, 17, 210, "zoe-login", 1, 100_000));
        Assert.Equal([new PlayerRecord(First, "Zoe", 1, 12, 100_000, 30, 17, 210)], _records.All());
    }

    [Fact]
    public void Leaves_out_headless_clients_and_profiles_without_a_character()
    {
        Write(First, Profile("headless_1", 1, 5, user: "headless_1"));
        Write(Second, """{ "info": { "username": "new" }, "characters": { "pmc": {}, "scav": {} } }""");
        Write(Third, "{ broken");
        Write("notes", Profile("Notes", 3));
        Assert.Empty(_records.All());
    }

    [Fact]
    public void A_new_player_has_no_raids_yet()
    {
        Write(First, """{ "info": { "username": "Al" }, "characters": { "pmc": { "Info": { "Nickname": "Al", "Level": 1 }, "Stats": { "Eft": { "OverallCounters": { "Items": [] } } } } } }""");
        Write(Second, """{ "info": { "username": "Bo" }, "characters": { "pmc": { "Info": { "Nickname": "Bo", "Level": 1 }, "Stats": null } } }""");
        Assert.Equal(["Al", "Bo"], _records.All().Where(player => player is { Raids: 0, Kills: 0, Level: 1 }).Select(player => player.Name).Order());
    }

    [Fact]
    public void Reads_a_profile_again_once_it_has_changed()
    {
        var file = Write(First, Profile("Zoe", 12));
        var at = File.GetLastWriteTimeUtc(file);
        Assert.Equal(12, _records.All().Single().Level);
        File.WriteAllText(file, Profile("Zoe", 13));
        File.SetLastWriteTimeUtc(file, at.AddMinutes(1));
        Assert.Equal(13, _records.All().Single().Level);

        // SPT is writing it at this moment.
        File.WriteAllText(file, "{ \"info\": {");
        File.SetLastWriteTimeUtc(file, at.AddMinutes(2));
        Assert.Equal(13, _records.All().Single().Level);
        File.WriteAllText(file, Profile("Zoe", 14));
        File.SetLastWriteTimeUtc(file, at.AddMinutes(2));
        Assert.Equal(14, _records.All().Single().Level);
        File.Delete(file);
        Assert.Empty(_records.All());
    }

    // ---- The text ----

    private static PlayerRecord Player(string name, int level, int raids = 10, int survived = 5, int kills = 3, int prestige = 0, long experience = 0) =>
        new(name, name, prestige, level, experience, raids, survived, kills);

    [Fact]
    public void The_best_come_first()
    {
        var text = Leaderboard.Write([Player("Low", 5), Player("High", 40, 1, 1, 1), Player("Again", 2, prestige: 1), Player("More", 5, experience: 9)]).Text!;
        Assert.Equal(
            ["**1.** Again, prestige 1, level 2: 10 raids, 50% survived, 3 kills", "**2.** High, level 40: 1 raid, 100% survived, 1 kill",
             "**3.** More, level 5: 10 raids, 50% survived, 3 kills", "**4.** Low, level 5: 10 raids, 50% survived, 3 kills"], text.Split('\n'));
    }

    [Fact]
    public void Only_players_with_raids_are_listed()
    {
        Assert.Equal("Nobody has finished a raid yet.", Leaderboard.Write([Player("New", 1, 0, 0, 0)]).Text);
        Assert.DoesNotContain("New", Leaderboard.Write([Player("New", 1, 0, 0, 0), Player("Old", 2)]).Text);
    }

    [Fact]
    public void Names_cannot_ping_and_the_list_has_an_end()
    {
        Assert.Contains(@"\@everyone", Leaderboard.Write([Player("@everyone", 1)]).Text);
        var lines = Leaderboard.Write(Enumerable.Range(0, 25).Select(i => Player(new string('*', 200), i)).ToList()).Text!.Split('\n');
        Assert.Equal(21, lines.Length);
        Assert.Equal("and 5 more", lines[^1]);
        Assert.True(string.Join('\n', lines).Length < 4000);
    }
}
