using BepInEx;
using BepInEx.Unity.IL2CPP;
using ServerSettings.Shared;

namespace ServerSettings;

/// <summary>Keeps the settings that must be the same for everyone while the game runs. See also the patcher.</summary>
// The Forge only takes a client plugin that has the GUID of the page it is on.
[BepInPlugin("com.madmanbeavis.sptservermanager", "Server Settings", Built.Version)]
public sealed class SettingsPlugin : BasePlugin
{
    public override void Load() => IL2CPPChainloader.Instance.Finished += Begin; // When all mods are there.

    private void Begin()
    {
        try
        {
            var file = Path.Combine(Paths.PluginPath, "ServerSettings", Rules.FileName);
            if (!File.Exists(file) || Rules.Read(File.ReadAllText(file)) is not { } rules) return;
            var always = rules.Settings.Where(rule => rule.Always).ToLookup(rule => rule.File, StringComparer.OrdinalIgnoreCase);
            foreach (var mod in IL2CPPChainloader.Instance.Plugins.Values)
            {
                if (mod.Instance is not BasePlugin plugin) continue;
                var name = Path.GetRelativePath(Paths.ConfigPath, plugin.Config.ConfigFilePath).Replace('\\', '/');
                if (always.Contains(name)) new SettingGuard(mod.Metadata.Name, plugin.Config, [.. always[name]], Log).Begin();
            }
        }
        catch (Exception e)
        {
            Log.LogWarning($"The server's settings are not watched: {e.Message}");
        }
    }
}
