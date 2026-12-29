namespace Manager.Core.Install;

/// <summary>Whole folders on one drive.</summary>
internal static class Folders
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Renames a folder. On Windows a virus scanner may hold a new file for a moment, so it is tried for a while.</summary>
    public static async Task MoveAsync(string from, string to, TimeSpan? patience = null)
    {
        var end = DateTime.UtcNow + (patience ?? Patience);
        while (true)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && DateTime.UtcNow < end
                && Directory.Exists(from) && !Directory.Exists(to))
            {
                await Task.Delay(250);
            }
        }
    }

    /// <summary>Does something that may be tried again, for as long as a file is held.</summary>
    public static async Task PatientlyAsync(Action act)
    {
        var end = DateTime.UtcNow + Patience;
        while (true)
        {
            try
            {
                act();
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && DateTime.UtcNow < end)
            {
                await Task.Delay(250);
            }
        }
    }

    public static void Delete(string folder)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    public static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var folder in Directory.EnumerateDirectories(from)) Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
    }
}
