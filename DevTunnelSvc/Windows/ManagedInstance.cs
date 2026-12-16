using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;
using Microsoft.Win32;

namespace DevTunnelSvc.Platform;

internal sealed record ManagedPipe(string PipeName, SecurityIdentifier ServerSid, SecurityIdentifier OwnerSid, int? Session = null) : ControlPipe(PipeName)
{
    internal override NamedPipeServerStream Listen() => Listen(successor: false);

    internal override Task AcceptAsync(NamedPipeServerStream listener, CancellationToken ct) =>
        ApprovalPipes.AcceptAsync(listener, ct);

    internal NamedPipeServerStream Listen(bool successor)
    {
        var acl = new PipeSecurity();
        acl.SetOwner(ServerSid);
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(ServerSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (OwnerSid != ServerSid) acl.AddAccessRule(new(OwnerSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        var options = successor ? PipeOptions.Asynchronous : PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance;
        return NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, Session.HasValue ? 2 : 1, PipeTransmissionMode.Byte, options, 0, 0, acl);
    }

    internal override NamedPipeClientStream Open() => new(".", Name, PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification, HandleInheritability.None);

    internal override void VerifyServer(NamedPipeClientStream pipe)
    {
        if (!ServerSid.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException("Unexpected Windows pipe owner. No request was sent.");
        if (Session is int session) ApprovalPipes.VerifyServer(pipe, session);
    }
}

internal sealed class ManagedInstance(SecurityIdentifier owner, SecurityIdentifier service, string home)
{
    internal string Owner => owner.Value;
    internal string Name { get; } = WindowsServiceRegistration.NameFor(owner);
    internal string Image { get; } = Path.Combine(home, "app", "devtunnelsvc.exe");
    internal string State { get; } = Path.Combine(home, "data");
    internal ControlPipe Pipe { get; } = new ManagedPipe(WindowsServiceRegistration.NameFor(owner) + "-control", service, owner);
    internal string Version => ImageVersion(Image);

    internal bool ClientBehind(string clientVersion)
    {
        var installed = Version;
        return System.Version.TryParse(installed, out _) && ReleaseUpdate.IsNewer(clientVersion, "v" + installed);
    }

    internal static string ImageVersion(string path) => FileVersionInfo.GetVersionInfo(path).ProductVersion
        ?? throw new InvalidDataException("The installed executable has no version.");

    internal static ManagedInstance Read(SecurityIdentifier owner, RegistryKey key)
    {
        var name = WindowsServiceRegistration.NameFor(owner);
        var account = new NTAccount("NT SERVICE", name);
        if (!string.Equals(key.GetValue("ObjectName") as string, account.Value, StringComparison.OrdinalIgnoreCase) ||
            key.GetValue("DevTunnelSvcHome") is not string home || !Path.IsPathFullyQualified(home))
            throw new InvalidOperationException("Not a managed-identity installation. Have an administrator inspect the Windows Service registration.");
        return new(owner, (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier)), home);
    }

    internal static ManagedInstance ForService(string ownerSid)
    {
        var sid = new SecurityIdentifier(ownerSid);
        using var key = Registry.LocalMachine.OpenSubKey(WindowsServiceRegistration.KeyFor(sid))
            ?? throw new InvalidOperationException("Windows Service registration is missing.");
        var instance = Read(sid, key);
        instance.RequireServiceIdentity(WindowsServiceRegistration.CurrentUser(), ServiceLifetime.ApplicationExecutable());
        return instance;
    }

    internal void RequireServiceIdentity(SecurityIdentifier current, string executable)
    {
        if (current != service || !string.Equals(UpdateWorker.OriginalImage(executable) ?? executable, Image, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("This operation requires the registered Windows service identity and image.");
    }
}
