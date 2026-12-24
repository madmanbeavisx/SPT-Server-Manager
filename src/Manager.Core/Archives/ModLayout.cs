namespace Manager.Core.Archives;

/// <summary>
/// Which archive entries get installed, and where: entry name to path.
/// Server paths are relative to user/mods/. Client paths start with BepInEx/.
/// </summary>
public record ModLayout(IReadOnlyDictionary<string, string> Server, IReadOnlyDictionary<string, string> Client);
