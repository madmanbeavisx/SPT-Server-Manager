using System.Security.Cryptography;

namespace Manager.Core.GitHub;

/// <summary>
/// Reads a download (Decorator): gives up when no data comes for a minute, and works out the checksum on the way.
/// Trouble with the connection becomes a <see cref="CutOffException"/>, so that it is not taken for trouble with the disk.
/// </summary>
internal sealed class SteadyStream(Stream source, TimeProvider time) : Stream
{
    private static readonly TimeSpan LongestSilence = TimeSpan.FromSeconds(60);

    private readonly IncrementalHash _sum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public sealed class CutOffException(Exception inner) : Exception(inner.Message, inner);

    public long Total { get; private set; }

    public string Sha256() => Convert.ToHexStringLower(_sum.GetCurrentHash());

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        using var silence = new CancellationTokenSource(LongestSilence, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, silence.Token);
        int count;
        try
        {
            count = await source.ReadAsync(buffer, either.Token);
        }
        catch (Exception e) when (e is IOException or HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new CutOffException(e);
        }
        _sum.AppendData(buffer.Span[..count]);
        Total += count;
        return count;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }
}
