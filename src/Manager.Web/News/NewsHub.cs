using Manager.Core.Watching;

namespace Manager.Web.News;

/// <summary>Tells whoever wants to hear it what has happened (Observer). Listeners must return at once.</summary>
internal sealed class NewsHub(ILogger<NewsHub> log)
{
    public event Action<ServerEvent>? Heard;

    public void Publish(ServerEvent news)
    {
        foreach (var listener in Heard?.GetInvocationList() ?? [])
            try
            {
                ((Action<ServerEvent>)listener)(news);
            }
            catch (Exception e)
            {
                log.LogError(e, "News could not be passed on.");
            }
    }
}
