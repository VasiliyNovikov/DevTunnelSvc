namespace DevTunnelSvc.Apps;

// Only host-ssh supplies these programs. Neither the client nor a saved mapping selects an executable.
internal sealed record SshPrograms(HostedApp Shell, HostedApp Interpreter, HostedApp? Sftp)
{
    private bool ProtectedStart { get; init; }

    internal static SshPrograms ForHome(string home)
    {
        if (OperatingSystem.IsWindows()) return Windows(home, elevated: false);
        var shell = new HostedApp("/bin/sh", [], home);
        string[] paths = ["/usr/lib/openssh/sftp-server", "/usr/libexec/openssh/sftp-server",
            "/usr/lib/ssh/sftp-server", "/usr/libexec/sftp-server"];
        var sftp = paths.FirstOrDefault(File.Exists);
        return new(shell, shell, sftp is null ? null : new(sftp, [], home));
    }

    internal static SshPrograms Windows(string home, bool elevated)
    {
        // Launch elevated images from their protected directories. Change to the profile only inside the trusted program.
        HostedApp Program(string path, params string[] args) => new(path, args, elevated ? Path.GetDirectoryName(path)! : home);
        var system = Environment.SystemDirectory;
        var sftp = Path.Combine(system, "OpenSSH", "sftp-server.exe");
        string[] arguments = elevated
            ? ["-NoLogo", "-NoProfile", "-NoExit", "-Command", "Set-Location -LiteralPath $env:USERPROFILE"]
            : ["-NoLogo", "-NoProfile"];
        return new(Program(PowerShell(), arguments), Program(Path.Combine(system, "cmd.exe")),
            File.Exists(sftp) ? Program(sftp, "-d", home) : null)
        { ProtectedStart = elevated };
    }

    private static string PowerShell()
    {
        var pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        return Path.IsPathFullyQualified(pwsh) && File.Exists(pwsh)
            ? pwsh : Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    internal HostedApp? Command(string? line)
    {
        if (string.IsNullOrEmpty(line) || line.Contains('\0')) return null;
        if (!OperatingSystem.IsWindows()) return Interpreter with { Arguments = ["-c", line] };
        var prefix = ProtectedStart ? "cd /d \"%USERPROFILE%\" && " : "";
        return Interpreter with { Arguments = ["/d", "/s", "/c", $"\"{prefix}{line}\""], VerbatimCommandLine = true };
    }
}
