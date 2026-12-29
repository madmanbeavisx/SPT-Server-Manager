using System.IO.Compression;
using Manager.Core.Archives;

namespace Manager.Tests;

public sealed class ArchiveTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("archive-tests-").FullName;
    private readonly ModArchive _archives = new([new ZipArchiveReader(), new SevenZipArchiveReader()]);

    private string ServerDir => Path.Combine(_temp, "server");
    private string ClientDir => Path.Combine(_temp, "client");

    public void Dispose() => Directory.Delete(_temp, true);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private string Zip(params string[] entries) =>
        Zip(entries.Select(e => (e, "content of " + e, 0)).ToArray());

    private string Zip(params (string Name, string Content, int Attributes)[] entries)
    {
        var file = Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var (name, content, attributes) in entries)
        {
            var entry = zip.CreateEntry(name);
            entry.ExternalAttributes = attributes;
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
        return file;
    }

    private string Refusal(string file) =>
        Assert.Throws<ModRefusedException>(() => _archives.Inspect(file)).Message;

    [Fact]
    public void Zip_and_7z_split_server_and_client_files()
    {
        var zip = Zip(
            ("SPT_Runtime/user/mods/a/a.dll", "server a", 0),
            ("user/mods/b/b.dll", "server b", 0),
            ("BepInEx/plugins/c.dll", "client c", 0),
            ("readme.txt", "hello", 0),
            ("SPT_Runtime/BepInEx/plugins/d.dll", "not a client path", 0));

        foreach (var file in new[] { zip, Fixture("mods.7z") })
        {
            var layout = _archives.Inspect(file);

            Assert.Equal(["a/a.dll", "b/b.dll"], layout.Server.Values.Order());
            Assert.Equal(["BepInEx/plugins/c.dll"], layout.Client.Values);

            var server = Path.Combine(_temp, Path.GetExtension(file), "server");
            var client = Path.Combine(_temp, Path.GetExtension(file), "client");
            _archives.Extract(file, layout, server, client);

            Assert.Equal("server a", File.ReadAllText(Path.Combine(server, "a", "a.dll")));
            Assert.Equal("server b", File.ReadAllText(Path.Combine(server, "b", "b.dll")));
            Assert.Equal("client c", File.ReadAllText(Path.Combine(client, "BepInEx", "plugins", "c.dll")));
            Assert.Equal(3, Directory.GetFiles(Path.Combine(_temp, Path.GetExtension(file)), "*", SearchOption.AllDirectories).Length);
        }
    }

    [Fact]
    public void Backslashes_and_case_are_normalised()
    {
        var layout = _archives.Inspect(Zip(@"bepinex\Plugins\x.dll", @"User\Mods\a\a.dll"));

        Assert.Equal(["BepInEx/Plugins/x.dll"], layout.Client.Values);
        Assert.Equal(["a/a.dll"], layout.Server.Values);
    }

    [Theory]
    [InlineData("MyMod/BepInEx/plugins/x.dll", "BepInEx/plugins/x.dll")]
    [InlineData("BepInEx/plugins/x.dll", "BepInEx/plugins/x.dll")]
    public void One_wrapping_folder_is_ignored(string entry, string expected)
    {
        Assert.Equal([expected], _archives.Inspect(Zip(entry)).Client.Values);
    }

    [Theory]
    [InlineData("A/B/BepInEx/plugins/x.dll")]
    [InlineData("MyMod/BepInEx/plugins/x.dll|readme.txt")]
    public void Only_a_single_shared_wrapping_folder_is_ignored(string entries)
    {
        Assert.Equal("This archive has no mod files in user/mods or BepInEx.", Refusal(Zip(entries.Split('|'))));
    }

    [Theory]
    [InlineData("user/mods/../../x")]
    [InlineData("/etc/x")]
    [InlineData("C:/x")]
    [InlineData("BepInEx/../../x")]
    [InlineData(@"BepInEx\..\..\x")]
    [InlineData("BepInEx/.. /x")]
    public void Escaping_paths_are_refused(string entry)
    {
        // A good file alongside, so the refusal is about the bad path.
        Assert.Equal("This archive has an unsafe file path.", Refusal(Zip("BepInEx/plugins/ok.dll", entry)));
    }

    [Theory]
    [InlineData("BepInEx/../../x.dll", "")]
    [InlineData("", "../x.dll")]
    [InlineData("", "a/../../x.dll")]
    [InlineData("plugins/x.dll", "")]
    public void Extract_refuses_a_layout_that_leaves_its_folder(string client, string server)
    {
        var file = Zip("entry");
        var target = new Dictionary<string, string> { ["entry"] = client + server };
        var none = new Dictionary<string, string>();
        var layout = client.Length > 0 ? new ModLayout(none, target) : new ModLayout(target, none);

        Assert.Throws<ModRefusedException>(() => _archives.Extract(file, layout, ServerDir, ClientDir));
        Assert.False(File.Exists(Path.Combine(_temp, "x.dll")));
    }

    [Fact]
    public void Links_are_refused()
    {
        const int symlink = unchecked((int)0xA1FF0000);
        var zip = Zip(("BepInEx/plugins/x.dll", "/etc/passwd", symlink));

        Assert.Equal("This archive contains a link.", Refusal(zip));
        Assert.Equal("This archive contains a link.", Refusal(Fixture("link.7z")));
    }

    [Fact]
    public void Too_large_is_refused()
    {
        var listed = new ModArchive([new ListedReader(
            new ArchiveEntry("BepInEx/a", 2147483648, false),
            new ArchiveEntry("BepInEx/b", 1, false))]);

        var error = Assert.Throws<ModRefusedException>(() => listed.Inspect(Zip("x")));

        Assert.Equal("This archive is over 2 GB unpacked.", error.Message);
        var exact = new ModArchive([new ListedReader(new ArchiveEntry("BepInEx/a", 2147483648, false))]);
        Assert.Single(exact.Inspect(Zip("x")).Client);
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("7z")]
    public void Extraction_counts_real_bytes_and_stops_at_the_limit(string kind)
    {
        // Each file is 8 bytes; the three together pass a limit of 20.
        IArchiveReader reader = kind == "zip" ? new ZipArchiveReader(20) : new SevenZipArchiveReader(20);
        var file = kind == "zip"
            ? Zip(("user/mods/a/a.dll", "server a", 0), ("user/mods/b/b.dll", "server b", 0), ("BepInEx/c.dll", "client c", 0))
            : Fixture("mods.7z");
        var archives = new ModArchive([reader]);
        var layout = archives.Inspect(file);

        var error = Assert.Throws<ModRefusedException>(() => archives.Extract(file, layout, ServerDir, ClientDir));

        Assert.Equal("This archive is over 2 GB unpacked.", error.Message);
        var written = Directory.GetFiles(_temp, "*.dll", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        Assert.True(written <= 20, $"wrote {written} bytes");
    }

    [Fact]
    public void File_directly_in_user_mods_is_refused()
    {
        Assert.Equal("This archive has a file directly in user/mods.", Refusal(Zip("user/mods/a.dll")));
    }

    [Theory]
    [InlineData("BepInEx/plugins/x.dll", "bepinex/Plugins/X.dll")]
    [InlineData("SPT_Runtime/user/mods/a/a.dll", "user/mods/a/a.dll")]
    public void Two_files_with_one_target_are_refused(string first, string second)
    {
        Assert.Equal("This archive has the same file twice.", Refusal(Zip(first, second)));
    }

    [Theory]
    [InlineData("user/mods/a/x", "SPT_Runtime/user/mods/a/x/y.dll")]
    [InlineData("BepInEx/plugins/x/y.dll", "BepInEx/plugins/x")]
    [InlineData("BepInEx/Plugins/X", "BepInEx/plugins/x/deep/y.dll")]
    public void A_path_that_is_both_a_file_and_a_folder_is_refused(string first, string second)
    {
        Assert.Equal("This archive has a path that is both a file and a folder.", Refusal(Zip(first, second)));
    }

    [Fact]
    public void No_mod_files_is_refused()
    {
        Assert.Equal("This archive has no mod files in user/mods or BepInEx.", Refusal(Zip("setup.exe")));
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>Not found</body></html>")]
    [InlineData("")]
    public void Not_an_archive_is_refused(string content)
    {
        var file = Path.Combine(_temp, "page.zip");
        File.WriteAllText(file, content);

        Assert.Equal("This file is not a zip or 7z file.", Refusal(file));
    }

    [Theory]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4, 5, 6 })]
    [InlineData(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 1, 2, 3, 4 })]
    public void Damaged_archive_is_refused(byte[] content)
    {
        var file = Path.Combine(_temp, "damaged");
        File.WriteAllBytes(file, content);

        Assert.Equal("This archive is damaged.", Refusal(file));
    }

    [Theory]
    [InlineData("password.zip")]
    [InlineData("password-old.zip")]
    [InlineData("password.7z")]
    [InlineData("password-names.7z")]
    public void Password_protected_archive_is_refused_as_such(string name)
    {
        Assert.Equal("This archive is protected with a password.", Refusal(Fixture(name)));
    }

    /// <summary>Stands in for an archive whose listed sizes are too big to build for real.</summary>
    private sealed class ListedReader(params ArchiveEntry[] entries) : IArchiveReader
    {
        public bool CanRead(ReadOnlySpan<byte> header) => true;
        public IReadOnlyList<ArchiveEntry> List(string file) => entries;
        public void Extract(string file, IReadOnlyDictionary<string, string> entryToTarget, Action<int>? written = null) =>
            throw new NotSupportedException();
    }
}
