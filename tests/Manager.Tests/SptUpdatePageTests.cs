using System.Net;
using System.Text.Json;
using Manager.Core.Install;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Manager.Tests;

/// <summary>Updating SPT from the page, without Docker. The program starts the panel again in between.</summary>
public sealed class SptUpdatePageTests : IAsyncDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("update-page-").FullName;
    private readonly FakeSptFile _file = new("5.0.1");
    private readonly List<ManagerApp> _apps = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var app in _apps) await app.DisposeAsync();
        Directory.Delete(_temp, true);
    }

    private StandaloneHome Home => new(_temp);

    private ManagerApp App(bool owns = true, string fika = "3.0.0", Action<FakeSpt>? onStart = null)
    {
        if (!Directory.Exists(Home.Spt))
        {
            foreach (var (path, text) in new[]
                {
                    ("SPT.Server.deps.json", """{"libraries":{"SPT.Server/5.0.0-RELEASE":{}}}"""), ("SPT_Data/configs/core.json", "{}"),
                    ("SPT_Data/configs/http.json", "{}"), ("user/profiles/a.json", "before"),
                })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Home.Spt, path))!);
                File.WriteAllText(Path.Combine(Home.Spt, path), text);
            }
            OriginalConfigs.Keep(Home.Spt, Home.Data);
            new SettingsFile(Home.Data).Save(new StandaloneSettings(PasswordHash.Create("long enough"), "10.0.0.2", 8080, Home.Spt, owns));
            File.WriteAllText(Path.Combine(Home.Data, "last-spt.txt"), "5.0.0");
            new ModStore(new(Home.Spt, Home.Data)).Save([ManagerApp.Fika(FikaMods.Server, fika), ManagerApp.Fika(FikaMods.Client, fika)]);
        }
        var app = new ManagerApp(_temp, "") { StandaloneDir = _temp, SptVersion = null, TestedSpt = "5.0.1", SptSource = _file.Source(Home.Data) };
        app.Forge.WithFika();
        app.Spt.OnStart = onStart;
        _apps.Add(app);
        return app;
    }

    private Task RecoverAsync() => SptUpdates.Create(new(Home.Spt, Home.Data), _file.Source(Home.Data), TimeProvider.System, _ => false).RecoverAsync();

    /// <summary>Waits until the panel has closed itself because of <paramref name="cause"/>. Its services are gone as soon as it has.</summary>
    private static async Task ClosedAsync(ManagerApp app, Func<Task> cause)
    {
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var restart = app.Services.GetRequiredService<ProgramRestart>();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifetime.ApplicationStopped.Register(() => closed.TrySetResult());
        await cause();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(restart.Asked);
    }

    private static JsonElement Offer(JsonElement status) => status.GetProperty("sptUpdate");

    private async Task PreparedAsync()
    {
        var app = await App().SignedInAsync("long enough");
        Assert.Equal("5.0.1", Offer(await app.StatusAsync()).GetProperty("version").GetString());
        await ClosedAsync(app, async () => Assert.Equal(HttpStatusCode.Accepted, (await app.PostAsync("spt/update")).Code));
        await RecoverAsync();
    }

    [Fact]
    public async Task The_new_SPT_runs_after_the_panel_has_started_itself_again()
    {
        await PreparedAsync();
        var app = await App().SignedInAsync("long enough");

        var status = await app.StatusAsync();
        Assert.Equal(("5.0.1", "running"), (status.GetProperty("sptVersion").GetString(), status.GetProperty("state").GetString()));
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastError").ValueKind);
        Assert.Equal(JsonValueKind.Null, Offer(status).ValueKind);
        Assert.Equal("before", File.ReadAllText(Path.Combine(Home.Spt, "user/profiles/a.json")));
        Assert.Single(Directory.GetDirectories(Path.Combine(Home.Data, "backups")));
    }

    [Fact]
    public async Task An_SPT_that_takes_no_mods_is_replaced_by_the_old_one_which_says_why()
    {
        await PreparedAsync();
        var app = App(onStart: spt =>
        {
            File.WriteAllText(Path.Combine(Home.Spt, "user/profiles/a.json"), "after");
            spt.ModsRejected = true;
            spt.RejectionReason = "OldMod is for 5.0.0.";
        });
        // SPT starts only when the test is ready, as the panel closes itself right after that.
        var ready = new TaskCompletionSource();
        app.Spt.BeforeStart = ct => ready.Task.WaitAsync(ct);
        await ClosedAsync(app, () =>
        {
            ready.SetResult();
            return Task.CompletedTask;
        });
        await RecoverAsync();

        var back = await App().SignedInAsync("long enough");

        var status = await back.StatusAsync();
        Assert.Equal(("5.0.0", "running"), (status.GetProperty("sptVersion").GetString(), status.GetProperty("state").GetString()));
        Assert.StartsWith("SPT could not be updated to 5.0.1, so 5.0.0 is back.", status.GetProperty("lastError").GetString());
        Assert.Contains("OldMod is for 5.0.0.", status.GetProperty("lastError").GetString());
        Assert.Equal("before", File.ReadAllText(Path.Combine(Home.Spt, "user/profiles/a.json")));
        Assert.Equal("5.0.1", Offer(status).GetProperty("version").GetString());
    }

    [Fact]
    public async Task Closing_the_panel_before_the_new_SPT_was_started_is_no_failure()
    {
        await PreparedAsync();
        var app = App();
        var reached = new TaskCompletionSource();
        app.Spt.BeforeStart = ct =>
        {
            reached.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        };
        _ = app.Services;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var restart = app.Services.GetRequiredService<ProgramRestart>();
        await app.StopHostAsync();
        Assert.False(restart.Asked);

        await RecoverAsync();
        var status = await (await App().SignedInAsync("long enough")).StatusAsync();
        Assert.Equal(("5.0.1", "running"), (status.GetProperty("sptVersion").GetString(), status.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task A_panel_that_is_closing_is_not_started_again()
    {
        var app = await App().SignedInAsync("long enough");
        var restart = app.Services.GetRequiredService<ProgramRestart>();
        app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        restart.Ask();
        Assert.False(restart.Asked);
    }

    [Fact]
    public async Task A_failed_download_changes_nothing()
    {
        _file.Trouble = "404";
        var app = await App().SignedInAsync("long enough");
        await app.PostAsync("spt/update");

        var status = await app.IdleAsync();
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("lastError").ValueKind);
        Assert.Equal(["start"], app.Spt.Calls);
        Assert.False(app.Services.GetRequiredService<ProgramRestart>().Asked);
    }

    [Fact]
    public async Task Nothing_is_offered_for_the_users_own_folder()
    {
        var app = await App(owns: false).SignedInAsync("long enough");
        Assert.Equal(JsonValueKind.Null, Offer(await app.StatusAsync()).ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await app.PostAsync("spt/update")).Code);
    }

    [Fact]
    public async Task The_page_says_which_mods_do_not_support_the_new_SPT()
    {
        var app = App();
        app.Store.Save([.. app.Store.Load(), new InstalledMod(7, "old.mod", "Old Mod", "1.0.0", 7, true, [], [], [])]);
        app.Forge.Incompatible.Add(7);
        await app.SignedInAsync("long enough");

        var versions = (await app.GetAsync("versions")).Json;
        var next = versions.GetProperty("next");
        Assert.Equal(("5.0.0", "5.0.1"), (versions.GetProperty("spt").GetString(), versions.GetProperty("testedSpt").GetString()));
        Assert.Equal(("5.0.1", "3.0.0"), (next.GetProperty("spt").GetString(), next.GetProperty("fika").GetString()));
        Assert.Equal(JsonValueKind.Null, next.GetProperty("panel").ValueKind); // It is this panel that brings it.
        Assert.Equal("Old Mod", Assert.Single(next.GetProperty("unsupported").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Fika_waits_for_the_new_SPT()
    {
        var app = await App(fika: "2.4.0").SignedInAsync("long enough");
        Assert.Equal("2.4.0", (await app.StatusAsync()).GetProperty("fikaVersion").GetString());
    }
}
