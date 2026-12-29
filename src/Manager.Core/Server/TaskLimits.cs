namespace Manager.Core.Server;

internal static class TaskLimits
{
    /// <summary>False when the limit passed first. A task that ended with an error counts as ended.</summary>
    public static async Task<bool> EndsWithinAsync(this Task task, TimeSpan limit, TimeProvider time)
    {
        try
        {
            await task.WaitAsync(limit, time);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception)
        {
            return true; // Its own reader reports the error.
        }
    }
}
