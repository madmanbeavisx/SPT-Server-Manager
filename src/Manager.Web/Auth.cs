using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Manager.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Manager.Web;

internal static class Auth
{
    private const string Session = "session", PasswordMark = "password";
    private static readonly TimeSpan Life = TimeSpan.FromDays(7);

    /// <summary>One admin, who signs in with one password and gets a cookie.</summary>
    public static void AddSignIn(this IServiceCollection services)
    {
        services.AddSingleton<AdminPassword>();
        services.AddSingleton<LoginGuard>();
        services.AddSingleton<EndedSessions>();
        services.AddDataProtection();
        services.AddOptions<KeyManagementOptions>().Configure<ManagerPaths, ILoggerFactory>((options, paths, logs) =>
            options.XmlRepository = new FileSystemXmlRepository(PrivateFolder.Create(paths.Keys), logs));

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.Cookie.Name = "manager";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = Life;
            options.SlidingExpiration = true;
            options.Events.OnValidatePrincipal = context =>
            {
                var services = context.HttpContext.RequestServices;
                if (context.Principal?.FindFirstValue(PasswordMark) != services.GetRequiredService<AdminPassword>().Mark
                    || context.Principal.FindFirstValue(Session) is not { } session
                    || services.GetRequiredService<EndedSessions>().Contains(session, context.Properties.IssuedUtc))
                    context.RejectPrincipal();
                return Task.CompletedTask;
            };
        });
    }

    public static Task SignInAdminAsync(this HttpContext context)
    {
        var mark = context.RequestServices.GetRequiredService<AdminPassword>().Mark;
        var identity = new ClaimsIdentity(
            [new Claim(Session, Guid.NewGuid().ToString("N")), new Claim(PasswordMark, mark)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return context.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
    }

    /// <summary>Also ends the session, so that a copy of the cookie is worth nothing.</summary>
    public static async Task SignOutAdminAsync(this HttpContext context)
    {
        await context.SignOutAsync();
        if (context.User.FindFirstValue(Session) is { } session)
            context.RequestServices.GetRequiredService<EndedSessions>().Add(session, Life);
    }
}

internal sealed class AdminPassword(ManagerSettings settings)
{
    private readonly byte[] _hash = Hash(settings.Password);

    /// <summary>
    /// Put in every cookie, so that a new password ends all sessions. Slow to make, so that it does not help to
    /// guess the password.
    /// </summary>
    public string Mark { get; } = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(
        settings.Password, "spt-server-manager session"u8, 200_000, HashAlgorithmName.SHA256, 32));

    public bool Is(string? attempt) => CryptographicOperations.FixedTimeEquals(_hash, Hash(attempt ?? ""));

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}

internal enum LoginResult { Right, Wrong, Blocked }

/// <summary>Checks the password, and blocks an address for a minute after five wrong ones.</summary>
internal sealed class LoginGuard(AdminPassword password, TimeProvider time)
{
    private const int MostWrong = 5, MostAddresses = 1000;
    public static readonly TimeSpan Block = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, (int Wrong, DateTimeOffset Until)> _failures = [];

    /// <summary>Counting and checking are one step, so that many attempts at once do not get past the limit.</summary>
    public LoginResult Try(IPAddress? address, string? attempt)
    {
        address = VisitorAt(address);
        lock (_lock)
        {
            var now = time.GetUtcNow();
            var wrong = _failures.TryGetValue(address, out var failure) && now < failure.Until ? failure.Wrong : 0;
            if (wrong >= MostWrong) return LoginResult.Blocked;
            if (password.Is(attempt))
            {
                _failures.Remove(address);
                return LoginResult.Right;
            }

            if (_failures.Count >= MostAddresses && !_failures.ContainsKey(address)) MakeRoom(now);
            _failures[address] = (wrong + 1, now + Block);
            return LoginResult.Wrong;
        }
    }

    /// <summary>
    /// One address for all that one visitor can use: a program in the container has every loopback address, and
    /// somebody with IPv6 usually has a whole /64.
    /// </summary>
    private static IPAddress VisitorAt(IPAddress? address)
    {
        if (address is null) return IPAddress.None;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return IPAddress.Loopback;
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address;
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }

    private void MakeRoom(DateTimeOffset now)
    {
        foreach (var old in _failures.Where(f => f.Value.Until <= now).Select(f => f.Key).ToList()) _failures.Remove(old);
        if (_failures.Count >= MostAddresses) _failures.Remove(_failures.MinBy(f => f.Value.Until).Key);
    }
}

/// <summary>
/// Sessions that were signed out, until their cookies have ended by themselves (Repository). An ended session's
/// cookie is never renewed, so that is at most one cookie life later.
/// </summary>
internal sealed class EndedSessions(ManagerPaths paths, TimeProvider time)
{
    /// <summary>Cookies made before NotBefore count as ended too.</summary>
    private sealed record Saved(DateTimeOffset NotBefore, Dictionary<string, DateTimeOffset> Until);

    private readonly Lock _lock = new();
    private Saved? _saved;

    private string FileName => Path.Combine(paths.Keys, "signed-out.json");

    public bool Contains(string session, DateTimeOffset? issued)
    {
        lock (_lock)
        {
            var saved = Load();
            return issued is null || issued < saved.NotBefore || saved.Until.ContainsKey(session);
        }
    }

    public void Add(string session, TimeSpan cookieLife)
    {
        lock (_lock)
        {
            var saved = Load();
            var now = time.GetUtcNow();
            foreach (var old in saved.Until.Where(s => s.Value <= now).Select(s => s.Key).ToList()) saved.Until.Remove(old);
            saved.Until[session] = now + cookieLife;
            Save(saved);
        }
    }

    // If it is not known who signed out, everybody has to sign in again.
    private Saved Load()
    {
        if (_saved is not null) return _saved;
        if (!File.Exists(FileName)) return _saved = new Saved(DateTimeOffset.MinValue, []);
        try
        {
            if (JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(FileName)) is { Until: not null } saved) return _saved = saved;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        // Whole seconds, as in cookies.
        _saved = new Saved(DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds()), []);
        Save(_saved);
        return _saved;
    }

    private void Save(Saved saved)
    {
        PrivateFolder.Create(paths.Keys);
        var temp = FileName + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(saved));
        File.Move(temp, FileName, overwrite: true);
    }
}

internal static class PrivateFolder
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>A folder that only the manager's user can open.</summary>
    public static DirectoryInfo Create(string path)
    {
        if (OperatingSystem.IsWindows()) return Directory.CreateDirectory(path);
        var folder = Directory.CreateDirectory(path, OwnerOnly);
        if (folder.UnixFileMode != OwnerOnly) folder.UnixFileMode = OwnerOnly; // It was there already.
        return folder;
    }
}
