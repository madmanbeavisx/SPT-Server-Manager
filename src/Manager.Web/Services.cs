using Manager.Core;
using Manager.Core.Archives;
using Manager.Core.Files;
using Manager.Core.Forge;
using Manager.Core.Host;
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
        services.AddSingleton(s => new UsageReader(s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IOnlinePlayers>(s => new FikaPlayers(s.GetRequiredService<ManagerPaths>()));
        services.AddSingleton<IReleases>(_ => new GitHubReleases(GitHubReleases.CreateClient(), GitHubReleases.Address));
        services.AddSingleton(s => new UpdaterMailbox(Settings(s).UpdaterDir, s.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPanelUpdates, PanelUpdates>();
        services.AddSingleton<IStatusReader, StatusReader>();
        services.AddHostedService<StartupService>();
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
        services.AddSingleton<IPlayerPack, PlayerPack>();
        services.AddSingleton<IModsChanged>(s => new ModsChangedGroup(
            new PackRebuilder(s.GetRequiredService<IPlayerPack>()), new ServedClientFiles(s.GetRequiredService<ManagerPaths>())));
        services.AddSingleton<ChangeRunner>();
        services.AddSingleton(s => new FileEditor(s.GetRequiredService<ManagerPaths>(),
        [
            new ServerModArea(s.GetRequiredService<ManagerPaths>()),
            new ClientModArea(s.GetRequiredService<ManagerPaths>(), s.GetRequiredService<IModStore>(), s.GetRequiredService<IModsChanged>()),
            new SptSettingsArea(Configs(s), s.GetRequiredService<ConfigOverlay>()),
        ]));
        services.AddSingleton(s => new ModPlanner(
            s.GetRequiredService<IForgeClient>(), s.GetRequiredService<IModStore>(), Settings(s).SptVersion, Settings(s).FikaPin));
    }

    private static void AddSpt(IServiceCollection services)
    {
        services.AddSingleton<LogBuffer>();
        services.AddSingleton<IProcessLauncher, ProcessLauncher>();
        services.AddSingleton<IHealthProbe>(_ => new SptHealthProbe());
        services.AddSingleton(s => new SptSettings(
            Configs(s), Settings(s).PristineConfigs, Settings(s).DataDir, Settings(s).BackendIp,
            s.GetRequiredService<LogBuffer>().AddFromManager));
        services.AddSingleton(s => new ConfigOverlay(
            Settings(s).PristineConfigs, Configs(s), Path.Combine(Settings(s).DataDir, "spt-settings.json"),
            s.GetRequiredService<LogBuffer>().AddFromManager));
        services.AddSingleton<IServerProcess>(s =>
        {
            var log = s.GetRequiredService<LogBuffer>();
            var kept = s.GetRequiredService<ConfigOverlay>();
            // The kept settings first, then the ones the manager insists on.
            return new SptServerProcess(
                s.GetRequiredService<IProcessLauncher>(), s.GetRequiredService<IHealthProbe>(), log,
                s.GetRequiredService<TimeProvider>(), kept, s.GetRequiredService<SptSettings>(),
                new SaveMod(Path.Combine(AppContext.BaseDirectory, "save-on-close"), s.GetRequiredService<ManagerPaths>(), log.AddFromManager));
        });
    }

    private static ManagerSettings Settings(IServiceProvider services) => services.GetRequiredService<ManagerSettings>();

    private static string Configs(IServiceProvider services) => Path.Combine(Settings(services).SptDir, "SPT_Data", "configs");
}
