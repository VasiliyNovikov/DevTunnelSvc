namespace DevTunnelSvc.Apps;

internal sealed record HostedApp(string Executable, string[] Arguments, string WorkingDirectory)
{
    // cmd /s /c consumes a shell line, not an argv escaped by the C runtime.
    internal bool VerbatimCommandLine { get; init; }

    internal static HostedApp FromCli(string[] command)
    {
        if (command.Length == 0 || string.IsNullOrWhiteSpace(command[0]))
            throw new ArgumentException("Specify the application after '--', for example 'host-app TUNNEL:8022 -- htop'.");
        // Resolve once in the caller, not on each SSH login using the background service's PATH.
        var app = new HostedApp(ResolveExecutable(command[0]), command[1..], Environment.CurrentDirectory);
        app.Validate();
        return app;
    }

    internal static string ResolveExecutable(string name)
    {
        if (OperatingSystem.IsWindows() && !Path.HasExtension(name)) name += ".exe";
        if (Path.GetFileName(name) != name) return Path.GetFullPath(name);
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException("Application not found on PATH. Specify an executable path.");
    }

    internal void Validate()
    {
        if (!Path.IsPathFullyQualified(Executable) || !Path.IsPathFullyQualified(WorkingDirectory) ||
            Executable.Contains('\0') || WorkingDirectory.Contains('\0'))
            throw new ArgumentException("The application and working directory need absolute paths.");
        if (Arguments is null || Arguments.Any(a => a is null || a.Contains('\0')))
            throw new ArgumentException("Invalid application arguments.");
    }

    internal void RequireAvailable()
    {
        if (!Directory.Exists(WorkingDirectory)) throw new DirectoryNotFoundException("Application working directory not found.");
        if (!File.Exists(Executable)) throw new FileNotFoundException("Application executable not found.");
        if (OperatingSystem.IsWindows())
        {
            if (!Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Specify a Windows executable (.exe).");
        }
        else if ((File.GetUnixFileMode(Executable) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            throw new UnauthorizedAccessException("The application is not executable.");
    }
}
