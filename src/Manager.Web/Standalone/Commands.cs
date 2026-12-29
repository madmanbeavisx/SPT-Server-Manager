using System.ComponentModel;
using System.Diagnostics;
using Manager.Core.Install;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>What the program without Docker does when it is started with a word behind its name.</summary>
internal static class Commands
{
    public const string NotSetUp = "The manager is not set up yet. Start it without a command.";

    /// <summary>Marks the second start, for which Windows has asked the user already.</summary>
    private const string Asked = "--asked";

    public static int Run(string[] args, StandaloneHome home)
    {
        if (args is ["reset-password"]) return ResetPassword(home);
        if (args is ["autostart", "on" or "off", ..]) return Autostart(home, args[1] == "on", asked: args is [_, _, Asked]);
        Console.Error.WriteLine("""
            Start SPT-Server-Manager without anything behind it, or with one of these:
              reset-password   asks for a new password for the page
              autostart on     starts the manager with the computer, and right now
              autostart off    undoes that
            """);
        return 2;
    }

    private static int ResetPassword(StandaloneHome home)
    {
        using var held = InstanceLock.Take(home.Data);
        var settings = new SettingsFile(home.Data);
        if (settings.Load() is not { } saved) return Fail(NotSetUp);

        if (Ask("New password: ") is not { Length: >= SetupRun.LeastPassword } password) return Fail($"The password needs at least {SetupRun.LeastPassword} characters.");
        if (Ask("Again: ") != password) return Fail("The two passwords are not the same. Nothing was changed.");
        settings.Save(saved with { PasswordHash = PasswordHash.Create(password) });
        Console.WriteLine("The password was changed.");
        return 0;
    }

    private static int Autostart(StandaloneHome home, bool on, bool asked)
    {
        try
        {
            if (new SettingsFile(home.Data).Load() is not { } saved) throw new SettingsException(NotSetUp);
            if (on) InstanceLock.Take(home.Data).Dispose(); // Refuses while the manager runs in a window.
            if (OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess)
            {
                AskWindows(home, on);
            }
            else
            {
                if (on && !StandaloneProgram.IsFree(saved.Port)) throw new SettingsException($"Port {saved.Port} is in use by another program. Close that first.");
                var autostart = new CheckedAutostart(Autostarts.ForThisSystem(home, saved), CheckedAutostart.Answers(saved.Port), TroubleFile(home));
                (on ? autostart.OnAsync() : autostart.OffAsync()).GetAwaiter().GetResult();
            }
            Console.WriteLine(on
                ? $"The manager now starts with the computer. It runs already, without a window: http://localhost:{saved.Port}/"
                : "The manager was stopped and no longer starts with the computer.");
            return 0;
        }
        catch (SettingsException e) when (asked)
        {
            Tell(home, e); // The window of this start closes at once.
            return 1;
        }
    }

    /// <summary>Has Windows ask the user for administrator rights, and does it in a second start with them.</summary>
    private static void AskWindows(StandaloneHome home, bool on)
    {
        File.Delete(TroubleFile(home));
        var self = OwnProgram.Current;
        var start = new ProcessStartInfo(self.File, [.. self.Args, "autostart", on ? "on" : "off", Asked])
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var process = Process.Start(start) ?? throw new SettingsException("Windows did not start it.");
            process.WaitForExit();
            if (process.ExitCode != 0) // The second start has written down why.
                throw new SettingsException(File.Exists(TroubleFile(home)) ? File.ReadAllText(TroubleFile(home)) : $"It failed with code {process.ExitCode}.");
        }
        catch (Win32Exception)
        {
            throw new SettingsException("This needs administrator rights, and they were not given. Nothing was changed.");
        }
    }

    private static string TroubleFile(StandaloneHome home) => Path.Combine(home.Data, "autostart-error.txt");

    /// <summary>For when there is no window to write to.</summary>
    public static void Tell(StandaloneHome home, Exception e) =>
        File.WriteAllText(TroubleFile(home), e is SettingsException or InstallFailedException ? e.Message : e.ToString());

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private static string? Ask(string question)
    {
        Console.Write(question);
        if (Console.IsInputRedirected) return Console.ReadLine();
        var typed = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace) typed.Length = Math.Max(0, typed.Length - 1);
            else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
        }
        Console.WriteLine();
        return typed.ToString();
    }
}
