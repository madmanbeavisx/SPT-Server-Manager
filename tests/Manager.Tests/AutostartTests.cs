using Manager.Core.Server;
using Manager.Web;

namespace Manager.Tests;

public sealed class AutostartTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("autostart-").FullName;
    private readonly FakeSystem _system = new();

    public void Dispose() => Directory.Delete(_temp, true);

    /// <summary>Remembers what was asked, and which services and rights there are then.</summary>
    private sealed class FakeSystem : ISystemCommands
    {
        public List<string> Calls { get; } = [];
        public HashSet<string> Exists { get; } = [];
        public string? Fails { get; set; }
        public string? Unit { get; private set; }

        public Task<int> RunAsync(string program, params string[] args)
        {
            var call = string.Join(' ', [program, .. args]);
            Calls.Add(call);
            if (Fails is not null && call.Contains(Fails)) return Task.FromResult(5);
            if (call.StartsWith("sc.exe create")) Exists.Add("service");
            if (call.StartsWith("sc.exe delete")) Exists.Remove("service");
            if (call.Contains("/grant")) Exists.Add("rights " + args[0]);
            if (call.Contains("/remove")) Exists.Remove("rights " + args[0]);
            if (call.StartsWith("install"))
            {
                Unit = File.ReadAllText(args[^2]);
                Exists.Add(args[^1]);
            }
            if (call.StartsWith("rm ")) Exists.Remove(args[^1]);
            if (call.Contains("enable --now")) Exists.Add("service");
            if (call.Contains("disable --now")) Exists.Remove("service");
            return Task.FromResult(call.StartsWith("sc.exe query") && !Exists.Contains("service") ? 1060 : 0);
        }
    }

    private SystemdAutostart Linux(string file = "/home/some one/100% fun/SPT-Server-Manager") =>
        new(new OwnProgram(file, []), "someone", _temp, _system);

    private WindowsAutostart Windows(string spt = @"C:\My Games\Manager\spt") =>
        new(new OwnProgram(@"C:\My Games\Manager\SPT-Server-Manager.exe", []), @"C:\My Games\Manager", spt, _system);

    [Fact]
    public async Task The_unit_runs_the_program_as_its_user_and_gives_SPT_time_to_save()
    {
        await Linux().OnAsync();

        var lines = _system.Unit!.Split('\n');
        Assert.Contains("ExecStart=:\"/home/some one/100%% fun/SPT-Server-Manager\"", lines);
        Assert.Contains("User=someone", lines);
        Assert.Contains("KillMode=mixed", lines);
        Assert.Contains("Type=exec", lines); // Or a program that cannot be started counts as started.
        Assert.Contains("TimeoutStopSec=90", lines);
        Assert.Contains("WantedBy=multi-user.target", lines);
        Assert.Contains("systemctl enable --now spt-server-manager.service", _system.Calls);
        Assert.Empty(Directory.GetFiles(_temp));
    }

    [Fact]
    public async Task Off_removes_what_on_made_on_Linux()
    {
        await Linux().OnAsync();
        Assert.NotEmpty(_system.Exists);
        await Linux().OffAsync();
        Assert.Empty(_system.Exists);
        Assert.Equal("systemctl daemon-reload", _system.Calls[^1]);
    }

    [Theory]
    [InlineData(@"C:\My Games\Manager\spt")]
    [InlineData(@"D:\SPT")] // Taken over, so elsewhere.
    public async Task Off_removes_what_on_made_on_Windows(string spt)
    {
        await Windows(spt).OnAsync();
        Assert.Contains("service", _system.Exists);
        Assert.Contains(@"rights C:\My Games\Manager", _system.Exists);
        Assert.Equal(spt.StartsWith("D:") ? 3 : 2, _system.Exists.Count);
        await Windows(spt).OffAsync();
        Assert.Empty(_system.Exists);
    }

    [Fact]
    public async Task The_service_has_an_account_of_its_own()
    {
        await Windows().OnAsync();
        var create = Assert.Single(_system.Calls, c => c.StartsWith("sc.exe create"));
        Assert.Contains(@"obj= NT SERVICE\SPTServerManager", create);
        Assert.Contains(@"binPath= ""C:\My Games\Manager\SPT-Server-Manager.exe"" --service", create);
        Assert.True(_system.Calls.FindIndex(c => c.Contains("/grant")) < _system.Calls.FindIndex(c => c.StartsWith("sc.exe start")));
    }

    [Fact]
    public async Task On_twice_makes_it_anew()
    {
        await Windows().OnAsync();
        await Windows().OnAsync();
        Assert.Equal(2, _system.Calls.Count(c => c.StartsWith("sc.exe create")));
        Assert.Single(_system.Calls, c => c.StartsWith("sc.exe delete"));
    }

    [Fact]
    public async Task A_failure_on_the_way_leaves_nothing_behind()
    {
        _system.Fails = "sc.exe start";
        await Assert.ThrowsAsync<SettingsException>(() => Windows().OnAsync());
        Assert.Empty(_system.Exists);

        _system.Fails = "enable --now";
        await Assert.ThrowsAsync<SettingsException>(() => Linux().OnAsync());
        Assert.Empty(_system.Exists);
    }

    /// <summary>Windows itself is not there, so its calls are made by hand. It refuses a request for more time during a shutdown.</summary>
    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_computer_shutdown_waits_until_the_manager_has_closed()
    {
        var closed = false;
        using var service = new WindowsService(stop =>
        {
            stop.WaitHandle.WaitOne();
            Thread.Sleep(300);
            closed = true;
            return 0;
        }, _ => { });
        Call(service, "OnStart", [Array.Empty<string>()]);
        Call(service, "OnShutdown", []);
        Assert.True(closed);

        static void Call(object target, string name, object[] args) => target.GetType()
            .GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)!
            .Invoke(target, args);
    }

    [Fact]
    public async Task Windows_also_starts_it_again_after_it_ended_with_an_error()
    {
        await Windows().OnAsync();
        Assert.Contains("sc.exe failureflag SPTServerManager 1", _system.Calls);
    }

    private string TroubleFile => Path.Combine(_temp, "trouble.txt");

    [Fact]
    public async Task On_is_done_when_the_page_answers()
    {
        File.WriteAllText(TroubleFile, "from an earlier try");
        var asked = 0;
        await new CheckedAutostart(Linux(), () => Task.FromResult(++asked == 3), TroubleFile).OnAsync();
        Assert.Equal(3, asked);
        Assert.Contains("service", _system.Exists);
    }

    [Fact]
    public async Task A_service_that_cannot_run_is_undone_and_says_why()
    {
        Task<bool> No()
        {
            File.WriteAllText(TroubleFile, "Port 8080 is in use.");
            return Task.FromResult(false);
        }
        var error = await Assert.ThrowsAsync<SettingsException>(() => new CheckedAutostart(Windows(), No, TroubleFile).OnAsync());
        Assert.EndsWith("Port 8080 is in use.", error.Message);
        Assert.Empty(_system.Exists);
    }

    [Fact]
    public async Task A_service_that_never_answers_is_undone()
    {
        var silent = new CheckedAutostart(Linux(), () => Task.FromResult(false), TroubleFile, TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAsync<SettingsException>(silent.OnAsync);
        Assert.Empty(_system.Exists);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_keeps_the_program_from_running_is_said_and_stays_on_the_screen(bool settings)
    {
        var (errors, held) = (new StringWriter(), 0);
        var code = StartErrors.Explain(
            () => throw (settings ? new SettingsException("Do this.") : new Manager.Core.Install.InstallFailedException("Do this.")), errors, () => held++);
        Assert.Equal((1, "Do this.", 1), (code, errors.ToString().Trim(), held));
    }

    [Fact]
    public async Task Off_without_on_says_so()
    {
        Assert.Contains("not", (await Assert.ThrowsAsync<SettingsException>(() => Windows().OffAsync())).Message);
        Assert.DoesNotContain(_system.Calls, c => c.Contains("delete"));
    }
}
