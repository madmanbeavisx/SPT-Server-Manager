namespace Manager.Web;

/// <summary>Starting a service only says that it was started, so this waits until the page answers (Decorator).</summary>
/// <param name="answers">Whether the page answers.</param>
/// <param name="troubleFile">Where the service writes why it cannot run.</param>
internal sealed class CheckedAutostart(IAutostart inner, Func<Task<bool>> answers, string troubleFile, TimeSpan? limit = null) : IAutostart
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);

    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(60);

    public async Task OnAsync()
    {
        File.Delete(troubleFile); // From an earlier try.
        await inner.OnAsync();
        var end = DateTime.UtcNow + _limit;
        while (!await answers())
        {
            var trouble = Trouble();
            if (trouble is null && DateTime.UtcNow < end)
            {
                await Task.Delay(Pause);
                continue;
            }
            await inner.OffAsync();
            throw new SettingsException("The manager did not start without a window, so this was undone. "
                + (trouble ?? (OperatingSystem.IsWindows() ? "It gave no reason." : "\"journalctl -u spt-server-manager\" says why.")));
        }
    }

    public Task OffAsync() => inner.OffAsync();

    private string? Trouble()
    {
        try
        {
            return File.ReadAllText(troubleFile) is { Length: > 0 } text ? text : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // Not there, or being written.
        }
    }

    /// <summary>Any answer will do: while a new SPT proves itself, the page says that it is not ready.</summary>
    public static Func<Task<bool>> Answers(int port)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        return async () =>
        {
            try
            {
                using var _ = await client.GetAsync($"http://127.0.0.1:{port}/healthz");
                return true;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return false;
            }
        };
    }
}
