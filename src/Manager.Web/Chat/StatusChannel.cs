using Manager.Core.Chat;
using Manager.Core.Server;

namespace Manager.Web.Chat;

/// <summary>Keeps the status channel's name and its one message up to date.</summary>
internal sealed class StatusChannel(IChatPlatform platform, BotStore store, TimeProvider time)
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(55);
    private static readonly TimeSpan Settles = TimeSpan.FromMinutes(1);

    private readonly ChannelName _name = new();
    private (ulong Channel, string Name, DateTimeOffset At)? _renamed;
    private (ulong Message, string Text, DateTimeOffset At)? _shown;

    /// <summary>Throws a <see cref="ChatException"/> after it has done what it could.</summary>
    /// <param name="closing">Whether the manager closes, and SPT with it.</param>
    public async Task UpdateAsync(ChatChannel channel, ServerFacts facts, bool closing, CancellationToken ct)
    {
        if (closing) facts = facts with { State = ServerState.Stopped, Restart = null };
        ChatException? trouble = null;
        foreach (var part in new Func<Task>[] { () => ShowAsync(channel.Id, facts, ct), () => RenameAsync(channel, facts.State == ServerState.Running, closing, ct) })
            try
            {
                await part();
            }
            catch (ChatException e)
            {
                trouble ??= e; // One does not stop the other.
            }
        if (trouble is not null) throw trouble;
    }

    private async Task RenameAsync(ChatChannel channel, bool isUp, bool closing, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        // Discord tells the new name a moment later.
        var current = _renamed is { } last && last.Channel == channel.Id && now - last.At < Settles ? last.Name : channel.Name;
        if (_name.Next(current, isUp, now, closing) is not { } wanted) return;
        try
        {
            await platform.RenameAsync(channel.Id, wanted, ct);
            _name.Renamed(now);
            _renamed = (channel.Id, wanted, now);
        }
        catch (ChatException e)
        {
            _name.Refused(now);
            if (e.Trouble != ChatTrouble.TooOften) throw; // That one is usual, and it tries again.
        }
    }

    private async Task ShowAsync(ulong channel, ServerFacts facts, CancellationToken ct)
    {
        var now = facts.Now;
        var text = Key(StatusCard.Write(facts with { Now = default })); // Whether anything but the time is new.
        var state = store.State;
        if (state.Channel == channel && state.Message is { } id)
        {
            if (_shown is { } shown && shown.Message == id && shown.Text == text && now - shown.At < Refresh) return;
            try
            {
                await platform.EditAsync(channel, id, StatusCard.Write(facts), ct);
                _shown = (id, text, now);
                return;
            }
            catch (ChatException e) when (e.Trouble == ChatTrouble.Gone)
            {
                // Somebody has deleted it, so there is a new one.
            }
        }
        var posted = await platform.PostAsync(channel, StatusCard.Write(facts), ct);
        store.Save(store.State with { Channel = channel, Message = posted });
        _shown = (posted, text, now);
        await platform.PinAsync(channel, posted, ct);
    }

    private static string Key(ChatMessage message) =>
        string.Join('\n', [message.Title, message.Text, .. message.Fields.Select(field => field.Name + "\n" + field.Text)]);
}
