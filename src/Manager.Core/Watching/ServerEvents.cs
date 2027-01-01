using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Core.Watching;

/// <summary>Something that people want to hear about.</summary>
public abstract record ServerEvent;

public sealed record ServerUp : ServerEvent;

/// <param name="By">Who or what did it, or null if that is not known.</param>
public sealed record ServerStopped(string? By) : ServerEvent;

/// <inheritdoc cref="ServerStopped"/>
public sealed record ServerRestarting(string? By) : ServerEvent;

public sealed record ServerCrashed : ServerEvent;
public sealed record RaidStarted(GameRaid Raid) : ServerEvent;
public sealed record RaidEnded(GameRaid Raid, TimeSpan Length) : ServerEvent;

/// <param name="From">Null for a mod that was not there before.</param>
/// <param name="To">Null for a mod that is gone.</param>
public sealed record ModNews(int ModId, string Name, string? From, string? To, InstalledMod Mod);

public sealed record ModsChanged(IReadOnlyList<ModNews> Mods) : ServerEvent;

/// <summary>How everything is at one moment.</summary>
/// <param name="Raids">Null if not known.</param>
/// <param name="Mods">Null while they are being changed.</param>
/// <param name="By">Who or what stops or restarts SPT just now, or null.</param>
public sealed record Snapshot(
    DateTimeOffset At, ServerState State, IReadOnlyList<GameRaid>? Raids, IReadOnlyList<InstalledMod>? Mods, string? By);

/// <param name="By">Who asked for it, or null for the schedule.</param>
public sealed record RestartComing(int Minutes, string? By) : ServerEvent;

/// <summary>A restart waits for a raid to end, at most so long.</summary>
public sealed record RestartWaits(int Minutes) : ServerEvent;

public sealed record RestartCanceled(string By) : ServerEvent;
public sealed record RestartFailed(string Reason) : ServerEvent;

/// <param name="Mods">The mods with a newer version that nobody was told of yet. To is that version.</param>
public sealed record UpdatesFound(IReadOnlyList<ModNews> Mods) : ServerEvent;
