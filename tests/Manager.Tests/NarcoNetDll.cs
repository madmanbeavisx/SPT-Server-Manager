using System.Text;

namespace Manager.Tests;

/// <summary>Stands in for NarcoNet's server mod. Built by tests/fake-narconet as version 2.2.0.</summary>
internal static class NarcoNetDll
{
    private const string Name = "NarcoNet.Server.dll", Built = "2.2.0";

    /// <summary>Puts it in a mod folder. Another version has to be as long as the built one.</summary>
    public static void Put(string folder, string version = Built)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, Name), Bytes(version));
    }

    public static byte[] Bytes(string version = Built)
    {
        Assert.Equal(Built.Length, version.Length);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "../../../../fake-narconet/bin", configuration, "net10.0", Name));
        // Windows reads one of these, and Linux the other.
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode }) Replace(bytes, encoding.GetBytes(Built), encoding.GetBytes(version));
        return bytes;
    }

    private static void Replace(byte[] bytes, byte[] old, byte[] now)
    {
        for (var at = bytes.AsSpan().IndexOf(old); at >= 0; )
        {
            now.CopyTo(bytes, at);
            var next = bytes.AsSpan(at + old.Length).IndexOf(old);
            at = next < 0 ? -1 : at + old.Length + next;
        }
    }
}
