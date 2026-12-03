using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace DevTunnelSvc.Platform;

internal static class WindowsBundle
{
    // WinUI extracts managed assemblies too. Read the .NET apphost bundle locator, not Assembly.Location.
    private static readonly byte[] Signature = Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");

    internal static bool IsPublished(string executable)
    {
        using var file = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var pe = new PEReader(file);
        var data = pe.GetSectionData(".data").GetContent().AsSpan();
        var marker = data.IndexOf(Signature);
        if (marker < sizeof(long)) return false;
        var header = BinaryPrimitives.ReadInt64LittleEndian(data[(marker - sizeof(long))..]);
        return header > 0 && header < file.Length;
    }
}
