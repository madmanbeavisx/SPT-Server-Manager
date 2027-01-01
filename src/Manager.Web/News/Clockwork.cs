using Manager.Web.Chat;
using Manager.Web.Restarts;

namespace Manager.Web.News;

/// <summary>Does what has to be done again and again while the manager runs. Trouble with one thing does not stop the others.</summary>
internal sealed class Clockwork(
    GameWatch watch, RestartService restarts, BotService bot, PingService pings, UpdateWatch updates, TimeProvider time, ILogger<Clockwork> log) : BackgroundService, IHostedLifecycleService
{
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        RepeatAsync(TimeSpan.FromSeconds(1), watch.LookAsync, ct),
        RepeatAsync(TimeSpan.FromSeconds(5), restarts.TickAsync, ct),
        RepeatAsync(TimeSpan.FromSeconds(2), bot.UpdateAsync, ct),
        RepeatAsync(TimeSpan.FromSeconds(2), bot.SendNewsAsync, ct),
        RepeatAsync(TimeSpan.FromSeconds(2), pings.TickAsync, ct),
        RepeatAsync(TimeSpan.FromMinutes(1), updates.LookAsync, ct));

    /// <summary>Before SPT is stopped, which may take longer than there is time for afterwards.</summary>
    public Task StoppingAsync(CancellationToken ct) => bot.CloseAsync();

    public Task StartingAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken ct) => Task.CompletedTask;

    private async Task RepeatAsync(TimeSpan every, Func<CancellationToken, Task> step, CancellationToken ct)
    {
        await Task.Yield();
        string? last = null;
        while (!ct.IsCancellationRequested)
            try
            {
                await step(ct);
                last = null;
                await Task.Delay(every, time, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                if (last != e.Message) log.LogError(e, "A regular task failed."); // Once, and not every second.
                last = e.Message;
                await Task.Delay(every, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
    }
}
