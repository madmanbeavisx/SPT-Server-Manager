using Microsoft.Extensions.Hosting;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Servers;
using Range = SemanticVersioning.Range;
using Version = SemanticVersioning.Version;

namespace SaveOnClose;

// The Forge compares the GUID and version with those on its page, and wants only letters and digits in the names.
public sealed record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.madmanbeavis.sptservermanager";
    public string Name { get; init; } = "SPTServerManager";
    public string Author { get; init; } = "MadManBeavis";
    public List<string>? Contributors { get; init; }
    public Version Version { get; init; } = new(Built.Version);
    public Range SptVersion { get; init; } = new(">=5.0.0-0 <5.1.0");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = "https://github.com/madmanbeavisx/SPT-Server-Manager";
    public string License { get; init; } = "MIT";
}

/// <summary>
/// Saves every profile when SPT closes. SPT itself saves once a minute, and what happened since would be lost.
/// It runs before SPT cancels its own work, so it waits for a save that is under way instead of cutting it off.
/// </summary>
[Injectable(TypePriority = OnLoadOrder.PostLoad)]
public sealed class SaveOnCloseMod(SaveServer saves, IHostApplicationLifetime lifetime, ISptLogger<SaveOnCloseMod> logger) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStopping.Register(() => SaveAllAsync().GetAwaiter().GetResult());
        return Task.CompletedTask;
    }

    // One profile that cannot be saved must not keep the others from it.
    private async Task SaveAllAsync()
    {
        var saved = 0;
        foreach (var id in saves.GetProfiles().Keys.ToList())
        {
            try
            {
                await saves.SaveProfileAsync(id, CancellationToken.None);
                saved++;
            }
            catch (Exception e)
            {
                logger.Error($"Profile {id} could not be saved while closing: {e}");
            }
        }
        logger.Info($"Saved before closing: {saved} profiles.");
    }
}
