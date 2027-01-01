using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Manager.Tests;

/// <summary>Answers like Fika, over TLS with a certificate of its own.</summary>
internal sealed class FakeFika : IDisposable
{
    private readonly TcpListener _listener = new(Socket.OSSupportsIPv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0) /* What "localhost" means first, so that no test waits for the other. */;
    private readonly X509Certificate2 _certificate = ServerTests.SelfSigned();

    public FakeFika(string players, string headless, string status = "200 OK")
        : this(path => path.Contains("/fika/api/players ") ? players : headless, status) { }

    /// <param name="answer">Gets the first line of the request.</param>
    public FakeFika(Func<string, string> answer, string status = "200 OK")
    {
        _listener.Start();
        _ = ServeAsync(answer, status);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public ConcurrentQueue<string> Keys { get; } = new();

    public void Dispose() => _listener.Stop();

    private async Task ServeAsync(Func<string, string> answer, string status)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = AnswerAsync(client, answer, status);
        }
    }

    private async Task AnswerAsync(TcpClient client, Func<string, string> answer, string status)
    {
        using var _ = client;
        try
        {
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(_certificate);
            using var reader = new StreamReader(tls, leaveOpen: true);
            var path = await reader.ReadLineAsync() ?? "";
            while (await reader.ReadLineAsync() is { Length: > 0 } line)
                if (line.StartsWith("Authorization: ")) Keys.Enqueue(line["Authorization: ".Length..]);
            var body = Encoding.UTF8.GetBytes(answer(path));
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await tls.WriteAsync(body);
        }
        catch (IOException)
        {
            // The other side has left.
        }
    }
}
