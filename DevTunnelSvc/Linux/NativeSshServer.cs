using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DevTunnelSvc.Apps;

namespace DevTunnelSvc.Platform;

internal sealed partial class NativeSshServer : SshPrograms
{
    internal override HostedApp Shell { get; }
    internal override HostedApp? Sftp { get; }

    internal NativeSshServer(string home, SshOptions? options = null) : base(options)
    {
        Variables.TryAdd("HOME", home);
        Shell = new("/bin/bash", LoadProfile ? ["--login"] : ["--noprofile", "--norc"], home);
        Sftp = FindSftp(home);
    }

    private static HostedApp? FindSftp(string home)
    {
        string[] paths = ["/usr/lib/openssh/sftp-server", "/usr/libexec/openssh/sftp-server",
            "/usr/lib/ssh/sftp-server", "/usr/libexec/sftp-server"];
        return paths.FirstOrDefault(File.Exists) is { } path ? new(path, [], home) : null;
    }

    protected override HostedApp Interpret(string line) => Shell with { Arguments = [.. Shell.Arguments, "-c", line] };

    internal override (Process Child, IDisposable Group) Start(ProcessStartInfo start)
    {
        // setsid makes the command the leader of a new session and process group, retaining the redirected pipes.
        start.StartDetached = true;
        var child = Process.Start(start)!;
        return (child, new CommandGroup(child.Id));
    }

    private sealed class CommandGroup(int groupId) : IDisposable
    {
        public void Dispose()
        {
            const int sigkill = 9, noSuchProcess = 3;
            if (KillGroup(groupId, sigkill) == 0) return;
            var error = Marshal.GetLastPInvokeError();
            if (error != noSuchProcess) throw new Win32Exception(error);
        }
    }

    [LibraryImport("libc", EntryPoint = "killpg", SetLastError = true)]
    private static partial int KillGroup(int group, int signal);
}
