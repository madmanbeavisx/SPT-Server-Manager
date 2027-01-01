using Manager.Core.Chat;
using Manager.Core.Mods;
using Manager.Core.Watching;
using Manager.Web.News;

namespace Manager.Web.Chat;

/// <summary>Looks for mod updates once a day, and tells each version once.</summary>
internal sealed class UpdateWatch(IInstalledList list, IModStore mods, BotStore store, NewsHub hub, TimeProvider time)
{
    private static readonly TimeSpan Every = TimeSpan.FromDays(1);
    private DateTimeOffset _next;

    /// <summary>Call it every minute or so.</summary>
    public async Task LookAsync(CancellationToken ct)
    {
        if (store.Settings is not { NewsChannel: not null } settings || settings.Muted.Contains(NewsKind.Updates) || store.Token is null) return;
        if (time.GetUtcNow() < _next) return;
        var found = await list.GetAsync();
        if (found.UpdatesChecked is null) return; // Not known yet.
        _next = time.GetUtcNow() + Every;

        var told = store.State.Told;
        var installed = mods.Load().ToDictionary(mod => mod.ModId);
        var news = found.Mods.Where(row => row.Update is not null && told.GetValueOrDefault(row.Ids[0]) != row.Update && installed.ContainsKey(row.Ids[0]))
            .Select(row => new ModNews(row.Ids[0], row.Name, row.Version, row.Update, installed[row.Ids[0]])).ToList();
        if (news.Count == 0) return;
        var now = told.Where(old => installed.ContainsKey(old.Key)).ToDictionary();
        foreach (var mod in news) now[mod.ModId] = mod.To!;
        store.Save(store.State with { Told = now });
        hub.Publish(new UpdatesFound(news));
    }
}
