using Manager.Core.Install;

namespace Manager.Web;

/// <param name="Way">"new" for a new SPT server, "existing" for one in <paramref name="Folder"/>.</param>
/// <param name="TakeFika">Whether the manager may manage the Fika that is there.</param>
internal sealed record SetupChoice(string? Password, string? Address, string? Way, string? Folder = null, bool TakeFika = false);

/// <param name="State">"waiting", "working" or "done".</param>
/// <param name="Error">What went wrong the last time.</param>
internal sealed record SetupProgress(string State, string? Step = null, long Done = 0, long Total = 0, string? Error = null);

/// <summary>Does what was chosen on the setup page, and saves the settings at the end.</summary>
internal sealed class SetupRun(
    StandaloneHome home, int port, NewSpt newSpt, ExistingSpt existing, IHostApplicationLifetime lifetime, ILogger<SetupRun> log)
{
    public const int LeastPassword = 8;

    private readonly Lock _lock = new();
    private SetupProgress _progress = new("waiting");
    private Task _task = Task.CompletedTask;

    public SetupProgress Progress { get { lock (_lock) return _progress; } }

    /// <summary>Returns when a run that was begun has ended.</summary>
    public Task Ended { get { lock (_lock) return _task; } }

    public void Start(SetupChoice choice)
    {
        if (choice.Password is not { Length: >= LeastPassword } password) throw Wrong($"The password needs at least {LeastPassword} characters.");
        var address = choice.Address?.Trim() ?? "";
        if (Uri.CheckHostName(address) is not (UriHostNameType.IPv4 or UriHostNameType.Dns))
            throw Wrong("Enter the address that players use, such as 192.168.1.20 or a name, without http:// and without a port.");
        var report = choice.Way switch
        {
            "new" => null,
            "existing" => existing.Look(choice.Folder ?? ""),
            _ => throw Wrong("Choose a new SPT server or a folder that you have."),
        };
        if (report?.Refusal is { } refusal) throw Wrong(refusal);
        if (report?.FikaFolder is not null && !choice.TakeFika)
            throw Wrong("The panel needs to manage Fika. Agree to that, or keep running this server without the panel.");

        lock (_lock)
        {
            if (_progress.State != "waiting") throw RefusedException.Conflict("The setup is running already.");
            _progress = new SetupProgress("working", "Getting ready");
            _task = Task.Run(() => RunAsync(password, address, report));
        }
    }

    private async Task RunAsync(string password, string address, SptFolderReport? report)
    {
        try
        {
            if (report is null)
                await newSpt.SetUpAsync(step => Show(new SetupProgress("working", step.Step, step.Done, step.Total)), lifetime.ApplicationStopping);
            else
                existing.TakeOver(report);
            new SettingsFile(home.Data).Save(new StandaloneSettings(
                PasswordHash.Create(password), address, port, report?.SptDir ?? newSpt.Folder, OwnsSpt: report is null));
            Show(new SetupProgress("done"));
            lifetime.StopApplication(); // The manager's page comes next, at the same address.
        }
        catch (OperationCanceledException)
        {
            Show(new SetupProgress("waiting"));
        }
        catch (Exception e)
        {
            var known = e is InstallFailedException or IOException or UnauthorizedAccessException or InvalidDataException;
            if (!known) log.LogError(e, "The setup failed.");
            Show(new SetupProgress("waiting", Error: known ? e.Message : "Something went wrong. See the program's window."));
        }
    }

    private void Show(SetupProgress progress)
    {
        lock (_lock) _progress = progress;
    }

    private static RefusedException Wrong(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}
