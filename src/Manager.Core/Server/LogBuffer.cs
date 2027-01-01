using System.Text.RegularExpressions;

namespace Manager.Core.Server;

/// <summary>The last lines of SPT's and the manager's output. Safe to use from several threads.</summary>
public sealed partial class LogBuffer
{
    private const int MaxLines = 200, MaxLength = 2000;

    /// <summary>What SPT writes each time <see cref="FikaPlayers"/> or <see cref="FikaGame"/> asks. It would push everything else out.</summary>
    private static readonly HashSet<string> OwnRequests =
        [.. FikaPlayers.Questions.Concat(FikaGame.Requests).Select(question => "[Client Request] /" + FikaPlayers.Address + question)];

    private readonly Lock _lock = new();
    private readonly Queue<string> _lines = new();

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lock) return [.. _lines];
        }
    }

    public void Add(string line)
    {
        line = WithoutCodes(line);
        if (OwnRequests.Contains(line.Trim())) return;
        if (line.Length > MaxLength) line = line[..MaxLength];
        lock (_lock)
        {
            _lines.Enqueue(line);
            if (_lines.Count > MaxLines) _lines.Dequeue();
        }
    }

    internal static string WithoutCodes(string line) => TerminalCodes().Replace(line, "").TrimEnd('\r');

    public void AddFromManager(string message) => Add("[manager] " + message);

    /// <summary>Colour and cursor codes, and window titles.</summary>
    [GeneratedRegex(@"\x1B(\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(\x07|\x1B\\)|[@-_])")]
    private static partial Regex TerminalCodes();
}
