using System.ComponentModel;
using System.Diagnostics;
using Manager.Core.Server;

namespace Manager.Web;

/// <summary>Has the system start the manager with the computer (Strategy).</summary>
internal interface IAutostart
{
    /// <summary>Also starts it now. Throws a <see cref="SettingsException"/> and leaves nothing behind if it does not work.</summary>
    Task OnAsync();

    /// <summary>Also stops it.</summary>
    Task OffAsync();
}

/// <summary>Runs the system's own programs.</summary>
internal interface ISystemCommands
{
    /// <summary>Returns the program's exit code.</summary>
    Task<int> RunAsync(string program, params string[] args);
}

/// <param name="sudo">Whether administrator rights are to be asked for with sudo.</param>
internal sealed class SystemCommands(bool sudo) : ISystemCommands
{
    public async Task<int> RunAsync(string program, params string[] args)
    {
        var start = sudo ? new ProcessStartInfo("sudo", [program, .. args]) : new ProcessStartInfo(program, args);
        // Windows' programs talk a lot, and in the system's language.
        start.RedirectStandardOutput = OperatingSystem.IsWindows();
        try
        {
            using var process = Process.Start(start) ?? throw new SettingsException($"{start.FileName} did not start.");
            if (start.RedirectStandardOutput) await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Win32Exception e)
        {
            throw new SettingsException($"{start.FileName} could not be started: {e.Message}");
        }
    }
}

internal static class SystemCommandsExtensions
{
    public static async Task MustAsync(this ISystemCommands system, string program, params string[] args)
    {
        if (await system.RunAsync(program, args) is not 0 and var code)
            throw new SettingsException($"Nothing was changed, because \"{program} {args[0]}\" failed with code {code}.");
    }
}

internal static class Autostarts
{
    /// <summary>Factory Method.</summary>
    public static IAutostart ForThisSystem(StandaloneHome home, StandaloneSettings settings)
    {
        if (OperatingSystem.IsWindows())
            return new WindowsAutostart(OwnProgram.Current, home.Root, settings.SptDir, new SystemCommands(sudo: false));
        if (!Directory.Exists("/run/systemd/system"))
            throw new SettingsException("This only works on a Linux with systemd. On another one, have your system start the program itself.");
        var root = Environment.IsPrivilegedProcess;
        var user = root && Environment.GetEnvironmentVariable("SUDO_USER") is { Length: > 0 } asked ? asked : Environment.UserName;
        return new SystemdAutostart(OwnProgram.Current, user, home.Data, new SystemCommands(sudo: !root));
    }
}
