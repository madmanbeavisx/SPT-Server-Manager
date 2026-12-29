using System.Net;
using System.Security.Cryptography;
using Manager.Core.Updates;

namespace Manager.Core.Install;

/// <summary>Gets SPT's release file and makes sure that it is the one the manager was tested with.</summary>
public sealed class SptDownload(HttpClient http)
{
    private const string Changed = "SPT's download is not the file that this version of the panel was tested with, so it was not used. Try again. If it stays like this, get a newer version of this panel.";

    /// <summary>Without any data for this long, the download has failed.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    public static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SPT-Server-Manager"); // GitHub wants a name.
        return client;
    }

    /// <summary>Nothing is left in <paramref name="target"/> if it fails.</summary>
    public async Task GetAsync(SptFile file, string target, Action<InstallProgress> progress, CancellationToken ct)
    {
        const string step = "Downloading SPT";
        progress(new InstallProgress(step, 0, file.Size));
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quiet.CancelAfter(Patience);
        try
        {
            using var answer = await http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, quiet.Token);
            if (answer.StatusCode == HttpStatusCode.NotFound)
                throw new InstallFailedException("This version of SPT is no longer offered. Get a newer version of this panel.");
            answer.EnsureSuccessStatusCode();
            await using var from = await answer.Content.ReadAsStreamAsync(quiet.Token);
            await using var to = new FileStream(target, FileMode.Create, FileAccess.Write);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            long done = 0;
            for (int read; (read = await from.ReadAsync(buffer, quiet.Token)) > 0;)
            {
                quiet.CancelAfter(Patience);
                if ((done += read) > file.Size) throw new InstallFailedException(Changed);
                hash.AppendData(buffer, 0, read);
                await to.WriteAsync(buffer.AsMemory(0, read), ct);
                progress(new InstallProgress(step, done, file.Size));
            }
            if (done < file.Size) throw new HttpRequestException("The download ended too early.");
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256) throw new InstallFailedException(Changed);
        }
        catch (Exception e)
        {
            File.Delete(target);
            if (e is HttpRequestException or HttpIOException || e is OperationCanceledException && !ct.IsCancellationRequested)
                throw new InstallFailedException("SPT could not be downloaded from GitHub. Check the internet connection, then try again.", e);
            throw;
        }
    }
}
