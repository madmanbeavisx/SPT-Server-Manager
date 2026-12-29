using System.Diagnostics;
using System.Runtime.CompilerServices;
using SPTarkov.Server.Core.Models.Spt.Mod;
using Range = SemanticVersioning.Range;
using Version = SemanticVersioning.Version;

namespace CrashMod;

/// <summary>
/// A bad mod for the smoke test. It makes a folder that the manager cannot change, leaves a process behind, and
/// ends SPT as soon as SPT looks at it. Built with OLD, it only says that it is for an older SPT. Built with LATE, it
/// changes the profiles when the file "now" appears next to it, and SPT does not know that they need saving.
/// </summary>
public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "smoke.crash";
    public string Name { get; init; } = "Smoke crash";
    public string Author { get; init; } = "smoke";
    public List<string>? Contributors { get; init; }
    public Version Version { get; init; } = new("1.0.0");
    public Range SptVersion { get; init; } = new(
#if OLD
        "~4.1.0"
#else
        "~5.0.0"
#endif
    );
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string? License { get; init; } = "MIT"; // SPT skips a mod without one.
}

#if LATE
[SPTarkov.DI.Annotations.Injectable]
public class LateChange(SPTarkov.Server.Core.Servers.SaveServer saves) : SPTarkov.Server.Core.DI.IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            while (!File.Exists("user/mods/smoke-late/now")) await Task.Delay(50);
            foreach (var profile in saves.GetProfiles().Values) profile.ProfileInfo!.Edition = "changed late";
            Console.WriteLine("The smoke test's mod changed the profiles.");
        });
        return Task.CompletedTask;
    }
}
#endif

#if !OLD && !LATE
internal static class Crash
{
#pragma warning disable CA2255 // Meant for applications, but it runs before anything else in this file does.
    [ModuleInitializer]
    internal static void Run()
    {
        var folder = Directory.CreateDirectory("user/mods/smoke-crash/locked");
        File.WriteAllText(Path.Combine(folder.FullName, "file.txt"), "only SPT's user may delete this");
        folder.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Process.Start("setsid", ["sleep", "98765"]);
        Console.WriteLine("The smoke test's mod ends SPT now.");
        Environment.Exit(3);
    }
#pragma warning restore CA2255
}
#endif
