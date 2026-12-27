using System.Security.Cryptography;
using Manager.Core.Server;

namespace Manager.Core.Svm;

/// <summary>SVM's own English texts, or null if they cannot be had now.</summary>
public interface ISvmEnglish
{
    Task<byte[]?> ReadAsync(CancellationToken ct);
}

/// <summary>
/// Gets SVM's English texts from its author's project on GitHub when they are first needed, and keeps them. SVM comes
/// with every language but this one, and we may not pass it on. Nothing about this server is sent, and only the very
/// file that was checked is taken.
/// </summary>
public sealed class SvmEnglish(HttpClient http, ManagerPaths paths, TimeProvider time, string address = SvmEnglish.Address, string hash = SvmEnglish.Hash)
    : ISvmEnglish
{
    // Version 2.3.0.
    private const string Address =
        "https://raw.githubusercontent.com/GhostFenixx/svm-csharp/d164958345d1f354b852c0b91d8690c7abb8717a/Greed/Languages/English/Dictionary-en-US.xaml";
    private const string Hash = "c844706d1595a26de89e7e8a7f3886139e245db7c337e22a59e22e3c9349b6d2";

    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _one = new(1);
    private DateTimeOffset _next;

    public static HttpClient CreateClient()
    {
        // Short, because the page waits for it.
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 1024 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SPT-Server-Manager");
        return http;
    }

    public async Task<byte[]?> ReadAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var file = paths.SvmEnglish;
            if (File.Exists(file) && await File.ReadAllBytesAsync(file, ct) is var kept && IsRight(kept)) return kept;
            if (time.GetUtcNow() < _next) return null;
            _next = time.GetUtcNow() + Pause;
            var content = await http.GetByteArrayAsync(address, ct);
            if (!IsRight(content)) return null;
            ConfigFiles.Replace(file, content);
            return content;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException
                                      || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _one.Release();
        }
    }

    private bool IsRight(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content)) == hash;
}
