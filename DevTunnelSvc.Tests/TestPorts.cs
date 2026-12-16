using System.Net;
using System.Net.Sockets;

namespace DevTunnelSvc.Tests;

internal sealed class TestPorts : IDisposable
{
    private readonly List<Socket> leases = [];

    internal int Reserve()
    {
        // Stay below the default Windows and Linux ephemeral ranges used by other binds to port 0.
        for (var attempt = 1; ; attempt++)
        {
            try { return Reserve(Random.Shared.Next(16_384, 32_768)); }
            catch (SocketException ex) when (attempt < 32 && ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { }
        }
    }

    internal int Reserve(int port)
    {
        // Claim the matching UDP port first. Other test processes cannot even probe this TCP
        // port while the real listener is starting, restarting, or deliberately absent.
        var endpoint = new IPEndPoint(IPAddress.Loopback, port);
        var lease = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        try
        {
            lease.Bind(endpoint);
            using var probe = new TcpListener(endpoint) { ExclusiveAddressUse = true };
            probe.Start();
            leases.Add(lease);
            return port;
        }
        catch { lease.Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var lease in leases) lease.Dispose();
        leases.Clear();
    }
}
