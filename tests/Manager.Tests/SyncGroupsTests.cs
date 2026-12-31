using Manager.Core;
using Manager.Core.Files;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;

namespace Manager.Tests;

public sealed class SyncGroupsTests : IDisposable
{
    private const string Map = "BepInEx/plugins/Map", Loot = "BepInEx/plugins/Loot.dll", LootPatch = "BepInEx/patchers/loot-patch.dll";
    private const string File1 = "BepInEx/config/map.cfg";
    private const string First = "690000000000000000000001", Second = "690000000000000000000002";

    private const string Small = """
        syncPaths:
          - BepInEx/plugins   # everything
          - BepInEx/patchers

        exclusions:
          - "**/*.log"
        """;

    private static readonly string Default =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "narconet-config.yaml")).ReplaceLineEndings("\n");

    private readonly string _temp = Directory.CreateTempSubdirectory("group-tests-").FullName;
    private readonly SyncSettings _settings;

    public SyncGroupsTests()
    {
        var paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        Directory.CreateDirectory(paths.DataDir);
        var store = new ModStore(paths);
        store.Save(
        [
            Mod(1, "Map", Map + "/map.dll", File1),
            Mod(2, "Loot", Loot, LootPatch),
            Mod(4, "Fika", "BepInEx/plugins/Fika/Fika.Core.dll") with { BuiltIn = true },
        ]);
        _settings = new SyncSettings(paths, store);
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private static InstalledMod Mod(int id, string name, params string[] files) =>
        new(id, "g" + id, name, "1", 1, false, [], [], files.Select(file => new InstalledFile(file, "hash")).ToList());

    private string Change(string text, params SyncChange[] changes) => changes.Aggregate(text, _settings.Change);

    private string Refused(string text, SyncChange change) => Assert.Throws<FileRefusedException>(() => _settings.Change(text, change)).Message;

    private SyncModView View(string text, string name) => _settings.View(text).Mods.Single(mod => mod.Name == name);

    private string WithAdmins(string text = Small) => Change(text, new AddGroup("admin", true, []));

    private static string End(string before, string after)
    {
        before = before.ReplaceLineEndings("\n");
        Assert.StartsWith(before, after);
        return after[before.Length..].TrimStart('\n');
    }

    // ---- Groups ----

    [Fact]
    public void A_group_of_admins_and_one_of_players_can_be_added()
    {
        var text = Change(Small, new AddGroup("admin", true, []), new AddGroup("vip", false, [First, Second.ToUpperInvariant()]));
        Assert.Equal($"""
            profiles:
              admin:
                fikaAdmins: true
              vip:
                members:
                  - "{First}"
                  - "{Second}"
            """.ReplaceLineEndings("\n"), End(Small, text));
        var groups = _settings.View(text).Groups;
        Assert.Equal(["admin", "vip"], groups.Select(group => group.Name));
        Assert.True(groups[0].FikaAdmins);
        Assert.Equal([First, Second], groups[1].Members);
        Assert.Empty(groups[1].Only);
    }

    [Fact]
    public void Profiles_that_are_not_groups_are_not_shown_as_such() => Assert.Empty(_settings.View(Default).Groups);

    [Fact]
    public void A_group_can_be_changed()
    {
        var text = Change(Small, new AddGroup("vip", false, [First]), new ChangeGroup("vip", true, [Second]));
        var group = Assert.Single(_settings.View(text).Groups);
        Assert.True(group.FikaAdmins);
        Assert.Equal([Second], group.Members);
        text = Change(text, new ChangeGroup("vip", true, []));
        Assert.EndsWith("profiles:\n  vip:\n    fikaAdmins: true", text);
        text = Change(text, new ChangeGroup("vip", false, [First]));
        Assert.EndsWith($"profiles:\n  vip:\n    members:\n      - \"{First}\"", text);
    }

    [Fact]
    public void A_group_can_be_removed()
    {
        var text = Change(Default, new AddGroup("admin", true, []));
        Assert.Equal(Default, Change(text, new RemoveGroup("admin")));
        Refused(Default, new RemoveGroup("admin"));
        Refused(Default, new RemoveGroup("headless"));
        Refused(Default, new ChangeGroup("headless", true, []));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("everyone")]
    [InlineData("Headless")]
    [InlineData("TakesOver")]
    [InlineData("default")]
    [InlineData("null")]
    [InlineData("two words")]
    [InlineData("a:b")]
    [InlineData("a#b")]
    [InlineData("a/b")]
    [InlineData("12345678901234567890123456789012345678901")]
    [InlineData("VIP")] // There is "vip".
    public void Names_that_do_not_work_are_refused(string name) =>
        Refused(Change(Small, new AddGroup("vip", true, [])), new AddGroup(name, true, []));

    [Theory]
    [InlineData("yes")]
    [InlineData("123")]
    [InlineData("-a_B-")]
    [InlineData("Größe")]
    [InlineData("1234567890123456789012345678901234567890")]
    public void Other_names_work(string name) =>
        Assert.Equal(name, Assert.Single(_settings.View(Change(Small, new AddGroup(name, true, []))).Groups).Name);

    [Theory]
    [InlineData("Bea")]
    [InlineData("69000000000000000000000")]
    [InlineData("69000000000000000000000g")]
    [InlineData("690000000000000000000001\n")]
    public void Members_need_a_profile_ID(string member) => Refused(Small, new AddGroup("vip", false, [member]));

    [Fact]
    public void A_group_needs_somebody_in_it()
    {
        Refused(Small, new AddGroup("vip", false, []));
        Refused(Change(Small, new AddGroup("vip", false, [First])), new ChangeGroup("vip", false, []));
    }

    [Fact]
    public void A_group_with_mods_of_its_own_stays()
    {
        var text = Change(Small, new AddGroup("vip", false, [First]), new SetSending(Map, Sending.Everyone, "vip"));
        Assert.Contains("First choose who gets these: " + Map, Refused(text, new RemoveGroup("vip")));
        Assert.Contains("First choose who gets these: " + Map, Refused(text, new ChangeGroup("vip", false, [])));
        Change(text, new ChangeGroup("vip", true, []));
        Change(text, new SetSending(Map, Sending.Everyone), new RemoveGroup("vip"));
    }

    [Fact]
    public void A_group_name_in_another_letter_case_is_the_same()
    {
        var text = Change(WithAdmins(), new ChangeGroup("ADMIN", true, [First]), new SetSending(Map, Sending.Everyone, "Admin"));
        var group = Assert.Single(_settings.View(text).Groups);
        Assert.Equal(("admin", "admin"), (group.Name, View(text, "Map").Group));
        Assert.Equal([Map], group.Only);
    }

    [Fact]
    public void Comments_and_everything_else_stay()
    {
        var text = Change(Default, new AddGroup("admin", true, [First]), new SetSending(Map, Sending.Everyone, "admin"),
            Rules(Once(3)), new ChangeGroup("admin", true, [Second]));
        var left = new Queue<string>(Default.Split('\n'));
        foreach (var line in text.Split('\n'))
            if (left.Count > 0 && left.Peek() == line) left.Dequeue();
        Assert.Empty(left);
    }

    [Fact]
    public void A_hand_written_group_with_flow_lists_is_shown_and_not_changed()
    {
        var text = Small + $"\nprofiles:\n  vip:\n    members: [{First}]\n    only: [ {Map} ]\n";
        var group = Assert.Single(_settings.View(text).Groups);
        Assert.Equal([First, Map], group.Members.Concat(group.Only));
        Assert.Equal("vip", View(text, "Map").Group);
        Assert.Equal(YamlLists.Unsafe().Message, Refused(text, new ChangeGroup("vip", false, [First, Second])));
        Assert.Equal(YamlLists.Unsafe().Message, Refused(text, new SetSending(Map, Sending.Everyone)));
    }

    // ---- Mods ----

    [Fact]
    public void A_mod_can_be_for_one_group()
    {
        var before = WithAdmins();
        var text = Change(before, new SetSending(LootPatch, Sending.Everyone, "admin"));
        Assert.Equal($"    only:\n      - \"{LootPatch}\"\n      - \"{Loot}\"", End(before, text));
        var mod = View(text, "Loot");
        Assert.Equal(("admin", null, false), (mod.Group, mod.SendingLock, mod.Headless));
        Assert.Contains("admin", mod.HeadlessLock);
        Assert.Null(View(text, "Map").Group);
        Assert.Equal(before, Change(text, new SetSending(LootPatch, Sending.Everyone)));
        foreach (var sending in Enum.GetValues<Sending>())
        {
            var after = Change(text, new SetSending(LootPatch, sending));
            Assert.Equal((sending, null), (View(after, "Loot").Sending, View(after, "Loot").Group));
            Assert.DoesNotContain("only", after);
            Assert.Equal("admin", View(Change(after, new SetSending(LootPatch, Sending.Everyone, "admin")), "Loot").Group);
        }
    }

    [Fact]
    public void A_mod_of_a_group_does_not_count_as_sent_to_everyone()
    {
        var text = Change(WithAdmins(), new SetSending(Map, Sending.Everyone, "admin"));
        Assert.False(SyncSettings.IsSent(text, Map + "/map.dll"));
        Assert.True(SyncSettings.IsSent(text, Loot));
        Assert.True(new SyncConfig(text).IsForGroups(Map + "/sub/x.dll"));
        Assert.False(new SyncConfig(text).IsForGroups(Loot));
        Assert.True(SyncSettings.IsSent(text, Map + "/map.dll", groups: false)); // An older NarcoNet does not know groups.
    }

    [Fact]
    public void Moving_a_mod_from_one_group_to_another()
    {
        var text = Change(WithAdmins(), new AddGroup("vip", false, [First]), new SetSending(Map, Sending.Everyone, "admin"),
            new SetSending(Map, Sending.Everyone, "vip"));
        Assert.Equal("vip", View(text, "Map").Group);
        Assert.Equal([[], [Map]], _settings.View(text).Groups.Select(group => group.Only));
    }

    [Fact]
    public void A_mod_that_several_groups_have_is_shown_as_partly_sent()
    {
        var text = Small + $"\nprofiles:\n  a:\n    fikaAdmins: true\n    only:\n      - {Map}\n  b:\n    members:\n      - {First}\n    only:\n      - {Map}\n";
        Assert.Equal((null, null, null), (View(text, "Map").Group, View(text, "Map").Sending, View(text, "Map").SendingLock));
        Assert.Equal("b", View(Change(text, new SetSending(Map, Sending.Everyone, "b")), "Map").Group);
    }

    [Fact]
    public void A_pattern_of_a_group_is_named()
    {
        var text = Small + "\nprofiles:\n  a:\n    fikaAdmins: true\n    only:\n      - BepInEx/plugins/M*\n";
        Assert.Contains("BepInEx/plugins/M*", View(text, "Map").SendingLock);
        Assert.Equal("a", View(text, "Map").Group);
    }

    [Fact]
    public void Files_that_everyone_needs_cannot_be_for_a_group()
    {
        Refused(WithAdmins(), new SetSending("BepInEx/plugins/Fika", Sending.Everyone, "admin"));
        Refused(WithAdmins(), new SetSending(Map, Sending.Everyone, "nobody"));
        foreach (var path in new[]
                 {
                     "BepInEx/plugins/sptushonka", "BepInEx/patchers/sptushonka-prepatch.dll", "BepInEx/plugins/MadManBeavis-NarcoNet",
                     "BepInEx/patchers/MadManBeavis-NarcoNet", "BepInEx/plugins", "BepInEx/patchers", "BepInEx/plugins/Fika",
                 })
        {
            var config = new SyncConfig(WithAdmins());
            Assert.Throws<FileRefusedException>(() => config.SetSending(new SyncMod("x", [path], false), Sending.Everyone, "admin"));
        }
    }

    [Fact]
    public void A_groups_mod_cannot_be_sent_to_everyone_as_well() =>
        Assert.Contains("admin", Assert.Throws<FileRefusedException>(() =>
            new SyncConfig(Change(WithAdmins(), new SetSending(Map, Sending.Everyone, "admin"))).Add(SyncList.Send, Map + "/map.dll")).Message);

    // ---- Files ----

    private static readonly FileSending Own = new(FileRule.Own), Always = new(FileRule.Always);

    private static FileSending Once(int round) => new(FileRule.Once, round);

    private static SetFileRules Rules(FileSending everyone, params (string Group, FileSending Sending)[] groups) => For(File1, everyone, groups);

    private static SetFileRules For(string path, FileSending everyone, params (string Group, FileSending Sending)[] groups) =>
        new(path, everyone, groups.ToDictionary(group => group.Group, group => group.Sending));

    private static FileSending Rule(string text, string? group = null, string path = File1) => new SyncConfig(text).FileSendingOf(path, group);

    [Fact]
    public void A_file_can_be_sent_always_or_once_or_not_at_all()
    {
        var always = Change(Small, Rules(Always));
        Assert.Contains($"  - BepInEx/patchers\n  - \"{File1}\"\n", always);
        Assert.DoesNotContain("firstTime", always);
        Assert.Equal(Always, Rule(always));

        var once = Change(always, Rules(Once(1)));
        Assert.EndsWith($"firstTime:\n  - \"{File1}\"", once);
        Assert.Equal(Once(1), Rule(once));

        var again = Change(once, Rules(Once(7)));
        Assert.EndsWith($"firstTime:\n  - path: \"{File1}\"\n    round: 7", again);
        Assert.Equal(Once(7), Rule(again));
        Assert.Equal(again, Change(again, Rules(Once(7))));

        var own = Change(again, Rules(Own));
        Assert.Equal(Own, Rule(own));
        Assert.DoesNotContain(File1, own);
        Assert.Equal(Small.ReplaceLineEndings("\n"), Change(always, Rules(Own)));
    }

    public static TheoryData<FileRule, FileRule> Pairs()
    {
        var data = new TheoryData<FileRule, FileRule>();
        foreach (var everyone in Enum.GetValues<FileRule>())
        foreach (var group in Enum.GetValues<FileRule>()) data.Add(everyone, group);
        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void A_group_can_have_another_rule_for_a_file(FileRule forEveryone, FileRule forGroup)
    {
        var (everyone, group) = (new FileSending(forEveryone, 3).Clean, new FileSending(forGroup, 5).Clean);
        var before = Change(WithAdmins(), new AddGroup("vip", false, [First]));
        var text = Change(before, Rules(everyone, ("Admin", group)));
        Check(text, everyone, group);
        Assert.Equal(everyone == Own && group != Own, new SyncConfig(text).IsForGroups(File1));

        foreach (var next in Enum.GetValues<FileRule>().Select(rule => new FileSending(rule, 9).Clean))
            Check(Change(text, Rules(next, ("admin", group))), next, group);

        // The same as everyone leaves nothing behind that NarcoNet would stumble over.
        var same = Change(text, Rules(everyone));
        Check(same, everyone, everyone);
        Assert.Equal(before.Split("profiles:")[1], same.Split("profiles:")[1].Split("firstTime:")[0].TrimEnd('\n'));

        static void Check(string text, FileSending everyone, FileSending group) =>
            Assert.Equal([everyone, group, everyone], [Rule(text), Rule(text, "admin"), Rule(text, "vip")]);
    }

    [Fact]
    public void What_a_group_gets_is_written_as_NarcoNet_reads_it()
    {
        var before = WithAdmins();
        Assert.EndsWith($"""
              admin:
                fikaAdmins: true
                only:
                  - "{File1}"
                firstTime:
                  add:
                    - path: "{File1}"
                      round: 4
            """.ReplaceLineEndings("\n"), Change(before, Rules(Own, ("admin", Once(4)))));
        Assert.Contains($"    firstTime:\n      remove:\n        - \"{File1}\"", Change(before, Rules(Once(1), ("admin", Always))));
        Assert.Contains($"    syncPaths:\n      remove:\n        - \"{File1}\"", Change(before, Rules(Once(1), ("admin", Own))));
    }

    [Fact]
    public void Two_groups_can_have_a_file_that_nobody_else_gets()
    {
        var text = Change(WithAdmins(), new AddGroup("vip", false, [First]), Rules(Own, ("admin", Always), ("vip", Once(2))));
        Assert.Equal([Own, Always, Once(2)], [Rule(text), Rule(text, "admin"), Rule(text, "vip")]);
        text = Change(text, Rules(Own, ("vip", Once(2))));
        Assert.Equal([Own, Own, Once(2)], [Rule(text), Rule(text, "admin"), Rule(text, "vip")]);
        Assert.DoesNotContain(File1, Change(text, Rules(Own)));
    }

    [Fact]
    public void A_file_beside_a_mod_follows_the_mod()
    {
        const string shipped = Map + "/map.json", added = Map + "/mine.json";
        new ModStore(new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data")))
            .Save([Mod(1, "Map", Map + "/map.dll", shipped)]);
        var before = WithAdmins();

        // The folder is sent, so there is nothing to write.
        Assert.Equal(before, Change(before, For(added, Always)));
        Assert.Equal(before, Change(before, For(added, Own)));
        var once = Change(before, For(shipped, Once(2)));
        Assert.Equal(Once(2), Rule(once, path: shipped));
        Assert.DoesNotContain(shipped, Change(once, For(shipped, Own)));

        var text = Change(before, For(added, Own, ("admin", Always)));
        Assert.Equal([Own, Always], [Rule(text, path: added), Rule(text, "admin", added)]);
        Assert.Equal(before, Change(text, For(added, Own)));
        text = Change(before, For(shipped, Always, ("admin", Own)));
        Assert.Equal([Always, Own], [Rule(text, path: shipped), Rule(text, "admin", shipped)]);
        Assert.Contains("comes with Map", Refused(before, For(shipped, Own, ("admin", Always)))); // Would take it from everyone.
    }

    [Theory]
    [InlineData("BepInEx/config")]
    [InlineData("BepInEx/plugins")]
    [InlineData("BepInEx/plugins/Fika")]
    [InlineData("BepInEx/plugins/MadManBeavis-NarcoNet/x.json")]
    [InlineData("BepInEx/config/*.cfg")]
    [InlineData("BepInEx/config/../plugins/x.cfg")]
    [InlineData("user/x.cfg")]
    public void Only_settings_files_have_rules(string path) => Refused(WithAdmins(), For(path, Always));

    [Fact]
    public void A_group_that_is_gone_has_no_rule() => Refused(WithAdmins(), Rules(Own, ("vip", Always)));

    [Fact]
    public void What_the_owner_wrote_by_hand_is_in_the_way_and_named()
    {
        var held = Small.Replace("**/*.log", "BepInEx/config/m*");
        Assert.Contains("BepInEx/config/m*", Refused(held, Rules(Always)));
        Change(held, Rules(Own)); // It is so already.

        var all = Small.Replace("  - BepInEx/patchers", "  - BepInEx/patchers\n  - BepInEx/config");
        Assert.Equal(Always, Rule(all));
        Assert.Contains("BepInEx/config", Refused(all, Rules(Own)));
        // One group can still be left out.
        var text = Change(WithAdmins(all), Rules(Always, ("admin", Own)));
        Assert.Equal([Always, Own], [Rule(text), Rule(text, "admin")]);

        Refused(Small.Replace("  - BepInEx/patchers", $"  - path: {File1}\n    silent: true\n  - BepInEx/patchers"), Rules(Own));
        Assert.Contains("BepInEx/config/m*", Refused(Small + "\nfirstTime:\n  - BepInEx/config/m*\n", Rules(Always)));
    }
}
