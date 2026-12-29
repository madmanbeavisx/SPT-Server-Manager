using System.Security.Cryptography;
using Manager.Core;
using Manager.Core.Install;
using Manager.Core.Mods;

namespace Manager.Tests;

public sealed class ExistingSptTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("existing-").FullName;
    private bool _running;

    public void Dispose() => Directory.Delete(_temp, true);

    private string Game => Path.Combine(_temp, "game");
    private string Spt => Path.Combine(Game, "SPT_Runtime");
    private string Data => Path.Combine(_temp, "data");
    private ManagerPaths Paths => new(Spt, Data);
    private ExistingSpt Existing => new(Data, "5.0.1", "3.0.0", _ => _running, new FakeTime());

    private void Make(string version = "5.0.0")
    {
        Write("SPT.Server.exe", "x");
        Write("SPT.Server.Linux", "x");
        Write("SPT.Server.deps.json", $$$"""{"libraries":{"SPT.Server/{{{version}}}-RELEASE":{} } }""");
        Write("SPT_Data/configs/core.json", """{"mine":1}""");
        Write("SPT_Data/configs/http.json", "{}");
        Write("user/profiles/a.json", "profile");
        Write("user/mods/other/other.dll", "other");
    }

    private void MakeFika()
    {
        Write("user/mods/fika-server/FikaServer.dll", "fika");
        Write("user/mods/fika-server/assets/configs/fika.jsonc", "my settings");
        Write("user/mods/fika-server/assets/database/locales/en.json", "words");
        Write("user/mods/fika-server/database/friendRequests.json", "friends");
    }

    private void Write(string path, string text)
    {
        var file = Path.Combine(Spt, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private Dictionary<string, string> Files(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    [Theory]
    [InlineData("game")]
    [InlineData("game/SPT_Runtime")]
    [InlineData("\"game\"")]
    public void The_folder_is_found_and_described_without_a_change(string typed)
    {
        Make();
        MakeFika();
        File.WriteAllText(Path.Combine(Game, "EscapeFromTarkov.exe"), "game");
        var before = Files(Game);

        var report = Existing.Look(typed.StartsWith('"') ? $"\"{Game}\"" : Path.Combine(_temp, typed));

        Assert.Null(report.Refusal);
        Assert.Equal(Path.GetFullPath(Spt), report.SptDir);
        Assert.Equal("5.0.0", report.Version);
        Assert.Equal(["fika-server", "other"], report.Mods);
        Assert.Equal("fika-server", report.FikaFolder);
        Assert.True(report.GameIsThere);
        Assert.Equal(before, Files(Game));
        Assert.False(Directory.Exists(Data));
    }

    [Theory]
    [InlineData("4.1.5", "5.0")]
    [InlineData("5.1.0", "5.0")]
    [InlineData("none", "no SPT server")]
    [InlineData("running", "is running")]
    [InlineData("missing", "no folder")]
    [InlineData("relative", "whole path")]
    public void What_cannot_be_used_is_refused_with_a_reason(string trouble, string says)
    {
        if (trouble is not ("none" or "missing")) Make(char.IsDigit(trouble[0]) ? trouble : "5.0.0");
        if (trouble == "none") Directory.CreateDirectory(Game);
        _running = trouble == "running";

        var report = Existing.Look(trouble == "relative" ? "game" : Game);

        Assert.Contains(says, report.Refusal);
    }

    [LinuxFact]
    public void Links_are_refused()
    {
        Make();
        Directory.Move(Path.Combine(Spt, "user/mods"), Path.Combine(_temp, "elsewhere"));
        Directory.CreateSymbolicLink(Path.Combine(Spt, "user/mods"), Path.Combine(_temp, "elsewhere"));
        Assert.Contains("is a link", Existing.Look(Game).Refusal);
    }

    [Fact]
    public void Taking_over_copies_first_and_leaves_the_folder_as_it_is()
    {
        Make();
        MakeFika();
        var before = Files(Game);

        Existing.TakeOver(Existing.Look(Game));

        Assert.Equal(before, Files(Game));
        var copy = Assert.Single(Directory.GetDirectories(Path.Combine(Data, "backups")));
        Assert.StartsWith("before-setup-", Path.GetFileName(copy));
        Assert.Equal(Files(Path.Combine(Spt, "SPT_Data/configs")), Files(Path.Combine(copy, "configs")));
        Assert.Equal(Files(Path.Combine(Spt, "user/mods/fika-server")), Files(Path.Combine(copy, "fika-server")));
    }

    [Fact]
    public void Fika_becomes_the_managers_and_its_settings_and_data_count_as_the_users()
    {
        Make();
        MakeFika();

        Existing.TakeOver(Existing.Look(Game));

        var fika = Assert.Single(new ModStore(Paths).Load());
        Assert.Equal(FikaMods.Server, fika.ModId);
        var hashes = fika.ServerFiles.ToDictionary(f => f.Path, f => f.Sha256);
        Assert.Equal("", hashes["fika-server/assets/configs/fika.jsonc"]);
        Assert.Equal("", hashes["fika-server/database/friendRequests.json"]);
        Assert.NotEqual("", hashes["fika-server/FikaServer.dll"]);
        Assert.NotEqual("", hashes["fika-server/assets/database/locales/en.json"]);
    }

    [Fact]
    public void Nothing_is_recorded_without_Fika()
    {
        Make();
        Existing.TakeOver(Existing.Look(Game));
        Assert.Empty(new ModStore(Paths).Load());
    }

    [Fact]
    public void A_list_of_mods_from_another_server_is_set_aside()
    {
        Make();
        var other = new InstalledMod(1, "g", "Other", "1.0.0", 1, false, [], [new InstalledFile("gone/x.dll", "h")], []);
        new ModStore(Paths).Save([other]);

        Existing.TakeOver(Existing.Look(Game));

        Assert.Empty(new ModStore(Paths).Load());
        Assert.Single(Directory.GetFiles(Data, "mods.json.other-server-*"));
    }

    [Fact]
    public void The_list_of_this_server_is_kept()
    {
        Make();
        MakeFika();
        var mod = new InstalledMod(1, "g", "Other", "1.0.0", 1, false, [], [new InstalledFile("other/other.dll", "h")], []);
        var fika = mod with { ModId = FikaMods.Server, Version = "3.0.0", ServerFiles = [new InstalledFile("fika-server/FikaServer.dll", "h")] };
        new ModStore(Paths).Save([mod, fika]);

        Existing.TakeOver(Existing.Look(Game));

        Assert.Equal([1, FikaMods.Server], new ModStore(Paths).Load().Select(m => m.ModId));
        Assert.Equal("h", new ModStore(Paths).Load()[1].ServerFiles[0].Sha256);
    }

    [Fact]
    public void A_folder_that_cannot_be_written_to_is_refused_before_anything_is_done()
    {
        Make();
        var report = Existing.Look(Game);
        Directory.Delete(Path.Combine(Spt, "user"), true);
        File.WriteAllText(Path.Combine(Spt, "user"), "in the way");

        Assert.Contains("cannot be written to", Assert.Throws<InstallFailedException>(() => Existing.TakeOver(report)).Message);
        Assert.False(Directory.Exists(Path.Combine(Data, "backups")));
    }
}
