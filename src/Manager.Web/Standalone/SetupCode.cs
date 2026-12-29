using System.Security.Cryptography;

namespace Manager.Web;

/// <summary>Shown in the program's window, so that nobody else in the network can set the manager up first.</summary>
internal static class SetupCode
{
    public const string Header = "X-Setup-Code";

    // Without I, O, 0 and 1, which look alike.
    private const string Characters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string Create() => RandomNumberGenerator.GetString(Characters, 8);

    /// <summary>As people type it.</summary>
    public static string Clean(string? typed) => string.Concat((typed ?? "").Where(c => c is not (' ' or '-'))).ToUpperInvariant();
}
