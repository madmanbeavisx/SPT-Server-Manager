using System.Text.RegularExpressions;
using Manager.Core.Archives;
using Manager.Core.Files;
using Manager.Core.Forge;
using Manager.Core.GitHub;
using Manager.Core.Headless;
using Manager.Core.Mods;

namespace Manager.Web;

/// <summary>A request that cannot be done now or at all. The message is shown to the user.</summary>
internal sealed class RefusedException(int statusCode, string message) : Exception(message)
{
    public int StatusCode => statusCode;

    public static RefusedException Conflict(string message) => new(StatusCodes.Status409Conflict, message);
}

/// <summary>Turns errors into text for the user, which never tells where files are on the server.</summary>
internal sealed class UserText(ManagerSettings settings)
{
    public const string Unexpected = "Something went wrong. See the manager's log.";

    /// <summary>The status code and the text. Unexpected errors say nothing about themselves.</summary>
    public (int StatusCode, string Text) Describe(Exception error) => error switch
    {
        RefusedException e => (e.StatusCode, Clean(e.Message)),
        BadHttpRequestException e => (e.StatusCode, ForStatus(e.StatusCode)),
        FileRefusedException => (StatusCodes.Status422UnprocessableEntity, Clean(error.Message)),
        FileChangedException => (StatusCodes.Status409Conflict, error.Message),
        ModRefusedException or HeadlessRefusedException => (StatusCodes.Status422UnprocessableEntity, Clean(error.Message)),
        ForgeUnavailableException or GitHubUnavailableException => (StatusCodes.Status503ServiceUnavailable, Clean(error.Message)),
        ChangeFailedException or InvalidDataException or IOException or UnauthorizedAccessException =>
            (StatusCodes.Status500InternalServerError, Clean(error.Message)),
        _ => (StatusCodes.Status500InternalServerError, Unexpected),
    };

    /// <summary>Shortens the manager's own folders: /data/backups/x becomes backups/x.</summary>
    public string Clean(string text)
    {
        foreach (var root in new[] { settings.PristineConfigs, settings.DataDir, settings.SptDir }.Select(Path.TrimEndingDirectorySeparator))
        {
            var start = @"(?<![\w.-])" + Regex.Escape(root); // Not in the middle of another path.
            text = Regex.Replace(text, start + @"[\\/]", "");
            text = Regex.Replace(text, start + @"(?![\w-])", "its folder");
        }
        return text;
    }

    public static string ForStatus(int statusCode) => statusCode switch
    {
        StatusCodes.Status401Unauthorized => "Sign in first.",
        StatusCodes.Status404NotFound => "There is nothing at this address.",
        StatusCodes.Status405MethodNotAllowed => "This address does not take this kind of request.",
        StatusCodes.Status413PayloadTooLarge => "The request is too large.",
        StatusCodes.Status415UnsupportedMediaType => "The request has the wrong content type.",
        < 500 => "The request could not be read.",
        _ => Unexpected,
    };
}
