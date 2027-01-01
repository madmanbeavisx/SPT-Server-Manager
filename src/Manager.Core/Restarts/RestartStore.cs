namespace Manager.Core.Restarts;

public sealed class RestartStore(ManagerPaths paths)
    : JsonFile<RestartSchedule>(Path.Combine(paths.DataDir, "restarts.json"), "The schedule of restarts", RestartSchedule.None);
