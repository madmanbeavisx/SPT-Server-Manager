using Manager.Core.Forge;
using Manager.Core.GitHub;

namespace Manager.Core.Mods;

public enum ChangeKind { Install, Update, Remove }

/// <summary>An archive that was uploaded or came from GitHub, and the folders and files it adds.</summary>
public record UploadedArchive(string File, IReadOnlyList<string> Adds);

/// <summary>
/// One mod's part of a plan. Version is null for a removal. DependsOn holds the mods it needs directly. Upload is null
/// for what comes from the Forge. Source is set for what comes from GitHub. NeededBy names the mods that it is only there
/// for, and is null for what was asked for.
/// </summary>
public record ModChange(
    ChangeKind Kind, int ModId, string Guid, string Name, ForgeVersion? Version, IReadOnlyList<int> DependsOn,
    UploadedArchive? Upload = null, GitHubSource? Source = null, IReadOnlyList<string>? NeededBy = null);

public record ModName(int ModId, string Name);

/// <summary>What will happen, in this order, for the user to confirm.</summary>
public record ChangePlan(Guid Id, IReadOnlyList<ModChange> Changes, IReadOnlyList<string> Warnings)
{
    /// <summary>The installed mod whose needs are put right, if that is what was asked for.</summary>
    public ModName? Repairs { get; init; }

    /// <summary>Whether it only works together with what is in the queue.</summary>
    public bool QueueOnly { get; init; }

    /// <summary>The entries of the queue that it carries out, or null if it does not come from the queue.</summary>
    public IReadOnlyList<Guid>? Entries { get; init; }
}

/// <summary>A change that was not made, or was undone. The message is shown to the user.</summary>
public class ChangeFailedException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Whether the mods were changed nevertheless, and only something after that went wrong.</summary>
    public bool ModsChanged { get; init; }
}
