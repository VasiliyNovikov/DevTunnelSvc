using System.CommandLine;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;
using ServiceController = System.ServiceProcess.ServiceController;

namespace DevTunnelSvc.Platform;

internal interface IWindowsModeHost
{
    WindowsServiceRegistration? Registration { get; }
    Task<string> WorkerStateAsync(WindowsServiceRegistration? service, CancellationToken ct);
    IDisposable LockChanges();
    Task ConfigureAsync(bool enable, CancellationToken ct);
    Task StopPersonalAsync();
    void CloseDesktop(WindowsServiceRegistration service);
    Task<bool> InstallAndStartAsync(WindowsServiceRegistration? service);
    Task OpenDesktopAsync(WindowsServiceRegistration service);
    Task<string> LoginAsync(WindowsServiceRegistration service, TextWriter output, CancellationToken ct);
}

internal sealed class WindowsServiceMode(IWindowsModeHost host)
{
    internal Command Command()
    {
        var status = new Command("status", "Show the current user's mode and worker state without changing either.");
        status.SetAction(async (r, ct) =>
        {
            var current = host.Registration;
            var state = await host.WorkerStateAsync(current, ct);
            r.InvocationConfiguration.Output.WriteLine(current is null
                ? $"Windows Service mode: disabled. Per-user worker: {state}."
                : $"Windows Service mode: enabled. Windows Service: {state}.");
        });
        return new Command("service", "Enable, disable, or check Windows Service mode for this user.")
        {
            Change("enable", "Run tunnels at boot under a private Windows Service account.", enable: true),
            Change("disable", "Remove the Windows Service and return to per-user startup.", enable: false),
            status
        };
    }

    private Command Change(string name, string description, bool enable)
    {
        var command = new Command(name, description);
        command.SetAction((r, ct) => ChangeAsync(enable, r.InvocationConfiguration.Output, ct));
        return command;
    }

    private async Task ChangeAsync(bool enable, TextWriter output, CancellationToken ct)
    {
        using var changing = host.LockChanges();
        var previous = host.Registration;
        if ((previous is not null) == enable)
        {
            output.WriteLine(enable ? "Windows Service mode is already enabled." : "Windows Service mode is already disabled.");
            return;
        }

        output.WriteLine("Switching modes interrupts active connections. Windows will ask for administrator approval.");
        await output.FlushAsync(ct);
        await host.ConfigureAsync(enable, ct);
        var current = host.Registration;
        if ((current is not null) != enable)
            throw new InvalidOperationException("Windows Service registration did not change as expected. Run 'devtunnelsvc service status'.");
        await SwitchAsync(previous, current, output, ct);
    }

    private async Task SwitchAsync(WindowsServiceRegistration? previous, WindowsServiceRegistration? current, TextWriter output, CancellationToken ct)
    {
        // The registration now selects the new pipe. Address the old worker or tray explicitly.
        if (previous is null) await host.StopPersonalAsync();
        else host.CloseDesktop(previous);
        var signedIn = await host.InstallAndStartAsync(current);
        if (current is null)
        {
            output.WriteLine("Windows Service removed. The per-user worker and tray are running.");
            return;
        }
        await host.OpenDesktopAsync(current);
        output.WriteLine("Windows Service enabled. The service and desktop tray are running.");
        if (signedIn) return;
        output.WriteLine("Sign in to GitHub for the Windows Service. If interrupted, retry with 'devtunnelsvc login'.");
        output.WriteLine(await host.LoginAsync(current, output, ct));
    }
}

internal sealed class WindowsModeHost(WindowsPlatform platform, Func<WindowsServiceRegistration?> registration,
    Func<TextWriter, LoginOptions, CancellationToken, Task<GitHubCredential>> login) : IWindowsModeHost
{
    public WindowsServiceRegistration? Registration => registration();

    public async Task<string> WorkerStateAsync(WindowsServiceRegistration? service, CancellationToken ct)
    {
        if (service is not null)
        {
            using var controller = new ServiceController(service.Instance!.Name);
            return controller.Status.ToString();
        }
        try { await Control.SendAsync(new("service-pid"), Control.PipeName, ct); return "Running"; }
        catch (IOException ex) when (ex.InnerException is TimeoutException) { return "Stopped"; }
    }

    public IDisposable LockChanges()
    {
        WindowsDesktopClient.RequireInteractiveSession();
        var image = ServiceLifetime.ApplicationExecutable();
        if (!WindowsBundle.IsPublished(image) || !string.Equals(Path.GetFileName(image), "devtunnelsvc.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Change modes from the installed, single-file devtunnelsvc.exe.");
        var directory = InstanceLease.DefaultDirectory;
        return UpdateWorker.LockUpdates(directory, new AppLog(directory, "service", Console.Error.WriteLine));
    }

    public Task ConfigureAsync(bool enable, CancellationToken ct)
    {
        var client = ServiceLifetime.ApplicationExecutable();
        Registration?.RequireWorker(client);
        return WindowsServiceSetup.RunAsync(WindowsServiceRegistration.CurrentUser(), client, enable, ct);
    }

    public async Task StopPersonalAsync()
    {
        try { await Control.SendAsync(new("shutdown"), Control.PipeName, CancellationToken.None); }
        catch (IOException ex) when (ex.InnerException is TimeoutException) { /* The lease also covers a worker still stopping. */ }
        using var released = await UpdateHandoff.WaitForLeaseAsync(() => InstanceLease.Acquire(InstanceLease.DefaultDirectory), Task.Delay);
    }

    public void CloseDesktop(WindowsServiceRegistration service) => DesktopExit.Request(service.Instance!.Name);

    public async Task<bool> InstallAndStartAsync(WindowsServiceRegistration? service)
    {
        // Once UAC succeeded, finish the local handoff even if the user cancels sign-in.
        await platform.InstallAsync(ServiceLifetime.ApplicationExecutable(), refreshOnly: false, CancellationToken.None);
        var pipe = service is null ? new ControlPipe(Control.PipeName) : service.Instance!.Pipe;
        var status = await ServiceLifetime.StartAsync(service is null, t => Control.SendAsync(new(LocalStatus.Command), pipe, t),
            platform.LaunchServiceAsync, CancellationToken.None);
        return LocalStatus.Parse(status).SignedIn;
    }

    public Task OpenDesktopAsync(WindowsServiceRegistration service) =>
        WindowsDesktopClient.LaunchAsync(service, InstanceLease.DefaultDirectory, CancellationToken.None);

    public async Task<string> LoginAsync(WindowsServiceRegistration service, TextWriter output, CancellationToken ct)
    {
        var grant = await login(output, new(OpenBrowser: true, CopyToClipboard: true), ct);
        return await platform.LoginManagedAsync(new("login", SignIn: grant), service.Instance!.Pipe, ct);
    }
}
