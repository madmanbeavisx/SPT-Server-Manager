namespace Manager.Core.Install;

/// <param name="Step">Shown to the user.</param>
/// <param name="Done">In bytes.</param>
/// <param name="Total">In bytes, or 0 if it is not known.</param>
public sealed record InstallProgress(string Step, long Done = 0, long Total = 0);

/// <summary>SPT could not be set up. The message is for the user.</summary>
public sealed class InstallFailedException(string message, Exception? inner = null) : Exception(message, inner);
