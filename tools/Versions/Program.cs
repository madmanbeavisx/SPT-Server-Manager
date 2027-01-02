// Keeps the versions of SPT and Fika up to date. The workflow versions.yml runs it every day.
//
//   dotnet run --project tools/Versions -- find           says what is new, and changes nothing
//   dotnet run --project tools/Versions -- take           puts the next pair in the files, as a new version
//   dotnet run --project tools/Versions -- notes 1.4.0    prints what the changelog says about a version
using Manager.Core;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Mods;
using Manager.Core.Updates;

namespace Versions;

internal static class Tool // Not "Program", which the tests know as the manager's.
{
    public static async Task<int> Main(string[] args)
    {
        var repository = new Repository(Directory.GetCurrentDirectory());
        if (args is ["notes", var asked])
        {
            Console.Write(repository.NotesOf(asked));
            return 0;
        }
        if (args is not (["find"] or ["take"]))
        {
            Console.Error.WriteLine("Choose find, take or notes.");
            return 2;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SPT-Server-Manager");
        // Only asks about Fika, which needs no Forge. Nothing is downloaded.
        var temp = Path.GetTempPath();
        var fika = new FikaFromGitHub(
            new ForgeClient(ForgeClient.CreateHandler(), TimeProvider.System, temp),
            new GitHubClient(GitHubClient.CreateHandler(), TimeProvider.System, new UploadFolder(new ManagerPaths(temp, temp), Console.Error.WriteLine)), temp);
        var now = repository.Pair;
        var news = await new PairFinder(new ContainerRegistry(http), new SptReleases(http), fika).FindAsync(now, default);

        Console.WriteLine($"Now: SPT {now.Spt} with Fika {now.Fika}.");
        Console.WriteLine(news.Next is { } next ? $"Next: SPT {next.Spt} with Fika {next.Fika}." : "There is no newer pair.");
        if (news.Waiting is not null) Console.WriteLine(news.Waiting);
        foreach (var jump in news.Big) Console.WriteLine($"Needs a look: {jump}.");

        var version = args[0] == "take" && news.Next is not null ? repository.Take(news.Next) : "";
        // For the next steps of the workflow.
        if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
            File.AppendAllText(output, $"version={version}\npair={(news.Next is { } p ? $"SPT {p.Spt} and Fika {p.Fika}" : "")}\nbig={string.Join('|', news.Big)}\n");
        return 0;
    }
}
