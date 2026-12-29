using System.Net;
using System.Text.Json.Nodes;
using Manager.Core.Updates;

namespace Manager.Tests;

/// <summary>The updater with a pretended Docker.</summary>
public sealed class PanelUpdaterTests : IDisposable
{
    private const string Repository = "ghcr.io/someone/panel";

    private readonly string _folder = Directory.CreateTempSubdirectory("updater-tests-").FullName;
    private readonly RushTime _time = new();
    private readonly FakeDocker _docker = new();
    private readonly UpdaterMailbox _mailbox;

    public PanelUpdaterTests()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "in"));
        _mailbox = new UpdaterMailbox(_folder, _time);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>Runs the updater until it has done what was asked, or only its start.</summary>
    private async Task<UpdaterState> RunAsync(bool ask = true)
    {
        using var closing = new CancellationTokenSource();
        var before = _mailbox.Last()?.Run ?? 0;
        var waiting = new TaskCompletionSource();
        _time.Waited = () => waiting.TrySetResult();
        var running = new PanelUpdater(_docker, _mailbox, "updater", _time).RunAsync(_ => { }, closing.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (ask)
        {
            _mailbox.Ask();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (_mailbox.Last() is not { Working: false } state || state.Run == before) await Task.Delay(10, limit.Token);
        }
        closing.Cancel();
        await running;

        // Windows cannot read the file while the heartbeat replaces it. The real updater only runs on Linux.
        using var reading = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            if (_mailbox.Last() is { } last) return last;
            await Task.Delay(10, reading.Token);
        }
    }

    [Fact]
    public async Task An_update_replaces_the_container_and_keeps_its_setup()
    {
        var state = await RunAsync();
        Assert.Equal((1, false, null), (state.Run, state.Working, state.Error));

        var panel = _docker.Containers.Values.Single(c => c.Name == "spt-1");
        Assert.True(panel.Runs);
        Assert.Equal("new", panel.ImageId);
        var made = panel.Made!;
        Assert.Equal(["PASSWORD=x"], made["Env"]!.AsArray().Select(e => e!.GetValue<string>())); // The image's own ones come from the image.
        Assert.False(made.ContainsKey("Entrypoint"));
        Assert.False(made.ContainsKey("Hostname"));
        Assert.Equal("""{"com.docker.compose.project":"p","com.docker.compose.image":"new-amd64","com.docker.compose.service":"spt"}""", made["Labels"]!.ToJsonString());
        Assert.Equal("./data:/data", made["HostConfig"]!["Binds"]![0]!.GetValue<string>());
        Assert.Equal("""{"net":{"Aliases":["spt"]}}""", made["NetworkingConfig"]!["EndpointsConfig"]!.ToJsonString());
        Assert.DoesNotContain("old-id", _docker.Containers.Keys);
        Assert.Contains("remove image old", _docker.Calls);
    }

    [Fact]
    public async Task A_version_that_does_not_get_healthy_is_taken_back()
    {
        _docker.NewIsHealthy = false;
        var state = await RunAsync();
        Assert.Equal("The new version did not start, so the previous one is back.", state.Error);
        AssertOldIsBack();
    }

    [Theory]
    [InlineData("create")]
    [InlineData("start new")]
    public async Task What_Docker_refuses_is_taken_back(string call)
    {
        _docker.Refused = call;
        var state = await RunAsync();
        Assert.Contains("No, thanks", state.Error);
        AssertOldIsBack();
    }

    private void AssertOldIsBack()
    {
        var panel = _docker.Containers.Values.Single(c => c.Id != "updater");
        Assert.Equal(("old-id", "spt-1", true), (panel.Id, panel.Name, panel.Runs));
        Assert.Contains($"tag old {Repository}:1", _docker.Calls);
    }

    [Fact]
    public async Task Nothing_is_stopped_if_there_is_nothing_newer()
    {
        _docker.NewImage = "old";
        Assert.Contains("already the newest", (await RunAsync()).Error);
        Assert.DoesNotContain("stop old-id", _docker.Calls);
    }

    [Theory]
    [InlineData("spt-server-manager:local", "built on this computer")]
    [InlineData(Repository + "@sha256:1", "one exact image")]
    public async Task An_image_that_cannot_be_downloaded_anew_is_refused(string image, string error)
    {
        foreach (var container in _docker.Containers.Values) container.Image = image;
        Assert.Contains(error, (await RunAsync()).Error);
        Assert.DoesNotContain("stop old-id", _docker.Calls);
    }

    [Fact]
    public async Task Data_inside_the_container_is_not_risked()
    {
        _docker.Containers["old-id"].Binds = ["./data:/data", "updater:/updater"];
        Assert.Contains("/opt/spt/user is not kept", (await RunAsync()).Error);
        Assert.DoesNotContain("stop old-id", _docker.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_interrupted_update_is_finished_at_the_next_start(bool healthy)
    {
        _docker.NewIsHealthy = healthy;
        _docker.Containers["old-id"].Name = "spt-1-before-update";
        _docker.Containers["old-id"].Runs = false;
        _docker.Add("new-id", "spt-1", "new");
        _mailbox.Write(new UpdaterState(4, true, "Restarting", null, default));

        var state = await RunAsync(ask: false);
        Assert.Equal((4, false), (state.Run, state.Working));
        Assert.Equal(healthy, state.Error is null);
        if (!healthy) AssertOldIsBack();
        else Assert.Equal("new-id", _docker.Containers.Values.Single(c => c.Id != "updater").Id);
    }

    [Fact]
    public async Task A_stopped_panel_is_started_after_an_interruption()
    {
        _docker.Containers["old-id"].Runs = false;
        _mailbox.Write(new UpdaterState(1, true, "Restarting", null, default));
        Assert.NotNull((await RunAsync(ask: false)).Error);
        Assert.True(_docker.Containers["old-id"].Runs);
    }

    [Fact]
    public async Task A_request_from_before_the_start_is_dropped()
    {
        _mailbox.Ask();
        Assert.Equal(0, (await RunAsync(ask: false)).Run);
        Assert.False(_mailbox.Take());
    }

    [Theory]
    [InlineData("""{"tag_name":"v1.10.2"}""", "1.10.2")]
    [InlineData("""{"tag_name":"nightly"}""", null)]
    [InlineData("""{"tag_name":null}""", null)]
    [InlineData("[]", null)]
    [InlineData("oops", null)]
    public async Task GitHubs_answer_is_read(string answer, string? version)
    {
        using var http = new HttpClient(new Answering(answer));
        var release = await new GitHubReleases(http, "http://github.test/").NewestAsync(default);
        Assert.Equal(version, release?.Version.ToString());
        if (version is not null) Assert.EndsWith("/releases/tag/v1.10.2", release!.Url);
    }

    [Fact]
    public async Task A_release_names_its_pair()
    {
        using var http = new HttpClient(new Answering("""{"tag_name":"v1.10.2","spt":"5.0.7","sptImage":"sha256:x","fika":"3.1.0"}"""));
        Assert.Equal(new TestedPair("5.0.7", "sha256:x", "3.1.0"), (await new GitHubReleases(http, "http://github.test/").NewestAsync(default))!.Pair);
    }

    private sealed class Answering(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
    }

    /// <summary>A clock on which every wait is over at once.</summary>
    private sealed class RushTime : TimeProvider
    {
        private long _ticks;
        public Action? Waited { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _ticks));
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Add(ref _ticks, dueTime.Ticks);
            Waited?.Invoke();
            return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class FakeContainer(string id)
    {
        public string Id => id;
        public string Name = "";
        public string Image = Repository + ":1";
        public string ImageId = "";
        public bool Runs = true;
        public string[] Binds = ["./data:/data", "./spt:/opt/spt/user", "updater:/updater"];
        public JsonObject? Made;
    }

    private sealed class FakeDocker : IDockerEngine
    {
        public Dictionary<string, FakeContainer> Containers { get; } = [];
        public List<string> Calls { get; } = [];
        public string NewImage = "new";
        public bool NewIsHealthy = true;
        public string? Refused;

        public FakeDocker()
        {
            Add("updater", "updater-1", "old").Binds = ["updater:/updater"];
            Add("old-id", "spt-1", "old");
        }

        public FakeContainer Add(string id, string name, string image) =>
            Containers[id] = new FakeContainer(id) { Name = name, ImageId = image };

        private FakeContainer? Find(string id) => Containers.GetValueOrDefault(id) ?? Containers.Values.SingleOrDefault(c => c.Name == id);

        private Task Call(string call)
        {
            if (call == Refused) throw new UpdateFailedException("Docker says: No, thanks");
            Calls.Add(call);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListAsync(string label, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(label == "com.docker.compose.project=p" ? [.. Containers.Keys] : []);

        public Task<JsonObject?> ContainerAsync(string id, CancellationToken ct) => Task.FromResult(Find(id) is not { } c ? null : new JsonObject
        {
            ["Id"] = c.Id,
            ["Name"] = "/" + c.Name,
            ["Image"] = c.ImageId,
            ["State"] = new JsonObject
            {
                ["Running"] = c.Runs,
                ["Health"] = new JsonObject { ["Status"] = c.ImageId == "old" || NewIsHealthy ? "healthy" : "unhealthy" },
            },
            ["Config"] = new JsonObject
            {
                ["Hostname"] = c.Id[..3],
                ["Image"] = c.Image,
                ["Env"] = new JsonArray("PASSWORD=x", "PATH=/old"),
                ["Entrypoint"] = new JsonArray("tini"),
                ["Labels"] = new JsonObject { ["com.docker.compose.project"] = "p", ["com.docker.compose.image"] = c.ImageId, ["com.docker.compose.service"] = "spt", ["title"] = "old" },
            },
            ["HostConfig"] = new JsonObject { ["Binds"] = new JsonArray(c.Binds.Select(b => (JsonNode)b).ToArray()) },
            ["Mounts"] = new JsonArray(c.Binds.Select(b => (JsonNode)new JsonObject { ["Destination"] = b.Split(':')[1] }).ToArray()),
            ["NetworkSettings"] = new JsonObject
            {
                ["Networks"] = new JsonObject { ["net"] = new JsonObject { ["Aliases"] = new JsonArray("spt", c.Id[..3]), ["IPAddress"] = "172.18.0.2" } },
            },
        });

        public Task<JsonObject?> ImageAsync(string id, CancellationToken ct)
        {
            var found = id is "old" or "new" ? id : NewImage;
            return Task.FromResult<JsonObject?>(new JsonObject
            {
                ["Id"] = found,
                ["Config"] = new JsonObject
                {
                    ["Env"] = new JsonArray("PATH=/" + found),
                    ["Entrypoint"] = new JsonArray("tini"),
                    ["Labels"] = new JsonObject { ["title"] = found, ["com.docker.compose.service"] = "spt" },
                },
            });
        }

        public Task<string?> PlatformIdAsync(string id, CancellationToken ct) => Task.FromResult<string?>(NewImage + "-amd64");
        public Task PullAsync(string repository, string tag, CancellationToken ct) => Call($"pull {repository}:{tag}");
        public Task TagAsync(string image, string repository, string tag, CancellationToken ct) => Call($"tag {image} {repository}:{tag}");
        public Task RemoveImageAsync(string image, CancellationToken ct) => Call("remove image " + image);
        public Task ConnectAsync(string network, string container, JsonObject endpoint, CancellationToken ct) => Call($"connect {network}");

        public Task CreateAsync(string name, JsonObject container, CancellationToken ct)
        {
            Call("create");
            Assert.DoesNotContain(Containers.Values, c => c.Name == name);
            Add("new-id", name, "new").Made = (JsonObject)container.DeepClone();
            Containers["new-id"].Runs = false;
            return Task.CompletedTask;
        }

        public Task StartAsync(string id, CancellationToken ct)
        {
            var container = Find(id)!;
            Call("start " + container.ImageId);
            container.Runs = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(string id, CancellationToken ct)
        {
            Find(id)!.Runs = false;
            return Call("stop " + id);
        }

        public Task RenameAsync(string id, string name, CancellationToken ct)
        {
            Find(id)!.Name = name;
            return Call("rename");
        }

        public Task RemoveAsync(string id, CancellationToken ct)
        {
            Containers.Remove(id);
            return Call("remove " + id);
        }
    }
}
