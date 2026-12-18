using System.Globalization;
using DevTunnelSvc.Service;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal delegate Task<bool> TraySubmit(TrayOperation? operation, string pending, bool reload, CancellationToken ct);

internal sealed class TrayRegistration(TrayLogin login, TextBlock activity, Button cancelLogin, TraySubmit apply)
{
    internal Task ChangeAsync(Request request, LocalStatus local, CancellationToken closed) =>
        request.Command == "server-remove" ? apply((send, _) => send(request), "Removing server...", reload: true, closed) :
        AddAsync(request, local, closed);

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
        void Stop(object sender, RoutedEventArgs e) => cancel.Cancel();
        cancelLogin.Click += Stop;
        cancelLogin.Visibility = Visibility.Visible;
        try
        {
            var signedIn = await apply((send, ct) => SignInAsync(send, alias, origin, ct),
                $"Signing in to {alias}...", reload: true, cancel.Token);
            if (!closed.IsCancellationRequested)
                activity.Text = signedIn ? $"Signed in to {alias}." : $"To retry sign-in for {alias}, choose Servers and enter the same name and address.";
        }
        finally
        {
            cancelLogin.Click -= Stop;
            cancelLogin.Visibility = Visibility.Collapsed;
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
