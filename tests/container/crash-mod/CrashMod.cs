using System.Diagnostics;
using System.Runtime.CompilerServices;
using SPTarkov.Server.Core.Models.Spt.Mod;
using Range = SemanticVersioning.Range;
using Version = SemanticVersioning.Version;

namespace CrashMod;

/// <summary>
/// A bad mod for the smoke test. It makes a folder that the manager cannot change, leaves a process behind, and
/// ends SPT as soon as SPT looks at it. Built with OLD, it only says that it is for an older SPT.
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

#if !OLD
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
