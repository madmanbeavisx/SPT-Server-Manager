using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Manager.Core;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Headless;
using Manager.Core.Mods;
using Manager.Core.Server;
using Manager.Core.Svm;
using Manager.Core.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Manager.Tests;

/// <summary>The web application with a fake Forge and a fake SPT, on its own temporary folders.</summary>
internal sealed class ManagerApp(string temp, string password = ManagerApp.Password) : WebApplicationFactory<Program>
{
    public const string Password = "correct horse battery";

    public ManagerPaths Paths { get; } = new(Path.Combine(temp, "spt"), Path.Combine(temp, "data"));
    public ModStore Store => new(Paths);
    public ApiForge Forge { get; init; } = new(Path.Combine(temp, "data", "downloads"));
    public FakeGitHub GitHub { get; } = new(new ManagerPaths(Path.Combine(temp, "spt"), Path.Combine(temp, "data")));
    public FakeSpt Spt { get; } = new();
    public FakeTime Time { get; init; } = new();
    public LogSpy Logs { get; } = new();

    public IReleases Releases { get; init; } = new NoReleases();
    public IOnlinePlayers Players { get; init; } = new NobodyKnown();
    public ISvmEnglish English { get; init; } = new FakeEnglish(null);
    public FakeFikaHeadless HeadlessFika { get; } = new();
    public FakeGame Game { get; } = new();
    public FakeChat Chat { get; } = new();

    /// <summary>Set for a panel that can run headless clients. Their game is a <see cref="SmallGame"/>.</summary>
    public FakePlace? Headless { get; init; }

    public string? UpdaterDir { get; init; }

    /// <summary>Set for the version without Docker.</summary>
    public string? StandaloneDir { get; init; }

    public string? FikaPin { get; init; }
    public string TestedSpt { get; init; } = "5.0.0";
    public Manager.Core.Install.SptSource? SptSource { get; init; }

    /// <summary>Null to have it read from SPT's files.</summary>
    public string? SptVersion { get; init; } = "5.0.0";

    /// <summary>The sign-in cookie that <see cref="SendAsync"/> uses, as "name=value".</summary>
    public string? Cookie { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var originals = Path.Combine(temp, "originals");
        Directory.CreateDirectory(originals);
        builder.UseEnvironment("Production");
        builder.UseSetting("MANAGER_PASSWORD", password);
        builder.UseSetting("SPT_DIR", Paths.SptDir);
        builder.UseSetting("DATA_DIR", Paths.DataDir);
        builder.UseSetting("PRISTINE_CONFIGS", originals);
        builder.UseSetting("SPT_VERSION", SptVersion);
        builder.UseSetting("UPDATER_DIR", UpdaterDir);
        builder.UseSetting(Manager.Web.StandaloneHome.Setting, StandaloneDir);
        builder.UseSetting("TESTED_FIKA", "3.0.0"); // The real one changes by itself.
        builder.UseSetting("TESTED_SPT", TestedSpt);
        builder.UseSetting("FIKA_VERSION", FikaPin);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IForgeClient>(Forge);
            services.AddSingleton<IGitHub>(GitHub);
            services.AddSingleton<IServerProcess>(s => new ServerWithHeadless(Spt, s.GetRequiredService<HeadlessFleet>()));
            services.AddSingleton<IFikaHeadless>(HeadlessFika);
            services.RemoveAll<IHeadlessPlace>();
            if (Headless is not null) services.AddSingleton<IHeadlessPlace>(Headless);
            services.AddSingleton(s => new GameCopies(s.GetRequiredService<HeadlessStore>(), SptVersion ?? "5.0.0", _ => "5.0.0", _ => new Drive("NTFS", long.MaxValue)));
            services.AddSingleton(Releases);
            if (SptSource is not null) services.AddSingleton(SptSource);
            services.AddSingleton(Players);
            services.AddSingleton<IFikaGame>(Game);
            services.AddSingleton<Manager.Web.Chat.IChatPlatform>(Chat);
            services.Remove(services.Single(s => s.ImplementationType == typeof(Manager.Web.News.Clockwork))); // Tests say when.
            services.AddSingleton(English);
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<ILoggerProvider>(Logs);
            services.AddSingleton<IStartupFilter, AddressFilter>();
        });
    }

    /// <summary>Has Fika installed already, so that the start does nothing but start SPT.</summary>
    public ManagerApp WithFika(params InstalledMod[] more)
    {
        Store.Save([Fika(FikaMods.Server, "3.0.0"), Fika(FikaMods.Client, "3.0.0"), .. more]);
        return this;
    }

    public static InstalledMod Fika(int id, string version) =>
        new(id, "fika." + id, "Fika part " + id, version, id, true, [], [], []);

    public Task<ManagerApp> SignedInAsync(bool settled = true) => SignedInAsync(password, settled);

    public async Task<ManagerApp> SignedInAsync(string secret, bool settled = true)
    {
        var answer = await PostAsync("login", new { password = secret });
        Assert.Equal(HttpStatusCode.OK, answer.Code);
        Cookie = CookieOf(answer.Response);
        if (settled) await IdleAsync();
        return this;
    }

    public static string? CookieOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values.Single().Split(';')[0] : null;

    public Task<Answer> GetAsync(string path) => SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/" + path));

    public Task<Answer> PostAsync(string path, object? body = null, string? address = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/" + path) { Content = JsonContent.Create(body ?? new { }) };
        request.Headers.Add("X-Manager", "1");
        if (address is not null) request.Headers.Add(AddressFilter.Header, address);
        return SendAsync(request);
    }

    public async Task<Answer> SendAsync(HttpRequestMessage request)
    {
        // No cookie jar: it would compare the cookie's end with the real clock.
        using var client = CreateDefaultClient();
        if (Cookie is not null) request.Headers.Add("Cookie", Cookie);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = response.Content.Headers.ContentType?.MediaType == "application/json"
            ? JsonDocument.Parse(text).RootElement : default;
        return new Answer(response, response.StatusCode, json);
    }

    public async Task<JsonElement> StatusAsync()
    {
        var answer = await GetAsync("status");
        Assert.Equal(HttpStatusCode.OK, answer.Code);
        return answer.Json;
    }

    /// <summary>Waits until no change runs, and returns the status then.</summary>
    public Task<JsonElement> IdleAsync() => StatusWhenAsync(s => !s.GetProperty("busy").GetBoolean());

    public async Task<JsonElement> StatusWhenAsync(Func<JsonElement, bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var status = await StatusAsync();
            if (condition(status)) return status;
            Assert.False(limit.IsCancellationRequested, "The status stayed at " + status);
            await Task.Yield();
        }
    }

    public Task StopHostAsync() => Services.GetRequiredService<IHost>().StopAsync();

    public sealed record Answer(HttpResponseMessage Response, HttpStatusCode Code, JsonElement Json)
    {
        public string Message => Json.GetProperty("message").GetString()!;
    }

    /// <summary>The test server has no connections, so the remote address comes from a header.</summary>
    private sealed class AddressFilter : IStartupFilter
    {
        public const string Header = "Test-Address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(
                    context.Request.Headers[Header].FirstOrDefault() ?? "10.0.0.1");
                return rest(context);
            });
            next(app);
        };
    }
}

/// <summary>So that no test asks GitHub.</summary>
internal sealed class NoReleases : IReleases
{
    public Task<Release?> NewestAsync(CancellationToken ct) => Task.FromResult<Release?>(null);
}

/// <summary>So that no test asks an SPT that happens to run on this computer.</summary>
internal sealed class NobodyKnown : IOnlinePlayers
{
    public Task<IReadOnlyList<OnlinePlayer>?> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OnlinePlayer>?>(null);
}

/// <summary>What goes on in the game. Nothing is known while <see cref="View"/> is null.</summary>
internal sealed class FakeGame : IFikaGame
{
    public GameView? View { get; set; } = new([], [], false);
    public ConcurrentQueue<string> Said { get; } = new();

    public Task<GameView?> ReadAsync(CancellationToken ct) => Task.FromResult(View);

    public Task<int> SayAsync(string text, CancellationToken ct)
    {
        Said.Enqueue(text);
        return Task.FromResult(View?.Players.Count ?? 0);
    }
}

/// <summary>Everything written to the application's log.</summary>
internal sealed class LogSpy : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        Lines.Enqueue("scope: " + state);
        return null;
    }
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
        Lines.Enqueue($"{level}: {format(state, error)} {error}");
    public void Dispose() { }
}

/// <summary>An SPT that starts at once. Stops can be held up.</summary>
internal sealed class FakeSpt : IServerProcess
{
    private readonly ConcurrentQueue<string> _calls = new();
    private volatile TaskCompletionSource? _held;
    private volatile int _state;

    public string[] Calls => _calls.ToArray();
    public ServerState State { get => (ServerState)_state; set => _state = (int)value; }
    public DateTimeOffset? RunningSince => State == ServerState.Running ? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) : null;
    public bool ModsRejected { get; set; }
    public string? RejectionReason { get; set; }
    public string? StartError { get; set; }
    public bool Leftover { get; set; }

    public bool TakeOverLeftover()
    {
        if (Leftover) State = ServerState.Failed;
        return Leftover;
    }

    public Action<FakeSpt>? OnStart { get; set; }
    public IReadOnlyList<string> Log { get; set; } = [];

    /// <summary>Makes the next stops wait until the result is completed.</summary>
    public TaskCompletionSource HoldStop() => _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Goes on before SPT is started, such as a long backup.</summary>
    public Func<CancellationToken, Task>? BeforeStart { get; set; }

    public async Task StartAsync(CancellationToken ct)
    {
        if (BeforeStart is { } before) await before(ct);
        ct.ThrowIfCancellationRequested();
        _calls.Enqueue("start");
        OnStart?.Invoke(this);
        State = ServerState.Running;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _calls.Enqueue("stop");
        State = ServerState.Stopping;
        if (_held is { } held) await held.Task;
        State = ServerState.Stopped;
    }

    public Task<bool> WaitUntilHealthyAsync(TimeSpan limit, CancellationToken ct) => Task.FromResult(State == ServerState.Running); // As the real one, also if it was never started.
}

/// <summary>A Forge in memory. Set <see cref="Down"/> to make every call fail.</summary>
internal sealed class ApiForge(string downloads) : IForgeClient
{
    private int _reading;

    public volatile bool Down;

    /// <summary>Only the Forge is away. Fika and the newest SPT come from GitHub, so they still work.</summary>
    public volatile bool Away;
    public ConcurrentDictionary<int, ForgeMod> Mods { get; } = new();
    public ConcurrentDictionary<int, string[]> Files { get; } = new();
    public Dictionary<int, ForgeVersion> Updates { get; } = [];
    public Dictionary<int, string> Blocked { get; } = [];
    public HashSet<int> Incompatible { get; } = [];
    public ConcurrentQueue<int> AskedAbout { get; } = new();
    public int UpdateChecks;
    public int FikaChecks;
    public int Refreshes;
    public int FileReads;
    public int MostFileReadsAtOnce;

    /// <summary>Awaited by the calls named, with the token they got.</summary>
    public Func<CancellationToken, Task>? OnSearch { get; set; }
    public Func<CancellationToken, Task>? OnFiles { get; set; }
    public Func<CancellationToken, Task>? OnUpdates { get; set; }
    public Func<CancellationToken, Task>? OnDownload { get; set; }
    public Func<CancellationToken, Task>? OnDependencies { get; set; }

    public static ForgeVersion Version(int id, string version, string fika = "compatible") =>
        new(id * 1000 + version.Sum(c => c), version, "https://example.test/" + id, null, fika);

    /// <summary>The files are what the download holds and what the Forge lists.</summary>
    public ApiForge Mod(int id, string name, string version, string fika, params string[] files)
    {
        Mods[id] = new ForgeMod(id, "guid." + id, name, name + " teaser", $"https://example.test/mod/{id}", Version(id, version, fika));
        Files[id] = files;
        return this;
    }

    public ApiForge WithFika(string version = "3.0.0") => this
        .Mod(FikaMods.Server, "Project Fika - Server", version, "unknown", "user/mods/fika-server/fika.dll")
        .Mod(FikaMods.Client, "Project Fika", version, "unknown", "BepInEx/plugins/Fika/Fika.Core.dll");

    public async Task<IReadOnlyList<ForgeMod>> SearchAsync(string text, string sptVersion, CancellationToken ct)
    {
        await CallAsync(OnSearch, ct);
        return Mods.Values.OrderBy(m => m.Id).ToList();
    }

    public async Task<ForgeMod> GetModAsync(int modId, string sptVersion, string? version, CancellationToken ct)
    {
        await CallAsync(null, ct, modId);
        var mod = Mods.GetValueOrDefault(modId) ?? new ForgeMod(modId, "", "Mod " + modId, "", "", null);
        return version is null || mod.Version?.Version == version ? mod : mod with { Version = null };
    }

    public async Task<IReadOnlyList<string>> GetFilesAsync(int modId, int versionId, CancellationToken ct)
    {
        Interlocked.Increment(ref FileReads);
        var now = Interlocked.Increment(ref _reading);
        InterlockedMax(ref MostFileReadsAtOnce, now);
        try
        {
            await CallAsync(OnFiles, ct);
            return Files.GetValueOrDefault(modId) ?? [];
        }
        finally
        {
            Interlocked.Decrement(ref _reading);
        }
    }

    public async Task<IReadOnlyList<ForgeDependency>> GetDependenciesAsync(int modId, string version, string sptVersion, CancellationToken ct)
    {
        await CallAsync(OnDependencies, ct, modId);
        return Dependencies.GetValueOrDefault(modId) ?? [];
    }

    public ConcurrentDictionary<int, ForgeDependency[]> Dependencies { get; } = new();

    /// <summary>By the mod that needs them. A mod that is not in it accepts every version.</summary>
    public ConcurrentDictionary<int, Dictionary<int, IReadOnlyList<string>>> Accepted { get; } = new();
    public bool NeedsDown { get; set; }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<ForgeDependency>>> GetDependenciesAsync(
        IReadOnlyDictionary<int, string> mods, string sptVersion, CancellationToken ct)
    {
        await CallAsync(null, ct);
        if (NeedsDown) throw new ForgeUnavailableException("The Forge can't be reached.");
        return mods.Keys.ToDictionary(id => id, id => (IReadOnlyList<ForgeDependency>)(Dependencies.GetValueOrDefault(id) ?? []));
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetAcceptedAsync(int modId, string version, CancellationToken ct)
    {
        await CallAsync(null, ct);
        return Accepted.GetValueOrDefault(modId) ?? [];
    }

    public ConcurrentDictionary<int, ReleaseNotes[]> Notes { get; } = new();

    public async Task<IReadOnlyList<ReleaseNotes>> GetNotesAsync(int modId, CancellationToken ct)
    {
        await CallAsync(null, ct, modId);
        return Notes.GetValueOrDefault(modId) ?? [];
    }

    public void Refresh() => Interlocked.Increment(ref Refreshes);

    public SptRelease? NewestSpt { get; set; }

    public async Task<SptRelease?> GetNewestSptAsync(CancellationToken ct)
    {
        await CallAsync(null, ct, FikaMods.Server);
        return NewestSpt;
    }

    public async Task<UpdateReport> GetUpdatesAsync(IReadOnlyDictionary<int, string> installed, string sptVersion, CancellationToken ct)
    {
        var ids = installed.Keys.ToList();
        var fika = ids.All(FikaMods.Contains);
        if (fika) Interlocked.Increment(ref FikaChecks);
        else Interlocked.Increment(ref UpdateChecks);
        foreach (var id in ids) AskedAbout.Enqueue(id);
        await CallAsync(fika ? null : OnUpdates, ct, [.. ids]);
        return new UpdateReport(
            Updates.Where(u => ids.Contains(u.Key)).ToDictionary(), Blocked.Where(b => ids.Contains(b.Key)).ToDictionary(),
            Incompatible.Where(ids.Contains).ToHashSet());
    }

    public async Task<string> DownloadAsync(int modId, ForgeVersion version, CancellationToken ct)
    {
        await CallAsync(OnDownload, ct, modId);
        Directory.CreateDirectory(downloads);
        var file = Path.Combine(downloads, $"{modId}-{version.Id}");
        if (File.Exists(file)) return file;
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var name in Files[modId])
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
            writer.Write($"{version.Version} {name}");
        }
        return file;
    }

    private async Task CallAsync(Func<CancellationToken, Task>? hook, CancellationToken ct, params int[] about)
    {
        ct.ThrowIfCancellationRequested();
        if (Down || Away && !(about.Length > 0 && about.All(FikaMods.Contains))) throw new ForgeUnavailableException("The Forge can't be reached.");
        if (hook is not null) await hook(ct);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }
}
