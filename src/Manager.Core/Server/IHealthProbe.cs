namespace Manager.Core.Server;

/// <summary>Asks SPT whether it is ready.</summary>
public interface IHealthProbe
{
    Task<bool> IsHealthyAsync(CancellationToken ct);
}
