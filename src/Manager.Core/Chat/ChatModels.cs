namespace Manager.Core.Chat;

public enum ChatColor { Green, Yellow, Red, Blue }

public sealed record ChatField(string Name, string Text);

/// <summary>A message with a coloured edge. Its texts may have Discord's own formatting, so foreign ones must go through <see cref="ChatText"/>.</summary>
public sealed record ChatMessage(string Title, string? Text, ChatColor Color, IReadOnlyList<ChatField>? Fields = null)
{
    public IReadOnlyList<ChatField> Fields { get; init; } = Fields ?? [];
}

/// <summary>What is announced. The user can turn each off.</summary>
public enum NewsKind { Server, Raids, Mods, Updates, Restarts }
