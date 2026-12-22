using System.IO.Pipes;
using System.Security.Principal;

namespace DevTunnelSvc.Service;

internal record ControlPipe(string Name)
{
    public static implicit operator ControlPipe(string name) => new(name);
    internal ControlPipe Child(string suffix) => this with { Name = Name + suffix };

    internal virtual NamedPipeServerStream Listen(int capacity = 1, bool successor = false) =>
        new(Name, PipeDirection.InOut, capacity, PipeTransmissionMode.Byte,
            successor ? Control.Options : Control.Options | PipeOptions.FirstPipeInstance);
    internal virtual Task AcceptAsync(NamedPipeServerStream listener, CancellationToken ct) => listener.WaitForConnectionAsync(ct);
    internal virtual NamedPipeClientStream Open() => new(".", Name, PipeDirection.InOut, Control.Options, TokenImpersonationLevel.Identification);
    internal virtual void VerifyServer(NamedPipeClientStream pipe) { }
}
