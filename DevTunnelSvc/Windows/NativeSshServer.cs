using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DevTunnelSvc.Apps;
using Microsoft.Win32.SafeHandles;

namespace DevTunnelSvc.Platform;

internal sealed class NativeSshServer : SshPrograms
{
    private const string EnterHome = "Set-Location -LiteralPath $env:USERPROFILE";
    private readonly bool elevated;
    internal override HostedApp Shell { get; }
    internal HostedApp Interpreter { get; }
    internal override HostedApp? Sftp { get; }

    internal NativeSshServer(string home, SshOptions? options = null, bool elevated = false) : base(options)
    {
        this.elevated = elevated;
        // Launch elevated images from their protected directories. Change to the profile only inside the trusted program.
        HostedApp Program(string path, params string[] args) => new(path, args, elevated ? Path.GetDirectoryName(path)! : home);
        var system = Environment.SystemDirectory;
        var sftp = Path.Combine(system, "OpenSSH", "sftp-server.exe");
        Shell = Program(PowerShell(), ShellArguments());
        Interpreter = Program(LoadProfile ? Shell.Executable : Path.Combine(system, "cmd.exe"));
        if (File.Exists(sftp)) Sftp = Program(sftp, "-d", home);
    }

    private string[] ShellArguments()
    {
        string[] arguments = LoadProfile ? ["-NoLogo"] : ["-NoLogo", "-NoProfile"];
        return elevated ? [.. arguments, "-NoExit", "-Command", EnterHome] : arguments;
    }

    private static string PowerShell()
    {
        var pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        return Path.IsPathFullyQualified(pwsh) && File.Exists(pwsh)
            ? pwsh : Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    protected override HostedApp Interpret(string line)
    {
        if (LoadProfile)
        {
            var command = elevated ? $"{EnterHome} -ErrorAction Stop; {line}" : line;
            return Interpreter with { Arguments = ["-NoLogo", "-Command", command] };
        }
        var prefix = elevated ? "cd /d \"%USERPROFILE%\" && " : "";
        return Interpreter with { Arguments = ["/d", "/s", "/c", $"\"{prefix}{line}\""], VerbatimCommandLine = true };
    }

    internal override (Process Child, IDisposable Group) Start(ProcessStartInfo start)
    {
        var job = CommandJob.Create();
        try { return (CommandJob.Start(job, start), job); }
        catch { job.Dispose(); throw; }
    }
}

internal static partial class CommandJob
{
    internal static SafeFileHandle Create()
    {
        const uint breakawayOk = 0x800, killOnJobClose = 0x2000;
        const int extendedLimitInformation = 9;
        var limits = new JobLimits { Flags = breakawayOk | killOnJobClose };
        var job = CreateJobObjectW(0, 0);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (SetInformationJobObject(job, extendedLimitInformation, in limits, Marshal.SizeOf<JobLimits>()) != 0) return job;
        var error = Marshal.GetLastPInvokeError();
        job.Dispose();
        throw new Win32Exception(error);
    }

    internal static Process Start(SafeFileHandle job, ProcessStartInfo start)
    {
        // Restrict inheritance to this command's pipes on Windows. The Unix equivalent requires Linux 5.11.
        start.InheritedHandles = [];
        // Assign before the command can spawn children. Only processes requesting breakaway leave this job.
        start.StartSuspended = true;
        var child = Process.Start(start)!;
        try
        {
            if (AssignProcessToJobObject(job, child.SafeHandle) == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            child.SafeHandle.Resume();
            return child;
        }
        catch
        {
            using (child) child.Kill();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, OtherOperations, BytesRead, BytesWritten, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetInformationJobObject(SafeFileHandle job, int infoClass, in JobLimits limits, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
