using System.Net.NetworkInformation;

namespace Manager.Core.Server;

/// <summary>Keeps SPT from starting while another program has its port, which may be a second SPT on the same profiles.</summary>
public sealed class FreePort(int port) : IServerSettings
{
    public void Apply()
    {
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(taken => taken.Port == port))
            throw new IOException($"Port {port} is in use by another program, maybe an SPT server that was started by hand. Close it first.");
    }

    public void Capture() { }
}
