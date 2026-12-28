using System.Text;

namespace Manager.Core.Server;

/// <summary>
/// Reads from one run's output whether SPT refused the mods, and why. SPT names the reasons between two lines of its
/// own. Not safe to use from several threads.
/// </summary>
internal sealed class ModCheckReader
{
    // SPT's own words. The container has no other language set, so they are in English.
    private const string Begins = "ModLoader: loading:", NoMods = "NO MODS WILL BE LOADED";
    private const int MaxLength = 1000;

    private readonly StringBuilder _said = new();
    private bool _checking;

    public bool Rejected { get; private set; }

    /// <summary>What SPT said, on one line, or null if it did not refuse the mods or gave no reason.</summary>
    public string? Reason { get; private set; }

    public void Read(string line)
    {
        line = LogBuffer.WithoutCodes(line).Trim();
        if (line.Contains(NoMods, StringComparison.Ordinal))
        {
            Rejected = true;
            if (_said.Length > 0) Reason = _said.Length > MaxLength ? _said.ToString(0, MaxLength).TrimEnd() + "…" : _said.ToString();
            _checking = false;
        }
        else if (line.StartsWith(Begins, StringComparison.Ordinal))
        {
            _checking = true;
            _said.Clear();
        }
        else if (_checking && line.Length > 0 && _said.Length <= MaxLength)
        {
            // SPT breaks its lines after 80 characters, so they are put together again.
            if (_said.Length > 0) _said.Append(' ');
            _said.Append(line);
        }
    }
}
