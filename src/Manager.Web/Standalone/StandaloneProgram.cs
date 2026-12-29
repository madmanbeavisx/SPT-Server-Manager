using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Manager.Core;
using Manager.Core.Install;
using Manager.Core.Updates;

namespace Manager.Web;

/// <summary>The program for Windows and Linux without Docker.</summary>
internal static class StandaloneProgram
{
    private const int FirstPort = 8080, LastPort = 8099;

    public static int Run(string[] args, StandaloneHome home)
    {
        if (OperatingSystem.IsWindows() && args is [WindowsAutostart.Argument])
            return WindowsService.Run(stop => RunAsService(home, stop), e => Commands.Tell(home, e));
        if (args.Length > 0) return Commands.Run(args, home);
        using var held = InstanceLock.Take(home.Data);
        var settings = new SettingsFile(home.Data);
        var saved = settings.Load() ?? SetUp(home, settings);
        if (saved is null) return 0; // Closed before it was finished.
        return RunPanel(home, saved, default);
    }

    private static int RunAsService(StandaloneHome home, CancellationToken stop)
    {
        using var held = InstanceLock.Take(home.Data);
        return RunPanel(home, new SettingsFile(home.Data).Load() ?? throw new SettingsException(Commands.NotSetUp), stop);
    }

    private static int RunPanel(StandaloneHome home, StandaloneSettings saved, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            // Nothing runs now, so an update of SPT can go on.
            SptUpdates.Create(new ManagerPaths(saved.SptDir, home.Data), SptUpdates.Source(home.Data), TimeProvider.System).RecoverAsync().GetAwaiter().GetResult();
            if (!IsFree(saved.Port))
                throw new SettingsException($"Port {saved.Port} is in use by another program. Close that, or change \"port\" in {Path.Combine(home.Data, "settings.json")}.");
            Console.WriteLine($"The panel is at http://localhost:{saved.Port}/");
            var code = ManagerApplication.Run([], home, saved.Port, stop);
            if (code != ManagerApplication.StartAgain) return code;
        }
        return 0;
    }

    private static StandaloneSettings? SetUp(StandaloneHome home, SettingsFile settings)
    {
        var port = Enumerable.Range(FirstPort, LastPort - FirstPort + 1).Where(IsFree).Select(p => (int?)p).FirstOrDefault()
            ?? throw new SettingsException($"The ports {FirstPort} to {LastPort} are all in use by other programs.");
        var code = SetupCode.Create();
        var data = home.Data;
        var source = SptUpdates.Source(data);
        // Without settings, but maybe with an update of SPT that was cut off.
        SptUpdates.Create(new ManagerPaths(home.Spt, data), source, TimeProvider.System).SettleAsync().GetAwaiter().GetResult();
        using var app = SetupApp.Build(home, port, code, new NewSpt(home.Spt, data, source, SptUpdates.FreeSpace),
            new ExistingSpt(data, TestedPair.Current.Spt, TestedPair.Current.Fika, SptRunning.In, TimeProvider.System), TimeProvider.System);

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            Console.WriteLine($"""

                To set up SPT Server Manager, open this address in a browser on this computer:

                  http://localhost:{port}/#{code}

                """);
            var others = SetupApp.Addresses();
            if (others.Count > 0) Console.WriteLine($"From another computer: {string.Join("  or  ", others.Select(a => $"http://{a}:{port}/#{code}"))}\n");
            Console.WriteLine($"The code is {code}. Keep this window open. Closing it also stops SPT.\n");
            OpenBrowser($"http://localhost:{port}/#{code}");
        });
        SetupApp.Run(app);
        return settings.Load();
    }

    internal static bool IsFree(int port)
    {
        try
        {
            using var test = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
            test.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static void OpenBrowser(string address)
    {
        var desktop = OperatingSystem.IsWindows() ? Environment.UserInteractive
            : Environment.GetEnvironmentVariable("DISPLAY") is not null || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is not null;
        if (!desktop || Console.IsOutputRedirected) return;
        try
        {
            using var _ = OperatingSystem.IsWindows()
                ? Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })
                : Process.Start(new ProcessStartInfo("xdg-open", [address]) { RedirectStandardOutput = true, RedirectStandardError = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            // The address is in the window.
        }
    }
}
