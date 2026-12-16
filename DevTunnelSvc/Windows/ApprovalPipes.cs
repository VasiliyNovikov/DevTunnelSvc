using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace DevTunnelSvc.Platform;

internal static partial class ApprovalPipes
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    internal static ManagedPipe ForOwner(SecurityIdentifier owner)
    {
        using var self = Process.GetCurrentProcess();
        return new($"DevTunnelSvc-app-v1-{owner.Value}-{self.SessionId}", Administrators, owner, self.SessionId);
    }

    internal static ManagedPipe ForTransfer(Guid ticket, int session) =>
        new($"DevTunnelSvc-handoff-{ticket:N}", Administrators, Administrators, session);

    internal static async Task AcceptAsync(NamedPipeServerStream listener, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { await listener.WaitForConnectionAsync(ct); return; }
            catch (IOException ex) when (Abandoned(ex)) { ResetInstance(listener.SafePipeHandle); }
        }
    }

    private const int BrokenPipe = 109, NoData = 232, NotConnected = 233;
    private static bool Abandoned(IOException error) => (error.HResult & 0xffff) is BrokenPipe or NoData or NotConnected;

    // A peer connected and left during handoff, before managed Accept completed. Stream.Disconnect
    // refuses this state. Reset the native instance without losing the pipe name.
    private static void ResetInstance(SafePipeHandle pipe)
    {
        if (DisconnectNamedPipe(pipe)) return;
        var error = Marshal.GetLastPInvokeError();
        if (error != NotConnected) throw new Win32Exception(error);
    }

    internal static bool Exists(string name)
    {
        if (WaitNamedPipe(@"\\.\pipe\" + name, 1)) return true;
        var error = Marshal.GetLastPInvokeError();
        return error switch
        {
            2 => false,
            121 or 231 => true, // Busy is not an invitation to start a second elevated helper.
            _ => throw new Win32Exception(error)
        };
    }

    internal static void VerifyServer(NamedPipeClientStream pipe, int session)
    {
        if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var actual) || actual != session)
            throw new UnauthorizedAccessException("The helper belongs to a different Windows session.");
    }

    internal static void VerifyClient(NamedPipeServerStream client, int pid, int session)
    {
        RequirePeer(GetNamedPipeClientProcessId(client.SafePipeHandle, out var actual), actual, pid);
        RequirePeer(GetNamedPipeClientSessionId(client.SafePipeHandle, out var desktop), desktop, session);
    }

    internal static void VerifyPredecessor(NamedPipeClientStream pipe, int pid)
    {
        RequirePeer(GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actual), actual, pid);
    }

    private static void RequirePeer(bool found, uint actual, int expected)
    {
        if (!found || actual != expected) throw new UnauthorizedAccessException("Unexpected approval pipe peer.");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WaitNamedPipe(string name, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DisconnectNamedPipe(SafePipeHandle pipe);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint serverSession);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverPid);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientPid);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint clientSession);
}
