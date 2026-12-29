using System.Diagnostics;
using Manager.Core.Server;

namespace Manager.Tests;

/// <summary>Runs a real program in SPT's place, in the way of the system the tests are on.</summary>
public sealed class SptControlTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("spt-control-").FullName;
    private readonly LogBuffer _log = new();
    private readonly List<ILaunchedProcess> _started = [];

    public void Dispose()
    {
        foreach (var process in _started) process.Kill();
        for (var tries = 0; ; tries++) // Windows needs a moment to let go of an ended program's files.
            try
            {
                Directory.Delete(_temp, true);
                return;
            }
            catch (Exception e) when (tries < 50 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
    }

    private string Data => Path.Combine(_temp, "data");

    private string Spt(string name = "spt", string behaviour = "")
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var built = Path.Combine(AppContext.BaseDirectory, "../../../../fake-spt/bin", configuration, "net10.0");
        foreach (var file in Directory.GetFiles(built)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(folder, "behaviour"), behaviour);
        return folder;
    }

    private ISptControl Control(string spt) => new RememberedSptControl(
        SptControls.ForThisSystem(new SptProgram(spt, null), Self, _log), new RunningSpt(Data));

    private static OwnProgram Self => new(
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Manager.Web.exe" : "Manager.Web"), []);

    private async Task<ILaunchedProcess> StartAsync(ISptControl control)
    {
        var process = control.Start();
        _started.Add(process);
        var ready = new TaskCompletionSource();
        _ = process.ReadOutputAsync(line =>
        {
            if (line.Contains("is ready: äöü")) ready.TrySetResult();
        });
        await Soon(ready.Task);
        return process;
    }

    private static Task Soon(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10));
    private static Task<T> Soon<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData("spt")]
    [InlineData("Zoë SPT Server")]
    public async Task Asking_to_stop_lets_it_save(string name)
    {
        var spt = Spt(name);
        var control = Control(spt);
        var process = await StartAsync(control);

        await Soon(control.AskToStopAsync(default));

        Assert.Equal(0, await Soon(process.Exited));
        Assert.True(File.Exists(Path.Combine(spt, "saved.txt")), string.Join('\n', _log.Lines));
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task Kill_ends_it_and_what_it_started()
    {
        var spt = Spt(behaviour: "ignore child");
        var control = Control(spt);
        var process = await StartAsync(control);
        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(spt, "child.txt"))));

        await Soon(control.AskToStopAsync(default));
        await Assert.ThrowsAsync<TimeoutException>(() => process.Exited.WaitAsync(TimeSpan.FromSeconds(1)));
        await Soon(control.KillAsync(default));

        await Soon(process.Exited);
        await Soon(child.WaitForExitAsync());
        Assert.False(File.Exists(Path.Combine(spt, "saved.txt")));
    }

    [Fact]
    public async Task What_it_started_ends_with_it()
    {
        var spt = Spt(behaviour: "child");
        var control = Control(spt);
        await StartAsync(control);
        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(spt, "child.txt"))));

        await Soon(control.AskToStopAsync(default));

        await Soon(child.WaitForExitAsync());
    }

    [Fact]
    public async Task SPT_left_by_a_crash_is_found_and_can_be_stopped()
    {
        var spt = Spt();
        var process = await StartAsync(Control(spt));

        var next = Control(spt); // As after a crash: it knows nothing but the file.
        var leftover = next.FindLeftover();

        Assert.Equal(process.Id, leftover!.Id);
        await Soon(next.AskToStopAsync(default));
        await Soon(leftover.Exited);
        Assert.True(File.Exists(Path.Combine(spt, "saved.txt")), string.Join('\n', _log.Lines));
        await Soon(process.Exited);
        Assert.Null(Control(spt).FindLeftover());
    }

    [Fact]
    public async Task Another_program_with_the_same_number_is_not_SPT()
    {
        var spt = Spt();
        await StartAsync(Control(spt));
        var file = Path.Combine(Data, "spt-process.json");
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        saved["started"] = DateTimeOffset.UtcNow.AddHours(-1);
        File.WriteAllText(file, saved.ToJsonString());

        Assert.Null(Control(spt).FindLeftover());
    }

    [Fact]
    public void A_damaged_note_about_SPT_is_ignored()
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "spt-process.json"), "{ broken");

        Assert.Null(Control(Spt()).FindLeftover());
    }

    [Fact]
    public async Task The_managers_own_settings_are_not_passed_on()
    {
        string[] own = ["MANAGER_PASSWORD", "ASPNETCORE_TEST", "DOTNET_TEST"];
        foreach (var name in own) Environment.SetEnvironmentVariable(name, "secret");
        try
        {
            var spt = Spt();
            await StartAsync(Control(spt));
            Assert.DoesNotContain(File.ReadAllLines(Path.Combine(spt, "environment.txt")), line => own.Any(line.StartsWith));
        }
        finally
        {
            foreach (var name in own) Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void A_missing_SPT_is_said()
    {
        var error = Assert.ThrowsAny<IOException>(() => Control(Path.Combine(_temp, "nothing")).Start());
        Assert.Contains("SPT.Server", error.Message);
    }
}
