using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Text.Json;
using Manager.Core.Install;
using Manager.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Manager.Tests;

public sealed class SetupTests : IAsyncLifetime
{
    private const string Code = "ABCD2345";
    private readonly string _temp = Directory.CreateTempSubdirectory("setup-").FullName;
    private readonly FakeSptFile _file = new();
    private readonly FakeTime _time = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    private StandaloneHome Home => new(_temp);

    public async Task InitializeAsync()
    {
        _app = SetupApp.Build(Home, 8085, Code, new NewSpt(Home.Spt, Home.Data, _file.Source(Home.Data), _ => long.MaxValue),
            new ExistingSpt(Home.Data, "5.0.1", "3.0.0", _ => false, _time), _time, builder => builder.WebHost.UseTestServer());
        await _app.StartAsync(default);
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.Services.GetRequiredService<SetupRun>().Ended;
        await _app.DisposeAsync();
        Directory.Delete(_temp, true);
    }

    private static object Choice(string password = "long enough", string address = "192.168.1.20", string way = "new") =>
        new { password, address, way };

    private async Task<(HttpStatusCode Code, JsonElement Json)> SendAsync(HttpMethod method, string path, object? body = null, string? code = Code)
    {
        using var request = new HttpRequestMessage(method, "/api/" + path);
        if (code is not null) request.Headers.Add("X-Setup-Code", code);
        if (method == HttpMethod.Post)
        {
            request.Headers.Add("X-Manager", "1");
            request.Content = JsonContent.Create(body);
        }
        using var answer = await _http.SendAsync(request, default);
        var text = await answer.Content.ReadAsStringAsync(default);
        return (answer.StatusCode, text == "" ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    private async Task<JsonElement> EndAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            var progress = (await SendAsync(HttpMethod.Get, "setup/progress")).Json;
            if (progress.GetProperty("state").GetString() != "working") return progress;
            await Task.Delay(25, default);
        }
        throw new TimeoutException();
    }

    [Fact]
    public async Task The_program_goes_on_after_the_setup()
    {
        using var app = SetupApp.Build(Home, 8085, Code, new NewSpt(Home.Spt, Home.Data, _file.Source(Home.Data), _ => long.MaxValue),
            new ExistingSpt(Home.Data, "5.0.1", "3.0.0", _ => false, _time), _time, builder => builder.WebHost.UseTestServer());
        var started = new TaskCompletionSource();
        app.Lifetime.ApplicationStarted.Register(started.SetResult);
        var program = Task.Run(() => SetupApp.Run(app));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        app.Services.GetRequiredService<SetupRun>().Start(new SetupChoice("long enough", "10.0.0.2", "new"));

        await program.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(new SettingsFile(Home.Data).Load());
    }

    [Fact]
    public async Task A_port_is_free_again_as_soon_as_its_page_is_closed()
    {
        var server = new TcpListener(IPAddress.Any, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        using (var browser = new TcpClient())
        {
            await browser.ConnectAsync(IPAddress.Loopback, port);
            Assert.False(StandaloneProgram.IsFree(port));
            (await server.AcceptSocketAsync()).Close(); // Who closes first keeps the connection for a while.
            await browser.GetStream().ReadAsync(new byte[1]);
        }
        server.Stop();

        Assert.True(StandaloneProgram.IsFree(port));
    }

    [Fact]
    public async Task An_old_page_that_asks_without_a_code_does_not_lock_the_setup()
    {
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "status", code: null)).Code);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "setup")).Code);
    }

    [Fact]
    public async Task Guessing_is_stopped_after_five_wrong_codes()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "setup", code: "ABCD2346")).Code);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(HttpMethod.Get, "setup")).Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD2346")]
    public async Task Nothing_answers_without_the_code(string? code)
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "setup", code: code)).Code);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "setup/progress", code: code)).Code);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "setup/start", Choice(), code)).Code);
        Assert.Equal(0, _file.Requests);
    }

    [Fact]
    public async Task Guessing_the_code_is_slowed_down()
    {
        for (var i = 0; i < 5; i++) await SendAsync(HttpMethod.Get, "setup", code: "WRONG" + i);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(HttpMethod.Get, "setup")).Code);

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "setup")).Code);
    }

    [Fact]
    public async Task Code_can_be_typed_in_small_letters_and_with_spaces() =>
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "setup", code: " abcd 2345")).Code);

    [Fact]
    public async Task The_page_is_told_what_it_shows()
    {
        var about = (await SendAsync(HttpMethod.Get, "setup")).Json;
        Assert.Equal(Manager.Core.Updates.TestedPair.Current.Spt, about.GetProperty("sptVersion").GetString());
        Assert.Equal(Home.Spt, about.GetProperty("folder").GetString());
        Assert.True(about.GetProperty("downloadBytes").GetInt64() > 0);
        Assert.False(about.GetProperty("alreadyThere").GetBoolean());
        Assert.Equal(JsonValueKind.Array, about.GetProperty("addresses").ValueKind);
    }

    [Theory]
    [InlineData("short", "192.168.1.20", "new", "at least 8 characters")]
    [InlineData("long enough", "", "new", "address")]
    [InlineData("long enough", "http://x/", "new", "address")]
    [InlineData("long enough", "1.2.3.4:6969", "new", "address")]
    [InlineData("long enough", "192.168.1.20", "other", "new SPT server or a folder")]
    public async Task Wrong_answers_are_explained(string password, string address, string way, string says)
    {
        var (code, json) = await SendAsync(HttpMethod.Post, "setup/start", Choice(password, address, way));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, code);
        Assert.Contains(says, json.GetProperty("message").GetString());
        Assert.Null(new SettingsFile(Home.Data).Load());
    }

    [Fact]
    public async Task A_new_server_is_set_up()
    {
        var ended = _app.WaitForShutdownAsync(default);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "setup/start", Choice(address: " server.example "))).Code);
        await ended.WaitAsync(TimeSpan.FromSeconds(20));

        var saved = new SettingsFile(Home.Data).Load()!;
        Assert.True(PasswordHash.Matches(saved.PasswordHash, "long enough"));
        Assert.Equal(("server.example", 8085, Home.Spt, true), (saved.PlayerAddress, saved.Port, saved.SptDir, saved.OwnsSpt));
        Assert.True(File.Exists(Path.Combine(Home.Spt, "SPT.Server.exe")));
    }

    [Fact]
    public async Task It_runs_only_once_at_a_time()
    {
        var ready = new TaskCompletionSource();
        _file.Ready = ready.Task;
        await SendAsync(HttpMethod.Post, "setup/start", Choice());

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, "setup/start", Choice("another one"))).Code);
        while (_file.Requests == 0) await Task.Delay(10);
        Assert.Equal("Downloading SPT", (await SendAsync(HttpMethod.Get, "setup/progress")).Json.GetProperty("step").GetString());
        ready.SetResult();
    }

    private string MakeExisting(bool fika)
    {
        var spt = Path.Combine(_temp, "mine");
        foreach (var (path, text) in new[]
            {
                ("SPT.Server.exe", "x"), ("SPT.Server.Linux", "x"), ("SPT_Data/configs/core.json", "{}"), ("SPT_Data/configs/http.json", "{}"),
                ("SPT.Server.deps.json", """{"libraries":{"SPT.Server/5.0.0-RELEASE":{}}}"""),
                (fika ? "user/mods/fika-server/FikaServer.dll" : "user/mods/other/other.dll", "x"),
            })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(spt, path))!);
            File.WriteAllText(Path.Combine(spt, path), text);
        }
        return spt;
    }

    [Fact]
    public async Task A_folder_is_looked_at_before_it_is_used()
    {
        var spt = MakeExisting(fika: true);

        var report = (await SendAsync(HttpMethod.Post, "setup/check-folder", new { folder = spt })).Json;

        Assert.Equal("5.0.0", report.GetProperty("version").GetString());
        Assert.Equal("fika-server", report.GetProperty("fikaFolder").GetString());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("refusal").ValueKind);
        Assert.Contains("no folder", (await SendAsync(HttpMethod.Post, "setup/check-folder", new { folder = spt + "x" })).Json.GetProperty("refusal").GetString());
    }

    [Fact]
    public async Task Fika_is_only_taken_over_with_a_yes()
    {
        var spt = MakeExisting(fika: true);
        var no = await SendAsync(HttpMethod.Post, "setup/start", new { password = "long enough", address = "10.0.0.2", way = "existing", folder = spt });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, no.Code);
        Assert.Contains("Fika", no.Json.GetProperty("message").GetString());
        Assert.False(File.Exists(Path.Combine(Home.Data, "mods.json")));

        var ended = _app.WaitForShutdownAsync();
        await SendAsync(HttpMethod.Post, "setup/start", new { password = "long enough", address = "10.0.0.2", way = "existing", folder = spt, takeFika = true });
        await ended.WaitAsync(TimeSpan.FromSeconds(20));

        var saved = new SettingsFile(Home.Data).Load()!;
        Assert.Equal((spt, false), (saved.SptDir, saved.OwnsSpt));
        Assert.Equal(0, _file.Requests);
    }

    [Fact]
    public async Task What_went_wrong_is_shown_and_it_can_be_tried_again()
    {
        _file.Trouble = "500";
        await SendAsync(HttpMethod.Post, "setup/start", Choice());

        var progress = await EndAsync();
        Assert.Equal("waiting", progress.GetProperty("state").GetString());
        Assert.Contains("could not be downloaded", progress.GetProperty("error").GetString());
        Assert.Null(new SettingsFile(Home.Data).Load());

        _file.Trouble = null;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "setup/start", Choice())).Code);
    }

    [Fact]
    public async Task The_address_leads_to_the_setup_page()
    {
        using var answer = await _http.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Equal("/setup.html", answer.Headers.Location!.ToString());
    }

    [Fact]
    public void Every_start_has_its_own_code()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => SetupCode.Create()).ToList();
        Assert.Equal(200, codes.Distinct().Count());
        Assert.All(codes, code => Assert.Matches("^[A-HJ-NP-Z2-9]{8}$", code));
    }
}
