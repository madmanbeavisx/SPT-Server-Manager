namespace Manager.Core;

/// <summary>Where SPT and the manager keep their files.</summary>
public record ManagerPaths(string SptDir, string DataDir)
{
    /// <summary>
    /// A BepInEx folder with the client mods, for server mods that send them to players. Null for none.
    /// Whatever else is in it gets deleted, so it is never guessed from another path.
    /// </summary>
    public string? ServedClient { get; init; }

    public string UserMods => Path.Combine(SptDir, "user", "mods");
    public string Profiles => Path.Combine(SptDir, "user", "profiles");
    public string Downloads => Path.Combine(DataDir, "downloads");

    /// <summary>Uploaded archives that wait to be installed.</summary>
    public string Uploads => Path.Combine(DataDir, "uploads");

    /// <summary>Uploaded archives that belong to the queue, and the queue itself.</summary>
    public string Queue => Path.Combine(DataDir, "queue");
    public string QueueJson => Path.Combine(DataDir, "queue.json");

    /// <summary>The headless clients of the panel.</summary>
    public string HeadlessJson => Path.Combine(DataDir, "headless.json");

    /// <summary>Where archives are unpacked before their files are put in place.</summary>
    public string Staging => Path.Combine(DataDir, "staging");

    public string Backups => Path.Combine(DataDir, "backups");
    public string ModsJson => Path.Combine(DataDir, "mods.json");
    public string ChangeJson => Path.Combine(DataDir, "change.json");
    public string Client => Path.Combine(DataDir, "client");

    /// <summary>The SPT version that last ran with these mods.</summary>
    public string LastSpt => Path.Combine(DataDir, "last-spt.txt");

    /// <summary>The copy that a change of client files only is undone from.</summary>
    public string ClientUndo => Path.Combine(DataDir, "client-undo");

    /// <summary>For each file edited on the page, what it was before.</summary>
    public string Edits => Path.Combine(DataDir, "edits");

    /// <summary>Settings of client mods for all players, and what is chosen about them.</summary>
    public string ClientSettings => Path.Combine(DataDir, "client-settings");

    /// <summary>SVM's own English texts, from its author's project.</summary>
    public string SvmEnglish => Path.Combine(DataDir, "svm-english.xaml");

    /// <summary>The player pack and what belongs to it.</summary>
    public string Pack => Path.Combine(DataDir, "pack");

    /// <summary>What sign-in cookies are made with. For the manager's user only.</summary>
    public string Keys => Path.Combine(DataDir, "keys");

    public string ClientFiles(int modId) => Path.Combine(Client, modId.ToString());
}
