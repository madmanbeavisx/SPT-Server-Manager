using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Manager.Core.Archives;
using Manager.Core.Install;
using Manager.Core.Updates;

namespace Manager.Tests;

public sealed class SptInstallTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("install-").FullName;

    public void Dispose() => Directory.Delete(_temp, true);

    private string Spt => Path.Combine(_temp, "spt");
    private string Data => Path.Combine(_temp, "data");

    [Fact]
    public void SPTs_archive_may_need_a_larger_window_than_a_mods()
    {
        var target = Path.Combine(_temp, "large-window");
        Directory.CreateDirectory(target);
        var before = SharpCompress.Common.DictionarySizeLimits.Lzma2;

        new SptUnpacker(new SevenZipArchiveReader(SptUnpacker.MaxBytes))
            .Unpack(Path.Combine(AppContext.BaseDirectory, "Fixtures", "spt-large-window.7z"), target, _ => { }, default);

        // The end of the file repeats its start, 70 MB earlier.
        var bytes = File.ReadAllBytes(Path.Combine(target, "SPT_Data", "far.bin"));
        Assert.Equal(bytes[..32768], bytes[^32768..]);
        Assert.Equal(before, SharpCompress.Common.DictionarySizeLimits.Lzma2);
    }

    [Fact]
    public async Task A_new_SPT_is_put_in_place()
    {
        var seen = new List<InstallProgress>();
        await New(new FakeSptFile()).SetUpAsync(seen.Add, default);

        Assert.Equal("5.0.1", Manager.Core.Server.SptVersions.Installed(Spt));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Spt, "SPT_Data/configs/core.json")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Data, "original-configs/core.json")));
        Assert.False(Directory.Exists(Spt + ".new"));
        Assert.Empty(Directory.EnumerateFiles(Data, "*.7z", SearchOption.AllDirectories));
        Assert.Contains(seen, p => p.Step == "Downloading SPT" && p.Done == p.Total && p.Total > 0);
        Assert.Contains(seen, p => p.Step == "Unpacking SPT" && p.Done == p.Total && p.Total > 0);
    }

    [Fact]
    public async Task Only_the_server_is_unpacked()
    {
        await New(new FakeSptFile(("BepInEx/core/x.dll", "game"), ("winhttp.dll", "game"))).SetUpAsync(_ => { }, default);

        Assert.False(Directory.Exists(Path.Combine(Spt, "BepInEx")));
        Assert.DoesNotContain(Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories), f => File.ReadAllText(f) == "game");
    }

    [Theory]
    [InlineData("SPT_Runtime/../../evil.txt")]
    [InlineData("SPT_Runtime/C:/evil.txt")]
    public async Task Paths_that_leave_the_folder_are_refused(string path)
    {
        await Assert.ThrowsAsync<ModRefusedException>(() => New(new FakeSptFile((path, "evil"))).SetUpAsync(_ => { }, default));
        AssertNothingLeft();
    }

    [Theory]
    [InlineData("404", "no longer offered. Get a newer version of this panel")]
    [InlineData("500", "could not be downloaded")]
    [InlineData("short", "could not be downloaded")]
    [InlineData("long", "not the file")]
    [InlineData("changed", "not the file")]
    [InlineData("no server", "does not contain")]
    public async Task A_bad_download_leaves_nothing_and_can_be_tried_again(string trouble, string says)
    {
        var file = new FakeSptFile { Trouble = trouble };
        var spt = New(file);

        var error = await Assert.ThrowsAsync<InstallFailedException>(() => spt.SetUpAsync(_ => { }, default));

        Assert.Contains(says, error.Message);
        AssertNothingLeft();
        if (trouble == "no server") return; // That is another file.
        file.Trouble = null;
        await spt.SetUpAsync(_ => { }, default);
        Assert.True(spt.IsThere);
    }

    [Fact]
    public async Task What_a_stop_in_the_middle_left_is_replaced()
    {
        Directory.CreateDirectory(Spt + ".new");
        File.WriteAllText(Path.Combine(Spt + ".new", "half.txt"), "half");

        await New(new FakeSptFile()).SetUpAsync(_ => { }, default);

        Assert.False(File.Exists(Path.Combine(Spt, "half.txt")));
        Assert.False(Directory.Exists(Spt + ".new"));
    }

    [Fact]
    public async Task An_SPT_that_is_there_already_is_kept_with_its_profiles()
    {
        var file = new FakeSptFile();
        await New(file).SetUpAsync(_ => { }, default);
        Directory.CreateDirectory(Path.Combine(Spt, "user/profiles"));
        File.WriteAllText(Path.Combine(Spt, "user/profiles/a.json"), "mine");
        file.Trouble = "500";

        await New(file).SetUpAsync(_ => { }, default);

        Assert.Equal("mine", File.ReadAllText(Path.Combine(Spt, "user/profiles/a.json")));
    }

    [Fact]
    public async Task A_folder_with_something_else_in_it_is_never_replaced()
    {
        Directory.CreateDirectory(Spt);
        File.WriteAllText(Path.Combine(Spt, "photo.jpg"), "mine");

        var error = await Assert.ThrowsAsync<InstallFailedException>(() => New(new FakeSptFile()).SetUpAsync(_ => { }, default));

        Assert.Contains("something else", error.Message);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Spt, "photo.jpg")));
    }

    [Fact]
    public async Task Too_little_space_is_told_with_both_numbers()
    {
        var spt = new NewSpt(Spt, Data, new FakeSptFile().Source(Data), _ => 1_500_000_000);
        var error = await Assert.ThrowsAsync<InstallFailedException>(() => spt.SetUpAsync(_ => { }, default));
        Assert.Contains("4 GB", error.Message);
        Assert.Contains("1.4 GB", error.Message);
        AssertNothingLeft();
    }

    [Fact]
    public async Task It_can_be_stopped()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New(new FakeSptFile())
            .SetUpAsync(p => { if (p.Step == "Unpacking SPT") stop.Cancel(); }, stop.Token));
        AssertNothingLeft();
    }

    private NewSpt New(FakeSptFile file) => new(Spt, Data, file.Source(Data), _ => long.MaxValue);

    private void AssertNothingLeft()
    {
        Assert.False(Directory.Exists(Spt));
        Assert.False(Directory.Exists(Spt + ".new"));
        Assert.Empty(Directory.Exists(Data) ? Directory.EnumerateFiles(Data, "*", SearchOption.AllDirectories) : []);
    }
}

/// <summary>SPT's release file on GitHub. It is a zip, which is easier to make.</summary>
internal sealed class FakeSptFile : HttpMessageHandler
{
    private readonly byte[] _content;

    public string? Trouble { get; set; }
    public int Requests { get; private set; }

    /// <summary>Holds the answer back.</summary>
    public Task Ready { get; set; } = Task.CompletedTask;

    public FakeSptFile(params (string Path, string Text)[] more) : this("5.0.1", more) { }

    public FakeSptFile(string version, params (string Path, string Text)[] more)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create))
            foreach (var (path, text) in new[]
                {
                    ("SPT_Runtime/SPT.Server.exe", "windows"), ("SPT_Runtime/SPT.Server.Linux", "linux"),
                    ("SPT_Runtime/SPT.Server.deps.json", $$$"""{"libraries":{"SPT.Server/{{{version}}}-RELEASE":{} } }"""),
                    ("SPT_Runtime/SPT_Data/configs/core.json", "{}"), ("SPT_Runtime/SPT_Data/configs/http.json", "{}"),
                }.Concat(more))
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(text);
            }
        _content = memory.ToArray();
        Version = version;
    }

    public string Version { get; }

    public SptSource Source(string dataDir)
    {
        var content = Trouble == "no server" ? Other() : _content;
        var file = new SptFile("https://github.test/spt.7z", content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
        return new SptSource(file, new SptDownload(new HttpClient(this)), new SptUnpacker(new ZipArchiveReader()), dataDir);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        await Ready.WaitAsync(ct);
        if (Trouble is "404" or "500") return new HttpResponseMessage((HttpStatusCode)int.Parse(Trouble));
        byte[] content = Trouble switch
        {
            "short" => _content[..^10],
            "long" => [.. _content, 1],
            "changed" => [.. _content[..^1], (byte)(_content[^1] ^ 1)],
            "no server" => Other(),
            _ => _content,
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
    }

    private static byte[] Other()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create)) zip.CreateEntry("BepInEx/x.dll").Open().Dispose();
        return memory.ToArray();
    }
}
