namespace Manager.Core.Archives;

/// <summary>Counts the bytes really written, because an archive can lie about its sizes.</summary>
internal sealed class ByteBudget(long left, Action<int>? written = null)
{
    public void Write(Stream from, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var to = File.Create(target);
        var buffer = new byte[81920];
        int read;
        while ((read = from.Read(buffer)) > 0)
        {
            if (read > left) throw new ModRefusedException(ModArchive.TooLarge);
            left -= read;
            to.Write(buffer, 0, read);
            written?.Invoke(read);
        }
    }
}
