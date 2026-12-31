using Manager.Core.Forge;
using Manager.Core.GitHub;

namespace Manager.Core.Mods;

public enum ChangeKind { Install, Update, Remove }

/// <summary>An archive that was uploaded or came from GitHub, and the folders and files it adds.</summary>
public record UploadedArchive(string File, IReadOnlyList<string> Adds);

/// <summary>
/// One mod's part of a plan. Version is null for a removal. DependsOn holds the mods it needs directly. Upload is null
/// for what comes from the Forge. Source is set for what comes from GitHub.
/// </summary>
public record ModChange(
    ChangeKind Kind, int ModId, string Guid, string Name, ForgeVersion? Version, IReadOnlyList<int> DependsOn,
    UploadedArchive? Upload = null, GitHubSource? Source = null);

/// <summary>What will happen, in this order, for the user to confirm.</summary>
public record ChangePlan(Guid Id, IReadOnlyList<ModChange> Changes, IReadOnlyList<string> Warnings);

/// <summary>A change that was not made, or was undone. The message is shown to the user.</summary>
public class ChangeFailedException(string message, Exception? inner = null) : Exception(message, inner);
