namespace Manager.Core.Archives;

/// <summary>A download that must not be installed. The message is shown to the user.</summary>
public class ModRefusedException(string message) : Exception(message);
