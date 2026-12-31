namespace Manager.Core.Packs;

/// <summary>Knows which client files only some players may have. Anybody with the link can open the player pack.</summary>
public interface IGroupOnlyFiles
{
    /// <summary>Whether a path is one of them. Throws an <see cref="InvalidDataException"/> if that cannot be told now.</summary>
    Func<string, bool> Read();
}
