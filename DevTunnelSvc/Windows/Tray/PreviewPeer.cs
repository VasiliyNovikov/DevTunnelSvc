using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace DevTunnelSvc.Platform;

// Chromium's SOCKS client has no authentication option. Only accept connections
// from a process in this tab's private WebView2 environment, not other local apps.
internal static partial class PreviewPeer
{
    internal static int Owner(Socket accepted)
    {
        var peer = (IPEndPoint)accepted.RemoteEndPoint!;
        var listener = (IPEndPoint)accepted.LocalEndPoint!;
        var table = Snapshot();
        var rows = MemoryMarshal.Cast<byte, TcpRow>(table.AsSpan(sizeof(int)));
        foreach (var row in rows[..BitConverter.ToInt32(table)])
            if (row.Matches(peer, listener)) return row.ProcessId;
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct TcpRow(int State, int LocalAddress, int LocalPort, int RemoteAddress, int RemotePort,
        int ProcessId, int OffloadState)
    {
        internal bool Matches(IPEndPoint peer, IPEndPoint listener) => State == 5 &&
            Matches(peer, LocalAddress, LocalPort) && Matches(listener, RemoteAddress, RemotePort);

        private static bool Matches(IPEndPoint endpoint, int address, int port) =>
            address == BitConverter.ToInt32(endpoint.Address.GetAddressBytes()) &&
            (ushort)IPAddress.NetworkToHostOrder((short)port) == endpoint.Port;
    }

    private static unsafe byte[] Snapshot()
    {
        const uint insufficientBuffer = 122;
        uint size = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var bytes = new byte[size];
            uint result;
            fixed (byte* data = bytes) result = GetTcpTable2(data, ref size, 0);
            if (result == 0) return bytes;
            if (result != insufficientBuffer) throw new Win32Exception((int)result);
        }
        throw new IOException("Unable to identify the preview connection.");
    }

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial uint GetTcpTable2(byte* table, ref uint size, int order);
}
