using System.Diagnostics;
using System.Net;
using Manager.Core.Server;
using Manager.Web;

namespace Manager.Tests;

public sealed class StandaloneTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("standalone-").FullName;
    private readonly List<ManagerApp> _apps = [];

    public void Dispose()
    {
        foreach (var app in _apps) app.Dispose();
        Directory.Delete(_temp, true);
    }

    private StandaloneHome Home => new(_temp);
    private SettingsFile Settings => new(Home.Data);

    private StandaloneSettings Saved(string password = ManagerApp.Password) =>
        new(PasswordHash.Create(password), "192.168.1.20", 8080, Home.Spt, OwnsSpt: true);

    private ManagerApp App(string environmentPassword = "")
    {
        var app = new ManagerApp(_temp, environmentPassword) { StandaloneDir = _temp }.WithFika();
        _apps.Add(app);
        return app;
    }

    [Fact]
    public void Password_hash_knows_its_password_only()
    {
        var hash = PasswordHash.Create("correct horse");

        Assert.StartsWith("pbkdf2-sha256$600000$", hash);
        Assert.True(PasswordHash.Matches(hash, "correct horse"));
        Assert.False(PasswordHash.Matches(hash, "correct horsf"));
        Assert.False(PasswordHash.Matches(hash, null));
        Assert.NotEqual(hash, PasswordHash.Create("correct horse"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pbkdf2-sha256$600000$x$y")]
    [InlineData("pbkdf2-sha256$0$AAAA$AAAA")]
    [InlineData("pbkdf2-sha256$600000$AAAA$")]
    public void A_damaged_hash_matches_nothing(string hash)
    {
        Assert.False(PasswordHash.Matches(hash, ""));
        Assert.False(PasswordHash.Matches(hash, "x"));
    }

    [Fact]
    public async Task A_new_version_is_a_download()
    {
        Settings.Save(Saved());
        var app = await App().SignedInAsync(ManagerApp.Password);
        Assert.True((await app.GetAsync("panel")).Json.GetProperty("byDownload").GetBoolean());
        Assert.False((await app.GetAsync("panel")).Json.GetProperty("canUpdate").GetBoolean());
    }

    [Fact]
    public void Settings_are_kept()
    {
        Assert.Null(Settings.Load());
        var saved = Saved();

        Settings.Save(saved);

        Assert.Equal(saved, Settings.Load());
        Assert.DoesNotContain(ManagerApp.Password, File.ReadAllText(Path.Combine(Home.Data, "settings.json")));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("null")]
    [InlineData("""{"passwordHash":null,"playerAddress":"a","port":8080,"sptDir":"x","ownsSpt":true}""")]
    [InlineData("""{"passwordHash":"x","playerAddress":"a","port":0,"sptDir":"x","ownsSpt":true}""")]
    public void A_damaged_settings_file_is_said_and_kept(string content)
    {
        Directory.CreateDirectory(Home.Data);
        var file = Path.Combine(Home.Data, "settings.json");
        File.WriteAllText(file, content);

        Assert.Contains("settings.json cannot be read", Assert.Throws<SettingsException>(() => Settings.Load()).Message);
        Assert.Equal(content, File.ReadAllText(file));
    }

    [LinuxFact]
    public void The_settings_are_for_their_owner_only()
    {
        Settings.Save(Saved());
#pragma warning disable CA1416 // Linux only.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Home.Data, "settings.json")));
#pragma warning restore CA1416
    }

    [Fact]
    public void Only_one_manager_uses_a_data_folder()
    {
        using (InstanceLock.Take(Home.Data))
            Assert.Contains("already running", Assert.Throws<SettingsException>(() => InstanceLock.Take(Home.Data)).Message);
        InstanceLock.Take(Home.Data).Dispose();
    }

    [Theory]
    [InlineData("SPT.Server.Linux")]
    [InlineData("SPT.Server")]
    public void SPTs_version_is_read_from_either_system(string server)
    {
        Directory.CreateDirectory(Home.Spt);
        File.WriteAllText(Path.Combine(Home.Spt, server + ".deps.json"),
            $$$"""{"libraries":{"SPT.Server.Core/1.0.0":{},"{{{server}}}/5.0.3-RELEASE+6f2bddd.20261222":{} } }""");

        Assert.Equal("5.0.3", SptVersions.Installed(Home.Spt));
    }

    [Fact]
    public async Task Signing_in_uses_the_saved_password()
    {
        Settings.Save(Saved());
        var app = App();

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("login", new { password = "wrong" })).Code);
        await app.SignedInAsync(ManagerApp.Password);
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync("status")).Code);
    }

    [Fact]
    public async Task A_new_password_ends_all_sessions()
    {
        Settings.Save(Saved());
        var before = App();
        await before.SignedInAsync(ManagerApp.Password);
        await before.StopHostAsync();
        Settings.Save(Saved("another password"));

        var after = App();
        after.Cookie = before.Cookie;

        Assert.Equal(HttpStatusCode.Unauthorized, (await after.GetAsync("status")).Code);
    }

    [Fact]
    public async Task A_password_in_the_environment_wins()
    {
        Settings.Save(Saved());
        var app = App("from the environment");

        await app.SignedInAsync("from the environment");
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.PostAsync("login", new { password = ManagerApp.Password })).Code);
    }

    [Theory]
    [InlineData("new password\nnew password\n", 0, "The password was changed")]
    [InlineData("short\n", 1, "at least 8 characters")]
    [InlineData("new password\nnew passwort\n", 1, "not the same")]
    public async Task Password_can_be_reset(string typed, int code, string says)
    {
        Settings.Save(Saved());

        var (exit, output) = await RunAsync(["reset-password"], typed);

        Assert.Equal(code, exit);
        Assert.Contains(says, output);
        Assert.Equal(code == 0, PasswordHash.Matches(Settings.Load()!.PasswordHash, "new password"));
        Assert.Equal(code != 0, PasswordHash.Matches(Settings.Load()!.PasswordHash, ManagerApp.Password));
    }

    [Fact]
    public async Task Password_is_not_reset_while_the_manager_runs()
    {
        Settings.Save(Saved());
        using var running = InstanceLock.Take(Home.Data);

        var (exit, output) = await RunAsync(["reset-password"], "new password\nnew password\n");

        Assert.Equal(1, exit);
        Assert.Contains("already running", output);
    }

    [Fact]
    public async Task An_unknown_command_is_explained()
    {
        var (exit, output) = await RunAsync(["dance"], "");
        Assert.Equal(2, exit);
        Assert.Contains("reset-password", output);
    }

    /// <summary>The real program.</summary>
    private async Task<(int Exit, string Output)> RunAsync(string[] args, string typed)
    {
        var start = new ProcessStartInfo("dotnet", [typeof(Program).Assembly.Location, .. args])
        {
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false,
        };
        start.Environment[StandaloneHome.Setting] = _temp;
        start.Environment.Remove("MANAGER_PASSWORD");
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            try
            {
                await process.StandardInput.WriteAsync(typed);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It can end before it was typed, if it has no question. What it answered still counts.
            }
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = await process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, await output + error);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }
}
