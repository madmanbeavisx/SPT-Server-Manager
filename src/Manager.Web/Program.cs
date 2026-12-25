using Manager.Core.Server;
using Manager.Web;

if (args is [UpdaterProgram.Argument]) return await UpdaterProgram.RunAsync();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://*:8080");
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
builder.Services.AddManager();
if (builder.Environment.IsDevelopment() && args.Contains("--fake-server"))
    builder.Services.AddSingleton<IServerProcess, FakeServer>();

var app = builder.Build();
try
{
    app.Services.GetRequiredService<ManagerSettings>();
}
catch (SettingsException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

app.UseSecurityHeaders();
app.UsePlainErrors();
app.UsePage();
app.UseAuthentication();
app.UseApiSignIn();
app.UseApiPostRules();
app.UseRouting();
app.MapManager();
app.Run();
return 0;
