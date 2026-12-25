using System.Text.Json.Nodes;

namespace Manager.Core.Updates;

/// <summary>
/// Replaces the manager's container by one made from the newest image, in a container of its own. The old container
/// is only set aside until the new one works, and otherwise comes back. If this is interrupted, the next start of the
/// updater finishes it.
/// </summary>
/// <param name="ownId">The updater's own container.</param>
public sealed class PanelUpdater(IDockerEngine docker, UpdaterMailbox mailbox, string ownId, TimeProvider time)
{
    private const string Aside = "-before-update";
    private const string Project = "com.docker.compose.project";
    private const string Mailbox = "/updater";

    // Without these the profiles would be inside the container, and lost with it.
    private static readonly string[] NeededMounts = ["/data", "/opt/spt/user"];

    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private UpdaterState _state = new(0, false, null, null, default);

    private sealed record Panel(string Id, string Name, JsonObject Data)
    {
        public bool Runs => Data["State"]?["Running"]?.GetValue<bool>() == true;
        public string Image => Data["Config"]!["Image"]!.GetValue<string>();
        public string ImageId => Data["Image"]!.GetValue<string>();
    }

    /// <summary>Waits for requests until it is cancelled. An update that has begun is finished first.</summary>
    public async Task RunAsync(Action<string> log, CancellationToken ct)
    {
        var last = mailbox.Last();
        Say(state => last ?? state);
        using var heartbeat = new Timer(_ => Say(state => state), null, TimeSpan.Zero, Heartbeat);
        mailbox.Take(); // An old request may be about a version that is long there.
        if (last?.Working == true) await GuardAsync(RecoverAsync, log);
        while (!ct.IsCancellationRequested)
        {
            if (mailbox.Take())
            {
                Say(state => state with { Run = state.Run + 1, Working = true, Step = "Downloading the new version", Error = null });
                log("An update was asked for.");
                await GuardAsync(UpdateAsync, log);
            }
            await Task.Delay(Pause, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task GuardAsync(Func<Task> work, Action<string> log)
    {
        string? error = null;
        try
        {
            await work();
        }
        catch (Exception e) when (e is UpdateFailedException or HttpRequestException or IOException)
        {
            error = e.Message;
        }
        catch (Exception e)
        {
            log(e.ToString());
            error = "The update failed. See the updater's log.";
        }
        log(error ?? "The update is done.");
        Say(state => state with { Working = false, Step = null, Error = error });
    }

    private void Say(Func<UpdaterState, UpdaterState> change)
    {
        lock (_lock)
        {
            _state = change(_state);
            try
            {
                mailbox.Write(_state);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The next heartbeat tries again.
            }
        }
    }

    private async Task UpdateAsync()
    {
        var panels = await PanelsAsync();
        if (panels.Any(panel => panel.Name.EndsWith(Aside, StringComparison.Ordinal))) await RecoverAsync();
        if (await PanelsAsync() is not [var panel]) throw new UpdateFailedException("The updater cannot tell which container is the manager's.");

        var (repository, tag) = Split(panel.Image);
        var mounts = (panel.Data["Mounts"] as JsonArray ?? []).Where(mount => IsKept(panel, mount!)).Select(Destination).ToList();
        if (NeededMounts.Except(mounts).FirstOrDefault() is { } missing)
            throw new UpdateFailedException($"{missing} is not kept outside the container, so an update would delete it. Look at volumes in compose.yaml.");

        await docker.PullAsync(repository, tag, default);
        var image = await docker.ImageAsync(panel.Image, default) ?? throw new UpdateFailedException("The new version is not there after the download.");
        if (image["Id"]!.GetValue<string>() == panel.ImageId) throw new UpdateFailedException("This is already the newest version for the tag in compose.yaml.");
        var oldImage = await docker.ImageAsync(panel.ImageId, default) ?? throw new UpdateFailedException("The image of the running version is gone, so there is no way back.");
        var (copy, networks) = ContainerCopy.Make(
            panel.Data, oldImage, await docker.PlatformIdAsync(panel.Image, default) ?? image["Id"]!.GetValue<string>());

        Say(state => state with { Step = "Restarting with the new version" });
        await docker.StopAsync(panel.Id, default);
        try
        {
            await docker.RenameAsync(panel.Id, panel.Name + Aside, default);
            await docker.CreateAsync(panel.Name, copy, default);
            foreach (var (name, endpoint) in networks) await docker.ConnectAsync(name, panel.Name, endpoint, default);
            await docker.StartAsync(panel.Name, default);
        }
        catch (Exception e) when (e is UpdateFailedException or HttpRequestException)
        {
            await GoBackAsync(panel);
            throw new UpdateFailedException("The new version could not be started, so the previous one is back. " + e.Message);
        }
        await SettleAsync(panel);
    }

    /// <summary>Finishes an update that was interrupted.</summary>
    private async Task RecoverAsync()
    {
        var panels = await PanelsAsync();
        if (panels.FirstOrDefault(panel => panel.Name.EndsWith(Aside, StringComparison.Ordinal)) is { } old)
            await SettleAsync(old with { Name = old.Name[..^Aside.Length] });
        else if (panels is [{ Runs: false } stopped])
        {
            await docker.StartAsync(stopped.Id, default);
            throw new UpdateFailedException("The update was interrupted before it changed anything. Try it again.");
        }
    }

    /// <summary>Deletes the old container if the new one works, and otherwise puts it back.</summary>
    private async Task SettleAsync(Panel old)
    {
        if (!await WorksAsync(old.Name))
        {
            await GoBackAsync(old);
            throw new UpdateFailedException("The new version did not start, so the previous one is back.");
        }
        await docker.RemoveAsync(old.Id, default);
        try
        {
            await docker.RemoveImageAsync(old.ImageId, default);
        }
        catch (UpdateFailedException)
        {
            // Something else uses it, for example this updater.
        }
    }

    private async Task<bool> WorksAsync(string name)
    {
        var start = time.GetTimestamp();
        while (time.GetElapsedTime(start) < StartLimit)
        {
            var state = (await docker.ContainerAsync(name, default))?["State"];
            if (state?["Running"]?.GetValue<bool>() != true || state["Restarting"]?.GetValue<bool>() == true) return false;
            switch (state["Health"]?["Status"]?.GetValue<string>())
            {
                case "healthy": return true;
                case "unhealthy": return false;
            }
            await Task.Delay(Pause, time);
        }
        return false;
    }

    private async Task GoBackAsync(Panel old)
    {
        if (await docker.ContainerAsync(old.Name, default) is { } there && there["Id"]!.GetValue<string>() != old.Id)
            await docker.RemoveAsync(there["Id"]!.GetValue<string>(), default);
        if ((await docker.ContainerAsync(old.Id, default))?["Name"]?.GetValue<string>().TrimStart('/') != old.Name)
            await docker.RenameAsync(old.Id, old.Name, default);
        await docker.StartAsync(old.Id, default);
        // Otherwise the next "docker compose up" would take the version that does not work.
        var (repository, tag) = Split(old.Image);
        await docker.TagAsync(old.ImageId, repository, tag, default);
    }

    /// <summary>The manager's container. Two of them in the middle of an update.</summary>
    private async Task<List<Panel>> PanelsAsync()
    {
        var own = await docker.ContainerAsync(ownId, default) ?? throw new UpdateFailedException("The updater cannot find its own container.");
        var project = own["Config"]!["Labels"]?[Project]?.GetValue<string>()
            ?? throw new UpdateFailedException("The updater has to be started by Docker Compose.");
        var repository = Split(own["Config"]!["Image"]!.GetValue<string>()).Repository;
        var panels = new List<Panel>();
        foreach (var id in await docker.ListAsync($"{Project}={project}", default))
        {
            if (id == own["Id"]!.GetValue<string>() || await docker.ContainerAsync(id, default) is not { } data) continue;
            var panel = new Panel(id, data["Name"]!.GetValue<string>().TrimStart('/'), data);
            if (panel.Image.StartsWith(repository + ":", StringComparison.Ordinal)
                && (data["Mounts"] as JsonArray ?? []).Any(mount => Destination(mount) == Mailbox)) panels.Add(panel);
        }
        return panels;
    }

    private static string? Destination(JsonNode? mount) => mount?["Destination"]?.GetValue<string>();

    // A volume without a name of its own belongs to the container, and the new one would not get it.
    private static bool IsKept(Panel panel, JsonNode mount)
    {
        var host = panel.Data["HostConfig"]!;
        var to = Destination(mount);
        return (host["Binds"] as JsonArray ?? []).Any(bind => bind!.GetValue<string>().Split(':').Contains(to))
            || (host["Mounts"] as JsonArray ?? []).Any(m => m!["Target"]?.GetValue<string>() == to && m["Source"]?.GetValue<string>() is { Length: > 0 });
    }

    private static (string Repository, string Tag) Split(string image)
    {
        if (image.Contains('@')) throw new UpdateFailedException("compose.yaml names one exact image, so there is nothing newer to get.");
        var end = image.LastIndexOf(':');
        var (repository, tag) = end > image.LastIndexOf('/') ? (image[..end], image[(end + 1)..]) : (image, "latest");
        // As Docker does it: a name without a host is not from a registry of ours, so it was built here.
        var host = repository.Split('/')[0];
        if (!repository.Contains('/') || host.IndexOfAny(['.', ':']) < 0)
            throw new UpdateFailedException("This image was built on this computer. Build the new version to update it.");
        return (repository, tag);
    }
}
