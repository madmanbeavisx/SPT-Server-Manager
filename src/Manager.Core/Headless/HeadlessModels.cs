namespace Manager.Core.Headless;

/// <summary>A headless client cannot be made, changed or started like this. The message is shown to the user.</summary>
public sealed class HeadlessRefusedException(string message) : Exception(message);

/// <summary>Where a headless client runs.</summary>
public enum HeadlessPlaceKind { Windows, Docker }

/// <summary>What the user chooses for a headless client.</summary>
/// <param name="Port">The UDP port that players reach the raid on.</param>
/// <param name="Address">What players reach this computer by.</param>
/// <param name="UpdateRate">Updates per second in a raid.</param>
/// <param name="CleanMinutes">How often it frees memory outside of raids.</param>
public sealed record HeadlessSettings(
    string Name, HeadlessPlaceKind Place, int Port, string Address, bool StartWithSpt,
    int UpdateRate = HeadlessRules.UsualRate, bool BotSleeping = false, int CleanMinutes = HeadlessRules.UsualCleaning);

/// <param name="ProfileId">Its profile in Fika, or null until it has one.</param>
public sealed record HeadlessClient(Guid Id, string? ProfileId, HeadlessSettings Settings);

/// <param name="Folder">Where the shared game copy and the clients are, or null until that is chosen.</param>
/// <param name="GameFolder">The user's own game that the copy is made from. It is only read.</param>
/// <param name="SkipMods">Client mods that headless clients do not get.</param>
public sealed record HeadlessList(
    string? Folder, string? GameFolder, IReadOnlyList<int> SkipMods, IReadOnlyList<HeadlessClient> Clients)
{
    public static readonly HeadlessList Empty = new(null, null, [], []);
}

/// <summary>What the settings of a headless client may be.</summary>
public static class HeadlessRules
{
    public const int FirstPort = 25566; // 25565 is what a player who hosts has.
    public const int UsualRate = 60, UsualCleaning = 15;
    private const int LongestName = 40;

    /// <summary>Throws a <see cref="HeadlessRefusedException"/> that says what is wrong.</summary>
    /// <param name="others">The other clients, which have their own names and ports.</param>
    public static void Check(HeadlessSettings settings, IEnumerable<HeadlessClient> others)
    {
        var (name, port) = (settings.Name, settings.Port);
        if (string.IsNullOrWhiteSpace(name) || name.Length > LongestName || name.Any(char.IsControl))
            throw new HeadlessRefusedException($"The name needs 1 to {LongestName} characters.");
        if (port is < 1024 or > 65535) throw new HeadlessRefusedException("The port must be from 1024 to 65535.");
        if (Uri.CheckHostName(settings.Address) is UriHostNameType.Unknown or UriHostNameType.Basic)
            throw new HeadlessRefusedException("The address must be an IP address or a name such as play.example.org, without https:// and port.");
        if (settings.UpdateRate is < 30 or > 120) throw new HeadlessRefusedException("The update rate must be from 30 to 120.");
        if (settings.CleanMinutes is < 2 or > 30) throw new HeadlessRefusedException("The memory can be cleaned every 2 to 30 minutes.");
        foreach (var other in others.Select(client => client.Settings))
        {
            if (other.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                throw new HeadlessRefusedException($"There is a headless client with the name {other.Name} already.");
            if (other.Port == port) throw new HeadlessRefusedException($"{other.Name} has port {port} already.");
        }
    }

    /// <summary>The first port that no client has and that <paramref name="isFree"/> on this computer.</summary>
    public static int NextPort(IEnumerable<HeadlessClient> clients, Func<int, bool> isFree)
    {
        var taken = clients.Select(client => client.Settings.Port).ToHashSet();
        return Enumerable.Range(FirstPort, 1000).FirstOrDefault(port => !taken.Contains(port) && isFree(port), FirstPort);
    }
}
