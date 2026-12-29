using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Manager.Web;

/// <summary>The one password for the page (Strategy).</summary>
internal interface IAdminPassword
{
    /// <summary>Put in every cookie, so that a new password ends all sessions.</summary>
    string Mark { get; }

    bool Is(string? attempt);
}

/// <summary>A password from the environment, as in Docker.</summary>
internal sealed class PlainPassword(string password) : IAdminPassword
{
    private readonly byte[] _hash = Hash(password);

    // Slow to make, so that it does not help to guess the password.
    private readonly Lazy<string> _mark = new(() => Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(
        password, "spt-server-manager session"u8, 200_000, HashAlgorithmName.SHA256, 32)));

    public string Mark => _mark.Value;

    public bool Is(string? attempt) => CryptographicOperations.FixedTimeEquals(_hash, Hash(attempt ?? ""));

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}

/// <summary>A password of which only the hash is known.</summary>
internal sealed class HashedPassword(string hash) : IAdminPassword
{
    public string Mark { get; } = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("session " + hash)));

    public bool Is(string? attempt) => PasswordHash.Matches(hash, attempt);
}

/// <summary>Salted and slow, so that a stolen file does not give the password away.</summary>
internal static class PasswordHash
{
    private const string Kind = "pbkdf2-sha256";
    private const int Rounds = 600_000, MostRounds = 10_000_000, Size = 32, SaltSize = 16;

    public static string Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        return $"{Kind}${Rounds}${Convert.ToBase64String(salt)}${Convert.ToBase64String(Derive(password, salt, Rounds))}";
    }

    public static bool Matches(string hash, string? attempt)
    {
        if (attempt is null || hash.Split('$') is not [Kind, var rounds, var salt, var expected]
            || !int.TryParse(rounds, out var count) || count is < 1 or > MostRounds
            || !Base64.IsValid(salt) || !Base64.IsValid(expected)) return false;
        var right = Convert.FromBase64String(expected);
        return right.Length == Size && CryptographicOperations.FixedTimeEquals(right, Derive(attempt, Convert.FromBase64String(salt), count));
    }

    private static byte[] Derive(string password, byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA256, Size);
}
