using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace DevTunnelSvc.Service;

internal static class StateFile
{
    internal const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal const UnixFileMode OwnerDirectory = OwnerFile | UnixFileMode.UserExecute;

    internal static void EnsureDirectory(string path)
    {
        RejectLink(path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else
        {
            Directory.CreateDirectory(path, OwnerDirectory);
            if ((File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new UnauthorizedAccessException($"Remove group/other write permission from the DevTunnelSvc state directory: {path}");
        }
    }

    internal static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("Refusing to follow a link in the DevTunnelSvc state directory.");
    }

    internal static FileStream OpenSnapshot(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    // Separate from the data file so a reader can keep its snapshot across replacement or rotation.
    internal static FileStream AcquireWriter(string path)
    {
        var lockPath = path + ".lock";
        for (var attempt = 0; ; attempt++)
        {
            RejectLink(lockPath);
            try { return OpenOrCreate(lockPath, FileShare.None); }
            catch (IOException) when (attempt < 20) { Thread.Sleep(10); }
        }
    }

    internal static T? ReadPrivateJson<T>(string path, JsonTypeInfo<T> type, int maxBytes,
        string permissionError, string sizeError)
    {
        RejectLink(path);
        using var file = OpenSnapshot(path);
        RequirePrivateFile(file, permissionError);
        if (file.Length > maxBytes) throw new InvalidDataException(sizeError);
        return JsonSerializer.Deserialize(file, type);
    }

    internal static FileStream OpenOrCreate(string path, FileShare share)
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = share };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerFile;
        return new FileStream(path, options);
    }

    internal static void RequirePrivateFile(FileStream file, string permissionError)
    {
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(file.SafeFileHandle) != OwnerFile)
            throw new UnauthorizedAccessException(permissionError);
    }

    internal static void WriteAtomically(string path, byte[] bytes)
    {
        // The service lease serializes writers. Never follow a leftover staging file.
        var temp = path + ".pending";
        File.Delete(temp);
        WriteAtomically(path, bytes, temp);
    }

    internal static void WriteAtomically(string path, byte[] bytes, string temp)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerFile;
        var file = new FileStream(temp, options);
        try
        {
            using (file)
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file.SafeFileHandle, OwnerFile);
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
