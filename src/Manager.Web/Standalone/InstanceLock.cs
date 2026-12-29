namespace Manager.Web;

/// <summary>Held while a manager uses a data folder. The system lets go of it when the program ends, however that is.</summary>
internal static class InstanceLock
{
    public static IDisposable Take(string dataDir)
    {
        PrivateFolder.Create(dataDir);
        try
        {
            return new FileStream(Path.Combine(dataDir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new SettingsException("The manager is already running in this folder. Close it first.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new SettingsException($"The manager may not write to {dataDir}. Start it as the user who set it up.");
        }
    }
}
