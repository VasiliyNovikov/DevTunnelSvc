using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace DevTunnelSvc.Tests;

// These readers and frames must not share a serializer or version constant with the current implementation.
internal static class ReleasedContract
{
    internal static MemoryStream ControlFrame(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var frame = new byte[sizeof(int) + bytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, bytes.Length);
        bytes.CopyTo(frame, sizeof(int));
        return new MemoryStream(frame, writable: false);
    }

    internal static JsonElement ReadStateV1(string path)
    {
        var saved = JsonElement.Parse(File.ReadAllBytes(path));
        Assert.AreEqual(1, saved.GetProperty("version").GetInt32());
        return saved;
    }
}
