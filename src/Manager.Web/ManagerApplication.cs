using Manager.Core.Server;

namespace Manager.Web;

/// <summary>The page and everything behind it.</summary>
internal static class ManagerApplication
{
    /// <summary>What <see cref="Run"/> returns when the panel only closed to be started again.</summary>
    public const int StartAgain = 75;

    /// <param name="home">Null in the container.</param>
    /// <param name="stop">Closes it, like Ctrl+C.</param>
    public static int Run(string[] args, StandaloneHome? home, int port, CancellationToken stop = default)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = home is null ? null : AppContext.BaseDirectory, // It may be started from any folder.
        });
        if (home is not null) builder.Configuration[StandaloneHome.Setting] = home.Root;
        builder.UseManagerServer(port);
        builder.Services.AddManager();
        if (builder.Environment.IsDevelopment() && args.Contains("--fake-server"))
            builder.Services.AddSingleton<IServerProcess, FakeServer>();

        var app = builder.Build();
        app.Services.GetRequiredService<ManagerSettings>(); // Wrong ones are told before anything starts.

        app.UseSecurityHeaders();
        app.UsePlainErrors();
        app.UseOnly("/", insteadOf: "/setup.html");
        app.UsePage();
        app.UseAuthentication();
        app.UseApiSignIn();
        app.UseApiPostRules();
        app.UseRouting();
        app.MapManager();
        var restart = app.Services.GetRequiredService<ProgramRestart>(); // Afterwards there are no services any more.
        using var stopping = stop.Register(app.Lifetime.StopApplication);
        app.Run();
        return restart.Asked ? StartAgain : 0;
    }

    public static void UseManagerServer(this WebApplicationBuilder builder, int port)
    {
        builder.WebHost.UseUrls($"http://*:{port}");
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = RequestRules.MaxBody;
        });
        // Fixed, because ASP.NET Core's more talkative levels write addresses, and one of them holds the pack code.
        builder.Services.PostConfigure<LoggerFilterOptions>(options =>
        {
            options.Rules.Clear();
            options.MinLevel = LogLevel.Information;
            options.Rules.Add(new LoggerFilterRule(null, "Microsoft.AspNetCore", LogLevel.Warning, null));
            options.Rules.Add(new LoggerFilterRule(null, "Microsoft.AspNetCore.DataProtection", LogLevel.Error, null));
            // This one adds the address to every line of a request.
            options.Rules.Add(new LoggerFilterRule(null, "Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None, null));
        });
    }
}
