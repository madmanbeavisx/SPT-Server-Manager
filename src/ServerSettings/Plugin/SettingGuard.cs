using BepInEx.Configuration;
using BepInEx.Logging;
using ServerSettings.Shared;

namespace ServerSettings;

/// <summary>
/// Puts settings of one mod back when they are changed (Observer). It works for settings that a mod adds later too,
/// because BepInEx tells of every change in the mod's settings.
/// </summary>
internal sealed class SettingGuard(string mod, ConfigFile config, IReadOnlyList<SettingRule> rules, ManualLogSource log)
{
    /// <summary>What a setting has to be, as its mod writes it: "1.0" for "1", or the most that it allows.</summary>
    private sealed class Kept(string value)
    {
        private volatile string _value = value;
        private volatile bool _isBusy;

        public string Value { get => _value; set => _value = value; }
        public bool IsBusy { get => _isBusy; set => _isBusy = value; }
        public bool IsNoted { get; set; }
    }

    private readonly Dictionary<ConfigDefinition, SettingRule> _rules = Index(rules);
    private readonly Dictionary<ConfigDefinition, Kept> _kept = [];
    private readonly Lock _lock = new();

    public void Begin()
    {
        config.SettingChanged += (_, change) => Check(change.ChangedSetting, isChange: true);
        foreach (var definition in _rules.Keys)
            if (config.ContainsKey(definition)) Check(config[definition], isChange: false);
    }

    private void Check(ConfigEntryBase setting, bool isChange)
    {
        try
        {
            if (!_rules.TryGetValue(setting.Definition, out var rule)) return;
            Kept? kept;
            bool isFirst, isNew;
            lock (_lock)
            {
                isFirst = !_kept.TryGetValue(setting.Definition, out kept);
                if (isFirst) _kept[setting.Definition] = kept = new(rule.Value);
                // Putting it back is a change too, and the mod may answer with another one.
                if (kept!.IsBusy || !isFirst && setting.GetSerializedValue() == kept.Value) return;
                kept.IsBusy = true;
                isNew = isChange && !kept.IsNoted;
                kept.IsNoted |= isChange;
            }
            try
            {
                setting.SetSerializedValue(rule.Value); // Not in the lock: the mod may wait for another thread.
                if (isFirst) kept.Value = setting.GetSerializedValue();
            }
            finally
            {
                kept.IsBusy = false;
            }
            if (!isNew) return;
            log.LogInfo($"{mod}: \"{setting.Definition.Key}\" is set by the server.");
        }
        catch (Exception e)
        {
            log.LogWarning($"{mod}: \"{setting.Definition.Key}\" could not be put back: {e.Message}");
        }
    }

    private static Dictionary<ConfigDefinition, SettingRule> Index(IReadOnlyList<SettingRule> rules)
    {
        var index = new Dictionary<ConfigDefinition, SettingRule>();
        foreach (var rule in rules)
            try
            {
                index[new ConfigDefinition(rule.Section, rule.Key)] = rule;
            }
            catch (ArgumentException)
            {
                // No mod can have a setting with this name.
            }
        return index;
    }
}
