using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Manager.Core.Forge;
using Manager.Core.Mods;
using Manager.Core.Server;

namespace Manager.Tests;

/// <summary>Sign-in and the rules for every request. What the routes do is in ApiTests.Routes.cs.</summary>
public sealed partial class ApiTests : IAsyncDisposable
{
    private const int FikaServer = FikaMods.Server, FikaClient = FikaMods.Client;

    private readonly string _temp = Directory.CreateTempSubdirectory("api-tests-").FullName;
    private readonly List<ManagerApp> _apps = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var app in _apps) await app.DisposeAsync();
        Directory.Delete(_temp, true);
    }

    private ManagerApp App(string password = ManagerApp.Password, FakeTime? time = null)
    {
        var app = new ManagerApp(_temp, password) { Time = time ?? new FakeTime() };
        _apps.Add(app);
        return app;
    }

    private static InstalledMod Installed(int id, string name, string version = "1.0.0", string server = "", string client = "") =>
        new(id, "guid." + id, name, version, id * 10, false, [],
            server == "" ? [] : [new InstalledFile(server, "hash")], client == "" ? [] : [new InstalledFile(client, "hash")]);

    [Fact]
    public async Task The_setup_page_leads_to_the_panel_once_that_is_there()
    {
        using var client = App().CreateClient(new() { AllowAutoRedirect = false });
        using var answer = await client.GetAsync("/setup.html");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Equal("/", answer.Headers.Location!.ToString());
    }

    // ---- Startup settings ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("change-me")]
    public async Task Password_is_required_at_startup(string? password)
    {
        // The real program, because this is what the user sees in the container's log.
        var start = new ProcessStartInfo("dotnet", [typeof(Program).Assembly.Location])
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false,
        };
        start.Environment.Remove("MANAGER_PASSWORD");
        if (password is not null) start.Environment["MANAGER_PASSWORD"] = password;
        start.Environment["DATA_DIR"] = Path.Combine(_temp, "data");
        start.Environment["SPT_DIR"] = Path.Combine(_temp, "spt");
        start.Environment["SPT_VERSION"] = "5.0.0";
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = await process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);

            Assert.Equal(1, process.ExitCode);
            Assert.Equal("Set MANAGER_PASSWORD in compose.yaml.", error.Trim());
            Assert.Equal("", await output);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }

    [Fact]
    public async Task SPT_version_comes_from_its_files()
    {
        var app = new ManagerApp(_temp) { SptVersion = null };
        _apps.Add(app);
        Directory.CreateDirectory(app.Paths.SptDir);
        File.WriteAllText(Path.Combine(app.Paths.SptDir, "SPT.Server.Linux.deps.json"),
            """{"libraries":{"Argon2Sharp/4.0.1":{},"SPT.Server.Linux/5.0.1-RELEASE+6f2bddd.1797942877":{"type":"project"}}}""");
        await app.WithFika().SignedInAsync();

        Assert.Equal("5.0.1", (await app.StatusAsync()).GetProperty("sptVersion").GetString());
    }

    // ---- Sign-in ----

    [Theory]
    [InlineData("GET", "status")]
    [InlineData("GET", "mods")]
    [InlineData("GET", "search?q=x")]
    [InlineData("GET", "log")]
    [InlineData("GET", "nothing-here")]
    [InlineData("GET", "")]
    [InlineData("GET", "login")]
    [InlineData("POST", "logout")]
    [InlineData("POST", "server/start")]
    [InlineData("POST", "server/stop")]
    [InlineData("POST", "server/restart")]
    [InlineData("POST", "plan")]
    [InlineData("POST", "apply")]
    [InlineData("POST", "fika/retry")]
    [InlineData("POST", "nothing-here")]
    [InlineData("DELETE", "status")]
    public async Task Everything_needs_sign_in(string method, string path)
    {
        var app = App().WithFika();
        foreach (var prefix in new[] { "/api/", "/API/" })
        {
            var request = new HttpRequestMessage(new HttpMethod(method), prefix + path) { Content = JsonContent.Create(new { }) };
            request.Headers.Add("X-Manager", "1");

            var answer = await app.SendAsync(request);

            Assert.Equal(HttpStatusCode.Unauthorized, answer.Code);
            Assert.NotEqual("", answer.Message);
        }
    }

    [Fact]
    public async Task Healthz_needs_no_sign_in()
    {
        var answer = await App().WithFika().SendAsync(new HttpRequestMessage(HttpMethod.Get, "/healthz"));

        Assert.Equal(HttpStatusCode.OK, answer.Code);
    }

    [Fact]
    public async Task Five_wrong_passwords_block_for_a_minute()
    {
        var app = App().WithFika();
        for (var i = 0; i < 5; i++)
        {
            var wrong = await app.PostAsync("login", new { password = "wrong" });
            Assert.Equal((HttpStatusCode.Unauthorized, "Wrong password."), (wrong.Code, wrong.Message));
        }

        // The right one is refused too, or the block would tell which one is right.
        var blocked = await app.PostAsync("login", new { password = ManagerApp.Password });
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.Code);
        Assert.NotEqual("", blocked.Message);
        Assert.Null(ManagerApp.CookieOf(blocked.Response));

        // Another address is not blocked, and the address does not come from a header.
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("login", new { password = ManagerApp.Password }, "10.0.0.2")).Code);
        var forwarded = new HttpRequestMessage(HttpMethod.Post, "/api/login") { Content = JsonContent.Create(new { password = "x" }) };
        forwarded.Headers.Add("X-Manager", "1");
        forwarded.Headers.Add("X-Forwarded-For", "10.0.0.3");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.SendAsync(forwarded)).Code);
        // The same address in its IPv6 form.
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await app.PostAsync("login", new { password = ManagerApp.Password }, "::ffff:10.0.0.1")).Code);

        app.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.PostAsync("login", new { password = "wrong" })).Code);
        app.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("login", new { password = ManagerApp.Password })).Code);
    }

    [Theory]
    [InlineData("127.0.0.1", "127.8.9.10", true)] // A program in the container can use any of these.
    [InlineData("127.0.0.1", "::1", true)]
    [InlineData("::1", "::ffff:127.0.0.2", true)]
    [InlineData("127.0.0.1", "10.0.0.2", false)]
    [InlineData("10.0.0.1", "::ffff:10.0.0.1", true)]
    [InlineData("10.0.0.1", "::ffff:10.0.0.2", false)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff:ffff:ffff:ffff", true)] // One visitor usually has a whole /64.
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    public async Task Addresses_of_one_visitor_are_counted_as_one(string first, string second, bool same)
    {
        var app = App().WithFika();
        for (var i = 0; i < 5; i++) await app.PostAsync("login", new { password = "wrong" }, first);

        var answer = await app.PostAsync("login", new { password = ManagerApp.Password }, second);

        Assert.Equal(same ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK, answer.Code);
    }

    [Fact]
    public async Task Wrong_passwords_at_the_same_moment_are_all_counted()
    {
        var app = App().WithFika();
        await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/healthz"));

        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ =>
            Task.Run(() => app.PostAsync("login", new { password = "wrong" }))));

        Assert.Equal(5, answers.Count(a => a.Code == HttpStatusCode.Unauthorized));
        Assert.Equal(35, answers.Count(a => a.Code == HttpStatusCode.TooManyRequests));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"password":null}""")]
    [InlineData("""{"password":""}""")]
    public async Task No_password_is_a_wrong_password(string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/login") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Manager", "1");

        Assert.Equal(HttpStatusCode.Unauthorized, (await App().WithFika().SendAsync(request)).Code);
    }

    [Theory]
    [InlineData("http", false)]
    [InlineData("https", true)]
    public async Task Cookie_is_strict_and_lasts_seven_days(string scheme, bool secure)
    {
        var app = App().WithFika();
        var request = new HttpRequestMessage(HttpMethod.Post, scheme + "://localhost/api/login")
        {
            Content = JsonContent.Create(new { password = ManagerApp.Password }),
        };
        request.Headers.Add("X-Manager", "1");

        var answer = await app.SendAsync(request);

        Assert.Equal("{}", answer.Json.ToString());
        var cookie = answer.Response.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
        Assert.Contains("; httponly", cookie);
        Assert.Contains("; samesite=strict", cookie);
        Assert.Contains("expires=thu, 08 jan 2026 00:00:00 gmt", cookie);
        Assert.Equal(secure, cookie.Contains("; secure"));
    }

    [Fact]
    public async Task Cookie_is_renewed_while_used_and_ends_after_seven_days()
    {
        var app = await App().WithFika().SignedInAsync();
        var first = app.Cookie;
        app.Time.Advance(TimeSpan.FromDays(4));

        var answer = await app.GetAsync("status");
        var renewed = ManagerApp.CookieOf(answer.Response);
        Assert.NotNull(renewed);
        Assert.Equal("no-store", answer.Response.Headers.CacheControl?.ToString());

        app.Time.Advance(TimeSpan.FromDays(4));
        app.Cookie = renewed;
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync("status")).Code);
        app.Cookie = first;
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("status")).Code);
    }

    [Fact]
    public async Task Signing_out_ends_that_cookie_only_and_for_good()
    {
        var app = await App().WithFika().SignedInAsync();
        var one = app.Cookie;
        await app.SignedInAsync();
        var two = app.Cookie;

        app.Cookie = one;
        Assert.Equal(HttpStatusCode.OK, (await app.PostAsync("logout")).Code);

        // A copy of the cookie is worth nothing, also after a restart.
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync("status")).Code);
        await app.StopHostAsync();
        var next = App();
        next.Cookie = one;
        Assert.Equal(HttpStatusCode.Unauthorized, (await next.GetAsync("status")).Code);
        next.Cookie = two;
        Assert.Equal(HttpStatusCode.OK, (await next.GetAsync("status")).Code);
    }

    [Fact]
    public async Task Damaged_list_of_ended_sessions_ends_all_sessions()
    {
        var app = await App().WithFika().SignedInAsync();
        await app.StopHostAsync();
        File.WriteAllText(Path.Combine(app.Paths.Keys, "signed-out.json"), "damaged");

        var time = new FakeTime();
        time.Advance(TimeSpan.FromMinutes(1));
        var next = App(time: time);
        next.Cookie = app.Cookie;
        Assert.Equal(HttpStatusCode.Unauthorized, (await next.GetAsync("status")).Code);
        time.Advance(TimeSpan.FromMinutes(1));
        await next.SignedInAsync();
    }

    [Fact]
    public async Task Changed_password_ends_all_sessions()
    {
        var app = await App().WithFika().SignedInAsync();
        await app.StopHostAsync();

        var same = App();
        same.Cookie = app.Cookie;
        Assert.Equal(HttpStatusCode.OK, (await same.GetAsync("status")).Code);
        await same.StopHostAsync();

        var changed = App("another password");
        changed.Cookie = app.Cookie;
        Assert.Equal(HttpStatusCode.Unauthorized, (await changed.GetAsync("status")).Code);
    }

    [LinuxFact]
    public async Task Cookie_keys_are_for_the_manager_only()
    {
        var app = await App().WithFika().SignedInAsync();

        Assert.NotEmpty(Directory.GetFiles(app.Paths.Keys, "*.xml"));
        if (OperatingSystem.IsWindows()) return; // For the compiler; LinuxFact skips it there.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(app.Paths.Keys));
    }

    // ---- Rules for every request ----

    [Theory]
    [InlineData("login")]
    [InlineData("logout")]
    [InlineData("server/stop")]
    [InlineData("plan")]
    [InlineData("nothing-here")]
    public async Task Changes_need_the_page_header(string path)
    {
        var app = await App().WithFika().SignedInAsync();

        foreach (var value in new[] { null, "0" })
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/" + path)
            {
                Content = JsonContent.Create(new { password = ManagerApp.Password }),
            };
            if (value is not null) request.Headers.Add("X-Manager", value);
            var answer = await app.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Code);
            Assert.NotEqual("", answer.Message);
        }

        // What a form on another site can send.
        foreach (var type in new[] { "text/plain", "application/x-www-form-urlencoded", null })
        {
            var form = new HttpRequestMessage(HttpMethod.Post, "/api/" + path) { Content = new StringContent("{}") };
            form.Content.Headers.ContentType = type is null ? null : new MediaTypeHeaderValue(type);
            form.Headers.Add("X-Manager", "1");
            var refused = await app.SendAsync(form);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, refused.Code);
            Assert.NotEqual("", refused.Message);
        }
        Assert.DoesNotContain("stop", app.Spt.Calls);
    }

    [Theory]
    [InlineData("GET", "nothing-here", "", 404)]
    [InlineData("DELETE", "status", "", 405)]
    [InlineData("POST", "plan", "{", 400)]
    [InlineData("POST", "plan", "null", 400)]
    [InlineData("POST", "plan", "{}", 400)]
    [InlineData("POST", "plan", """{"kind":"install","modIds":null}""", 400)]
    [InlineData("POST", "plan", """{"kind":"install","modIds":[]}""", 400)]
    [InlineData("POST", "plan", """{"kind":"install","modIds":[1,2]}""", 400)]
    [InlineData("POST", "plan", """{"kind":"burn","modIds":[1]}""", 400)]
    [InlineData("POST", "plan", """{"kind":"remove","modIds":["x"]}""", 400)]
    [InlineData("POST", "apply", """{"planId":"x"}""", 400)]
    [InlineData("POST", "apply", "{}", 404)]
    public async Task Errors_have_a_plain_message(string method, string path, string body, int code)
    {
        var app = await App().WithFika().SignedInAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), "/api/" + path);
        if (body != "") request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Add("X-Manager", "1");

        var answer = await app.SendAsync(request);

        Assert.Equal(code, (int)answer.Code);
        Assert.EndsWith(".", answer.Message);
    }

    [Fact]
    public async Task Unexpected_errors_tell_nothing_about_the_server()
    {
        var app = await App().WithFika().SignedInAsync();
        app.Forge.OnSearch = _ => throw new InvalidOperationException("internal detail in " + _temp);

        var answer = await app.GetAsync("search?q=x");

        Assert.Equal(HttpStatusCode.InternalServerError, answer.Code);
        Assert.Equal("Something went wrong. See the manager's log.", answer.Message);
        Assert.Contains(app.Logs.Lines, l => l.Contains("internal detail"));
    }

    [Fact]
    public async Task Errors_are_logged_also_when_the_browser_has_left()
    {
        var app = await App().WithFika().SignedInAsync();
        using var client = app.CreateDefaultClient();
        foreach (var broken in new[] { false, true })
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Forge.OnSearch = async ct =>
            {
                using var _ = ct.Register(() => ended.TrySetResult());
                reached.TrySetResult();
                await ended.Task;
                if (broken) throw new InvalidOperationException("broken after that");
                ct.ThrowIfCancellationRequested();
            };
            using var leave = new CancellationTokenSource();
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/search?q=what-was-searched");
            request.Headers.Add("Cookie", app.Cookie);
            var asked = client.SendAsync(request, leave.Token);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await leave.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        }

        var logged = SpinWait.SpinUntil(() => app.Logs.Lines.Any(l => l.Contains("broken after that")), TimeSpan.FromSeconds(5));
        Assert.True(logged, "The error was lost.");
        // Leaving is no error.
        Assert.Single(app.Logs.Lines, l => l.Contains("A request failed."));
        Assert.DoesNotContain(app.Logs.Lines, l => l.Contains("what-was-searched"));
    }

    [Fact]
    public async Task Errors_outside_the_API_are_plain_and_have_the_security_headers()
    {
        var app = App().WithFika();
        File.WriteAllText(app.Paths.Pack, "a file where the pack's folder should be");

        var answer = await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/pack/some-code"));

        Assert.Equal(HttpStatusCode.InternalServerError, answer.Code);
        // Whoever asks is not signed in, so this says nothing about the server.
        Assert.Equal("Something went wrong. See the manager's log.", await answer.Response.Content.ReadAsStringAsync());
        Assert.Equal("text/plain", answer.Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", answer.Response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.NotEmpty(answer.Response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains(app.Logs.Lines, l => l.Contains("A request failed."));
        Assert.DoesNotContain(app.Logs.Lines, l => l.Contains("some-code"));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/app.js")]
    [InlineData("/layout.js")]
    [InlineData("/svm.js")]
    [InlineData("/lib/gridstack.js")]
    [InlineData("/style.css")]
    public async Task Page_is_asked_for_again_after_an_update(string path)
    {
        var answer = await App().WithFika().SendAsync(new HttpRequestMessage(HttpMethod.Get, path));

        Assert.Equal(HttpStatusCode.OK, answer.Code);
        Assert.Equal("no-cache", answer.Response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Large_requests_are_refused()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/login")
        {
            Content = new StringContent($"{{\"password\":\"{new string('x', 17 * 1024)}\"}}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Manager", "1");

        var answer = await App().WithFika().SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, answer.Code);
        Assert.NotEqual("", answer.Message);
    }

    [Fact]
    public async Task Large_requests_without_a_length_are_refused()
    {
        // The real web server, because the test server knows no limits.
        var app = App().WithFika();
        app.UseKestrel(0);
        app.StartServer();
        using var client = app.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/login")
        {
            Content = JsonContent.Create(new { password = new string('x', 17 * 1024) }),
        };
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Add("X-Manager", "1");

        var answer = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, answer.StatusCode);
        Assert.Contains("message", await answer.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/status", true)]
    [InlineData("/api/nothing-here", true)]
    [InlineData("/pack/wrong", true)]
    [InlineData("/healthz", false)]
    [InlineData("/nothing-here", false)]
    public async Task Every_answer_has_the_security_headers(string path, bool noStore)
    {
        var app = App().WithFika();
        foreach (var signedIn in new[] { false, true })
        {
            if (signedIn) await app.SignedInAsync();
            var headers = (await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, path))).Response.Headers;

            Assert.Equal("default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'",
                headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("no-referrer", headers.GetValues("Referrer-Policy").Single());
            Assert.Equal(noStore, headers.CacheControl?.NoStore ?? false);
        }
    }

    [Fact]
    public async Task Nothing_secret_is_logged()
    {
        var app = App().WithFika(Installed(1, "One", client: "BepInEx/plugins/one.dll"));
        ClientFile(app, 1, "BepInEx/plugins/one.dll");
        await app.PostAsync("login", new { password = "a wrong password" });
        await app.SignedInAsync();
        var status = await app.StatusAsync();
        var (code, panel) = (status.GetProperty("packCode").GetString()!, status.GetProperty("panelPassword").GetString()!);
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/pack/" + code))).Code);
        app.Forge.OnSearch = _ => throw new InvalidOperationException("broken");
        await app.GetAsync("search?q=x");
        await app.PostAsync("server/restart");
        await app.PostAsync("logout");
        await app.StopHostAsync();

        Assert.NotEmpty(app.Logs.Lines);
        foreach (var secret in new[] { ManagerApp.Password, "a wrong password", code, panel, app.Cookie!.Split('=')[1] })
            Assert.DoesNotContain(app.Logs.Lines, line => line.Contains(secret));
    }
}
