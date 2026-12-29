using System.Net.NetworkInformation;
using System.Net.Sockets;
using Manager.Core.Install;
using Manager.Core.Updates;

namespace Manager.Web;

/// <summary>The page before there are any settings. It ends when the setup is finished or the program is closed.</summary>
internal static class SetupApp
{
    public static WebApplication Build(
        StandaloneHome home, int port, string code, NewSpt newSpt, ExistingSpt existing, TimeProvider time, Action<WebApplicationBuilder>? change = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.UseManagerServer(port);
        builder.Services.AddSingleton(s => new SetupRun(
            home, port, newSpt, existing, s.GetRequiredService<IHostApplicationLifetime>(), s.GetRequiredService<ILogger<SetupRun>>()));
        change?.Invoke(builder);

        var app = builder.Build();
        var guard = new LoginGuard(new PlainPassword(SetupCode.Clean(code)), time);
        app.UseSecurityHeaders();
        app.Use(ExplainAsync);
        app.UseOnly("/setup.html", insteadOf: ["/", "/index.html"]);
        app.UsePage();
        app.UseWhen(context => context.Request.Path.StartsWithSegments("/api"), api => api.Use((context, next) =>
        {
            // Without a code it is no guess: an old page of the manager in some tab keeps asking, and must not lock the setup.
            var typed = SetupCode.Clean(Uri.UnescapeDataString(context.Request.Headers[SetupCode.Header].ToString()));
            return (typed == "" ? LoginResult.Wrong : guard.Try(context.Connection.RemoteIpAddress, typed)) switch
            {
                LoginResult.Right => next(context),
                LoginResult.Blocked => throw new RefusedException(StatusCodes.Status429TooManyRequests, "Too many wrong codes. Wait a minute."),
                _ => throw new RefusedException(StatusCodes.Status403Forbidden, "This is not the code in the program's window."),
            };
        }));
        app.UseApiPostRules();
        app.UseRouting();

        app.MapGet("/api/setup", () => new
        {
            sptVersion = TestedPair.Current.Spt,
            folder = newSpt.Folder,
            downloadBytes = newSpt.DownloadBytes,
            neededBytes = NewSpt.NeededBytes,
            freeBytes = newSpt.FreeBytes,
            alreadyThere = newSpt.IsThere,
            addresses = Addresses(),
        });
        app.MapGet("/api/setup/progress", (SetupRun run) => run.Progress);
        app.MapPost("/api/setup/check-folder", (SetupChoice choice) => existing.Look(choice.Folder ?? ""));
        app.MapPost("/api/setup/start", (SetupChoice choice, SetupRun run) =>
        {
            run.Start(choice);
            return Results.Ok(new { });
        });
        return app;
    }

    /// <summary>Returns when the page is closed and nothing of the setup runs any more.</summary>
    public static void Run(WebApplication app)
    {
        var run = app.Services.GetRequiredService<SetupRun>(); // Afterwards there are no services any more.
        app.Run();
        run.Ended.Wait(); // It may still be cleaning up.
    }

    /// <summary>This computer's own addresses in its networks, the likeliest first.</summary>
    public static IReadOnlyList<string> Addresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(card => card.OperationalStatus == OperationalStatus.Up && card.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(card => card.GetIPProperties())
        .OrderByDescending(card => card.GatewayAddresses.Count > 0)
        .SelectMany(card => card.UnicastAddresses)
        .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
        .Select(address => address.Address.ToString())
        .Where(address => !address.StartsWith("169.254.", StringComparison.Ordinal)) // Given when there is no network.
        .Distinct().ToList();

    private static async Task ExplainAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (RefusedException e) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = e.StatusCode;
            await context.Response.WriteAsJsonAsync(new { message = e.Message });
        }
        catch (BadHttpRequestException e) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = e.StatusCode;
            await context.Response.WriteAsJsonAsync(new { message = UserText.ForStatus(e.StatusCode) });
        }
    }
}
