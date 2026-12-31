using BepInEx;
using BepInEx.Preloader.Core.Patching;
using ServerSettings.Shared;

namespace ServerSettings;

/// <summary>Works before the plugins load, so that every mod starts with the server's values.</summary>
[PatcherPluginInfo("com.madmanbeavis.sptservermanager.patcher", "Server Settings Patcher", Built.Version)]
public sealed class SettingsPatcher : BasePatcher
{
    public override void Initialize() =>
        new RuleApplier(Paths.ConfigPath, Path.Combine(Paths.PluginPath, "ServerSettings"), Log.LogWarning).Apply();
}
