using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Platform;

internal delegate Task<bool> TraySubmit(TrayOperation? operation, string pending, bool reload, CancellationToken ct);

internal sealed class TrayRegistration(TrayLogin login, SelectableTextBlock activity, Button cancelLogin, TraySubmit apply)
{
    internal Task ChangeAsync(Request request, LocalStatus local, CancellationToken closed)
    {
        if (request.Command == "relay-add") return AddAsync(request, local, closed);
        var pending = request.Command == "logout" ? "Signing out of all servers..." : "Removing server...";
        return apply((send, _) => send(request), pending, reload: true, closed);
    }

    private async Task AddAsync(Request request, LocalStatus local, CancellationToken closed)
    {
        var alias = request.Server ?? RelayServers.InitialAlias;
        var retry = local.Servers.Contains(new LocalServerStatus(alias, SignedIn: false, request.RelayOrigin!));
        if (!retry && !await apply((send, _) => send(request), "Adding server...", reload: false, closed)) return;
        if (closed.IsCancellationRequested) return;
        await AuthorizeAsync(alias, request.RelayOrigin!, closed);
    }

    private async Task AuthorizeAsync(string alias, string origin, CancellationToken closed)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(closed);
        void Stop(object? sender, RoutedEventArgs e) => cancel.Cancel();
        cancelLogin.Click += Stop;
        cancelLogin.IsVisible = true;
        try
        {
            var signedIn = await apply((send, ct) => SignInAsync(send, alias, origin, ct),
                $"Signing in to {alias}...", reload: true, cancel.Token);
            if (!closed.IsCancellationRequested)
                activity.Text = signedIn ? $"Signed in to {alias}." : $"To retry, choose Sign in for {alias} under Servers.";
        }
        finally
        {
            cancelLogin.Click -= Stop;
            cancelLogin.IsVisible = false;
        }
    }

    private async Task SignInAsync(Func<Request, Task<string>> send, string alias, string origin, CancellationToken ct)
    {
        if (await send(new("relay-origin", Server: alias)) != origin)
            throw new InvalidOperationException("This server name is registered to a different address.");
        using var instructions = new LoginInstructions(text => activity.Text = text);
        var grant = await login(instructions, ct);
        ct.ThrowIfCancellationRequested();
        await send(new("relay-login", Server: alias, SignIn: grant) { RelayOrigin = origin });
    }

    private sealed class LoginInstructions(Action<string> display) : StringWriter(CultureInfo.InvariantCulture)
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            display(ToString().TrimEnd());
        }
    }
}
