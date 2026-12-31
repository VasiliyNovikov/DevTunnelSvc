using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using Microsoft.Win32.SafeHandles;

namespace DevTunnelSvc.Platform;

internal static class WindowsBundle
{
    // Read the .NET apphost bundle locator rather than relying on Assembly.Location.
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

    internal static IDisposable? ProtectExtraction()
    {
        var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var image = ServiceLifetime.ApplicationExecutable();
        if (string.Equals(directory, Path.GetDirectoryName(image), StringComparison.OrdinalIgnoreCase) || !IsPublished(image))
            return null;

        return PinBinaries(directory);
    }

    internal static IDisposable PinBinaries(string directory)
    {
        // Temp cleanup can remove both managed assemblies and native libraries before their first use.
        // Stay inside this extraction, including its locale and architecture subdirectories.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        var files = Directory.EnumerateFiles(directory, "*", options).Where(path =>
            path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        return new ExtractedBinaries(files);
    }

    internal sealed class ExtractedBinaries : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];

        internal ExtractedBinaries(IEnumerable<string> files)
        {
            try
            {
                foreach (var file in files)
                    handles.Add(File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            foreach (var handle in handles) handle.Dispose();
        }
    }
}
