using System.Text.Json;

namespace Manager.Core.Updates;

/// <param name="Run">Counts the updates, so that the manager knows which one this is about.</param>
/// <param name="Error">What went wrong with the last one, or null.</param>
/// <param name="At">When the updater wrote this. It does so all the time while it runs.</param>
public sealed record UpdaterState(int Run, bool Working, string? Step, string? Error, DateTimeOffset At);

/// <summary>
/// The folder through which the manager and the updater talk. The manager can only ask for an update, not say which
/// or of what, because it is reachable from the network and the updater controls Docker.
/// </summary>
public sealed class UpdaterMailbox(string? folder, TimeProvider time)
{
    private static readonly TimeSpan LongestSilence = TimeSpan.FromSeconds(30);

    // Only the manager's user can write in this one, and only the updater in the one above. entrypoint.sh sees to that.
    private string RequestFile => Path.Combine(folder!, "in", "request");
    private string StateFile => Path.Combine(folder!, "state.json");

    /// <summary>What the updater said last, or null if there is none.</summary>
    public UpdaterState? Last()
    {
        try
        {
            return folder is null || !File.Exists(StateFile) ? null : JsonSerializer.Deserialize<UpdaterState>(File.ReadAllBytes(StateFile));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>What the updater says, or null if none is running.</summary>
    public UpdaterState? Read() => Last() is { } state && (time.GetUtcNow() - state.At).Duration() < LongestSilence ? state : null;

    public void Ask() => File.WriteAllBytes(RequestFile, []);

    public void TakeBack() => File.Delete(RequestFile);

    /// <summary>For the updater: whether an update is asked for. Asks only once.</summary>
    public bool Take()
    {
        if (!File.Exists(RequestFile)) return false;
        File.Delete(RequestFile); // Never opened. A link is deleted itself.
        return true;
    }

    /// <summary>For the updater. Replaces the file in one step, as the manager may be reading it.</summary>
    public void Write(UpdaterState state)
    {
        var next = StateFile + ".new";
        File.WriteAllBytes(next, JsonSerializer.SerializeToUtf8Bytes(state with { At = time.GetUtcNow() }));
        File.Move(next, StateFile, overwrite: true);
    }
}
