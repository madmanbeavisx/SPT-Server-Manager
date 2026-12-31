using Manager.Core.ClientSettings;
using Manager.Core.Files;
using Manager.Core.Mods;
using Microsoft.AspNetCore.Http.Features;

namespace Manager.Web;

/// <summary>What holds for every request, so that no route can forget it (Chain of responsibility).</summary>
internal static class RequestRules
{
    public const int MaxBody = 16 * 1024;
    private const string Api = "/api";

    /// <summary>These take a file as it is, up to a size.</summary>
    private static readonly (string Path, long MaxBytes, string TooLarge)[] Uploads =
    [
        (Api + "/upload", UploadFolder.MaxBytes, UploadFolder.TooLarge),
        (Api + "/client-settings/upload", SettingsUpload.MaxBytes, SettingsUpload.TooLarge),
    ];

    /// <summary>For a whole file, whose text takes more room as JSON.</summary>
    private static readonly string[] LargePosts = [Api + "/files/save", Api + "/svm/save", Api + "/svm/import",
        Api + "/client-settings/preview", Api + "/client-settings/save"];
    private const int MaxFileBody = 4 * FileEditor.MaxBytes;

    /// <summary>Comes first, so that every answer gets them.</summary>
    public static void UseSecurityHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        // Set last, because signing in and renewing the cookie set Cache-Control too.
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            if (context.Request.Path.StartsWithSegments(Api) || context.Request.Path.StartsWithSegments("/pack"))
                headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        return next(context);
    });

    /// <summary>
    /// Gives every error a plain message. Outside /api the visitor may not be signed in, so there it says nothing more
    /// than the kind of error.
    /// </summary>
    public static void UsePlainErrors(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var response = context.Response;
        try
        {
            await next(context);
            if (IsApi(context) && response is { HasStarted: false, StatusCode: >= 400 })
                await WriteAsync(context, response.StatusCode, UserText.ForStatus(response.StatusCode));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The browser has left.
        }
        catch (Exception e) when (!response.HasStarted)
        {
            var (code, text) = context.RequestServices.GetRequiredService<UserText>().Describe(e);
            // Without the address, which may hold the pack code.
            if (code == StatusCodes.Status500InternalServerError)
                context.RequestServices.GetRequiredService<ILogger<UserText>>().LogError(e, "A request failed.");
            response.Clear();
            if (IsApi(context)) await WriteAsync(context, code, text);
            else
            {
                response.StatusCode = code;
                response.ContentType = "text/plain; charset=utf-8";
                await response.WriteAsync(UserText.ForStatus(code));
            }
        }
    });

    /// <summary>Sends pages that are not for now to the one that is. What is behind a # stays with the browser.</summary>
    public static void UseOnly(this IApplicationBuilder app, string page, params string[] insteadOf) => app.Use((context, next) =>
    {
        if (!insteadOf.Contains(context.Request.Path.Value, StringComparer.OrdinalIgnoreCase)) return next(context);
        context.Response.Redirect(page);
        return Task.CompletedTask;
    });

    /// <summary>The page's files. The browser asks each time whether they changed, so an update shows at once.</summary>
    public static void UsePage(this IApplicationBuilder app)
    {
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache",
        });
    }

    /// <summary>Needs sign-in for everything under /api but the sign-in itself, also for what does not exist.</summary>
    public static void UseApiSignIn(this IApplicationBuilder app) => app.UseWhen(IsApi, api => api.Use((context, next) =>
    {
        var signsIn = HttpMethods.IsPost(context.Request.Method)
            && context.Request.Path.Equals(Api + "/login", StringComparison.OrdinalIgnoreCase);
        if (signsIn || context.User.Identity?.IsAuthenticated == true) return next(context);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }));

    /// <summary>
    /// Changes need a header and a content type that another site cannot send without this one's consent, and a
    /// small body. Only an upload and a saved file may be larger, and that comes after the check of the sign-in.
    /// </summary>
    public static void UseApiPostRules(this IApplicationBuilder app) => app.UseWhen(IsApi, api => api.Use((context, next) =>
    {
        var request = context.Request;
        var upload = HttpMethods.IsPost(request.Method)
            ? Uploads.FirstOrDefault(u => request.Path.Equals(u.Path, StringComparison.OrdinalIgnoreCase)) : default;
        var uploads = upload.Path is not null;
        if (uploads && request.ContentLength > upload.MaxBytes)
            return WriteAsync(context, StatusCodes.Status413PayloadTooLarge, upload.TooLarge);
        var limit = LargePosts.Any(path => request.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) ? MaxFileBody : MaxBody;
        if (!uploads && request.ContentLength > limit) return RefuseAsync(StatusCodes.Status413PayloadTooLarge);
        if (HttpMethods.IsPost(request.Method))
        {
            if (request.Headers["X-Manager"] != "1") return WriteAsync(context, StatusCodes.Status400BadRequest, "Use the manager's page for this.");
            if (!HasType(request, uploads ? "application/octet-stream" : "application/json")) return RefuseAsync(StatusCodes.Status415UnsupportedMediaType);
        }
        if ((uploads || limit > MaxBody) && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = uploads ? upload.MaxBytes : limit;
        return next(context);

        Task RefuseAsync(int code)
        {
            context.Response.StatusCode = code;
            return Task.CompletedTask;
        }
    }));

    private static bool IsApi(HttpContext context) => context.Request.Path.StartsWithSegments(Api);

    private static bool HasType(HttpRequest request, string type) =>
        request.GetTypedHeaders().ContentType?.MediaType.Equals(type, StringComparison.OrdinalIgnoreCase) == true;

    private static Task WriteAsync(HttpContext context, int code, string message)
    {
        context.Response.StatusCode = code;
        return context.Response.WriteAsJsonAsync(new { message });
    }
}
