using Manager.Core;
using Manager.Core.Headless;

namespace Manager.Tests;

public sealed class HeadlessStoreTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("headless-tests-").FullName;
    private readonly ManagerPaths _paths;
    private readonly HeadlessStore _store;

    public HeadlessStoreTests()
    {
        _paths = new ManagerPaths(Path.Combine(_temp, "spt"), Path.Combine(_temp, "data"));
        _store = new HeadlessStore(_paths);
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static HeadlessSettings Good(string name = "Raid host 1", int port = 25566) =>
        new(name, HeadlessPlaceKind.Windows, port, "10.0.0.5", StartWithSpt: true);

    private static HeadlessClient Client(int port) => new(Guid.NewGuid(), null, Good("Host " + port, port));

    [Fact]
    public void Starts_with_an_empty_list()
    {
        var list = _store.Load();
        Assert.Empty(list.Clients);
        Assert.Empty(list.SkipMods);
        Assert.Null(list.GameFolder);
    }

    [Fact]
    public void Keeps_the_list()
    {
        var client = new HeadlessClient(Guid.NewGuid(), "6b37b5b5ee4db28cb827fef0",
            new HeadlessSettings("Räid host", HeadlessPlaceKind.Windows, 25570, "play.example.org", false, 90, true, 5));
        _store.Save(new HeadlessList(@"D:\headless", @"D:\SPT5", [7, 9], [client]));

        var list = new HeadlessStore(_paths).Load();
        Assert.Equal(client, Assert.Single(list.Clients));
        Assert.Equal([7, 9], list.SkipMods);
        Assert.Equal((@"D:\headless", @"D:\SPT5"), (list.Folder, list.GameFolder));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("null")]
    [InlineData("""{"folder":null,"gameFolder":null,"skipMods":[],"clients":[null]}""")]
    public void A_broken_file_is_not_overwritten(string content)
    {
        Directory.CreateDirectory(_paths.DataDir);
        File.WriteAllText(_paths.HeadlessJson, content);
        Assert.Throws<InvalidDataException>(() => _store.Load());
        Assert.Equal(content, File.ReadAllText(_paths.HeadlessJson));
    }

    public static TheoryData<string, HeadlessSettings> Wrong => new()
    {
        { "name", Good() with { Name = "  " } },
        { "name", Good() with { Name = new string('a', 41) } },
        { "name", Good() with { Name = "a\nb" } },
        { "name", Good() with { Name = "raid HOST 9" } }, // Taken, apart from the case.
        { "port", Good() with { Port = 1023 } },
        { "port", Good() with { Port = 65536 } },
        { "port", Good() with { Port = 25599 } }, // Taken.
        { "update rate", Good() with { UpdateRate = 29 } },
        { "update rate", Good() with { UpdateRate = 121 } },
        { "memory", Good() with { CleanMinutes = 1 } },
        { "memory", Good() with { CleanMinutes = 31 } },
        { "address", Good() with { Address = "" } },
        { "address", Good() with { Address = "10.0.0 .5" } },
        { "address", Good() with { Address = "example.org/x" } },
        { "address", Good() with { Address = "https://example.org" } },
    };

    [Theory, MemberData(nameof(Wrong))]
    public void Refuses(string about, HeadlessSettings settings)
    {
        var other = new HeadlessClient(Guid.NewGuid(), null, Good("Raid host 9", 25599));
        var error = Assert.Throws<HeadlessRefusedException>(() => HeadlessRules.Check(settings, [other]));
        Assert.Contains(about, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("play.example.org")]
    [InlineData("fd00::1")]
    public void Accepts(string address) => HeadlessRules.Check(Good() with { Address = address }, [Client(25567)]);

    [Fact]
    public void Next_port_skips_used_ones() =>
        Assert.Equal(25569, HeadlessRules.NextPort([Client(25566), Client(25567)], port => port != 25568));
}
