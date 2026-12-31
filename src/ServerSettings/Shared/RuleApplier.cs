using System.Text;
using System.Text.Json;

namespace ServerSettings.Shared;

/// <summary>
/// Puts the server's values into the settings files, before the mods read them. A file that cannot be read or written
/// is left as it is, and the others are still done: nothing here may keep the game from starting.
/// </summary>
/// <param name="configFolder">BepInEx/config</param>
/// <param name="dataFolder">The folder with the rules.</param>
public sealed class RuleApplier(string configFolder, string dataFolder, Action<string> log)
{
    private const string ReceivedName = "ServerSettings.received.json";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Mark = [0xEF, 0xBB, 0xBF];

    /// <summary>A starting value that this player already got.</summary>
    private sealed record Received(string File, string Section, string Key, int Round, string? Server);

    private readonly string _receivedFile = Path.Combine(configFolder, ReceivedName);

    public void Apply()
    {
        try
        {
            var file = Path.Combine(dataFolder, Rules.FileName);
            if (!File.Exists(file)) return;
            if (Rules.Read(File.ReadAllText(file)) is not { } rules)
            {
                log("The server's settings cannot be read. Nothing was changed.");
                return;
            }
            foreach (var rule in rules.Files) Try(rule.To, () => Copy(rule));
            ApplySettings(rules.Settings.Where(IsAllowed).ToList(), rules.Server);
        }
        catch (Exception e)
        {
            log($"The server's settings could not be used: {e.Message}");
        }
    }

    private bool IsAllowed(SettingRule rule)
    {
        if (CfgText.IsName(rule.Section) && CfgText.IsName(rule.Key)) return true;
        log($"{rule.File}: \"{rule.Key}\" in \"{rule.Section}\" was left out, because BepInEx does not take such a name.");
        return false;
    }

    private void ApplySettings(IReadOnlyList<SettingRule> settings, string server)
    {
        // Without the list, players would lose their own values to starting values that they already had.
        List<Received> received = [];
        if (settings.Any(rule => !rule.Always) && !Try(ReceivedName, () => received = ReadReceived()))
            settings = settings.Where(rule => rule.Always).ToList();
        var isNew = false;
        foreach (var file in settings.GroupBy(rule => rule.File))
            Try(file.Key, () =>
            {
                var due = file.Where(rule => rule.Always || rule.Round > RoundOf(rule)).ToList();
                if (due.Count == 0) return;
                Change(Inside(configFolder, file.Key), due);
                foreach (var rule in due.Where(rule => !rule.Always))
                {
                    received.RemoveAll(got => IsOf(got, rule));
                    received.Add(new(rule.File, rule.Section, rule.Key, rule.Round, server));
                    isNew = true;
                }
            });
        if (isNew) Try(ReceivedName, () => Replace(_receivedFile, JsonSerializer.SerializeToUtf8Bytes(received)));

        int RoundOf(SettingRule rule) => received.Find(got => IsOf(got, rule))?.Round ?? 0;

        bool IsOf(Received got, SettingRule rule) =>
            got.Server == server && got.File == rule.File && got.Section == rule.Section && got.Key == rule.Key;
    }

    private static void Change(string file, IReadOnlyList<SettingRule> rules)
    {
        var before = File.Exists(file) ? File.ReadAllBytes(file) : [];
        var hasMark = before.AsSpan().StartsWith(Mark);
        var old = Utf8.GetString(hasMark ? before.AsSpan(Mark.Length) : before);
        var text = rules.Aggregate(old, (now, rule) => new CfgText(now).With(rule.Section, rule.Key, rule.Value));
        if (text != old) Replace(file, [.. hasMark ? Mark : [], .. Utf8.GetBytes(text)]);
    }

    private void Copy(FileRule rule)
    {
        var content = File.ReadAllBytes(Inside(dataFolder, rule.From));
        var target = Inside(configFolder, rule.To);
        if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(content)) Replace(target, content);
    }

    /// <summary>What the player got before. Fails if the list cannot be read or could not be written afterwards.</summary>
    private List<Received> ReadReceived()
    {
        if (!File.Exists(_receivedFile)) return [];
        using var file = new FileStream(_receivedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            return JsonSerializer.Deserialize<List<Received>>(file) is { } list && !list.Contains(null!) ? list : [];
        }
        catch (JsonException)
        {
            return []; // Damaged for good.
        }
    }

    /// <summary>The rules come from the server, so their paths must not lead out of the folder.</summary>
    private static string Inside(string folder, string path)
    {
        var parts = path.Split('/', '\\');
        if (path.Contains(':') || parts.Any(part => part.TrimEnd('.', ' ') == "")) throw new IOException("Its path is not allowed.");
        return Path.Combine([folder, .. parts]);
    }

    // Written beside it first, so that a file is never half there.
    private static void Replace(string file, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".server-settings.tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private bool Try(string name, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            log($"{name} was left as it is: {e.Message}");
            return false;
        }
    }
}
