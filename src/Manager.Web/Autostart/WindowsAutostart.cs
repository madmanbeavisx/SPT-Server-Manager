using Manager.Core.Server;

namespace Manager.Web;

/// <summary>A service with an account of its own, which gets rights to the manager's and SPT's folders and nothing else.</summary>
/// <param name="root">The folder that everything of the manager is in.</param>
/// <param name="spt">SPT's folder, in there or elsewhere.</param>
internal sealed class WindowsAutostart(OwnProgram program, string root, string spt, ISystemCommands system) : IAutostart
{
    public const string Name = "SPTServerManager";

    /// <summary>With this Windows starts the program.</summary>
    public const string Argument = "--service";

    private const string Account = @"NT SERVICE\" + Name; // Windows makes it with the service. It has no password.

    private IEnumerable<string> Folders => IsIn(spt, root) ? [root] : [root, spt];

    public async Task OnAsync()
    {
        if (await ExistsAsync()) await RemoveAsync();
        try
        {
            var command = string.Join(' ', program.Args.Prepend(program.File).Select(part => $"\"{part}\"").Append(Argument));
            await system.MustAsync("sc.exe", "create", Name, "binPath=", command, "obj=", Account, "start=", "auto", "DisplayName=", "SPT Server Manager");
            await system.MustAsync("sc.exe", "description", Name, "Runs an SPT server and its web page.");
            await system.MustAsync("sc.exe", "failure", Name, "reset=", "3600", "actions=", "restart/10000/restart/60000//0");
            await system.MustAsync("sc.exe", "failureflag", Name, "1"); // Also if it ends with an error, not only if it crashes.
            foreach (var folder in Folders) await system.MustAsync("icacls.exe", folder, "/grant", Account + ":(OI)(CI)M", "/Q");
            await system.MustAsync("sc.exe", "start", Name);
        }
        catch (SettingsException)
        {
            await RemoveAsync();
            throw;
        }
    }

    public async Task OffAsync()
    {
        if (!await ExistsAsync()) throw new SettingsException("The manager does not start with the computer, so there is nothing to undo.");
        await RemoveAsync();
    }

    private async Task RemoveAsync()
    {
        // Unlike sc, this waits until it has stopped.
        await system.RunAsync("powershell.exe", "-NoProfile", "-Command", $"Stop-Service -Name {Name} -ErrorAction SilentlyContinue");
        foreach (var folder in Folders) await system.RunAsync("icacls.exe", folder, "/remove", Account, "/Q"); // While the account has a name.
        await system.RunAsync("sc.exe", "delete", Name);
    }

    private async Task<bool> ExistsAsync() => await system.RunAsync("sc.exe", "query", Name) == 0;

    private static bool IsIn(string folder, string parent) =>
        (Path.TrimEndingDirectorySeparator(folder) + '\\').StartsWith(Path.TrimEndingDirectorySeparator(parent) + '\\', StringComparison.OrdinalIgnoreCase);
}
