using Manager.Core;
using Manager.Core.Chat;
using Manager.Core.Server;

namespace Manager.Web.Chat;

/// <param name="Muted">What is not announced.</param>
/// <param name="Address">How players reach this panel, for the link to the player pack. Null for no link.</param>
internal sealed record BotSettings(
    ulong? Server, ulong? StatusChannel, ulong? NewsChannel, IReadOnlyList<ulong> PlayerRoles, IReadOnlyList<ulong> ControlRoles,
    IReadOnlyList<NewsKind> Muted, string? Address)
{
    public static readonly BotSettings None = new(null, null, null, [], [], [], null);

    /// <summary>The profiles of players who are not on the leaderboard. Files from before 1.10.0 do not have it.</summary>
    public IReadOnlyList<string> Hidden { get; init; } = [];
}

/// <param name="Told">The newest version of each mod that was announced.</param>
internal sealed record BotState(ulong? Channel, ulong? Message, IReadOnlyDictionary<int, string> Told)
{
    public static readonly BotState None = new(null, null, new Dictionary<int, string>());
}

/// <summary>Keeps what the bot needs in the data folder (Repository). The token has a file of its own.</summary>
internal sealed class BotStore
{
    private readonly JsonFile<BotSettings> _settings;
    private readonly JsonFile<BotState> _state;
    private readonly string _token;
    private volatile BotSettings _current = BotSettings.None;
    private volatile BotState _now = BotState.None;

    public BotStore(ManagerPaths paths, ILogger<BotStore> log)
    {
        _settings = new JsonFile<BotSettings>(Path.Combine(paths.DataDir, "discord.json"), "The settings of the Discord bot", BotSettings.None);
        _state = new JsonFile<BotState>(Path.Combine(paths.DataDir, "discord-state.json"), "What the Discord bot remembers", BotState.None);
        _token = Path.Combine(paths.DataDir, "discord-token");
        try
        {
            _current = _settings.Load();
            _now = _state.Load();
        }
        catch (InvalidDataException e)
        {
            log.LogError(e, "The Discord bot starts without its settings."); // The panel works without the bot.
        }
    }

    public BotSettings Settings => _current;
    public BotState State => _now;

    public string? Token
    {
        get
        {
            try
            {
                return File.ReadAllText(_token).Trim() is { Length: > 0 } token ? token : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public void Save(BotSettings settings)
    {
        _settings.Save(settings);
        _current = settings;
    }

    public void Save(BotState state)
    {
        _state.Save(state);
        _now = state;
    }

    /// <summary>Only the panel's own user can read the file, where the system knows that.</summary>
    public void SaveToken(string? token)
    {
        if (token is null)
        {
            File.Delete(_token);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_token)!);
        ConfigFiles.Replace(_token, System.Text.Encoding.UTF8.GetBytes(token), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
