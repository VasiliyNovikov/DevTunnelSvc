namespace DevTunnelSvc.Platform;

internal static class ApprovedEnvironment
{
    private static readonly string SystemDrive = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
    internal static string UserHome => Folder(Environment.SpecialFolder.UserProfile);

    // Don't pass the broker's private runtime paths to apps or import startup hooks from a user environment.
    internal static IDictionary<string, string> Create(string directory)
    {
        var temp = Directory.CreateDirectory(Path.Combine(directory, "app-temp")).FullName;
        var profile = UserHome;
        var windows = Folder(Environment.SpecialFolder.Windows);
        var drive = Path.GetPathRoot(profile)!.TrimEnd('\\');
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["SystemRoot"] = windows,
            ["windir"] = windows,
            ["SystemDrive"] = SystemDrive,
            ["ComSpec"] = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ["USERNAME"] = Environment.UserName,
            ["USERDOMAIN"] = Environment.UserDomainName,
            ["COMPUTERNAME"] = Environment.MachineName,
            ["USERPROFILE"] = profile,
            ["HOMEDRIVE"] = drive,
            ["HOMEPATH"] = profile[drive.Length..],
            ["APPDATA"] = Folder(Environment.SpecialFolder.ApplicationData),
            ["LOCALAPPDATA"] = Folder(Environment.SpecialFolder.LocalApplicationData),
            ["ProgramData"] = Folder(Environment.SpecialFolder.CommonApplicationData),
            ["ProgramFiles"] = Folder(Environment.SpecialFolder.ProgramFiles),
            ["ProgramFiles(x86)"] = Folder(Environment.SpecialFolder.ProgramFilesX86)
        };
        foreach (var name in new[] { "PATH", "PATHEXT", "PSModulePath", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS" })
            if (Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine) is { Length: > 0 } value)
                result[name] = value;
        return result;
    }

    private static string Folder(Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        // The isolated helper starts without SystemDrive, so Windows can return %SystemDrive%\ProgramData verbatim.
        const string drive = "%SystemDrive%";
        if (path.StartsWith(drive, StringComparison.OrdinalIgnoreCase))
            path = string.Concat(SystemDrive, path.AsSpan(drive.Length));
        return Path.IsPathFullyQualified(path) ? path : throw new InvalidOperationException($"Windows did not supply a path for {folder}.");
    }
}
