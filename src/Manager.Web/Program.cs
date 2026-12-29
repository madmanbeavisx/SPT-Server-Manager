using Manager.Core.Server;
using Manager.Web;

if (args is [BreakSender.Argument, var processId]) return BreakSender.Run(processId);
if (args is [UpdaterProgram.Argument]) return await UpdaterProgram.RunAsync();
return StartErrors.Explain(
    () => StandaloneHome.Find() is { } home ? StandaloneProgram.Run(args, home) : ManagerApplication.Run(args, home: null, port: 8080),
    Console.Error, StartErrors.HoldOwnWindow);
