namespace Manager.Core.NarcoNet;

/// <summary>A group of players in NarcoNet's settings.</summary>
/// <param name="FikaAdmins">Whether everyone in Fika's list of admins belongs to it.</param>
/// <param name="Members">IDs of SPT profiles.</param>
/// <param name="Only">Files and folders that nobody else gets.</param>
public sealed record SyncGroup(string Name, bool FikaAdmins, IReadOnlyList<string> Members, IReadOnlyList<string> Only);

/// <summary>What happens with a whole file in BepInEx/config.</summary>
public enum FileRule
{
    /// <summary>It stays the player's own.</summary>
    Own,

    /// <summary>Players get it once, and again with a higher round.</summary>
    Once,

    /// <summary>It is made the same at every start of the game.</summary>
    Always,
}

public sealed record AddGroup(string Name, bool FikaAdmins, IReadOnlyList<string> Members) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods) => config.AddGroup(Name, FikaAdmins, Members);
}

public sealed record ChangeGroup(string Name, bool FikaAdmins, IReadOnlyList<string> Members) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods) => config.ChangeGroup(Name, FikaAdmins, Members);
}

public sealed record RemoveGroup(string Name) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods) => config.RemoveGroup(Name);
}

/// <param name="Round">Only counts for <see cref="FileRule.Once"/>.</param>
public readonly record struct FileSending(FileRule Rule, int Round = 0)
{
    /// <summary>With a round only where it counts, and from 1 on.</summary>
    internal FileSending Clean => Rule == FileRule.Once ? this with { Round = Math.Max(Round, 1) } : new(Rule);
}

/// <summary>Who gets a settings file as a whole. The rules for one file depend on each other, so they are set together.</summary>
/// <param name="Path">From the game's folder on, such as BepInEx/config/some.cfg.</param>
/// <param name="Groups">The groups with another rule than everyone.</param>
public sealed record SetFileRules(string Path, FileSending Everyone, IReadOnlyDictionary<string, FileSending> Groups) : SyncChange
{
    internal override void Apply(SyncConfig config, IReadOnlyList<SyncMod> mods) => config.SetFileRules(Path, Everyone, Groups);
}
