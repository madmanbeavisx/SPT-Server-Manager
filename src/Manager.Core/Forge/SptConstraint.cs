using System.Text.RegularExpressions;

namespace Manager.Core.Forge;

/// <summary>
/// Reads the Forge's SPT version constraints. The Forge checks them with PHP's composer/semver,
/// where "~4.1" means 4.1 up to 5.0, so npm-style range libraries would give different answers.
/// </summary>
public static partial class SptConstraint
{
    /// <summary>False when the constraint does not accept the version, or cannot be read.</summary>
    public static bool Accepts(string? constraint, string sptVersion)
    {
        var running = Number().Match(sptVersion.Split('-', '+')[0].Trim());
        if (!running.Success || string.IsNullOrWhiteSpace(constraint)) return false;
        var version = ToParts(running.Groups["number"].Value.Split('.'));

        var accepted = false;
        foreach (var choice in constraint.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // "> = 4" style gaps are closed first, so that spaces only separate terms.
            var terms = OperatorGap().Replace(choice, "$1").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
            var all = true;
            foreach (var term in terms)
            {
                if (Matches(term, version) is not { } matches) return false;
                all &= matches;
            }
            accepted |= all && terms.Length > 0;
        }
        return accepted;
    }

    // Null when the term cannot be read.
    private static bool? Matches(string term, Version version)
    {
        if (term == "*") return true;
        var match = Term().Match(term);
        if (!match.Success) return null;

        var op = match.Groups["op"].Value;
        var written = match.Groups["number"].Value.Split('.');
        var given = written.TakeWhile(p => p is not ("*" or "x")).ToArray();
        if (given.Length == 0 || given.Any(p => !int.TryParse(p, out _))) return null;
        var low = ToParts(given);

        if (given.Length < written.Length)
            return op.Length == 0 ? version >= low && version < Next(given, given.Length - 1) : null;

        return op switch
        {
            // ~1.2 stops before 2.0, ~1.2.3 stops before 1.3.
            "~" => version >= low && version < Next(given, Math.Max(0, given.Length - 2)),
            // ^ stops before the first non-zero number changes.
            "^" => version >= low && version < Next(given, FirstNonZero(given)),
            ">=" => version >= low,
            ">" => version > low,
            "<=" => version <= low,
            "<" => version < low,
            "!=" => version != low,
            _ => version == low,
        };
    }

    private static int FirstNonZero(string[] parts)
    {
        var index = Array.FindIndex(parts, p => int.Parse(p) != 0);
        return index < 0 ? parts.Length - 1 : index;
    }

    private static Version Next(string[] parts, int index)
    {
        var next = parts[..(index + 1)];
        next[index] = (int.Parse(next[index]) + 1L).ToString();
        return ToParts(next);
    }

    // Always four numbers, so that 5.0 and 5.0.0 are equal.
    private static Version ToParts(string[] parts)
    {
        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
            numbers[i] = int.TryParse(parts[i], out var number) ? number : int.MaxValue;
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    [GeneratedRegex(@"^v?(?<number>\d+(\.\d+){0,3})$")]
    private static partial Regex Number();

    [GeneratedRegex(@"^(?<op>~|\^|>=|<=|!=|==|=|>|<)?v?(?<number>\d+(\.(\d+|\*|x)){0,3})$")]
    private static partial Regex Term();

    [GeneratedRegex(@"([~^<>=!])\s+")]
    private static partial Regex OperatorGap();
}
