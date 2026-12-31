using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;

namespace ServerSettings.Probe;

/// <summary>Changes settings as a player would, and writes to the log what they are afterwards.</summary>
[BepInPlugin("com.madmanbeavis.serversettings.probe", "Probe", "1.0.0")]
[BepInDependency("com.mpstark.dynamicmaps")] // So that it is loaded after it.
public sealed class Probe : BasePlugin
{
    public override void Load()
    {
        var maps = ((BasePlugin)IL2CPPChainloader.Instance.Plugins["com.mpstark.dynamicmaps"].Instance).Config;
        var bosses = Find(maps, "Show Boss Markers");
        var corner = Find(maps, "Mini-map position");
        Log.LogInfo($"PROBE loaded with bosses={bosses.GetSerializedValue()} corner={corner.GetSerializedValue()}");
        var limited = Config.Bind("Probe", "Limited", 1, new ConfigDescription("", new AcceptableValueRange<int>(0, 3)));

        IL2CPPChainloader.Instance.Finished += () => Task.Run(async () =>
        {
            await Task.Delay(1000);
            Log.LogInfo($"PROBE limited={limited.Value}");
            bosses.SetSerializedValue("true");
            corner.SetSerializedValue("BottomLeft");
            limited.Value = 1;
            limited.Value = 2;
            Log.LogInfo($"PROBE changed bosses={bosses.GetSerializedValue()} corner={corner.GetSerializedValue()} limited={limited.Value}");

            await Task.Delay(4000);
            var late = Config.Bind("Probe", "Late", 5);
            Log.LogInfo($"PROBE late={late.Value}");
            late.Value = 6;
            Log.LogInfo($"PROBE late changed={late.Value}");
        });
    }

    private static ConfigEntryBase Find(ConfigFile config, string key) => config.First(e => e.Key.Key == key).Value;
}
