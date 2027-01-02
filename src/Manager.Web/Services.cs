using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.Chat;
using Manager.Core.ClientSettings;
using Manager.Core.Files;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Headless;
using Manager.Core.Host;
using Manager.Core.Install;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Players;
using Manager.Core.Packs;
using Manager.Core.Restarts;
using Manager.Core.Server;
using Manager.Core.Svm;
using Manager.Core.Updates;
using Manager.Web.Chat;
using Manager.Web.News;
using Manager.Web.Restarts;

namespace Manager.Web;

/// <summary>Puts the application together (Composition root). There is one instance of everything.</summary>
internal static class Services
{
    /// <summary>
    /// Docker allows 90 seconds before it ends the container. SPT may take 75 of them to stop.
    /// </summary>
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(85);

    public static void AddManager(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(s => ManagerSettings.Read(s.GetRequiredService<IConfiguration>()));
        services.AddSingleton(s => new ManagerPaths(Settings(s).SptDir, Settings(s).DataDir)
        {
            ServedClient = Settings(s).ServedClientDir,
        });
        services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownLimit);

        AddMods(services);
        AddSpt(services);
        AddHeadless(services);
        services.AddSignIn();

        services.AddSingleton<UserText>();
        services.AddSingleton<OperationGate>();
        services.AddSingleton<PlanStore>();
        services.AddSingleton<StartGuard>();
        services.AddSingleton<ChangeReport>();
        services.AddSingleton<FileSides>();
        services.AddSingleton<IFikaSetup, FikaSetup>();
        services.AddSingleton<SptTrial>();
        services.AddSingleton<StartupWork>();
        services.AddSingleton<ProgramRestart>();
        services.AddSingleton(s => SptUpdates.Source(Settings(s).DataDir));
        services.AddSingleton(s => SptUpdates.Create(
            s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<SptSource>(), s.GetRequiredService<TimeProvider>()));
        services.AddSingleton<SptUpdates>();
        services.AddSingleton<IVersionNews, VersionNews>();
        services.AddSingleton<IServerControl, ServerControl>();
        services.AddSingleton<IModChanges, ModChanges>();
        services.AddSingleton<FileWrites>();
        services.AddSingleton<IFileEditing, FileEditing>();
        services.AddSingleton<SyncSettings>();
        services.AddSingleton<ISyncEditing, SyncEditing>();
        services.AddSingleton(SvmCatalogue.Current);
        services.AddSingleton<SvmPresets>();
        services.AddSingleton<ISvmEnglish>(s => new SvmEnglish(
            SvmEnglish.CreateClient(), s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ISvmEditing, SvmEditing>();
        services.AddSingleton<IUpdateChecker, UpdateChecker>();
        services.AddSingleton<IInstalledList, InstalledList>();
        services.AddSingleton<IModSearch, ModSearch>();
        services.AddSingleton(s => new UsageReader(
            s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<TimeProvider>(), UsageSources.ForThisSystem(
                Settings(s).Standalone is { } home ? OwnMemory.OfProcesses(new RunningSpt(home.Data).Find) : OwnMemory.OfContainer())));
        services.AddSingleton<IOnlinePlayers>(s => new FikaPlayers(s.GetRequiredService<ManagerPaths>()));
        services.AddSingleton<IReleases>(_ => new GitHubReleases(GitHubReleases.CreateClient(), GitHubReleases.Address));
        services.AddSingleton(s => new UpdaterMailbox(Settings(s).UpdaterDir, s.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPanelUpdates, PanelUpdates>();
        services.AddSingleton<IStatusReader, StatusReader>();
        services.AddHostedService<StartupService>();
        services.AddHostedService<ClosingSignals>();
        AddNews(services);
    }

    private static void AddNews(IServiceCollection services)
    {
        services.AddSingleton<IFikaGame>(s => new FikaGame(s.GetRequiredService<ManagerPaths>()));
        services.AddSingleton<NewsHub>();
        services.AddSingleton<GameWatch>();
        services.AddSingleton<RestartStore>();
        services.AddSingleton<RestartService>();
        services.AddSingleton<IRestarts>(s => s.GetRequiredService<RestartService>());
        AddChat(services);
        services.AddHostedService<Clockwork>(); // Last, so that it is closed first and the bot can still tell of it.
    }

    private static void AddChat(IServiceCollection services)
    {
        services.AddSingleton<BotStore>();
        services.AddSingleton<Changelogs>();
        services.AddSingleton<EventTexts>();
        services.AddSingleton<FactReader>();
        services.AddSingleton<RaidQuestion>();
        services.AddSingleton<WaitList>();
        services.AddSingleton<Readiness>();
        services.AddSingleton<PingService>();
        foreach (var command in new[]
                 {
                     typeof(StatusCommand), typeof(PlayersCommand), typeof(RaidsCommand), typeof(ModsCommand), typeof(UpdatesCommand),
                     typeof(ChangelogCommand), typeof(QueueCommand), typeof(LeaderboardCommand), typeof(NotifyCommand), typeof(JoinCommand), typeof(ServerStartCommand), typeof(ServerStopCommand),
                     typeof(ServerRestartCommand), typeof(RestartInCommand), typeof(RestartCancelCommand), typeof(HeadlessStartCommand),
                     typeof(HeadlessStopCommand), typeof(HeadlessRestartCommand), typeof(SayCommand),
                 })
            services.AddSingleton(typeof(IBotCommand), command);
        services.AddSingleton<IChatHandler, CommandDesk>();
        services.AddSingleton<IChatPlatform, DiscordPlatform>();
        services.AddSingleton<StatusChannel>();
        services.AddSingleton<BotService>();
        services.AddSingleton<UpdateWatch>();
    }

    private static void AddMods(IServiceCollection services)
    {
        services.AddSingleton<IForgeClient>(s => new FikaFromGitHub(
            new ForgeClient(ForgeClient.CreateHandler(), s.GetRequiredService<TimeProvider>(), s.GetRequiredService<ManagerPaths>().Downloads),
            s.GetRequiredService<IGitHub>(), s.GetRequiredService<ManagerPaths>().Downloads));
        services.AddSingleton(new ModArchive([new ZipArchiveReader(), new SevenZipArchiveReader()]));
        services.AddSingleton<IModStore, ModStore>();
        services.AddSingleton<IModFiles, ModFiles>();
        services.AddSingleton<BackupService>();
        services.AddSingleton(s =>
        {
            var log = s.GetRequiredService<ILogger<DownloadFolder>>();
            return new DownloadFolder(s.GetRequiredService<ManagerPaths>(), text => log.LogWarning("{Text}", text));
        });
        services.AddSingleton(s =>
        {
            var log = s.GetRequiredService<ILogger<UploadFolder>>();
            return new UploadFolder(s.GetRequiredService<ManagerPaths>(), text => log.LogWarning("{Text}", text));
        });
        services.AddSingleton<UploadPlanner>();
        services.AddSingleton(s =>
        {
            var log = s.GetRequiredService<ILogger<ModQueue>>();
            return new ModQueue(s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<IModStore>(), text => log.LogWarning("{Text}", text));
        });
        services.AddSingleton<QueuePlanner>();
        services.AddSingleton(s => new DependencyCheck(s.GetRequiredService<IForgeClient>(), Settings(s).SptVersion));
        services.AddSingleton<GitHubUpdates>();
        services.AddSingleton<IGitHub>(s => new GitHubClient(
            GitHubClient.CreateHandler(), s.GetRequiredService<TimeProvider>(), s.GetRequiredService<UploadFolder>()));
        services.AddSingleton<SettingsUpload>();
        services.AddSingleton<IClientSettingsEditing, ClientSettingsEditing>();
        services.AddSingleton<ClientSettingsStore>();
        services.AddSingleton<SyncConfigFile>();
        services.AddSingleton<IGroupOnlyFiles>(s => s.GetRequiredService<SyncConfigFile>());
        services.AddSingleton<NarcoNetSettingsFile>();
        services.AddSingleton<IPlayerNames, PlayerNames>();
        services.AddSingleton<IPlayerRecords, PlayerRecords>();
        services.AddSingleton(s => new ServerSettingsFiles(
            s.GetRequiredService<ClientSettingsStore>(), s.GetRequiredService<ManagerPaths>(),
            Settings(s).Standalone?.Root ?? Path.Combine(AppContext.BaseDirectory, "server-settings"), s.GetRequiredService<NarcoNetSettingsFile>()));
        services.AddSingleton<IClientExtras>(s => s.GetRequiredService<ServerSettingsFiles>());
        services.AddSingleton<IPlayerPack, PlayerPack>();
        services.AddSingleton<IModsChanged>(s => new ModsChangedGroup(
            s.GetRequiredService<NarcoNetSettingsFile>(), // First, as it decides what the others send.
            new PackRebuilder(s.GetRequiredService<IPlayerPack>()),
            new ServedClientFiles(s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<IClientExtras>()),
            new HeadlessRenewal(s.GetRequiredService<HeadlessFleet>()))); // Last, when the others have written their files.
        services.AddSingleton<ChangeRunner>();
        services.AddSingleton(s => new FileEditor(s.GetRequiredService<ManagerPaths>(),
        [
            new ServerModArea(s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<IModStore>(), s.GetRequiredService<IModsChanged>()),
            new ClientModArea(s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<IModStore>(), s.GetRequiredService<IModsChanged>()),
            new SptSettingsArea(Configs(s), s.GetRequiredService<IKeptSettings>()),
        ]));
        services.AddSingleton(s => new ModPlanner(
            s.GetRequiredService<IForgeClient>(), s.GetRequiredService<IModStore>(), Settings(s).SptVersion, Settings(s).FikaPin));
    }

    private static void AddSpt(IServiceCollection services)
    {
        services.AddSingleton<LogBuffer>();
        services.AddSingleton<IProcessLauncher, ProcessLauncher>();
        services.AddSingleton(SptControl);
        services.AddSingleton<IHealthProbe>(_ => new SptHealthProbe());
        services.AddSingleton(s => new SptSettings(
            Configs(s), Settings(s).PristineConfigs, Settings(s).DataDir, Settings(s).BackendIp,
            s.GetRequiredService<LogBuffer>().AddFromManager));
        services.AddSingleton<IKeptSettings>(s => Settings(s) is { Standalone: not null, OwnsSpt: false } ? new SettingsInPlace(Configs(s)) : new ConfigOverlay(
            Settings(s).PristineConfigs, Configs(s), Path.Combine(Settings(s).DataDir, "spt-settings.json"),
            s.GetRequiredService<LogBuffer>().AddFromManager));
        services.AddSingleton<IServerProcess>(s =>
        {
            var log = s.GetRequiredService<LogBuffer>();
            var kept = s.GetRequiredService<IKeptSettings>();
            // In the container nothing else can have the port.
            IServerSettings[] checks = Settings(s).Standalone is null ? [] : [new FreePort(SptAddress.Port)];
            // The kept settings first, then the ones the manager insists on.
            return new ServerWithHeadless(new SptServerProcess(
                s.GetRequiredService<ISptControl>(), s.GetRequiredService<IHealthProbe>(), log,
                s.GetRequiredService<TimeProvider>(), [.. checks, kept, s.GetRequiredService<SptSettings>(),
                    new SaveMod(Settings(s).Standalone?.SaveMod ?? Path.Combine(AppContext.BaseDirectory, "save-on-close"), s.GetRequiredService<ManagerPaths>(), log.AddFromManager)]), s.GetRequiredService<HeadlessFleet>());
        });
    }

    private static void AddHeadless(IServiceCollection services)
    {
        services.AddSingleton<HeadlessStore>();
        services.AddSingleton(s => new GameCopies(s.GetRequiredService<HeadlessStore>(), Settings(s).SptVersion));
        services.AddSingleton<IFikaHeadless>(s => new FikaHeadless(s.GetRequiredService<ManagerPaths>()));
        services.AddSingleton<IHeadlessPlace>(s =>
        {
            var (store, copies) = (s.GetRequiredService<HeadlessStore>(), s.GetRequiredService<GameCopies>());
            return new WindowsPlace(id => new ClientFolder(copies.CopyIn(store.Load().Folder!), id).Folder, Settings(s).DataDir);
        });
        services.AddSingleton<ClientPreparation>();
        services.AddSingleton(_ => new SptReach());
        services.AddSingleton(s => new HeadlessPreparer(
            s.GetRequiredService<HeadlessStore>(), s.GetRequiredService<GameCopies>(), s.GetRequiredService<IModStore>(),
            new HeadlessPlugin(s.GetRequiredService<IGitHub>(), s.GetRequiredService<ModArchive>(), Path.Combine(Settings(s).DataDir, "headless-plugin")),
            s.GetRequiredService<ClientPreparation>(), s.GetRequiredService<SptReach>(), Settings(s).BackendIp));
        services.AddSingleton(s =>
        {
            var (gate, preparer) = (s.GetRequiredService<OperationGate>(), s.GetRequiredService<HeadlessPreparer>());
            return new HeadlessSupervisor(s.GetServices<IHeadlessPlace>().ToList(), async (id, ct) =>
            {
                // A client that starts again by itself must not copy mods that are half changed.
                while (gate.Current is { IsChange: true }) await Task.Delay(500, ct);
                return await preparer.GetReadyAsync(id, ct);
            }, new Uri($"https://127.0.0.1:{SptAddress.Port}"), s.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton(s => new HeadlessFleet(
            s.GetRequiredService<HeadlessStore>(), s.GetRequiredService<HeadlessSupervisor>(), s.GetRequiredService<IFikaHeadless>(),
            s.GetRequiredService<TimeProvider>(), s.GetRequiredService<LogBuffer>().AddFromManager));
        services.AddSingleton<IHeadlessControl, HeadlessControl>();
    }

    private static ISptControl SptControl(IServiceProvider services)
    {
        var log = services.GetRequiredService<LogBuffer>();
        if (Settings(services).Standalone is not { } home)
            return new DockerSptControl(services.GetRequiredService<IProcessLauncher>(), log, services.GetRequiredService<TimeProvider>());
        var program = new SptProgram(Settings(services).SptDir, Directory.Exists(home.Dotnet) ? home.Dotnet : null);
        return new RememberedSptControl(SptControls.ForThisSystem(program, OwnProgram.Current, log), new RunningSpt(home.Data));
    }

    private static ManagerSettings Settings(IServiceProvider services) => services.GetRequiredService<ManagerSettings>();

    private static string Configs(IServiceProvider services) => Path.Combine(Settings(services).SptDir, "SPT_Data", "configs");
}
