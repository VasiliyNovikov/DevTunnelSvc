using System.Diagnostics;

namespace DevTunnelSvc.Apps;

// Only host-ssh supplies these programs. Neither the client nor a saved mapping selects an executable.
internal abstract class SshPrograms
{
    internal abstract HostedApp Shell { get; }
    internal abstract HostedApp? Sftp { get; }
    internal HostedApp? Command(string? line) => string.IsNullOrEmpty(line) || line.Contains('\0') ? null : Interpret(line);
    protected abstract HostedApp Interpret(string line);

    // Closing the group stops the command and attached children, not processes that deliberately detached.
    internal abstract (Process Child, IDisposable Group) Start(ProcessStartInfo start);
}
