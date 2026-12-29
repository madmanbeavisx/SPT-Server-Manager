using Manager.Core.Server;

namespace Manager.Web;

/// <param name="user">Who the manager runs as.</param>
/// <param name="temp">A folder for a file on its way.</param>
internal sealed class SystemdAutostart(OwnProgram program, string user, string temp, ISystemCommands system) : IAutostart
{
    private const string Name = "spt-server-manager.service";
    private const string UnitFile = "/etc/systemd/system/" + Name;

    public async Task OnAsync()
    {
        var file = Path.Combine(temp, Name);
        File.WriteAllText(file, Unit());
        try
        {
            await system.MustAsync("install", "-m", "0644", file, UnitFile);
            await system.MustAsync("systemctl", "daemon-reload");
            await system.MustAsync("systemctl", "enable", "--now", Name);
        }
        catch (SettingsException)
        {
            await OffAsync();
            throw;
        }
        finally
        {
            File.Delete(file);
        }
    }

    public async Task OffAsync()
    {
        await system.RunAsync("systemctl", "disable", "--now", Name); // Fails if it is not there, which is fine.
        await system.RunAsync("rm", "-f", UnitFile);
        await system.RunAsync("systemctl", "daemon-reload");
    }

    // KillMode: only the manager is asked to stop. It then stops SPT, which saves the profiles.
    private string Unit() => $"""
        [Unit]
        Description=SPT Server Manager
        Wants=network-online.target
        After=network-online.target

        [Service]
        Type=exec
        User={user}
        ExecStart=:{string.Join(' ', program.Args.Prepend(program.File).Select(Quote))}
        Restart=on-failure
        RestartSec=10
        KillMode=mixed
        TimeoutStopSec=90

        [Install]
        WantedBy=multi-user.target

        """.ReplaceLineEndings("\n");

    // The colon before it keeps $ as it is.
    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%") + "\"";
}
