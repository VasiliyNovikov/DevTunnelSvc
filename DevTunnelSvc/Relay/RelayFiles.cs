namespace DevTunnelSvc.Relay;

internal static class RelayFiles
{
    internal static string PrivateDirectory(string path, IWebHostEnvironment environment)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("Use an absolute relay data directory.");
        var root = Path.GetFullPath(path);
        var web = environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot");
        var relative = Path.GetRelativePath(web, root);
        if (relative.Split(Path.DirectorySeparatorChar)[0] != ".." && !Path.IsPathFullyQualified(relative))
            throw new InvalidOperationException("Keep relay data outside the web root.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return root;
    }

    internal static void WriteAtomically(string path, byte[] bytes)
    {
        var pending = path + $".{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0 };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var file = new FileStream(pending, options))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }
}
