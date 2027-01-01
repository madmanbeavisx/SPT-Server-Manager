using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;

// The file "behaviour" in the working folder says what this does: "ignore" being asked to stop, or start a "child".
if (args is ["child"])
{
    Thread.Sleep(Timeout.Infinite);
    return 0;
}
var behaviour = File.Exists("behaviour") ? File.ReadAllText("behaviour") : "";
File.WriteAllLines("environment.txt", Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(e => $"{e.Key}={e.Value}"));

if (behaviour.Contains("arguments")) File.WriteAllLines("arguments.txt", args);

Console.OutputEncoding = System.Text.Encoding.UTF8; // As SPT does.
var asked = new ManualResetEventSlim();
void OnSignal(PosixSignalContext context)
{
    context.Cancel = true;
    if (!behaviour.Contains("ignore")) asked.Set();
}
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, OnSignal); // Ctrl+Break on Windows.

if (behaviour.Contains("child"))
    File.WriteAllText("child.txt", Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["child"]) { UseShellExecute = false })!.Id.ToString());
Console.WriteLine("The fake SPT is ready: äöü");
asked.Wait();
File.WriteAllText("saved.txt", "saved");
Console.WriteLine("Saved.");
return 0;
