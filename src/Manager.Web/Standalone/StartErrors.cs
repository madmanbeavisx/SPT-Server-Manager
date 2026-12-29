using System.Runtime.InteropServices;
using Manager.Core.Install;

namespace Manager.Web;

/// <summary>Says in the window why the program cannot run.</summary>
internal static class StartErrors
{
    /// <param name="hold">Keeps the window open until the user has read it.</param>
    public static int Explain(Func<int> run, TextWriter errors, Action hold)
    {
        try
        {
            return run();
        }
        catch (Exception e)
        {
            errors.WriteLine(e is SettingsException or InstallFailedException ? e.Message : e);
            hold();
            return 1;
        }
    }

    /// <summary>A window that Windows opened only for this program closes with it.</summary>
    public static void HoldOwnWindow()
    {
        if (!OperatingSystem.IsWindows() || Console.IsInputRedirected || GetConsoleProcessList(new uint[2], 2) != 1) return;
        Console.Error.WriteLine("\nPress a key to close this window.");
        Console.ReadKey(intercept: true);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processes, uint count);
}
