using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.ClientSettings;
using Manager.Core.Files;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Host;
using Manager.Core.Install;
using Manager.Core.Mods;
using Manager.Core.NarcoNet;
using Manager.Core.Packs;
using Manager.Core.Server;
using Manager.Core.Svm;
using Manager.Core.Updates;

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
    }

    private static void AddMods(IServiceCollection services)
    {
        services.AddSingleton<IForgeClient>(s => new ForgeClient(
            ForgeClient.CreateHandler(), s.GetRequiredService<TimeProvider>(), s.GetRequiredService<ManagerPaths>().Downloads));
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
        services.AddSingleton(s => new ServerSettingsFiles(
            s.GetRequiredService<ClientSettingsStore>(), s.GetRequiredService<ManagerPaths>(),
            Settings(s).Standalone?.Root ?? Path.Combine(AppContext.BaseDirectory, "server-settings"), s.GetRequiredService<NarcoNetSettingsFile>()));
        services.AddSingleton<IClientExtras>(s => s.GetRequiredService<ServerSettingsFiles>());
        services.AddSingleton<IPlayerPack, PlayerPack>();
        services.AddSingleton<IModsChanged>(s => new ModsChangedGroup(
            s.GetRequiredService<NarcoNetSettingsFile>(), // First, as it decides what the others send.
            new PackRebuilder(s.GetRequiredService<IPlayerPack>()),
            new ServedClientFiles(s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<IClientExtras>())));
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
            return new SptServerProcess(
                s.GetRequiredService<ISptControl>(), s.GetRequiredService<IHealthProbe>(), log,
                s.GetRequiredService<TimeProvider>(), [.. checks, kept, s.GetRequiredService<SptSettings>(),
                    new SaveMod(Settings(s).Standalone?.SaveMod ?? Path.Combine(AppContext.BaseDirectory, "save-on-close"), s.GetRequiredService<ManagerPaths>(), log.AddFromManager)]);
        });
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
