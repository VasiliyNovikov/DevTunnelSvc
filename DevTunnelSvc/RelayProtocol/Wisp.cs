using System.Buffers.Binary;
using System.Text;

namespace DevTunnelSvc.Protocol;

internal static class Wisp
{
    internal const byte Connect = 1, Data = 2, Continue = 3, Close = 4;
    internal const int Window = 8, Header = 5, StreamLimit = 12;

    internal static byte[] Packet(byte type, uint id, int length)
    {
        var bytes = new byte[length + Header];
        bytes[0] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), id);
        return bytes;
    }

    internal static byte[] Open(uint id, Uri site)
    {
        var host = Encoding.UTF8.GetBytes(site.IdnHost);
        var packet = Packet(Connect, id, host.Length + 3);
        packet[Header] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(Header + 1), checked((ushort)site.Port));
        host.CopyTo(packet, Header + 3);
        return packet;
    }
}
